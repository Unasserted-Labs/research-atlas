namespace Atlas.Api.Research;

public record EvidenceSource(string Title, string Url, string Excerpt);
public record EvidenceFinding(string Text, int[] SourceIndexes, string Confidence);
public record SuggestedTopic(string Title, string Question, string Rationale);
public record ResearchInput(string Title, string Question, string Instructions, string Context);
public record ResearchOutput(string Summary, IReadOnlyList<EvidenceSource> Sources, IReadOnlyList<EvidenceFinding> Findings, IReadOnlyList<SuggestedTopic> Proposals);
public record ChatInput(string Question, string Instructions, string Context, IReadOnlyList<ChatTurn> History);
public record ChatTurn(string Role, string Content);
public record ChatOutput(string Content, IReadOnlyList<string> CitedSourceIds, IReadOnlyList<SuggestedTopic>? Proposals = null);
public record EngineInfo(string Mode, string Label, bool Configured, string Detail, string Model);
public interface IResearchEngine
{
    EngineInfo Info { get; }
    Task<ResearchOutput> ResearchAsync(ResearchInput input, CancellationToken ct);
    Task<ChatOutput> ChatAsync(ChatInput input, CancellationToken ct);
}
