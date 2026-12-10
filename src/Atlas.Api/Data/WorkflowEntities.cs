namespace Atlas.Api.Data;

/// <summary>A goal may reuse a pending proposal whose canonical origin is another goal.
/// Links propagate to that investigation's follow-ups without rewriting its provenance.</summary>
public sealed class GoalProposalLink
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string WorkspaceId { get; set; } = "";
    public string GoalId { get; set; } = "";
    public string ProposalId { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public sealed class ResearchGoal
{
    public string? OriginConversationId { get; set; }
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string WorkspaceId { get; set; } = "";
    public string OriginConversationNodeId { get; set; } = "";
    public string? OriginMessageId { get; set; }
    public string? OriginRequestId { get; set; }
    public string? OriginImportId { get; set; }
    public string Kind { get; set; } = "chat";
    public string Objective { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>A durable delivery to one conversation. Related deliveries share EventGroupId;
/// EventKey makes repeated transitions idempotent. Status updates are never findings.</summary>
public sealed class ResearchActivity
{
    public string? OriginConversationId { get; set; }
    public string? ConversationId { get; set; }
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string EventGroupId { get; set; } = "";
    public string EventKey { get; set; } = "";
    public string WorkspaceId { get; set; } = "";
    public string ConversationNodeId { get; set; } = "";
    public string? OriginConversationNodeId { get; set; }
    public string? OriginMessageId { get; set; }
    public string? GoalId { get; set; }
    public string? ProposalId { get; set; }
    public string? JobId { get; set; }
    public string? ResearchNodeId { get; set; }
    public string Kind { get; set; } = "requested";
    public string Summary { get; set; } = "";
    public string[] FindingIds { get; set; } = [];
    public string[] SourceIds { get; set; } = [];
    public string[] NodeIds { get; set; } = [];
    public string[] ProposalIds { get; set; } = [];
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
