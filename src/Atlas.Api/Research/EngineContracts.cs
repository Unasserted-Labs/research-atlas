namespace Atlas.Api.Research;

public record EvidenceSource(string Title, string Url, string Excerpt);
public record EvidenceFinding(string Text, int[] SourceIndexes, string Confidence);
public record SuggestedTopic(string Title, string Question, string Rationale, string TopicExplanation = "",
    string ParentRelevance = "", string ExpectedOutcome = "", string EvidenceGap = "", int Priority = 3, string? ParentNodeId = null);
public record ResearchInput(string Title, string Question, string Instructions, string Context);
public record ResearchUsage(long? InputTokens = null, long? OutputTokens = null, int? SearchCalls = null);
public record ResearchOutput(string Summary, IReadOnlyList<EvidenceSource> Sources, IReadOnlyList<EvidenceFinding> Findings, IReadOnlyList<SuggestedTopic> Proposals, ResearchUsage? Usage = null);
public record ChatInput(string Question, string Instructions, string Context, IReadOnlyList<ChatTurn> History, string Mode = "research");
public record ChatTurn(string Role, string Content);
public record ChatOutput(string Content, IReadOnlyList<string> CitedSourceIds, IReadOnlyList<SuggestedTopic>? Proposals = null,
    IReadOnlyList<string>? ProposalIds = null, IReadOnlyList<string>? CampaignScopeIds = null);
public record EngineInfo(string Mode, string Label, bool Configured, string Detail, string Model);
public interface IResearchEngine
{
    EngineInfo Info { get; }
    Task<ResearchOutput> ResearchAsync(ResearchInput input, CancellationToken ct);
    Task<ChatOutput> ChatAsync(ChatInput input, CancellationToken ct);
    Task<ChatOutput> AssessAsync(ResearchInput input, CancellationToken ct) =>
        ChatAsync(new("Assess the saved research and propose the next useful conceptual topics for this objective: " + input.Question,
            input.Instructions, input.Context, []), ct);
}
