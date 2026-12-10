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
                if (node is not null && job.Kind == "research") { node.Status = "failed"; node.UpdatedAt = DateTime.UtcNow; }
                await scope.ServiceProvider.GetRequiredService<WorkflowService>().StageJobAsync(job, "failed", job.Error, ct);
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
                if (engine.Info.Mode != job.Provider || job.Model.Length > 0 && engine.Info.Model != job.Model) throw AtlasProblem.Conflict("The provider changed after this run was queued. Review the selected provider and start a new run.");
                await budgets.ReserveCallAsync(node, job.Kind, ct);
                job.Status = "running"; job.StartedAt = DateTime.UtcNow;
                if (job.Kind == "research") { node.Status = "researching"; node.UpdatedAt = DateTime.UtcNow; }
                await scope.ServiceProvider.GetRequiredService<WorkflowService>().StageJobAsync(job, "running",
                    $"{(job.Kind == "assessment" ? "Assessment" : "Research")} running: {node.Title}.", ct);
                await db.SaveChangesAsync(ct);
                return job.Id;
            }
            catch (AtlasProblem problem)
            {
                job.Status = "failed"; job.CompletedAt = DateTime.UtcNow; job.Error = problem.Message;
                if (job.Kind == "research") { node.Status = "failed"; node.UpdatedAt = DateTime.UtcNow; }
                await scope.ServiceProvider.GetRequiredService<WorkflowService>().StageJobAsync(job, "failed", job.Error, ct);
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
            var focus = job.Kind == "assessment" && job.GoalId is not null
                ? await db.ResearchGoals.Where(g => g.Id == job.GoalId && g.WorkspaceId == node.WorkspaceId).Select(g => g.Objective).SingleAsync(cancellation.Token)
                : node.Question;
            var context = await scope.ServiceProvider.GetRequiredService<ContextBuilder>().BuildForQuestionAsync(node.Id, focus, cancellation.Token);
            var engine = scope.ServiceProvider.GetRequiredService<IResearchEngine>();
            if (job.Kind == "assessment")
            {
                var assessment = await engine.AssessAsync(new(node.Title, focus, workspace.Instructions, context.Text), cancellation.Token);
                cancellation.Token.ThrowIfCancellationRequested();
                await CompleteAssessmentAsync(jobId, assessment, context, cancellation.Token);
            }
            else
            {
                var output = await engine.ResearchAsync(new(node.Title, node.Question, workspace.Instructions, context.Text), cancellation.Token);
                cancellation.Token.ThrowIfCancellationRequested();
                await CompleteAsync(jobId, output, context.Truncated, cancellation.Token);
            }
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

    private async Task CompleteAsync(string id, ResearchOutput output, bool contextTruncated, CancellationToken ct)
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
            var newSources = new HashSet<string>(); var reusedSources = new HashSet<string>();
            var newFindings = new HashSet<string>(); var reusedFindings = new HashSet<string>();
            for (var index = 0; index < Math.Min(output.Sources.Count, 12); index++)
            {
                var source = output.Sources[index];
                if (source is null || !InputRules.IsSourceUrl(source.Url)) continue;
                var url = source.Url.Trim();
                if (url.Length > 2048) continue;
                // An imported/agent-supplied URL is an unverified pointer. It must not
                // replace this run's observed web evidence merely because the URL matches.
                var existing = node.Sources.FirstOrDefault(s => s.Url == url && s.Origin == "web" && s.ImportId is null);
                if (existing is null)
                {
                    existing = new() { NodeId = node.Id, Title = Bound(source.Title, 300), Url = url, Excerpt = Bound(source.Excerpt, 4000), ResearchJobId = job.Id };
                    node.Sources.Add(existing); newSources.Add(existing.Id);
                }
                else if (!newSources.Contains(existing.Id)) reusedSources.Add(existing.Id);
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
                var previous = node.Findings.FirstOrDefault(f => f.Text.Equals(text, StringComparison.OrdinalIgnoreCase));
                if (previous is not null) { if (!newFindings.Contains(previous.Id)) reusedFindings.Add(previous.Id); continue; }
                var saved = new Finding { NodeId = node.Id, Text = text, SourceIds = citations, Confidence = confidence, ResearchJobId = job.Id };
                node.Findings.Add(saved); newFindings.Add(saved.Id);
            }
            var proposed = await scope.ServiceProvider.GetRequiredService<ProposalService>().AppendPendingAsync(node, output.Proposals, ct,
                origin: new(job.GoalId, job.OriginMessageId, job.OriginConversationNodeId ?? node.Id, job.Id, job.RequestId, "research", job.OriginConversationId));
            node.Summary = Bound(output.Summary, 12000); node.Status = "complete"; node.UpdatedAt = DateTime.UtcNow;
            job.Status = "completed"; job.CompletedAt = DateTime.UtcNow; job.Summary = node.Summary; job.ContextTruncated = contextTruncated;
            job.NewFindingIds = newFindings.ToArray(); job.NewSourceIds = newSources.ToArray();
            job.ReusedFindingIds = reusedFindings.ToArray(); job.ReusedSourceIds = reusedSources.ToArray();
            SaveProposalIds(db, job, proposed);
            await scope.ServiceProvider.GetRequiredService<WorkflowService>().StageJobAsync(job, "completed", CompletionSummary(node, job), ct);
            await db.SaveChangesAsync(ct);
        }
        finally { runtime.Writes.Release(); }
    }

    private async Task CompleteAssessmentAsync(string id, ChatOutput output, ScopeContext context, CancellationToken ct)
    {
        if (output is null || string.IsNullOrWhiteSpace(output.Content)) throw new InvalidOperationException("Invalid assessment result.");
        using var scope = scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var job = await db.Jobs.SingleAsync(j => j.Id == id, ct);
            if (job.Status != "running") return;
            var node = await db.Nodes.SingleAsync(n => n.Id == job.NodeId, ct);
            var proposed = await scope.ServiceProvider.GetRequiredService<ProposalService>().AppendPendingAsync(node, output.Proposals, ct,
                origin: new(job.GoalId, job.OriginMessageId, job.OriginConversationNodeId ?? node.Id, job.Id, job.RequestId, "assessment", job.OriginConversationId));
            job.Summary = Bound(output.Content, 12000); job.ContextTruncated = context.Truncated;
            job.ReusedSourceIds = (output.CitedSourceIds ?? []).Where(context.AllowedSourceIds.Contains).Distinct().ToArray();
            if (context.Truncated) job.Summary += "\nCoverage: this assessment used a bounded portion of saved knowledge. Some evidence was omitted; it is not an exhaustive review.";
            job.Status = "completed"; job.CompletedAt = DateTime.UtcNow; SaveProposalIds(db, job, proposed);
            await scope.ServiceProvider.GetRequiredService<WorkflowService>().StageJobAsync(job, "completed", CompletionSummary(node, job), ct);
            // An assessment saves a receipt and pending proposals, not new findings or a replacement research summary.
            await db.SaveChangesAsync(ct);
        }
        finally { runtime.Writes.Release(); }
    }

    private static void SaveProposalIds(AtlasDb db, ResearchJob job, IReadOnlyList<Proposal> proposed)
    {
        job.ProposalIds = proposed.Where(p => db.Entry(p).State == EntityState.Added).Select(p => p.Id).Distinct().ToArray();
        job.ReusedProposalIds = proposed.Where(p => db.Entry(p).State != EntityState.Added).Select(p => p.Id).Distinct().ToArray();
    }
    private static string CompletionSummary(ResearchNode node, ResearchJob job) =>
        $"{(job.Kind == "assessment" ? "Assessment" : "Research")} completed: {node.Title}.\n{job.Summary}\n" +
        $"Saved {job.NewFindingIds.Length} new findings and {job.NewSourceIds.Length} new sources; reused {job.ReusedFindingIds.Length} findings and {job.ReusedSourceIds.Length} sources. " +
        $"This run used {job.NewNodeIds.Length} new map nodes and {job.ReusedNodeIds.Length} existing map nodes. " +
        $"{job.ProposalIds.Length} new and {job.ReusedProposalIds.Length} existing proposals are available for review. No follow-up research was started automatically.";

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
            if (job.Kind == "research") { node.Status = "failed"; node.UpdatedAt = DateTime.UtcNow; }
            await scope.ServiceProvider.GetRequiredService<WorkflowService>().StageJobAsync(job, "failed", error, CancellationToken.None);
            await db.SaveChangesAsync();
        }
        finally { runtime.Writes.Release(); }
    }
    private static string Bound(string? text, int max) => (text ?? "").Trim() is var value && value.Length > max ? value[..max] : value;
}
