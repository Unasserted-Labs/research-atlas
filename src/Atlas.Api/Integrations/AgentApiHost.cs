using System.Net;
using Atlas.Api.Data;
using Atlas.Api.Research;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Api.Integrations;

/// <summary>A distinct loopback-only surface. It never maps owner APIs, uses cookies, or selects a workspace from a header.</summary>
public sealed class AgentApiHost(IServiceScopeFactory scopes, IConfiguration configuration,
    ILogger<AgentApiHost> logger) : IHostedService, IAsyncDisposable, IDisposable
{
    private readonly SemaphoreSlim startGate = new(1, 1);
    private WebApplication? server;
    public bool Enabled => server is not null;
    public string? Error { get; private set; }
    public string Url { get; private set; } = "http://127.0.0.1:" + configuration.GetValue("Integrations:AgentPort", 5189);

    public async Task StartAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        if (!await scope.ServiceProvider.GetRequiredService<AtlasDb>().Set<IntegrationGrant>().AnyAsync(g => g.RevokedAt == null, ct)) return;
        try { await EnsureStartedAsync(ct); }
        catch (AtlasProblem) { logger.LogWarning("The local agent listener could not start. Review Agent connections settings for its safe error message."); }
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
                options.Limits.MaxRequestBodySize = 8 * 1024 * 1024;
                options.AddServerHeader = false;
            });
            var next = builder.Build();
            next.Use(async (context, continuation) =>
            {
                try
                {
                    if (context.Connection.RemoteIpAddress is not null && !IPAddress.IsLoopback(context.Connection.RemoteIpAddress)) throw GrantTokens.Unauthorized();
                    if (context.Request.Headers.ContainsKey("Origin") || context.Request.Headers["Sec-Fetch-Site"] == "cross-site")
                        throw new AtlasProblem(403, "Browser origin rejected", "The agent listener accepts only local tool clients, not browser requests.");
                    if (context.Request.Host.Host is not ("127.0.0.1" or "localhost" or "[::1]")) throw GrantTokens.Unauthorized();
                    await using var requestScope = scopes.CreateAsyncScope();
                    var authorization = requestScope.ServiceProvider.GetRequiredService<GrantAuthorization>();
                    var grant = await authorization.AuthenticateAsync(GrantTokens.Bearer(context), context.RequestAborted);
                    // Full-control backup restores need the same envelope allowance
                    // as the owner API. Ordinary scoped tool requests retain 8 MiB.
                    if (context.Request.Method == "POST" && context.Request.Path == "/agent/v1/actions"
                        && grant.Capabilities.Contains("controlAtlas", StringComparer.Ordinal)
                        && context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodyLimit)
                        bodyLimit.MaxRequestBodySize = AgentActionApplication.MaxRequestBytes;
                    context.Items[typeof(IntegrationGrant)] = grant;
                    context.Items[typeof(AgentApplication)] = requestScope.ServiceProvider.GetRequiredService<AgentApplication>();
                    context.Items[typeof(AgentActionApplication)] = requestScope.ServiceProvider.GetRequiredService<AgentActionApplication>();
                    context.Items[typeof(Atlas.Api.Knowledge.KnowledgeReader)] = requestScope.ServiceProvider.GetRequiredService<Atlas.Api.Knowledge.KnowledgeReader>();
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
            next.MapGet("/agent/v1/info", (HttpContext context) => new { Grant(context).ScopeNodeId, Grant(context).Name, Grant(context).Capabilities,
                Notice = Grant(context).Capabilities.Contains("controlAtlas")
                    ? "This connection has owner-delegated full Atlas control across workspaces. Use the action catalog to approve research, accept measurements, resume campaigns and manage research data and settings. Credential and grant administration remain owner-only."
                    : "Only this grant's current subtree is accessible. Requests await review. The owner can enable Full Atlas control in Connections to delegate actions." });
            next.MapGet("/agent/v1/actions", (string? action, string? category, HttpContext context, CancellationToken token) =>
                Operator(context).ListAsync(Grant(context), token, action, category));
            next.MapPost("/agent/v1/actions", (AgentActionRequest body, HttpContext context, CancellationToken token) =>
                Operator(context).ExecuteAsync(Grant(context), body, token));
            next.MapGet("/agent/v1/actions/{id}", (string id, int? offset, int? length, HttpContext context, CancellationToken token) =>
                Operator(context).GetAsync(Grant(context), id, offset, length, token));
            next.MapGet("/agent/v1/search", (string query, int? limit, HttpContext context, CancellationToken token) =>
                Application(context).SearchAsync(Grant(context), query, limit ?? 10, token));
            next.MapGet("/agent/v1/research", (string? nodeId, HttpContext context, CancellationToken token) => Application(context).GetResearchAsync(Grant(context), nodeId, token));
            next.MapGet("/agent/v1/citations/{id}", (string id, HttpContext context, CancellationToken token) => Application(context).GetCitationAsync(Grant(context), id, token));
            next.MapGet("/agent/v1/requests/{id}", (string id, HttpContext context, CancellationToken token) => Application(context).GetRequestAsync(Grant(context), id, token));
            next.MapPost("/agent/v1/investigations", (AgentInvestigationRequest body, HttpContext context, CancellationToken token) => Application(context).RequestResearchAsync(Grant(context), body, token));
            next.MapPost("/agent/v1/evidence", (AgentEvidenceRequest body, HttpContext context, CancellationToken token) => Application(context).SubmitEvidenceAsync(Grant(context), body, token));
            next.MapPost("/agent/v1/imports", (AgentImportRequest body, HttpContext context, CancellationToken token) => Application(context).SubmitImportAsync(Grant(context), body, token));
            next.MapGet("/agent/v1/topics", (string? nodeId, string? question, HttpContext context, CancellationToken token) => Application(context).GetTopicAsync(Grant(context), nodeId, question, token));
            next.MapGet("/agent/v1/campaigns", (string? campaignId, HttpContext context, CancellationToken token) => Application(context).GetCampaignStatusAsync(Grant(context), campaignId, token));
            next.MapGet("/agent/v1/campaigns/{id}/result", (string id, HttpContext context, CancellationToken token) => Application(context).GetCampaignResultAsync(Grant(context), id, token));
            next.MapPost("/agent/v1/campaigns", (AgentCampaignRequest body, HttpContext context, CancellationToken token) => Application(context).RequestCampaignAsync(Grant(context), body, token));
            next.MapPost("/agent/v1/experiments", (AgentExperimentRequest body, HttpContext context, CancellationToken token) => Application(context).SubmitExperimentAsync(Grant(context), body, token));
            next.MapPost("/agent/v1/knowledge/read", (AgentKnowledgeRequest body, HttpContext context, CancellationToken token) =>
                Application(context).ReadKnowledgeAsync(Grant(context), body,
                    (Atlas.Api.Knowledge.KnowledgeReader)context.Items[typeof(Atlas.Api.Knowledge.KnowledgeReader)]!, token));
            try { await next.StartAsync(ct); }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                await next.DisposeAsync();
                Error = $"The agent port {port} could not be opened on 127.0.0.1. Close the conflicting local process or configure Integrations:AgentPort and restart Atlas.";
                throw new AtlasProblem(503, "Agent listener unavailable", Error);
            }
            Url = next.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single().TrimEnd('/');
            Error = null; server = next;
        }
        finally { startGate.Release(); }
    }
    private static IntegrationGrant Grant(HttpContext context) => (IntegrationGrant)context.Items[typeof(IntegrationGrant)]!;
    private static AgentApplication Application(HttpContext context) => (AgentApplication)context.Items[typeof(AgentApplication)]!;
    private static AgentActionApplication Operator(HttpContext context) => (AgentActionApplication)context.Items[typeof(AgentActionApplication)]!;
    public async Task StopAsync(CancellationToken ct)
    {
        await startGate.WaitAsync(ct);
        try { if (server is { } app) { server = null; await app.StopAsync(ct); await app.DisposeAsync(); } }
        finally { startGate.Release(); }
    }
    public async ValueTask DisposeAsync() => await StopAsync(CancellationToken.None);
    public void Dispose() => StopAsync(CancellationToken.None).GetAwaiter().GetResult();
}
