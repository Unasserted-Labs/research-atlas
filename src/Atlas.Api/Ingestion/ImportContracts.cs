namespace Atlas.Api.Ingestion;

public record ImportNote(string Kind, string Text, int StartLine, int EndLine, IReadOnlyList<string> SourceUrls);
public record ImportFollowUp(string Title, string Question, string Rationale, int StartLine, int EndLine,
    string Origin = "source");
public record ImportPlanNode(string Key, string? ParentKey, string? ExistingNodeId, string Title,
    string Question, string Summary, IReadOnlyList<ImportNote> Notes, IReadOnlyList<ImportFollowUp> FollowUps,
    string Category = "investigation");
public record ImportPlan(string Summary, string ResumeBrief, IReadOnlyList<ImportPlanNode> Nodes,
    IReadOnlyList<string> Warnings);
public record ImportExistingEvidence(string Id, string Kind, string TextExcerpt, DateTime CreatedAt);
public record ImportExistingNode(string Id, string? ParentId, string Title, string Question, string Summary,
    string Category = "investigation", IReadOnlyList<ImportExistingEvidence>? Evidence = null, bool EvidenceTruncated = false);
public record ImportAnalysisInput(string FileName, string Markdown, string Instructions, string TargetNodeId,
    IReadOnlyList<ImportExistingNode> ExistingNodes, string ImportInstructions = "");

/// <summary>Organizes supplied material without searching or launching research. The callback
/// reserves a model request before each bounded analysis step (one-based step and total).</summary>
public interface IImportPlanner
{
    Task<ImportPlan> AnalyzeAsync(ImportAnalysisInput input,
        Func<int, int, CancellationToken, Task> beforeStep, CancellationToken ct);
}

public record CreateImportRequest(string TargetNodeId, string FileName, string Markdown, string? Instructions = null);
public record RetryImportRequest(string? Instructions = null);
public record ImportInstructionRevision(int Version, int Attempt, string Instructions, string InstructionsHash, DateTime CreatedAt);
public record ImportNodeChoice(string Key, bool Included, string Title, string? ExistingNodeId, string? Category = null);
public record ApplyImportRequest(IReadOnlyList<ImportNodeChoice> Nodes);
public record ImportSummary(string Id, string TargetNodeId, string FileName, string Status,
    string Provider, string Model, int CompletedSteps, int TotalSteps, int CharacterCount,
    int LineCount, DateTime CreatedAt, DateTime UpdatedAt, string? Error);
public record ImportDetail(string Id, string TargetNodeId, string FileName, string Status,
    string Provider, string Model, int CompletedSteps, int TotalSteps, int CharacterCount,
    int LineCount, DateTime CreatedAt, DateTime UpdatedAt, string? Error,
    ImportPlan? Plan, IReadOnlyList<string> AppliedNodeIds, string Instructions = "", int InstructionsVersion = 1,
    IReadOnlyList<ImportInstructionRevision>? InstructionsHistory = null);
