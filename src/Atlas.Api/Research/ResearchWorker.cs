using Atlas.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Api.Research;

public sealed class ResearchWorker(IServiceScopeFactory scopes, WorkRuntime runtime, ResearchLimits limits,
    ILogger<ResearchWorker> logger) : BackgroundService
{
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
                    var next = await ClaimAsync(stoppingToken);
                    if (next is not null) { active.Add(ExecuteJobAsync(next, stoppingToken)); continue; }
                }
                await Task.Delay(500, stoppingToken);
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
            var interrupted = await db.Jobs.Where(j => j.Status == "running").ToListAsync(ct);
            foreach (var job in interrupted)
            {
                job.Status = "failed"; job.CompletedAt = DateTime.UtcNow;
                job.Error = "The application stopped during this run. Review the topic and explicitly start a new run to retry.";
                var node = await db.Nodes.FindAsync([job.NodeId], ct);
                if (node is not null) { node.Status = "failed"; node.UpdatedAt = DateTime.UtcNow; }
            }
            await db.SaveChangesAsync(ct);
        }
        finally { runtime.Writes.Release(); }
    }

    private async Task<string?> ClaimAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        var budgets = scope.ServiceProvider.GetRequiredService<BudgetService>();
        var engine = scope.ServiceProvider.GetRequiredService<IResearchEngine>();
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var job = await db.Jobs.Where(j => j.Status == "queued").OrderBy(j => j.CreatedAt).FirstOrDefaultAsync(ct);
            if (job is null) return null;
            var node = await db.Nodes.FirstAsync(n => n.Id == job.NodeId, ct);
            try
            {
                if (node.ArchivedAt is not null || await db.Workspaces.AnyAsync(w => w.Id == node.WorkspaceId && w.ArchivedAt != null, ct))
                    throw AtlasProblem.Conflict("The workspace or topic is archived. Restore it before starting research.");
                if (!engine.Info.Configured) throw AtlasProblem.Conflict("The selected provider is not connected. Connect it, then explicitly start a new run.");
                if (engine.Info.Mode != job.Provider) throw AtlasProblem.Conflict("The provider changed after this run was queued. Review the selected provider and start a new run.");
                await budgets.ReserveCallAsync(node, "research", ct);
                job.Status = "running"; job.StartedAt = DateTime.UtcNow;
                node.Status = "researching"; node.UpdatedAt = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
                return job.Id;
            }
            catch (AtlasProblem problem)
            {
                job.Status = "failed"; job.CompletedAt = DateTime.UtcNow; job.Error = problem.Message;
                node.Status = "failed"; node.UpdatedAt = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
                return null;
            }
        }
        finally { runtime.Writes.Release(); }
    }

    private async Task ExecuteJobAsync(string jobId, CancellationToken stoppingToken)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        cancellation.CancelAfter(TimeSpan.FromSeconds(limits.TimeoutSeconds));
        runtime.Running[jobId] = cancellation;
        var acquired = false;
        try
        {
            await runtime.Executions.WaitAsync(cancellation.Token); acquired = true;
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            var job = await db.Jobs.AsNoTracking().FirstAsync(j => j.Id == jobId, cancellation.Token);
            if (job.Status != "running") return;
            var node = await db.Nodes.AsNoTracking().FirstAsync(n => n.Id == job.NodeId, cancellation.Token);
            var workspace = await db.Workspaces.AsNoTracking().SingleAsync(w => w.Id == node.WorkspaceId, cancellation.Token);
            var context = await scope.ServiceProvider.GetRequiredService<ContextBuilder>().BuildAsync(node.Id, cancellation.Token);
            var engine = scope.ServiceProvider.GetRequiredService<IResearchEngine>();
            var output = await engine.ResearchAsync(new(node.Title, node.Question, workspace.Instructions, context.Text), cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            await CompleteAsync(jobId, output, cancellation.Token);
        }
        catch (OperationCanceledException)
        {
            await FailAsync(jobId, stoppingToken.IsCancellationRequested
                ? "The application stopped during this run. Start a new run when you are ready."
                : "This run exceeded its time budget or was cancelled. No automatic retry was made.");
        }
        catch (Exception ex)
        {
            logger.LogWarning("Research job {JobId} failed with {ExceptionType}; provider response details were not recorded", jobId, ex.GetType().Name);
            await FailAsync(jobId, ex is AtlasProblem problem ? problem.Message : "Research could not finish. Check the provider connection and model, then explicitly start a new run.");
        }
        finally
        {
            runtime.Running.TryRemove(jobId, out _);
            if (acquired) runtime.Executions.Release();
        }
    }

    private async Task CompleteAsync(string id, ResearchOutput output, CancellationToken ct)
    {
        if (output is null || string.IsNullOrWhiteSpace(output.Summary) || output.Sources is null || output.Findings is null || output.Proposals is null)
            throw new InvalidOperationException("The provider returned an invalid research result.");
        using var scope = scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var job = await db.Jobs.FirstAsync(j => j.Id == id, ct);
            if (job.Status != "running") return; // Cancellation wins even if the model ignores cancellation.
            var node = await db.Nodes.Include(n => n.Sources).Include(n => n.Findings).FirstAsync(n => n.Id == job.NodeId, ct);
            var sourceIds = new Dictionary<int, string>();
            for (var index = 0; index < Math.Min(output.Sources.Count, 12); index++)
            {
                var source = output.Sources[index];
                if (source is null || !InputRules.IsSourceUrl(source.Url)) continue;
                var url = source.Url.Trim();
                if (url.Length > 2048) continue;
                var existing = node.Sources.FirstOrDefault(s => s.Url == url);
                if (existing is null)
                {
                    existing = new() { NodeId = node.Id, Title = Bound(source.Title, 300), Url = url, Excerpt = Bound(source.Excerpt, 4000) };
                    node.Sources.Add(existing);
                }
                sourceIds[index] = existing.Id;
            }
            foreach (var finding in output.Findings.Take(12))
            {
                if (finding is null || string.IsNullOrWhiteSpace(finding.Text)) continue;
                var citations = (finding.SourceIndexes ?? []).Where(sourceIds.ContainsKey).Select(i => sourceIds[i]).Distinct().ToArray();
                var confidence = citations.Length == 0 ? "low" : finding.Confidence is "high" or "medium" or "low" ? finding.Confidence : "low";
                var text = Bound(finding.Text, 6000);
                if (citations.Length == 0 && !text.StartsWith("Unverified", StringComparison.OrdinalIgnoreCase) && !text.StartsWith("Demo", StringComparison.OrdinalIgnoreCase))
                    text = "Unverified: " + text;
                if (node.Findings.Any(f => f.Text.Equals(text, StringComparison.OrdinalIgnoreCase))) continue;
                node.Findings.Add(new() { NodeId = node.Id, Text = text, SourceIds = citations, Confidence = confidence });
            }
            await scope.ServiceProvider.GetRequiredService<ProposalService>().AppendPendingAsync(node, output.Proposals, ct);
            node.Summary = Bound(output.Summary, 12000); node.Status = "complete"; node.UpdatedAt = DateTime.UtcNow;
            job.Status = "completed"; job.CompletedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
        }
        finally { runtime.Writes.Release(); }
    }

    private async Task FailAsync(string id, string error)
    {
        using var scope = scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        await runtime.Writes.WaitAsync();
        try
        {
            var job = await db.Jobs.FirstOrDefaultAsync(j => j.Id == id);
            if (job is null || job.Status != "running") return;
            job.Status = "failed"; job.Error = error; job.CompletedAt = DateTime.UtcNow;
            var node = await db.Nodes.FirstAsync(n => n.Id == job.NodeId);
            node.Status = "failed"; node.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }
        finally { runtime.Writes.Release(); }
    }
    private static string Bound(string? text, int max) => (text ?? "").Trim() is var value && value.Length > max ? value[..max] : value;
}
