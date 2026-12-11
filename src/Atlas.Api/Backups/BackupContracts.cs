using System.Text.Json;
using Atlas.Api.Data;
using Atlas.Api.Organization;
using Atlas.Api.Campaigns;
using Atlas.Api.Context;
using Atlas.Api.Conversations;

namespace Atlas.Api.Backups;

public record RestoreBackupRequest(JsonElement Backup, string? Name = null);
public record BackupCounts(int Nodes, int Findings, int Sources, int Proposals, int Messages,
    int Imports, int Jobs, int Relations, int EvidenceLinks, int Goals = 0, int Activities = 0, int GoalLinks = 0, int Conversations = 0,
    int Campaigns = 0, int CampaignScopes = 0, int CampaignTasks = 0, int ConversationExecutions = 0);
public record BackupValidation(bool Valid, int FormatVersion, string WorkspaceName,
    BackupCounts Counts, IReadOnlyList<string> Warnings);
public record BackupRestoreResult(Workspace Workspace, BackupCounts Counts,
    IReadOnlyList<string> Warnings, int RemappedIds);

internal sealed class BackupSnapshot
{
    public int FormatVersion { get; init; }
    public required Workspace Workspace { get; init; }
    public required List<ResearchNode> Nodes { get; init; }
    public List<Proposal> Proposals { get; init; } = [];
    public List<ResearchJob> Jobs { get; init; } = [];
    public List<ChatMessage> Messages { get; init; } = [];
    public List<Conversation> Conversations { get; init; } = [];
    public List<ConversationExecution> ConversationExecutions { get; init; } = [];
    public List<ConversationShare> ConversationShares { get; init; } = [];
    public List<ChatAttachment> ChatAttachments { get; init; } = [];
    public List<ConversationMemory> ConversationMemories { get; init; } = [];
    public List<ResearchCampaign> Campaigns { get; init; } = [];
    public List<CampaignScope> CampaignScopes { get; init; } = [];
    public List<CampaignTask> CampaignTasks { get; init; } = [];
    public List<CampaignRetrySelection> CampaignRetries { get; init; } = [];
    public List<CampaignEvent> CampaignEvents { get; init; } = [];
    public List<CampaignConversationLink> CampaignConversations { get; init; } = [];
    public List<CampaignInvocation> CampaignInvocations { get; init; } = [];
    public List<CampaignEvidenceReceipt> CampaignEvidenceReceipts { get; init; } = [];
    public List<CampaignReviewReceipt> CampaignReviews { get; init; } = [];
    public List<CampaignPolicyState> CampaignPolicies { get; init; } = [];
    public List<CampaignMilestone> CampaignMilestones { get; init; } = [];
    public List<CampaignHypothesis> CampaignHypotheses { get; init; } = [];
    public List<CampaignExperimentSpecification> CampaignExperiments { get; init; } = [];
    public List<CampaignExperimentResult> CampaignExperimentResults { get; init; } = [];
    public List<CampaignResearchDecision> CampaignResearchDecisions { get; init; } = [];
    public List<CampaignReviewLineage> CampaignReviewLineage { get; init; } = [];
    public List<MarkdownImport> Imports { get; init; } = [];
    public List<ModelCall> Calls { get; init; } = [];
    public List<ResearchGoal> Goals { get; init; } = [];
    public List<ResearchActivity> Activities { get; init; } = [];
    public List<GoalProposalLink> GoalLinks { get; init; } = [];
    public List<NodeRelation> Relations { get; init; } = [];
    public List<EvidenceLink> EvidenceLinks { get; init; } = [];
    public List<TreeChange> TreeChanges { get; init; } = [];
    public List<OrganizationPreview> OrganizationPreviews { get; init; } = [];
    public List<string> Warnings { get; } = [];
    public BackupCounts Counts => new(Nodes.Count, Nodes.Sum(n => n.Findings.Count), Nodes.Sum(n => n.Sources.Count),
        Proposals.Count, Messages.Count, Imports.Count, Jobs.Count, Relations.Count, EvidenceLinks.Count, Goals.Count, Activities.Count, GoalLinks.Count, Conversations.Count,
        Campaigns.Count, CampaignScopes.Count, CampaignTasks.Count, ConversationExecutions.Count);
}
