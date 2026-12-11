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

namespace Atlas.Api.Tests;

public sealed class AgentWorkspaceRoutingTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task Existing_full_control_connection_resolves_saved_research_and_chats_in_another_workspace()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient();
        var (original, root) = await host.SetupAsync(owner);
        var grant = await host.GrantAsync(owner, root, "controlAtlas");
        var other = await NewWorkspace(owner);
        var campaign = await SeedCampaign(host, other);
        using var agent = IntegrationTestHost.Agent(grant.Url, grant.Token);
        agent.DefaultRequestHeaders.Add("X-Atlas-Workspace", original);

        foreach (var (action, arguments) in new (string, object)[]
        {
            ("campaign.get", new { id = campaign.Id }),
            ("workflow.brief", new AtlasBriefRequest(campaign.Id)),
            ("workflow.status", new AtlasWorkflowStatusRequest(campaign.Id)),
            ("conversation.get", new { id = campaign.ConversationId }),
            ("knowledge.topic", new { id = other.RootNodeId }),
            ("campaign.list", new { conversationId = campaign.ConversationId })
        })
        {
            var result = await Execute(agent, action, arguments);
            Assert.Equal(other.Id, result.WorkspaceId);
            Assert.Equal("completed", result.Status);
        }

        // Legacy scoped tools retain their visible connection default; only the
        // full-control workflow/action surface resolves other workspaces.
        Assert.Equal(HttpStatusCode.NotFound, (await agent.GetAsync("/agent/v1/campaigns?campaignId=" + campaign.Id)).StatusCode);
        var info = await agent.GetFromJsonAsync<JsonElement>("/agent/v1/info");
        Assert.Equal(original, info.GetProperty("defaultWorkspaceId").GetString());
        using var scope = host.Services.CreateScope();
        Assert.Empty(await scope.ServiceProvider.GetRequiredService<AtlasDb>().Calls.ToListAsync());
    }

    [Fact]
    public async Task New_unanchored_work_requires_a_workspace_instead_of_silently_using_the_first_connection()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient();
        var (_, root) = await host.SetupAsync(owner);
        var grant = await host.GrantAsync(owner, root, "controlAtlas");
        var other = await NewWorkspace(owner);
        using var agent = IntegrationTestHost.Agent(grant.Url, grant.Token);
        var request = new AskAtlasRequest("Compare ways to retain research evidence.");
        var rejected = await Send(agent, "workflow.ask", request, key: "new-question");
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        Assert.Contains("Choose workspaceId", await rejected.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Conflict, (await Send(agent, "workspace.state", new { })).StatusCode);
        using (var before = host.Services.CreateScope())
        {
            var db = before.ServiceProvider.GetRequiredService<AtlasDb>();
            Assert.Empty(await db.Set<AgentActionReceipt>().ToListAsync());
            Assert.Empty(await db.Calls.ToListAsync());
        }
        var catalog = await Execute(agent, "workspace.list", new { });
        Assert.Contains(other.Id, catalog.Result!.Value.GetRawText());
        var result = await Execute(agent, "workflow.ask", request, other.Id, "new-question");
        Assert.Equal(other.Id, result.WorkspaceId);
        Assert.Equal(other.Id, result.Result!.Value.GetProperty("workspaceId").GetString());
        using var after = host.Services.CreateScope();
        Assert.Empty(await after.ServiceProvider.GetRequiredService<AtlasDb>().Set<ResearchCampaign>().ToListAsync());
    }

    [Fact]
    public async Task Conflicting_workspace_and_resource_ids_fail_before_any_action_or_model_call()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient();
        var (original, root) = await host.SetupAsync(owner);
        var full = await host.GrantAsync(owner, root, "controlAtlas");
        var scoped = await host.GrantAsync(owner, root, "read");
        var other = await NewWorkspace(owner);
        var campaign = await SeedCampaign(host, other);
        using var agent = IntegrationTestHost.Agent(full.Url, full.Token);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(agent, "campaign.resume",
            new { id = campaign.Id, expectedVersion = 1 }, original, "wrong-workspace")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(agent, "workflow.ask",
            new AskAtlasRequest("Explain the evidence.", root, campaign.ConversationId), key: "mixed-context")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(agent, "conversation.create",
            new { title = "Mixed scopes", scopeNodeIds = new[] { root, other.RootNodeId } }, key: "mixed-scopes")).StatusCode);
        using var limited = IntegrationTestHost.Agent(scoped.Url, scoped.Token);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(limited, "campaign.get", new { id = campaign.Id })).StatusCode);
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Empty(await db.Set<AgentActionReceipt>().ToListAsync());
        Assert.Empty(await db.Calls.ToListAsync());
        Assert.Equal("needsExperiment", (await db.Set<ResearchCampaign>().SingleAsync()).Status);
    }

    [Fact]
    public async Task Exact_retries_keep_the_accepted_workspace_after_default_changes_and_archival()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient();
        var (original, root) = await host.SetupAsync(owner);
        var full = await host.GrantAsync(owner, root, "controlAtlas");
        using var agent = IntegrationTestHost.Agent(full.Url, full.Token);
        var args = new { title = "Created once" };
        var first = await Execute(agent, "conversation.create", args, key: "stable-action");
        var other = await NewWorkspace(owner);
        await Good<GrantSummary>(await owner.PatchAsJsonAsync($"/api/integrations/grants/{full.Id}",
            new UpdateGrantRequest(["controlAtlas"], other.Id, other.RootNodeId)));
        await Good<Workspace>(await owner.PostAsJsonAsync($"/api/workspaces/{original}/archive", new { }));
        var repeated = await Execute(agent, "conversation.create", args, key: "stable-action");
        Assert.Equal(first.Id, repeated.Id); Assert.True(repeated.Reused);
        Assert.Equal(original, repeated.WorkspaceId);
        Assert.Equal(first.Result!.Value.GetRawText(), repeated.Result!.Value.GetRawText());
        Assert.Equal(HttpStatusCode.Conflict, (await Send(agent, "conversation.create", args, other.Id, "stable-action")).StatusCode);
        using var scope = host.Services.CreateScope();
        Assert.Single(await scope.ServiceProvider.GetRequiredService<AtlasDb>().Conversations.Where(c => c.Title == "Created once").ToListAsync());
    }

    [Fact]
    public async Task Old_campaign_in_another_workspace_continues_under_the_current_model_through_the_mcp_workflow()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient();
        var (_, root) = await host.SetupAsync(owner);
        var grant = await host.GrantAsync(owner, root, "controlAtlas");
        var other = await NewWorkspace(owner);
        var campaign = await SeedCampaign(host, other);
        var engine = Assert.IsType<RecordingEngine>(host.Services.GetRequiredService<IResearchEngine>());
        engine.InfoHandler = () => new("demo", "Current test provider", true, "Controlled test", "new-model");
        using var transport = new AgentToolClient(grant.Url, grant.Token);
        var tools = new AtlasAgentTools(transport);
        var response = JsonSerializer.Deserialize<AgentActionView>(await tools.ResearchWithAtlas("continue-on-current-model",
            campaignId: campaign.Id, expectedVersion: campaign.Version), Json)!;
        Assert.Equal(other.Id, response.WorkspaceId);
        Assert.Equal("queued", response.Result!.Value.GetProperty("status").GetString());
        var repeated = JsonSerializer.Deserialize<AgentActionView>(await tools.ResearchWithAtlas("continue-on-current-model",
            campaignId: campaign.Id, expectedVersion: campaign.Version), Json)!;
        Assert.True(repeated.Reused); Assert.Equal(response.Id, repeated.Id);
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        var saved = await db.Set<ResearchCampaign>().SingleAsync();
        Assert.Equal(campaign.Id, saved.Id); Assert.Equal(campaign.Objective, saved.Objective);
        Assert.Equal(campaign.Version, saved.Version); Assert.Equal("new-model", saved.Model);
        Assert.Equal(3, saved.ModelCallsUsed); Assert.Equal(1, saved.ResearchCallsUsed);
        Assert.Single(await db.Set<CampaignEvent>().Where(e => e.Kind == "providerChanged").ToListAsync());
        Assert.Empty(await db.Calls.ToListAsync()); // Queued delegated research, no conversational fallback.
    }

    [Fact]
    public async Task Experiment_reports_and_status_resolve_the_original_campaign_workspace()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient();
        var (_, root) = await host.SetupAsync(owner);
        var grant = await host.GrantAsync(owner, root, "controlAtlas");
        var other = await NewWorkspace(owner); var campaign = await SeedCampaign(host, other);
        using var agent = IntegrationTestHost.Agent(grant.Url, grant.Token);
        var report = new AgentExperimentRequest("reported-once", null, "Archive restore", "Do identifiers survive?",
            "Disposable fixture", "Export, restore, compare", "All references must survive", "One reference changed", "failed", CampaignId: campaign.Id);
        var result = await Execute(agent, "workflow.reportExperiment", new ReportAtlasExperimentRequest(report, false), key: "report-once");
        Assert.Equal(other.Id, result.WorkspaceId);
        string reportId;
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>(); var saved = await db.Set<AgentRequest>().SingleAsync();
            Assert.Equal(other.Id, saved.WorkspaceId); Assert.Equal(campaign.Id, saved.CampaignId); Assert.Equal("approved", saved.Status);
            Assert.Equal("needsExperiment", (await db.Set<ResearchCampaign>().SingleAsync()).Status);
            reportId = saved.Id;
        }
        var status = await Execute(agent, "workflow.status", new AtlasWorkflowStatusRequest(ReportId: reportId));
        Assert.Equal(other.Id, status.WorkspaceId);
    }

    [Fact]
    public async Task Connection_diagnostics_compare_builds_and_expose_scope_without_credentials_or_extra_authority()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient();
        var (workspace, root) = await host.SetupAsync(owner);
        var full = await host.GrantAsync(owner, root, "controlAtlas");
        var scoped = await host.GrantAsync(owner, root, "read");
        using var client = new AgentToolClient(full.Url, full.Token);
        var text = await new AtlasAgentTools(client).GetAtlasConnection();
        using var document = JsonDocument.Parse(text); var info = document.RootElement;
        Assert.True(info.GetProperty("buildsMatch").GetBoolean());
        Assert.Equal(AtlasBuild.Version, info.GetProperty("adapterVersion").GetString());
        var server = info.GetProperty("server");
        Assert.Equal("installation", server.GetProperty("scope").GetString());
        Assert.Equal(workspace, server.GetProperty("defaultWorkspaceId").GetString());
        Assert.Equal("test", server.GetProperty("provider").GetProperty("model").GetString());
        Assert.DoesNotContain(full.Token, text); Assert.DoesNotContain("tokenHash", text);
        using var limited = IntegrationTestHost.Agent(scoped.Url, scoped.Token);
        var restricted = await limited.GetFromJsonAsync<JsonElement>("/agent/v1/info");
        Assert.Equal("scoped", restricted.GetProperty("scope").GetString());
        Assert.Equal(JsonValueKind.Null, restricted.GetProperty("provider").ValueKind);
    }

    [Theory]
    [InlineData("demo", "illustrativeDemo")]
    [InlineData("openai", "mixedDemoAndProviderEvidence")]
    [InlineData(null, "unknownHistoricalProvenance")]
    public async Task Compact_handoff_does_not_relabel_old_evidence_when_the_current_provider_changes(string? lastProvider, string expected)
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient();
        var (_, root) = await host.SetupAsync(owner); var grant = await host.GrantAsync(owner, root, "controlAtlas");
        var other = await NewWorkspace(owner); var campaign = await SeedCampaign(host, other);
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            (await db.Set<ResearchCampaign>().SingleAsync()).Provider = "openai";
            for (var i = 0; i < 3; i++) db.Add(new CampaignInvocation { CampaignId = campaign.Id, ObjectiveVersion = 1,
                OperationId = Guid.NewGuid().ToString(), Operation = "planning", Purpose = "planning", Outcome = "completed",
                Provider = i == 2 ? lastProvider : "demo", Model = i == 2 && lastProvider is null ? null : "recorded-model" });
            await db.SaveChangesAsync();
        }
        using var agent = IntegrationTestHost.Agent(grant.Url, grant.Token);
        var receipt = await Execute(agent, "workflow.status", new AtlasWorkflowStatusRequest(campaign.Id));
        var status = receipt.Result!.Value;
        Assert.Equal(expected, status.GetProperty("handoff").GetProperty("investigations").GetProperty("evidenceMode").GetString());
        Assert.Equal(3, status.GetProperty("usage").GetProperty("recentInvocationModels").GetArrayLength());
        Assert.True(status.TryGetProperty("providerSelection", out _));
    }

    private static async Task<Workspace> NewWorkspace(HttpClient owner) =>
        await Good<Workspace>(await owner.PostAsJsonAsync("/api/workspaces", new { name = "Second research workspace" }));
    private static async Task<ResearchCampaign> SeedCampaign(IntegrationTestHost host, Workspace workspace)
    {
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        var chat = new Conversation { WorkspaceId = workspace.Id, ScopeNodeIds = [workspace.RootNodeId], Mode = "ask", Title = "Existing research" };
        var campaign = new ResearchCampaign { WorkspaceId = workspace.Id, ScopeNodeId = workspace.RootNodeId, ConversationId = chat.Id,
            Objective = "Preserve stable evidence identifiers across restores.", Status = "needsExperiment", Phase = "synthesizing",
            Provider = "demo", Model = "old-model", ModelCallsUsed = 3, ResearchCallsUsed = 1 };
        db.AddRange(chat, campaign); await db.SaveChangesAsync(); return campaign;
    }
    private static Task<HttpResponseMessage> Send(HttpClient agent, string action, object arguments, string? workspace = null, string? key = null) =>
        agent.PostAsJsonAsync("/agent/v1/actions", new AgentActionRequest(action, JsonSerializer.Serialize(arguments, Json), workspace, key));
    private static async Task<AgentActionView> Execute(HttpClient agent, string action, object arguments, string? workspace = null, string? key = null) =>
        await Good<AgentActionView>(await Send(agent, action, arguments, workspace, key));
    private static async Task<T> Good<T>(HttpResponseMessage response)
    { Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync()); return (await response.Content.ReadFromJsonAsync<T>())!; }
}
