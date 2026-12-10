using Atlas.Api.Discovery;
using Atlas.Api.Research;

namespace Atlas.Api.Providers;

public sealed partial class ResearchEngine
{
    /// <summary>Only tool-observed URLs or previously observed conversation sources
    /// become chat citations. Model-selected IDs can never grant topic access or work.</summary>
    public static ConversationDiscovery? ValidateDiscovery(ConversationDiscovery? candidate,
        IReadOnlyDictionary<string, ObservedWebSource> observed, IReadOnlySet<string> savedSources,
        IReadOnlySet<string> allowedNodes, IReadOnlyList<ChatTurn>? history = null, IReadOnlyCollection<DiscoverySource>? retrievedSources = null)
    {
        if (candidate is null) return null;
        if (candidate.Sources is null || candidate.Concepts is null || candidate.Sources.Count > 8 || candidate.Concepts.Count > 6)
            throw new ProviderException("The model returned an invalid discovery answer. No topics or partial findings were created.");
        var previous = (history ?? []).Where(t => t.Discovery is not null).SelectMany(t => t.Discovery!.Sources).Concat(retrievedSources ?? [])
            .Where(s => s.Provenance == "webSearch").GroupBy(s => ResponsesChatClient.NormalizeUrl(s.Url))
            .Where(g => g.Key is not null).ToDictionary(g => g.Key!, g => g.First(), StringComparer.Ordinal);
        var sources = new List<DiscoverySource>();
        var sourceMap = new Dictionary<string, string>(StringComparer.Ordinal);
        var rejected = 0;
        foreach (var source in candidate.Sources)
        {
            var normalized = ResponsesChatClient.NormalizeUrl(source.Url);
            if (string.IsNullOrWhiteSpace(source.Id) || source.Id.Length > 128 || sourceMap.ContainsKey(source.Id)
                || string.IsNullOrWhiteSpace(source.Title) || source.Title.Length > 500 || (source.Excerpt?.Length ?? 0) > 2500
                || normalized is null)
            { rejected++; continue; }
            DiscoverySource verified;
            if (observed.TryGetValue(normalized, out var actual))
                verified = new(Guid.NewGuid().ToString(), string.IsNullOrWhiteSpace(actual.Title) ? source.Title : actual.Title,
                    actual.Url, "Assistant paraphrase: " + (source.Excerpt ?? ""), DateTime.UtcNow);
            else if (previous.TryGetValue(normalized, out var saved)) verified = saved;
            else { rejected++; continue; }
            var duplicate = sources.FirstOrDefault(s => ResponsesChatClient.NormalizeUrl(s.Url) == normalized);
            if (duplicate is not null) verified = duplicate;
            else sources.Add(verified);
            sourceMap[source.Id] = verified.Id;
        }
        var concepts = new List<DiscoveredConcept>();
        foreach (var concept in candidate.Concepts)
        {
            if (string.IsNullOrWhiteSpace(concept.Title) || concept.Title.Length > 160 || string.IsNullOrWhiteSpace(concept.Explanation)
                || concept.Explanation.Length > 4000 || string.IsNullOrWhiteSpace(concept.Question) || concept.Question.Length > 4000
                || string.IsNullOrWhiteSpace(concept.WhyItMatters) || concept.WhyItMatters.Length > 2000)
                throw new ProviderException("The model returned an incomplete or oversized concept. The original chat is preserved; no partial discoveries were saved.");
            if (concepts.Any(c => string.Equals(c.Title, concept.Title, StringComparison.OrdinalIgnoreCase))) continue;
            var sourceIds = (concept.SourceIds ?? []).Where(sourceMap.ContainsKey).Select(id => sourceMap[id]).Distinct().ToArray();
            var savedSourceIds = (concept.SavedSourceIds ?? []).Where(savedSources.Contains).Distinct().ToArray();
            concepts.Add(new(Guid.NewGuid().ToString(), concept.Title, concept.Explanation, concept.Question, concept.WhyItMatters,
                concept.RelatedNodeId is not null && allowedNodes.Contains(concept.RelatedNodeId) ? concept.RelatedNodeId : null,
                sourceIds, savedSourceIds, EvidenceKind(sourceIds.Length > 0, savedSourceIds.Length > 0)));
        }
        if (sources.Count == 0 && concepts.Count == 0) return null;
        var notices = new List<string>
        {
            "This is conversational orientation. Source links show what the provider returned; explanations and comparisons remain AI synthesis, not independently verified findings."
        };
        if (rejected > 0) notices.Add($"{rejected} source pointer(s) were excluded because they were not valid observed sources. Unsupported concepts remain general explanations.");
        return new()
        {
            Sources = sources, Concepts = concepts, Notices = notices,
            AnswerKind = EvidenceKind(sources.Count > 0, concepts.Any(c => c.SavedSourceIds.Length > 0))
        };
    }

    private static string EvidenceKind(bool web, bool saved) => web ? "webSupported" : saved ? "savedEvidence" : "generalExplanation";
}
