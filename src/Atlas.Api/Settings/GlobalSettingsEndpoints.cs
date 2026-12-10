namespace Atlas.Api.Settings;

public static class GlobalSettingsEndpoints
{
    public static IServiceCollection AddGlobalSettings(this IServiceCollection services) =>
        services.AddSingleton<GlobalSettingsStore>().AddScoped<GlobalSettingsApplication>();

    public static IEndpointRouteBuilder MapGlobalSettingsEndpoints(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/settings", (GlobalSettingsApplication app) => app.Read());
        routes.MapPatch("/api/settings", (GlobalSettingsChange change, GlobalSettingsApplication app, CancellationToken ct) => app.UpdateAsync(change, ct));
        routes.MapGet("/api/settings/usage", (GlobalSettingsApplication app, CancellationToken ct) => app.UsageAsync(ct));
        return routes;
    }
}
