using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Atlas.Api.Campaigns;
using Atlas.Api.Data;
using Atlas.Api.Integrations;
using Atlas.Api.Research;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Atlas.Api.Tests;

public sealed class AutonomousResearchWorkflowTests
{
    private const string Objective = "Identify a local archive approach that retains source identities across export and restore.";
    private const string Boundaries = "Compare local archive representations and citation identity. Exclude hosted services, account setup and production implementation.";
    private const string Criteria = "Explain the supported identity invariant and its limits, or propose one experiment that distinguishes the remaining candidates.";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_caller_authorized_scope_runs_source_research_and_returns_a_recommendation_without_another_approval(bool reuseStoredSource)
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient();
        var (workspace, root) = await host.SetupAsync(owner);
        var grant = await host.GrantAsync(owner, root, "controlAtlas");
        using var agent = IntegrationTestHost.Agent(grant.Url, grant.Token);
        using var worker = ActivatorUtilities.CreateInstance<CampaignWorker>(host.Services);
        if (reuseStoredSource)
        {
            using var seed = host.Services.CreateScope(); var seedDb = seed.ServiceProvider.GetRequiredService<AtlasDb>();
            seedDb.Sources.Add(new Source { NodeId = root, Title = "Earlier archive reference", Url = "https://example.org/archive-identity",
                Excerpt = "An earlier review identified this reference; the current invariant has not been assessed." });
            await seedDb.SaveChangesAsync();
        }
        var researchCalls = 0;
        var engine = Assert.IsType<RecordingEngine>(host.Services.GetRequiredService<IResearchEngine>());
        engine.ResearchHandler = (input, _) =>
        {
            Interlocked.Increment(ref researchCalls);
            Assert.Contains(Objective, input.Question);
            Assert.Contains(Boundaries, input.Question);
            return Task.FromResult(new ResearchOutput("Stable identifiers distinguish retained source identity from regenerated citation labels.",
                [new("Synthetic archive format reference", "https://example.org/archive-identity", "Records retain immutable source identifiers on export and restore.")],
                [new("A local archive should preserve source identifiers instead of regenerating them during restore.", [0], "medium")], [],
                new ResearchUsage(120, 80, 1)));
        };
        host.Lead.Handler = (input, _) =>
        {
            var area = Assert.Single(input.Scopes);
            Assert.Equal("approved", area.Status);
            Assert.Equal(Boundaries, area.Boundaries);
            Assert.Equal(Criteria, Assert.Single(input.Lifecycle.Milestones).SuccessCriteria);
            if (!input.Tasks.Any(t => t.Status == "completed"))
                return Task.FromResult(new CampaignReview("continue", "Identify the source identity rule before recommending a representation.",
                    "", "", [], [], [], [new(area.Id, "Which source identity invariant must a local archive retain across export and restore?")])
                {
                    NextDecision = new("investigate", "Primary evidence can establish the identity invariant without choosing a production implementation.",
                        "Which identifiers must remain stable?", []), TaskLineageRecorded = true
                });
            var completed = Assert.Single(input.Tasks);
            Assert.Equal("completed", completed.Status);
            Assert.NotEmpty(completed.FindingIds);
            Assert.NotEmpty(completed.SourceIds.Concat(completed.ReusedSourceIds));
            return Task.FromResult(new CampaignReview("concluded", "The source review answers the scoped identity question.",
                "Retain immutable source IDs across export and restore. A separate runtime experiment is still needed to qualify a specific implementation.",
                "", input.Context.AllowedSourceIds, ["Does the chosen implementation preserve the invariant under concurrent writes?"], [], [])
            {
                NextDecision = new("conclude", "The reference supports the identity invariant; it does not validate an implementation or commit the caller to one.", "", []),
                IncludedTaskIds = [completed.Id], TaskLineageRecorded = true,
                MilestoneAssessment = new(input.Lifecycle.CurrentMilestoneId!, "completed", "The scoped source identity invariant is established by the fixture reference; runtime behavior remains untested.")
            });
        };

        var request = new ResearchWithAtlasRequest(Objective, root,
            AuthorizedScope: new(Boundaries, Criteria, 2), Budget: new(6, 2, 3, 10));
        var first = await Good(await Send(agent, "workflow.research", request, workspace, "authorized-investigation"));
        var duplicate = await Good(await Send(agent, "workflow.research", request, workspace, "authorized-investigation"));
        Assert.Equal(first.GetProperty("id").GetString(), duplicate.GetProperty("id").GetString());
        Assert.True(duplicate.GetProperty("reused").GetBoolean());
        var id = first.GetProperty("result").GetProperty("campaignId").GetString()!;
        await worker.StartAsync(default);
        try
        {
            var completed = await Wait(owner, id, "concluded");
            Assert.Equal(1, researchCalls);
            Assert.Equal(2, host.Lead.Calls);
            Assert.Equal(3, completed.Campaign.ModelCallsUsed);
            Assert.Equal(1, completed.Campaign.ResearchCallsUsed);
            Assert.Equal(6, completed.Campaign.MaxModelCalls);
            Assert.Equal(2, completed.Campaign.MaxResearchCalls);
            Assert.Equal(3, completed.Campaign.MaxTasks);
            Assert.Equal(10, completed.Campaign.MaxDurationMinutes);
            Assert.Equal(2, Assert.Single(completed.Scopes).MaxTasks);
            Assert.Contains(completed.Events, e => e.Kind == "scopeAuthorized");
            Assert.DoesNotContain(completed.Events, e => e.Kind == "awaitingApproval");
            var task = Assert.Single(completed.Tasks);
            Assert.Single(task.FindingIds);
            Assert.Single(task.SourceIds.Concat(task.ReusedSourceIds));
            Assert.Equal(reuseStoredSource ? 0 : 1, task.SourceIds.Length);
            Assert.Equal(reuseStoredSource ? 1 : 0, task.ReusedSourceIds.Length);
            Assert.Equal("completed", task.Status);

            var brief = await Run(agent, "workflow.brief", new AtlasBriefRequest(id), workspace);
            var handoff = brief.GetProperty("handoff");
            Assert.Equal("researchRecommendationsOnly", handoff.GetProperty("authority").GetString());
            Assert.Equal(1, handoff.GetProperty("investigations").GetProperty("completedWithStoredFindingsAndSources").GetInt32());
            Assert.Equal("callerDelegated", Assert.Single(handoff.GetProperty("authorizedAreas").EnumerateArray()).GetProperty("method").GetString());
            var recommendation = brief.GetProperty("lifecycle").GetProperty("nextDecision");
            Assert.Equal("researchRecommendation", recommendation.GetProperty("authority").GetString());
            Assert.Equal("caller", recommendation.GetProperty("decisionOwner").GetString());
            Assert.True(brief.GetProperty("basis").GetProperty("freshResearchPerformed").GetBoolean());
        }
        finally { await worker.StopAsync(default); }

        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Single(await db.Set<ResearchCampaign>().ToListAsync());
        var finding = Assert.Single(await db.Findings.ToListAsync());
        var source = Assert.Single(await db.Sources.ToListAsync());
        Assert.Contains(source.Id, finding.SourceIds);
        Assert.Equal("https://example.org/archive-identity", source.Url);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Convenience_resume_preserves_explicit_or_default_finite_allowances_and_the_area_cap(bool supplyBudget)
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient();
        var (workspace, root) = await host.SetupAsync(owner);
        var grant = await host.GrantAsync(owner, root, "controlAtlas"); using var agent = IntegrationTestHost.Agent(grant.Url, grant.Token);
        var budget = supplyBudget ? new CampaignBudgetRequest(7, 3, 4, 12) : new CampaignBudgetRequest();
        var started = await Run(agent, "workflow.research", new ResearchWithAtlasRequest(Objective, root,
            AuthorizedScope: new(Boundaries, Criteria, 1), Budget: supplyBudget ? budget : null), workspace, "bounded-start");
        var id = started.GetProperty("campaignId").GetString()!;
        await Good(await owner.PostAsJsonAsync($"/api/campaigns/{id}/control", new CampaignControlRequest("pause", 1)));

        var resumed = await Run(agent, "workflow.research", new ResearchWithAtlasRequest(CampaignId: id, ExpectedVersion: 1), workspace, "bounded-resume");
        Assert.Equal("queued", resumed.GetProperty("status").GetString());
        var detail = await owner.GetFromJsonAsync<CampaignDetail>($"/api/campaigns/{id}");
        Assert.NotNull(detail);
        Assert.Equal(budget.MaxModelCalls, detail.Campaign.MaxModelCalls);
        Assert.Equal(budget.MaxResearchCalls, detail.Campaign.MaxResearchCalls);
        Assert.Equal(budget.MaxTasks, detail.Campaign.MaxTasks);
        Assert.Equal(budget.MaxDurationMinutes, detail.Campaign.MaxDurationMinutes);
        Assert.Equal(1, Assert.Single(detail.Scopes).MaxTasks);
        Assert.Equal(Boundaries, detail.Scopes[0].Boundaries);
        Assert.Equal("explicit", detail.Policy!.Source);
        Assert.Equal(0, detail.Campaign.ModelCallsUsed);

        Assert.Equal(HttpStatusCode.Conflict, (await Send(agent, "workflow.research", new ResearchWithAtlasRequest(
            CampaignId: id, AuthorizedScope: new("Also research hosted vendors.", Criteria)), workspace, "no-silent-expansion")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(agent, "workflow.research", new ResearchWithAtlasRequest(
            CampaignId: id, Budget: new(20, 10, 8, 30)), workspace, "no-silent-budget-increase")).StatusCode);
    }

    [Fact]
    public async Task A_materially_different_model_proposal_stays_pending_and_a_plan_is_not_reported_as_source_research()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient();
        var (workspace, root) = await host.SetupAsync(owner);
        var grant = await host.GrantAsync(owner, root, "controlAtlas"); using var agent = IntegrationTestHost.Agent(grant.Url, grant.Token);
        using var worker = ActivatorUtilities.CreateInstance<CampaignWorker>(host.Services);
        var engine = Assert.IsType<RecordingEngine>(host.Services.GetRequiredService<IResearchEngine>());
        engine.ResearchHandler = (_, _) => throw new InvalidOperationException("Unapproved expanded work must never reach the investigator.");
        host.Lead.Handler = (input, _) => Task.FromResult(new CampaignReview("continue", "The proposed hosted comparison exceeds the local-only authorization.",
            "", "", [], ["Would a hosted comparison materially change the archive decision?"],
            [new(input.Campaign.ScopeNodeId, false, "Hosted archive services", "Compare externally hosted archival services.",
                "Which hosted service supports durable source identifiers?", "A sourced hosted-service comparison.",
                "Hosted archive services only; this expands the existing local-only authorization.", ["Which hosted services retain immutable source IDs?"])], [])
        { NextDecision = new("investigate", "Request a separate scope decision before investigating hosted services.", "Is the proposed expansion useful?", []), TaskLineageRecorded = true });
        var started = await Run(agent, "workflow.research", new ResearchWithAtlasRequest(Objective, root,
            AuthorizedScope: new(Boundaries, Criteria)), workspace, "new-area-proposal");
        var id = started.GetProperty("campaignId").GetString()!;
        await worker.StartAsync(default);
        try
        {
            var awaiting = await Wait(owner, id, "awaitingApproval");
            Assert.Equal(2, awaiting.Scopes.Count);
            Assert.Equal(Boundaries, Assert.Single(awaiting.Scopes, s => s.Status == "approved").Boundaries);
            Assert.Equal("Hosted archive services", Assert.Single(awaiting.Scopes, s => s.Status == "pending").Title);
            Assert.Empty(awaiting.Tasks);
            Assert.Equal(0, awaiting.Campaign.ResearchCallsUsed);
            Assert.Equal(1, awaiting.Campaign.ModelCallsUsed);

            var status = await Run(agent, "workflow.status", new AtlasWorkflowStatusRequest(id), workspace);
            var handoff = status.GetProperty("handoff");
            Assert.Equal("researchRecommendationsOnly", handoff.GetProperty("authority").GetString());
            Assert.Equal("unresolved", handoff.GetProperty("questionState").GetString());
            Assert.Equal(0, handoff.GetProperty("investigations").GetProperty("completedWithStoredFindingsAndSources").GetInt32());
            Assert.Equal("completed", handoff.GetProperty("latestReview").GetProperty("status").GetString());
            Assert.False(status.GetProperty("basis").GetProperty("freshResearchPerformed").GetBoolean());
            Assert.Equal("reviewArea", status.GetProperty("nextAction").GetProperty("kind").GetString());
            Assert.Equal("caller", status.GetProperty("researchDecision").GetProperty("decisionOwner").GetString());
        }
        finally { await worker.StopAsync(default); }
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Empty(await db.Findings.ToListAsync()); Assert.Empty(await db.Sources.ToListAsync());
    }

    [Fact]
    public async Task Research_without_upfront_authorization_keeps_the_existing_area_approval_flow()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient();
        var (workspace, root) = await host.SetupAsync(owner);
        var grant = await host.GrantAsync(owner, root, "controlAtlas"); using var agent = IntegrationTestHost.Agent(grant.Url, grant.Token);
        using var worker = ActivatorUtilities.CreateInstance<CampaignWorker>(host.Services);
        var started = await Run(agent, "workflow.research", new ResearchWithAtlasRequest(Objective, root), workspace, "normal-discovery");
        var id = started.GetProperty("campaignId").GetString()!;
        await worker.StartAsync(default);
        try
        {
            var awaiting = await Wait(owner, id, "awaitingApproval");
            Assert.Equal("pending", Assert.Single(awaiting.Scopes).Status);
            Assert.DoesNotContain(awaiting.Events, e => e.Kind == "scopeAuthorized");
            Assert.Empty(awaiting.Tasks);
            Assert.Equal(0, awaiting.Campaign.ResearchCallsUsed);
        }
        finally { await worker.StopAsync(default); }
    }

    [Fact]
    public async Task Invalid_authorization_or_budget_cannot_leave_a_campaign_or_conversation_behind()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient();
        var (workspace, root) = await host.SetupAsync(owner);
        var grant = await host.GrantAsync(owner, root, "controlAtlas"); using var agent = IntegrationTestHost.Agent(grant.Url, grant.Token);
        var cases = new[]
        {
            new ResearchWithAtlasRequest(Objective, root, AuthorizedScope: new("", Criteria)),
            new ResearchWithAtlasRequest(Objective, root, AuthorizedScope: new(Boundaries, "")),
            new ResearchWithAtlasRequest(Objective, root, AuthorizedScope: new(Boundaries, Criteria, 0)),
            new ResearchWithAtlasRequest(Objective, root, AuthorizedScope: new(Boundaries, Criteria), Budget: new(2, 1, 1, 1))
        };
        for (var index = 0; index < cases.Length; index++)
            Assert.Equal(HttpStatusCode.BadRequest, (await Send(agent, "workflow.research", cases[index], workspace, "invalid-scope-" + index)).StatusCode);

        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Empty(await db.Set<ResearchCampaign>().ToListAsync());
        Assert.Empty(await db.Set<CampaignScope>().ToListAsync());
        Assert.Empty(await db.Set<CampaignMilestone>().ToListAsync());
        Assert.Empty(await db.Conversations.ToListAsync());
        Assert.Empty(await db.Calls.ToListAsync());
    }

    [Fact]
    public async Task A_scoped_connection_cannot_promote_its_research_request_into_an_authorization()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient();
        var (workspace, root) = await host.SetupAsync(owner);
        var grant = await host.GrantAsync(owner, root, "read", "requestResearch"); using var agent = IntegrationTestHost.Agent(grant.Url, grant.Token);

        Assert.Equal(HttpStatusCode.Forbidden, (await Send(agent, "workflow.research", new ResearchWithAtlasRequest(Objective, root,
            AuthorizedScope: new(Boundaries, Criteria)), workspace, "scoped-cannot-authorize")).StatusCode);

        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Empty(await db.Set<ResearchCampaign>().ToListAsync());
        Assert.Empty(await db.Set<CampaignScope>().ToListAsync());
        Assert.Empty(await db.Calls.ToListAsync());
    }

    [Fact]
    public async Task Accepted_evidence_does_not_offer_resume_while_a_failed_focused_retry_still_restricts_the_campaign()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient();
        var (workspace, root) = await host.SetupAsync(owner);
        var grant = await host.GrantAsync(owner, root, "controlAtlas"); using var agent = IntegrationTestHost.Agent(grant.Url, grant.Token);
        var started = await Run(agent, "workflow.research", new ResearchWithAtlasRequest(Objective, root,
            AuthorizedScope: new(Boundaries, Criteria)), workspace, "failed-focused-handoff");
        var id = started.GetProperty("campaignId").GetString()!;
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            var campaign = await db.Set<ResearchCampaign>().SingleAsync(c => c.Id == id);
            var area = await db.Set<CampaignScope>().SingleAsync(s => s.CampaignId == id);
            campaign.Status = "paused"; campaign.Phase = "researching";
            var task = new CampaignTask { CampaignId = id, ScopeId = area.Id, ObjectiveVersion = campaign.Version,
                NodeId = root, Title = "Identity invariant", Question = "Which identifiers survive restore?", QuestionKey = "focused-handoff",
                Status = "failed", StartedAt = DateTime.UtcNow.AddMinutes(-1), CompletedAt = DateTime.UtcNow,
                Error = "The focused provider attempt failed." };
            db.Add(task);
            db.Add(new CampaignRetrySelection { CampaignId = id, ScopeId = area.Id, TaskId = task.Id,
                ObjectiveVersion = campaign.Version, Status = "failed", PreviousStatus = "failed" });
            db.Add(new CampaignEvidenceReceipt { CampaignId = id, RequestId = Guid.NewGuid().ToString(), NodeId = root,
                Title = "New fallback evidence", Status = "accepted", AcceptedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }

        var status = await Run(agent, "workflow.status", new AtlasWorkflowStatusRequest(id), workspace);
        Assert.Equal("resolveFocusedRetry", status.GetProperty("nextAction").GetProperty("kind").GetString());
        Assert.Equal("get_research_brief", status.GetProperty("nextAction").GetProperty("tool").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await Send(agent, "workflow.research",
            new ResearchWithAtlasRequest(CampaignId: id, ExpectedVersion: 1), workspace, "restricted-resume")).StatusCode);
    }

    private static Task<HttpResponseMessage> Send(HttpClient client, string action, object arguments, string workspace, string? key = null) =>
        client.PostAsJsonAsync("/agent/v1/actions", new AgentActionRequest(action, JsonSerializer.Serialize(arguments, Json), workspace, key));
    private static async Task<JsonElement> Good(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }
    private static async Task<JsonElement> Run(HttpClient client, string action, object arguments, string workspace, string? key = null) =>
        (await Good(await Send(client, action, arguments, workspace, key))).GetProperty("result");
    private static async Task<CampaignDetail> Wait(HttpClient client, string id, string expectedStatus)
    {
        for (var attempt = 0; attempt < 300; attempt++)
        {
            var detail = (await client.GetFromJsonAsync<CampaignDetail>($"/api/campaigns/{id}"))!;
            if (detail.Campaign.Status == expectedStatus) return detail;
            Assert.NotEqual("failed", detail.Campaign.Status);
            await Task.Delay(25);
        }
        var final = (await client.GetFromJsonAsync<CampaignDetail>($"/api/campaigns/{id}"))!;
        throw new TimeoutException($"Campaign did not reach {expectedStatus}; current state is {final.Campaign.Status}: {final.Campaign.Error}");
    }
}
