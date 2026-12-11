using Atlas.Api.Data;
using Atlas.Api.Research;

namespace Atlas.Api.Campaigns;

public sealed class ResearchCampaign
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string WorkspaceId { get; set; } = "";
    public string ConversationId { get; set; } = "";
    public string ScopeNodeId { get; set; } = "";
    public string Objective { get; set; } = "";
    public string ContextProfile { get; set; } = "balanced";
    public int Version { get; set; } = 1;
    public string Status { get; set; } = "queued";
    public string Phase { get; set; } = "planning";
    public string Summary { get; set; } = "";
    public string Conclusion { get; set; } = "";
    public string PrototypeBrief { get; set; } = "";
    public string[] CitedSourceIds { get; set; } = [];
    public string[] OpenQuestions { get; set; } = [];
    // Latest explicitly accepted execution selection; historical dispatches carry
    // their own provider/model and are not relabelled when this changes.
    public string Provider { get; set; } = "";
    public string Model { get; set; } = "";
    public string? RequestId { get; set; }
    public string RequestFingerprint { get; set; } = "";
    public int MaxModelCalls { get; set; } = 12;
    public int MaxResearchCalls { get; set; } = 6;
    public int MaxTasks { get; set; } = 8;
    public int MaxDurationMinutes { get; set; } = 30;
    public int ModelCallsUsed { get; set; }
    public int ResearchCallsUsed { get; set; }
    public int TasksCompleted { get; set; }
    public int NoProgressRounds { get; set; }
    public long? InputTokens { get; set; }
    public long? OutputTokens { get; set; }
    public int? ObservedSearchCalls { get; set; }
    public bool UsageComplete { get; set; } = true;
    public bool ContextTruncated { get; set; }
    public double ActiveSeconds { get; set; }
    public DateTime? ActiveSince { get; set; }
    public string? LeaseId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public string? Error { get; set; }
}

public sealed class CampaignScope
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string CampaignId { get; set; } = "";
    public int ObjectiveVersion { get; set; }
    public string NodeId { get; set; } = "";
    public bool CreateTopic { get; set; }
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public string Question { get; set; } = "";
    public string ExpectedOutcome { get; set; } = "";
    public string Boundaries { get; set; } = "";
    public string[] TaskQuestions { get; set; } = [];
    public string Status { get; set; } = "pending";
    public int MaxTasks { get; set; } = 3;
    public int TasksStarted { get; set; }
    public string? DiscussionConversationId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? DecidedAt { get; set; }
}

public sealed class CampaignTask
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string CampaignId { get; set; } = "";
    public string ScopeId { get; set; } = "";
    public int ObjectiveVersion { get; set; }
    public string NodeId { get; set; } = "";
    public string Title { get; set; } = "";
    public string Question { get; set; } = "";
    public string QuestionKey { get; set; } = "";
    public string ReuseKey { get; set; } = "";
    public string ResultKey { get; set; } = "";
    public string Status { get; set; } = "queued";
    public string Summary { get; set; } = "";
    public string[] FindingIds { get; set; } = [];
    public string[] SourceIds { get; set; } = [];
    public string[] ReusedFindingIds { get; set; } = [];
    public string[] ReusedSourceIds { get; set; } = [];
    public bool ContextTruncated { get; set; }
    public long? InputTokens { get; set; }
    public long? OutputTokens { get; set; }
    public int? ObservedSearchCalls { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public string? Error { get; set; }
}

public sealed class CampaignEvent
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string CampaignId { get; set; } = "";
    public int ObjectiveVersion { get; set; }
    public string Kind { get; set; } = "";
    public string Summary { get; set; } = "";
    public string? ScopeId { get; set; }
    public string? TaskId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public sealed class CampaignConversationLink
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string CampaignId { get; set; } = "";
    public string ConversationId { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public record CampaignBudgetRequest(int MaxModelCalls = 12, int MaxResearchCalls = 6, int MaxTasks = 8, int MaxDurationMinutes = 30);
public record CreateCampaignRequest(string ConversationId, string ScopeNodeId, string Objective, CampaignBudgetRequest? Budget = null, string? RequestId = null);
public record CampaignControlRequest(string Action, int ExpectedVersion, string? Objective = null, string? ContextProfile = null, bool UseGlobalSettings = false);
public record CampaignRetryRequest(int ExpectedVersion, string ScopeId, string? TaskId = null);
public record CampaignRetryStopRequest(int ExpectedVersion, string RetryId);
public record CampaignBudgetChange(int ExpectedVersion, int MaxModelCalls, int MaxResearchCalls, int MaxTasks, int MaxDurationMinutes, string? ContextProfile = null);
public record CampaignScopeDecision(string Decision, int? MaxTasks = null);
public record LinkCampaignConversation(string ConversationId);
public record CampaignDetail(ResearchCampaign Campaign, IReadOnlyList<CampaignScope> Scopes, IReadOnlyList<CampaignTask> Tasks, IReadOnlyList<CampaignEvent> Events, IReadOnlyList<CampaignConversationLink>? Conversations = null)
{
    public CampaignProviderSelection? ProviderSelection { get; init; }
    public CampaignAccounting? Accounting { get; init; }
    public CampaignPolicyDetail? Policy { get; init; }
    public IReadOnlyList<CampaignEvidenceReceipt> EvidenceReceipts { get; init; } = [];
    public IReadOnlyList<CampaignReviewReceipt> Reviews { get; init; } = [];
    public CampaignLifecycle? Lifecycle { get; init; }
    public IReadOnlyList<CampaignRetrySelection> Retries { get; init; } = [];
}

// Readiness describes provider selection only. Existing status, evidence, scope and
// cumulative allowance checks still decide whether a particular action is allowed.
public record CampaignProviderSelection(string CurrentProvider, string CurrentModel, bool Configured,
    bool SelectionChanged, bool CanContinueWithCurrent);

public record ProposedCampaignScope(string NodeId, bool CreateTopic, string Title, string Description, string Question,
    string ExpectedOutcome, string Boundaries, IReadOnlyList<string> TaskQuestions);
public record ProposedCampaignTask(string ScopeId, string Question);
public record CampaignReviewInput(ResearchCampaign Campaign, string Instructions, ScopeContext Context,
    IReadOnlyList<CampaignScope> Scopes, IReadOnlyList<CampaignTask> Tasks)
{
    public ReadOnlyKnowledgeSession? Knowledge { get; init; }
    public int InputTokenBudget { get; init; } = 32_768;
    public int? ModelContextTokens { get; init; }
    public int OutputReserveTokens { get; init; } = 8192;
    public CampaignEvidencePacket AcceptedEvidence { get; init; } = CampaignEvidencePacket.Empty;
    public CampaignLifecycle Lifecycle { get; init; } = CampaignLifecycle.Empty;
}
public record CampaignReview(string Status, string Summary, string Conclusion, string PrototypeBrief,
    IReadOnlyList<string> CitedSourceIds, IReadOnlyList<string> OpenQuestions,
    IReadOnlyList<ProposedCampaignScope> Scopes, IReadOnlyList<ProposedCampaignTask> Tasks,
    ResearchUsage? Usage = null)
{
    public IReadOnlyList<CampaignEvidenceAssessment> EvidenceAssessments { get; init; } = [];
    public string DecisionRationale { get; init; } = "";
    public ProposedCampaignDecision? NextDecision { get; init; }
    public IReadOnlyList<ProposedCampaignHypothesis> Hypotheses { get; init; } = [];
    public IReadOnlyList<ProposedCampaignExperiment> Experiments { get; init; } = [];
    public CampaignMilestoneAssessment? MilestoneAssessment { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<string> IncludedTaskIds { get; init; } = [];
    [System.Text.Json.Serialization.JsonIgnore]
    public bool TaskLineageRecorded { get; init; }
}
public interface ICampaignReasoner
{
    Task<CampaignReview> ReviewCampaignAsync(CampaignReviewInput input, CancellationToken ct);
}

public sealed class CampaignLimits(IConfiguration configuration, Atlas.Api.Settings.GlobalSettingsStore? global = null)
{
    public int MaxModelCalls => Math.Max(global?.Current.Research.MaxModelCalls ?? 0, Math.Clamp(configuration.GetValue("Campaigns:MaxModelCalls", 100), 3, 1000));
    public int MaxResearchCalls => Math.Max(global?.Current.Research.MaxResearchCalls ?? 0, Math.Clamp(configuration.GetValue("Campaigns:MaxResearchCalls", 64), 1, 998));
    public int MaxTasks => Math.Max(global?.Current.Research.MaxTasks ?? 0, Math.Clamp(configuration.GetValue("Campaigns:MaxTasks", 50), 1, 1000));
    public int MaxDurationMinutes => Math.Max(global?.Current.Research.MaxDurationMinutes ?? 0, Math.Clamp(configuration.GetValue("Campaigns:MaxDurationMinutes", 180), 1, 1440));
    public int TasksPerScope => global is not null && !global.Current.Research.EnableTaskLimit ? int.MaxValue
        : global?.Current.Research.MaxTasks ?? Math.Clamp(configuration.GetValue("Campaigns:TasksPerScope", 3), 1, 10);
}
