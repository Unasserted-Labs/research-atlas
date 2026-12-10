using Atlas.Api.Research;

namespace Atlas.Api.KnowledgeSummaries;

/// <summary>Derived navigation, never a replacement for the original records.</summary>
public sealed record SummaryStatement(string Text, string[] FindingIds, string[] SourceIds, string[] NodeIds);
public sealed record SummaryContent(string Overview, string Relevance,
    SummaryStatement[] EstablishedKnowledge, SummaryStatement[] CurrentConclusions,
    SummaryStatement[] CandidateApproaches, SummaryStatement[] RejectedApproaches,
    SummaryStatement[] OpenQuestions, SummaryStatement[] Dependencies, SummaryStatement[] Uncertainties);
public sealed record SummaryCoverage(int TotalFindings, int IncludedFindings, int TotalSources, int IncludedSources,
    int TotalTopics, int IncludedTopics, bool Partial, string Notice);
public sealed record SummaryRunView(string Id, string NodeId, string Status, bool Automatic, string Provider, string Model,
    DateTime CreatedAt, DateTime? StartedAt, DateTime? CompletedAt, long? InputTokens, long? OutputTokens, string? Error);
public sealed record SummaryView(string NodeId, string Status, bool IsFresh, string? Revision, string CurrentRevision,
    DateTime? GeneratedAt, string? Provider, string? Model, SummaryContent? Content, SummaryCoverage Coverage,
    SummaryRunView? LastRun, string Notice);
public sealed record SummarySettingsRequest(bool AutoRefresh = false, int DailyCallLimit = 6);
public sealed record SummarySettingsView(bool AutoRefresh, int DailyCallLimit, int CallsUsedToday, int CallsRemainingToday,
    SummaryRunView[] RecentRuns, string Notice);
public sealed record SummaryInput(string NodeId, string Title, string Instructions, string Evidence,
    SummaryCoverage Coverage, string[] AllowedFindingIds, string[] AllowedSourceIds, string[] AllowedNodeIds);
public sealed record SummaryOutput(SummaryContent Content, ResearchUsage? Usage = null);
public interface IKnowledgeSummaryReasoner
{
    Task<SummaryOutput> SummarizeKnowledgeAsync(SummaryInput input, CancellationToken ct);
}

public sealed class KnowledgeSummary
{
    public string NodeId { get; set; } = "";
    public string WorkspaceId { get; set; } = "";
    public string Revision { get; set; } = "";
    public string SemanticHash { get; set; } = "";
    public string ContentJson { get; set; } = "{}";
    public string CoverageJson { get; set; } = "{}";
    public string Provider { get; set; } = "";
    public string Model { get; set; } = "";
    public DateTime GeneratedAt { get; set; }
}

public sealed class KnowledgeSummarySettings
{
    public string WorkspaceId { get; set; } = "";
    public bool AutoRefresh { get; set; }
    public int DailyCallLimit { get; set; } = 6;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    // Auto maintenance is pinned to the provider the owner explicitly enabled.
    public string Provider { get; set; } = "";
    public string Model { get; set; } = "";
}

public sealed class KnowledgeSummaryRun
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string WorkspaceId { get; set; } = "";
    public string NodeId { get; set; } = "";
    public string Revision { get; set; } = "";
    public string Status { get; set; } = "queued";
    public bool Automatic { get; set; }
    public string Provider { get; set; } = "";
    public string Model { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public long? InputTokens { get; set; }
    public long? OutputTokens { get; set; }
    public string? Error { get; set; }
}

public sealed class KnowledgeSummaryLimits(IConfiguration configuration)
{
    public int InputCharacters { get; } = Math.Clamp(configuration.GetValue("Summaries:InputCharacters", 24000), 4000, 64000);
    public int DebounceSeconds { get; } = Math.Clamp(configuration.GetValue("Summaries:DebounceSeconds", 15), 0, 300);
    public int PollSeconds { get; } = Math.Clamp(configuration.GetValue("Summaries:PollSeconds", 5), 1, 60);
}
