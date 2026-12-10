using Atlas.Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Atlas.Api.KnowledgeSummaries;

public sealed class KnowledgeSummaryConfiguration : IEntityTypeConfiguration<KnowledgeSummary>
{
    public void Configure(EntityTypeBuilder<KnowledgeSummary> entity)
    {
        entity.ToTable("KnowledgeSummaries"); entity.HasKey(x => x.NodeId);
        entity.HasIndex(x => x.WorkspaceId);
        entity.HasOne<ResearchNode>().WithMany().HasForeignKey(x => x.NodeId).OnDelete(DeleteBehavior.Cascade);
    }
}
public sealed class KnowledgeSummarySettingsConfiguration : IEntityTypeConfiguration<KnowledgeSummarySettings>
{
    public void Configure(EntityTypeBuilder<KnowledgeSummarySettings> entity)
    {
        entity.ToTable("KnowledgeSummarySettings"); entity.HasKey(x => x.WorkspaceId);
        entity.HasOne<Workspace>().WithMany().HasForeignKey(x => x.WorkspaceId).OnDelete(DeleteBehavior.Cascade);
    }
}
public sealed class KnowledgeSummaryRunConfiguration : IEntityTypeConfiguration<KnowledgeSummaryRun>
{
    public void Configure(EntityTypeBuilder<KnowledgeSummaryRun> entity)
    {
        entity.ToTable("KnowledgeSummaryRuns"); entity.HasKey(x => x.Id);
        entity.HasIndex(x => new { x.WorkspaceId, x.CreatedAt });
        entity.HasIndex(x => new { x.NodeId, x.Status });
        entity.HasIndex(x => x.NodeId).IsUnique().HasFilter("\"Status\" IN ('queued', 'running')");
        entity.HasOne<ResearchNode>().WithMany().HasForeignKey(x => x.NodeId).OnDelete(DeleteBehavior.Cascade);
    }
}

/// <summary>Only new tables; source documents and existing records are never rewritten.</summary>
public static class KnowledgeSummarySchema
{
    public static async Task ApplyAsync(AtlasDb db, CancellationToken ct = default)
    {
        // WorkspaceSchemaUpgrade already creates new model tables idempotently. This
        // helper also supports module hosts upgrading from an existing database alone.
        var script = db.Database.GenerateCreateScript()
            .Replace("CREATE TABLE ", "CREATE TABLE IF NOT EXISTS ", StringComparison.Ordinal)
            .Replace("CREATE UNIQUE INDEX ", "CREATE UNIQUE INDEX IF NOT EXISTS ", StringComparison.Ordinal)
            .Replace("CREATE INDEX ", "CREATE INDEX IF NOT EXISTS ", StringComparison.Ordinal);
        foreach (var statement in script.Split(';', StringSplitOptions.RemoveEmptyEntries)
                     .Where(sql => sql.Contains("\"KnowledgeSummar", StringComparison.Ordinal)))
        {
            // This DDL is generated only from the compiled EF model, never user text.
            var ddl = statement + ";";
            await db.Database.ExecuteSqlRawAsync(ddl, ct);
        }
    }
}
