namespace Atlas.Api.Data;

public sealed class NodeRelation
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string WorkspaceId { get; set; } = "";
    public string FromNodeId { get; set; } = "";
    public string ToNodeId { get; set; } = "";
    public string Kind { get; set; } = "relatedTo";
    public string Notes { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? ArchivedAt { get; set; }
}

public sealed class EvidenceLink
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string WorkspaceId { get; set; } = "";
    public string NodeId { get; set; } = "";
    public string? FindingId { get; set; }
    public string? SourceId { get; set; }
    public string Notes { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? ArchivedAt { get; set; }
}

public sealed class TreeChange
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string WorkspaceId { get; set; } = "";
    public string Kind { get; set; } = "edit";
    public string Reason { get; set; } = "";
    public long BeforeVersion { get; set; }
    public long AfterVersion { get; set; }
    public string BeforeJson { get; set; } = "";
    public string AfterJson { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? UndoneAt { get; set; }
}
