using System.Data;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Atlas.Api.Data;

/// <summary>Adds workflow provenance before provider-generated indexes are created.
/// No historical evidence is inferred and no pending work is restarted here.</summary>
public static class WorkflowSchemaUpgrade
{
    public static async Task ApplyAsync(AtlasDb db, CancellationToken ct = default)
    {
        var sqlite = db.Database.IsSqlite();
        var connection = db.Database.GetDbConnection();
        var opened = connection.State != ConnectionState.Open;
        if (opened) await db.Database.OpenConnectionAsync(ct);
        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            var additions = new Dictionary<string, Dictionary<string, string>>
            {
                ["CampaignTasks"] = new() { ["ReuseKey"] = "TEXT NOT NULL DEFAULT ''", ["ResultKey"] = "TEXT NOT NULL DEFAULT ''" },
                ["CampaignInvocations"] = new() { ["Provider"] = "TEXT NULL", ["Model"] = "TEXT NULL" },
                ["CampaignReviewReceipts"] = new() { ["ReusedEvidenceAssessments"] = "TEXT NOT NULL DEFAULT '[]'" },
                ["AgentRequests"] = new() { ["CampaignId"] = "TEXT NULL" },
                ["Findings"] = new() { ["ResearchJobId"] = "TEXT NULL" },
                ["Sources"] = new() { ["ResearchJobId"] = "TEXT NULL" },
                ["Proposals"] = new()
                {
                    ["OriginConversationId"] = "TEXT NULL",
                    ["ReviewRequestedAt"] = sqlite ? "TEXT NULL" : "timestamp with time zone NULL",
                    ["StatusChangedAt"] = sqlite ? "TEXT NULL" : "timestamp with time zone NULL",
                    ["TopicExplanation"] = "TEXT NOT NULL DEFAULT ''", ["ParentRelevance"] = "TEXT NOT NULL DEFAULT ''",
                    ["ExpectedOutcome"] = "TEXT NOT NULL DEFAULT ''", ["EvidenceGap"] = "TEXT NOT NULL DEFAULT ''",
                    ["Priority"] = "INTEGER NOT NULL DEFAULT 3", ["GoalId"] = "TEXT NULL", ["OriginMessageId"] = "TEXT NULL",
                    ["OriginConversationNodeId"] = "TEXT NULL", ["OriginJobId"] = "TEXT NULL", ["OriginRequestId"] = "TEXT NULL"
                },
                ["Jobs"] = new()
                {
                    ["OriginConversationId"] = "TEXT NULL",
                    ["Model"] = "TEXT NOT NULL DEFAULT ''", ["Kind"] = "TEXT NOT NULL DEFAULT 'research'",
                    ["GoalId"] = "TEXT NULL", ["OriginMessageId"] = "TEXT NULL", ["OriginConversationNodeId"] = "TEXT NULL",
                    ["ProposalId"] = "TEXT NULL", ["RequestId"] = "TEXT NULL", ["Summary"] = "TEXT NOT NULL DEFAULT ''",
                    ["ContextTruncated"] = sqlite ? "INTEGER NOT NULL DEFAULT 0" : "boolean NOT NULL DEFAULT FALSE",
                    ["NewFindingIds"] = "TEXT NOT NULL DEFAULT '[]'", ["NewSourceIds"] = "TEXT NOT NULL DEFAULT '[]'",
                    ["NewNodeIds"] = "TEXT NOT NULL DEFAULT '[]'", ["ProposalIds"] = "TEXT NOT NULL DEFAULT '[]'",
                    ["ReusedFindingIds"] = "TEXT NOT NULL DEFAULT '[]'", ["ReusedSourceIds"] = "TEXT NOT NULL DEFAULT '[]'",
                    ["ReusedNodeIds"] = "TEXT NOT NULL DEFAULT '[]'", ["ReusedProposalIds"] = "TEXT NOT NULL DEFAULT '[]'"
                },
                ["Messages"] = new()
                {
                    ["IncludeRelated"] = sqlite ? "INTEGER NOT NULL DEFAULT 0" : "boolean NOT NULL DEFAULT FALSE",
                    ["ClientRequestId"] = "TEXT NULL", ["ReplyToMessageId"] = "TEXT NULL", ["GoalId"] = "TEXT NULL",
                    ["ResponseStatus"] = "TEXT NOT NULL DEFAULT 'completed'",
                    ["ConversationId"] = "TEXT NULL", ["ProposalIds"] = "TEXT NOT NULL DEFAULT '[]'",
                    ["CampaignScopeIds"] = "TEXT NOT NULL DEFAULT '[]'"
                },
                ["ResearchGoals"] = new() { ["OriginConversationId"] = "TEXT NULL" },
                ["ResearchActivities"] = new() { ["ConversationId"] = "TEXT NULL", ["OriginConversationId"] = "TEXT NULL" },
                ["MarkdownImports"] = new()
                {
                    ["Instructions"] = "TEXT NOT NULL DEFAULT ''", ["InstructionsHash"] = "TEXT NOT NULL DEFAULT ''",
                    ["InstructionsVersion"] = "INTEGER NOT NULL DEFAULT 1", ["InstructionsHistoryJson"] = "TEXT NOT NULL DEFAULT '[]'"
                }
            };
            foreach (var (table, columns) in additions)
            {
                await using var inspect = connection.CreateCommand(); inspect.Transaction = transaction.GetDbTransaction();
                inspect.CommandText = sqlite ? $"PRAGMA table_info(\"{table}\")" : "SELECT column_name FROM information_schema.columns WHERE table_schema = current_schema() AND table_name = @table";
                if (!sqlite) { var p = inspect.CreateParameter(); p.ParameterName = "@table"; p.Value = table; inspect.Parameters.Add(p); }
                var present = new HashSet<string>(StringComparer.Ordinal);
                await using (var reader = await inspect.ExecuteReaderAsync(ct))
                    while (await reader.ReadAsync(ct)) present.Add(reader.GetString(sqlite ? 1 : 0));
                if (present.Count == 0) continue; // A newly introduced table is created by the model's DDL.
                foreach (var (column, definition) in columns)
                {
                    if (present.Contains(column)) continue;
                    await using var alter = connection.CreateCommand(); alter.Transaction = transaction.GetDbTransaction();
                    alter.CommandText = $"ALTER TABLE \"{table}\" ADD COLUMN \"{column}\" {definition}";
                    await alter.ExecuteNonQueryAsync(ct);
                }
            }
            await db.Database.ExecuteSqlRawAsync("DROP INDEX IF EXISTS \"IX_Messages_NodeId_ClientRequestId\";", ct);
            await db.Database.ExecuteSqlRawAsync("DROP INDEX IF EXISTS \"IX_MarkdownImports_TargetNodeId_ContentHash\";", ct);
            var emptyHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(""))).ToLowerInvariant();
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"MarkdownImports\" SET \"InstructionsHash\" = {emptyHash} WHERE \"InstructionsHash\" = '' AND \"Instructions\" = '';", ct);
            await transaction.CommitAsync(ct);
        }
        finally { if (opened) await db.Database.CloseConnectionAsync(); }
    }
}
