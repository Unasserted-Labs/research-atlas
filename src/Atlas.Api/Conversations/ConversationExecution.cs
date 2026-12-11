using System.Text.Json;
using System.Text.Json.Serialization;
using Atlas.Api.Data;
using Atlas.Api.Research;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Atlas.Api.Conversations;

/// <summary>A saved attempt owns a response independently of the browser or MCP connection.</summary>
public sealed class ConversationExecution
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string WorkspaceId { get; set; } = "";
    public string ConversationId { get; set; } = "";
    public string UserMessageId { get; set; } = "";
    public string? AssistantMessageId { get; set; }
    public string? RequestId { get; set; }
    public string Kind { get; set; } = "message";
    public int AttemptNumber { get; set; } = 1;
    public string Status { get; set; } = "queued";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? LastActivityAt { get; set; }
    public string Activity { get; set; } = "Queued";
    public string PartialContent { get; set; } = "";
    public string? Error { get; set; }
    public string? FailureStage { get; set; }
    public int? FailureStatus { get; set; }
    public string ProviderMode { get; set; } = "";
    public string Model { get; set; } = "";
    public string? ProviderResponseId { get; set; }
    public ResearchUsage? Usage { get; set; }
    public ConversationInvocation[] Invocations { get; set; } = [];
    public string Mode { get; set; } = "ask";
    public string[] ScopeNodeIds { get; set; } = [];
    public bool IncludeRelated { get; set; }
    public bool Unified { get; set; }
    public string ContextProfile { get; set; } = "balanced";
    public long Version { get; set; } = 1;

    [JsonIgnore] public bool IsActive => Status is "queued" or "running";
}

public record ConversationInvocation(int Ordinal, string? ResponseId, string Outcome, ResearchUsage? Usage = null);
public record ConversationExecutionSnapshot(ConversationExecution Execution, ChatMessage User, ChatMessage? Assistant = null);
public record RetryConversationRequest(string? RequestId = null);
internal sealed class ConversationTimeLimitProblem() : AtlasProblem(504, "Owner time limit reached",
    "The response reached the optional time limit configured by the owner. Your question and any draft were saved; retry explicitly.");

public sealed class ConversationExecutionConfiguration : IEntityTypeConfiguration<ConversationExecution>
{
    public void Configure(EntityTypeBuilder<ConversationExecution> builder)
    {
        builder.ToTable("ConversationExecutions");
        builder.Ignore(x => x.IsActive);
        builder.Property(x => x.CreatedAt).HasConversion(value => value, value => DateTime.SpecifyKind(value, DateTimeKind.Utc));
        builder.Property(x => x.UpdatedAt).HasConversion(value => value, value => DateTime.SpecifyKind(value, DateTimeKind.Utc));
        builder.Property(x => x.StartedAt).HasConversion(value => value, value => value.HasValue ? DateTime.SpecifyKind(value.Value, DateTimeKind.Utc) : (DateTime?)null);
        builder.Property(x => x.CompletedAt).HasConversion(value => value, value => value.HasValue ? DateTime.SpecifyKind(value.Value, DateTimeKind.Utc) : (DateTime?)null);
        builder.Property(x => x.LastActivityAt).HasConversion(value => value, value => value.HasValue ? DateTime.SpecifyKind(value.Value, DateTimeKind.Utc) : (DateTime?)null);
        builder.HasIndex(x => new { x.WorkspaceId, x.Status });
        builder.HasIndex(x => new { x.ConversationId, x.CreatedAt });
        builder.HasIndex(x => new { x.UserMessageId, x.AttemptNumber }).IsUnique();
        builder.HasIndex(x => x.ConversationId).IsUnique().HasFilter("\"Status\" IN ('queued', 'running')");
        builder.HasIndex(x => new { x.ConversationId, x.RequestId }).IsUnique().HasFilter("\"RequestId\" IS NOT NULL");
        builder.HasOne<Conversation>().WithMany().HasForeignKey(x => x.ConversationId).OnDelete(DeleteBehavior.Cascade);
        builder.Property(x => x.ScopeNodeIds).HasConversion(
            value => JsonSerializer.Serialize(value, (JsonSerializerOptions?)null),
            value => JsonSerializer.Deserialize<string[]>(value, (JsonSerializerOptions?)null) ?? Array.Empty<string>())
            .Metadata.SetValueComparer(new ValueComparer<string[]>(
                (a, b) => a != null && b != null && a.SequenceEqual(b),
                value => value.Aggregate(0, (hash, item) => HashCode.Combine(hash, item.GetHashCode())), value => value.ToArray()));
        builder.Property(x => x.Usage).HasConversion(
            value => JsonSerializer.Serialize(value, (JsonSerializerOptions?)null),
            value => JsonSerializer.Deserialize<ResearchUsage>(value, (JsonSerializerOptions?)null));
        builder.Property(x => x.Invocations).HasConversion(
            value => JsonSerializer.Serialize(value, (JsonSerializerOptions?)null),
            value => JsonSerializer.Deserialize<ConversationInvocation[]>(value, (JsonSerializerOptions?)null) ?? Array.Empty<ConversationInvocation>())
            .Metadata.SetValueComparer(new ValueComparer<ConversationInvocation[]>(
                (a, b) => a != null && b != null && a.SequenceEqual(b),
                value => value.Aggregate(0, (hash, item) => HashCode.Combine(hash, item.GetHashCode())), value => value.ToArray()));
    }
}
