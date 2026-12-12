namespace Atlas.Api.Research;

public record EvidenceSource(string Title, string Url, string Excerpt);
public record EvidenceFinding(string Text, int[] SourceIndexes, string Confidence);
public record SuggestedTopic(string Title, string Question, string Rationale, string TopicExplanation = "",
    string ParentRelevance = "", string ExpectedOutcome = "", string EvidenceGap = "", int Priority = 3, string? ParentNodeId = null);
public record ResearchInput(string Title, string Question, string Instructions, string Context)
{
    public EngineInfo? ExpectedProvider { get; init; }
    public ReadOnlyKnowledgeSession? Knowledge { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public Func<ChatProgress, CancellationToken, Task>? Progress { get; init; }
    public int InputTokenBudget { get; init; } = 65_536;
    public int? ModelContextTokens { get; init; }
    public int OutputReserveTokens { get; init; } = 8192;
}
public record ResearchUsage(long? InputTokens = null, long? OutputTokens = null, int? SearchCalls = null);
/// <summary>Observed provider activity, a provisional readable answer snapshot, or invocation accounting.
/// Content is not validated evidence until ChatAsync completes. Never contains raw reasoning or tool arguments.</summary>
public record ChatProgress(string Kind, int Ordinal, string? Text = null, string? ResponseId = null,
    ResearchUsage? Usage = null, string? Outcome = null);
public record ResearchOutput(string Summary, IReadOnlyList<EvidenceSource> Sources, IReadOnlyList<EvidenceFinding> Findings, IReadOnlyList<SuggestedTopic> Proposals, ResearchUsage? Usage = null);
public record ChatInput(string Question, string Instructions, string Context, IReadOnlyList<ChatTurn> History, string Mode = "research")
{
    public bool Unified { get; init; }
    public bool? AllowWebSearch { get; init; }
    public int InputTokenBudget { get; init; } = 32_768;
    public int? ModelContextTokens { get; init; }
    public int OutputReserveTokens { get; init; } = 8192;
    public string? ConversationId { get; init; }
    public string[] AllowedNodeIds { get; init; } = [];
    public string[]? AllowedSourceIds { get; init; }
    public Context.ContextReport? Report { get; init; }
    public EngineInfo? ExpectedProvider { get; init; }
    public ReadOnlyKnowledgeSession? Knowledge { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public Func<ChatProgress, CancellationToken, Task>? Progress { get; init; }
}
public record ChatTurn(string Role, string Content, Discovery.ConversationDiscovery? Discovery = null);
public record ChatOutput(string Content, IReadOnlyList<string> CitedSourceIds, IReadOnlyList<SuggestedTopic>? Proposals = null,
    IReadOnlyList<string>? ProposalIds = null, IReadOnlyList<string>? CampaignScopeIds = null)
{
    public SuggestedResearchAction? ResearchAction { get; init; }
    public Discovery.ConversationDiscovery? Discovery { get; init; }
    public ResearchUsage? Usage { get; init; }
    public int RetrievalCount { get; init; }
    public int ModelRequests { get; init; } = 1;
    public string[] RetrievalNotices { get; init; } = [];
}
public record SuggestedResearchAction(string Kind);
public record MessageResearchAction(string Kind, string ScopeNodeId, string? Objective = null,
    string? CampaignId = null, int? ExpectedVersion = null, string Status = "pending", string? ResultCampaignId = null);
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
