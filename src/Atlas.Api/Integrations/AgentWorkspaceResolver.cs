using System.Text.Json;
using Atlas.Api.Campaigns;
using Atlas.Api.Data;
using Atlas.Api.Research;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Api.Integrations;

/// <summary>Full-control actions select a workspace from explicit context, never the
/// browser's selection or a connection's old default. Scoped tools do not use this resolver.</summary>
internal static class AgentWorkspaceResolver
{
    public const string Notice = "Full-control actions use an explicit workspaceId or the workspace owning the supplied campaign, conversation, topic, or other saved resource. Conflicting IDs are rejected. With multiple active workspaces, new or workspace-wide requests require workspaceId. The connection's default remains the scope for legacy tools; changing the browser workspace never retargets a tool.";

    public static async Task<string> ResolveAsync(AtlasDb db, IntegrationGrant grant, string action,
        JsonElement arguments, string? requestedWorkspace, CancellationToken ct)
    {
        var explicitWorkspace = Normalize(requestedWorkspace);
        // Installation operations have no research target. Retain a workspace on
        // their receipt for compatibility, without requiring its continued activity.
        if (IsInstallationAction(action)) return explicitWorkspace ?? grant.WorkspaceId;

        var anchors = new HashSet<(string Kind, string Id)>();
        Collect(arguments, anchors);
        var idKind = action switch
        {
            "workspace.update" or "workspace.archive" or "workspace.restore" => "workspace",
            "campaign.scope" => "scope",
            _ when action.StartsWith("campaign.", StringComparison.Ordinal) => "campaign",
            _ when action.StartsWith("conversation.", StringComparison.Ordinal) || action.StartsWith("memory.", StringComparison.Ordinal)
                || action == "context.preview" => "conversation",
            _ when action.StartsWith("topic.", StringComparison.Ordinal) || action.StartsWith("summary.", StringComparison.Ordinal)
                || action is "note.add" or "knowledge.topic" => "topic",
            _ when action.StartsWith("import.", StringComparison.Ordinal) => "import",
            _ when action.StartsWith("organization.", StringComparison.Ordinal) => "organization",
            _ when action.StartsWith("request.", StringComparison.Ordinal) => "request",
            "proposal.decide" => "proposal", "job.cancel" => "job", "goal.get" => "goal", "tree.undo" => "tree",
            _ => null
        };
        if (idKind is not null) Add(arguments, "id", idKind, anchors);
        // Only declared structural arguments are inspected; content, imported
        // documents, action cards and backup payloads never become routing hints.
        if (Property(arguments, "request") is { ValueKind: JsonValueKind.Object } request) Collect(request, anchors);
        if (action == "workflow.reportExperiment" && Property(arguments, "experiment") is { ValueKind: JsonValueKind.Object } experiment)
            Collect(experiment, anchors);
        if (action == "knowledge.read" && Property(arguments, "arguments") is { ValueKind: JsonValueKind.Object } knowledge)
            Collect(knowledge, anchors);

        var workspaces = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (kind, id) in anchors)
        {
            var owning = await OwningWorkspaceAsync(db, kind, id, ct)
                ?? throw AtlasProblem.NotFound("Saved " + kind + " used to select the workspace");
            workspaces.Add(owning);
        }
        if (workspaces.Count > 1 || (explicitWorkspace is not null && workspaces.Any(id => id != explicitWorkspace)))
            throw AtlasProblem.Conflict("The supplied workspace and saved resource IDs belong to different workspaces. Select one workspace and use only its campaign, conversation, and topic IDs; no action was started.");
        if (explicitWorkspace is not null) return explicitWorkspace;
        if (workspaces.Count == 1) return workspaces.Single();
        var active = await db.Workspaces.AsNoTracking().Where(w => w.ArchivedAt == null).Select(w => w.Id).Take(2).ToListAsync(ct);
        if (active.Count == 1) return active[0];
        if (active.Count == 0) throw AtlasProblem.Conflict("There is no active workspace. Use workspace.list, then explicitly restore or create a workspace before starting research.");
        throw AtlasProblem.Conflict("Choose workspaceId for this request because several Atlas workspaces are available. Use workspace.list to select one, or supply an existing campaign, conversation, or topic ID. No action was started.");
    }

    internal static string? Normalize(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        if (!Guid.TryParse(id, out var value)) throw AtlasProblem.Invalid("Choose an Atlas workspace ID.");
        return value.ToString();
    }

    private static bool IsInstallationAction(string action) => action is "workspace.list" or "workspace.create" or "backup.validate" or "backup.restore" or "context.profiles"
        || action.StartsWith("settings.", StringComparison.Ordinal) || action.StartsWith("provider.", StringComparison.Ordinal)
        || action.StartsWith("graph.", StringComparison.Ordinal);

    private static void Collect(JsonElement args, HashSet<(string Kind, string Id)> anchors)
    {
        foreach (var key in new[] { "nodeId", "scopeNodeId", "parentId", "targetNodeId" }) Add(args, key, "topic", anchors);
        Add(args, "conversationId", "conversation", anchors);
        Add(args, "campaignId", "campaign", anchors);
        Add(args, "scopeId", "scope", anchors);
        Add(args, "retryScopeId", "scope", anchors);
        Add(args, "reportId", "request", anchors);
        Add(args, "proposalId", "proposal", anchors);
        Add(args, "sourceId", "source", anchors);
        Add(args, "findingId", "finding", anchors);
        if (Property(args, "scopeNodeIds") is { ValueKind: JsonValueKind.Array } nodes)
            foreach (var node in nodes.EnumerateArray())
                if (node.ValueKind == JsonValueKind.String && node.GetString() is { Length: > 0 } id) anchors.Add(("topic", id));
    }

    private static void Add(JsonElement args, string key, string kind, HashSet<(string Kind, string Id)> anchors)
    {
        if (Property(args, key) is { ValueKind: JsonValueKind.String } value && value.GetString() is { Length: > 0 } id)
            anchors.Add((kind, id));
    }
    private static JsonElement? Property(JsonElement args, string name) => args.ValueKind != JsonValueKind.Object ? null
        : args.EnumerateObject().Where(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Select(p => (JsonElement?)p.Value).FirstOrDefault();

    private static async Task<string?> OwningWorkspaceAsync(AtlasDb db, string kind, string id, CancellationToken ct) => kind switch
    {
        "workspace" => await db.Workspaces.AsNoTracking().Where(x => x.Id == id).Select(x => x.Id).SingleOrDefaultAsync(ct),
        "topic" => await db.Nodes.AsNoTracking().Where(x => x.Id == id).Select(x => x.WorkspaceId).SingleOrDefaultAsync(ct),
        "conversation" => await db.Conversations.AsNoTracking().Where(x => x.Id == id).Select(x => x.WorkspaceId).SingleOrDefaultAsync(ct),
        "campaign" => await db.Set<ResearchCampaign>().AsNoTracking().Where(x => x.Id == id).Select(x => x.WorkspaceId).SingleOrDefaultAsync(ct),
        "scope" => await (from area in db.Set<CampaignScope>() join campaign in db.Set<ResearchCampaign>() on area.CampaignId equals campaign.Id
            where area.Id == id select campaign.WorkspaceId).SingleOrDefaultAsync(ct),
        "request" => await db.Set<AgentRequest>().AsNoTracking().Where(x => x.Id == id).Select(x => x.WorkspaceId).SingleOrDefaultAsync(ct),
        "goal" => await db.ResearchGoals.AsNoTracking().Where(x => x.Id == id).Select(x => x.WorkspaceId).SingleOrDefaultAsync(ct),
        "tree" => await db.TreeChanges.AsNoTracking().Where(x => x.Id == id).Select(x => x.WorkspaceId).SingleOrDefaultAsync(ct),
        "organization" => await db.OrganizationPreviews.AsNoTracking().Where(x => x.Id == id).Select(x => x.WorkspaceId).SingleOrDefaultAsync(ct),
        "import" => await (from item in db.Imports join node in db.Nodes on item.TargetNodeId equals node.Id where item.Id == id select node.WorkspaceId).SingleOrDefaultAsync(ct),
        "proposal" => await (from item in db.Proposals join node in db.Nodes on item.ParentNodeId equals node.Id where item.Id == id select node.WorkspaceId).SingleOrDefaultAsync(ct),
        "job" => await (from item in db.Jobs join node in db.Nodes on item.NodeId equals node.Id where item.Id == id select node.WorkspaceId).SingleOrDefaultAsync(ct),
        "source" => await (from item in db.Sources join node in db.Nodes on item.NodeId equals node.Id where item.Id == id select node.WorkspaceId).SingleOrDefaultAsync(ct),
        "finding" => await (from item in db.Findings join node in db.Nodes on item.NodeId equals node.Id where item.Id == id select node.WorkspaceId).SingleOrDefaultAsync(ct),
        _ => throw new InvalidOperationException("Unknown workspace anchor kind.")
    };
}
