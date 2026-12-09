using Atlas.Api.Data;
using Atlas.Api.Research;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Api.Workspaces;

public sealed class WorkspaceApplication(AtlasDb db, WorkRuntime runtime, WorkspaceScope selection, WorkspaceActivity activity)
{
    public Task<List<Workspace>> ListAsync(CancellationToken ct) => db.Workspaces.AsNoTracking().OrderBy(w => w.CreatedAt).ToListAsync(ct);
    public async Task<Workspace> CreateAsync(CreateWorkspaceRequest request, CancellationToken ct)
    {
        await runtime.Writes.WaitAsync(ct);
        try { var workspace = StageCreate(db, request); await db.SaveChangesAsync(ct); return workspace; }
        finally { runtime.Writes.Release(); }
    }
    public static Workspace StageCreate(AtlasDb db, CreateWorkspaceRequest request)
    {
        var workspace = new Workspace { Name = InputRules.Text(request.Name, "Workspace name", 120), Instructions = InputRules.Text(request.Instructions, "Instructions", 8000, false) };
        var root = new ResearchNode { WorkspaceId = workspace.Id, Title = workspace.Name, Kind = "workspace", Category = "domain",
            Question = "All research in this workspace", Summary = "Select a research topic to explore its findings and continue a scoped conversation." };
        root.BudgetRootId = root.Id; workspace.RootNodeId = root.Id;
        db.Workspaces.Add(workspace); db.Nodes.Add(root);
        if (request.SeedExample) AtlasApplication.SeedExample(db, root);
        return workspace;
    }
    public async Task<Workspace> RenameAsync(string id, RenameWorkspaceRequest request, CancellationToken ct)
    {
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var workspace = await selection.RequireInWorkspaceAsync(id, ct);
            await activity.EnsureIdleAsync(id, ct);
            workspace.Name = InputRules.Text(request.Name, "Workspace name", 120);
            if (request.Instructions is not null) workspace.Instructions = InputRules.Text(request.Instructions, "Instructions", 8000, false);
            var root = await db.Nodes.SingleAsync(n => n.Id == workspace.RootNodeId, ct);
            root.Title = workspace.Name; root.UpdatedAt = DateTime.UtcNow; workspace.StructureVersion++;
            await db.SaveChangesAsync(ct); return workspace;
        }
        finally { runtime.Writes.Release(); }
    }
    public async Task<Workspace> ArchiveAsync(string id, bool archive, CancellationToken ct)
    {
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var workspace = await selection.RequireInWorkspaceAsync(id, ct, true);
            await activity.EnsureIdleAsync(id, ct);
            if ((workspace.ArchivedAt is not null) != archive)
            { workspace.ArchivedAt = archive ? DateTime.UtcNow : null; workspace.StructureVersion++; await db.SaveChangesAsync(ct); }
            return workspace;
        }
        finally { runtime.Writes.Release(); }
    }
    public async Task<Finding> AddNoteAsync(string id, AddNoteRequest request, CancellationToken ct)
    {
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var node = await selection.RequireNodeAsync(id, ct);
            if (!TreeRules.NoteKinds.Contains(request.Kind)) throw AtlasProblem.Invalid("Unsupported note kind.");
            var sources = (request.SourceIds ?? []).Distinct().ToArray();
            if (sources.Length > 50) throw AtlasProblem.Invalid("A note may cite at most 50 saved sources.");
            var ids = db.Nodes.Where(n => n.WorkspaceId == node.WorkspaceId && n.ArchivedAt == null).Select(n => n.Id);
            if (await db.Sources.CountAsync(s => sources.Contains(s.Id) && ids.Contains(s.NodeId), ct) != sources.Length) throw AtlasProblem.Invalid("Every cited source must belong to an active topic in this workspace.");
            var finding = new Finding { NodeId = id, Kind = request.Kind, Text = "User note, unverified: " + InputRules.Text(request.Text, "Note", 16000), SourceIds = sources, Confidence = "low" };
            db.Findings.Add(finding); await db.SaveChangesAsync(ct); return finding;
        }
        finally { runtime.Writes.Release(); }
    }
}

public static class WorkspaceEndpoints
{
    public static IServiceCollection AddWorkspaces(this IServiceCollection services)
    {
        services.AddHttpContextAccessor(); services.AddScoped<WorkspaceScope>(); services.AddScoped<WorkspaceActivity>();
        services.AddScoped<WorkspaceApplication>(); services.AddScoped<TreeEditor>(); return services;
    }
    public static IEndpointRouteBuilder MapWorkspaceEndpoints(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/workspaces", (WorkspaceApplication app, CancellationToken ct) => app.ListAsync(ct));
        routes.MapPost("/api/workspaces", (CreateWorkspaceRequest request, WorkspaceApplication app, CancellationToken ct) => app.CreateAsync(request, ct));
        routes.MapPatch("/api/workspaces/{id}", (string id, RenameWorkspaceRequest request, WorkspaceApplication app, CancellationToken ct) => app.RenameAsync(id, request, ct));
        routes.MapPost("/api/workspaces/{id}/archive", (string id, WorkspaceApplication app, CancellationToken ct) => app.ArchiveAsync(id, true, ct));
        routes.MapPost("/api/workspaces/{id}/restore", (string id, WorkspaceApplication app, CancellationToken ct) => app.ArchiveAsync(id, false, ct));
        routes.MapPost("/api/nodes/{id}/notes", (string id, AddNoteRequest request, WorkspaceApplication app, CancellationToken ct) => app.AddNoteAsync(id, request, ct));
        routes.MapPost("/api/nodes/{id}/move", async (string id, MoveNodeRequest request, WorkspaceScope scope, TreeEditor editor, CancellationToken ct) =>
            await editor.ApplyAsync((await scope.RequireAsync(ct)).Id, new(request.ExpectedVersion, [new("move", NodeId: id, ParentId: request.ParentId)], "Move topic"), ct));
        routes.MapPost("/api/nodes/{id}/archive", async (string id, VersionRequest request, WorkspaceScope scope, TreeEditor editor, CancellationToken ct) =>
            await editor.ApplyAsync((await scope.RequireAsync(ct)).Id, new(request.ExpectedVersion, [new("archive", NodeId: id)], "Archive topic subtree"), ct));
        routes.MapPost("/api/nodes/{id}/restore", async (string id, VersionRequest request, WorkspaceScope scope, TreeEditor editor, CancellationToken ct) =>
            await editor.ApplyAsync((await scope.RequireAsync(ct)).Id, new(request.ExpectedVersion, [new("restore", NodeId: id)], "Restore topic subtree"), ct));
        routes.MapGet("/api/history", async (WorkspaceScope scope, TreeEditor editor, CancellationToken ct) => await editor.HistoryAsync((await scope.RequireAsync(ct, true)).Id, ct));
        routes.MapPost("/api/history/{id}/undo", async (string id, VersionRequest request, WorkspaceScope scope, TreeEditor editor, CancellationToken ct) =>
            await editor.UndoAsync((await scope.RequireAsync(ct)).Id, id, request.ExpectedVersion, ct));
        routes.MapPost("/api/relations", async (AddRelationRequest request, WorkspaceScope scope, TreeEditor editor, CancellationToken ct) =>
            await editor.ApplyAsync((await scope.RequireAsync(ct)).Id, new(request.ExpectedVersion, [new("addRelation", NodeId: request.FromNodeId, TargetNodeId: request.ToNodeId, RelationKind: request.Kind, Notes: request.Notes)], "Link related topics"), ct));
        routes.MapDelete("/api/relations/{id}", async (string id, long expectedVersion, WorkspaceScope scope, TreeEditor editor, CancellationToken ct) =>
            await editor.ApplyAsync((await scope.RequireAsync(ct)).Id, new(expectedVersion, [new("removeRelation", LinkId: id)], "Remove topic relation"), ct));
        routes.MapPost("/api/evidence-links", async (AddEvidenceLinkRequest request, WorkspaceScope scope, TreeEditor editor, CancellationToken ct) =>
            await editor.ApplyAsync((await scope.RequireAsync(ct)).Id, new(request.ExpectedVersion, [new("linkEvidence", NodeId: request.NodeId, FindingId: request.FindingId, SourceId: request.SourceId, Notes: request.Notes)], "Link saved evidence"), ct));
        routes.MapDelete("/api/evidence-links/{id}", async (string id, long expectedVersion, WorkspaceScope scope, TreeEditor editor, CancellationToken ct) =>
            await editor.ApplyAsync((await scope.RequireAsync(ct)).Id, new(expectedVersion, [new("unlinkEvidence", LinkId: id)], "Unlink saved evidence"), ct));
        return routes;
    }
}
