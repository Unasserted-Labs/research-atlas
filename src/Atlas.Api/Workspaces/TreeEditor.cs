using System.Text.Json;
using Atlas.Api.Data;
using Atlas.Api.Research;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Api.Workspaces;

public record TreeNodeState(string Id, string? ParentId, string Title, string Question, string Category,
    int Depth, DateTime? ArchivedAt, string BudgetRootId);
public record TreeSnapshot(IReadOnlyList<TreeNodeState> Nodes, IReadOnlyList<NodeRelation> Relations, IReadOnlyList<EvidenceLink> EvidenceLinks);

/// <summary>One validator for manual changes and reviewed organization plans. UnderGate methods
/// stage only: callers hold WorkRuntime.Writes and commit their plan and tree in one SaveChanges.</summary>
public sealed class TreeEditor(AtlasDb db, WorkRuntime runtime, WorkspaceScope selection, WorkspaceActivity activity, ResearchLimits limits)
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<TreeEditResult> ApplyAsync(string workspaceId, TreeEditBatch request, CancellationToken ct)
    {
        await runtime.Writes.WaitAsync(ct);
        try { var result = await ApplyUnderGateAsync(workspaceId, request, ct); await db.SaveChangesAsync(ct); return result; }
        finally { runtime.Writes.Release(); }
    }

    public async Task<TreeEditResult> ApplyUnderGateAsync(string workspaceId, TreeEditBatch request, CancellationToken ct)
    {
        var workspace = await selection.RequireInWorkspaceAsync(workspaceId, ct);
        await db.Entry(workspace).ReloadAsync(ct);
        if (workspace.StructureVersion != request.ExpectedVersion) throw AtlasProblem.Conflict("The research structure changed. Refresh and review these changes again.");
        if (request.Operations is null || request.Operations.Count is < 1 or > 500) throw AtlasProblem.Invalid("Supply between 1 and 500 tree operations.");
        var reason = InputRules.Text(request.Reason ?? "Research structure changed", "Reason", 2000);
        await activity.EnsureIdleAsync(workspaceId, ct);
        var before = await SnapshotAsync(workspaceId, ct);
        var nodes = before.Nodes.ToDictionary(n => n.Id);
        var relations = before.Relations.Select(Clone).ToList();
        var links = before.EvidenceLinks.Select(Clone).ToList();
        var created = new Dictionary<string, ResearchNode>(StringComparer.Ordinal);
        var now = DateTime.UtcNow;
        TreeNodeState Require(string? id, bool archived = false)
        {
            if (id is null || !nodes.TryGetValue(id, out var node)) throw AtlasProblem.NotFound("Research topic in this workspace");
            if (!archived && node.ArchivedAt is not null) throw AtlasProblem.Conflict("Restore the archived topic first.");
            return node;
        }
        string Parent(TreeEditOperation operation)
        {
            if (operation.ParentId is not null && operation.ParentKey is not null) throw AtlasProblem.Invalid("Choose a parent ID or a newly created parent key, not both.");
            if (operation.ParentKey is not null) return created.TryGetValue(operation.ParentKey, out var parent) ? parent.Id : throw AtlasProblem.Invalid("A new parent key was not found.");
            return operation.ParentId ?? workspace.RootNodeId;
        }
        var pending = request.Operations.Where(o => o.Kind == "create").ToList();
        while (pending.Count > 0)
        {
            var progressed = false;
            foreach (var operation in pending.ToArray())
            {
                if (operation.ParentKey is not null && !created.ContainsKey(operation.ParentKey)) continue;
                var key = InputRules.Text(operation.Key, "New node key", 160);
                if (created.ContainsKey(key)) throw AtlasProblem.Invalid("New node keys must be unique.");
                var parent = Require(Parent(operation));
                var title = InputRules.Text(operation.Title, "Title", 160);
                var node = new ResearchNode { WorkspaceId = workspaceId, ParentId = parent.Id, Title = title,
                    Question = InputRules.Text(operation.Question ?? $"Organize research about {title}.", "Question", 8000),
                    Summary = InputRules.Text(operation.Summary, "Summary", 12000, false),
                    Category = Category(operation.Category ?? "topic"), Depth = parent.Depth + 1 };
                node.BudgetRootId = parent.Id == workspace.RootNodeId ? node.Id : parent.BudgetRootId;
                created.Add(key, node); nodes.Add(node.Id, State(node)); pending.Remove(operation); progressed = true;
            }
            if (!progressed) throw AtlasProblem.Invalid("New parent keys are missing or contain a cycle.");
        }
        foreach (var operation in request.Operations.Where(o => o.Kind != "create"))
        {
            if (operation.Kind is "update" or "move" or "archive" or "restore")
            {
                var node = Require(operation.NodeId, operation.Kind == "restore");
                if (node.Id == workspace.RootNodeId) throw AtlasProblem.Invalid("The workspace root cannot be moved, renamed, or archived as a topic.");
                switch (operation.Kind)
                {
                    case "update":
                        nodes[node.Id] = node with { Title = operation.Title is null ? node.Title : InputRules.Text(operation.Title, "Title", 160),
                            Question = operation.Question is null ? node.Question : InputRules.Text(operation.Question, "Question", 8000),
                            Category = operation.Category is null ? node.Category : Category(operation.Category) }; break;
                    case "move": nodes[node.Id] = node with { ParentId = Require(Parent(operation)).Id }; break;
                    case "archive":
                    case "restore":
                        foreach (var descendant in Descendants(nodes.Values, node.Id))
                            nodes[descendant.Id] = descendant with { ArchivedAt = operation.Kind == "archive" ? descendant.ArchivedAt ?? now : null };
                        break;
                }
            }
            else if (operation.Kind == "addRelation")
            {
                var from = Require(operation.NodeId); var to = Require(operation.TargetNodeId);
                if (from.Id == to.Id || !TreeRules.RelationKinds.Contains(operation.RelationKind ?? "")) throw AtlasProblem.Invalid("Choose distinct topics and a supported relation kind.");
                if (!relations.Any(r => r.ArchivedAt is null && r.FromNodeId == from.Id && r.ToNodeId == to.Id && r.Kind == operation.RelationKind))
                    relations.Add(new() { WorkspaceId = workspaceId, FromNodeId = from.Id, ToNodeId = to.Id, Kind = operation.RelationKind!, Notes = InputRules.Text(operation.Notes, "Notes", 4000, false) });
            }
            else if (operation.Kind == "removeRelation")
            {
                var relation = relations.SingleOrDefault(r => r.Id == operation.LinkId) ?? throw AtlasProblem.NotFound("Relation"); relation.ArchivedAt ??= now;
            }
            else if (operation.Kind == "linkEvidence")
            {
                var target = Require(operation.NodeId);
                if ((operation.FindingId is null) == (operation.SourceId is null)) throw AtlasProblem.Invalid("Link exactly one original finding or source.");
                string? owner = operation.FindingId is not null
                    ? await db.Findings.Where(f => f.Id == operation.FindingId).Select(f => f.NodeId).SingleOrDefaultAsync(ct)
                    : await db.Sources.Where(s => s.Id == operation.SourceId).Select(s => s.NodeId).SingleOrDefaultAsync(ct);
                Require(owner);
                if (!links.Any(l => l.ArchivedAt is null && l.NodeId == target.Id && l.FindingId == operation.FindingId && l.SourceId == operation.SourceId))
                    links.Add(new() { WorkspaceId = workspaceId, NodeId = target.Id, FindingId = operation.FindingId, SourceId = operation.SourceId, Notes = InputRules.Text(operation.Notes, "Notes", 4000, false) });
            }
            else if (operation.Kind == "unlinkEvidence")
            {
                var link = links.SingleOrDefault(l => l.Id == operation.LinkId) ?? throw AtlasProblem.NotFound("Evidence link"); link.ArchivedAt ??= now;
            }
            else throw AtlasProblem.Invalid("Unknown tree operation.");
        }
        ValidateTree(workspace, nodes);
        var after = new TreeSnapshot(nodes.Values.ToArray(), relations, links);
        await StageAsync(workspaceId, after, ct, created.Values);
        var audit = Audit(workspace, before, after, "edit", reason);
        return new(audit.Id, workspace.StructureVersion, created.ToDictionary(x => x.Key, x => x.Value.Id));
    }

    public async Task<TreeEditResult> UndoAsync(string workspaceId, string auditId, long expectedVersion, CancellationToken ct)
    {
        await runtime.Writes.WaitAsync(ct);
        try { var result = await UndoUnderGateAsync(workspaceId, auditId, expectedVersion, ct); await db.SaveChangesAsync(ct); return result; }
        finally { runtime.Writes.Release(); }
    }

    public async Task<TreeEditResult> UndoUnderGateAsync(string workspaceId, string auditId, long expectedVersion, CancellationToken ct)
    {
        var workspace = await selection.RequireInWorkspaceAsync(workspaceId, ct);
        await db.Entry(workspace).ReloadAsync(ct);
        var original = await db.TreeChanges.SingleOrDefaultAsync(t => t.Id == auditId && t.WorkspaceId == workspaceId, ct) ?? throw AtlasProblem.NotFound("History entry");
        if (original.UndoneAt is not null || original.Kind == "undo" || workspace.StructureVersion != expectedVersion || original.AfterVersion != expectedVersion)
            throw AtlasProblem.Conflict("Only the most recent unchanged structural edit can be undone. Refresh the history first.");
        await activity.EnsureIdleAsync(workspaceId, ct);
        var before = await SnapshotAsync(workspaceId, ct);
        var old = JsonSerializer.Deserialize<TreeSnapshot>(original.BeforeJson, Json) ?? throw AtlasProblem.Invalid("The saved undo record is invalid.");
        var states = old.Nodes.ToDictionary(n => n.Id);
        foreach (var node in before.Nodes.Where(n => !states.ContainsKey(n.Id))) states.Add(node.Id, node with { ArchivedAt = DateTime.UtcNow });
        ValidateTree(workspace, states);
        var relations = old.Relations.Select(Clone).ToList(); var links = old.EvidenceLinks.Select(Clone).ToList();
        relations.AddRange(before.Relations.Where(r => relations.All(x => x.Id != r.Id)).Select(r => { var copy = Clone(r); copy.ArchivedAt = DateTime.UtcNow; return copy; }));
        links.AddRange(before.EvidenceLinks.Where(l => links.All(x => x.Id != l.Id)).Select(l => { var copy = Clone(l); copy.ArchivedAt = DateTime.UtcNow; return copy; }));
        var after = new TreeSnapshot(states.Values.ToArray(), relations, links);
        await StageAsync(workspaceId, after, ct);
        original.UndoneAt = DateTime.UtcNow;
        var undoReason = $"Undo: {original.Reason}";
        var audit = Audit(workspace, before, after, "undo", undoReason.Length > 2000 ? undoReason[..2000] : undoReason);
        return new(audit.Id, workspace.StructureVersion, new Dictionary<string, string>());
    }

    public async Task<IReadOnlyList<TreeHistoryEntry>> HistoryAsync(string workspaceId, CancellationToken ct)
    {
        var workspace = await selection.RequireInWorkspaceAsync(workspaceId, ct, true);
        return await db.TreeChanges.AsNoTracking().Where(t => t.WorkspaceId == workspaceId).OrderByDescending(t => t.AfterVersion).Take(200)
            .Select(t => new TreeHistoryEntry(t.Id, t.Kind, t.Reason, t.BeforeVersion, t.AfterVersion, t.CreatedAt, t.UndoneAt,
                t.Kind != "undo" && t.UndoneAt == null && t.AfterVersion == workspace.StructureVersion && workspace.ArchivedAt == null)).ToListAsync(ct);
    }

    private async Task<TreeSnapshot> SnapshotAsync(string workspaceId, CancellationToken ct) => new(
        (await db.Nodes.AsNoTracking().Where(n => n.WorkspaceId == workspaceId).ToListAsync(ct)).Select(State).ToArray(),
        await db.NodeRelations.AsNoTracking().Where(r => r.WorkspaceId == workspaceId).ToListAsync(ct),
        await db.EvidenceLinks.AsNoTracking().Where(l => l.WorkspaceId == workspaceId).ToListAsync(ct));

    private void ValidateTree(Workspace workspace, Dictionary<string, TreeNodeState> nodes)
    {
        if (nodes.Count > limits.MaxNodes) throw AtlasProblem.Conflict($"This workspace allows at most {limits.MaxNodes} research nodes, including archived topics.");
        if (!nodes.TryGetValue(workspace.RootNodeId, out var root) || root.ParentId is not null || root.ArchivedAt is not null) throw AtlasProblem.Invalid("The workspace root must remain intact.");
        foreach (var node in nodes.Values.ToArray())
        {
            Category(node.Category);
            var seen = new HashSet<string>(); var cursor = node; var depth = 0;
            while (cursor.Id != root.Id)
            {
                if (!seen.Add(cursor.Id) || cursor.ParentId is null || !nodes.TryGetValue(cursor.ParentId, out var parent)) throw AtlasProblem.Invalid("Every topic must have one workspace parent and no cycles.");
                if (cursor.ArchivedAt is null && parent.ArchivedAt is not null) throw AtlasProblem.Conflict("An active topic cannot be placed under an archived topic. Restore the parent first.");
                cursor = parent; depth++;
            }
            if (depth > limits.MaxDepth) throw AtlasProblem.Conflict($"The resulting subtree would exceed {limits.MaxDepth} research levels.");
            nodes[node.Id] = node with { Depth = depth };
        }
    }

    private async Task StageAsync(string workspaceId, TreeSnapshot snapshot, CancellationToken ct, IEnumerable<ResearchNode>? added = null)
    {
        var scopeIds = snapshot.Nodes.Select(n => n.Id).ToHashSet();
        if (snapshot.Relations.Any(r => r.WorkspaceId != workspaceId || !scopeIds.Contains(r.FromNodeId) || !scopeIds.Contains(r.ToNodeId)
                || r.FromNodeId == r.ToNodeId || !TreeRules.RelationKinds.Contains(r.Kind))
            || snapshot.EvidenceLinks.Any(l => l.WorkspaceId != workspaceId || !scopeIds.Contains(l.NodeId) || (l.FindingId is null) == (l.SourceId is null)))
            throw AtlasProblem.Invalid("The saved structural change contains an invalid or cross-workspace association.");
        var findingIds = snapshot.EvidenceLinks.Where(l => l.FindingId != null).Select(l => l.FindingId!).Distinct().ToArray();
        var sourceIds = snapshot.EvidenceLinks.Where(l => l.SourceId != null).Select(l => l.SourceId!).Distinct().ToArray();
        var ownedIds = scopeIds.ToArray();
        if (await db.Findings.CountAsync(f => findingIds.Contains(f.Id) && ownedIds.Contains(f.NodeId), ct) != findingIds.Length
            || await db.Sources.CountAsync(s => sourceIds.Contains(s.Id) && ownedIds.Contains(s.NodeId), ct) != sourceIds.Length)
            throw AtlasProblem.Invalid("The saved structural change references evidence outside this workspace.");
        foreach (var node in added ?? []) db.Nodes.Add(node);
        var current = (await db.Nodes.Where(n => n.WorkspaceId == workspaceId).ToListAsync(ct)).Concat(db.Nodes.Local.Where(n => n.WorkspaceId == workspaceId)).DistinctBy(n => n.Id).ToDictionary(n => n.Id);
        foreach (var state in snapshot.Nodes)
        {
            var node = current[state.Id];
            node.ParentId = state.ParentId; node.Title = state.Title; node.Question = state.Question; node.Category = state.Category;
            node.Depth = state.Depth; node.ArchivedAt = state.ArchivedAt; node.UpdatedAt = DateTime.UtcNow;
            // BudgetRootId is deliberately never updated by reparenting or undo.
        }
        var relations = await db.NodeRelations.Where(r => r.WorkspaceId == workspaceId).ToDictionaryAsync(r => r.Id, ct);
        foreach (var relation in snapshot.Relations)
            if (relations.TryGetValue(relation.Id, out var existing)) db.Entry(existing).CurrentValues.SetValues(relation); else db.NodeRelations.Add(relation);
        var links = await db.EvidenceLinks.Where(l => l.WorkspaceId == workspaceId).ToDictionaryAsync(l => l.Id, ct);
        foreach (var link in snapshot.EvidenceLinks)
            if (links.TryGetValue(link.Id, out var existing)) db.Entry(existing).CurrentValues.SetValues(link); else db.EvidenceLinks.Add(link);
    }
    private TreeChange Audit(Workspace workspace, TreeSnapshot before, TreeSnapshot after, string kind, string? reason)
    {
        var audit = new TreeChange { WorkspaceId = workspace.Id, Kind = kind, Reason = InputRules.Text(reason ?? "Research structure changed", "Reason", 2000),
            BeforeVersion = workspace.StructureVersion, AfterVersion = ++workspace.StructureVersion,
            BeforeJson = JsonSerializer.Serialize(before, Json), AfterJson = JsonSerializer.Serialize(after, Json) };
        db.TreeChanges.Add(audit); return audit;
    }
    private static string Category(string value) => TreeRules.Categories.Contains(value) ? value : throw AtlasProblem.Invalid("Unsupported topic category.");
    private static TreeNodeState State(ResearchNode n) => new(n.Id, n.ParentId, n.Title, n.Question, n.Category, n.Depth, n.ArchivedAt, n.BudgetRootId);
    private static T Clone<T>(T item) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(item, Json), Json)!;
    private static IReadOnlyList<TreeNodeState> Descendants(IEnumerable<TreeNodeState> values, string root)
    {
        var nodes = values.ToArray(); var pending = new Queue<string>(); var seen = new HashSet<string>(); var result = new List<TreeNodeState>(); pending.Enqueue(root);
        while (pending.TryDequeue(out var id)) { if (!seen.Add(id)) continue; var node = nodes.Single(n => n.Id == id); result.Add(node); foreach (var child in nodes.Where(n => n.ParentId == id)) pending.Enqueue(child.Id); }
        return result;
    }
}
