using Atlas.Api.Research;

namespace Atlas.Api.Context;

public record ChatAttachmentInput(string FileName, string Content, string? MediaType = null);
public record ChatAttachmentInfo(string Id, string FileName, string MediaType, int ByteCount, int CharacterCount, string Sha256);
public record AttachmentCoverage(string? Id, string FileName, int Bytes, int TotalCharacters, int IncludedCharacters, bool Truncated);
public record ContextProfile(string Id, string Label, int InputTokenBudget, bool Available, string Detail);
public record ContextProfiles(IReadOnlyList<ContextProfile> Profiles, string ProviderModel, int? ModelContextTokens,
    int OutputReserveTokens, string EstimateNotice, int MaxMessageCharacters, int MaxAttachmentBytes, int MaxAttachments);
public record ContextReport
{
    public string Profile { get; init; } = "balanced";
    public int InputTokenBudget { get; init; }
    public int EstimatedInputTokens { get; init; }
    public int SystemReserveTokens { get; init; }
    public int ToolReserveTokens { get; init; }
    public int OutputReserveTokens { get; init; }
    public int CurrentMessageTokens { get; init; }
    public int InstructionsTokens { get; init; }
    public int KnowledgeTokens { get; init; }
    public int HistoryTokens { get; init; }
    public int MemoryTokens { get; init; }
    public int AttachmentTokens { get; init; }
    public int HistoryMessagesIncluded { get; init; }
    public int HistoryMessagesOmitted { get; init; }
    public bool KnowledgeTruncated { get; init; }
    public bool MemoryUsed { get; init; }
    public bool Fits { get; init; }
    public AttachmentCoverage[] Attachments { get; init; } = [];
    public string[] Notices { get; init; } = [];
    public long? ActualInputTokens { get; init; }
    public long? ActualOutputTokens { get; init; }
    public int RetrievalCount { get; init; }
    public int ModelRequests { get; init; } = 1;
}

public record PreparedChatContext(ScopeContext Scope, IReadOnlyList<ChatTurn> History, string AdditionalContext,
    ContextReport Report, IReadOnlyList<ChatAttachment> Attachments, int? ModelContextTokens);

public record ConversationMemoryView(string Status, string Content, int CoveredMessages,
    DateTime? CreatedAt = null, string? Provider = null, string? Model = null, string? Notice = null);
public record ConversationCompactionInput(string Instructions, string PreviousSummary,
    IReadOnlyList<CompactionTurn> Turns, string[] AllowedSourceIds, int InputTokenBudget);
public record CompactionTurn(string Id, string Role, string Content);
public record ConversationCompactionOutput(string Content, string[] CoveredMessageIds, ResearchUsage? Usage = null);
public interface IConversationCompactor
{
    Task<ConversationCompactionOutput> CompactAsync(ConversationCompactionInput input, CancellationToken ct);
}
