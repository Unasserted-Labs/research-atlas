namespace Atlas.Api.Data;

public sealed class Workspace
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string RootNodeId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Instructions { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? ArchivedAt { get; set; }
    public long StructureVersion { get; set; }
}

public sealed class ResearchNode
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string WorkspaceId { get; set; } = "";
    public string BudgetRootId { get; set; } = "";
    public string Category { get; set; } = "topic";
    public DateTime? ArchivedAt { get; set; }
    public string? ParentId { get; set; }
    public string Title { get; set; } = "";
    public string Question { get; set; } = "";
    public string Summary { get; set; } = "";
    public string Kind { get; set; } = "topic";
    public string Status { get; set; } = "idle";
    public int Depth { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public List<Finding> Findings { get; set; } = [];
    public List<Source> Sources { get; set; } = [];
}

public sealed class Finding
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string NodeId { get; set; } = "";
    public string Text { get; set; } = "";
    public string[] SourceIds { get; set; } = [];
    public string Confidence { get; set; } = "low";
    public string Kind { get; set; } = "finding";
    public string? ImportId { get; set; }
    public string? ResearchJobId { get; set; }
    public int? StartLine { get; set; }
    public int? EndLine { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public sealed class Source
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string NodeId { get; set; } = "";
    public string Title { get; set; } = "";
    public string Url { get; set; } = "";
    public string Excerpt { get; set; } = "";
    public string Origin { get; set; } = "web";
    public string? ImportId { get; set; }
    public string? ResearchJobId { get; set; }
    public int? StartLine { get; set; }
    public int? EndLine { get; set; }
    public DateTime? ImportedAt { get; set; }
    public DateTime RetrievedAt { get; set; } = DateTime.UtcNow;
}

public sealed class Proposal
{
    public string? OriginConversationId { get; set; }
    public DateTime? ReviewRequestedAt { get; set; }
    public DateTime? StatusChangedAt { get; set; }
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string ParentNodeId { get; set; } = "";
    public string Title { get; set; } = "";
    public string Question { get; set; } = "";
    public string Rationale { get; set; } = "";
    public string Status { get; set; } = "pending";
    public string Origin { get; set; } = "suggested";
    public string TopicExplanation { get; set; } = "";
    public string ParentRelevance { get; set; } = "";
    public string ExpectedOutcome { get; set; } = "";
    public string EvidenceGap { get; set; } = "";
    public int Priority { get; set; } = 3;
    public string? GoalId { get; set; }
    public string? OriginMessageId { get; set; }
    public string? OriginConversationNodeId { get; set; }
    public string? OriginJobId { get; set; }
    public string? OriginRequestId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public string? NodeId { get; set; }
}

public sealed class ResearchJob
{
    public string? OriginConversationId { get; set; }
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string NodeId { get; set; } = "";
    public string Status { get; set; } = "queued";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public string? Error { get; set; }
    public string Provider { get; set; } = "";
    public string Model { get; set; } = "";
    public string Kind { get; set; } = "research";
    public string? GoalId { get; set; }
    public string? OriginMessageId { get; set; }
    public string? OriginConversationNodeId { get; set; }
    public string? ProposalId { get; set; }
    public string? RequestId { get; set; }
    public string Summary { get; set; } = "";
    public bool ContextTruncated { get; set; }
    public string[] NewFindingIds { get; set; } = [];
    public string[] NewSourceIds { get; set; } = [];
    public string[] NewNodeIds { get; set; } = [];
    public string[] ProposalIds { get; set; } = [];
    public string[] ReusedFindingIds { get; set; } = [];
    public string[] ReusedSourceIds { get; set; } = [];
    public string[] ReusedNodeIds { get; set; } = [];
    public string[] ReusedProposalIds { get; set; } = [];
}

public sealed class ChatMessage
{
    public Discovery.ConversationDiscovery? Discovery { get; set; }
    public Research.MessageResearchAction? ResearchAction { get; set; }
    public string? ConversationId { get; set; }
    public Context.ContextReport? ContextReport { get; set; }
    public IReadOnlyList<Context.ChatAttachmentInfo> Attachments { get; set; } = [];
    public string[] ProposalIds { get; set; } = [];
    public string[] CampaignScopeIds { get; set; } = [];
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string NodeId { get; set; } = "";
    public string Role { get; set; } = "user";
    public string Content { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public string[] Citations { get; set; } = [];
    public string[] ScopeNodeIds { get; set; } = [];
    public bool IncludeRelated { get; set; }
    public string? ClientRequestId { get; set; }
    public string? ReplyToMessageId { get; set; }
    public string? GoalId { get; set; }
    public string ResponseStatus { get; set; } = "completed";
}

// Consumed before entering a provider; reserves the budget even when a call fails.
public sealed class ModelCall
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string BudgetRootId { get; set; } = "";
    public string NodeId { get; set; } = "";
    public string Kind { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>Immutable original material plus the versioned outcome of an analysis attempt.</summary>
public sealed class MarkdownImport
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string TargetNodeId { get; set; } = "";
    public string FileName { get; set; } = "";
    public string Markdown { get; set; } = "";
    public string ContentHash { get; set; } = "";
    public string Instructions { get; set; } = "";
    public string InstructionsHash { get; set; } = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";
    public int InstructionsVersion { get; set; } = 1;
    public string InstructionsHistoryJson { get; set; } = "[]";
    public string Status { get; set; } = "queued";
    public string Provider { get; set; } = "";
    public string Model { get; set; } = "";
    public int Attempt { get; set; } = 1;
    public int CompletedSteps { get; set; }
    public int TotalSteps { get; set; }
    public int CharacterCount { get; set; }
    public int LineCount { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public string? Error { get; set; }
    public string? PlanJson { get; set; }
    public string[] AppliedNodeIds { get; set; } = [];
}
