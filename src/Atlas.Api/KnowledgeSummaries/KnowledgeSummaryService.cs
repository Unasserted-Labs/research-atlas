using System.Text.Json;
using Atlas.Api.Data;
using Atlas.Api.Research;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Api.KnowledgeSummaries;

/// <summary>Reads are free of mutations and model calls. The caller establishes the
/// authorized topic scope; this service still enforces its workspace and active tree.</summary>
public sealed class KnowledgeSummaryService(AtlasDb db, SummarySnapshotReader snapshots)
{
    public async Task<SummaryView> GetAsync(string workspaceId, string nodeId, CancellationToken ct)
    {
        var snapshot = await snapshots.ReadAsync(workspaceId, nodeId, ct);
        var last = await db.Set<KnowledgeSummaryRun>().AsNoTracking().Where(r => r.WorkspaceId == workspaceId && r.NodeId == nodeId)
            .OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id).FirstOrDefaultAsync(ct);
        var status = snapshot.IsFresh ? "fresh" : last?.Status is "queued" or "running" ? last.Status
            : last?.Revision == snapshot.Revision && last.Status is "failed" or "paused" ? last.Status
            : snapshot.Stored is null ? "missing" : "stale";
        var content = snapshot.IsFresh ? JsonSerializer.Deserialize<SummaryContent>(snapshot.Stored!.ContentJson, SummarySnapshotReader.Json) : null;
        return new(nodeId, status, snapshot.IsFresh, snapshot.Stored?.Revision, snapshot.Revision, snapshot.Stored?.GeneratedAt,
            snapshot.Stored?.Provider, snapshot.Stored?.Model, content,
            snapshot.IsFresh ? SummaryGraph.ParseCoverage(snapshot.Stored!.CoverageJson) : snapshot.Input.Coverage,
            last is null ? null : RunView(last), snapshot.IsFresh
                ? "A maintained, derived research brief. Verify decisions against the referenced original evidence; uncertainty and imported claims remain unverified."
                : "No current summary is available. Outdated summary text is withheld; the original evidence remains available. Reading this page does not start work.");
    }
    public static SummaryRunView RunView(KnowledgeSummaryRun run) => new(run.Id, run.NodeId, run.Status, run.Automatic,
        run.Provider, run.Model, run.CreatedAt, run.StartedAt, run.CompletedAt, run.InputTokens, run.OutputTokens, run.Error);
}

public sealed class SummaryMaintenance(AtlasDb db, SummarySnapshotReader snapshots, KnowledgeSummaryService summaries,
    WorkRuntime runtime, BudgetService budgets, IResearchEngine engine, KnowledgeSummaryRuntime summaryRuntime,
    Atlas.Api.Settings.GlobalSettingsStore? global = null)
{
    public async Task<SummarySettingsView> SettingsAsync(string workspaceId, CancellationToken ct)
    {
        if (!await db.Workspaces.AsNoTracking().AnyAsync(w => w.Id == workspaceId && w.ArchivedAt == null, ct)) throw AtlasProblem.NotFound("Workspace");
        var settings = await db.Set<KnowledgeSummarySettings>().AsNoTracking().SingleOrDefaultAsync(s => s.WorkspaceId == workspaceId, ct);
        var used = await CallsTodayAsync(workspaceId, ct); var limit = global?.Current.Memory.SummaryDailyCallLimit ?? settings?.DailyCallLimit ?? 6;
        var recent = await db.Set<KnowledgeSummaryRun>().AsNoTracking().Where(r => r.WorkspaceId == workspaceId)
            .OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id).Take(20).ToListAsync(ct);
        var enabled = global?.Current.Memory.AutomaticSummaries ?? settings?.AutoRefresh ?? false;
        var providerChanged = enabled && (!engine.Info.Configured || global is null && (engine.Info.Mode != settings!.Provider || engine.Info.Model != settings.Model));
        return new(enabled, limit, used, Math.Max(0, limit - used), recent.Select(KnowledgeSummaryService.RunView).ToArray(),
            "Summary upkeep is separate from research: no web search, new topics, or campaign resume. The daily UTC allowance includes queued reservations and failed attempts; actual tokens appear when reported. Original records are retained."
            + (global is not null ? " Summary preferences and the daily allowance are global across all workspaces; manage them in Settings." : "")
            + (providerChanged ? " Automatic maintenance is paused because the selected provider/model is unavailable or changed. Review the model connection in Settings." : ""));
    }

    public async Task<SummarySettingsView> UpdateSettingsAsync(string workspaceId, SummarySettingsRequest request, CancellationToken ct)
    {
        if (global is not null)
        {
            await runtime.Writes.WaitAsync(ct);
            try
            {
                if (!await db.Workspaces.AnyAsync(w => w.Id == workspaceId && w.ArchivedAt == null, ct)) throw AtlasProblem.NotFound("Workspace");
                var current = global.Current;
                global.Update(new(current.Version, Memory: current.Memory with { AutomaticSummaries = request.AutoRefresh, SummaryDailyCallLimit = request.DailyCallLimit }), engine.Info.Model);
                if (!request.AutoRefresh)
                {
                    summaryRuntime.CancelAllAutomatic();
                    await db.Set<KnowledgeSummaryRun>().Where(r => r.Automatic && r.Status == "queued")
                        .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, "paused").SetProperty(r => r.CompletedAt, DateTime.UtcNow)
                            .SetProperty(r => r.Error, "Automatic maintenance was disabled in global Settings. No automatic retry."), ct);
                }
            }
            finally { runtime.Writes.Release(); }
            return await SettingsAsync(workspaceId, ct);
        }
        if (request.DailyCallLimit is < 1 or > 50) throw AtlasProblem.Invalid("Choose a daily summary-call allowance between 1 and 50.");
        await runtime.Writes.WaitAsync(ct);
        try
        {
            if (!await db.Workspaces.AnyAsync(w => w.Id == workspaceId && w.ArchivedAt == null, ct)) throw AtlasProblem.NotFound("Workspace");
            if (request.AutoRefresh && !engine.Info.Configured) throw AtlasProblem.Conflict("Connect a model provider before enabling automatic summary maintenance.");
            var settings = await db.Set<KnowledgeSummarySettings>().SingleOrDefaultAsync(s => s.WorkspaceId == workspaceId, ct);
            if (settings is null) { settings = new() { WorkspaceId = workspaceId }; db.Add(settings); }
            settings.AutoRefresh = request.AutoRefresh; settings.DailyCallLimit = request.DailyCallLimit; settings.UpdatedAt = DateTime.UtcNow;
            settings.Provider = engine.Info.Mode; settings.Model = engine.Info.Model;
            if (!request.AutoRefresh)
            {
                summaryRuntime.CancelAutomatic(workspaceId);
                foreach (var run in await db.Set<KnowledgeSummaryRun>().Where(r => r.WorkspaceId == workspaceId && r.Automatic && r.Status == "queued").ToListAsync(ct))
                { run.Status = "paused"; run.CompletedAt = DateTime.UtcNow; run.Error = "Automatic maintenance was disabled. No automatic retry."; }
            }
            await db.SaveChangesAsync(ct);
        }
        finally { runtime.Writes.Release(); }
        return await SettingsAsync(workspaceId, ct);
    }

    public async Task<SummaryView> RefreshAsync(string workspaceId, string nodeId, CancellationToken ct)
    {
        await runtime.Writes.WaitAsync(ct);
        try { await QueueUnderGateAsync(workspaceId, nodeId, false, ct); }
        finally { runtime.Writes.Release(); }
        return await summaries.GetAsync(workspaceId, nodeId, ct);
    }

    // Reserved with the queue row in the same transaction. A failed or interrupted
    // attempt cannot be replayed automatically under the same evidence revision.
    internal async Task<KnowledgeSummaryRun?> QueueUnderGateAsync(string workspaceId, string nodeId, bool automatic, CancellationToken ct)
    {
        var snapshot = await snapshots.ReadAsync(workspaceId, nodeId, ct);
        if (snapshot.IsFresh) return null;
        var running = await db.Set<KnowledgeSummaryRun>().FirstOrDefaultAsync(r => r.NodeId == nodeId && (r.Status == "queued" || r.Status == "running"), ct);
        if (running is not null) return running;
        var provider = engine.Info;
        if (!provider.Configured) throw AtlasProblem.Conflict("The selected model provider is unavailable. Summary maintenance was not queued.");
        var settings = await db.Set<KnowledgeSummarySettings>().AsNoTracking().SingleOrDefaultAsync(s => s.WorkspaceId == workspaceId, ct);
        if (automatic && (global is not null ? !global.Current.Memory.AutomaticSummaries
            : settings is null || !settings.AutoRefresh || settings.Provider != provider.Mode || settings.Model != provider.Model)) return null;
        if (automatic && await db.Set<KnowledgeSummaryRun>().AnyAsync(r => r.NodeId == nodeId && r.Revision == snapshot.Revision
                && (r.Status == "failed" || r.Status == "paused"), ct)) return null;
        if (await CallsTodayAsync(workspaceId, ct) >= (global?.Current.Memory.SummaryDailyCallLimit ?? settings?.DailyCallLimit ?? 6))
            throw AtlasProblem.Conflict(global is not null
                ? "The global daily summary-call ceiling is reserved. Review Usage & limits in Settings or wait until the next UTC day. Research and original evidence remain available."
                : "This workspace's daily summary-call allowance is reserved. Increase it deliberately in summary settings or wait until the next UTC day.");
        var node = await db.Nodes.SingleAsync(n => n.Id == nodeId && n.WorkspaceId == workspaceId, ct);
        await budgets.ReserveCallAsync(node, "knowledgeSummary", ct);
        var run = new KnowledgeSummaryRun { WorkspaceId = workspaceId, NodeId = nodeId, Revision = snapshot.Revision,
            Automatic = automatic, Provider = provider.Mode, Model = provider.Model };
        db.Add(run); await db.SaveChangesAsync(ct); return run;
    }
    private Task<int> CallsTodayAsync(string workspaceId, CancellationToken ct)
    {
        var day = DateTime.UtcNow.Date;
        return db.Set<KnowledgeSummaryRun>().CountAsync(r => (global != null || r.WorkspaceId == workspaceId) && r.CreatedAt >= day, ct);
    }
}

public static class KnowledgeSummaryEndpoints
{
    public static IServiceCollection AddKnowledgeSummaries(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<KnowledgeSummaryLimits>(); services.AddSingleton<KnowledgeSummaryRuntime>();
        services.AddScoped<SummarySnapshotReader>(); services.AddScoped<KnowledgeSummaryService>(); services.AddScoped<SummaryMaintenance>();
        services.AddSingleton<IKnowledgeSummaryReasoner>(provider => provider.GetRequiredService<IResearchEngine>() as IKnowledgeSummaryReasoner
            ?? throw new InvalidOperationException("The selected research engine does not support knowledge summarization."));
        if (!configuration.GetValue("Summaries:DisableWorker", configuration.GetValue("Research:DisableWorker", false)))
            services.AddHostedService<KnowledgeSummaryWorker>();
        return services;
    }
    public static IEndpointRouteBuilder MapKnowledgeSummaryEndpoints(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/summaries/{nodeId}", async (string nodeId, Workspaces.WorkspaceScope selection,
            KnowledgeSummaryService service, WorkRuntime runtime, CancellationToken ct) =>
        {
            await runtime.Writes.WaitAsync(ct);
            try { var node = await selection.RequireNodeAsync(nodeId, ct); return await service.GetAsync(node.WorkspaceId, node.Id, ct); }
            finally { runtime.Writes.Release(); }
        });
        routes.MapPost("/api/summaries/{nodeId}/refresh", async (string nodeId, Workspaces.WorkspaceScope selection,
            SummaryMaintenance service, CancellationToken ct) =>
        {
            var node = await selection.RequireNodeAsync(nodeId, ct); return await service.RefreshAsync(node.WorkspaceId, node.Id, ct);
        });
        routes.MapGet("/api/summary-settings", async (Workspaces.WorkspaceScope selection, SummaryMaintenance service, CancellationToken ct) =>
            await service.SettingsAsync((await selection.RequireAsync(ct)).Id, ct));
        routes.MapPatch("/api/summary-settings", async (SummarySettingsRequest request, Workspaces.WorkspaceScope selection,
            SummaryMaintenance service, CancellationToken ct) =>
            await service.UpdateSettingsAsync((await selection.RequireAsync(ct)).Id, request, ct));
        return routes;
    }
}
