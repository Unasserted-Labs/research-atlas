using System.Text.Json;
using Atlas.Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Atlas.Api.Discovery;

/// <summary>Conversation-local orientation. Nothing here is a research finding or
/// permission to run work until an explicit action promotes or investigates it.</summary>
public sealed record ConversationDiscovery
{
    public string OriginConversationId { get; init; } = "";
    public string OriginMessageId { get; init; } = "";
    public string AnswerKind { get; init; } = "generalExplanation";
    public IReadOnlyList<DiscoverySource> Sources { get; init; } = [];
    public IReadOnlyList<DiscoveredConcept> Concepts { get; init; } = [];
    public IReadOnlyList<string> Notices { get; init; } = [];
}

public sealed record DiscoverySource(string Id, string Title, string Url, string Excerpt,
    DateTime RetrievedAt = default, string Provenance = "webSearch");
public sealed record DiscoveredConcept(string Id, string Title, string Explanation, string Question,
    string WhyItMatters, string? RelatedNodeId, string[] SourceIds, string[] SavedSourceIds,
    string EvidenceKind = "generalExplanation", DiscoverySave? Saved = null, DiscoveryInvestigation? Investigation = null);
public sealed record DiscoverySave(string NodeId, string FindingId, string[] SourceIds, DateTime SavedAt);
public sealed record DiscoveryInvestigation(string CampaignId, string NodeId, string TaskId, DateTime StartedAt);
public sealed record DiscoveryActionRequest(string? NodeId = null);
public sealed record DiscoveryActionResult(ChatMessage Message, DiscoveredConcept Concept, bool Reused,
    string NodeId, string? FindingId = null, string? CampaignId = null, string? TaskId = null);

public sealed class DiscoveryMessageConfiguration : IEntityTypeConfiguration<ChatMessage>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public void Configure(EntityTypeBuilder<ChatMessage> builder)
    {
        builder.Property(x => x.Discovery).HasConversion(
            value => value == null ? null : JsonSerializer.Serialize(value, Json),
            value => value == null ? null : JsonSerializer.Deserialize<ConversationDiscovery>(value, Json))
            .Metadata.SetValueComparer(new ValueComparer<ConversationDiscovery?>(
                (a, b) => JsonSerializer.Serialize(a, Json) == JsonSerializer.Serialize(b, Json),
                value => value == null ? 0 : JsonSerializer.Serialize(value, Json).GetHashCode(),
                value => value == null ? null : JsonSerializer.Deserialize<ConversationDiscovery>(JsonSerializer.Serialize(value, Json), Json)));
    }
}
