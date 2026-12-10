namespace Atlas.Api.Conversations;

public record CreateConversationRequest(string? Title = null, string Mode = "ask", string[]? ScopeNodeIds = null, string? ProposalId = null);
public record UpdateConversationRequest(string? Title = null, string? Mode = null, string[]? ScopeNodeIds = null, bool? Archived = null);
