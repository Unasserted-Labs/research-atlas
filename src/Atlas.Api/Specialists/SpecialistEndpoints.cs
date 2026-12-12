using Atlas.Api.Data;
using Atlas.Api.Integrations;
using Atlas.Api.Providers;
using Atlas.Api.Research;

namespace Atlas.Api.Specialists;

public sealed record RunKey(string IdempotencyKey);

public static class SpecialistEndpoints
{
    public static IServiceCollection AddSpecialists(this IServiceCollection services)
    {
        services.AddSingleton(sp => new SpecialistStore(Path.Combine(sp.GetRequiredService<IConfiguration>()["Research:DataPath"] ?? sp.GetRequiredService<ProviderSettings>().DataDirectory, "specialists-v1")));
        services.AddSingleton<SpecialistExecution>();
        return services;
    }

    public static IEndpointRouteBuilder MapSpecialistEndpoints(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/api/specialists");
        group.MapGet("/", (SpecialistStore store) => store.List());
        group.MapGet("/provider", (IResearchEngine engine) => engine.Info);
        group.MapGet("/history/{id}", (string id, int? offset, int? limit, SpecialistStore store) => store.History(id, offset ?? 0, limit ?? 30));
        group.MapGet("/snapshot/{id}", (string id, SpecialistStore store) => store.Snapshot(id));
        group.MapGet("/artifact/{id}", (string id, SpecialistStore store) => store.Artifact(id));
        group.MapPost("/context", (ContextRequest request, SpecialistStore store) => store.Context(request));
        group.MapPost("/remember", (ContributionRequest request, SpecialistStore store) => store.Remember(request, "owner"));
        group.MapPost("/run", (SpecialistRunRequest request, SpecialistExecution execution, CancellationToken ct) => execution.RunAsync(request, "owner", ct));
        group.MapGet("/activity", (SpecialistStore store) => store.Activity("owner"));
        group.MapGet("/status", (string key, SpecialistStore store) => store.Status("owner", key));
        group.MapPost("/cancel", (RunKey request, SpecialistExecution execution) => execution.Cancel("owner", request.IdempotencyKey));
        return routes;
    }

    // The library is installation-wide. A legacy workspace-scoped grant cannot
    // safely imply library access. Reading requires an explicit library grant.
    private static async Task<(IServiceProvider Services, IntegrationGrant Grant)> Authorize(HttpContext context, CancellationToken ct,
        string capability = GrantTokens.ControlCapability)
    {
        var services = (IServiceProvider)context.Items[typeof(SpecialistEndpoints)]!;
        var grant = (IntegrationGrant)context.Items[typeof(IntegrationGrant)]!;
        var current = await services.GetRequiredService<GrantAuthorization>()
            .RequireCurrentCapabilityAsync(grant, capability, ct);
        return (services, current);
    }

    public static IEndpointRouteBuilder MapAgentSpecialistEndpoints(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/agent/v1/specialists");
        group.MapGet("/", async (int? offset, int? limit, HttpContext context, CancellationToken ct) =>
        {
            var (services, _) = await Authorize(context, ct, "readSpecialists");
            var items = services.GetRequiredService<SpecialistStore>().List();
            var start = Math.Clamp(offset ?? 0, 0, items.Length);
            var count = Math.Clamp(limit ?? 20, 1, 100);
            return new { Items = items.Skip(start).Take(count).ToArray(), NextOffset = start + count < items.Length ? (int?)(start + count) : null };
        });
        group.MapGet("/history/{id}", async (string id, int? offset, int? limit, HttpContext context, CancellationToken ct) =>
        {
            var (services, _) = await Authorize(context, ct, "readSpecialists");
            return services.GetRequiredService<SpecialistStore>().History(id, offset ?? 0, limit ?? 30);
        });
        group.MapGet("/snapshot/{id}", async (string id, HttpContext context, CancellationToken ct) =>
        {
            var (services, _) = await Authorize(context, ct, "readSpecialists");
            return services.GetRequiredService<SpecialistStore>().Snapshot(id);
        });
        group.MapGet("/artifact/{id}", async (string id, HttpContext context, CancellationToken ct) =>
        {
            var (services, _) = await Authorize(context, ct, "readSpecialists");
            return services.GetRequiredService<SpecialistStore>().Artifact(id);
        });
        group.MapPost("/context", async (ContextRequest request, HttpContext context, CancellationToken ct) =>
        {
            var (services, _) = await Authorize(context, ct, "readSpecialists");
            return services.GetRequiredService<SpecialistStore>().Context(request);
        });
        group.MapPost("/remember", async (ContributionRequest request, HttpContext context, CancellationToken ct) =>
        {
            var (services, _) = await Authorize(context, ct);
            var runtime = services.GetRequiredService<WorkRuntime>();
            await runtime.Writes.WaitAsync(ct);
            try
            {
                var (_, grant) = await Authorize(context, ct);
                return services.GetRequiredService<SpecialistStore>().Remember(request, "agent:" + grant.Id);
            }
            finally { runtime.Writes.Release(); }
        });
        group.MapPost("/learn", async (SpecialistRunRequest request, HttpContext context, CancellationToken ct) =>
        {
            var (services, grant) = await Authorize(context, ct);
            if (request.Mode != "learn") throw AtlasProblem.Invalid("This operation requires explicit learning authorization.");
            return await services.GetRequiredService<SpecialistExecution>().RunAsync(request, "agent:" + grant.Id, ct,
                async token => { _ = await Authorize(context, token); });
        });
        group.MapGet("/status", async (string key, HttpContext context, CancellationToken ct) =>
        {
            var (services, grant) = await Authorize(context, ct);
            return services.GetRequiredService<SpecialistStore>().Status("agent:" + grant.Id, key);
        });
        group.MapPost("/cancel", async (RunKey request, HttpContext context, CancellationToken ct) =>
        {
            var (services, grant) = await Authorize(context, ct);
            return services.GetRequiredService<SpecialistExecution>().Cancel("agent:" + grant.Id, request.IdempotencyKey);
        });
        return routes;
    }
}
