using Atlas.Api.Data;
using Atlas.Api.Research;
using Atlas.Api.Campaigns;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Api.Workspaces;

/// <summary>Request selection is explicit and never global mutable state. Workers use owning IDs.</summary>
public sealed class WorkspaceScope(AtlasDb db, IHttpContextAccessor http)
{
    private string? delegatedWorkspaceId;
    // Only the authenticated operator dispatcher may bind this request scope.
    // Integration headers never become owner/workspace authority.
    internal void BindForAgent(string workspaceId)
    {
        if (!Guid.TryParse(workspaceId, out var parsed)) throw AtlasProblem.Invalid("Choose a valid workspace ID.");
        var value = parsed.ToString();
        if (delegatedWorkspaceId is not null && delegatedWorkspaceId != value)
            throw new InvalidOperationException("A delegated request cannot change its bound workspace.");
        delegatedWorkspaceId = value;
    }
    public async Task<Workspace?> OptionalAsync(CancellationToken ct, bool allowArchived = false)
    {
        if (delegatedWorkspaceId is not null) return await RequireInWorkspaceAsync(delegatedWorkspaceId, ct, allowArchived);
        var values = http.HttpContext?.Request.Headers["X-Atlas-Workspace"];
        var id = values?.ToString().Trim();
        if (!string.IsNullOrEmpty(id))
        {
            if (values?.Count != 1 || !Guid.TryParse(id, out _)) throw AtlasProblem.Invalid("X-Atlas-Workspace must contain one workspace ID.");
            return await RequireInWorkspaceAsync(id, ct, allowArchived);
        }
        var active = await db.Workspaces.Where(w => w.ArchivedAt == null).OrderBy(w => w.CreatedAt).Take(2).ToListAsync(ct);
        if (active.Count > 1) throw AtlasProblem.Conflict("Choose a workspace with X-Atlas-Workspace before accessing research.");
        return active.Count == 0 ? null : await RequireInWorkspaceAsync(active[0].Id, ct, allowArchived);
    }
    public async Task<Workspace> RequireAsync(CancellationToken ct, bool allowArchived = false) =>
        await OptionalAsync(ct, allowArchived) ?? throw AtlasProblem.NotFound("Workspace");
    public async Task<Workspace> RequireInWorkspaceAsync(string workspaceId, CancellationToken ct, bool allowArchived = false)
    {
        var workspace = await db.Workspaces.FirstOrDefaultAsync(w => w.Id == workspaceId, ct) ?? throw AtlasProblem.NotFound("Workspace");
        if (db.Entry(workspace).State != EntityState.Added) await db.Entry(workspace).ReloadAsync(ct);
        if (!allowArchived && workspace.ArchivedAt is not null) throw AtlasProblem.Conflict("Restore the archived workspace before changing or researching it.");
        return workspace;
    }
    public async Task<ResearchNode> RequireNodeAsync(string id, CancellationToken ct, bool allowArchived = false)
    {
        var workspace = await RequireAsync(ct, allowArchived);
        var node = await db.Nodes.FirstOrDefaultAsync(n => n.Id == id && n.WorkspaceId == workspace.Id, ct) ?? throw AtlasProblem.NotFound("Research topic");
        if (!allowArchived && node.ArchivedAt is not null) throw AtlasProblem.Conflict("Restore this archived topic before changing or researching it.");
        return node;
    }
}

/// <summary>Structural edits wait for an entire workspace's scoped executions to finish.</summary>
public sealed class WorkspaceActivity(AtlasDb db, WorkRuntime runtime)
{
    public async Task EnsureIdleAsync(string workspaceId, CancellationToken ct)
    {
        var ids = db.Nodes.Where(n => n.WorkspaceId == workspaceId).Select(n => n.Id);
        if (runtime.ActiveChats.Any(c => c.Value == workspaceId)
            || await db.Set<Atlas.Api.Conversations.ConversationExecution>().AnyAsync(e => e.WorkspaceId == workspaceId && (e.Status == "queued" || e.Status == "running"), ct)
            || await db.Set<ResearchCampaign>().AnyAsync(c => c.WorkspaceId == workspaceId && (c.Status == "queued" || c.Status == "running"), ct)
            || await db.Jobs.AnyAsync(j => ids.Contains(j.NodeId) && (j.Status == "queued" || j.Status == "running"), ct)
            || await db.Imports.AnyAsync(i => ids.Contains(i.TargetNodeId) && (i.Status == "queued" || i.Status == "analyzing"), ct)
            || await db.OrganizationPreviews.AnyAsync(i => i.WorkspaceId == workspaceId && (i.Status == "queued" || i.Status == "analyzing"), ct))
            throw AtlasProblem.Conflict("Finish or cancel active research, imports, organization previews, and conversations in this workspace before changing its structure.");
    }
}
