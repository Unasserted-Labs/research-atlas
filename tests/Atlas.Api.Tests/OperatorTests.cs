using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Atlas.Api.Campaigns;
using Atlas.Api.Data;
using Atlas.Api.Hosting;
using Atlas.Api.Integrations;
using Atlas.Api.Mcp;
using Atlas.Api.Research;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Atlas.Api.Tests;

public sealed class OperatorTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static async Task<T> Good<T>(HttpResponseMessage response)
    { Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync()); return (await response.Content.ReadFromJsonAsync<T>())!; }
    private static object Action(string action, object arguments, string? workspace = null, string? key = null) =>
        new { action, argumentsJson = JsonSerializer.Serialize(arguments, Json), workspaceId = workspace, idempotencyKey = key };
    private static Task<HttpResponseMessage> Send(HttpClient agent, string action, object arguments, string? workspace = null, string? key = null) =>
        agent.PostAsJsonAsync("/agent/v1/actions", Action(action, arguments, workspace, key));
    private static async Task<JsonElement> Execute(HttpClient agent, string action, object arguments, string? workspace = null, string? key = null)
    {
        var view = await Good<JsonElement>(await Send(agent, action, arguments, workspace, key));
        Assert.Equal("completed", view.GetProperty("status").GetString()); return view;
    }
    private static T Result<T>(JsonElement view) => view.GetProperty("result").Deserialize<T>(Json)!;

    [Fact]
    public async Task Compact_action_catalog_exports_an_argument_schema_for_every_registered_action()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient(); var (_, root) = await host.SetupAsync(owner);
        var grant = await host.GrantAsync(owner, root, "controlAtlas"); using var agent = IntegrationTestHost.Agent(grant.Url, grant.Token);
        var index = await Good<JsonElement>(await agent.GetAsync("/agent/v1/actions"));
        var actions = index.GetProperty("actions").EnumerateArray().ToArray(); Assert.NotEmpty(actions);
        Assert.Equal(actions.Length, actions.Select(item => item.GetProperty("name").GetString()).Distinct().Count());
        foreach (var item in actions)
        {
            Assert.False(item.TryGetProperty("inputSchema", out _));
            var name = item.GetProperty("name").GetString()!;
            var detail = await Good<JsonElement>(await agent.GetAsync("/agent/v1/actions?action=" + Uri.EscapeDataString(name)));
            var descriptor = Assert.Single(detail.GetProperty("actions").EnumerateArray());
            Assert.Equal(name, descriptor.GetProperty("name").GetString());
            Assert.Equal(JsonValueKind.Object, descriptor.GetProperty("inputSchema").ValueKind);
        }
        var workspaces = await Good<JsonElement>(await agent.GetAsync("/agent/v1/actions?category=workspace"));
        Assert.NotEmpty(workspaces.GetProperty("actions").EnumerateArray());
        Assert.All(workspaces.GetProperty("actions").EnumerateArray(), action => Assert.StartsWith("workspace.", action.GetProperty("name").GetString()));
        using var scope = host.Services.CreateScope(); Assert.Empty(await scope.ServiceProvider.GetRequiredService<AtlasDb>().Calls.ToListAsync());
    }

    [Fact]
    public async Task Owner_can_upgrade_an_existing_token_then_downgrade_and_revoke_it_without_exposing_owner_routes()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient(); var (workspace, root) = await host.SetupAsync(owner);
        var grant = await host.GrantAsync(owner, root, "read"); using var agent = IntegrationTestHost.Agent(grant.Url, grant.Token);
        var catalog = await agent.GetFromJsonAsync<JsonElement>("/agent/v1/actions");
        Assert.Contains("campaign.resume", catalog.GetRawText()); Assert.DoesNotContain("grant.create", catalog.GetRawText());
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(agent, "workspace.create", new { name = "Denied creation" }, workspace, "denied-create")).StatusCode);
        var upgraded = await Good<GrantSummary>(await owner.PatchAsJsonAsync($"/api/integrations/grants/{grant.Id}", new { capabilities = new[] { "controlAtlas" } }));
        Assert.Contains("controlAtlas", upgraded.Capabilities);
        var created = await Execute(agent, "workspace.create", new { name = "Created by trusted connection", seedExample = false }, workspace, "create-workspace");
        var first = Result<Workspace>(created); Assert.Equal("Created by trusted connection", first.Name);
        var retried = await Good<JsonElement>(await agent.PostAsJsonAsync("/agent/v1/actions", new
        {
            action = "workspace.create", argumentsJson = "{\"seedExample\":false,\"name\":\"Created by trusted connection\"}",
            workspaceId = workspace, idempotencyKey = "create-workspace"
        }));
        Assert.Equal(created.GetProperty("id").GetString(), retried.GetProperty("id").GetString()); Assert.True(retried.GetProperty("reused").GetBoolean());
        Assert.Equal(first.Id, Result<Workspace>(retried).Id);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(agent, "workspace.create", new { name = "Different content" }, workspace, "create-workspace")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await agent.PostAsJsonAsync("/api/integrations/grants", new { name = "Self escalation", scopeNodeId = root, capabilities = new[] { "controlAtlas" } })).StatusCode);
        using (var request = new HttpRequestMessage(HttpMethod.Post, "/api/provider/config") { Content = JsonContent.Create(new { mode = "demo" }) })
        { request.Headers.Authorization = new("Bearer", grant.Token); Assert.Equal(HttpStatusCode.Forbidden, (await owner.SendAsync(request)).StatusCode); }
        await Good<GrantSummary>(await owner.PatchAsJsonAsync($"/api/integrations/grants/{grant.Id}", new { capabilities = new[] { "read" } }));
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(agent, "workspace.create", new { name = "Denied after downgrade" }, workspace, "downgraded")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await agent.GetAsync("/agent/v1/actions/" + created.GetProperty("id").GetString())).StatusCode);
        await Good<GrantSummary>(await owner.PostAsJsonAsync($"/api/integrations/grants/{grant.Id}/revoke", new { }));
        Assert.Equal(HttpStatusCode.Unauthorized, (await agent.GetAsync("/agent/v1/actions")).StatusCode);
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Single(await db.Workspaces.Where(w => w.Name == first.Name).ToListAsync());
        Assert.Equal(GrantTokens.Hash(grant.Token), (await db.Set<IntegrationGrant>().SingleAsync()).TokenHash);
        Assert.Empty(await db.Calls.ToListAsync());
    }

    [Fact]
    public async Task Trusted_agent_accepts_measurements_resumes_the_same_campaign_approves_new_work_and_reaches_a_conclusion()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient(); var (workspace, root) = await host.SetupAsync(owner);
        var campaign = await SeedCampaign(host, workspace, root, "needsExperiment");
        var grant = await host.GrantAsync(owner, root, "controlAtlas"); using var agent = IntegrationTestHost.Agent(grant.Url, grant.Token);
        var report = new AgentExperimentRequest("measured-result", root, "Citation restore trial", "Does restore preserve source identity?",
            "A disposable database with synthetic citations.", "Export, restore, then compare identifiers.", "All identifiers must remain stable.",
            "One identifier changed after restore.", "failed", ["https://example.org/artifacts/citation-trial"], "synthetic-revision", "A local fixture, not production evidence.", campaign.Id);
        var submitted = await Good<AgentRequestDetail>(await agent.PostAsJsonAsync("/agent/v1/experiments", report));
        Assert.Equal("pendingReview", submitted.Status);
        var accepted = await Execute(agent, "request.decide", new { id = submitted.Id, approve = true }, workspace, "accept-measurements");
        var savedReport = Result<AgentRequestDetail>(accepted); Assert.NotNull(savedReport.FindingId);
        var repeated = await Execute(agent, "request.decide", new { id = submitted.Id, approve = true }, workspace, "accept-measurements");
        Assert.True(repeated.GetProperty("reused").GetBoolean()); Assert.Equal(savedReport.FindingId, Result<AgentRequestDetail>(repeated).FindingId);
        var untouched = (await owner.GetFromJsonAsync<CampaignDetail>($"/api/campaigns/{campaign.Id}"))!;
        Assert.Equal("needsExperiment", untouched.Campaign.Status); Assert.Equal(4, untouched.Campaign.TasksCompleted);
        var acceptance = Assert.Single(untouched.Events, item => item.Kind == "experimentAccepted");
        Assert.Contains("Coding assistant", acceptance.Summary); Assert.Contains("unverified", acceptance.Summary);
        Assert.DoesNotContain("An owner accepted", acceptance.Summary);

        var reviewCalls = 0; var researchCalls = 0;
        host.Lead.Handler = (input, _) =>
        {
            Assert.Contains("Reported outcome: failed", input.Context.Text); Assert.Contains("not independently verified", input.Context.Text);
            Assert.Equal(campaign.Objective, input.Campaign.Objective);
            var review = Interlocked.Increment(ref reviewCalls) == 1
                ? new CampaignReview("continue", "The measured failure needs a recovery investigation.", "", "", [], [],
                    [new(root, false, "Citation recovery", "Understand stable identifiers during restore.", "Which recovery rule preserves identity?", "A revised testable recovery strategy.", "Only citation identity; exclude unrelated retrieval ranking.", ["Which recovery invariants prevent the reported mismatch?"])], [])
                : new CampaignReview("concluded", "The follow-up evidence identifies a testable correction.", "Preserve stable source identifiers and repeat the reported failed trial. The measurements remain agent-reported.", "", input.Context.AllowedSourceIds, [], [], []);
            return Task.FromResult(review with { EvidenceAssessments = input.AcceptedEvidence.Evidence.Where(e => e.Complete)
                .Select(e => new CampaignEvidenceAssessment(e.ReceiptId, "applied", "The reported identifier mismatch motivates the recovery investigation and its next test.")).ToArray(),
                DecisionRationale = "Use the submitted failure to choose a focused recovery investigation." });
        };
        var engine = Assert.IsType<RecordingEngine>(host.Services.GetRequiredService<IResearchEngine>());
        engine.ResearchHandler = (_, _) =>
        {
            Interlocked.Increment(ref researchCalls);
            return Task.FromResult(new ResearchOutput("Stable identifier recovery addresses the reported mismatch.",
                [new("Recovery reference", "https://example.org/recovery", "Stable identifiers must survive serialization.")],
                [new("Recovery should retain original source identifiers.", [0], "medium")], []));
        };
        // Construct before resuming so startup recovery cannot mistake the new
        // explicit resume for a queued action left by an earlier process.
        using var worker = ActivatorUtilities.CreateInstance<CampaignWorker>(host.Services);
        var resumed = Result<CampaignDetail>(await Execute(agent, "campaign.resume", new { id = campaign.Id, expectedVersion = campaign.Version }, workspace, "resume-with-measurements"));
        Assert.Equal(campaign.Id, resumed.Campaign.Id); Assert.Equal(campaign.Objective, resumed.Campaign.Objective);
        Assert.Equal(campaign.Version, resumed.Campaign.Version); Assert.Equal(6, resumed.Campaign.ModelCallsUsed);
        Assert.Equal(4, resumed.Tasks.Count); Assert.All(resumed.Tasks, task => Assert.Equal("completed", task.Status));
        await worker.StartAsync(default);
        try
        {
            var awaiting = await WaitFor(owner, campaign.Id, "awaitingApproval");
            var proposed = Assert.Single(awaiting.Scopes, area => area.Status == "pending");
            await Execute(agent, "campaign.decide", new { campaignId = campaign.Id, scopeId = proposed.Id, decision = "approve" }, workspace, "approve-followup");
            var concluded = await WaitFor(owner, campaign.Id, "concluded");
            Assert.Equal(campaign.Objective, concluded.Campaign.Objective); Assert.Equal(campaign.Version, concluded.Campaign.Version);
            Assert.Equal(5, concluded.Tasks.Count); Assert.All(concluded.Tasks, task => Assert.Equal("completed", task.Status));
            Assert.Equal(2, reviewCalls); Assert.Equal(1, researchCalls);
            Assert.Equal(9, concluded.Campaign.ModelCallsUsed); Assert.Equal(3, concluded.Campaign.ResearchCallsUsed);
            Assert.Equal("approved", concluded.Scopes.Single(area => area.Id == proposed.Id).Status);
        }
        finally { await worker.StopAsync(default); }
        using var final = host.Services.CreateScope(); var database = final.ServiceProvider.GetRequiredService<AtlasDb>();
        var finding = await database.Findings.SingleAsync(f => f.Id == savedReport.FindingId);
        Assert.Equal("low", finding.Confidence); Assert.Contains("Reported outcome: failed", finding.Text); Assert.Contains("not independently verified", finding.Text);
        Assert.Single(await database.Set<ResearchCampaign>().ToListAsync());
        Assert.Single(await database.Set<AgentRequest>().ToListAsync());
    }

    [Fact]
    public async Task Trusted_agent_can_approve_an_existing_proposal_and_queue_its_research_exactly_once()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient(); var (workspace, root) = await host.SetupAsync(owner);
        var grant = await host.GrantAsync(owner, root, "controlAtlas"); using var agent = IntegrationTestHost.Agent(grant.Url, grant.Token);
        var proposed = await Good<AgentRequestDetail>(await agent.PostAsJsonAsync("/agent/v1/investigations",
            new AgentInvestigationRequest("propose-citations", root, "Citation recovery", "Which invariants preserve citation identity?", "Resolve the observed restore mismatch.")));
        Assert.Equal("pendingApproval", proposed.Status); Assert.NotNull(proposed.ProposalId);
        var approved = await Execute(agent, "proposal.decide", new { id = proposed.ProposalId, decision = "approve" }, workspace, "approve-citations");
        Assert.Equal("approved", approved.GetProperty("result").GetProperty("proposal").GetProperty("status").GetString());
        Assert.Equal("queued", approved.GetProperty("result").GetProperty("job").GetProperty("status").GetString());
        var repeated = await Execute(agent, "proposal.decide", new { id = proposed.ProposalId, decision = "approve" }, workspace, "approve-citations");
        Assert.True(repeated.GetProperty("reused").GetBoolean()); Assert.Equal(approved.GetProperty("id").GetString(), repeated.GetProperty("id").GetString());
        var status = (await agent.GetFromJsonAsync<AgentRequestDetail>("/agent/v1/requests/" + proposed.Id))!;
        Assert.Equal("queued", status.Status); Assert.NotNull(status.ResultNodeId);
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Single(await db.Jobs.Where(job => job.ProposalId == proposed.ProposalId).ToListAsync());
        Assert.Single(await db.Nodes.Where(node => node.ParentId == root).ToListAsync());
        Assert.Empty(await db.Calls.ToListAsync());
    }

    [Fact]
    public async Task Failed_action_receipts_are_replayable_without_reapplying_stale_campaign_controls()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient(); var (workspace, root) = await host.SetupAsync(owner);
        var campaign = await SeedCampaign(host, workspace, root, "paused");
        var grant = await host.GrantAsync(owner, root, "controlAtlas"); using var agent = IntegrationTestHost.Agent(grant.Url, grant.Token);
        var changed = Result<CampaignDetail>(await Execute(agent, "campaign.control", new { id = campaign.Id, action = "redirect", expectedVersion = 1,
            objective = "Compare stable citation IDs across export formats.", useGlobalSettings = true }, workspace, "redirect-once"));
        Assert.Equal(2, changed.Campaign.Version);
        var stale = await Send(agent, "campaign.pause", new { id = campaign.Id, expectedVersion = 1 }, workspace, "stale-control");
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var receipt = await Good<JsonElement>(await Send(agent, "campaign.pause", new { id = campaign.Id, expectedVersion = 1 }, workspace, "stale-control"));
        Assert.Equal("failed", receipt.GetProperty("status").GetString()); Assert.True(receipt.GetProperty("reused").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(receipt.GetProperty("error").GetString()));
        var recovered = await agent.GetFromJsonAsync<JsonElement>("/agent/v1/actions/" + receipt.GetProperty("id").GetString());
        Assert.Equal("failed", recovered.GetProperty("status").GetString());
        var current = (await owner.GetFromJsonAsync<CampaignDetail>($"/api/campaigns/{campaign.Id}"))!;
        Assert.Equal("queued", current.Campaign.Status); Assert.Equal(2, current.Campaign.Version);
        Assert.Single(current.Events, item => item.Kind == "redirected");
    }

    [Fact]
    public async Task Full_control_uses_explicit_workspaces_and_can_restore_its_archived_anchor()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient(); var (workspace, root) = await host.SetupAsync(owner);
        var sibling = await Good<Workspace>(await owner.PostAsJsonAsync("/api/workspaces", new { name = "Another workspace" }));
        var grant = await host.GrantAsync(owner, root, "controlAtlas"); using var agent = IntegrationTestHost.Agent(grant.Url, grant.Token);
        string conversationId;
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            var conversation = new Conversation { WorkspaceId = sibling.Id, ScopeNodeIds = [sibling.RootNodeId], Title = "Private conversation" };
            db.Add(conversation); db.Add(new ChatMessage { ConversationId = conversation.Id, NodeId = sibling.RootNodeId,
                ScopeNodeIds = [sibling.RootNodeId], Role = "user", Content = "PRIVATE_CHAT_IN_EXPLICIT_WORKSPACE" });
            await db.SaveChangesAsync(); conversationId = conversation.Id;
        }
        agent.DefaultRequestHeaders.Add("X-Atlas-Workspace", workspace);
        var messages = await Execute(agent, "conversation.messages", new { id = conversationId }, sibling.Id);
        Assert.Contains("PRIVATE_CHAT_IN_EXPLICIT_WORKSPACE", messages.GetProperty("result").GetRawText());
        await Execute(agent, "workspace.archive", new { id = workspace }, workspace, "archive-anchor");
        Assert.NotNull((await owner.GetFromJsonAsync<Workspace[]>("/api/workspaces"))!.Single(item => item.Id == workspace).ArchivedAt);
        var workspaces = Result<Workspace[]>(await Execute(agent, "workspace.list", new { }));
        Assert.Contains(workspaces, item => item.Id == sibling.Id);
        var restored = Result<Workspace>(await Execute(agent, "workspace.restore", new { id = workspace }, workspace, "restore-anchor"));
        Assert.Null(restored.ArchivedAt);
        await Good<GrantSummary>(await owner.PatchAsJsonAsync($"/api/integrations/grants/{grant.Id}", new { capabilities = new[] { "read" } }));
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(agent, "conversation.messages", new { id = conversationId }, sibling.Id)).StatusCode);
    }

    [Fact]
    public async Task Trusted_agent_can_submit_measurements_accept_them_and_resume_research_in_another_workspace()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient(); var (workspace, root) = await host.SetupAsync(owner);
        var sibling = await Good<Workspace>(await owner.PostAsJsonAsync("/api/workspaces", new { name = "Separate prototype research" }));
        var campaign = await SeedCampaign(host, sibling.Id, sibling.RootNodeId, "needsExperiment");
        var grant = await host.GrantAsync(owner, root, "controlAtlas"); using var agent = IntegrationTestHost.Agent(grant.Url, grant.Token);
        var scoped = await host.GrantAsync(owner, root, "read", "submitEvidence"); using var limited = IntegrationTestHost.Agent(scoped.Url, scoped.Token);
        var report = new AgentExperimentRequest("cross-workspace-measurement", sibling.RootNodeId, "Citation restore measurement",
            "Does the restore preserve all synthetic source IDs?", "A disposable fixture with twelve synthetic sources.",
            "Export, restore into another database, and compare all twelve IDs.", "Twelve identical IDs without duplicates.",
            "Eleven IDs were preserved; one changed.", "failed", ["https://example.org/artifacts/citation-restore"],
            "synthetic-cross-workspace-revision", "A small local fixture; production behavior remains unverified.", campaign.Id);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(limited, "experiment.submit", report, sibling.Id, "scoped-submit")).StatusCode);
        var submission = Result<AgentRequestDetail>(await Execute(agent, "experiment.submit", report, sibling.Id, "operator-submit-measurement"));
        Assert.Equal("pendingReview", submission.Status); Assert.Equal(grant.Id, submission.GrantId); Assert.Equal(sibling.RootNodeId, submission.ScopeNodeId);
        var accepted = Result<AgentRequestDetail>(await Execute(agent, "request.decide", new { id = submission.Id, approve = true }, sibling.Id, "accept-cross-workspace-measurement"));
        Assert.NotNull(accepted.FindingId);
        var resumed = Result<CampaignDetail>(await Execute(agent, "campaign.resume", new { id = campaign.Id, expectedVersion = campaign.Version }, sibling.Id, "resume-cross-workspace"));
        Assert.Equal(campaign.Id, resumed.Campaign.Id); Assert.Equal("queued", resumed.Campaign.Status);
        Assert.Equal(campaign.Objective, resumed.Campaign.Objective); Assert.Equal(campaign.Version, resumed.Campaign.Version);
        Assert.Equal(6, resumed.Campaign.ModelCallsUsed); Assert.Equal(4, resumed.Campaign.TasksCompleted);
        Assert.All(resumed.Tasks, task => Assert.Equal("completed", task.Status));
        Assert.Contains(resumed.Events, item => item.Kind == "experimentAccepted" && item.Summary.Contains("Coding assistant") && item.Summary.Contains("unverified"));
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        var saved = await db.Set<AgentRequest>().SingleAsync(); Assert.Equal(sibling.Id, saved.WorkspaceId); Assert.Equal(grant.Id, saved.GrantId);
        var payload = JsonSerializer.Deserialize<AgentExperimentRequest>(saved.PayloadJson, Json)!;
        Assert.Equal(report.Question, payload.Question); Assert.Equal(report.Setup, payload.Setup); Assert.Equal(report.Procedure, payload.Procedure);
        Assert.Equal(report.ExpectedOutcome, payload.ExpectedOutcome); Assert.Equal(report.ObservedOutcome, payload.ObservedOutcome);
        Assert.Equal(report.Outcome, payload.Outcome); Assert.Equal(report.CodeRevision, payload.CodeRevision); Assert.Equal(report.Limitations, payload.Limitations);
        Assert.Equal(report.ArtifactUrls, payload.ArtifactUrls); Assert.Equal(campaign.Id, payload.CampaignId);
        var finding = await db.Findings.SingleAsync(item => item.Id == accepted.FindingId);
        Assert.Equal(sibling.RootNodeId, finding.NodeId); Assert.Equal("low", finding.Confidence); Assert.Contains("not independently verified", finding.Text);
        var unchanged = await db.Set<IntegrationGrant>().SingleAsync(item => item.Id == grant.Id);
        Assert.Equal(workspace, unchanged.WorkspaceId); Assert.Equal(root, unchanged.ScopeNodeId);
        Assert.Empty(await db.Calls.ToListAsync());
    }

    [Fact]
    public async Task Operator_receipts_are_connection_private_and_large_results_are_paged_without_silent_loss()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient(); var (workspace, root) = await host.SetupAsync(owner);
        var grant = await host.GrantAsync(owner, root, "controlAtlas"); using var agent = IntegrationTestHost.Agent(grant.Url, grant.Token);
        var otherGrant = await host.GrantAsync(owner, root, "controlAtlas"); using var other = IntegrationTestHost.Agent(otherGrant.Url, otherGrant.Token);
        string conversationId;
        const string ending = "EXACT_LARGE_RESULT_END";
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            var conversation = new Conversation { WorkspaceId = workspace, ScopeNodeIds = [root], Title = "Long saved transcript" };
            db.Add(conversation); db.Add(new ChatMessage { ConversationId = conversation.Id, NodeId = root, ScopeNodeIds = [root], Role = "user",
                Content = new string('x', 80000) + ending }); await db.SaveChangesAsync(); conversationId = conversation.Id;
        }
        var receipt = await Execute(agent, "conversation.messages", new { id = conversationId }, workspace);
        var id = receipt.GetProperty("id").GetString(); Assert.True(receipt.GetProperty("resultCharacters").GetInt32() > 64000);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync("/agent/v1/actions/" + id)).StatusCode);
        var pieces = new List<string>(); var offset = 0;
        for (var attempt = 0; attempt < 10; attempt++)
        {
            var part = await agent.GetFromJsonAsync<JsonElement>($"/agent/v1/actions/{id}?offset={offset}&length=16000");
            Assert.Equal("completed", part.GetProperty("status").GetString()); Assert.Equal(offset, part.GetProperty("offset").GetInt32());
            pieces.Add(part.GetProperty("resultText").GetString()!);
            if (part.GetProperty("nextOffset").ValueKind == JsonValueKind.Null) break;
            offset = part.GetProperty("nextOffset").GetInt32();
        }
        var original = string.Concat(pieces); Assert.Equal(receipt.GetProperty("resultCharacters").GetInt32(), original.Length);
        Assert.Contains(ending, original); using var parsed = JsonDocument.Parse(original);
        Assert.Single(parsed.RootElement.EnumerateArray());
    }

    [Fact]
    public async Task Official_mcp_transport_discovers_executes_and_reads_operator_receipts()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient(); var (workspace, root) = await host.SetupAsync(owner);
        var grant = await host.GrantAsync(owner, root, "controlAtlas");
        var (command, arguments) = LocalAppHost.McpCommand();
        var transport = new StdioClientTransport(new()
        {
            Name = "Atlas delegated action protocol test", Command = command, Arguments = arguments,
            EnvironmentVariables = new Dictionary<string, string?> { ["ATLAS_AGENT_URL"] = grant.Url, ["ATLAS_AGENT_TOKEN"] = grant.Token,
                ["DOTNET_ROOT"] = Environment.GetEnvironmentVariable("DOTNET_ROOT"), ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1" }
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var client = await McpClient.CreateAsync(transport, cancellationToken: timeout.Token);
        var catalog = await client.CallToolAsync("list_atlas_actions", new Dictionary<string, object?> { ["action"] = "workspace.create" }, cancellationToken: timeout.Token);
        Assert.NotEqual(true, catalog.IsError); Assert.Contains("workspace.create", Text(catalog)); Assert.Contains("properties", Text(catalog));
        var created = await client.CallToolAsync("perform_atlas_action", new Dictionary<string, object?>
        {
            ["action"] = "workspace.create", ["argumentsJson"] = "{\"name\":\"Created through MCP\"}", ["workspaceId"] = workspace, ["idempotencyKey"] = "stdio-create"
        }, cancellationToken: timeout.Token);
        Assert.NotEqual(true, created.IsError);
        using var parsed = JsonDocument.Parse(Text(created)); var receipt = parsed.RootElement;
        Assert.Equal("completed", receipt.GetProperty("status").GetString()); Assert.Equal("Created through MCP", receipt.GetProperty("result").GetProperty("name").GetString());
        var read = await client.CallToolAsync("get_atlas_action", new Dictionary<string, object?> { ["actionId"] = receipt.GetProperty("id").GetString() }, cancellationToken: timeout.Token);
        Assert.NotEqual(true, read.IsError); Assert.Contains("Created through MCP", Text(read));
        await Good<GrantSummary>(await owner.PatchAsJsonAsync($"/api/integrations/grants/{grant.Id}", new { capabilities = new[] { "read" } }));
        var denied = await client.CallToolAsync("perform_atlas_action", new Dictionary<string, object?>
        { ["action"] = "workspace.create", ["argumentsJson"] = "{\"name\":\"Denied through MCP\"}", ["idempotencyKey"] = "stdio-after-downgrade" }, cancellationToken: timeout.Token);
        Assert.True(denied.IsError);
    }

    [Fact]
    public async Task Operator_adapter_remains_on_the_agent_surface_and_does_not_retry_cancelled_work()
    {
        using var handler = new CancelledHandler(); using var client = new AgentToolClient("http://127.0.0.1:5189", GrantTokens.Create(), handler);
        using var cancellation = new CancellationTokenSource();
        var pending = client.PerformActionAsync("workspace.create", "{\"name\":\"Cancel me\"}", null, "stable-key", cancellation.Token);
        await handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2)); cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(1, handler.Calls); Assert.Equal("/agent/v1/actions", handler.Path);
        await Assert.ThrowsAsync<McpException>(() => client.ActionAsync("../../api/provider/config", 0, 100, default));
        Assert.Equal(1, handler.Calls);
    }

    private static string Text(CallToolResult result) => string.Join("\n", result.Content.OfType<TextContentBlock>().Select(block => block.Text));
    private static async Task<ResearchCampaign> SeedCampaign(IntegrationTestHost host, string workspace, string root, string status)
    {
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        var conversation = new Conversation { WorkspaceId = workspace, ScopeNodeIds = [root], Title = "Citation recovery research", Mode = "research" };
        var campaign = new ResearchCampaign { WorkspaceId = workspace, ConversationId = conversation.Id, ScopeNodeId = root,
            Objective = "Find a simple, testable architecture that preserves citation identity across restore.", Status = status,
            Provider = "demo", Model = "test", ModelCallsUsed = 6, ResearchCallsUsed = 2, TasksCompleted = 4, ActiveSeconds = 20 };
        var area = new CampaignScope { CampaignId = campaign.Id, ObjectiveVersion = 1, NodeId = root, Title = "Existing provenance", Status = "approved",
            Boundaries = "Review existing citation identity evidence.", TasksStarted = 4, MaxTasks = 8 };
        db.AddRange(conversation, campaign, area);
        for (var i = 0; i < 4; i++) db.Add(new CampaignTask { CampaignId = campaign.Id, ScopeId = area.Id, ObjectiveVersion = 1, NodeId = root,
            Title = "Completed investigation " + i, Question = "Saved provenance question " + i, QuestionKey = "completed-provenance-" + i,
            Status = "completed", Summary = "Preserve this completed result." });
        await db.SaveChangesAsync(); return campaign;
    }
    private static async Task<CampaignDetail> WaitFor(HttpClient owner, string id, string status)
    {
        for (var attempt = 0; attempt < 400; attempt++)
        {
            var detail = (await owner.GetFromJsonAsync<CampaignDetail>($"/api/campaigns/{id}"))!;
            Assert.NotEqual("failed", detail.Campaign.Status);
            if (detail.Campaign.Status == status) return detail;
            await Task.Delay(25);
        }
        throw new TimeoutException("The delegated campaign did not reach " + status);
    }
    private sealed class CancelledHandler : HttpMessageHandler
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls { get; private set; }
        public string? Path { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        { Calls++; Path = request.RequestUri!.AbsolutePath; Entered.TrySetResult(); await Task.Delay(Timeout.Infinite, cancellationToken); return new(HttpStatusCode.OK); }
    }
}
