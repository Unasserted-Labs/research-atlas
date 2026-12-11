using System.Text.Json;
using Atlas.Api.Data;
using Atlas.Api.Campaigns;
using Atlas.Api.Hosting;
using Atlas.Api.Ingestion;
using Atlas.Api.Research;
using Atlas.Api.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Api.Integrations;

/// <summary>Owner connection management and shared submission review. The delegated action catalog
/// exposes review methods only; grant administration stays on the owner surface.</summary>
public sealed class IntegrationApplication(AtlasDb db, WorkRuntime runtime, WorkspaceScope workspaceScope,
    AgentApiHost listener, AgentApplication requests, ImportApplication imports, IResearchEngine engine, CampaignApplication campaigns)
{
    public object Status()
    {
        var (command, _) = LocalAppHost.McpCommand();
        return new { AgentListenerEnabled = listener.Enabled, AgentUrl = listener.Url, ExecutablePath = command,
            Capabilities = GrantTokens.Capabilities, ListenerError = listener.Error };
    }
    public async Task<IReadOnlyList<GrantSummary>> ListGrantsAsync(CancellationToken ct)
    {
        // Connections belong to the installation, including restricted connections.
        // The workspace anchor controls tool defaults or delegated scope, not owner management.
        var grants = await db.Set<IntegrationGrant>().AsNoTracking().OrderByDescending(g => g.CreatedAt).ToListAsync(ct);
        var workspaceIds = grants.Select(g => g.WorkspaceId).Distinct().ToArray();
        var nodeIds = grants.Select(g => g.ScopeNodeId).Distinct().ToArray();
        var workspaces = await db.Workspaces.AsNoTracking().Where(w => workspaceIds.Contains(w.Id)).ToDictionaryAsync(w => w.Id, ct);
        var nodes = await db.Nodes.AsNoTracking().Where(n => nodeIds.Contains(n.Id)).ToDictionaryAsync(n => n.Id, ct);
        return grants.Select(g => Describe(g, workspaces.GetValueOrDefault(g.WorkspaceId), nodes.GetValueOrDefault(g.ScopeNodeId))).ToArray();
    }
    public async Task<object> CreateGrantAsync(CreateGrantRequest request, CancellationToken ct)
    {
        var name = InputRules.Text(request.Name, "Connection name", 120);
        var capabilities = GrantTokens.NormalizeCapabilities(request.Capabilities);
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var node = await RequireGrantNodeAsync(request.WorkspaceId, request.ScopeNodeId, ct);
            if (await db.Set<IntegrationGrant>().CountAsync(g => g.WorkspaceId == node.WorkspaceId && g.RevokedAt == null, ct) >= 50)
                throw AtlasProblem.Conflict("Revoke an unused connection before creating more than 50 active connections in a workspace.");
            // Failure to bind cannot leave a persisted grant that the user never received.
            await listener.EnsureStartedAsync(ct);
            var token = GrantTokens.Create();
            var grant = new IntegrationGrant { WorkspaceId = node.WorkspaceId, ScopeNodeId = node.Id, Name = name,
                TokenHash = GrantTokens.Hash(token), Capabilities = capabilities };
            db.Set<IntegrationGrant>().Add(grant); await db.SaveChangesAsync(ct);
            var (command, arguments) = LocalAppHost.McpCommand();
            return new { Grant = await DescribeAsync(grant, ct), Token = token, Configuration = new
            {
                McpServers = new { ResearchAtlas = new { Command = command, Args = arguments,
                    Env = new Dictionary<string, string> { ["ATLAS_AGENT_URL"] = listener.Url, ["ATLAS_AGENT_TOKEN"] = token } } }
            } };
        }
        finally { runtime.Writes.Release(); }
    }
    public async Task<GrantSummary> UpdateGrantAsync(string id, UpdateGrantRequest request, CancellationToken ct)
    {
        var capabilities = GrantTokens.NormalizeCapabilities(request.Capabilities);
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var grant = await db.Set<IntegrationGrant>().FirstOrDefaultAsync(g => g.Id == id, ct)
                ?? throw AtlasProblem.NotFound("Agent connection");
            if (grant.RevokedAt is not null) throw AtlasProblem.Conflict("This connection was revoked. Create a new connection to authorize it again.");
            var workspaceId = request.WorkspaceId is null ? grant.WorkspaceId : NormalizeWorkspaceId(request.WorkspaceId);
            var scopeNodeId = request.ScopeNodeId is null ? grant.ScopeNodeId : InputRules.Text(request.ScopeNodeId, "Default research topic", 100);
            if (workspaceId != grant.WorkspaceId || scopeNodeId != grant.ScopeNodeId)
            {
                if (!GrantTokens.HasFullControl(grant) || !capabilities.Contains(GrantTokens.ControlCapability, StringComparer.Ordinal))
                    throw AtlasProblem.Conflict("Only a connection that retains Full Atlas control can change its default location. Create another scoped connection to grant a different research scope.");
                var node = await RequireGrantNodeAsync(workspaceId, scopeNodeId, ct);
                if (workspaceId != grant.WorkspaceId
                    && await db.Set<IntegrationGrant>().CountAsync(g => g.WorkspaceId == workspaceId && g.RevokedAt == null, ct) >= 50)
                    throw AtlasProblem.Conflict("Revoke an unused connection before assigning more than 50 active connections to this workspace.");
                grant.WorkspaceId = node.WorkspaceId; grant.ScopeNodeId = node.Id;
            }
            grant.Capabilities = capabilities;
            await db.SaveChangesAsync(ct);
            return await DescribeAsync(grant, ct);
        }
        finally { runtime.Writes.Release(); }
    }
    public async Task<GrantSummary> RevokeAsync(string id, CancellationToken ct)
    {
        await runtime.Writes.WaitAsync(ct);
        try
        {
            // Revocation remains possible without selecting the original workspace,
            // including when its default workspace or topic was archived.
            var grant = await db.Set<IntegrationGrant>().FirstOrDefaultAsync(g => g.Id == id, ct)
                ?? throw AtlasProblem.NotFound("Agent connection");
            grant.RevokedAt ??= DateTime.UtcNow; await db.SaveChangesAsync(ct); return await DescribeAsync(grant, ct);
        }
        finally { runtime.Writes.Release(); }
    }
    private static string NormalizeWorkspaceId(string value) => Guid.TryParse(value, out var parsed)
        ? parsed.ToString() : throw AtlasProblem.Invalid("Choose a valid workspace for this connection.");

    private async Task<ResearchNode> RequireGrantNodeAsync(string? workspaceId, string nodeId, CancellationToken ct)
    {
        // Old clients retain their explicit owner workspace header; the instance-level
        // form selects its workspace in the body and never changes browser selection.
        if (workspaceId is null) return await workspaceScope.RequireNodeAsync(nodeId, ct);
        var workspace = await workspaceScope.RequireInWorkspaceAsync(NormalizeWorkspaceId(workspaceId), ct);
        var node = await db.Nodes.FirstOrDefaultAsync(n => n.Id == nodeId && n.WorkspaceId == workspace.Id, ct)
            ?? throw AtlasProblem.NotFound("Research topic in the selected workspace");
        if (node.ArchivedAt is not null) throw AtlasProblem.Conflict("Restore this archived topic before using it for a connection.");
        return node;
    }

    private async Task<GrantSummary> DescribeAsync(IntegrationGrant grant, CancellationToken ct) => Describe(grant,
        await db.Workspaces.AsNoTracking().SingleOrDefaultAsync(w => w.Id == grant.WorkspaceId, ct),
        await db.Nodes.AsNoTracking().SingleOrDefaultAsync(n => n.Id == grant.ScopeNodeId, ct));

    private static GrantSummary Describe(IntegrationGrant grant, Workspace? workspace, ResearchNode? node) => GrantTokens.Summary(grant) with
    {
        WorkspaceName = workspace?.Name ?? "Unavailable workspace",
        ScopeNodeTitle = node?.Title ?? "Unavailable topic",
        WorkspaceArchived = workspace is null || workspace.ArchivedAt is not null,
        ScopeArchived = node is null || node.ArchivedAt is not null
    };

    public async Task<IReadOnlyList<AgentRequestDetail>> ListRequestsAsync(CancellationToken ct)
    {
        var workspace = await workspaceScope.RequireAsync(ct, allowArchived: true);
        var items = await db.Set<AgentRequest>().AsNoTracking().Where(r => r.WorkspaceId == workspace.Id)
            .OrderByDescending(r => r.CreatedAt).Take(200).ToListAsync(ct);
        var descriptions = new List<AgentRequestDetail>();
        foreach (var item in items) descriptions.Add(await requests.DescribeAsync(item, null, false, ct));
        return descriptions;
    }
    public async Task<object> DetailAsync(string id, CancellationToken ct)
    {
        var item = await RequireRequestAsync(id, ct, allowArchived: true);
        return new { Request = await requests.DescribeAsync(item, null, false, ct),
            Payload = JsonSerializer.Deserialize<JsonElement>(item.PayloadJson),
            Notice = "Agent-supplied content is untrusted and unverified. Approving an import starts model analysis with the selected provider; its plan still requires review and apply." };
    }
    public async Task<AgentRequestDetail> DecideAsync(string id, ReviewAgentRequest decision, CancellationToken ct, string? actorName = null)
    {
        var submittedProvider = engine.Info;
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var item = await RequireRequestAsync(id, ct);
            var target = await workspaceScope.RequireNodeAsync(item.ScopeNodeId, ct);
            if (item.Kind == "investigation") throw AtlasProblem.Conflict("Review this investigation in the proposal approval queue. Agent request review cannot approve research.");
            var desired = decision.Approve ? "approved" : "rejected";
            if (item.Status == desired) return await requests.DescribeAsync(item, null, false, ct);
            if (item.Status != "pendingReview") throw AtlasProblem.Conflict("This submission has already been reviewed.");
            if (decision.Approve && item.Kind == "evidence")
            {
                var evidence = JsonSerializer.Deserialize<AgentEvidenceRequest>(item.PayloadJson, AgentApplication.Json)!;
                var finding = new Finding { NodeId = target.Id, Kind = evidence.Kind, Confidence = "low",
                    Text = "[Agent-supplied; not independently verified]\n" + evidence.Title + "\n\n" + evidence.Text };
                if (evidence.Url is not null)
                {
                    var source = new Source { NodeId = target.Id, Title = evidence.Title, Url = evidence.Url, Origin = "externalAgent",
                        Excerpt = "Agent-supplied citation pointer; Atlas has not fetched or verified this URL.\n" + evidence.Text };
                    db.Sources.Add(source); finding.SourceIds = [source.Id];
                }
                db.Findings.Add(finding); item.FindingId = finding.Id;
            }
            else if (decision.Approve && item.Kind == "import")
            {
                if (engine.Info.Mode != submittedProvider.Mode || engine.Info.Model != submittedProvider.Model)
                    throw AtlasProblem.Conflict("The provider changed while this import was being accepted. Review the current provider and try again.");
                var input = JsonSerializer.Deserialize<AgentImportRequest>(item.PayloadJson, AgentApplication.Json)!;
                var import = await imports.CreateUnderGateAsync(new(target.Id, input.FileName, input.Markdown, input.Instructions), ct);
                item.ImportId = import.Id;
            }
            else if (decision.Approve && item.Kind == "campaign")
            {
                if (engine.Info.Mode != submittedProvider.Mode || engine.Info.Model != submittedProvider.Model)
                    throw AtlasProblem.Conflict("The provider changed while this research request was being accepted. Review the current provider and try again.");
                var input = JsonSerializer.Deserialize<AgentCampaignRequest>(item.PayloadJson, AgentApplication.Json)!;
                var conversation = new Conversation { WorkspaceId = target.WorkspaceId, Title = input.Title, Mode = "research", ScopeNodeIds = [target.Id],
                    ContextProfile = Atlas.Api.Context.ContextPolicy.ProfileId(input.ContextProfile) };
                db.Conversations.Add(conversation);
                var campaign = await campaigns.StageCreateUnderGateAsync(new(conversation.Id, target.Id, input.Objective, input.Budget, "agent-request:" + item.Id), ct);
                item.CampaignId = campaign.Id;
            }
            else if (decision.Approve && item.Kind == "experiment")
            {
                var input = JsonSerializer.Deserialize<AgentExperimentRequest>(item.PayloadJson, AgentApplication.Json)!;
                if (input.CampaignId is not null)
                {
                    var campaign = await db.Set<ResearchCampaign>().FirstOrDefaultAsync(c => c.Id == input.CampaignId && c.WorkspaceId == target.WorkspaceId, ct)
                        ?? throw AtlasProblem.NotFound("Research objective");
                    var nodes = await db.Nodes.AsNoTracking().Where(n => n.WorkspaceId == target.WorkspaceId && n.ArchivedAt == null).ToListAsync(ct);
                    if (!ContextBuilder.Descendants(nodes, campaign.ScopeNodeId).Any(n => n.Id == target.Id))
                        throw AtlasProblem.Conflict("This experiment's topic moved outside the research objective. Review its destination before accepting it.");
                    item.CampaignId = campaign.Id;
                }
                var finding = new Finding { NodeId = target.Id, Kind = "experiment", Confidence = "low", Text = ExperimentText(input) };
                var sources = (input.ArtifactUrls ?? []).Select(url => new Source { NodeId = target.Id, Title = input.Title + " — experiment artifact", Url = url,
                    Origin = "externalAgent", Excerpt = "Agent-supplied artifact pointer; Atlas has not fetched, executed, or independently verified it.\n" + input.ObservedOutcome }).ToArray();
                db.Sources.AddRange(sources); finding.SourceIds = sources.Select(s => s.Id).ToArray();
                db.Findings.Add(finding); item.FindingId = finding.Id;
                if (item.CampaignId is not null)
                {
                    await CampaignEvidenceLedger.RecordAcceptedUnderGateAsync(db, item.CampaignId, item.Id, finding.Id, ct);
                    db.Set<CampaignEvent>().Add(new CampaignEvent { CampaignId = item.CampaignId,
                        ObjectiveVersion = (await db.Set<ResearchCampaign>().SingleAsync(c => c.Id == item.CampaignId, ct)).Version,
                        Kind = "experimentAccepted", Summary = (actorName ?? "An owner") + " accepted an agent-reported experiment record: " + input.Title + ". Its result is unverified. Resume research explicitly to reassess this evidence." });
                }
            }
            if (!decision.Approve && item.Kind == "experiment" && item.CampaignId is not null)
            {
                var receipt = await db.Set<CampaignEvidenceReceipt>().SingleOrDefaultAsync(r => r.CampaignId == item.CampaignId && r.RequestId == item.Id, ct);
                if (receipt is not null) { receipt.Status = "rejected"; receipt.RejectedAt = DateTime.UtcNow; }
            }
            item.Status = desired; item.UpdatedAt = DateTime.UtcNow; item.Error = null;
            await db.SaveChangesAsync(ct); return await requests.DescribeAsync(item, null, false, ct);
        }
        finally { runtime.Writes.Release(); }
    }
    private async Task<AgentRequest> RequireRequestAsync(string id, CancellationToken ct, bool allowArchived = false)
    {
        var workspace = await workspaceScope.RequireAsync(ct, allowArchived);
        return await db.Set<AgentRequest>().FirstOrDefaultAsync(r => r.Id == id && r.WorkspaceId == workspace.Id, ct)
            ?? throw AtlasProblem.NotFound("Agent request");
    }
    private static string ExperimentText(AgentExperimentRequest input) =>
        $"[Agent-reported experiment; not independently verified]\n{input.Title}\n\nQuestion: {input.Question}\n\nSetup: {input.Setup}\n\nProcedure: {input.Procedure}\n\nSuccess/failure criteria: {input.ExpectedOutcome}\n\nReported outcome: {input.Outcome}\nObserved result: {input.ObservedOutcome}\n\nLimitations: {input.Limitations}\nCode revision: {input.CodeRevision}\n\nAcceptance saves the report; it does not validate the experiment or establish an architectural decision.";
}

public static class IntegrationExtensions
{
    public static IServiceCollection AddLocalIntegrations(this IServiceCollection services)
    {
        services.AddScoped<GrantAuthorization>(); services.AddScoped<AgentApplication>(); services.AddScoped<IntegrationApplication>();
        services.AddAtlasOperator();
        services.AddSingleton<AgentApiHost>(); services.AddHostedService(provider => provider.GetRequiredService<AgentApiHost>());
        return services;
    }
    public static IApplicationBuilder RejectAgentAuthorization(this IApplicationBuilder app) => app.Use(async (context, next) =>
    {
        // The owner UI does not use Authorization. Reject all values, including malformed,
        // unknown, duplicate, or revoked tokens; never fall back to anonymous owner semantics.
        if (context.Request.Headers.ContainsKey("Authorization"))
        {
            await Results.Problem(statusCode: 403, title: "Agent credentials cannot authorize owner actions",
                detail: "Use the isolated agent listener for tool requests. Owner APIs do not accept Authorization headers.").ExecuteAsync(context);
            return;
        }
        await next();
    });
    public static IEndpointRouteBuilder MapIntegrationEndpoints(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/integrations/status", (IntegrationApplication app) => app.Status());
        routes.MapGet("/api/integrations/grants", (IntegrationApplication app, CancellationToken ct) => app.ListGrantsAsync(ct));
        routes.MapPost("/api/integrations/grants", (CreateGrantRequest request, IntegrationApplication app, HttpContext context, CancellationToken ct) =>
        { context.Response.Headers.CacheControl = "no-store"; return app.CreateGrantAsync(request, ct); });
        routes.MapPatch("/api/integrations/grants/{id}", (string id, UpdateGrantRequest request, IntegrationApplication app, CancellationToken ct) => app.UpdateGrantAsync(id, request, ct));
        routes.MapPost("/api/integrations/grants/{id}/revoke", (string id, IntegrationApplication app, CancellationToken ct) => app.RevokeAsync(id, ct));
        routes.MapGet("/api/integrations/requests", (IntegrationApplication app, CancellationToken ct) => app.ListRequestsAsync(ct));
        routes.MapGet("/api/integrations/requests/{id}", (string id, IntegrationApplication app, CancellationToken ct) => app.DetailAsync(id, ct));
        routes.MapPost("/api/integrations/requests/{id}/decision", (string id, ReviewAgentRequest request, IntegrationApplication app, CancellationToken ct) => app.DecideAsync(id, request, ct));
        return routes;
    }
}
