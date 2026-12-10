using System.Data;
using Atlas.Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Atlas.Api.Context;

/// <summary>Call before WorkspaceSchemaUpgrade, which creates the new tables from the
/// EF model and reads existing conversations. Preserves every original message.</summary>
public static class ContextSchemaUpgrade
{
    public static async Task ApplyColumnsAsync(AtlasDb db, CancellationToken ct = default)
    {
        var connection = db.Database.GetDbConnection(); var sqlite = db.Database.IsSqlite();
        var opened = connection.State != ConnectionState.Open;
        if (opened) await db.Database.OpenConnectionAsync(ct);
        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            foreach (var (table, column, definition) in new[]
            {
                ("Conversations", "ContextProfile", "TEXT NOT NULL DEFAULT 'balanced'"),
                ("Conversations", "ParentConversationId", "TEXT NULL"),
                ("Conversations", "OriginMessageId", "TEXT NULL"),
                ("ResearchCampaigns", "ContextProfile", "TEXT NOT NULL DEFAULT 'balanced'"),
                ("Messages", "ContextReport", "TEXT NULL"),
                ("Messages", "ResearchAction", "TEXT NULL"),
                ("Messages", "Discovery", "TEXT NULL")
            })
            {
                await using var inspect = connection.CreateCommand(); inspect.Transaction = transaction.GetDbTransaction();
                inspect.CommandText = sqlite ? $"PRAGMA table_info(\"{table}\")" : "SELECT column_name FROM information_schema.columns WHERE table_schema = current_schema() AND table_name = @table";
                if (!sqlite) { var parameter = inspect.CreateParameter(); parameter.ParameterName = "@table"; parameter.Value = table; inspect.Parameters.Add(parameter); }
                var present = new HashSet<string>();
                await using (var reader = await inspect.ExecuteReaderAsync(ct))
                    while (await reader.ReadAsync(ct)) present.Add(reader.GetString(sqlite ? 1 : 0));
                if (present.Count == 0 || present.Contains(column)) continue;
                await using var alter = connection.CreateCommand(); alter.Transaction = transaction.GetDbTransaction();
                alter.CommandText = $"ALTER TABLE \"{table}\" ADD COLUMN \"{column}\" {definition}";
                await alter.ExecuteNonQueryAsync(ct);
            }
            await transaction.CommitAsync(ct);
        }
        finally { if (opened) await db.Database.CloseConnectionAsync(); }
    }
}
