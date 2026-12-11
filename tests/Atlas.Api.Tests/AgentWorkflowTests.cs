using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Atlas.Api.Campaigns;
using Atlas.Api.Data;
using Atlas.Api.Hosting;
using Atlas.Api.Integrations;
using Atlas.Api.Mcp;
using Atlas.Api.Research;
using Atlas.Api.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Atlas.Api.Tests;

public sealed class AgentWorkflowTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static Task<HttpResponseMessage> Send(HttpClient client, string action, object arguments, string workspace, string? key = null) =>
        client.PostAsJsonAsync("/agent/v1/actions", new AgentActionRequest(action, JsonSerializer.Serialize(arguments, Json), workspace, key));
    private static async Task<JsonElement> Good(HttpResponseMessage response)
    { Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync()); return await response.Content.ReadFromJsonAsync<JsonElement>(); }
    private static async Task<JsonElement> Run(HttpClient client, string action, object arguments, string workspace, string? key = null) =>
        (await Good(await Send(client, action, arguments, workspace, key))).GetProperty("result");

    private static async Task<ResearchCampaign> Campaign(IntegrationTestHost host, string workspace, string root, int calls = 0)
    {
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        var conversation = new Conversation { WorkspaceId = workspace, ScopeNodeIds = [root], Mode = "ask", Title = "Durable research" };
        var campaign = new ResearchCampaign { WorkspaceId = workspace, ScopeNodeId = root, ConversationId = conversation.Id,
            Objective = "Discover a simple durable research archive.", Status = "needsExperiment", Phase = "synthesizing", Provider = "demo", Model = "test",
            PrototypeBrief = "Measure citation retention across a restart.", ModelCallsUsed = calls };
        db.AddRange(conversation, campaign); await db.SaveChangesAsync(); return campaign;
    }
    private static AgentExperimentRequest Report(string campaign, string key = "measured-identity") => new(key, null, "Identifier recovery trial",
        "Are source references preserved?", "A disposable SQLite archive.", "Create, export, restore, and compare references.",
        "All references must resolve; otherwise the trial fails.", "One reference changed. Other identifiers survived; the fix remains untested.", "failed",
        ["https://example.org/artifacts/identity-trial"], "fixture-revision", "A controlled local report, not production evidence.", campaign);

    [Fact]
    public async Task Ask_is_idempotent_discussion_and_scoped_grants_cannot_start_high_level_work()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient(); var (workspace, root) = await host.SetupAsync(owner);
        var scoped = await host.GrantAsync(owner, root, "read"); using var limited = IntegrationTestHost.Agent(scoped.Url, scoped.Token);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(limited, "workflow.ask", new AskAtlasRequest("Explain evidence provenance."), workspace, "denied-ask")).StatusCode);
        var grant = await host.GrantAsync(owner, root, "controlAtlas"); using var agent = IntegrationTestHost.Agent(grant.Url, grant.Token);
        var request = new AskAtlasRequest("/research Explain this quoted command; do not start a campaign.", root);
        var first = await Good(await Send(agent, "workflow.ask", request, workspace, "one-question"));
        var repeated = await Good(await Send(agent, "workflow.ask", request, workspace, "one-question"));
        Assert.Equal(first.GetProperty("id").GetString(), repeated.GetProperty("id").GetString()); Assert.True(repeated.GetProperty("reused").GetBoolean());
        Assert.NotNull(first.GetProperty("result").GetProperty("conversationId").GetString());
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Single(await db.Conversations.ToListAsync()); Assert.Equal(2, await db.Messages.CountAsync()); Assert.Single(await db.Calls.ToListAsync());
        Assert.Empty(await db.Set<ResearchCampaign>().ToListAsync()); Assert.Empty(await db.Proposals.ToListAsync()); Assert.Empty(await db.Jobs.ToListAsync());
        var engine = Assert.IsType<RecordingEngine>(host.Services.GetRequiredService<IResearchEngine>()); Assert.Equal("ask", engine.LastChat!.Mode);
    }

    [Fact]
    public async Task High_level_research_starts_and_resumes_one_goal_without_replacing_its_objective()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient(); var (workspace, root) = await host.SetupAsync(owner);
        var grant = await host.GrantAsync(owner, root, "controlAtlas"); using var agent = IntegrationTestHost.Agent(grant.Url, grant.Token);
        var started = await Run(agent, "workflow.research", new ResearchWithAtlasRequest("Compare durable citation strategies.", root), workspace, "start-goal");
        var id = started.GetProperty("campaignId").GetString()!;
        var conversation = started.GetProperty("conversationId").GetString()!;
        var sameChat = await Run(agent, "workflow.research", new ResearchWithAtlasRequest("Compare durable citation strategies.", ConversationId: conversation), workspace, "same-chat-new-action");
        Assert.Equal(id, sameChat.GetProperty("campaignId").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await Send(agent, "workflow.research", new ResearchWithAtlasRequest("Replace the goal silently.", ConversationId: conversation), workspace, "reject-chat-replacement")).StatusCode);
        await Good(await owner.PostAsJsonAsync($"/api/campaigns/{id}/control", new CampaignControlRequest("pause", 1)));
        var resumed = await Run(agent, "workflow.research", new ResearchWithAtlasRequest(CampaignId: id, ExpectedVersion: 1), workspace, "resume-goal");
        Assert.Equal(id, resumed.GetProperty("campaignId").GetString()); Assert.Equal("queued", resumed.GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await Send(agent, "workflow.research", new ResearchWithAtlasRequest("An unrelated goal", CampaignId: id), workspace, "reject-replacement")).StatusCode);
        var brief = await Run(agent, "workflow.brief", new AtlasBriefRequest(id), workspace);
        Assert.Equal("Compare durable citation strategies.", brief.GetProperty("objective").GetString()); Assert.True(brief.TryGetProperty("nextAction", out _));
        using var scope = host.Services.CreateScope(); Assert.Single(await scope.ServiceProvider.GetRequiredService<AtlasDb>().Set<ResearchCampaign>().ToListAsync());
    }

    [Fact]
    public async Task Reporting_a_result_accepts_and_resumes_the_original_goal_and_exposes_actual_evaluation()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient(); var (workspace, root) = await host.SetupAsync(owner);
        var topic = await AtlasFactory.CreateAsync(owner, root, "Retention methods");
        var campaign = await Campaign(host, workspace, topic);
        var grant = await host.GrantAsync(owner, root, "controlAtlas"); using var agent = IntegrationTestHost.Agent(grant.Url, grant.Token);
        using var worker = ActivatorUtilities.CreateInstance<CampaignWorker>(host.Services);
        host.Lead.Handler = (input, _) =>
        {
            var evidence = Assert.Single(input.AcceptedEvidence.Evidence); Assert.True(evidence.Complete);
            Assert.Contains("One reference changed", evidence.Text); Assert.Contains("not production evidence", evidence.Text);
            return Task.FromResult(new CampaignReview("concluded", "The report identifies a specific identity failure.",
                "Preserve identifier mappings before repeating this failed criterion; broader durability remains unresolved.", "", [], [], [], [])
            { DecisionRationale = "Use the observed mismatch to narrow the next implementation change.",
                EvidenceAssessments = [new(evidence.ReceiptId, "applied", "The complete unverified report shows which reference changed.")] });
        };
        var request = new ReportAtlasExperimentRequest(Report(campaign.Id));
        var receipt = await Good(await Send(agent, "workflow.reportExperiment", request, workspace, "report-once"));
        var result = receipt.GetProperty("result"); var id = result.GetProperty("reportId").GetString()!;
        Assert.Equal(campaign.Id, result.GetProperty("campaignId").GetString()); Assert.Equal("queued", result.GetProperty("continuation").GetProperty("status").GetString());
        Assert.Equal("accepted", result.GetProperty("report").GetProperty("evidenceState").GetString());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("report").GetProperty("evaluatedAt").ValueKind);
        var repeated = await Good(await Send(agent, "workflow.reportExperiment", request, workspace, "report-once")); Assert.True(repeated.GetProperty("reused").GetBoolean());
        await worker.StartAsync(default);
        try
        {
            JsonElement status = default;
            for (var attempt = 0; attempt < 200; attempt++)
            {
                status = await Run(agent, "workflow.status", new AtlasWorkflowStatusRequest(campaign.Id, id), workspace);
                if (status.GetProperty("report").GetProperty("evidenceState").GetString() == "applied") break;
                Assert.NotEqual("failed", status.GetProperty("status").GetString()); await Task.Delay(25);
            }
            Assert.Equal("applied", status.GetProperty("report").GetProperty("evidenceState").GetString());
            Assert.Equal(campaign.Objective, status.GetProperty("objective").GetString());
            var brief = await Run(agent, "workflow.brief", new AtlasBriefRequest(campaign.Id), workspace);
            Assert.Single(brief.GetProperty("basis").GetProperty("appliedEvidenceIds").EnumerateArray());
            Assert.Equal(1, brief.GetProperty("usage").GetProperty("modelCalls").GetInt32());
        }
        finally { await worker.StopAsync(default); }
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Single(await db.Set<ResearchCampaign>().ToListAsync()); Assert.Single(await db.Set<AgentRequest>().ToListAsync());
        var finding = Assert.Single(await db.Findings.ToListAsync()); Assert.Equal(topic, finding.NodeId); Assert.Equal("low", finding.Confidence);
    }

    [Fact]
    public async Task Ceiling_block_keeps_the_report_and_does_not_hide_failed_continuation_or_resubmit_it()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient(); var (workspace, root) = await host.SetupAsync(owner);
        var campaign = await Campaign(host, workspace, root, 3);
        var settings = host.Services.GetRequiredService<GlobalSettingsStore>();
        settings.Update(new(settings.Current.Version, Research: settings.Current.Research with { EnableModelCallLimit = true, MaxModelCalls = 3, MaxResearchCalls = 1 }), "test");
        var grant = await host.GrantAsync(owner, root, "controlAtlas"); using var agent = IntegrationTestHost.Agent(grant.Url, grant.Token);
        var request = new ReportAtlasExperimentRequest(Report(campaign.Id));
        var result = await Run(agent, "workflow.reportExperiment", request, workspace, "report-at-ceiling");
        Assert.Equal("blocked", result.GetProperty("continuation").GetProperty("status").GetString());
        Assert.Equal("accepted", result.GetProperty("report").GetProperty("evidenceState").GetString());
        Assert.NotNull(result.GetProperty("reportId").GetString()); Assert.Contains("ceiling", result.GetProperty("continuation").GetProperty("reason").GetString());
        var raised = settings.Current.Research with { MaxModelCalls = 6, MaxResearchCalls = 3 };
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(agent, "settings.update", new GlobalSettingsChange(settings.Current.Version, Research: raised), workspace, "cannot-self-raise")).StatusCode);
        settings.Update(new(settings.Current.Version, Research: raised), "test");
        var resumed = await Run(agent, "workflow.research", new ResearchWithAtlasRequest(CampaignId: campaign.Id), workspace, "continue-after-owner-change");
        Assert.Equal("queued", resumed.GetProperty("status").GetString());
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Single(await db.Set<AgentRequest>().ToListAsync()); Assert.Single(await db.Findings.ToListAsync()); Assert.Empty(await db.Calls.ToListAsync());
    }

    [Theory]
    [InlineData(true, "newInvestigationsIncluded")]
    [InlineData(false, "savedEvidenceOnly")]
    [InlineData(null, "unknownHistoricalLineage")]
    public async Task Compact_brief_distinguishes_investigation_lineage_and_exposes_actionable_specifications(bool? fresh, string basis)
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient(); var (workspace, root) = await host.SetupAsync(owner);
        var campaign = await Campaign(host, workspace, root);
        var fixture = await Lifecycle(host, campaign, root, fresh);
        var grant = await host.GrantAsync(owner, root, "controlAtlas"); using var agent = IntegrationTestHost.Agent(grant.Url, grant.Token);
        var brief = await Run(agent, "workflow.brief", new AtlasBriefRequest(campaign.Id), workspace);
        Assert.Equal(basis, brief.GetProperty("basis").GetProperty("researchBasis").GetString());
        Assert.Equal(fixture.Review.Id, brief.GetProperty("basis").GetProperty("reviewId").GetString());
        Assert.Equal(1, brief.GetProperty("basis").GetProperty("omittedEvidenceCount").GetInt32());
        Assert.Equal(fixture.Milestone.Id, brief.GetProperty("lifecycle").GetProperty("currentMilestoneId").GetString());
        Assert.Equal("proposed", Assert.Single(brief.GetProperty("lifecycle").GetProperty("hypotheses").EnumerateArray()).GetProperty("status").GetString());
        Assert.Equal("measure", brief.GetProperty("lifecycle").GetProperty("nextDecision").GetProperty("action").GetString());
        Assert.Equal("campaign.get", brief.GetProperty("expansion").GetProperty("action").GetString());
        var experiment = await Run(agent, "workflow.nextExperiment", new AtlasBriefRequest(campaign.Id), workspace);
        Assert.True(experiment.GetProperty("available").GetBoolean()); Assert.Equal("structured", experiment.GetProperty("specificationKind").GetString());
        var specification = experiment.GetProperty("experiment");
        Assert.Equal(fixture.Experiment.Id, specification.GetProperty("id").GetString());
        Assert.Equal(fixture.Experiment.Measurements, specification.GetProperty("measurements").GetString());
        Assert.Equal(fixture.Experiment.SuccessCriteria, specification.GetProperty("successCriteria").GetString());
        Assert.Equal(fixture.Experiment.FailureCriteria, specification.GetProperty("failureCriteria").GetString());
        Assert.Equal("Identifier diff", Assert.Single(specification.GetProperty("requiredArtifacts").EnumerateArray()).GetString());
        Assert.Equal(fixture.Hypothesis.Id, experiment.GetProperty("hypothesis").GetProperty("id").GetString());
        Assert.Equal(fixture.Milestone.Id, experiment.GetProperty("reportWith").GetProperty("milestoneId").GetString());
        using var scope = host.Services.CreateScope(); Assert.Empty(await scope.ServiceProvider.GetRequiredService<AtlasDb>().Calls.ToListAsync());
    }

    [Fact]
    public async Task Compact_basis_exposes_reused_assessment_provenance_without_claiming_another_raw_read()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient(); var (workspace, root) = await host.SetupAsync(owner);
        var campaign = await Campaign(host, workspace, root); var fixture = await Lifecycle(host, campaign, root, false);
        var earlierAt = DateTime.UtcNow.AddMinutes(-2);
        var prior = new CampaignReviewReceipt { CampaignId = campaign.Id, ObjectiveVersion = campaign.Version, Status = "completed", Phase = "synthesizing",
            CreatedAt = earlierAt, CompletedAt = earlierAt, Summary = "The earlier review identified one unresolved citation." };
        var finding = new Finding { NodeId = root, Kind = "experiment", Confidence = "low", Text = "A controlled external report found one unresolved citation." };
        var receipt = new CampaignEvidenceReceipt { CampaignId = campaign.Id, NodeId = root, FindingId = finding.Id, RequestId = Guid.NewGuid().ToString(),
            Title = "Recovery trial", Status = "evaluated", ReceivedAt = earlierAt, AcceptedAt = earlierAt, EvaluatedAt = earlierAt,
            LastReviewId = prior.Id, Assessment = "The failure supports testing explicit citation mappings next." };
        prior.IncludedEvidenceIds = [receipt.Id]; prior.EvaluatedEvidenceIds = [receipt.Id];
        prior.Summary = string.Concat(Enumerable.Repeat("Earlier synthesis with retained limitations. ", 50));
        var summary = WorkflowService.Bound(prior.Summary, 1000);
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>(); db.AddRange(prior, finding, receipt);
            var current = await db.Set<CampaignReviewReceipt>().SingleAsync(r => r.Id == fixture.Review.Id);
            current.OmittedEvidenceIds = [];
            current.ReusedEvidenceAssessments = [new(receipt.Id, finding.Id, prior.Id, receipt.Title, earlierAt, receipt.Assessment, summary, true)];
            await db.SaveChangesAsync();
        }
        var grant = await host.GrantAsync(owner, root, "controlAtlas"); using var agent = IntegrationTestHost.Agent(grant.Url, grant.Token);
        var brief = await Run(agent, "workflow.brief", new AtlasBriefRequest(campaign.Id), workspace); var basis = brief.GetProperty("basis");
        Assert.Empty(basis.GetProperty("includedEvidenceIds").EnumerateArray()); Assert.Empty(basis.GetProperty("evaluatedEvidenceIds").EnumerateArray());
        Assert.Empty(basis.GetProperty("appliedEvidenceIds").EnumerateArray());
        Assert.Empty(basis.GetProperty("omittedEvidenceIds").EnumerateArray());
        Assert.Equal(receipt.Id, Assert.Single(basis.GetProperty("reusedEvidenceIds").EnumerateArray()).GetString());
        Assert.Equal(1, basis.GetProperty("reusedAssessmentCount").GetInt32());
        var reused = Assert.Single(basis.GetProperty("reusedEvidenceAssessments").EnumerateArray());
        Assert.Equal(prior.Id, reused.GetProperty("priorReviewId").GetString()); Assert.Equal(finding.Id, reused.GetProperty("findingId").GetString());
        Assert.Equal(receipt.Assessment, reused.GetProperty("assessment").GetString()); Assert.True(reused.GetProperty("reviewSummaryTruncated").GetBoolean());
        Assert.Contains("not a new reading", reused.GetProperty("provenance").GetString());
        Assert.Contains(brief.GetProperty("coverage").GetProperty("shortenedFields").EnumerateArray(),
            field => field.GetProperty("path").GetString() == $"basis.reusedEvidenceAssessments[{receipt.Id}].reviewSummary");
        var expansion = reused.GetProperty("originalFinding");
        var original = await Run(agent, expansion.GetProperty("action").GetString()!, expansion.GetProperty("arguments"), expansion.GetProperty("workspaceId").GetString()!);
        Assert.Contains(finding.Text, original.GetRawText());
        using var check = host.Services.CreateScope(); var verify = check.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Equal(summary, (await verify.Set<CampaignReviewReceipt>().SingleAsync(r => r.Id == fixture.Review.Id)).ReusedEvidenceAssessments.Single().ReviewSummary);
        Assert.Empty(await verify.Calls.ToListAsync());
    }

    [Fact]
    public async Task Linked_report_infers_its_narrow_topic_and_reopens_the_same_concluded_goal_once()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient(); var (workspace, root) = await host.SetupAsync(owner);
        var topic = await AtlasFactory.CreateAsync(owner, root, "Citation retention");
        var campaign = await Campaign(host, workspace, root); var fixture = await Lifecycle(host, campaign, topic, false);
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>(); var saved = await db.Set<ResearchCampaign>().SingleAsync();
            saved.Status = "concluded"; saved.Conclusion = "Earlier conclusion before the next measured result."; await db.SaveChangesAsync();
        }
        var grant = await host.GrantAsync(owner, root, "controlAtlas"); using var agent = IntegrationTestHost.Agent(grant.Url, grant.Token);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(agent, "workflow.research", new ResearchWithAtlasRequest(CampaignId: campaign.Id), workspace, "nothing-new")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(agent, "workflow.research", new ResearchWithAtlasRequest(campaign.Objective, ConversationId: campaign.ConversationId), workspace, "no-duplicate-conclusion")).StatusCode);
        var invalid = new ReportAtlasExperimentRequest(Report(campaign.Id, "invalid-link") with { ExperimentId = fixture.Experiment.Id, MilestoneId = Guid.NewGuid().ToString() });
        Assert.Equal(HttpStatusCode.NotFound, (await Send(agent, "workflow.reportExperiment", invalid, workspace, "invalid-link")).StatusCode);
        using (var scope = host.Services.CreateScope()) Assert.Empty(await scope.ServiceProvider.GetRequiredService<AtlasDb>().Set<AgentRequest>().ToListAsync());
        var request = new ReportAtlasExperimentRequest(Report(campaign.Id) with { ExperimentId = fixture.Experiment.Id });
        var first = await Good(await Send(agent, "workflow.reportExperiment", request, workspace, "linked-report"));
        var again = await Good(await Send(agent, "workflow.reportExperiment", request, workspace, "linked-report"));
        Assert.Equal(first.GetProperty("id").GetString(), again.GetProperty("id").GetString()); Assert.True(again.GetProperty("reused").GetBoolean());
        var result = first.GetProperty("result"); Assert.Equal("queued", result.GetProperty("continuation").GetProperty("status").GetString());
        Assert.Equal("accepted", result.GetProperty("report").GetProperty("evidenceState").GetString());
        Assert.Equal(fixture.Experiment.Id, result.GetProperty("report").GetProperty("experimentId").GetString());
        Assert.Equal(fixture.Milestone.Id, result.GetProperty("report").GetProperty("milestoneId").GetString());
        Assert.Equal("externallyReportedUnverified", result.GetProperty("report").GetProperty("verification").GetString());
        using var check = host.Services.CreateScope(); var verify = check.ServiceProvider.GetRequiredService<AtlasDb>();
        var retained = Assert.Single(await verify.Set<ResearchCampaign>().ToListAsync()); Assert.Equal(campaign.Objective, retained.Objective);
        Assert.Equal(campaign.Version, retained.Version); Assert.Equal("", retained.Conclusion); Assert.Equal("queued", retained.Status);
        Assert.Equal(topic, Assert.Single(await verify.Findings.ToListAsync()).NodeId);
        Assert.Single(await verify.Set<CampaignExperimentResult>().ToListAsync()); Assert.Single(await verify.Set<AgentRequest>().ToListAsync());
        Assert.Equal("reported", (await verify.Set<CampaignExperimentSpecification>().SingleAsync()).Status);
        Assert.Empty(await verify.Calls.ToListAsync());
    }

    [Theory]
    [InlineData("needsExperiment", false, "notRequested", "reassessEvidence")]
    [InlineData("awaitingApproval", true, "awaitingApproval", "reviewArea")]
    public async Task Accepted_report_never_reappears_as_a_legacy_experiment_and_continuation_reports_the_real_state(
        string status, bool shouldContinue, string continuation, string nextAction)
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient(); var (workspace, root) = await host.SetupAsync(owner);
        var campaign = await Campaign(host, workspace, root); var fixture = await Lifecycle(host, campaign, root, false);
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>(); (await db.Set<ResearchCampaign>().SingleAsync()).Status = status;
            if (status == "awaitingApproval") db.Add(new CampaignScope { CampaignId = campaign.Id, NodeId = root, ObjectiveVersion = campaign.Version,
                Title = "Independent source verification", Status = "pending", Description = "Determine which references survive independent recovery.", Boundaries = "Citation identity only." });
            await db.SaveChangesAsync();
        }
        var grant = await host.GrantAsync(owner, root, "controlAtlas"); using var agent = IntegrationTestHost.Agent(grant.Url, grant.Token);
        var report = await Run(agent, "workflow.reportExperiment", new ReportAtlasExperimentRequest(Report(campaign.Id) with { ExperimentId = fixture.Experiment.Id }, shouldContinue), workspace, "report-waiting");
        Assert.Equal(continuation, report.GetProperty("continuation").GetProperty("status").GetString());
        var current = await Run(agent, "workflow.status", new AtlasWorkflowStatusRequest(campaign.Id), workspace);
        Assert.Equal(nextAction, current.GetProperty("nextAction").GetProperty("kind").GetString());
        var next = await Run(agent, "workflow.nextExperiment", new AtlasBriefRequest(campaign.Id), workspace);
        Assert.False(next.GetProperty("available").GetBoolean()); Assert.Equal("none", next.GetProperty("specificationKind").GetString());
        Assert.Equal(JsonValueKind.Null, next.GetProperty("proposedExperiment").ValueKind);
        Assert.Equal(nextAction, next.GetProperty("nextAction").GetProperty("kind").GetString());
    }

    [Theory]
    [InlineData("needsExperiment", "implement", "implement")]
    [InlineData("needsExperiment", "reconsider", "reconsider")]
    [InlineData("cancelled", "measure", "stopped")]
    [InlineData("concluded", "measure", "readConclusion")]
    [InlineData("noProgress", "measure", "reconsider")]
    public async Task Next_action_respects_recorded_decision_and_does_not_resume_a_cancelled_goal(string status, string decision, string expected)
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient(); var (workspace, root) = await host.SetupAsync(owner);
        var campaign = await Campaign(host, workspace, root); await Lifecycle(host, campaign, root, false);
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>(); (await db.Set<ResearchCampaign>().SingleAsync()).Status = status;
            (await db.Set<CampaignResearchDecision>().SingleAsync()).Action = decision;
            db.Add(new CampaignScope { CampaignId = campaign.Id, NodeId = root, ObjectiveVersion = campaign.Version,
                Title = "An old pending area", Status = "pending", Description = "Retained proposal history." });
            await db.SaveChangesAsync();
        }
        var grant = await host.GrantAsync(owner, root, "controlAtlas"); using var agent = IntegrationTestHost.Agent(grant.Url, grant.Token);
        var result = await Run(agent, "workflow.status", new AtlasWorkflowStatusRequest(campaign.Id), workspace);
        Assert.Equal(expected, result.GetProperty("nextAction").GetProperty("kind").GetString());
        Assert.Equal("get_research_brief", result.GetProperty("nextAction").GetProperty("tool").GetString());
    }

    [Fact]
    public async Task Compact_views_bound_encoded_unicode_and_preserve_originals_with_explicit_expansion()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient(); var (workspace, root) = await host.SetupAsync(owner);
        var campaign = await Campaign(host, workspace, root); await Lifecycle(host, campaign, root, false);
        host.Services.GetRequiredService<IConfiguration>()["Integrations:ContextCharacters"] = "8000";
        var original = string.Concat(Enumerable.Repeat("界🌐\n", 700));
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>(); var saved = await db.Set<ResearchCampaign>().SingleAsync();
            saved.Summary = original; saved.Objective = original; saved.Conclusion = original; saved.OpenQuestions = Enumerable.Repeat(original, 24).ToArray();
            var spec = await db.Set<CampaignExperimentSpecification>().SingleAsync();
            spec.Setup = original; spec.Procedure = original; spec.Measurements = original; spec.SuccessCriteria = original; spec.FailureCriteria = original;
            var review = await db.Set<CampaignReviewReceipt>().SingleAsync(); review.OmittedEvidenceIds = Enumerable.Range(0, 70).Select(_ => Guid.NewGuid().ToString()).ToArray();
            await db.SaveChangesAsync();
        }
        var grant = await host.GrantAsync(owner, root, "controlAtlas"); using var agent = IntegrationTestHost.Agent(grant.Url, grant.Token);
        foreach (var action in new[] { "workflow.brief", "workflow.nextExperiment", "workflow.status" })
        {
            var result = await Run(agent, action, new AtlasBriefRequest(campaign.Id), workspace);
            Assert.True(result.GetRawText().Length <= 8000, $"{action} exceeded its encoded context allowance: {result.GetRawText().Length}");
            Assert.True(result.GetProperty("coverage").GetProperty("viewShortened").GetBoolean());
            Assert.Equal("campaign.get", result.GetProperty("expansion").GetProperty("action").GetString());
            Assert.Equal(campaign.Id, result.GetProperty("expansion").GetProperty("arguments").GetProperty("id").GetString());
        }
        using var check = host.Services.CreateScope(); var verify = check.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Equal(original, (await verify.Set<ResearchCampaign>().SingleAsync()).Objective);
        Assert.Equal(original, (await verify.Set<CampaignExperimentSpecification>().SingleAsync()).SuccessCriteria);
        Assert.Equal(70, (await verify.Set<CampaignReviewReceipt>().SingleAsync()).OmittedEvidenceIds.Length);
    }

    [Fact]
    public async Task Expansion_and_next_action_keep_a_nondefault_workspace_even_when_the_view_is_reduced()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient(); var (_, root) = await host.SetupAsync(owner);
        var second = await Good(await owner.PostAsJsonAsync("/api/workspaces", new { name = "Second research workspace" }));
        var workspace = second.GetProperty("id").GetString()!; var otherRoot = second.GetProperty("rootNodeId").GetString()!;
        var campaign = await Campaign(host, workspace, otherRoot); await Lifecycle(host, campaign, otherRoot, false);
        host.Services.GetRequiredService<IConfiguration>()["Integrations:ContextCharacters"] = "8000";
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>(); var saved = await db.Set<ResearchCampaign>().SingleAsync();
            saved.Objective = new string('界', 2000); saved.Summary = saved.Objective; saved.PrototypeBrief = saved.Objective; await db.SaveChangesAsync();
        }
        var grant = await host.GrantAsync(owner, root, "controlAtlas"); using var agent = IntegrationTestHost.Agent(grant.Url, grant.Token);
        var brief = await Run(agent, "workflow.brief", new AtlasBriefRequest(campaign.Id), workspace);
        Assert.True(brief.GetProperty("coverage").TryGetProperty("omittedSections", out _));
        Assert.Equal(workspace, brief.GetProperty("workspaceId").GetString());
        var expansion = brief.GetProperty("expansion"); Assert.Equal(workspace, expansion.GetProperty("workspaceId").GetString());
        var original = await Run(agent, expansion.GetProperty("action").GetString()!, expansion.GetProperty("arguments"), expansion.GetProperty("workspaceId").GetString()!);
        Assert.Equal(campaign.Id, original.GetProperty("campaign").GetProperty("id").GetString());
        Assert.Equal(workspace, original.GetProperty("campaign").GetProperty("workspaceId").GetString());
        var next = brief.GetProperty("nextAction"); Assert.Equal(workspace, next.GetProperty("workspaceId").GetString());
        Assert.Equal(workspace, next.GetProperty("arguments").GetProperty("workspaceId").GetString());
        using var transport = new AgentToolClient(grant.Url, grant.Token);
        var tools = new AtlasAgentTools(transport);
        using var response = JsonDocument.Parse(await tools.GetNextExperiment(next.GetProperty("arguments").GetProperty("campaignId").GetString()!,
            next.GetProperty("arguments").GetProperty("workspaceId").GetString()!));
        var experiment = response.RootElement.GetProperty("result");
        Assert.Equal(campaign.Id, experiment.GetProperty("campaignId").GetString());
    }

    [Fact]
    public async Task Official_mcp_workflow_tools_complete_the_discussion_research_measurement_handoff()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient(); var (workspace, root) = await host.SetupAsync(owner);
        var grant = await host.GrantAsync(owner, root, "controlAtlas"); var (command, arguments) = LocalAppHost.McpCommand();
        var transport = new StdioClientTransport(new() { Name = "Atlas workflow protocol test", Command = command, Arguments = arguments,
            EnvironmentVariables = new Dictionary<string, string?> { ["ATLAS_AGENT_URL"] = grant.Url, ["ATLAS_AGENT_TOKEN"] = grant.Token,
                ["DOTNET_ROOT"] = Environment.GetEnvironmentVariable("DOTNET_ROOT"), ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1" } });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60)); await using var client = await McpClient.CreateAsync(transport, cancellationToken: timeout.Token);
        async Task<JsonElement> Call(string name, Dictionary<string, object?> args)
        {
            args["workspaceId"] = workspace;
            var response = await client.CallToolAsync(name, args, cancellationToken: timeout.Token);
            var text = string.Join("\n", response.Content.OfType<TextContentBlock>().Select(c => c.Text)); Assert.NotEqual(true, response.IsError);
            return JsonDocument.Parse(text).RootElement.Clone();
        }
        var asked = await Call("ask_atlas", new() { ["question"] = "What approaches preserve citation identity?", ["idempotencyKey"] = "mcp-ask", ["nodeId"] = root });
        var conversation = asked.GetProperty("result").GetProperty("conversationId").GetString()!;
        using (var scope = host.Services.CreateScope()) Assert.Empty(await scope.ServiceProvider.GetRequiredService<AtlasDb>().Set<ResearchCampaign>().ToListAsync());
        var started = await Call("research_with_atlas", new() { ["objective"] = "Find a simple durable citation archive.", ["conversationId"] = conversation, ["idempotencyKey"] = "mcp-research",
            ["authorizedScope"] = new { boundaries = "Compare evidence identity and archive recovery. Exclude model training.", successCriteria = "A supported comparison or one discriminating experiment.", maxTasks = 2 },
            ["budget"] = new { maxModelCalls = 8, maxResearchCalls = 4, maxTasks = 4, maxDurationMinutes = 20 } });
        var id = started.GetProperty("result").GetProperty("campaignId").GetString()!;
        ResearchCampaign campaign;
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>(); campaign = await db.Set<ResearchCampaign>().SingleAsync();
            var approved = Assert.Single(await db.Set<CampaignScope>().ToListAsync()); Assert.Equal("approved", approved.Status); Assert.Equal(2, approved.MaxTasks);
            Assert.Equal("explicit", (await db.Set<CampaignPolicyState>().SingleAsync()).Source);
            Assert.Equal(8, campaign.MaxModelCalls);
            // This fixture now advances from the explicitly delegated question to
            // the saved experiment used by the rest of the protocol round trip.
            foreach (var milestone in await db.Set<CampaignMilestone>().ToListAsync()) milestone.Status = "superseded";
            campaign.Status = "needsExperiment"; campaign.Phase = "synthesizing"; await db.SaveChangesAsync();
        }
        var fixture = await Lifecycle(host, campaign, root, false);
        var brief = await Call("get_research_brief", new() { ["campaignId"] = id }); Assert.Equal("savedEvidenceOnly", brief.GetProperty("result").GetProperty("basis").GetProperty("researchBasis").GetString());
        var next = await Call("get_next_experiment", new() { ["campaignId"] = id }); Assert.Equal(fixture.Experiment.Id, next.GetProperty("result").GetProperty("experiment").GetProperty("id").GetString());
        var args = new Dictionary<string, object?> { ["campaignId"] = id, ["idempotencyKey"] = "mcp-report", ["title"] = "Measured recovery",
            ["question"] = "Are source IDs retained?", ["setup"] = "Disposable fixture archive.", ["procedure"] = "Create, export, restore, diff identifiers.",
            ["expectedOutcome"] = "Zero changed identifiers; any mismatch fails.", ["observedOutcome"] = "One source ID changed.", ["outcome"] = "failed",
            ["experimentId"] = fixture.Experiment.Id, ["milestoneId"] = fixture.Milestone.Id };
        var report = await Call("report_experiment", args); var retry = await Call("report_experiment", args);
        Assert.Equal(report.GetProperty("id").GetString(), retry.GetProperty("id").GetString()); Assert.True(retry.GetProperty("reused").GetBoolean());
        var result = report.GetProperty("result"); Assert.Equal("queued", result.GetProperty("continuation").GetProperty("status").GetString());
        var status = await Call("get_atlas_status", new() { ["campaignId"] = id, ["reportId"] = result.GetProperty("reportId").GetString() });
        Assert.Equal("accepted", status.GetProperty("result").GetProperty("report").GetProperty("evidenceState").GetString());
        Assert.Equal(fixture.Experiment.Id, status.GetProperty("result").GetProperty("report").GetProperty("experimentId").GetString());
        using var check = host.Services.CreateScope(); var verify = check.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Single(await verify.Set<ResearchCampaign>().ToListAsync()); Assert.Single(await verify.Set<CampaignExperimentResult>().ToListAsync());
    }

    private static async Task<(CampaignMilestone Milestone, CampaignHypothesis Hypothesis, CampaignExperimentSpecification Experiment, CampaignReviewReceipt Review)>
        Lifecycle(IntegrationTestHost host, ResearchCampaign campaign, string node, bool? fresh)
    {
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        var milestone = new CampaignMilestone { CampaignId = campaign.Id, ObjectiveVersion = campaign.Version, Title = "Reference identity", Question = "Can a restart retain every reference?", SuccessCriteria = "All identifiers resolve after restart." };
        var hypothesis = new CampaignHypothesis { CampaignId = campaign.Id, MilestoneId = milestone.Id, Title = "Stable reference mapping", Statement = "Explicit ID mappings may preserve citations.", Limitations = "A proposed explanation awaiting a controlled trial." };
        var review = new CampaignReviewReceipt { CampaignId = campaign.Id, ObjectiveVersion = campaign.Version, Status = "completed", Phase = "synthesizing",
            Summary = "A discriminating identity-retention trial is needed.", DecisionRationale = "The existing evidence does not settle reference recovery.", OmittedEvidenceIds = [Guid.NewGuid().ToString()], CompletedAt = DateTime.UtcNow };
        var experiment = new CampaignExperimentSpecification { CampaignId = campaign.Id, MilestoneId = milestone.Id, HypothesisId = hypothesis.Id, NodeId = node, ReviewId = review.Id,
            Title = "Identity retention trial", Question = "Do source IDs survive a restart?", Setup = "Create a disposable citation archive with three linked records.",
            Procedure = "Export, restore into a fresh archive, then compare IDs.", Measurements = "Changed IDs and unresolved references.", SuccessCriteria = "Zero changed IDs and zero unresolved references.",
            FailureCriteria = "Any changed ID or unresolved reference fails the trial.", Limitations = "A deterministic local fixture does not establish concurrent durability.", RequiredArtifacts = ["Identifier diff"], SpecificationKey = "identity-fixture" };
        var decision = new CampaignResearchDecision { CampaignId = campaign.Id, MilestoneId = milestone.Id, ReviewId = review.Id, Action = "measure", Rationale = "Resolve this narrow uncertainty before broader implementation.", ExperimentIds = [experiment.Id] };
        db.AddRange(milestone, hypothesis, review, experiment, decision);
        if (fresh is not null)
        {
            var taskId = fresh.Value ? Guid.NewGuid().ToString() : null;
            db.Add(new CampaignReviewLineage { CampaignId = campaign.Id, ReviewId = review.Id, MilestoneId = milestone.Id,
                InvestigationTaskIds = taskId is null ? [] : [taskId], NewInvestigationTaskIds = taskId is null ? [] : [taskId], FreshResearchPerformed = fresh });
        }
        await db.SaveChangesAsync(); return (milestone, hypothesis, experiment, review);
    }
}
