namespace Atlas.Api.Conversations;

public record CreateConversationRequest(string? Title = null, string Mode = "ask", string[]? ScopeNodeIds = null, string? ProposalId = null, string? ContextProfile = null);
public record UpdateConversationRequest(string? Title = null, string? Mode = null, string[]? ScopeNodeIds = null, bool? Archived = null, string? ContextProfile = null);
public record BranchConversationRequest(string? Title = null, string[]? ScopeNodeIds = null, string? MessageId = null, string? OpeningQuestion = null);
public record ShareConversationMessageRequest(string MessageId, string? RequestId = null);
public record SharedConversationMessage(string ConversationId, Atlas.Api.Data.ChatMessage Message,
    string SharedFromConversationId, string SharedFromMessageId, bool Reused = false);
