using System.Collections.Concurrent;
using System.Text.Json;
using Atlas.Api.Data;
using Atlas.Api.Research;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Api.KnowledgeSummaries;

public sealed class KnowledgeSummaryRuntime
{
    private readonly ConcurrentDictionary<string, (string WorkspaceId, bool Automatic, CancellationTokenSource Cancellation)> active = new();
    internal void Register(KnowledgeSummaryRun run, CancellationTokenSource cancellation) => active[run.Id] = (run.WorkspaceId, run.Automatic, cancellation);
    internal void Remove(string runId) => active.TryRemove(runId, out _);
    public void CancelAutomatic(string workspaceId)
    {
        foreach (var item in active.Values.Where(v => v.WorkspaceId == workspaceId && v.Automatic))
            try { item.Cancellation.Cancel(); } catch (ObjectDisposedException) { }
    }
    public void CancelAllAutomatic()
    {
        foreach (var item in active.Values.Where(v => v.Automatic))
            try { item.Cancellation.Cancel(); } catch (ObjectDisposedException) { }
    }
}

/// <summary>One maintenance call at a time. Ordinary reads never enqueue work. A saved
/// opt-in permits bounded upkeep, but never replay of a failed/interrupted attempt.</summary>
public sealed class KnowledgeSummaryWorker(IServiceScopeFactory scopes, WorkRuntime runtime,
    KnowledgeSummaryRuntime summaryRuntime, KnowledgeSummaryLimits limits, ResearchLimits researchLimits,
    ILogger<KnowledgeSummaryWorker> logger, Atlas.Api.Settings.GlobalSettingsStore? global = null) : BackgroundService
{
    private readonly DateTime startupTime = DateTime.UtcNow;
    private readonly Dictionary<string, (string Revision, DateTime Seen)> observed = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await RecoverInterruptedAsync(stoppingToken);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    if (await ProcessOneAsync(stoppingToken)) continue;
                    await ScheduleAutomaticAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception error)
                {
                    logger.LogWarning("Summary maintenance paused this polling pass after {ExceptionType}; no model retry was requested.", error.GetType().Name);
                }
                await Task.Delay(TimeSpan.FromSeconds(limits.PollSeconds), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    public async Task RecoverInterruptedAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        await runtime.Writes.WaitAsync(ct);
        try
        {
            foreach (var run in await db.Set<KnowledgeSummaryRun>().Where(r => (r.Status == "queued" || r.Status == "running") && r.CreatedAt < startupTime).ToListAsync(ct))
            {
                run.Status = "paused"; run.CompletedAt = DateTime.UtcNow;
                run.Error = "Atlas restarted before this summary completed. Refresh explicitly to retry; no automatic paid replay.";
            }
            await db.SaveChangesAsync(ct);
        }
        finally { runtime.Writes.Release(); }
    }

    public async Task ScheduleAutomaticAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        var snapshots = scope.ServiceProvider.GetRequiredService<SummarySnapshotReader>();
        var maintenance = scope.ServiceProvider.GetRequiredService<SummaryMaintenance>();
        var engine = scope.ServiceProvider.GetRequiredService<IResearchEngine>();
        await runtime.Writes.WaitAsync(ct);
        try
        {
            if (!engine.Info.Configured) return;
            if (global is not null && !global.Current.Memory.AutomaticSummaries) return;
            var settings = global is null
                ? await db.Set<KnowledgeSummarySettings>().AsNoTracking().Where(s => s.AutoRefresh
                    && db.Workspaces.Any(w => w.Id == s.WorkspaceId && w.ArchivedAt == null)).OrderBy(s => s.WorkspaceId).ToListAsync(ct)
                : (await db.Workspaces.AsNoTracking().Where(w => w.ArchivedAt == null)
                    .OrderBy(w => db.Set<KnowledgeSummaryRun>().Where(r => r.WorkspaceId == w.Id).Max(r => (DateTime?)r.CreatedAt)).ThenBy(w => w.Id)
                    .Select(w => w.Id).ToListAsync(ct)).Select(id => new KnowledgeSummarySettings
                    { WorkspaceId = id, AutoRefresh = true, Provider = engine.Info.Mode, Model = engine.Info.Model }).ToList();
            foreach (var setting in settings)
            {
                if (setting.Provider != engine.Info.Mode || setting.Model != engine.Info.Model) continue;
                if (await db.Set<KnowledgeSummaryRun>().AnyAsync(r => r.WorkspaceId == setting.WorkspaceId && (r.Status == "queued" || r.Status == "running"), ct)) continue;
                var graph = await snapshots.LoadAsync(setting.WorkspaceId, ct);
                foreach (var node in graph.Nodes)
                {
                    if (!graph.HasKnowledge(node.Id)) continue;
                    var snapshot = graph.Snapshot(node.Id);
                    if (snapshot.IsFresh) { observed.Remove(node.Id); continue; }
                    if (!observed.TryGetValue(node.Id, out var prior) || prior.Revision != snapshot.RawRevision)
                    { observed[node.Id] = (snapshot.RawRevision, DateTime.UtcNow); if (limits.DebounceSeconds > 0) continue; }
                    else if (DateTime.UtcNow - prior.Seen < TimeSpan.FromSeconds(limits.DebounceSeconds)) continue;
                    try
                    {
                        if (await maintenance.QueueUnderGateAsync(setting.WorkspaceId, node.Id, true, ct) is not null) return;
                    }
                    catch (AtlasProblem)
                    {
                        // Exhaustion/provider state is a visible reservation/setting, not a
                        // provider retry. Try again only on a later bounded scheduler pass.
                        break;
                    }
                }
            }
        }
        finally { runtime.Writes.Release(); }
    }

    public async Task<bool> ProcessOneAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        if (!await db.Set<KnowledgeSummaryRun>().AsNoTracking().AnyAsync(r => r.Status == "queued", ct)) return false;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(researchLimits.TimeoutSeconds));
        await runtime.Executions.WaitAsync(timeout.Token);
        KnowledgeSummaryRun? run = null; SummarySnapshot? snapshot = null;
        try
        {
            await runtime.Writes.WaitAsync(timeout.Token);
            try
            {
                run = await db.Set<KnowledgeSummaryRun>().Where(r => r.Status == "queued").OrderBy(r => r.CreatedAt).FirstOrDefaultAsync(timeout.Token);
                if (run is null) return false;
                var engine = scope.ServiceProvider.GetRequiredService<IResearchEngine>();
                if (!engine.Info.Configured || engine.Info.Mode != run.Provider || engine.Info.Model != run.Model)
                    throw AtlasProblem.Conflict("The reserved provider or model changed or is paused. Refresh explicitly after reconnecting it; no automatic billing fallback.");
                if (run.Automatic && (global is not null ? !global.Current.Memory.AutomaticSummaries
                    : !await db.Set<KnowledgeSummarySettings>().AnyAsync(s => s.WorkspaceId == run.WorkspaceId
                        && s.AutoRefresh && s.Provider == run.Provider && s.Model == run.Model, timeout.Token)))
                    throw AtlasProblem.Conflict("Automatic maintenance is no longer enabled for the reserved provider.");
                snapshot = await scope.ServiceProvider.GetRequiredService<SummarySnapshotReader>().ReadAsync(run.WorkspaceId, run.NodeId, timeout.Token);
                if (snapshot.IsFresh)
                {
                    run.Status = "completed"; run.CompletedAt = DateTime.UtcNow; run.InputTokens = 0; run.OutputTokens = 0;
                    await db.SaveChangesAsync(timeout.Token); return true;
                }
                run.Revision = snapshot.Revision; run.Status = "running"; run.StartedAt = DateTime.UtcNow;
                await db.SaveChangesAsync(timeout.Token); summaryRuntime.Register(run, timeout);
            }
            finally { runtime.Writes.Release(); }

            var reasoner = scope.ServiceProvider.GetRequiredService<IKnowledgeSummaryReasoner>();
            var response = await reasoner.SummarizeKnowledgeAsync(snapshot!.Input, timeout.Token);
            timeout.Token.ThrowIfCancellationRequested();
            var output = SummarySnapshotReader.Validate(response.Content, snapshot.Input);
            await runtime.Writes.WaitAsync(timeout.Token);
            try
            {
                await db.Entry(run!).ReloadAsync(timeout.Token);
                var current = await scope.ServiceProvider.GetRequiredService<SummarySnapshotReader>().ReadAsync(run!.WorkspaceId, run.NodeId, timeout.Token);
                run.InputTokens = response.Usage?.InputTokens; run.OutputTokens = response.Usage?.OutputTokens; run.CompletedAt = DateTime.UtcNow;
                if (current.Revision != snapshot.Revision || run.Status != "running")
                {
                    run.Status = "discarded"; run.Error = "The source evidence changed during summarization. This result was discarded; original evidence was not changed.";
                }
                else
                {
                    var summary = await db.Set<KnowledgeSummary>().SingleOrDefaultAsync(s => s.NodeId == run.NodeId, timeout.Token);
                    if (summary is null) { summary = new() { NodeId = run.NodeId, WorkspaceId = run.WorkspaceId }; db.Add(summary); }
                    summary.Revision = snapshot.Revision; summary.SemanticHash = SummarySnapshotReader.SemanticHash(output);
                    summary.ContentJson = JsonSerializer.Serialize(output, SummarySnapshotReader.Json);
                    summary.CoverageJson = JsonSerializer.Serialize(snapshot.Input.Coverage, SummarySnapshotReader.Json);
                    summary.Provider = run.Provider; summary.Model = run.Model; summary.GeneratedAt = DateTime.UtcNow;
                    run.Status = "completed"; run.Error = null;
                }
                await db.SaveChangesAsync(timeout.Token);
            }
            finally { runtime.Writes.Release(); }
            return true;
        }
        catch (Exception error) when (run is not null)
        {
            await runtime.Writes.WaitAsync(CancellationToken.None);
            try
            {
                db.ChangeTracker.Clear();
                var failed = await db.Set<KnowledgeSummaryRun>().SingleOrDefaultAsync(r => r.Id == run.Id);
                if (failed is not null && failed.Status is "queued" or "running")
                {
                    failed.Status = "failed"; failed.CompletedAt = DateTime.UtcNow;
                    failed.Error = error is AtlasProblem problem ? problem.Message
                        : error is OperationCanceledException ? "Summary maintenance was cancelled, interrupted, or timed out. No automatic retry was made."
                        : "The model could not produce a usable summary. Original research was retained; refresh explicitly to retry.";
                    await db.SaveChangesAsync();
                }
            }
            finally { runtime.Writes.Release(); }
            return true;
        }
        finally { if (run is not null) summaryRuntime.Remove(run.Id); runtime.Executions.Release(); }
    }
}
