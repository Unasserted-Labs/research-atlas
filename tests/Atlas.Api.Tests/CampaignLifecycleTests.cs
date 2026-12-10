using System.Net;
using System.Net.Http.Json;
using Atlas.Api.Campaigns;
using Atlas.Api.Data;
using Atlas.Api.Research;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Atlas.Api.Tests;

public sealed class CampaignLifecycleTests
{
    [Theory]
    [InlineData("implement")]
    [InlineData("reconsider")]
    public async Task Bounded_implementation_and_reconsideration_are_distinct_next_actions(string action)
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var setup = await host.Setup(client); var fixture = await Seed(host, setup);
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        var campaign = await db.Set<ResearchCampaign>().SingleAsync(c => c.Id == fixture.Campaign);
        var review = new CampaignReviewReceipt { CampaignId = campaign.Id }; db.Add(review);
        var output = ExperimentReview(setup.Root) with { NextDecision = new(action,
            action == "implement" ? "Implement only the bounded durability change and measure it against the specification."
                : "The failure suggests reconsidering the candidate before committing to a broader storage design.", "What does the smallest replay demonstrate?", []) };
        await CampaignLifecycleLedger.ApplyReviewUnderGateAsync(db, campaign, review, output, null, new HashSet<string> { setup.Root }, [], default);
        await db.SaveChangesAsync();
        Assert.Equal(action, (await db.Set<CampaignResearchDecision>().SingleAsync()).Action);
        Assert.Equal("needsExperiment", campaign.Status); Assert.Single(await db.Set<CampaignExperimentSpecification>().ToListAsync());
    }

    [Fact]
    public async Task New_saved_evidence_reopens_a_no_progress_pause_without_erasing_the_objective_or_authorizing_a_new_area()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var setup = await host.Setup(client);
        using var worker = host.Worker(); var fixture = await Seed(host, setup);
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>(); var campaign = await db.Set<ResearchCampaign>().SingleAsync(c => c.Id == fixture.Campaign);
            campaign.Status = "noProgress"; campaign.NoProgressRounds = 3;
            db.Add(new CampaignReviewReceipt { CampaignId = campaign.Id, ObjectiveVersion = 1, Status = "completed", CreatedAt = DateTime.UtcNow.AddMinutes(-10), CompletedAt = DateTime.UtcNow.AddMinutes(-9) });
            db.Findings.Add(new Finding { NodeId = setup.Root, Text = "New durability evidence: a controlled restart exposed a lost acknowledged record." }); await db.SaveChangesAsync();
        }
        host.Lead.Handler = (input, _) =>
        {
            Assert.Contains("lost acknowledged record", input.Context.Text);
            return Task.FromResult(ExperimentReview(setup.Root));
        };
        await worker.StartAsync(default);
        try
        {
            await Success(await client.PostAsJsonAsync($"/api/campaigns/{fixture.Campaign}/control", new CampaignControlRequest("resume", 1)));
            var detail = await Wait(client, fixture.Campaign, "needsExperiment");
            Assert.Equal(1, detail.Campaign.ModelCallsUsed); Assert.Equal(0, detail.Campaign.ResearchCallsUsed); Assert.Equal(0, detail.Campaign.NoProgressRounds);
            Assert.Equal("approved", Assert.Single(detail.Scopes).Status); Assert.Equal(1, detail.Campaign.Version);
        }
        finally { await worker.StopAsync(default); }
    }

    [Fact]
    public async Task A_new_milestone_preserves_objective_and_approved_areas_and_can_commission_a_fresh_discriminating_question()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var setup = await host.Setup(client);
        using var worker = host.Worker(); var fixture = await Seed(host, setup);
        host.Lead.Handler = (input, _) =>
        {
            Assert.Equal("Choose a durable evidence storage architecture.", input.Campaign.Objective);
            Assert.Equal("Concurrent writers", input.Lifecycle.Milestones.Single(m => m.Id == input.Lifecycle.CurrentMilestoneId).Title);
            if (!input.Tasks.Any(t => t.Question == "Which concurrency failure requires a discriminating stress test?" && t.Status == "completed"))
                return Task.FromResult(new CampaignReview("continue", "Single-writer evidence does not settle concurrent durability.", "", "", [], [], [],
                    [new(fixture.Area, "Which concurrency failure requires a discriminating stress test?")])
                { NextDecision = new("investigate", "The milestone introduces write contention, which the saved single-writer test did not investigate.", "Which concurrency invariant is missing?", []) });
            return Task.FromResult(ExperimentReview(setup.Root) with
            { IncludedTaskIds = input.Tasks.Where(t => t.Status == "completed").Select(t => t.Id).ToArray() });
        };
        host.Engine.ResearchHandler = (_, _) => Task.FromResult(new ResearchOutput("Concurrent operations need linearizable ownership of record IDs.",
            [new("Concurrency reference", "https://example.org/concurrency", "A generic primary reference fixture.")],
            [new("Concurrent ownership must be tested under conflicting updates.", [0], "medium")], []));
        await worker.StartAsync(default);
        try
        {
            var changed = await Success(await client.PostAsJsonAsync($"/api/campaigns/{fixture.Campaign}/milestones",
                new SetCampaignMilestoneRequest(1, "Concurrent writers", "Can concurrent writers preserve record identity?", "No lost or duplicate records under controlled contention.")));
            Assert.Equal(fixture.Area, Assert.Single(changed.Scopes).Id); Assert.Equal("approved", changed.Scopes[0].Status);
            var completed = await Wait(client, fixture.Campaign, "needsExperiment");
            Assert.Equal(1, completed.Campaign.ResearchCallsUsed); Assert.Equal(1, completed.Campaign.Version);
            Assert.Equal("Choose a durable evidence storage architecture.", completed.Campaign.Objective);
            var lifecycle = completed.Lifecycle!; Assert.Single(lifecycle.Experiments); Assert.Single(lifecycle.Hypotheses);
            Assert.NotNull(lifecycle.Experiments[0].HypothesisId); Assert.NotEmpty(lifecycle.Experiments[0].FailureCriteria);
            Assert.Contains(lifecycle.Decisions, d => d.Action == "investigate"); Assert.Equal("experiment", lifecycle.NextAction!.Action);
            var brief = completed.Reviews.OrderByDescending(r => r.CreatedAt).First();
            Assert.True(brief.FreshResearchPerformed); Assert.Single(brief.NewInvestigationTaskIds);
            Assert.Contains(brief.NewInvestigationTaskIds[0], brief.InvestigationTaskIds);
        }
        finally { await worker.StopAsync(default); }
    }

    [Fact]
    public async Task Reusing_saved_knowledge_is_an_explicit_decision_without_a_forced_investigator_quota()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var setup = await host.Setup(client);
        using var worker = host.Worker(); var fixture = await Seed(host, setup);
        host.Engine.ResearchHandler = (_, _) => throw new InvalidOperationException("No new investigator was needed.");
        host.Lead.Handler = (_, _) => Task.FromResult(new CampaignReview("concluded", "The existing invariants answer this narrower question.",
            "Keep immutable source IDs and validate references before import.", "", [], [], [], [])
        { NextDecision = new("reuse", "This milestone asks the same identity invariant under unchanged conditions. Existing evidence is sufficient.", "", []) });
        await worker.StartAsync(default);
        try
        {
            await Success(await client.PostAsJsonAsync($"/api/campaigns/{fixture.Campaign}/milestones",
                new SetCampaignMilestoneRequest(1, "Identity review", "Which identity invariant must the importer preserve?", "Name the invariant and its validation check.")));
            var detail = await Wait(client, fixture.Campaign, "concluded");
            Assert.Equal(0, detail.Campaign.ResearchCallsUsed); Assert.Equal("reuse", detail.Lifecycle!.NextAction!.Action);
            Assert.False(Assert.Single(detail.Reviews).FreshResearchPerformed); Assert.Equal("approved", Assert.Single(detail.Scopes).Status);
        }
        finally { await worker.StopAsync(default); }
    }

    [Fact]
    public async Task Changing_milestone_while_a_review_runs_discards_its_stale_action_and_reassesses_the_current_question()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var setup = await host.Setup(client);
        using var worker = host.Worker(); var fixture = await Seed(host, setup);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var calls = 0;
        host.Lead.Handler = async (input, token) =>
        {
            if (Interlocked.Increment(ref calls) == 1) { entered.TrySetResult(); await release.Task.WaitAsync(token); }
            return new CampaignReview("concluded", "Assessed the supplied milestone.",
                input.Lifecycle.Milestones.Single(m => m.Id == input.Lifecycle.CurrentMilestoneId).Title, "", [], [], [], [])
            { NextDecision = new("reuse", "The current question can be answered from saved evidence.", "", []) };
        };
        await worker.StartAsync(default);
        try
        {
            await Success(await client.PostAsJsonAsync($"/api/campaigns/{fixture.Campaign}/milestones", new SetCampaignMilestoneRequest(1, "First milestone", "First question?", "First criterion.")));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Success(await client.PostAsJsonAsync($"/api/campaigns/{fixture.Campaign}/milestones", new SetCampaignMilestoneRequest(1, "Current milestone", "Current question?", "Current criterion.")));
            release.TrySetResult(); var detail = await Wait(client, fixture.Campaign, "concluded");
            Assert.Equal(2, calls); Assert.Equal("Current milestone", detail.Campaign.Conclusion);
            Assert.Contains(detail.Reviews, r => r.Status == "superseded"); Assert.Single(detail.Lifecycle!.Decisions);
            Assert.Equal("Choose a durable evidence storage architecture.", detail.Campaign.Objective); Assert.Equal("approved", Assert.Single(detail.Scopes).Status);
        }
        finally { release.TrySetResult(); await worker.StopAsync(default); }
    }

    [Fact]
    public async Task A_reported_experiment_requires_an_explicit_reason_to_repeat_and_retains_result_provenance()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var setup = await host.Setup(client); var fixture = await Seed(host, setup);
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        var campaign = await db.Set<ResearchCampaign>().SingleAsync(c => c.Id == fixture.Campaign);
        var firstReview = new CampaignReviewReceipt { CampaignId = campaign.Id, Status = "completed" }; db.Add(firstReview);
        var proposed = ExperimentReview(setup.Root);
        await CampaignLifecycleLedger.ApplyReviewUnderGateAsync(db, campaign, firstReview, proposed, null, new HashSet<string> { setup.Root }, [], default);
        await db.SaveChangesAsync();
        var experiment = await db.Set<CampaignExperimentSpecification>().SingleAsync();
        var receipt = new CampaignEvidenceReceipt { CampaignId = campaign.Id, RequestId = "measurement-a", NodeId = setup.Root, Title = "Controlled durability result" };
        db.Add(receipt);
        var result = await CampaignLifecycleLedger.BindResultUnderGateAsync(db, campaign.Id, receipt.Id, experiment.Id, null,
            "failed", "A controlled restart lost an acknowledged record.", "revision-a", "Only one platform was measured.", ["https://example.org/measurements"], default);
        Assert.NotNull(result); Assert.Equal("awaitingResult", experiment.Status); Assert.Equal("received", receipt.Status);
        var finding = new Finding { NodeId = setup.Root, Kind = "experiment", Text = "Externally reported failure; not independently verified." }; db.Add(finding);
        await CampaignEvidenceLedger.RecordAcceptedUnderGateAsync(db, campaign.Id, receipt.RequestId, finding.Id, default);
        await db.SaveChangesAsync(); Assert.Equal("reported", experiment.Status); Assert.Equal("accepted", receipt.Status);
        var laterReview = new CampaignReviewReceipt { CampaignId = campaign.Id, Status = "completed" }; db.Add(laterReview);
        var error = await Assert.ThrowsAsync<AtlasProblem>(() => CampaignLifecycleLedger.ApplyReviewUnderGateAsync(db, campaign, laterReview,
            proposed, null, new HashSet<string> { setup.Root }, [], default));
        Assert.Contains("repeat", error.Message, StringComparison.OrdinalIgnoreCase);
        var repeated = proposed with { Experiments = [proposed.Experiments[0] with { PriorExperimentId = experiment.Id,
            RepeatReason = "Run the same controlled fixture on a second storage implementation to isolate the platform-specific failure." }] };
        await CampaignLifecycleLedger.ApplyReviewUnderGateAsync(db, campaign, laterReview, repeated, null, new HashSet<string> { setup.Root }, [], default);
        await db.SaveChangesAsync();
        Assert.Equal(2, await db.Set<CampaignExperimentSpecification>().CountAsync()); Assert.Equal(1, await db.Set<CampaignExperimentResult>().CountAsync());
        Assert.Equal(experiment.Id, (await db.Set<CampaignExperimentSpecification>().SingleAsync(e => e.Id != experiment.Id)).PriorExperimentId);
        Assert.Equal("low", finding.Confidence);
    }

    [Fact]
    public async Task Model_evaluation_links_a_result_to_a_revisable_hypothesis_without_asserting_independent_verification()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var setup = await host.Setup(client); var fixture = await Seed(host, setup);
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        var campaign = await db.Set<ResearchCampaign>().SingleAsync(c => c.Id == fixture.Campaign);
        var report = new CampaignEvidenceReceipt { CampaignId = campaign.Id, RequestId = "external-result", NodeId = setup.Root,
            AcceptedAt = DateTime.UtcNow, EvaluatedAt = DateTime.UtcNow, Status = "evaluated" }; db.Add(report);
        var review = new CampaignReviewReceipt { CampaignId = campaign.Id, EvaluatedEvidenceIds = [report.Id] }; db.Add(review);
        var output = new CampaignReview("concluded", "The proposed durability claim did not survive the controlled test.", "Retain the failed approach and its limitations.", "", [], [], [], [])
        {
            NextDecision = new("conclude", "The external failure rejects this narrowly scoped implementation claim; it is not an independent replication.", "", [report.Id]),
            Hypotheses = [new(null, "Acknowledged writes survive restart", "The proposed format preserves every acknowledged record.", "contradicted", [report.Id], "External report from one platform; independent replay remains outstanding.")]
        };
        await db.SaveChangesAsync();
        await CampaignLifecycleLedger.ApplyReviewUnderGateAsync(db, campaign, review, output, null, new HashSet<string> { setup.Root }, [], default); await db.SaveChangesAsync();
        var hypothesis = await db.Set<CampaignHypothesis>().SingleAsync(); Assert.Equal("contradicted", hypothesis.Status); Assert.Equal([report.Id], hypothesis.EvidenceReceiptIds);
        Assert.Contains("independent replay", hypothesis.Limitations);
        await Assert.ThrowsAsync<AtlasProblem>(() => CampaignLifecycleLedger.ApplyReviewUnderGateAsync(db, campaign, review,
            output with { Hypotheses = [output.Hypotheses[0] with { Id = hypothesis.Id, Status = "independentlyVerified" }] }, null,
            new HashSet<string> { setup.Root }, [], default));
    }

    [Fact]
    public async Task Historical_reviews_have_unknown_investigation_provenance_and_cross_campaign_results_are_rejected()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var setup = await host.Setup(client); var fixture = await Seed(host, setup);
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        db.Add(new CampaignReviewReceipt { CampaignId = fixture.Campaign, Status = "completed" });
        var other = new ResearchCampaign { WorkspaceId = setup.Workspace, ScopeNodeId = setup.Root, ConversationId = setup.Conversation }; db.Add(other);
        var experiment = new CampaignExperimentSpecification { CampaignId = other.Id, NodeId = setup.Root }; db.Add(experiment); await db.SaveChangesAsync();
        var detail = (await client.GetFromJsonAsync<CampaignDetail>($"/api/campaigns/{fixture.Campaign}"))!;
        Assert.Null(Assert.Single(detail.Reviews).FreshResearchPerformed);
        var error = await Assert.ThrowsAsync<AtlasProblem>(() => CampaignLifecycleLedger.BindResultUnderGateAsync(db, fixture.Campaign,
            "missing-receipt", experiment.Id, null, "passed", "Claimed result", null, null, null, default));
        Assert.Equal(404, error.Status); Assert.Empty(await db.Set<CampaignExperimentResult>().ToListAsync());
    }

    private static CampaignReview ExperimentReview(string nodeId) => new("needsExperiment", "A controlled prototype can settle the remaining durability uncertainty.", "",
        "Record the fixture and revision, compare acknowledged writes after restart, and reject any unexplained loss or duplication.", [], [], [], [])
    {
        NextDecision = new("experiment", "Reading does not establish the implementation's failure behavior; a controlled replay is discriminating.", "Can acknowledged records survive restart?", []),
        Hypotheses = [new(null, "Record durability", "Every acknowledged write survives a controlled restart exactly once.", "proposed", [], "Untested implementation hypothesis.")],
        Experiments = [new(nodeId, null, "Controlled durability replay", "Can acknowledged records survive restart?", "Use a fixed generated input and a new store.",
            "Write and acknowledge records, stop at a controlled boundary, restart, and compare record IDs.", "Lost records, duplicate records, and restore latency.",
            "No acknowledged record is lost or duplicated.", "Any missing or duplicated acknowledged record fails the candidate.", "One platform and one controlled failure boundary.",
            ["Code revision", "Input fixture", "Raw record comparison"], null, null)]
    };
    private static async Task<(string Campaign, string Area)> Seed(CampaignHost host, (string Workspace, string Root, string Conversation) setup)
    {
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        var campaign = new ResearchCampaign { WorkspaceId = setup.Workspace, ScopeNodeId = setup.Root, ConversationId = setup.Conversation,
            Objective = "Choose a durable evidence storage architecture.", Provider = host.Engine.Info.Mode, Model = host.Engine.Info.Model, Status = "needsExperiment", Phase = "synthesizing" };
        var area = new CampaignScope { CampaignId = campaign.Id, ObjectiveVersion = 1, NodeId = setup.Root, Title = "Evidence durability",
            Question = "How should storage preserve research records?", Boundaries = "Storage identity and consistency, including concurrent operations.", Status = "approved", MaxTasks = 8 };
        db.Add(campaign); db.Add(area); await db.SaveChangesAsync(); return (campaign.Id, area.Id);
    }
    private static async Task<CampaignDetail> Success(HttpResponseMessage response)
    { Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync()); return (await response.Content.ReadFromJsonAsync<CampaignDetail>())!; }
    private static async Task<CampaignDetail> Wait(HttpClient client, string id, params string[] statuses)
    {
        for (var attempt = 0; attempt < 300; attempt++)
        {
            var detail = (await client.GetFromJsonAsync<CampaignDetail>($"/api/campaigns/{id}"))!;
            if (statuses.Contains(detail.Campaign.Status)) return detail;
            if (detail.Campaign.Status == "failed") throw new InvalidOperationException(detail.Campaign.Error);
            await Task.Delay(25);
        }
        throw new TimeoutException("Campaign did not reach the expected lifecycle state.");
    }
}
