namespace Atlas.Api.Organization;

public sealed class OrganizationPreview
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string WorkspaceId { get; set; } = "";
    public string TargetNodeId { get; set; } = "";
    public long StructureVersion { get; set; }
    public string Status { get; set; } = "queued";
    public string Provider { get; set; } = "";
    public string Model { get; set; } = "";
    public string Instructions { get; set; } = "";
    public string? PlanJson { get; set; }
    public string? Error { get; set; }
    public string? HistoryId { get; set; }
    public long? AppliedStructureVersion { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

public record OrganizationNewNode(string Key, string ParentRef, string Title, string Question,
    string Category, string Rationale);
public record OrganizationChange(string NodeId, string? ParentRef, string Category, string Rationale,
    string? PreviousParentId = null, string? PreviousCategory = null);
public record OrganizationPlan(string Summary, IReadOnlyList<OrganizationNewNode> NewNodes,
    IReadOnlyList<OrganizationChange> Changes, IReadOnlyList<string> Warnings);
public record OrganizationExistingNode(string Id, string? ParentId, string Title, string Question,
    string Summary, string Category, IReadOnlyDictionary<string, int> EvidenceKinds);
public record OrganizationAnalysisInput(string TargetNodeId, string Instructions,
    IReadOnlyList<OrganizationExistingNode> Nodes);
public interface IOrganizationPlanner
{
    Task<OrganizationPlan> AnalyzeAsync(OrganizationAnalysisInput input,
        Func<CancellationToken, Task> beforeCall, CancellationToken ct);
}
public record CreateOrganizationRequest(string TargetNodeId, string? Instructions = null);
public record ApplyOrganizationRequest(IReadOnlyList<string> IncludedNewNodeKeys, IReadOnlyList<string> IncludedNodeIds);
public record OrganizationDetail(string Id, string WorkspaceId, string TargetNodeId, string Status,
    string Provider, string Model, long StructureVersion, DateTime CreatedAt, DateTime UpdatedAt,
    string? Error, string? HistoryId, long? AppliedStructureVersion, OrganizationPlan? Plan);
