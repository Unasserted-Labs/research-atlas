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

public sealed record GraphImport(string Id, string TargetNodeId, string FileName,
    string ContentHash, int LineCount, DateTime UpdatedAt, string[] AppliedNodeIds);

/// <summary>
/// An optional, idempotent knowledge projection. SQL remains the durable source
/// for work and approvals. After a restart the full current state is reconciled,
/// so no event can be lost between a database commit and a network write.
/// Archived records remain present and their queryable relationships become inactive.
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
    private bool _legacyHierarchyCleaned;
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
            var workspaces = await db.Workspaces.AsNoTracking().ToListAsync(ct);
            var proposals = await db.Proposals.AsNoTracking().ToListAsync(ct);
            var messages = await db.Messages.AsNoTracking().ToListAsync(ct);
            // Drafts stay outside the accepted knowledge graph. The original Markdown
            // stays in SQL; the graph records its immutable identity and provenance link.
            var imports = await db.Set<MarkdownImport>().AsNoTracking().Where(i => i.Status == "applied")
                .Select(i => new GraphImport(i.Id, i.TargetNodeId, i.FileName, i.ContentHash,
                    i.LineCount, i.UpdatedAt, i.AppliedNodeIds)).ToListAsync(ct);
            var relations = await db.NodeRelations.AsNoTracking().ToListAsync(ct);
            var links = await db.EvidenceLinks.AsNoTracking().ToListAsync(ct);
            payload = BuildNdjson(workspaces, nodes, proposals, messages, imports, relations, links);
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
        // V0/V0.1 keyed Contains by both endpoints. V0.2 keys it by child so a
        // reparent updates one edge. Retire only the old Atlas-generated IDs once
        // the complete replacement projection is accepted; never replace a graph.
        if (!_legacyHierarchyCleaned)
        {
            using var cleanup = new HttpRequestMessage(HttpMethod.Post,
                new Uri(endpoint.AbsoluteUri.TrimEnd('/') + "/graphs/" + Uri.EscapeDataString(_graph) + "/mutate"));
            cleanup.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
            cleanup.Headers.Add("Omnigraph-Http-Api", "0.14");
            cleanup.Content = JsonContent.Create(new { query = "query atlas_upgrade_hierarchy($prefix: String) { delete Contains where @id starts_with $prefix }",
                name = "atlas_upgrade_hierarchy", @params = new { prefix = "Contains:" }, branch = "main" });
            using var cleaned = await clients.CreateClient("omnigraph").SendAsync(cleanup, ct);
            if (!cleaned.IsSuccessStatusCode || !cleaned.Headers.TryGetValues("Omnigraph-Http-Api", out var cleanupVersions)
                || cleanupVersions.SingleOrDefault() != "0.14")
                throw new GraphProjectionException("The new projection is saved, but legacy hierarchy cleanup could not be confirmed. Check graph change permission; Atlas will retry.");
            _legacyHierarchyCleaned = true;
        }
        _lastHash = hash;
        _status = _status with { Status = "synced", LastSyncedAt = DateTime.UtcNow, NodeCount = nodeCount,
            Detail = "Workspaces, current hierarchy, conceptual relationships, evidence associations, imports, and conversations are projected to Omnigraph." };
    }

    public static string BuildNdjson(Workspace workspace, IReadOnlyList<ResearchNode> nodes,
        IReadOnlyList<Proposal> proposals, IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<GraphImport>? imports = null) => BuildNdjson([workspace], nodes, proposals, messages, imports, [], []);

    public static string BuildNdjson(IReadOnlyList<Workspace> workspaces, IReadOnlyList<ResearchNode> nodes,
        IReadOnlyList<Proposal> proposals, IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<GraphImport>? imports, IReadOnlyList<NodeRelation> relations, IReadOnlyList<EvidenceLink> links)
    {
        var lines = new List<string>();
        var edges = new List<string>();
        void Node(string type, string id, object data) => lines.Add(JsonSerializer.Serialize(new { type, id, data }));
        void Edge(string edge, string from, string to, object? data = null, string? id = null) => edges.Add(JsonSerializer.Serialize(new
            { edge, id = id ?? $"{edge}:{from}:{to}", from, to, data = data ?? new { } }));
        var importsById = (imports ?? []).ToDictionary(i => i.Id, StringComparer.Ordinal);
        var byId = nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);
        var byWorkspace = workspaces.ToDictionary(w => w.Id, StringComparer.Ordinal);
        var findingOwners = nodes.SelectMany(n => n.Findings.Select(f => (f.Id, Node: n))).ToDictionary(x => x.Id, x => x.Node);
        var sourceOwners = nodes.SelectMany(n => n.Sources.Select(s => (s.Id, Node: n))).ToDictionary(x => x.Id, x => x.Node);
        Workspace Owner(ResearchNode node) => byWorkspace.TryGetValue(node.WorkspaceId, out var owner) ? owner
            : workspaces.Count == 1 && string.IsNullOrEmpty(node.WorkspaceId) ? workspaces[0] : throw new GraphProjectionException("A research topic has no valid workspace owner.");
        bool Active(ResearchNode node) => node.ArchivedAt is null && Owner(node).ArchivedAt is null;
        foreach (var workspace in workspaces.OrderBy(w => w.Id))
        {
            Node("Workspace", workspace.Id, new { slug = workspace.Id, title = workspace.Name,
                instructions = workspace.Instructions, archived = workspace.ArchivedAt is not null });
            if (byId.TryGetValue(workspace.RootNodeId, out var root))
            {
                if (Owner(root).Id != workspace.Id || root.ParentId is not null)
                    throw new GraphProjectionException("A workspace root has invalid ownership or a parent.");
                Edge("OwnsRoot", workspace.Id, workspace.RootNodeId);
            }
        }
        foreach (var import in (imports ?? []).OrderBy(i => i.Id))
        {
            if (!byId.TryGetValue(import.TargetNodeId, out var target)) continue;
            Node("ImportDocument", import.Id, new { slug = import.Id, title = import.FileName,
                contentHash = import.ContentHash, lineCount = import.LineCount,
                sourceUrl = $"/api/imports/{import.Id}/source", importedAt = import.UpdatedAt.ToString("O"), workspaceId = Owner(target).Id });
            foreach (var id in import.AppliedNodeIds.Append(import.TargetNodeId).Distinct().Order())
            {
                if (!byId.TryGetValue(id, out var appliedNode) || Owner(appliedNode).Id != Owner(target).Id)
                    throw new GraphProjectionException("An imported document association crosses workspace boundaries or references missing research.");
                Edge("ImportedInto", import.Id, id);
            }
        }
        foreach (var node in nodes.OrderBy(n => n.Id))
        {
            var workspace = Owner(node);
            Node("ResearchNode", node.Id, new { slug = node.Id, title = node.Title, question = node.Question,
                summary = node.Summary, kind = node.Kind, status = node.Status,
                workspaceId = workspace.Id, category = node.Category, archived = !Active(node),
                instructions = node.Id == workspace.RootNodeId ? workspace.Instructions : "" });
            if (node.ParentId is not null)
            {
                if (!byId.TryGetValue(node.ParentId, out var parent) || Owner(parent).Id != workspace.Id)
                    throw new GraphProjectionException("A research hierarchy crosses workspace boundaries.");
                Edge("Contains", node.ParentId, node.Id, new { active = Active(node) && Active(parent), workspaceId = workspace.Id }, $"ContainsChild:{node.Id}");
            }
            foreach (var source in node.Sources.OrderBy(s => s.Id))
            {
                if (source.NodeId != node.Id) throw new GraphProjectionException("An evidence source has invalid research ownership.");
                Node("Source", source.Id, new { slug = source.Id, title = source.Title, url = source.Url,
                    excerpt = source.Excerpt, origin = source.Origin, importId = source.ImportId,
                    startLine = source.StartLine, endLine = source.EndLine, importedAt = source.ImportedAt?.ToString("O"), workspaceId = workspace.Id });
                Edge("HasSource", node.Id, source.Id, new { active = Active(node) });
                if (source.ImportId is not null && importsById.TryGetValue(source.ImportId, out var document))
                {
                    if (!byId.TryGetValue(document.TargetNodeId, out var documentTarget) || Owner(documentTarget).Id != workspace.Id)
                        throw new GraphProjectionException("An imported evidence source crosses workspace boundaries.");
                    Edge("ImportedFrom", source.Id, source.ImportId);
                }
            }
            foreach (var finding in node.Findings.OrderBy(f => f.Id))
            {
                if (finding.NodeId != node.Id) throw new GraphProjectionException("A finding has invalid research ownership.");
                Node("Finding", finding.Id, new { slug = finding.Id, text = finding.Text,
                    confidence = finding.Confidence, kind = finding.Kind, importId = finding.ImportId,
                    startLine = finding.StartLine, endLine = finding.EndLine, workspaceId = workspace.Id });
                Edge("HasFinding", node.Id, finding.Id, new { active = Active(node) });
                foreach (var id in finding.SourceIds.Distinct().Order())
                {
                    if (!sourceOwners.TryGetValue(id, out var sourceOwner) || Owner(sourceOwner).Id != workspace.Id)
                        throw new GraphProjectionException("A finding citation crosses workspace boundaries or references missing evidence.");
                    Edge("Supports", id, finding.Id);
                }
            }
        }
        foreach (var relation in relations.OrderBy(r => r.Id))
        {
            if (!byId.TryGetValue(relation.FromNodeId, out var from) || !byId.TryGetValue(relation.ToNodeId, out var to)
                || Owner(from).Id != relation.WorkspaceId || Owner(to).Id != relation.WorkspaceId)
                throw new GraphProjectionException("A semantic relationship crosses workspace boundaries.");
            Edge("Related", from.Id, to.Id, new { kind = relation.Kind, notes = relation.Notes, workspaceId = relation.WorkspaceId,
                active = relation.ArchivedAt is null && Active(from) && Active(to) }, $"Relation:{relation.Id}");
        }
        foreach (var link in links.OrderBy(l => l.Id))
        {
            if ((link.FindingId is null) == (link.SourceId is null))
                throw new GraphProjectionException("An evidence association must reference exactly one original finding or source.");
            var owner = link.FindingId is not null ? findingOwners.GetValueOrDefault(link.FindingId) : sourceOwners.GetValueOrDefault(link.SourceId ?? "");
            if (!byId.TryGetValue(link.NodeId, out var target) || owner is null || Owner(target).Id != link.WorkspaceId || Owner(owner).Id != link.WorkspaceId)
                throw new GraphProjectionException("An evidence association crosses workspace boundaries.");
            Edge(link.FindingId is not null ? "HasFinding" : "HasSource", link.NodeId, link.FindingId ?? link.SourceId!,
                new { active = link.ArchivedAt is null && Active(target) && Active(owner) }, $"EvidenceLink:{link.Id}");
        }
        foreach (var proposal in proposals.OrderBy(p => p.Id))
        {
            if (!byId.TryGetValue(proposal.ParentNodeId, out var parent)) continue;
            Node("ResearchProposal", proposal.Id, new { slug = proposal.Id, title = proposal.Title,
                question = proposal.Question, rationale = proposal.Rationale, status = proposal.Status, workspaceId = Owner(parent).Id });
            Edge("ProposedUnder", proposal.Id, proposal.ParentNodeId);
            if (proposal.NodeId is not null)
            {
                if (!byId.TryGetValue(proposal.NodeId, out var created) || Owner(created).Id != Owner(parent).Id)
                    throw new GraphProjectionException("An approved proposal crosses workspace boundaries or references missing research.");
                Edge("BecameTopic", proposal.Id, proposal.NodeId);
            }
        }
        foreach (var message in messages.OrderBy(m => m.Id))
        {
            if (!byId.TryGetValue(message.NodeId, out var topic)) continue;
            Node("ConversationMessage", message.Id, new { slug = message.Id, role = message.Role, content = message.Content,
                createdAt = message.CreatedAt.ToString("O"), workspaceId = Owner(topic).Id });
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
