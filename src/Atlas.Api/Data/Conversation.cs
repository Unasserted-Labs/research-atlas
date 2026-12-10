using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Atlas.Api.Data;

/// <summary>A discussion is independent from the knowledge hierarchy. Scope identifies
/// knowledge to read, not ownership of the conversation or permission to run research.</summary>
public sealed class Conversation
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string WorkspaceId { get; set; } = "";
    public string Title { get; set; } = "New chat";
    public string Mode { get; set; } = "ask";
    public string ContextProfile { get; set; } = "balanced";
    public string[] ScopeNodeIds { get; set; } = [];
    public string? ProposalId { get; set; }
    public string? LegacyNodeId { get; set; }
    public string? ParentConversationId { get; set; }
    public string? OriginMessageId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? ArchivedAt { get; set; }
}

public sealed class ConversationConfiguration : IEntityTypeConfiguration<Conversation>
{
    public void Configure(EntityTypeBuilder<Conversation> builder)
    {
        builder.ToTable("Conversations");
        builder.HasIndex(x => new { x.WorkspaceId, x.UpdatedAt });
        builder.HasIndex(x => new { x.WorkspaceId, x.ParentConversationId });
        builder.HasIndex(x => x.LegacyNodeId).IsUnique().HasFilter("\"LegacyNodeId\" IS NOT NULL");
        builder.Property(x => x.ScopeNodeIds).HasConversion(
            value => JsonSerializer.Serialize(value, (JsonSerializerOptions?)null),
            value => JsonSerializer.Deserialize<string[]>(value, (JsonSerializerOptions?)null) ?? Array.Empty<string>())
            .Metadata.SetValueComparer(new ValueComparer<string[]>(
                (a, b) => a != null && b != null && a.SequenceEqual(b),
                value => value.Aggregate(0, (hash, item) => HashCode.Combine(hash, item.GetHashCode())),
                value => value.ToArray()));
    }
}
