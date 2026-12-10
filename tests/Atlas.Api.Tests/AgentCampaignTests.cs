using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Atlas.Api.Campaigns;
using Atlas.Api.Data;
using Atlas.Api.Integrations;
using Atlas.Api.Research;
using Atlas.Api.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Atlas.Api.Tests;

public sealed class AgentCampaignTests
{
    private static async Task<T> Success<T>(HttpResponseMessage response)
    { Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync()); return (await response.Content.ReadFromJsonAsync<T>())!; }

    private static async Task<ResearchCampaign> SavedCampaign(IntegrationTestHost host, string workspace, string node, string objective, string status = "needsExperiment")
    {
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        var conversation = new Conversation { WorkspaceId = workspace, ScopeNodeIds = [node], Mode = "research", Title = objective };
        var campaign = new ResearchCampaign { WorkspaceId = workspace, ConversationId = conversation.Id, ScopeNodeId = node,
            Objective = objective, Status = status, Provider = "demo", Model = "test", Summary = "Saved comparison of evidence retention designs.",
            PrototypeBrief = "Measure whether citation identifiers survive export and restart.", OpenQuestions = ["Does identity remain stable across restore?"] };
        db.AddRange(conversation, campaign); await db.SaveChangesAsync(); return campaign;
    }

    private static AgentExperimentRequest Experiment(string key, string? node = null, string? campaign = null) =>
        new(key, node, "Citation retention prototype", "Does identity survive restart?", "A disposable SQLite database with synthetic evidence.",
            "Create citations, restart the process, and compare identifiers.", "Pass only if every citation resolves to the same source; fail on missing or changed identities.",
            "One citation changed identity after restore; the initial implementation failed.", "failed", ["https://example.org/artifacts/retention-report"],
            "synthetic-revision-001", "Single-machine synthetic fixture; no production measurements.", campaign);

    [Fact]
    public async Task Research_requests_are_pending_and_idempotent_until_atomic_owner_acceptance_creates_a_chat_and_campaign()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient(); var (_, root) = await host.SetupAsync(owner);
        var grant = await host.GrantAsync(owner, root, "read", "requestResearch"); using var agent = IntegrationTestHost.Agent(grant.Url, grant.Token);
        var input = new AgentCampaignRequest("durable-objective", null, "Retention architecture", "Compare the simplest ways to retain citation identity.", new(6, 3, 4, 10));
        var pending = await Success<AgentRequestDetail>(await agent.PostAsJsonAsync("/agent/v1/campaigns", input));
        Assert.Equal("campaign", pending.Kind); Assert.Equal("pendingReview", pending.Status); Assert.Null(pending.CampaignId); Assert.Null(pending.ProposalId);
        Assert.Equal(pending.Id, (await Success<AgentRequestDetail>(await agent.PostAsJsonAsync("/agent/v1/campaigns", input))).Id);
        Assert.Equal(HttpStatusCode.Conflict, (await agent.PostAsJsonAsync("/agent/v1/campaigns", input with { Objective = "A different objective" })).StatusCode);
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>(); Assert.Single(await db.Set<AgentRequest>().ToListAsync());
            Assert.Empty(await db.Set<ResearchCampaign>().ToListAsync()); Assert.Empty(await db.Conversations.ToListAsync());
            Assert.Empty(await db.Set<CampaignTask>().ToListAsync()); Assert.Empty(await db.Calls.ToListAsync()); Assert.Empty(await db.Jobs.ToListAsync());
        }
        // Failure after a new conversation has been staged must leave no orphan thread or partial acceptance.
        var engine = Assert.IsType<RecordingEngine>(host.Services.GetRequiredService<IResearchEngine>());
        engine.InfoHandler = () => new("demo", "Unavailable fixture", false, "Disconnected deliberately", "test");
        Assert.Equal(HttpStatusCode.Conflict, (await owner.PostAsJsonAsync($"/api/integrations/requests/{pending.Id}/decision", new ReviewAgentRequest(true))).StatusCode);
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>(); Assert.Empty(await db.Conversations.ToListAsync()); Assert.Empty(await db.Set<ResearchCampaign>().ToListAsync());
            Assert.Equal("pendingReview", (await db.Set<AgentRequest>().SingleAsync()).Status);
        }
        engine.InfoHandler = null;
        var accepted = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => owner.PostAsJsonAsync($"/api/integrations/requests/{pending.Id}/decision", new ReviewAgentRequest(true))));
        var first = await Success<AgentRequestDetail>(accepted[0]); var repeated = await Success<AgentRequestDetail>(accepted[1]);
        Assert.NotNull(first.CampaignId); Assert.Equal(first.CampaignId, repeated.CampaignId); Assert.Equal("queued", first.Status);
        var retried = await Success<AgentRequestDetail>(await agent.PostAsJsonAsync("/agent/v1/campaigns", input)); Assert.Equal(first.CampaignId, retried.CampaignId);
        var tracked = await agent.GetFromJsonAsync<AgentRequestDetail>("/agent/v1/requests/" + pending.Id); Assert.Equal(first.CampaignId, tracked!.CampaignId); Assert.NotNull(tracked.Result);
        using var final = host.Services.CreateScope(); var database = final.ServiceProvider.GetRequiredService<AtlasDb>();
        var campaign = await database.Set<ResearchCampaign>().SingleAsync(); var conversation = await database.Conversations.SingleAsync();
        Assert.Equal(conversation.Id, campaign.ConversationId); Assert.Equal("research", conversation.Mode); Assert.Equal(input.Title, conversation.Title); Assert.Equal(new[] { root }, conversation.ScopeNodeIds);
        Assert.Equal(input.Objective, campaign.Objective); Assert.Equal(6, campaign.MaxModelCalls); Assert.Equal(3, campaign.MaxResearchCalls);
        var message = await database.Messages.SingleAsync(); Assert.Equal(conversation.Id, message.ConversationId); Assert.Equal(input.Objective, message.Content);
        Assert.Single(await database.Set<CampaignEvent>().ToListAsync()); Assert.Empty(await database.Calls.ToListAsync()); Assert.Empty(await database.Set<CampaignTask>().ToListAsync());
    }

    [Fact]
    public async Task Omitted_agent_allowances_follow_global_policy_and_retry_keeps_the_same_request()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient(); var (_, root) = await host.SetupAsync(owner);
        var grant = await host.GrantAsync(owner, root, "read", "requestResearch"); using var agent = IntegrationTestHost.Agent(grant.Url, grant.Token);
        var settings = host.Services.GetRequiredService<GlobalSettingsStore>();
        var original = settings.Current;
        settings.Update(new(original.Version, Research: original.Research with { MaxModelCalls = 70, MaxResearchCalls = 40, MaxTasks = 35,
            EnableModelCallLimit = true, EnableResearchCallLimit = true, EnableTaskLimit = true }), "test");
        var input = new AgentCampaignRequest("global-defaults", null, "Retain citation identity", "Research citation retention across restart.");
        var pending = await Success<AgentRequestDetail>(await agent.PostAsJsonAsync("/agent/v1/campaigns", input));
        settings.Update(new(settings.Current.Version, Research: settings.Current.Research with { MaxModelCalls = 80 }), "test");
        var retry = await Success<AgentRequestDetail>(await agent.PostAsJsonAsync("/agent/v1/campaigns", input));
        Assert.Equal(pending.Id, retry.Id);
        await Success<AgentRequestDetail>(await owner.PostAsJsonAsync($"/api/integrations/requests/{pending.Id}/decision", new ReviewAgentRequest(true)));
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>(); var campaign = await db.Set<ResearchCampaign>().SingleAsync();
            Assert.Equal(80, campaign.MaxModelCalls); Assert.Equal(40, campaign.MaxResearchCalls); Assert.Equal(35, campaign.MaxTasks);
            Assert.Equal("global", (await db.Set<CampaignPolicyState>().SingleAsync()).Source);
            Assert.Equal("auto", campaign.ContextProfile); Assert.Empty(await db.Calls.ToListAsync());
        }
        var overridden = input with { IdempotencyKey = "partial-override", BudgetOverrides = new(MaxModelCalls: 6) };
        var second = await Success<AgentRequestDetail>(await agent.PostAsJsonAsync("/agent/v1/campaigns", overridden));
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>(); var request = await db.Set<AgentRequest>().SingleAsync(r => r.Id == second.Id);
            var payload = JsonSerializer.Deserialize<AgentCampaignRequest>(request.PayloadJson, AgentApplication.Json)!;
            Assert.Equal(6, payload.Budget!.MaxModelCalls); Assert.Equal(4, payload.Budget.MaxResearchCalls); Assert.Equal(35, payload.Budget.MaxTasks);
            Assert.Null(payload.BudgetOverrides);
        }
    }

    [Fact]
    public async Task Saved_campaign_status_and_results_preserve_citations_and_deny_records_outside_the_current_grant()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient(); var (workspace, root) = await host.SetupAsync(owner);
        var branch = await AtlasFactory.CreateAsync(owner, root, "Allowed research"); var child = await AtlasFactory.CreateAsync(owner, branch, "Evidence identity");
        var sibling = await AtlasFactory.CreateAsync(owner, root, "PRIVATE_RESEARCH");
        var campaign = await SavedCampaign(host, workspace, branch, "ALLOWED_OBJECTIVE");
        var other = await SavedCampaign(host, workspace, sibling, "PRIVATE_OBJECTIVE");
        string citationId, hiddenSourceId;
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            var source = new Source { NodeId = child, Title = "Saved supporting documentation", Url = "https://example.org/identity", Excerpt = "Scoped citation invariants." };
            var hidden = new Source { NodeId = sibling, Title = "PRIVATE_SOURCE", Url = "https://example.org/private", Excerpt = "PRIVATE_SOURCE_EXCERPT" };
            var area = new CampaignScope { CampaignId = campaign.Id, ObjectiveVersion = 1, NodeId = child, Title = "Identity", Status = "pending", Boundaries = "Only citation retention.", MaxTasks = 2 };
            db.AddRange(source, hidden, area); citationId = source.Id; hiddenSourceId = hidden.Id;
            db.Add(new CampaignTask { CampaignId = campaign.Id, ObjectiveVersion = 1, ScopeId = area.Id, NodeId = child, Title = "Compare identity", Status = "completed", Summary = "Saved task evidence narrows the prototype.", SourceIds = [source.Id] });
            (await db.Set<ResearchCampaign>().SingleAsync(c => c.Id == campaign.Id)).CitedSourceIds = [source.Id]; await db.SaveChangesAsync();
        }
        var grant = await host.GrantAsync(owner, branch, "read"); using var agent = IntegrationTestHost.Agent(grant.Url, grant.Token);
        var list = await agent.GetFromJsonAsync<JsonElement>("/agent/v1/campaigns");
        Assert.Equal(campaign.Id, Assert.Single(list.GetProperty("campaigns").EnumerateArray()).GetProperty("id").GetString());
        var status = await agent.GetFromJsonAsync<JsonElement>("/agent/v1/campaigns?campaignId=" + campaign.Id);
        Assert.Equal("needsExperiment", status.GetProperty("status").GetString()); Assert.Equal(1, status.GetProperty("pendingApprovals").GetInt32()); Assert.Single(status.GetProperty("tasks").EnumerateArray());
        var result = await agent.GetFromJsonAsync<JsonElement>($"/agent/v1/campaigns/{campaign.Id}/result");
        Assert.True(result.GetProperty("ready").GetBoolean()); Assert.Equal(campaign.PrototypeBrief, result.GetProperty("prototypeBrief").GetString());
        Assert.Equal(citationId, Assert.Single(result.GetProperty("citedSourceIds").EnumerateArray()).GetString());
        Assert.Equal("https://example.org/identity", Assert.Single(result.GetProperty("sources").EnumerateArray()).GetProperty("url").GetString());
        Assert.DoesNotContain("PRIVATE", result.GetRawText());
        Assert.Equal(HttpStatusCode.NotFound, (await agent.GetAsync("/agent/v1/campaigns?campaignId=" + other.Id)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await agent.GetAsync($"/agent/v1/campaigns/{other.Id}/result")).StatusCode);
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>(); (await db.Set<ResearchCampaign>().SingleAsync(c => c.Id == campaign.Id)).CitedSourceIds = [hiddenSourceId]; await db.SaveChangesAsync();
        }
        Assert.Equal(HttpStatusCode.Conflict, (await agent.GetAsync($"/agent/v1/campaigns/{campaign.Id}/result")).StatusCode);
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            (await db.Set<ResearchCampaign>().SingleAsync(c => c.Id == campaign.Id)).CitedSourceIds = [citationId];
            (await db.Nodes.SingleAsync(n => n.Id == child)).ParentId = sibling; await db.SaveChangesAsync();
        }
        Assert.Equal(HttpStatusCode.NotFound, (await agent.GetAsync("/agent/v1/campaigns?campaignId=" + campaign.Id)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await agent.GetAsync($"/agent/v1/campaigns/{campaign.Id}/result")).StatusCode);
        using var check = host.Services.CreateScope(); Assert.Empty(await check.ServiceProvider.GetRequiredService<AtlasDb>().Calls.ToListAsync());
    }

    [Fact]
    public async Task Experiment_submission_and_owner_acceptance_preserve_unverified_failed_results_without_resuming_research()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient(); var (workspace, root) = await host.SetupAsync(owner);
        var campaign = await SavedCampaign(host, workspace, root, "Measure citation identity");
        var grant = await host.GrantAsync(owner, root, "read", "submitEvidence"); using var agent = IntegrationTestHost.Agent(grant.Url, grant.Token);
        var input = Experiment("observed-experiment", campaign: campaign.Id);
        var pending = await Success<AgentRequestDetail>(await agent.PostAsJsonAsync("/agent/v1/experiments", input));
        Assert.Equal("experiment", pending.Kind); Assert.Equal("pendingReview", pending.Status); Assert.Null(pending.FindingId);
        Assert.Equal(pending.Id, (await Success<AgentRequestDetail>(await agent.PostAsJsonAsync("/agent/v1/experiments", input))).Id);
        Assert.Equal(HttpStatusCode.Conflict, (await agent.PostAsJsonAsync("/agent/v1/experiments", input with { Outcome = "passed" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await agent.PostAsJsonAsync("/agent/v1/experiments", input with { IdempotencyKey = "invalid-artifact", ArtifactUrls = ["file:///private/local-file"] })).StatusCode);
        var review = await owner.GetFromJsonAsync<JsonElement>("/api/integrations/requests/" + pending.Id);
        Assert.Equal(input.Setup, review.GetProperty("payload").GetProperty("setup").GetString()); Assert.Equal(input.ObservedOutcome, review.GetProperty("payload").GetProperty("observedOutcome").GetString());
        Assert.Equal("failed", review.GetProperty("payload").GetProperty("outcome").GetString()); Assert.Equal(input.CodeRevision, review.GetProperty("payload").GetProperty("codeRevision").GetString());
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>(); Assert.Empty(await db.Findings.ToListAsync()); Assert.Empty(await db.Sources.ToListAsync()); Assert.Empty(await db.Calls.ToListAsync());
        }
        var accepted = await Success<AgentRequestDetail>(await owner.PostAsJsonAsync($"/api/integrations/requests/{pending.Id}/decision", new ReviewAgentRequest(true)));
        Assert.Equal(campaign.Id, accepted.CampaignId); Assert.NotNull(accepted.FindingId);
        Assert.Equal(accepted.FindingId, (await Success<AgentRequestDetail>(await owner.PostAsJsonAsync($"/api/integrations/requests/{pending.Id}/decision", new ReviewAgentRequest(true)))).FindingId);
        using var final = host.Services.CreateScope(); var database = final.ServiceProvider.GetRequiredService<AtlasDb>();
        var finding = await database.Findings.SingleAsync(); Assert.Equal("experiment", finding.Kind); Assert.Equal("low", finding.Confidence);
        Assert.Contains("not independently verified", finding.Text); Assert.Contains("Reported outcome: failed", finding.Text); Assert.Contains(input.ExpectedOutcome, finding.Text);
        Assert.Contains(input.ObservedOutcome, finding.Text); Assert.Contains(input.CodeRevision!, finding.Text); Assert.Contains(input.Limitations!, finding.Text);
        var source = await database.Sources.SingleAsync(); Assert.Equal("externalAgent", source.Origin); Assert.Equal(input.ArtifactUrls![0], source.Url); Assert.Equal(source.Id, Assert.Single(finding.SourceIds));
        Assert.Contains("has not fetched, executed, or independently verified", source.Excerpt);
        Assert.Equal("needsExperiment", (await database.Set<ResearchCampaign>().SingleAsync()).Status); Assert.Single(await database.Set<CampaignEvent>().ToListAsync(), e => e.Kind == "experimentAccepted");
        Assert.Empty(await database.Calls.ToListAsync()); Assert.Empty(await database.Jobs.ToListAsync()); Assert.Empty(await database.Set<CampaignTask>().ToListAsync());

        // Only the owner's explicit resume spends a review call, and the accepted result
        // must reach the lead with its failure, limitations, and unverified provenance intact.
        host.Lead.Handler = (reviewInput, _) =>
        {
            Assert.Contains("Reported outcome: failed", reviewInput.Context.Text);
            Assert.Contains("not independently verified", reviewInput.Context.Text);
            Assert.Contains(input.Limitations!, reviewInput.Context.Text); Assert.Contains(source.Id, reviewInput.Context.AllowedSourceIds);
            Assert.Empty(reviewInput.Tasks);
            return Task.FromResult(new CampaignReview("concluded", "The reported trial changes the assessment.",
                "The submitted implementation failed the identity check. Its report remains unverified; preserve source identity before repeating the prototype.", "", [source.Id], [], [], [])
            { EvidenceAssessments = reviewInput.AcceptedEvidence.Evidence.Where(e => e.Complete)
                .Select(e => new CampaignEvidenceAssessment(e.ReceiptId, "applied", "The external failure changes the identity decision; its provenance remains unverified.")).ToArray() });
        };
        var engine = Assert.IsType<RecordingEngine>(host.Services.GetRequiredService<IResearchEngine>());
        engine.ResearchHandler = (_, _) => throw new InvalidOperationException("Reassessment must not launch an investigation.");
        using var worker = ActivatorUtilities.CreateInstance<CampaignWorker>(host.Services); await worker.StartAsync(default);
        try
        {
            await Success<CampaignDetail>(await owner.PostAsJsonAsync($"/api/campaigns/{campaign.Id}/control", new CampaignControlRequest("resume", 1)));
            CampaignDetail? reassessed = null;
            for (var attempt = 0; attempt < 300; attempt++)
            {
                reassessed = await owner.GetFromJsonAsync<CampaignDetail>($"/api/campaigns/{campaign.Id}");
                if (reassessed!.Campaign.Status == "concluded") break;
                Assert.NotEqual("failed", reassessed.Campaign.Status); await Task.Delay(25);
            }
            Assert.Equal("concluded", reassessed!.Campaign.Status); Assert.Equal(1, host.Lead.Calls);
            Assert.Equal(campaign.Objective, reassessed.Campaign.Objective); Assert.Equal(1, reassessed.Campaign.Version);
            Assert.Equal(1, reassessed.Campaign.ModelCallsUsed); Assert.Equal(0, reassessed.Campaign.ResearchCallsUsed); Assert.Empty(reassessed.Tasks);
            Assert.Equal([source.Id], reassessed.Campaign.CitedSourceIds);
            var result = await agent.GetFromJsonAsync<JsonElement>($"/agent/v1/campaigns/{campaign.Id}/result");
            Assert.True(result.GetProperty("ready").GetBoolean()); Assert.Contains("remains unverified", result.GetProperty("conclusion").GetString());
            Assert.Equal("externalAgent", Assert.Single(result.GetProperty("sources").EnumerateArray()).GetProperty("origin").GetString());
        }
        finally { await worker.StopAsync(default); }
    }

    [Fact]
    public async Task Campaign_and_experiment_tools_enforce_capabilities_and_revocation_without_owner_routes()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient(); var (_, root) = await host.SetupAsync(owner);
        var readerGrant = await host.GrantAsync(owner, root, "read"); using var reader = IntegrationTestHost.Agent(readerGrant.Url, readerGrant.Token);
        var input = new AgentCampaignRequest("capability-request", null, "Evidence identity", "Compare citation retention designs.");
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.PostAsJsonAsync("/agent/v1/campaigns", input)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.PostAsJsonAsync("/agent/v1/experiments", Experiment("denied-experiment"))).StatusCode);
        var writerGrant = await host.GrantAsync(owner, root, "requestResearch", "submitEvidence"); using var writer = IntegrationTestHost.Agent(writerGrant.Url, writerGrant.Token);
        var pending = await Success<AgentRequestDetail>(await writer.PostAsJsonAsync("/agent/v1/campaigns", input));
        var approved = await Success<AgentRequestDetail>(await owner.PostAsJsonAsync($"/api/integrations/requests/{pending.Id}/decision", new ReviewAgentRequest(true)));
        var receipt = await writer.GetFromJsonAsync<AgentRequestDetail>("/agent/v1/requests/" + pending.Id); Assert.Equal(approved.CampaignId, receipt!.CampaignId); Assert.Null(receipt.Result);
        foreach (var path in new[] { "/agent/v1/topics", "/agent/v1/campaigns", $"/agent/v1/campaigns/{approved.CampaignId}/result" })
            Assert.Equal(HttpStatusCode.Forbidden, (await writer.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await writer.PostAsJsonAsync($"/api/campaigns/{approved.CampaignId}/control", new CampaignControlRequest("resume", 1))).StatusCode);
        await Success<JsonElement>(await owner.PostAsJsonAsync($"/api/integrations/grants/{writerGrant.Id}/revoke", new { }));
        Assert.Equal(HttpStatusCode.Unauthorized, (await writer.GetAsync("/agent/v1/requests/" + pending.Id)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await writer.PostAsJsonAsync("/agent/v1/campaigns", input)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await writer.PostAsJsonAsync("/agent/v1/experiments", Experiment("revoked-experiment"))).StatusCode);
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Empty(await db.Findings.ToListAsync()); Assert.Empty(await db.Calls.ToListAsync()); Assert.Single(await db.Set<AgentRequest>().ToListAsync());
    }

    [Fact]
    public async Task Campaign_tool_responses_bound_encoded_content_and_disclose_omissions()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient(); var (workspace, root) = await host.SetupAsync(owner);
        var campaign = await SavedCampaign(host, workspace, root, "A bounded objective");
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>(); var saved = await db.Set<ResearchCampaign>().SingleAsync();
            var large = string.Concat(Enumerable.Repeat("\"Unicode citation 🧪\n", 1200));
            saved.Objective = large; saved.Summary = large; saved.Conclusion = large; saved.PrototypeBrief = large; saved.OpenQuestions = Enumerable.Repeat(large, 15).ToArray();
            for (var i = 0; i < 50; i++)
            {
                var area = new CampaignScope { CampaignId = saved.Id, ObjectiveVersion = 1, NodeId = root, Title = "Area " + i, Boundaries = large };
                db.Add(area); db.Add(new CampaignTask { CampaignId = saved.Id, ScopeId = area.Id, ObjectiveVersion = 1, NodeId = root, Title = "Task " + i, Summary = large });
            }
            await db.SaveChangesAsync();
        }
        var grant = await host.GrantAsync(owner, root, "read"); using var agent = IntegrationTestHost.Agent(grant.Url, grant.Token);
        foreach (var path in new[] { "/agent/v1/campaigns?campaignId=" + campaign.Id, $"/agent/v1/campaigns/{campaign.Id}/result" })
        {
            var body = await agent.GetStringAsync(path); Assert.True(body.Length <= 32000, $"Encoded response exceeded the configured allowance: {body.Length} characters.");
            var data = JsonSerializer.Deserialize<JsonElement>(body); Assert.True(data.GetProperty("truncated").GetBoolean()); Assert.True(data.TryGetProperty("omitted", out _));
        }
        using var check = host.Services.CreateScope(); Assert.Empty(await check.ServiceProvider.GetRequiredService<AtlasDb>().Calls.ToListAsync());
    }
}
