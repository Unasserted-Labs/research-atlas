namespace Atlas.Api.Research;

public record ProposalOrigin(string? GoalId = null, string? MessageId = null, string? ConversationNodeId = null,
    string? JobId = null, string? RequestId = null, string Origin = "suggested", string? OriginConversationId = null);
public record StartResearchRequest(string? OriginConversationNodeId = null, string? OriginMessageId = null, string? RequestId = null);
public record AssessmentRequest(string? Objective = null, string? RequestId = null);
