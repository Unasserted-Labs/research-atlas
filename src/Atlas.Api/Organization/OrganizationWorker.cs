using System.Text.Json;
using Atlas.Api.Data;
using Atlas.Api.Research;
using Atlas.Api.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Api.Organization;

public sealed class OrganizationWorker(IServiceScopeFactory scopes, WorkRuntime runtime, ResearchLimits limits,
    ILogger<OrganizationWorker> logger) : BackgroundService
{
    public static string ExecutionKey(string id) => "organization:" + id;
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await RecoverAsync(stoppingToken);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var id = await ClaimAsync(stoppingToken);
                if (id is null) { await Task.Delay(300, stoppingToken); continue; }
                await AnalyzeAsync(id, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    public async Task RecoverAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        await runtime.Writes.WaitAsync(ct);
        try
        {
            foreach (var item in await db.OrganizationPreviews.Where(p => p.Status == "analyzing").ToListAsync(ct))
            {
                item.Status = "failed"; item.Error = "The application stopped during organization analysis. No structure was changed. Create a fresh preview when ready."; item.UpdatedAt = DateTime.UtcNow;
            }
            await db.SaveChangesAsync(ct);
        }
        finally { runtime.Writes.Release(); }
    }

    private async Task<string?> ClaimAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var item = await db.OrganizationPreviews.Where(p => p.Status == "queued").OrderBy(p => p.CreatedAt).FirstOrDefaultAsync(ct);
            if (item is null) return null;
            var info = scope.ServiceProvider.GetRequiredService<IResearchEngine>().Info;
            var workspace = await db.Workspaces.FirstOrDefaultAsync(w => w.Id == item.WorkspaceId && w.ArchivedAt == null, ct);
            if (!info.Configured || info.Mode != item.Provider || info.Model != item.Model || workspace is null || workspace.StructureVersion != item.StructureVersion)
            {
                item.Status = "failed"; item.Error = "The provider, model, or research structure changed. Create a fresh organization preview.";
                item.UpdatedAt = DateTime.UtcNow; await db.SaveChangesAsync(ct); return null;
            }
            item.Status = "analyzing"; item.UpdatedAt = DateTime.UtcNow; await db.SaveChangesAsync(ct); return item.Id;
        }
        finally { runtime.Writes.Release(); }
    }

    private async Task AnalyzeAsync(string id, CancellationToken stoppingToken)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        cancellation.CancelAfter(TimeSpan.FromSeconds(limits.TimeoutSeconds));
        runtime.Running[ExecutionKey(id)] = cancellation; var acquired = false;
        try
        {
            await runtime.Executions.WaitAsync(cancellation.Token); acquired = true;
            using var scope = scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            var item = await db.OrganizationPreviews.AsNoTracking().FirstAsync(p => p.Id == id, cancellation.Token);
            if (item.Status != "analyzing") return;
            await scope.ServiceProvider.GetRequiredService<WorkspaceScope>().RequireInWorkspaceAsync(item.WorkspaceId, cancellation.Token);
            var input = await OrganizationApplication.InputAsync(db, item, cancellation.Token);
            var calls = 0;
            async Task BeforeCall(CancellationToken ct)
            {
                if (++calls != 1) throw AtlasProblem.Invalid("Organization analysis exceeded its one-call request budget.");
                using var reservation = scopes.CreateScope(); var database = reservation.ServiceProvider.GetRequiredService<AtlasDb>();
                await runtime.Writes.WaitAsync(ct);
                try
                {
                    var current = await database.OrganizationPreviews.FirstAsync(p => p.Id == id, ct);
                    if (current.Status != "analyzing") throw new OperationCanceledException(ct);
                    var info = reservation.ServiceProvider.GetRequiredService<IResearchEngine>().Info;
                    var workspace = await database.Workspaces.FirstAsync(w => w.Id == current.WorkspaceId, ct);
                    if (!info.Configured || info.Mode != current.Provider || info.Model != current.Model || workspace.ArchivedAt is not null || workspace.StructureVersion != current.StructureVersion)
                        throw AtlasProblem.Conflict("Provider or structure changed before organization analysis.");
                    var target = await database.Nodes.FirstAsync(n => n.Id == current.TargetNodeId && n.WorkspaceId == current.WorkspaceId && n.ArchivedAt == null, ct);
                    await reservation.ServiceProvider.GetRequiredService<BudgetService>().ReserveCallAsync(target, "organization", ct);
                    await database.SaveChangesAsync(ct);
                }
                finally { runtime.Writes.Release(); }
            }
            var plan = await scope.ServiceProvider.GetRequiredService<IOrganizationPlanner>().AnalyzeAsync(input, BeforeCall, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested(); plan = OrganizationRules.Validate(plan, input);
            await runtime.Writes.WaitAsync(cancellation.Token);
            try
            {
                db.ChangeTracker.Clear(); var current = await db.OrganizationPreviews.FirstAsync(p => p.Id == id, cancellation.Token);
                if (current.Status != "analyzing") return;
                var workspace = await db.Workspaces.FirstAsync(w => w.Id == item.WorkspaceId, cancellation.Token);
                if (workspace.StructureVersion != item.StructureVersion) throw AtlasProblem.Conflict("The structure changed during organization analysis. Generate a fresh preview.");
                current.PlanJson = JsonSerializer.Serialize(plan, OrganizationRules.Json); current.Status = "ready"; current.Error = null; current.UpdatedAt = DateTime.UtcNow;
                await db.SaveChangesAsync(cancellation.Token);
            }
            finally { runtime.Writes.Release(); }
        }
        catch (Exception error)
        {
            logger.LogWarning("Organization preview {PreviewId} failed with {ExceptionType}; source and provider data were not logged", id, error.GetType().Name);
            using var scope = scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            await runtime.Writes.WaitAsync();
            try
            {
                var item = await db.OrganizationPreviews.FirstOrDefaultAsync(p => p.Id == id);
                if (item is not null && item.Status == "analyzing")
                {
                    item.Status = "failed"; item.Error = error is AtlasProblem problem ? problem.Message
                        : error is OperationCanceledException ? "Organization analysis was cancelled or exceeded its time budget. No structure was changed."
                        : "The organization model could not finish. No structure was changed and no automatic retry occurred.";
                    item.UpdatedAt = DateTime.UtcNow; await db.SaveChangesAsync();
                }
            }
            finally { runtime.Writes.Release(); }
        }
        finally { runtime.Running.TryRemove(ExecutionKey(id), out _); if (acquired) runtime.Executions.Release(); }
    }
}
