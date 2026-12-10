using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Atlas.Api.Organization;

namespace Atlas.Api.Data;

public sealed partial class AtlasDb(DbContextOptions<AtlasDb> options) : DbContext(options)
{
    public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        foreach (var entry in ChangeTracker.Entries<ResearchNode>().Where(e => e.State == EntityState.Modified))
        {
            foreach (var name in new[] { nameof(ResearchNode.BudgetRootId), nameof(ResearchNode.WorkspaceId) })
            {
                var property = entry.Property<string>(name);
                if (property.OriginalValue.Length > 0 && property.OriginalValue != property.CurrentValue)
                    throw new InvalidOperationException("A topic's workspace and original research budget cannot be reassigned.");
            }
        }
        return base.SaveChangesAsync(cancellationToken);
    }
    public DbSet<Workspace> Workspaces => Set<Workspace>();
    public DbSet<ResearchNode> Nodes => Set<ResearchNode>();
    public DbSet<Finding> Findings => Set<Finding>();
    public DbSet<Source> Sources => Set<Source>();
    public DbSet<Proposal> Proposals => Set<Proposal>();
    public DbSet<ResearchJob> Jobs => Set<ResearchJob>();
    public DbSet<ChatMessage> Messages => Set<ChatMessage>();
    public DbSet<Conversation> Conversations => Set<Conversation>();
    public DbSet<ModelCall> Calls => Set<ModelCall>();
    public DbSet<MarkdownImport> Imports => Set<MarkdownImport>();
    public DbSet<NodeRelation> NodeRelations => Set<NodeRelation>();
    public DbSet<EvidenceLink> EvidenceLinks => Set<EvidenceLink>();
    public DbSet<TreeChange> TreeChanges => Set<TreeChange>();
    public DbSet<OrganizationPreview> OrganizationPreviews => Set<OrganizationPreview>();
    public DbSet<ResearchGoal> ResearchGoals => Set<ResearchGoal>();
    public DbSet<GoalProposalLink> GoalProposalLinks => Set<GoalProposalLink>();
    public DbSet<ResearchActivity> ResearchActivities => Set<ResearchActivity>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<Workspace>().Property(x => x.Name).HasMaxLength(120);
        model.Entity<ResearchNode>().HasOne<ResearchNode>().WithMany().HasForeignKey(x => x.ParentId).OnDelete(DeleteBehavior.Restrict);
        model.Entity<ResearchNode>().HasIndex(x => x.ParentId);
        model.Entity<ResearchNode>().HasIndex(x => new { x.WorkspaceId, x.ArchivedAt });
        model.Entity<ResearchNode>().HasIndex(x => x.BudgetRootId);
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
        ConfigureArray(model.Entity<ChatMessage>().Property(x => x.ProposalIds));
        ConfigureArray(model.Entity<ChatMessage>().Property(x => x.CampaignScopeIds));
        model.Entity<ChatMessage>().HasIndex(x => new { x.ConversationId, x.CreatedAt });
        ConfigureArray(model.Entity<ChatMessage>().Property(x => x.ScopeNodeIds));
        model.Entity<ChatMessage>().HasIndex(x => new { x.ConversationId, x.ClientRequestId }).IsUnique().HasFilter("\"ClientRequestId\" IS NOT NULL AND \"Role\" = 'user'");
        model.Entity<ResearchJob>().HasIndex(x => new { x.NodeId, x.Kind, x.RequestId }).IsUnique().HasFilter("\"RequestId\" IS NOT NULL");
        ConfigureArray(model.Entity<ResearchJob>().Property(x => x.NewFindingIds));
        ConfigureArray(model.Entity<ResearchJob>().Property(x => x.NewSourceIds));
        ConfigureArray(model.Entity<ResearchJob>().Property(x => x.NewNodeIds));
        ConfigureArray(model.Entity<ResearchJob>().Property(x => x.ProposalIds));
        ConfigureArray(model.Entity<ResearchJob>().Property(x => x.ReusedFindingIds));
        ConfigureArray(model.Entity<ResearchJob>().Property(x => x.ReusedSourceIds));
        ConfigureArray(model.Entity<ResearchJob>().Property(x => x.ReusedNodeIds));
        ConfigureArray(model.Entity<ResearchJob>().Property(x => x.ReusedProposalIds));
        model.Entity<MarkdownImport>().ToTable("MarkdownImports");
        model.Entity<MarkdownImport>().HasOne<ResearchNode>().WithMany().HasForeignKey(x => x.TargetNodeId).OnDelete(DeleteBehavior.Restrict);
        model.Entity<MarkdownImport>().HasIndex(x => new { x.TargetNodeId, x.ContentHash, x.InstructionsHash }).IsUnique();
        model.Entity<MarkdownImport>().HasIndex(x => new { x.Status, x.CreatedAt });
        ConfigureArray(model.Entity<MarkdownImport>().Property(x => x.AppliedNodeIds));
        model.Entity<NodeRelation>().HasIndex(x => new { x.WorkspaceId, x.FromNodeId, x.ToNodeId, x.Kind }).IsUnique().HasFilter("\"ArchivedAt\" IS NULL");
        model.Entity<NodeRelation>().HasOne<ResearchNode>().WithMany().HasForeignKey(x => x.FromNodeId).OnDelete(DeleteBehavior.Restrict);
        model.Entity<NodeRelation>().HasOne<ResearchNode>().WithMany().HasForeignKey(x => x.ToNodeId).OnDelete(DeleteBehavior.Restrict);
        model.Entity<EvidenceLink>().HasIndex(x => new { x.WorkspaceId, x.NodeId });
        model.Entity<EvidenceLink>().HasOne<ResearchNode>().WithMany().HasForeignKey(x => x.NodeId).OnDelete(DeleteBehavior.Restrict);
        model.Entity<EvidenceLink>().HasOne<Finding>().WithMany().HasForeignKey(x => x.FindingId).OnDelete(DeleteBehavior.Restrict);
        model.Entity<EvidenceLink>().HasOne<Source>().WithMany().HasForeignKey(x => x.SourceId).OnDelete(DeleteBehavior.Restrict);
        model.Entity<TreeChange>().HasIndex(x => new { x.WorkspaceId, x.AfterVersion });
        model.Entity<OrganizationPreview>().HasIndex(x => new { x.Status, x.CreatedAt });
        model.Entity<OrganizationPreview>().HasIndex(x => new { x.WorkspaceId, x.CreatedAt });
        model.Entity<OrganizationPreview>().HasOne<ResearchNode>().WithMany().HasForeignKey(x => x.TargetNodeId).OnDelete(DeleteBehavior.Restrict);
        model.Entity<ResearchGoal>().HasIndex(x => new { x.WorkspaceId, x.CreatedAt });
        model.Entity<GoalProposalLink>().HasIndex(x => new { x.GoalId, x.ProposalId }).IsUnique();
        model.Entity<GoalProposalLink>().HasIndex(x => new { x.WorkspaceId, x.ProposalId });
        model.Entity<ResearchJob>().HasIndex(x => x.ProposalId);
        model.Entity<ResearchActivity>().HasIndex(x => x.EventKey).IsUnique();
        model.Entity<ResearchActivity>().HasIndex(x => new { x.WorkspaceId, x.ConversationNodeId, x.CreatedAt });
        ConfigureArray(model.Entity<ResearchActivity>().Property(x => x.FindingIds));
        ConfigureArray(model.Entity<ResearchActivity>().Property(x => x.SourceIds));
        ConfigureArray(model.Entity<ResearchActivity>().Property(x => x.NodeIds));
        ConfigureArray(model.Entity<ResearchActivity>().Property(x => x.ProposalIds));
        // Integration modules register their own entity configurations without coupling
        // the research domain to credentials or agent transport implementations.
        model.ApplyConfigurationsFromAssembly(typeof(AtlasDb).Assembly);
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
