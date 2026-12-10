using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Atlas.Api.Conversations;

/// <summary>An explicit owner-selected answer copied to a parent chat. This receipt
/// records provenance and prevents retries from copying it again; it grants no work.</summary>
public sealed class ConversationShare
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string WorkspaceId { get; set; } = "";
    public string ChildConversationId { get; set; } = "";
    public string ParentConversationId { get; set; } = "";
    public string SourceMessageId { get; set; } = "";
    public string ParentMessageId { get; set; } = "";
    public string? RequestId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public sealed class ConversationShareConfiguration : IEntityTypeConfiguration<ConversationShare>
{
    public void Configure(EntityTypeBuilder<ConversationShare> builder)
    {
        builder.ToTable("ConversationShares");
        builder.HasIndex(x => new { x.ChildConversationId, x.SourceMessageId }).IsUnique();
        builder.HasIndex(x => new { x.ChildConversationId, x.RequestId }).IsUnique().HasFilter("\"RequestId\" IS NOT NULL");
        builder.HasIndex(x => new { x.WorkspaceId, x.ParentConversationId });
    }
}
