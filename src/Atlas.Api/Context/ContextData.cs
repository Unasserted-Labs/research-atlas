using System.Text.Json;
using Atlas.Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Atlas.Api.Context;

public sealed class ChatAttachment
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string WorkspaceId { get; set; } = "";
    public string ConversationId { get; set; } = "";
    public string MessageId { get; set; } = "";
    public string FileName { get; set; } = "";
    public string MediaType { get; set; } = "text/plain";
    public string Content { get; set; } = "";
    public int ByteCount { get; set; }
    public int CharacterCount { get; set; }
    public string Sha256 { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public ChatAttachmentInfo Info() => new(Id, FileName, MediaType, ByteCount, CharacterCount, Sha256);
}

public sealed class ConversationMemory
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string WorkspaceId { get; set; } = "";
    public string ConversationId { get; set; } = "";
    public string Content { get; set; } = "";
    public string CoveredMessageIdsJson { get; set; } = "[]";
    public string Revision { get; set; } = "";
    public string ScopeKey { get; set; } = "";
    public string InstructionsHash { get; set; } = "";
    public string Provider { get; set; } = "";
    public string Model { get; set; } = "";
    public long? InputTokens { get; set; }
    public long? OutputTokens { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public string[] CoveredIds() => JsonSerializer.Deserialize<string[]>(CoveredMessageIdsJson) ?? [];
}

public sealed class ContextDataConfiguration : IEntityTypeConfiguration<ChatAttachment>, IEntityTypeConfiguration<ConversationMemory>, IEntityTypeConfiguration<ChatMessage>
{
    public void Configure(EntityTypeBuilder<ChatAttachment> builder)
    {
        builder.ToTable("ChatAttachments");
        builder.HasIndex(x => new { x.ConversationId, x.MessageId });
        builder.HasOne<ChatMessage>().WithMany().HasForeignKey(x => x.MessageId).OnDelete(DeleteBehavior.Cascade);
    }
    public void Configure(EntityTypeBuilder<ConversationMemory> builder)
    {
        builder.ToTable("ConversationMemories");
        builder.HasIndex(x => x.ConversationId).IsUnique();
        builder.HasOne<Conversation>().WithMany().HasForeignKey(x => x.ConversationId).OnDelete(DeleteBehavior.Cascade);
    }
    public void Configure(EntityTypeBuilder<ChatMessage> builder)
    {
        builder.Ignore(x => x.Attachments);
        builder.Property(x => x.ContextReport).HasConversion(
            value => value == null ? null : JsonSerializer.Serialize(value, (JsonSerializerOptions?)null),
            value => value == null ? null : JsonSerializer.Deserialize<ContextReport>(value, (JsonSerializerOptions?)null));
        builder.Property(x => x.ResearchAction).HasConversion(
            value => value == null ? null : JsonSerializer.Serialize(value, (JsonSerializerOptions?)null),
            value => value == null ? null : JsonSerializer.Deserialize<Research.MessageResearchAction>(value, (JsonSerializerOptions?)null));
    }
}
