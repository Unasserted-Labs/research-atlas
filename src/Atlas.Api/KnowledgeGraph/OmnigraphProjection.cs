using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Atlas.Api.Data;
using Atlas.Api.Research;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Api.KnowledgeGraph;

public sealed record GraphStatus(bool Enabled, string Status, string Graph,
    DateTime? LastSyncedAt, int NodeCount, string Detail);

/// <summary>
/// An optional, idempotent knowledge projection. SQL remains the durable source
/// for work and approvals. After a restart the full current state is reconciled,
/// so no event can be lost between a database commit and a network write.
/// V0 has no deletion endpoint; historical evidence is retained.
/// </summary>
public sealed class OmnigraphProjection(
    IServiceScopeFactory scopes, IHttpClientFactory clients,
    IConfiguration configuration, WorkRuntime runtime,
    ILogger<OmnigraphProjection> logger) : BackgroundService
{
    private readonly string? _baseUrl = configuration["Omnigraph:Url"];
    private readonly string _graph = configuration["Omnigraph:Graph"] ?? "research";
    private readonly string? _token = configuration["Omnigraph:Token"];
    private readonly SemaphoreSlim _signal = new(0, 1);
    private string? _lastHash;
    private int _force;
    private volatile GraphStatus _status = new(
        !string.IsNullOrWhiteSpace(configuration["Omnigraph:Url"]),
        string.IsNullOrWhiteSpace(configuration["Omnigraph:Url"]) ? "disabled" : "waiting",
        configuration["Omnigraph:Graph"] ?? "research", null, 0,
        string.IsNullOrWhiteSpace(configuration["Omnigraph:Url"])
            ? "Optional. The research tree and saved evidence work without Omnigraph."
            : "Waiting to project saved research to Omnigraph.");

    public GraphStatus Status => _status;
    public void RequestSync()
    {
        if (!_status.Enabled) throw AtlasProblem.Conflict("Configure Omnigraph:Url, Graph, and Token on the server first.");
        Interlocked.Exchange(ref _force, 1);
        if (_signal.CurrentCount == 0) { try { _signal.Release(); } catch (SemaphoreFullException) { } }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_status.Enabled) return;
        if (!Uri.TryCreate(_baseUrl, UriKind.Absolute, out var endpoint)
            || !(endpoint.Scheme == "https" || endpoint.Scheme == "http" && endpoint.IsLoopback)
            || !string.IsNullOrEmpty(endpoint.UserInfo) || !string.IsNullOrEmpty(endpoint.Query)
            || !string.IsNullOrEmpty(endpoint.Fragment) || string.IsNullOrWhiteSpace(_token)
            || string.IsNullOrWhiteSpace(_graph) || _graph.Contains('/') || _graph.Contains('\\'))
        {
            _status = _status with { Status = "error", Detail = "Configure a trusted HTTPS Omnigraph URL (HTTP is allowed on loopback), graph name, and bearer token." };
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try { await ProjectAsync(endpoint, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception exception)
            {
                // Do not echo remote response bodies or credential-bearing URLs.
                logger.LogWarning("Omnigraph projection failed ({ExceptionType}). Research remains saved locally.", exception.GetType().Name);
                _status = _status with { Status = "error", Detail = exception is GraphProjectionException known
                    ? known.Message : "Omnigraph could not be reached. Saved research is intact; projection will retry." };
            }
            try { await _signal.WaitAsync(TimeSpan.FromSeconds(15), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }

    private async Task ProjectAsync(Uri endpoint, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        string payload;
        int nodeCount;
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var nodes = await db.Nodes.AsNoTracking().Include(n => n.Findings).Include(n => n.Sources).ToListAsync(ct);
            if (nodes.Count == 0) return;
            var workspace = await db.Workspaces.AsNoTracking().SingleAsync(ct);
            var proposals = await db.Proposals.AsNoTracking().ToListAsync(ct);
            var messages = await db.Messages.AsNoTracking().ToListAsync(ct);
            payload = BuildNdjson(workspace, nodes, proposals, messages);
            nodeCount = nodes.Count;
        }
        finally { runtime.Writes.Release(); }
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
        if (hash == _lastHash && Interlocked.Exchange(ref _force, 0) == 0) return;
        Interlocked.Exchange(ref _force, 0);
        var route = new Uri(endpoint.AbsoluteUri.TrimEnd('/') + "/graphs/" + Uri.EscapeDataString(_graph) + "/load");
        using var request = new HttpRequestMessage(HttpMethod.Post, route);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        request.Headers.Add("Omnigraph-Http-Api", "0.14");
        request.Content = JsonContent.Create(new { data = payload, mode = "merge", branch = "main" });
        using var response = await clients.CreateClient("omnigraph").SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            throw new GraphProjectionException($"Omnigraph returned HTTP {(int)response.StatusCode}. Check the schema, graph name, and server credential.");
        if (!response.Headers.TryGetValues("Omnigraph-Http-Api", out var versions) || versions.SingleOrDefault() != "0.14")
            throw new GraphProjectionException("The Omnigraph HTTP contract differs from the supported 0.14 contract.");
        using var body = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        var result = body.RootElement;
        if (result.TryGetProperty("rejected_count", out var rejected) && rejected.GetInt32() > 0)
            throw new GraphProjectionException("Omnigraph rejected projection records. Check the supplied schema; local research remains intact.");
        if (!result.TryGetProperty("status", out var state) || state.GetString() is not ("published" or "nothing_published"))
            throw new GraphProjectionException("Omnigraph did not confirm a published projection. Local research remains intact.");
        _lastHash = hash;
        _status = _status with { Status = "synced", LastSyncedAt = DateTime.UtcNow, NodeCount = nodeCount,
            Detail = "Saved topics, findings, sources, decisions, and conversations are projected to Omnigraph." };
    }

    public static string BuildNdjson(Workspace workspace, IReadOnlyList<ResearchNode> nodes,
        IReadOnlyList<Proposal> proposals, IReadOnlyList<ChatMessage> messages)
    {
        var lines = new List<string>();
        var edges = new List<string>();
        void Node(string type, string id, object data) => lines.Add(JsonSerializer.Serialize(new { type, id, data }));
        void Edge(string edge, string from, string to) => edges.Add(JsonSerializer.Serialize(new
            { edge, id = $"{edge}:{from}:{to}", from, to, data = new { } }));
        foreach (var node in nodes.OrderBy(n => n.Id))
        {
            Node("ResearchNode", node.Id, new { slug = node.Id, title = node.Title, question = node.Question,
                summary = node.Summary, kind = node.Kind, status = node.Status,
                instructions = node.Id == workspace.RootNodeId ? workspace.Instructions : "" });
            if (node.ParentId is not null) Edge("Contains", node.ParentId, node.Id);
            foreach (var source in node.Sources.OrderBy(s => s.Id))
            {
                Node("Source", source.Id, new { slug = source.Id, title = source.Title, url = source.Url, excerpt = source.Excerpt });
                Edge("HasSource", node.Id, source.Id);
            }
            foreach (var finding in node.Findings.OrderBy(f => f.Id))
            {
                Node("Finding", finding.Id, new { slug = finding.Id, text = finding.Text, confidence = finding.Confidence });
                Edge("HasFinding", node.Id, finding.Id);
                foreach (var id in finding.SourceIds.Order()) Edge("Supports", id, finding.Id);
            }
        }
        foreach (var proposal in proposals.OrderBy(p => p.Id))
        {
            Node("ResearchProposal", proposal.Id, new { slug = proposal.Id, title = proposal.Title,
                question = proposal.Question, rationale = proposal.Rationale, status = proposal.Status });
            Edge("ProposedUnder", proposal.Id, proposal.ParentNodeId);
            if (proposal.NodeId is not null) Edge("BecameTopic", proposal.Id, proposal.NodeId);
        }
        foreach (var message in messages.OrderBy(m => m.Id))
        {
            Node("ConversationMessage", message.Id, new { slug = message.Id, role = message.Role, content = message.Content,
                createdAt = message.CreatedAt.ToString("O") });
            Edge("ConversationIn", message.Id, message.NodeId);
        }
        return string.Join('\n', lines.Concat(edges)) + "\n";
    }

    private sealed class GraphProjectionException(string message) : Exception(message);
}

public static class KnowledgeGraphExtensions
{
    public static IServiceCollection AddKnowledgeGraph(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddHttpClient("omnigraph", client => client.Timeout = TimeSpan.FromSeconds(30));
        services.AddSingleton<OmnigraphProjection>();
        services.AddHostedService(provider => provider.GetRequiredService<OmnigraphProjection>());
        return services;
    }

    public static WebApplication MapKnowledgeGraphEndpoints(this WebApplication app)
    {
        app.MapGet("/api/graph/status", (OmnigraphProjection graph) => Results.Ok(graph.Status));
        app.MapPost("/api/graph/sync", (OmnigraphProjection graph) =>
        {
            graph.RequestSync(); return Results.Accepted("/api/graph/status", graph.Status);
        });
        return app;
    }
}
