using Atlas.Api.Continuity;
using System.Net;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

namespace Atlas.Api.Integrations;

/// <summary>A distinct loopback-only surface. It never maps owner APIs, or uses cookies.</summary>
public sealed class AgentApiHost(ProjectRegistry projects, IConfiguration configuration,
    ILogger<AgentApiHost> logger) : IHostedService, IAsyncDisposable, IDisposable
{
    private readonly SemaphoreSlim startGate = new(1, 1);
    private WebApplication? server;
    public bool Enabled => server is not null;
    public string? Error { get; private set; }
    public string Url { get; private set; } = "http://127.0.0.1:" + configuration.GetValue("Integrations:AgentPort", 5189);

    public async Task StartAsync(CancellationToken ct)
    {
        if (projects.List().Length == 0) return;
        try { await EnsureStartedAsync(ct); }
        catch (AtlasProblem) { logger.LogWarning("The local agent listener could not start. Review the project connection settings."); }
    }

    public async Task EnsureStartedAsync(CancellationToken ct)
    {
        await startGate.WaitAsync(ct);
        try
        {
            if (server is not null) return;
            var port = configuration.GetValue("Integrations:AgentPort", 5189);
            if (port is < 0 or > 65535) throw AtlasProblem.Invalid("Integrations:AgentPort must be a valid local TCP port.");
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], ApplicationName = typeof(AgentApiHost).Assembly.FullName });
            builder.Configuration.Sources.Clear();
            builder.Logging.ClearProviders(); // Agent payloads and credentials never enter HTTP logs.
            builder.WebHost.ConfigureKestrel(options =>
            {
                options.Listen(IPAddress.Loopback, port);
                options.Limits.MaxRequestBodySize = 512 * 1024;
                options.AddServerHeader = false;
            });
            var next = builder.Build();
            next.Use(async (context, continuation) =>
            {
                try
                {
                    if (context.Connection.RemoteIpAddress is not null && !IPAddress.IsLoopback(context.Connection.RemoteIpAddress)) throw AtlasProblem.Unauthorized();
                    if (context.Request.Headers.ContainsKey("Origin") || context.Request.Headers["Sec-Fetch-Site"] == "cross-site")
                        throw new AtlasProblem(403, "Browser origin rejected", "The agent listener accepts only local tool clients, not browser requests.");
                    if (context.Request.Host.Host is not ("127.0.0.1" or "localhost" or "[::1]")) throw AtlasProblem.Unauthorized();
                    if (!context.Request.Path.StartsWithSegments("/agent/v1/project"))
                        throw AtlasProblem.NotFound("Agent route");
                    context.Items[typeof(Project)] = projects.Authenticate(context);
                    if (context.Request.Method is not ("GET" or "HEAD") &&
                        !string.Equals(context.Request.ContentType?.Split(';')[0].Trim(), "application/json", StringComparison.OrdinalIgnoreCase))
                        throw new AtlasProblem(415, "JSON required", "Agent mutations require an application/json body.");
                    context.Response.Headers.CacheControl = "no-store";
                    await continuation();
                }
                catch (AtlasProblem problem)
                {
                    if (!context.Response.HasStarted) await Results.Problem(statusCode: problem.Status, title: problem.Title, detail: problem.Message).ExecuteAsync(context);
                }
                catch (BadHttpRequestException problem)
                {
                    if (!context.Response.HasStarted) await Results.Problem(statusCode: problem.StatusCode, title: "Invalid agent request", detail: "The request body or parameters are invalid.").ExecuteAsync(context);
                }
                catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
                catch (Exception)
                {
                    if (!context.Response.HasStarted) await Results.Problem(statusCode: 500, title: "Agent request failed", detail: "The local request could not be completed. Inspect its status or retry with the same idempotency key.").ExecuteAsync(context);
                }
            });
            next.MapProjectAdapter(projects);
            try { await next.StartAsync(ct); }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                await next.DisposeAsync();
                Error = $"The agent port {port} could not be opened on 127.0.0.1. Close the conflicting local process or configure Integrations:AgentPort and restart Atlas.";
                throw new AtlasProblem(503, "Agent listener unavailable", Error);
            }
            Url = next.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single().TrimEnd('/');
            Error = null; server = next;
            projects.StartCodexSessions(Url);
        }
        finally { startGate.Release(); }
    }
    public async Task StopAsync(CancellationToken ct)
    {
        await startGate.WaitAsync(ct);
        try { if (server is { } app) { server = null; projects.EndCodexSessions(); await app.StopAsync(ct); await app.DisposeAsync(); } }
        finally { startGate.Release(); }
    }
    public async ValueTask DisposeAsync() => await StopAsync(CancellationToken.None);
    public void Dispose() => StopAsync(CancellationToken.None).GetAwaiter().GetResult();
}
