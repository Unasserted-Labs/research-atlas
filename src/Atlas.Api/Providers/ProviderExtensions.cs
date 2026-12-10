using Atlas.Api.Research;
using Atlas.Api.Data;
using Atlas.Api.Ingestion;
using Atlas.Api.Campaigns;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Api.Providers;

public static class ProviderExtensions
{
    public static IServiceCollection AddResearchEngine(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = new ProviderSettings(configuration);
        services.AddSingleton(settings);
        var keyDirectory = Path.Combine(settings.DataDirectory, "protection-keys");
        Directory.CreateDirectory(keyDirectory);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(keyDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        services.AddDataProtection().SetApplicationName("ResearchAtlas.V0").PersistKeysToFileSystem(new DirectoryInfo(keyDirectory));
        services.AddHttpClient("provider-auth", http => http.Timeout = TimeSpan.FromSeconds(45))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        services.AddHttpClient("provider-responses", http => http.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        services.AddSingleton<ChatGptAuthService>();
        services.AddSingleton<IResearchEngine, ResearchEngine>();
        services.AddSingleton<IImportPlanner, ImportPlanner>();
        return services;
    }

    public static IEndpointRouteBuilder MapProviderEndpoints(this IEndpointRouteBuilder routes)
    {
        const string stateCookie = "atlas-oauth-state";
        routes.MapGet("/api/provider/auth/status", (ChatGptAuthService auth) => Results.Ok(auth.Status));
        routes.MapPost("/api/provider/auth/start", (SignInRequest request, ChatGptAuthService auth, HttpContext context) =>
        {
            try
            {
                var started = auth.BeginSignIn(request.NewAccount);
                context.Response.Cookies.Append(stateCookie, started.State, new CookieOptions
                {
                    HttpOnly = true, Secure = false, SameSite = SameSiteMode.Lax,
                    MaxAge = TimeSpan.FromMinutes(10), Path = "/", IsEssential = true
                });
                context.Response.Headers.CacheControl = "no-store";
                return Results.Ok(new { started.AuthorizationUrl });
            }
            catch (ProviderException error) { return Problem(error); }
        });
        routes.MapGet("/auth/callback", async (HttpContext context, ChatGptAuthService auth, ProviderSettings settings) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            try
            {
                await auth.CompleteSignInAsync(context.Request.Query["state"], context.Request.Cookies[stateCookie],
                    context.Request.Query["code"], context.Request.Query["client_id"], context.Request.Query["error"], context.RequestAborted);
                // A successful reconnect clears a previous auth pause, without switching billing providers.
                settings.ResumeChatGpt();
                return Results.Redirect(auth.UiRedirect(auth.Status.PlanEnabled ? "connected" : "no-plan-permission"));
            }
            catch (Exception error) when (error is ProviderException or HttpRequestException or System.Security.Cryptography.CryptographicException or System.Text.Json.JsonException)
            {
                return Results.Redirect(auth.UiRedirect("error"));
            }
            finally { context.Response.Cookies.Delete(stateCookie, new CookieOptions { Path = "/" }); }
        });
        routes.MapPost("/api/provider/auth/logout", async (ChatGptAuthService auth, CancellationToken ct) =>
        {
            var detail = await auth.SignOutAsync(ct);
            return Results.Ok(new { Connected = false, Detail = detail });
        });
        routes.MapGet("/api/provider/models", async (ChatGptAuthService auth, CancellationToken ct) =>
        {
            try { return Results.Ok(new { Models = await auth.ListModelsAsync(ct) }); }
            catch (ProviderException error) { return Problem(error); }
        });
        routes.MapPost("/api/provider/config", async (ProviderConfigurationRequest request, ProviderSettings settings, IResearchEngine engine,
            ChatGptAuthService auth, WorkRuntime runtime, ResearchLimits limits, AtlasDb db, CancellationToken ct) =>
        {
            try
            {
                var mode = request.Mode?.Trim().ToLowerInvariant() ?? "";
                if (mode == "chatgpt" && auth.Status.PlanEnabled)
                {
                    var model = string.IsNullOrWhiteSpace(request.Model) ? settings.Current.Model : request.Model.Trim();
                    var available = await auth.ListModelsAsync(ct);
                    if (!available.Any(x => x.Id == model))
                        throw new ProviderException("Choose a model from the connected ChatGPT account's current model list.", 400);
                }
                await runtime.Writes.WaitAsync(ct);
                var slots = 0;
                try
                {
                    if (await db.Set<ResearchCampaign>().AnyAsync(c => c.Status == "queued" || c.Status == "running", ct))
                        throw new ProviderException("Pause or finish active research campaigns before changing provider settings.", 409);
                    if (await db.Jobs.AnyAsync(x => x.Status == "queued" || x.Status == "running", ct))
                        throw new ProviderException("Finish or cancel queued and running research before changing provider settings.", 409);
                    if (await db.Imports.AnyAsync(x => x.Status == "queued" || x.Status == "analyzing", ct))
                        throw new ProviderException("Finish or cancel queued and analyzing imports before changing provider settings.", 409);
                    if (await db.OrganizationPreviews.AnyAsync(x => x.Status == "queued" || x.Status == "analyzing", ct))
                        throw new ProviderException("Finish or cancel organization previews before changing provider settings.", 409);
                    for (; slots < limits.Concurrency; slots++)
                        if (!runtime.Executions.Wait(0))
                            throw new ProviderException("Wait for the current chat or research response before changing provider settings.", 409);
                    settings.Update(mode, request.Model);
                    return Results.Ok(engine.Info);
                }
                finally
                {
                    if (slots > 0) runtime.Executions.Release(slots);
                    runtime.Writes.Release();
                }
            }
            catch (ProviderException error) { return Problem(error); }
        });
        return routes;
    }

    private static IResult Problem(ProviderException error) => Results.Problem(title: "Provider connection", detail: error.Message,
        statusCode: error.StatusCode is >= 400 and <= 599 ? error.StatusCode : 502);
}
