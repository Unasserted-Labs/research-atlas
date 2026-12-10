using Atlas.Api.Data;
using Atlas.Api.KnowledgeSummaries;
using Atlas.Api.Research;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Api.Settings;

public static class GlobalSettingsEndpoints
{
    public static IServiceCollection AddGlobalSettings(this IServiceCollection services) =>
        services.AddSingleton<GlobalSettingsStore>();

    public static IEndpointRouteBuilder MapGlobalSettingsEndpoints(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/settings", (GlobalSettingsStore settings) => settings.Current);
        routes.MapPatch("/api/settings", async (GlobalSettingsChange change, GlobalSettingsStore settings,
            IResearchEngine engine, WorkRuntime runtime, KnowledgeSummaryRuntime summaries, AtlasDb db, CancellationToken ct) =>
        {
            await runtime.Writes.WaitAsync(ct);
            try
            {
                var saved = settings.Update(change, engine.Info.Model);
                if (!saved.Memory.AutomaticSummaries)
                {
                    summaries.CancelAllAutomatic();
                    await db.Set<KnowledgeSummaryRun>().Where(r => r.Automatic && r.Status == "queued")
                        .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, "paused")
                            .SetProperty(r => r.CompletedAt, DateTime.UtcNow)
                            .SetProperty(r => r.Error, "Automatic summaries were disabled in global Settings. No automatic retry."), ct);
                }
                return saved;
            }
            finally { runtime.Writes.Release(); }
        });
        routes.MapGet("/api/settings/usage", async (AtlasDb db, CancellationToken ct) =>
        {
            var today = DateTime.UtcNow.Date;
            var calls = await db.Calls.AsNoTracking().Where(c => c.CreatedAt >= today).Select(c => c.Kind).ToListAsync(ct);
            var summaries = await db.Set<KnowledgeSummaryRun>().AsNoTracking().OrderByDescending(r => r.CreatedAt).Take(30).ToListAsync(ct);
            return new { ModelCallsToday = calls.Count, SummaryCallsToday = await db.Set<KnowledgeSummaryRun>().CountAsync(r => r.CreatedAt >= today, ct),
                ReservedCallsByKind = calls.GroupBy(kind => kind.StartsWith("conversationAuto:", StringComparison.Ordinal) ? "conversationSummary" : kind)
                    .Select(group => new { Kind = group.Key, Calls = group.Count() }).OrderByDescending(g => g.Calls),
                RecentSummaryRuns = summaries.Select(KnowledgeSummaryService.RunView),
                InputTokens = (long?)null, OutputTokens = (long?)null, UsageComplete = false,
                Notice = "Global UTC-day call reservations include failed and interrupted attempts. Provider-reported token usage remains on individual chat/research/summary records; Atlas does not fabricate a complete account token total or dollar estimate." };
        });
        return routes;
    }
}
