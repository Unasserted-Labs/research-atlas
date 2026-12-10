using Atlas.Api.Research;
using Atlas.Api.Ingestion;
using Microsoft.AspNetCore.DataProtection;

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
        services.AddScoped<ProviderControl>();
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
        routes.MapPost("/api/provider/auth/logout", (ProviderControl control, CancellationToken ct) => control.DisconnectAsync(ct));
        routes.MapGet("/api/provider/models", async (ProviderControl control, CancellationToken ct) =>
        {
            try { return Results.Ok(await control.ModelsAsync(ct)); }
            catch (ProviderException error) { return Problem(error); }
        });
        routes.MapPost("/api/provider/config", async (ProviderConfigurationRequest request, ProviderControl control, CancellationToken ct) =>
        {
            try { return Results.Ok(await control.ConfigureAsync(request, ct)); }
            catch (ProviderException error) { return Problem(error); }
        });
        return routes;
    }

    private static IResult Problem(ProviderException error) => Results.Problem(title: "Provider connection", detail: error.Message,
        statusCode: error.StatusCode is >= 400 and <= 599 ? error.StatusCode : 502);
}
