using System.Data;
using Atlas.Api.Conversations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Atlas.Api.Data;

/// <summary>Additive V0.2 upgrade. Existing IDs, messages, source text, and evidence are retained.</summary>
public static class WorkspaceSchemaUpgrade
{
    public static async Task ApplyAsync(AtlasDb db, CancellationToken ct = default)
    {
        await WorkflowSchemaUpgrade.ApplyAsync(db, ct);
        var sqlite = db.Database.IsSqlite();
        var connection = db.Database.GetDbConnection();
        var opened = connection.State != ConnectionState.Open;
        if (opened) await db.Database.OpenConnectionAsync(ct);
        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            var stamp = sqlite ? "TEXT" : "timestamp with time zone";
            var additions = new Dictionary<string, Dictionary<string, string>>
            {
                ["Workspaces"] = new() { ["ArchivedAt"] = stamp + " NULL", ["StructureVersion"] = "BIGINT NOT NULL DEFAULT 0" },
                ["Nodes"] = new() { ["WorkspaceId"] = "TEXT NOT NULL DEFAULT ''", ["BudgetRootId"] = "TEXT NOT NULL DEFAULT ''", ["Category"] = "TEXT NOT NULL DEFAULT 'topic'", ["ArchivedAt"] = stamp + " NULL" },
                ["Proposals"] = new() { ["Origin"] = "TEXT NOT NULL DEFAULT 'suggested'" }
            };
            foreach (var (table, columns) in additions)
            {
                await using var inspect = connection.CreateCommand(); inspect.Transaction = transaction.GetDbTransaction();
                inspect.CommandText = sqlite ? $"PRAGMA table_info(\"{table}\")" : "SELECT column_name FROM information_schema.columns WHERE table_schema = current_schema() AND table_name = @table";
                if (!sqlite) { var parameter = inspect.CreateParameter(); parameter.ParameterName = "@table"; parameter.Value = table; inspect.Parameters.Add(parameter); }
                var present = new HashSet<string>(StringComparer.Ordinal);
                await using (var reader = await inspect.ExecuteReaderAsync(ct))
                    while (await reader.ReadAsync(ct)) present.Add(reader.GetString(sqlite ? 1 : 0));
                foreach (var (column, definition) in columns)
                {
                    if (present.Contains(column)) continue;
                    await using var alter = connection.CreateCommand(); alter.Transaction = transaction.GetDbTransaction();
                    alter.CommandText = $"ALTER TABLE \"{table}\" ADD COLUMN \"{column}\" {definition}";
                    await alter.ExecuteNonQueryAsync(ct);
                }
            }
            // Provider-generated DDL keeps new tables aligned with the current EF model.
            // Existing tables are retained; their additive columns were handled above.
            var script = db.Database.GenerateCreateScript()
                .Replace("CREATE TABLE ", "CREATE TABLE IF NOT EXISTS ", StringComparison.Ordinal)
                .Replace("CREATE UNIQUE INDEX ", "CREATE UNIQUE INDEX IF NOT EXISTS ", StringComparison.Ordinal)
                .Replace("CREATE INDEX ", "CREATE INDEX IF NOT EXISTS ", StringComparison.Ordinal);
            await db.Database.ExecuteSqlRawAsync(script, ct);
            var workspaces = await db.Workspaces.ToListAsync(ct);
            var nodes = await db.Nodes.ToListAsync(ct);
            var byId = nodes.ToDictionary(n => n.Id);
            foreach (var workspace in workspaces)
            {
                if (!byId.TryGetValue(workspace.RootNodeId, out var root)) throw new InvalidOperationException("A workspace root is missing; the existing database was not changed.");
                var pending = new Queue<(ResearchNode Node, int Depth, string Budget)>();
                pending.Enqueue((root, 0, root.Id));
                var visited = new HashSet<string>();
                while (pending.TryDequeue(out var item))
                {
                    if (!visited.Add(item.Node.Id)) throw new InvalidOperationException("The stored research tree contains a cycle.");
                    if (item.Node.WorkspaceId.Length > 0 && item.Node.WorkspaceId != workspace.Id) throw new InvalidOperationException("The stored research tree crosses workspace boundaries.");
                    item.Node.WorkspaceId = workspace.Id;
                    if (item.Node.BudgetRootId.Length == 0) item.Node.BudgetRootId = item.Budget;
                    item.Node.Depth = item.Depth;
                    foreach (var child in nodes.Where(n => n.ParentId == item.Node.Id))
                        pending.Enqueue((child, item.Depth + 1, item.Depth == 0 ? child.Id : item.Budget));
                }
            }
            if (nodes.Any(n => n.WorkspaceId.Length == 0)) throw new InvalidOperationException("A stored research topic has no workspace root; repair its parent before upgrading.");
            await ConversationStore.BackfillAsync(db, ct);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }
        finally { if (opened) await db.Database.CloseConnectionAsync(); }
    }
}
