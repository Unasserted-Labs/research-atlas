using Atlas.Api.Providers;
using Atlas.Api.Research;

namespace Atlas.Api.Discovery;

public static class DiscoveryPersistence
{
    public static ConversationDiscovery? Bind(ConversationDiscovery? discovery, string conversationId, string messageId,
        IReadOnlySet<string> allowedNodes, IReadOnlySet<string> allowedSources)
    {
        if (discovery is null) return null;
        ValidateShape(discovery);
        var concepts = discovery.Concepts.Select(c => c with
        {
            RelatedNodeId = c.RelatedNodeId is not null && allowedNodes.Contains(c.RelatedNodeId) ? c.RelatedNodeId : null,
            SavedSourceIds = c.SavedSourceIds.Where(allowedSources.Contains).Distinct().ToArray(),
            Saved = null, Investigation = null
        }).ToArray();
        return discovery with { OriginConversationId = conversationId, OriginMessageId = messageId, Concepts = concepts };
    }

    /// <summary>Keep conversation-only IDs and URLs; remap every reference to a saved
    /// entity. Unknown references are rejected instead of crossing workspace boundaries.</summary>
    public static ConversationDiscovery? RemapForRestore(ConversationDiscovery? discovery,
        IReadOnlyDictionary<string, string> nodes, IReadOnlyDictionary<string, string> sources,
        IReadOnlyDictionary<string, string> findings, IReadOnlyDictionary<string, string> conversations,
        IReadOnlyDictionary<string, string> messages, IReadOnlyDictionary<string, string> campaigns,
        IReadOnlyDictionary<string, string> tasks)
    {
        if (discovery is null) return null;
        ValidateShape(discovery);
        static string Map(IReadOnlyDictionary<string, string> map, string id, string kind) => map.TryGetValue(id, out var value)
            ? value : throw AtlasProblem.Invalid($"A conversational discovery references an unknown {kind}.");
        return discovery with
        {
            OriginConversationId = Map(conversations, discovery.OriginConversationId, "origin conversation"),
            OriginMessageId = Map(messages, discovery.OriginMessageId, "origin message"),
            Concepts = discovery.Concepts.Select(c => c with
            {
                RelatedNodeId = c.RelatedNodeId is null ? null : Map(nodes, c.RelatedNodeId, "topic"),
                SavedSourceIds = c.SavedSourceIds.Select(id => Map(sources, id, "saved source")).ToArray(),
                Saved = c.Saved is null ? null : c.Saved with
                {
                    NodeId = Map(nodes, c.Saved.NodeId, "saved topic"), FindingId = Map(findings, c.Saved.FindingId, "saved note"),
                    SourceIds = c.Saved.SourceIds.Select(id => Map(sources, id, "promoted source")).ToArray()
                },
                Investigation = c.Investigation is null ? null : c.Investigation with
                {
                    CampaignId = Map(campaigns, c.Investigation.CampaignId, "investigation"),
                    NodeId = Map(nodes, c.Investigation.NodeId, "investigation topic"), TaskId = Map(tasks, c.Investigation.TaskId, "investigation task")
                }
            }).ToArray()
        };
    }

    public static void ValidateShape(ConversationDiscovery discovery)
    {
        if (discovery.Sources is null || discovery.Concepts is null || discovery.Notices is null
            || discovery.Sources.Count > 8 || discovery.Concepts.Count > 6 || discovery.Notices.Count > 20
            || discovery.Notices.Any(n => string.IsNullOrWhiteSpace(n) || n.Length > 2000)
            || discovery.AnswerKind is not ("webSupported" or "savedEvidence" or "generalExplanation"))
            throw AtlasProblem.Invalid("A conversational discovery has invalid or oversized metadata.");
        var sourceIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var source in discovery.Sources)
            if (string.IsNullOrWhiteSpace(source.Id) || source.Id.Length > 128 || !sourceIds.Add(source.Id)
                || string.IsNullOrWhiteSpace(source.Title) || source.Title.Length > 500 || source.Url is null || source.Url.Length > 4000
                || ResponsesChatClient.NormalizeUrl(source.Url) is null || source.Excerpt is null || source.Excerpt.Length > 2600 || source.Provenance != "webSearch")
                throw AtlasProblem.Invalid("A conversational discovery has an invalid source reference.");
        var concepts = new HashSet<string>(StringComparer.Ordinal);
        foreach (var concept in discovery.Concepts)
            if (string.IsNullOrWhiteSpace(concept.Id) || concept.Id.Length > 128 || !concepts.Add(concept.Id)
                || string.IsNullOrWhiteSpace(concept.Title) || concept.Title.Length > 160
                || string.IsNullOrWhiteSpace(concept.Explanation) || concept.Explanation.Length > 4000
                || string.IsNullOrWhiteSpace(concept.Question) || concept.Question.Length > 4000
                || string.IsNullOrWhiteSpace(concept.WhyItMatters) || concept.WhyItMatters.Length > 2000
                || concept.SourceIds is null || concept.SourceIds.Any(id => !sourceIds.Contains(id)) || concept.SourceIds.Length > 8
                || concept.SavedSourceIds is null || concept.SavedSourceIds.Length > 20
                || concept.EvidenceKind is not ("webSupported" or "savedEvidence" or "generalExplanation")
                || concept.Saved is { SourceIds: null } || concept.Saved?.SourceIds.Length > 28)
                throw AtlasProblem.Invalid("A conversational discovery has an invalid concept or provenance reference.");
    }
}
