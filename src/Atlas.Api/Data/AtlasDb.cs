using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace Atlas.Api.Data;

public sealed class AtlasDb(DbContextOptions<AtlasDb> options) : DbContext(options)
{
    public DbSet<Workspace> Workspaces => Set<Workspace>();
    public DbSet<ResearchNode> Nodes => Set<ResearchNode>();
    public DbSet<Finding> Findings => Set<Finding>();
    public DbSet<Source> Sources => Set<Source>();
    public DbSet<Proposal> Proposals => Set<Proposal>();
    public DbSet<ResearchJob> Jobs => Set<ResearchJob>();
    public DbSet<ChatMessage> Messages => Set<ChatMessage>();
    public DbSet<ModelCall> Calls => Set<ModelCall>();
    public DbSet<MarkdownImport> Imports => Set<MarkdownImport>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<Workspace>().Property(x => x.Name).HasMaxLength(120);
        model.Entity<ResearchNode>().HasOne<ResearchNode>().WithMany().HasForeignKey(x => x.ParentId).OnDelete(DeleteBehavior.Restrict);
        model.Entity<ResearchNode>().HasIndex(x => x.ParentId);
        model.Entity<ResearchNode>().Property(x => x.Title).HasMaxLength(160);
        model.Entity<ResearchNode>().HasMany(x => x.Findings).WithOne().HasForeignKey(x => x.NodeId).OnDelete(DeleteBehavior.Cascade);
        model.Entity<ResearchNode>().HasMany(x => x.Sources).WithOne().HasForeignKey(x => x.NodeId).OnDelete(DeleteBehavior.Cascade);
        model.Entity<Proposal>().HasOne<ResearchNode>().WithMany().HasForeignKey(x => x.ParentNodeId).OnDelete(DeleteBehavior.Restrict);
        model.Entity<Proposal>().HasIndex(x => new { x.ParentNodeId, x.Status });
        model.Entity<ResearchJob>().HasOne<ResearchNode>().WithMany().HasForeignKey(x => x.NodeId).OnDelete(DeleteBehavior.Restrict);
        model.Entity<ResearchJob>().HasIndex(x => new { x.Status, x.CreatedAt });
        // The application write gate protects SQLite and PostgreSQL alike; this unique partial
        // index is an additional durable invariant against duplicate outstanding jobs.
        model.Entity<ResearchJob>().HasIndex(x => x.NodeId).IsUnique().HasFilter("\"Status\" IN ('queued', 'running')");
        model.Entity<ChatMessage>().HasOne<ResearchNode>().WithMany().HasForeignKey(x => x.NodeId).OnDelete(DeleteBehavior.Cascade);
        model.Entity<ChatMessage>().HasIndex(x => new { x.NodeId, x.CreatedAt });
        model.Entity<ModelCall>().HasIndex(x => x.BudgetRootId);
        ConfigureArray(model.Entity<Finding>().Property(x => x.SourceIds));
        ConfigureArray(model.Entity<ChatMessage>().Property(x => x.Citations));
        ConfigureArray(model.Entity<ChatMessage>().Property(x => x.ScopeNodeIds));
        model.Entity<MarkdownImport>().ToTable("MarkdownImports");
        model.Entity<MarkdownImport>().HasOne<ResearchNode>().WithMany().HasForeignKey(x => x.TargetNodeId).OnDelete(DeleteBehavior.Restrict);
        model.Entity<MarkdownImport>().HasIndex(x => new { x.TargetNodeId, x.ContentHash }).IsUnique();
        model.Entity<MarkdownImport>().HasIndex(x => new { x.Status, x.CreatedAt });
        ConfigureArray(model.Entity<MarkdownImport>().Property(x => x.AppliedNodeIds));
    }

    private static void ConfigureArray(Microsoft.EntityFrameworkCore.Metadata.Builders.PropertyBuilder<string[]> property)
    {
        property.HasConversion(value => JsonSerializer.Serialize(value, (JsonSerializerOptions?)null),
            value => JsonSerializer.Deserialize<string[]>(value, (JsonSerializerOptions?)null) ?? Array.Empty<string>());
        property.Metadata.SetValueComparer(new ValueComparer<string[]>(
            (a, b) => a != null && b != null && a.SequenceEqual(b),
            value => value.Aggregate(0, (hash, item) => HashCode.Combine(hash, item.GetHashCode())),
            value => value.ToArray()));
    }
}
