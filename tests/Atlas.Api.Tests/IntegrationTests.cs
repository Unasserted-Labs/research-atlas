using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Atlas.Api.Campaigns;
using Atlas.Api.Data;
using Atlas.Api.Hosting;
using Atlas.Api.Ingestion;
using Atlas.Api.Integrations;
using Atlas.Api.Mcp;
using Atlas.Api.Organization;
using Atlas.Api.Research;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Atlas.Api.Tests;

public sealed class IntegrationTestHost(string? existingDirectory = null, int agentPort = 0) : WebApplicationFactory<Program>
{
    public string DataDirectory { get; } = existingDirectory ?? Path.Combine(Path.GetTempPath(), "atlas-agent-tests-" + Guid.NewGuid());
    public CampaignRecorder Lead { get; } = new();
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Data:SqlitePath"] = Path.Combine(DataDirectory, "atlas.db"), ["Research:DataPath"] = Path.Combine(DataDirectory, "provider"),
            ["ConnectionStrings:atlas"] = "", ["Research:DisableWorker"] = "true", ["Campaigns:DisableWorker"] = "true", ["Research:Provider"] = "demo",
            ["Omnigraph:Enabled"] = "false", ["Integrations:AgentPort"] = agentPort.ToString()
        }));
        builder.ConfigureServices(services =>
        {
            foreach (var worker in services.Where(s => s.ServiceType == typeof(IHostedService) &&
                         (s.ImplementationType == typeof(Atlas.Api.KnowledgeSummaries.KnowledgeSummaryWorker) || s.ImplementationType == typeof(ResearchWorker) || s.ImplementationType == typeof(CampaignWorker) || s.ImplementationType == typeof(ImportWorker) || s.ImplementationType == typeof(OrganizationWorker))).ToArray()) services.Remove(worker);
            services.RemoveAll<IResearchEngine>(); services.AddSingleton<IResearchEngine>(new RecordingEngine());
            services.RemoveAll<ICampaignReasoner>(); services.AddSingleton<ICampaignReasoner>(Lead);
        });
    }
    public async Task<(string Workspace, string Root)> SetupAsync(HttpClient owner)
    {
        var response = await owner.PostAsJsonAsync("/api/workspaces", new { name = "Agent test workspace", instructions = "Use citations." });
        response.EnsureSuccessStatusCode(); var workspace = await response.Content.ReadFromJsonAsync<Workspace>();
        owner.DefaultRequestHeaders.Add("X-Atlas-Workspace", workspace!.Id); return (workspace.Id, workspace.RootNodeId);
    }
    public async Task<(string Id, string Token, string Url)> GrantAsync(HttpClient owner, string root, params string[] capabilities)
    {
        var response = await owner.PostAsJsonAsync("/api/integrations/grants", new CreateGrantRequest("Coding assistant", root, capabilities));
        response.EnsureSuccessStatusCode(); var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return (body.GetProperty("grant").GetProperty("id").GetString()!, body.GetProperty("token").GetString()!,
            body.GetProperty("configuration").GetProperty("mcpServers").GetProperty("researchAtlas").GetProperty("env").GetProperty("ATLAS_AGENT_URL").GetString()!);
    }
    public static HttpClient Agent(string url, string? token)
    {
        var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false }) { BaseAddress = new Uri(url) };
        if (token is not null) client.DefaultRequestHeaders.Authorization = new("Bearer", token);
        return client;
    }
    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (existingDirectory is null) try { Directory.Delete(DataDirectory, true); } catch (IOException) { }
    }
}

public sealed class IntegrationTests
{
    [Fact]
    public async Task Grant_is_hashed_copy_once_and_read_scope_ignores_workspace_header()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient(); var (workspace, root) = await host.SetupAsync(owner);
        var status = await owner.GetFromJsonAsync<JsonElement>("/api/integrations/status"); Assert.False(status.GetProperty("agentListenerEnabled").GetBoolean());
        var branch = await AtlasFactory.CreateAsync(owner, root, "Allowed"); var child = await AtlasFactory.CreateAsync(owner, branch, "ALLOWED_CHILD");
        var sibling = await AtlasFactory.CreateAsync(owner, root, "PRIVATE_SIBLING");
        var other = await (await owner.PostAsJsonAsync("/api/workspaces", new { name = "Other workspace", instructions = "Private" })).Content.ReadFromJsonAsync<Workspace>();
        var grant = await host.GrantAsync(owner, branch, "read"); using var agent = IntegrationTestHost.Agent(grant.Url, grant.Token);
        agent.DefaultRequestHeaders.Add("X-Atlas-Workspace", other!.Id);
        var research = await agent.GetStringAsync("/agent/v1/research"); Assert.Contains("ALLOWED_CHILD", research); Assert.DoesNotContain("PRIVATE_SIBLING", research);
        Assert.Equal(HttpStatusCode.NotFound, (await agent.GetAsync("/agent/v1/research?nodeId=" + sibling)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await agent.GetAsync("/agent/v1/research?nodeId=" + other.RootNodeId)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await agent.GetAsync("/agent/v1/research?nodeId=" + child)).StatusCode);
        var list = await owner.GetStringAsync("/api/integrations/grants"); Assert.DoesNotContain(grant.Token, list); Assert.DoesNotContain("tokenHash", list, StringComparison.OrdinalIgnoreCase);
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>(); var stored = await db.Set<IntegrationGrant>().SingleAsync();
        Assert.Equal(workspace, stored.WorkspaceId); Assert.Equal(GrantTokens.Hash(grant.Token), stored.TokenHash); Assert.NotEqual(grant.Token, stored.TokenHash);
    }

    [Fact]
    public async Task Both_surfaces_enforce_credentials_and_never_offer_owner_actions_to_an_agent()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient(); var (_, root) = await host.SetupAsync(owner);
        var grant = await host.GrantAsync(owner, root, "read", "requestResearch", "submitEvidence", "submitImport");
        using var anonymous = IntegrationTestHost.Agent(grant.Url, null);
        anonymous.DefaultRequestHeaders.Add("Cookie", "atlas-owner=pretend"); anonymous.DefaultRequestHeaders.Add("X-Atlas-Workspace", Guid.NewGuid().ToString());
        foreach (var path in new[] { "/agent/v1/info", "/api/state", "/unknown" }) Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(path)).StatusCode);
        using var agent = IntegrationTestHost.Agent(grant.Url, grant.Token);
        foreach (var path in new[] { "/api/provider/config", "/api/proposals/id/decision", "/api/workspaces", "/agent/v1/requests/id/decision" })
            Assert.Equal(HttpStatusCode.NotFound, (await agent.PostAsJsonAsync(path, new { approve = true })).StatusCode);
        using var browser = new HttpRequestMessage(HttpMethod.Get, "/agent/v1/info"); browser.Headers.Add("Origin", grant.Url);
        Assert.Equal(HttpStatusCode.Forbidden, (await agent.SendAsync(browser)).StatusCode);
        using var rebound = new HttpRequestMessage(HttpMethod.Get, "/agent/v1/info"); rebound.Headers.Host = "attacker.example";
        Assert.Equal(HttpStatusCode.Unauthorized, (await agent.SendAsync(rebound)).StatusCode);
        foreach (var authorization in new[] { "Bearer " + grant.Token, "bearer invalid", "Basic invalid", "atlas_agent_" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/provider/config") { Content = JsonContent.Create(new { mode = "openai" }) };
            request.Headers.TryAddWithoutValidation("Authorization", authorization);
            Assert.Equal(HttpStatusCode.Forbidden, (await owner.SendAsync(request)).StatusCode);
        }
        // HttpClient omits an empty header; inject it at the HTTP server boundary instead.
        var empty = await host.Server.SendAsync(context => { context.Request.Path = "/api/state"; context.Request.Headers.Authorization = ""; });
        Assert.Equal(403, empty.Response.StatusCode);
    }

    [Fact]
    public async Task Capabilities_revocation_and_scope_changes_are_checked_server_side()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient(); var (_, root) = await host.SetupAsync(owner);
        var read = await host.GrantAsync(owner, root, "read"); using var reader = IntegrationTestHost.Agent(read.Url, read.Token);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.PostAsJsonAsync("/agent/v1/investigations", new AgentInvestigationRequest("key", null, "Title", "Question?", "Why"))).StatusCode);
        var write = await host.GrantAsync(owner, root, "submitEvidence"); using var writer = IntegrationTestHost.Agent(write.Url, write.Token);
        Assert.Equal(HttpStatusCode.Forbidden, (await writer.GetAsync("/agent/v1/research")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await writer.GetAsync("/agent/v1/search?query=test")).StatusCode);
        (await owner.PostAsJsonAsync("/api/integrations/grants/" + read.Id + "/revoke", new { })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, (await reader.GetAsync("/agent/v1/info")).StatusCode);
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        var node = await db.Nodes.SingleAsync(n => n.Id == root); node.ArchivedAt = DateTime.UtcNow; await db.SaveChangesAsync();
        Assert.Equal(HttpStatusCode.Conflict, (await writer.PostAsJsonAsync("/agent/v1/evidence", new AgentEvidenceRequest("key", null, "T", "A claim"))).StatusCode);
        Assert.Empty(await db.Findings.ToListAsync());
    }

    [Fact]
    public async Task Agent_requests_are_durable_idempotent_and_never_spend_or_approve_work()
    {
        var directory = Path.Combine(Path.GetTempPath(), "atlas-agent-restart-" + Guid.NewGuid()); string token, id, requestId, workspace;
        try
        {
            using (var host = new IntegrationTestHost(directory))
            using (var owner = host.CreateClient())
            {
                var setup = await host.SetupAsync(owner); workspace = setup.Workspace;
                var grant = await host.GrantAsync(owner, setup.Root, "read", "requestResearch"); token = grant.Token; id = grant.Id;
                using var agent = IntegrationTestHost.Agent(grant.Url, token);
                var input = new AgentInvestigationRequest("stable-key", null, "Requested investigation", "Does this hold?", "Find primary evidence.");
                var first = await (await agent.PostAsJsonAsync("/agent/v1/investigations", input)).Content.ReadFromJsonAsync<AgentRequestDetail>(); requestId = first!.Id;
                var second = await (await agent.PostAsJsonAsync("/agent/v1/investigations", input)).Content.ReadFromJsonAsync<AgentRequestDetail>(); Assert.Equal(first.Id, second!.Id);
                Assert.Equal("pendingApproval", first.Status); Assert.NotNull(first.ProposalId);
                Assert.Equal(HttpStatusCode.Conflict, (await agent.PostAsJsonAsync("/agent/v1/investigations", input with { Question = "Changed?" })).StatusCode);
                using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
                Assert.Single(await db.Proposals.ToListAsync()); Assert.Single(await db.Set<AgentRequest>().ToListAsync());
                Assert.Empty(await db.Jobs.ToListAsync()); Assert.Empty(await db.Calls.ToListAsync());
                Assert.Equal(requestId, (await db.ResearchGoals.SingleAsync()).OriginRequestId);
                Assert.Contains(await db.ResearchActivities.ToListAsync(), a => a.Kind == "proposed");
            }
            using (var restarted = new IntegrationTestHost(directory))
            using (var owner = restarted.CreateClient())
            {
                owner.DefaultRequestHeaders.Add("X-Atlas-Workspace", workspace);
                var status = await owner.GetFromJsonAsync<JsonElement>("/api/integrations/status"); Assert.True(status.GetProperty("agentListenerEnabled").GetBoolean());
                using var agent = IntegrationTestHost.Agent(status.GetProperty("agentUrl").GetString()!, token);
                var saved = await agent.GetFromJsonAsync<AgentRequestDetail>("/agent/v1/requests/" + requestId); Assert.Equal("pendingApproval", saved!.Status);
                var replay = await (await agent.PostAsJsonAsync("/agent/v1/investigations", new AgentInvestigationRequest("stable-key", null, "Requested investigation", "Does this hold?", "Find primary evidence."))).Content.ReadFromJsonAsync<AgentRequestDetail>();
                Assert.Equal(requestId, replay!.Id);
                (await owner.PostAsJsonAsync("/api/integrations/grants/" + id + "/revoke", new { })).EnsureSuccessStatusCode();
                Assert.Equal(HttpStatusCode.Unauthorized, (await agent.GetAsync("/agent/v1/requests/" + requestId)).StatusCode);
            }
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task Evidence_and_imports_wait_for_explicit_owner_review_and_preserve_unverified_provenance()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient(); var (_, root) = await host.SetupAsync(owner);
        var grant = await host.GrantAsync(owner, root, "submitEvidence", "submitImport"); using var agent = IntegrationTestHost.Agent(grant.Url, grant.Token);
        var evidence = await (await agent.PostAsJsonAsync("/agent/v1/evidence", new AgentEvidenceRequest("e1", null, "Unverified experiment", "Agent claim without independent verification.", "experiment", "https://example.org/paper"))).Content.ReadFromJsonAsync<AgentRequestDetail>();
        const string markdown = "# Supplied notes\nDecision: retain provenance.\n";
        var import = await (await agent.PostAsJsonAsync("/agent/v1/imports", new AgentImportRequest("i1", null, "notes.md", markdown, "Group by concept; preserve decisions."))).Content.ReadFromJsonAsync<AgentRequestDetail>();
        Assert.Equal("pendingReview", import!.Status); Assert.Equal("pendingReview", evidence!.Status);
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>(); Assert.Empty(await db.Imports.ToListAsync()); Assert.Empty(await db.Findings.ToListAsync()); Assert.Empty(await db.Calls.ToListAsync());
        }
        var detail = await owner.GetFromJsonAsync<JsonElement>("/api/integrations/requests/" + import.Id);
        Assert.Equal(markdown, detail.GetProperty("payload").GetProperty("markdown").GetString());
        (await owner.PostAsJsonAsync("/api/integrations/requests/" + evidence.Id + "/decision", new ReviewAgentRequest(true))).EnsureSuccessStatusCode();
        (await owner.PostAsJsonAsync("/api/integrations/requests/" + evidence.Id + "/decision", new ReviewAgentRequest(true))).EnsureSuccessStatusCode();
        (await owner.PostAsJsonAsync("/api/integrations/requests/" + import.Id + "/decision", new ReviewAgentRequest(true))).EnsureSuccessStatusCode();
        using var finalScope = host.Services.CreateScope(); var finalDb = finalScope.ServiceProvider.GetRequiredService<AtlasDb>();
        var note = await finalDb.Findings.SingleAsync(); Assert.Contains("Agent-supplied; not independently verified", note.Text); Assert.Equal("low", note.Confidence);
        var citation = await finalDb.Sources.SingleAsync(); Assert.Equal("externalAgent", citation.Origin); Assert.Contains("has not fetched", citation.Excerpt);
        var stored = await finalDb.Imports.SingleAsync(); Assert.Equal(markdown, stored.Markdown); Assert.Equal("Group by concept; preserve decisions.", stored.Instructions);
        Assert.Equal("queued", stored.Status); Assert.Empty(await finalDb.Jobs.ToListAsync()); Assert.Empty(await finalDb.Calls.ToListAsync());
        Assert.Equal(stored.Id, (await finalDb.Set<AgentRequest>().SingleAsync(r => r.Id == import.Id)).ImportId);
    }

    [Fact]
    public async Task Citation_access_follows_explicit_evidence_links_without_exposing_sibling_research()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient(); var (workspace, root) = await host.SetupAsync(owner);
        var allowed = await AtlasFactory.CreateAsync(owner, root, "Allowed"); var sibling = await AtlasFactory.CreateAsync(owner, root, "PRIVATE_SIBLING"); string sharedId, privateId;
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            var shared = new Source { NodeId = sibling, Title = "Explicitly shared source", Url = "https://example.org/shared", Excerpt = "Shared pointer" };
            var hidden = new Source { NodeId = sibling, Title = "Private source", Url = "https://example.org/private", Excerpt = "PRIVATE_EVIDENCE" };
            var finding = new Finding { NodeId = sibling, Text = "Shared finding", SourceIds = [shared.Id] };
            db.Sources.AddRange(shared, hidden); db.Findings.Add(finding); db.EvidenceLinks.Add(new() { WorkspaceId = workspace, NodeId = allowed, FindingId = finding.Id });
            await db.SaveChangesAsync(); sharedId = shared.Id; privateId = hidden.Id;
        }
        var grant = await host.GrantAsync(owner, allowed, "read"); using var agent = IntegrationTestHost.Agent(grant.Url, grant.Token);
        var research = await agent.GetStringAsync("/agent/v1/research"); Assert.Contains("Shared finding", research); Assert.DoesNotContain("PRIVATE_EVIDENCE", research); Assert.DoesNotContain("PRIVATE_SIBLING", research);
        Assert.Equal(HttpStatusCode.OK, (await agent.GetAsync("/agent/v1/citations/" + sharedId)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await agent.GetAsync("/agent/v1/citations/" + privateId)).StatusCode);
    }

    [Fact]
    public async Task Official_mcp_stdio_initializes_lists_tools_and_obeys_the_live_grant()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient(); var (_, root) = await host.SetupAsync(owner);
        await AtlasFactory.CreateAsync(owner, root, "MCP_VISIBLE_TOPIC"); var grant = await host.GrantAsync(owner, root, "read");
        var (command, arguments) = LocalAppHost.McpCommand();
        var transport = new StdioClientTransport(new()
        {
            Name = "Atlas integration protocol test", Command = command, Arguments = arguments,
            EnvironmentVariables = new Dictionary<string, string?> { ["ATLAS_AGENT_URL"] = grant.Url, ["ATLAS_AGENT_TOKEN"] = grant.Token,
                ["DOTNET_ROOT"] = Environment.GetEnvironmentVariable("DOTNET_ROOT"), ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1" }
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var client = await McpClient.CreateAsync(transport, cancellationToken: timeout.Token);
        Assert.NotNull(client.ServerInfo); Assert.Equal("research-atlas", client.ServerInfo.Name);
        Assert.Equal(AtlasBuild.Version, client.ServerInfo.Version);
        var tools = await client.ListToolsAsync(cancellationToken: timeout.Token);
        Assert.Equal(new[] { "ask_atlas", "atlas_consult", "atlas_context", "atlas_learn", "atlas_remember", "atlas_specialist_artifact", "atlas_specialist_cancel", "atlas_specialist_history", "atlas_specialist_snapshot", "atlas_specialist_status", "atlas_specialists", "get_atlas_action", "get_atlas_connection", "get_atlas_status", "get_citation", "get_decisions", "get_experiments", "get_finding", "get_findings", "get_import_excerpt", "get_next_experiment", "get_request", "get_research", "get_research_brief", "get_research_result", "get_research_status", "get_source", "get_topic", "get_topic_summary", "get_workspace_summary", "list_atlas_actions", "list_subtopics", "perform_atlas_action", "report_experiment", "request_investigation", "research_with_atlas", "search_knowledge", "search_research", "start_research", "submit_evidence", "submit_experiment", "submit_import" }.Order().ToArray(), tools.Select(t => t.Name).Order().ToArray());
        var connection = await client.CallToolAsync("get_atlas_connection", new Dictionary<string, object?>(), cancellationToken: timeout.Token);
        Assert.NotEqual(true, connection.IsError);
        using var diagnostics = JsonDocument.Parse(string.Join("\n", connection.Content.OfType<TextContentBlock>().Select(t => t.Text)));
        Assert.True(diagnostics.RootElement.GetProperty("buildsMatch").GetBoolean());
        Assert.Equal("scoped", diagnostics.RootElement.GetProperty("server").GetProperty("scope").GetString());
        var read = await client.CallToolAsync("get_research", new Dictionary<string, object?>(), cancellationToken: timeout.Token);
        Assert.NotEqual(true, read.IsError); Assert.Contains("MCP_VISIBLE_TOPIC", string.Join("\n", read.Content.OfType<TextContentBlock>().Select(t => t.Text)));
        var topic = await client.CallToolAsync("get_topic", new Dictionary<string, object?> { ["question"] = "MCP_VISIBLE_TOPIC" }, cancellationToken: timeout.Token);
        Assert.NotEqual(true, topic.IsError); Assert.Contains("MCP_VISIBLE_TOPIC", string.Join("\n", topic.Content.OfType<TextContentBlock>().Select(t => t.Text)));
        var status = await client.CallToolAsync("get_research_status", new Dictionary<string, object?>(), cancellationToken: timeout.Token);
        Assert.NotEqual(true, status.IsError);
        var campaignDenied = await client.CallToolAsync("start_research", new Dictionary<string, object?> { ["idempotencyKey"] = "campaign-denied", ["title"] = "Unauthorized", ["objective"] = "Investigate citation identity." }, cancellationToken: timeout.Token);
        Assert.True(campaignDenied.IsError);
        var denied = await client.CallToolAsync("request_investigation", new Dictionary<string, object?> { ["idempotencyKey"] = "stdio-denied", ["title"] = "Not allowed", ["question"] = "Investigate?", ["rationale"] = "Denied by capability" }, cancellationToken: timeout.Token);
        Assert.True(denied.IsError);
        using var scope = host.Services.CreateScope(); Assert.Empty(await scope.ServiceProvider.GetRequiredService<AtlasDb>().Proposals.ToListAsync());
    }

    [Fact]
    public async Task Research_context_has_an_aggregate_budget_and_reports_all_shortened_material()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient(); var (_, root) = await host.SetupAsync(owner);
        var branch = await AtlasFactory.CreateAsync(owner, root, "Bounded context");
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>(); var node = await db.Nodes.SingleAsync(n => n.Id == branch);
            node.Question = new string('q', 8000); node.Summary = new string('s', 12000);
            for (var i = 0; i < 80; i++)
            {
                var source = new Source { NodeId = branch, Title = "Source " + i, Url = "https://example.org/" + i, Excerpt = new string('e', 10000) };
                db.Sources.Add(source); db.Findings.Add(new() { NodeId = branch, Text = "Budget finding " + new string('f', 15000), SourceIds = [source.Id] });
            }
            await db.SaveChangesAsync();
        }
        var grant = await host.GrantAsync(owner, branch, "read"); using var agent = IntegrationTestHost.Agent(grant.Url, grant.Token);
        var raw = await agent.GetStringAsync("/agent/v1/research"); Assert.True(raw.Length <= 32000, "The serialized context exceeded its configured character allowance.");
        using var result = JsonDocument.Parse(raw); var data = result.RootElement;
        Assert.True(data.GetProperty("truncated").GetBoolean()); Assert.True(data.GetProperty("scope").GetProperty("truncated").GetBoolean());
        Assert.True(data.GetProperty("omitted").GetProperty("findings").GetInt32() > 0); Assert.True(data.GetProperty("omitted").GetProperty("sources").GetInt32() > 0);
        Assert.All(data.GetProperty("findings").EnumerateArray(), f => { Assert.True(f.GetProperty("truncated").GetBoolean()); Assert.Single(f.GetProperty("sourceIds").EnumerateArray()); });
        Assert.All(data.GetProperty("sources").EnumerateArray(), s => Assert.True(s.GetProperty("truncated").GetBoolean()));
        var sourceId = data.GetProperty("findings")[0].GetProperty("sourceIds")[0].GetString();
        var citation = await agent.GetFromJsonAsync<JsonElement>("/agent/v1/citations/" + sourceId); Assert.True(citation.GetProperty("truncated").GetBoolean());
        var search = await agent.GetFromJsonAsync<JsonElement>("/agent/v1/search?query=Budget"); Assert.True(search.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task Request_result_tracks_its_approved_job_and_disappears_outside_the_current_grant()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient(); var (_, root) = await host.SetupAsync(owner);
        var branch = await AtlasFactory.CreateAsync(owner, root, "Granted branch"); var sibling = await AtlasFactory.CreateAsync(owner, root, "Other branch");
        var grant = await host.GrantAsync(owner, branch, "read", "requestResearch"); using var agent = IntegrationTestHost.Agent(grant.Url, grant.Token);
        var pending = await (await agent.PostAsJsonAsync("/agent/v1/investigations", new AgentInvestigationRequest("result", null, "Tracked result", "What did we learn?", "Need evidence"))).Content.ReadFromJsonAsync<AgentRequestDetail>();
        (await owner.PostAsJsonAsync("/api/proposals/" + pending!.ProposalId + "/decision", new { decision = "approve" })).EnsureSuccessStatusCode();
        string resultNode;
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>(); var job = await db.Jobs.SingleAsync(); resultNode = job.NodeId;
            Assert.Equal(pending.ProposalId, job.ProposalId); job.Status = "completed"; job.CompletedAt = DateTime.UtcNow;
            db.Findings.Add(new() { NodeId = resultNode, Text = "Original request result" }); await db.SaveChangesAsync();
            db.Jobs.Add(new() { NodeId = resultNode, Status = "failed", CreatedAt = DateTime.UtcNow.AddMinutes(1) }); await db.SaveChangesAsync();
        }
        var completed = await agent.GetFromJsonAsync<AgentRequestDetail>("/agent/v1/requests/" + pending.Id);
        Assert.Equal("completed", completed!.Status); Assert.Equal(resultNode, completed.ResultNodeId); Assert.Contains("Original request result", JsonSerializer.Serialize(completed.Result));
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>(); var node = await db.Nodes.SingleAsync(n => n.Id == resultNode); node.ParentId = sibling; await db.SaveChangesAsync();
        }
        var moved = await agent.GetFromJsonAsync<AgentRequestDetail>("/agent/v1/requests/" + pending.Id);
        Assert.Null(moved!.ResultNodeId); Assert.Null(moved.Result);
        using var reader = host.Services.CreateScope(); Assert.NotNull((await reader.ServiceProvider.GetRequiredService<AtlasDb>().Set<IntegrationGrant>().SingleAsync()).LastUsedAt);
    }

    [Fact]
    public async Task Agent_port_conflict_is_clear_and_cannot_persist_an_unusable_copy_once_grant()
    {
        using var occupied = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0); occupied.Start();
        var port = ((IPEndPoint)occupied.LocalEndpoint).Port;
        using var host = new IntegrationTestHost(agentPort: port); using var owner = host.CreateClient(); var (_, root) = await host.SetupAsync(owner);
        var response = await owner.PostAsJsonAsync("/api/integrations/grants", new CreateGrantRequest("Blocked connection", root, ["read"]));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode); Assert.Contains("Integrations:AgentPort", await response.Content.ReadAsStringAsync());
        using var scope = host.Services.CreateScope(); Assert.Empty(await scope.ServiceProvider.GetRequiredService<AtlasDb>().Set<IntegrationGrant>().ToListAsync());
        var status = await owner.GetFromJsonAsync<JsonElement>("/api/integrations/status"); Assert.False(status.GetProperty("agentListenerEnabled").GetBoolean()); Assert.NotNull(status.GetProperty("listenerError").GetString());
    }

    [Theory]
    [InlineData("https://127.0.0.1:5189")]
    [InlineData("http://example.com:5189")]
    [InlineData("http://127.0.0.1:5189/api")]
    [InlineData("http://user:pass@127.0.0.1:5189")]
    public void Mcp_adapter_refuses_remote_or_ambiguous_destinations(string url) => Assert.Throws<ArgumentException>(() => new AgentToolClient(url, GrantTokens.Create()));
}
