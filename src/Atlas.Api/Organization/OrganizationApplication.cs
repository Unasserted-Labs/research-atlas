using System.Text.Json;
using Atlas.Api.Data;
using Atlas.Api.Research;
using Atlas.Api.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Api.Organization;

public sealed class OrganizationApplication(AtlasDb db, WorkRuntime runtime, WorkspaceScope workspaceScope,
    WorkspaceActivity activity, IResearchEngine engine, TreeEditor editor)
{
    public async Task<OrganizationDetail> CreateAsync(CreateOrganizationRequest request, CancellationToken ct)
    {
        var instructions = InputRules.Text(request.Instructions, "Organization preferences", 8000, false);
        var submitted = engine.Info;
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var workspace = await workspaceScope.RequireAsync(ct);
            var target = await workspaceScope.RequireNodeAsync(request.TargetNodeId, ct);
            await activity.EnsureIdleAsync(workspace.Id, ct);
            var current = engine.Info;
            if (!current.Configured || current.Mode != submitted.Mode || current.Model != submitted.Model)
                throw AtlasProblem.Conflict("The selected provider changed or is unavailable. Review model settings before creating a preview.");
            var item = new OrganizationPreview
            {
                WorkspaceId = workspace.Id, TargetNodeId = target.Id, StructureVersion = workspace.StructureVersion,
                Provider = current.Mode, Model = current.Model, Instructions = instructions
            };
            db.OrganizationPreviews.Add(item); await db.SaveChangesAsync(ct);
            return OrganizationRules.Detail(item);
        }
        finally { runtime.Writes.Release(); }
    }

    public async Task<IReadOnlyList<OrganizationDetail>> ListAsync(string? nodeId, CancellationToken ct)
    {
        var workspace = await workspaceScope.RequireAsync(ct, allowArchived: true);
        HashSet<string>? ids = null;
        if (nodeId is not null)
        {
            await workspaceScope.RequireNodeAsync(nodeId, ct, allowArchived: true);
            var nodes = await db.Nodes.AsNoTracking().Where(n => n.WorkspaceId == workspace.Id).ToListAsync(ct);
            ids = ContextBuilder.Descendants(nodes, nodeId).Select(n => n.Id).ToHashSet();
        }
        var previews = await db.OrganizationPreviews.AsNoTracking().Where(p => p.WorkspaceId == workspace.Id).OrderByDescending(p => p.CreatedAt).ToListAsync(ct);
        return previews.Where(p => ids is null || ids.Contains(p.TargetNodeId)).Select(OrganizationRules.Detail).ToArray();
    }

    public async Task<OrganizationDetail> DetailAsync(string id, CancellationToken ct) => OrganizationRules.Detail(await RequireAsync(id, ct, allowArchived: true));

    public async Task<OrganizationDetail> CancelAsync(string id, CancellationToken ct)
    {
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var item = await RequireAsync(id, ct);
            if (item.Status is "queued" or "analyzing" or "ready")
            {
                item.Status = "cancelled"; item.UpdatedAt = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
                if (runtime.Running.TryGetValue(OrganizationWorker.ExecutionKey(item.Id), out var running)) running.Cancel();
            }
            else if (item.Status == "applied") throw AtlasProblem.Conflict("This organization was applied. Use its undo action to restore the prior structure.");
            return OrganizationRules.Detail(item);
        }
        finally { runtime.Writes.Release(); }
    }

    public async Task<OrganizationDetail> ApplyAsync(string id, ApplyOrganizationRequest request, CancellationToken ct)
    {
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var item = await RequireAsync(id, ct);
            if (item.Status == "applied") return OrganizationRules.Detail(item);
            if (item.Status != "ready") throw AtlasProblem.Conflict("Wait for the organization preview to be ready before applying it.");
            var workspace = await workspaceScope.RequireAsync(ct);
            if (workspace.StructureVersion != item.StructureVersion)
                throw AtlasProblem.Conflict("The research structure changed after this preview was created. Generate a fresh preview before applying edits.");
            var plan = OrganizationRules.Detail(item).Plan ?? throw AtlasProblem.Invalid("The saved organization preview is missing its plan.");
            var input = await InputAsync(db, item, ct);
            plan = OrganizationRules.Validate(plan, input);
            if (request.IncludedNewNodeKeys is null || request.IncludedNodeIds is null)
                throw AtlasProblem.Invalid("Specify the reviewed new parent keys and changed node IDs.");
            var newKeys = request.IncludedNewNodeKeys.ToHashSet(StringComparer.Ordinal);
            var changedIds = request.IncludedNodeIds.ToHashSet(StringComparer.Ordinal);
            if (newKeys.Count != request.IncludedNewNodeKeys.Count || changedIds.Count != request.IncludedNodeIds.Count ||
                newKeys.Any(k => plan.NewNodes.All(n => n.Key != k)) || changedIds.Any(k => plan.Changes.All(n => n.NodeId != k)))
                throw AtlasProblem.Invalid("The reviewed selections do not match this organization preview.");
            var chosen = plan with
            {
                NewNodes = plan.NewNodes.Where(n => newKeys.Contains(n.Key)).ToArray(),
                Changes = plan.Changes.Where(n => changedIds.Contains(n.NodeId)).ToArray()
            };
            chosen = OrganizationRules.Validate(chosen, input);
            if (chosen.NewNodes.Count + chosen.Changes.Count == 0) throw AtlasProblem.Invalid("Select at least one reviewed structural change.");
            var operations = new List<TreeEditOperation>();
            var created = chosen.NewNodes.ToDictionary(n => n.Key);
            var appended = new HashSet<string>();
            void AppendNew(string key)
            {
                if (appended.Contains(key)) return;
                var node = created[key];
                if (created.ContainsKey(node.ParentRef)) AppendNew(node.ParentRef);
                operations.Add(new("create", Key: node.Key,
                    ParentId: created.ContainsKey(node.ParentRef) ? null : node.ParentRef,
                    ParentKey: created.ContainsKey(node.ParentRef) ? node.ParentRef : null,
                    Title: node.Title, Question: node.Question, Category: node.Category));
                appended.Add(key);
            }
            foreach (var node in chosen.NewNodes) AppendNew(node.Key);
            foreach (var change in chosen.Changes)
            {
                if (change.ParentRef != change.PreviousParentId)
                    operations.Add(new("move", NodeId: change.NodeId,
                        ParentId: change.ParentRef is not null && !created.ContainsKey(change.ParentRef) ? change.ParentRef : null,
                        ParentKey: change.ParentRef is not null && created.ContainsKey(change.ParentRef) ? change.ParentRef : null));
                if (change.Category != change.PreviousCategory) operations.Add(new("update", NodeId: change.NodeId, Category: change.Category));
            }
            var result = await editor.ApplyUnderGateAsync(workspace.Id,
                new(item.StructureVersion, operations, "Reviewed organization preview " + item.Id), ct);
            item.Status = "applied"; item.HistoryId = result.AuditId; item.AppliedStructureVersion = result.StructureVersion; item.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            return OrganizationRules.Detail(item);
        }
        finally { runtime.Writes.Release(); }
    }

    public async Task<OrganizationDetail> UndoAsync(string id, CancellationToken ct)
    {
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var item = await RequireAsync(id, ct);
            if (item.Status == "undone") return OrganizationRules.Detail(item);
            if (item.Status != "applied" || item.HistoryId is null || item.AppliedStructureVersion is null)
                throw AtlasProblem.Conflict("Only an applied organization preview has a structural undo record.");
            await editor.UndoUnderGateAsync(item.WorkspaceId, item.HistoryId, item.AppliedStructureVersion.Value, ct);
            item.Status = "undone"; item.UpdatedAt = DateTime.UtcNow; await db.SaveChangesAsync(ct);
            return OrganizationRules.Detail(item);
        }
        finally { runtime.Writes.Release(); }
    }

    private async Task<OrganizationPreview> RequireAsync(string id, CancellationToken ct, bool allowArchived = false)
    {
        var workspace = await workspaceScope.RequireAsync(ct, allowArchived);
        var preview = await db.OrganizationPreviews.FirstOrDefaultAsync(p => p.Id == id && p.WorkspaceId == workspace.Id, ct)
            ?? throw AtlasProblem.NotFound("Organization preview");
        await workspaceScope.RequireNodeAsync(preview.TargetNodeId, ct, allowArchived);
        return preview;
    }

    internal static async Task<OrganizationAnalysisInput> InputAsync(AtlasDb db, OrganizationPreview item, CancellationToken ct)
    {
        var all = await db.Nodes.AsNoTracking().Where(n => n.WorkspaceId == item.WorkspaceId && n.ArchivedAt == null).Include(n => n.Findings).ToListAsync(ct);
        if (all.All(n => n.Id != item.TargetNodeId)) throw AtlasProblem.Conflict("The selected organization target is archived or unavailable.");
        var nodes = ContextBuilder.Descendants(all, item.TargetNodeId);
        return new(item.TargetNodeId, item.Instructions, nodes.Select(n => new OrganizationExistingNode(n.Id, n.ParentId,
            n.Title, n.Question, n.Summary, n.Category, n.Findings.GroupBy(f => f.Kind).ToDictionary(g => g.Key, g => g.Count()))).ToArray());
    }
}

public static class OrganizationExtensions
{
    public static IServiceCollection AddOrganization(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddScoped<OrganizationApplication>(); services.AddSingleton<IOrganizationPlanner, OrganizationPlanner>();
        if (!configuration.GetValue("Organizations:DisableWorker", configuration.GetValue("Research:DisableWorker", false)))
            services.AddHostedService<OrganizationWorker>();
        return services;
    }
    public static WebApplication MapOrganizationEndpoints(this WebApplication app)
    {
        app.MapPost("/api/organization", (CreateOrganizationRequest request, OrganizationApplication application, CancellationToken ct) => application.CreateAsync(request, ct));
        app.MapGet("/api/organization", (string? nodeId, OrganizationApplication application, CancellationToken ct) => application.ListAsync(nodeId, ct));
        app.MapGet("/api/organization/{id}", (string id, OrganizationApplication application, CancellationToken ct) => application.DetailAsync(id, ct));
        app.MapPost("/api/organization/{id}/apply", (string id, ApplyOrganizationRequest request, OrganizationApplication application, CancellationToken ct) => application.ApplyAsync(id, request, ct));
        app.MapPost("/api/organization/{id}/cancel", (string id, OrganizationApplication application, CancellationToken ct) => application.CancelAsync(id, ct));
        app.MapPost("/api/organization/{id}/undo", (string id, OrganizationApplication application, CancellationToken ct) => application.UndoAsync(id, ct));
        return app;
    }
}
