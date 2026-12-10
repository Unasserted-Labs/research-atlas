using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Atlas.Api.Data;

/// <summary>Additive V0 upgrade: preserves existing EnsureCreated databases on both providers.
/// Run once at startup before workers. No table rebuild, drop, or destructive migration.</summary>
public static class ImportSchemaUpgrade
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
            async Task Execute(string sql)
            {
                await using var command = connection.CreateCommand();
                command.Transaction = transaction.GetDbTransaction(); command.CommandText = sql;
                await command.ExecuteNonQueryAsync(ct);
            }
            async Task<HashSet<string>> Columns(string table)
            {
                await using var command = connection.CreateCommand(); command.Transaction = transaction.GetDbTransaction();
                command.CommandText = sqlite ? $"PRAGMA table_info(\"{table}\");"
                    : "SELECT column_name FROM information_schema.columns WHERE table_schema = current_schema() AND table_name = @table";
                if (!sqlite) { var parameter = command.CreateParameter(); parameter.ParameterName = "@table"; parameter.Value = table; command.Parameters.Add(parameter); }
                await using var reader = await command.ExecuteReaderAsync(ct); var result = new HashSet<string>(StringComparer.Ordinal);
                while (await reader.ReadAsync(ct)) result.Add(reader.GetString(sqlite ? 1 : 0));
                return result;
            }
            var stamp = sqlite ? "TEXT" : "timestamp with time zone";
            var additions = new Dictionary<string, Dictionary<string, string>>
            {
                ["Findings"] = new() { ["Kind"] = "TEXT NOT NULL DEFAULT 'finding'", ["ImportId"] = "TEXT NULL", ["StartLine"] = "INTEGER NULL", ["EndLine"] = "INTEGER NULL" },
                ["Sources"] = new() { ["Origin"] = "TEXT NOT NULL DEFAULT 'web'", ["ImportId"] = "TEXT NULL", ["StartLine"] = "INTEGER NULL", ["EndLine"] = "INTEGER NULL", ["ImportedAt"] = stamp + " NULL" }
            };
            foreach (var (table, columns) in additions)
            {
                var present = await Columns(table);
                foreach (var (column, definition) in columns)
                    if (!present.Contains(column)) await Execute($"ALTER TABLE \"{table}\" ADD COLUMN \"{column}\" {definition};");
            }
            await Execute($"""
                CREATE TABLE IF NOT EXISTS "MarkdownImports" (
                    "Id" TEXT NOT NULL PRIMARY KEY,
                    "TargetNodeId" TEXT NOT NULL REFERENCES "Nodes" ("Id") ON DELETE RESTRICT,
                    "FileName" TEXT NOT NULL,
                    "Markdown" TEXT NOT NULL,
                    "ContentHash" TEXT NOT NULL,
                    "Instructions" TEXT NOT NULL DEFAULT '',
                    "InstructionsHash" TEXT NOT NULL DEFAULT '',
                    "InstructionsVersion" INTEGER NOT NULL DEFAULT 1,
                    "InstructionsHistoryJson" TEXT NOT NULL DEFAULT '[]',
                    "Status" TEXT NOT NULL,
                    "Provider" TEXT NOT NULL,
                    "Model" TEXT NOT NULL,
                    "Attempt" INTEGER NOT NULL,
                    "CompletedSteps" INTEGER NOT NULL,
                    "TotalSteps" INTEGER NOT NULL,
                    "CharacterCount" INTEGER NOT NULL,
                    "LineCount" INTEGER NOT NULL,
                    "CreatedAt" {stamp} NOT NULL,
                    "UpdatedAt" {stamp} NOT NULL,
                    "Error" TEXT NULL,
                    "PlanJson" TEXT NULL,
                    "AppliedNodeIds" TEXT NOT NULL DEFAULT '[]'
                );
                """);
            await Execute("CREATE INDEX IF NOT EXISTS \"IX_MarkdownImports_Status_CreatedAt\" ON \"MarkdownImports\" (\"Status\", \"CreatedAt\");");
            await transaction.CommitAsync(ct);
        }
        finally { if (opened) await db.Database.CloseConnectionAsync(); }
    }
}
