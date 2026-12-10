using System.Text.Json;
using Atlas.Api.Data;
using Atlas.Api.Research;
using Atlas.Api.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Api.Ingestion;

public sealed class ImportWorker(IServiceScopeFactory scopes, WorkRuntime runtime, ResearchLimits limits,
    IConfiguration configuration, ILogger<ImportWorker> logger) : BackgroundService
{
    public static string ExecutionKey(string id, int attempt) => $"import:{id}:{attempt}";
    private readonly int _timeoutSeconds = Math.Clamp(configuration.GetValue("Imports:TimeoutSeconds", 1800), 60, 7200);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await RecoverInterruptedAsync(stoppingToken);
        var active = new List<Task>();
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                active.RemoveAll(t => t.IsCompleted);
                if (active.Count < limits.Concurrency)
                {
                    var claim = await ClaimAsync(stoppingToken);
                    if (claim is not null) { active.Add(AnalyzeAsync(claim.Value.Id, claim.Value.Attempt, stoppingToken)); continue; }
                }
                await Task.Delay(300, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally { await Task.WhenAll(active); }
    }

    public async Task RecoverInterruptedAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        await runtime.Writes.WaitAsync(ct);
        try
        {
            foreach (var item in await db.Imports.Where(i => i.Status == "analyzing").ToListAsync(ct))
            {
                item.Status = "failed"; item.UpdatedAt = DateTime.UtcNow;
                item.Error = "The application stopped during analysis. The original Markdown is preserved. Explicitly retry when you are ready; no model calls were retried automatically.";
            }
            await db.SaveChangesAsync(ct);
        }
        finally { runtime.Writes.Release(); }
    }

    private async Task<(string Id, int Attempt)?> ClaimAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        var engine = scope.ServiceProvider.GetRequiredService<IResearchEngine>();
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var item = await db.Imports.Where(i => i.Status == "queued").OrderBy(i => i.CreatedAt).FirstOrDefaultAsync(ct);
            if (item is null) return null;
            var selected = engine.Info;
            if (!selected.Configured || selected.Mode != item.Provider || selected.Model != item.Model)
            {
                item.Status = "failed"; item.UpdatedAt = DateTime.UtcNow;
                item.Error = "The selected provider/model changed or is not connected. Review model settings and explicitly retry this import.";
                await db.SaveChangesAsync(ct); return null;
            }
            item.Status = "analyzing"; item.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            return (item.Id, item.Attempt);
        }
        finally { runtime.Writes.Release(); }
    }

    private async Task AnalyzeAsync(string id, int attempt, CancellationToken stoppingToken)
    {
        using var overall = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        overall.CancelAfter(TimeSpan.FromSeconds(_timeoutSeconds));
        using var stepCancellation = CancellationTokenSource.CreateLinkedTokenSource(overall.Token);
        runtime.Running[ExecutionKey(id, attempt)] = overall;
        var acquired = false;
        try
        {
            await runtime.Executions.WaitAsync(overall.Token); acquired = true;
            using var scope = scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            var planner = scope.ServiceProvider.GetRequiredService<IImportPlanner>();
            var item = await db.Imports.AsNoTracking().FirstAsync(i => i.Id == id, overall.Token);
            if (item.Status != "analyzing" || item.Attempt != attempt) return;
            var target = await db.Nodes.AsNoTracking().FirstOrDefaultAsync(n => n.Id == item.TargetNodeId && n.ArchivedAt == null, overall.Token)
                ?? throw AtlasProblem.Conflict("The import target is archived or unavailable.");
            var workspace = await scope.ServiceProvider.GetRequiredService<WorkspaceScope>().RequireInWorkspaceAsync(target.WorkspaceId, overall.Token);
            var nodes = await db.Nodes.AsNoTracking().Where(n => n.WorkspaceId == target.WorkspaceId && n.ArchivedAt == null).Include(n => n.Findings).ToListAsync(overall.Token);
            var selected = ContextBuilder.Descendants(nodes, item.TargetNodeId);
            var allowedIds = selected.Select(n => n.Id).ToHashSet();
            var input = new ImportAnalysisInput(item.FileName, item.Markdown, workspace.Instructions, item.TargetNodeId,
                selected.Select(n => new ImportExistingNode(n.Id, n.ParentId, n.Title, n.Question, n.Summary, n.Category,
                    n.Findings.OrderBy(f => f.Kind is "decision" or "rejectedApproach" or "openQuestion" or "nextStep" or "contradiction" ? 0 : 1)
                        .ThenByDescending(f => f.CreatedAt).Take(8).Select(f => new ImportExistingEvidence(f.Id, f.Kind, ImportText.Excerpt(f.Text, 320), f.CreatedAt)).ToArray(),
                    n.Findings.Count > 8 || n.Findings.Any(f => f.Text.Length > 320))).ToArray(), item.Instructions);
            var lastStep = 0; var expectedTotal = 0;
            async Task BeforeStep(int step, int total, CancellationToken ct)
            {
                if (step != lastStep + 1 || total < step || total > 97 || expectedTotal != 0 && total != expectedTotal)
                    throw AtlasProblem.Invalid("The import planner returned invalid analysis-step progress.");
                using var reservation = scopes.CreateScope(); var database = reservation.ServiceProvider.GetRequiredService<AtlasDb>();
                await runtime.Writes.WaitAsync(ct);
                try
                {
                    var current = await database.Imports.FirstAsync(i => i.Id == id, ct);
                    if (current.Status != "analyzing" || current.Attempt != attempt) throw new OperationCanceledException(ct);
                    var info = reservation.ServiceProvider.GetRequiredService<IResearchEngine>().Info;
                    if (!info.Configured || info.Mode != current.Provider || info.Model != current.Model)
                        throw AtlasProblem.Conflict("The provider/model changed or paused. Review settings before explicitly retrying this import.");
                    var node = await database.Nodes.FirstAsync(n => n.Id == current.TargetNodeId && n.WorkspaceId == workspace.Id && n.ArchivedAt == null, ct);
                    await reservation.ServiceProvider.GetRequiredService<WorkspaceScope>().RequireInWorkspaceAsync(node.WorkspaceId, ct);
                    await reservation.ServiceProvider.GetRequiredService<BudgetService>().ReserveCallAsync(node, "import", ct);
                    current.CompletedSteps = step - 1; current.TotalSteps = total; current.UpdatedAt = DateTime.UtcNow;
                    await database.SaveChangesAsync(ct);
                    lastStep = step; expectedTotal = total;
                    stepCancellation.CancelAfter(TimeSpan.FromSeconds(limits.TimeoutSeconds));
                }
                finally { runtime.Writes.Release(); }
            }
            var plan = await planner.AnalyzeAsync(input, BeforeStep, stepCancellation.Token);
            stepCancellation.Token.ThrowIfCancellationRequested();
            ImportRules.ValidatePlan(plan, item.LineCount, allowedIds, item.Markdown);
            if (lastStep > 0 && lastStep != expectedTotal) throw AtlasProblem.Invalid("The planner did not finish every declared analysis step.");
            await runtime.Writes.WaitAsync(overall.Token);
            try
            {
                // Read with a fresh tracking state: cancellation/retry may have changed this row.
                db.ChangeTracker.Clear();
                var current = await db.Imports.FirstAsync(i => i.Id == id, overall.Token);
                if (current.Status != "analyzing" || current.Attempt != attempt) return;
                current.PlanJson = JsonSerializer.Serialize(plan, ImportRules.Json);
                current.Status = "ready"; current.CompletedSteps = lastStep; current.TotalSteps = expectedTotal;
                current.Error = null; current.UpdatedAt = DateTime.UtcNow;
                await db.SaveChangesAsync(overall.Token);
            }
            finally { runtime.Writes.Release(); }
        }
        catch (OperationCanceledException)
        {
            await FailAsync(id, attempt, stoppingToken.IsCancellationRequested
                ? "The application stopped during import analysis. The original is preserved; explicitly retry to continue."
                : "Import analysis exceeded its time budget or was cancelled. The original is preserved; no automatic model retry was made.");
        }
        catch (Exception error)
        {
            logger.LogWarning("Import {ImportId} attempt {Attempt} failed with {ExceptionType}; provider content was not logged", id, attempt, error.GetType().Name);
            await FailAsync(id, attempt, error is AtlasProblem known ? known.Message
                : "Import analysis could not finish. The original is preserved. Check provider settings and explicitly retry when ready.");
        }
        finally
        {
            runtime.Running.TryRemove(ExecutionKey(id, attempt), out _);
            if (acquired) runtime.Executions.Release();
        }
    }

    private async Task FailAsync(string id, int attempt, string error)
    {
        using var scope = scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        await runtime.Writes.WaitAsync();
        try
        {
            var item = await db.Imports.FirstOrDefaultAsync(i => i.Id == id);
            if (item is null || item.Attempt != attempt || item.Status != "analyzing") return;
            item.Status = "failed"; item.Error = error; item.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }
        finally { runtime.Writes.Release(); }
    }
}
