namespace Atlas.Api.Workspaces;

public record TreeEditOperation(string Kind, string? NodeId = null, string? Key = null,
    string? ParentId = null, string? ParentKey = null, string? Title = null, string? Question = null,
    string? Summary = null, string? Category = null, string? TargetNodeId = null, string? RelationKind = null,
    string? FindingId = null, string? SourceId = null, string? LinkId = null, string? Notes = null);
public record TreeEditBatch(long ExpectedVersion, IReadOnlyList<TreeEditOperation> Operations, string? Reason = null);
public record TreeEditResult(string AuditId, long StructureVersion, IReadOnlyDictionary<string, string> CreatedNodeIds);
public record TreeHistoryEntry(string Id, string Kind, string Reason, long BeforeVersion, long AfterVersion,
    DateTime CreatedAt, DateTime? UndoneAt, bool CanUndo);
public record CreateWorkspaceRequest(string Name, string? Instructions = null, bool SeedExample = false);
public record RenameWorkspaceRequest(string Name, string? Instructions = null);
public record VersionRequest(long ExpectedVersion);
public record MoveNodeRequest(string ParentId, long ExpectedVersion);
public record AddRelationRequest(string FromNodeId, string ToNodeId, string Kind, long ExpectedVersion, string? Notes = null);
public record AddEvidenceLinkRequest(string NodeId, long ExpectedVersion, string? FindingId = null, string? SourceId = null, string? Notes = null);
public record AddNoteRequest(string Text, string Kind = "finding", IReadOnlyList<string>? SourceIds = null);

public static class TreeRules
{
    public static readonly HashSet<string> Categories = ["topic", "domain", "problem", "methodFamily", "method", "investigation"];
    public static readonly HashSet<string> RelationKinds = ["relatedTo", "supports", "contradicts", "usesMethod", "dependsOn", "alternativeTo", "refines", "derivedFrom"];
    public static readonly HashSet<string> NoteKinds = ["finding", "hypothesis", "decision", "rejectedApproach", "openQuestion", "contradiction", "nextStep", "experiment", "benchmark", "paper"];
}
