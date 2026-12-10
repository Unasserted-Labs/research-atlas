using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Atlas.Api.Campaigns;
using Atlas.Api.Data;
using Atlas.Api.Research;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Atlas.Api.Tests;

public sealed class CampaignLifecycleBackupTests
{
    private static readonly string[] LifecycleArrays = ["campaignMilestones", "campaignHypotheses", "campaignExperiments",
        "campaignExperimentResults", "campaignResearchDecisions", "campaignReviewLineage"];

    [Fact]
    public async Task Lifecycle_round_trip_preserves_result_repeat_and_lineage_links_and_retains_duplicate_protection_without_running_work()
    {
        using var host = new CampaignHost(); using var owner = host.CreateClient(); var setup = await host.Setup(owner);
        var original = await Seed(host, owner, setup, "primary");
        var backup = (await owner.GetFromJsonAsync<JsonObject>("/api/export"))!;
        Assert.Equal(10, backup["formatVersion"]!.GetValue<int>());
        foreach (var name in LifecycleArrays) Assert.NotEmpty(backup[name]!.AsArray());
        await Good<JsonElement>(await owner.PostAsJsonAsync("/api/workspaces/restore/validate", new { backup }));
        var restored = await Good<JsonElement>(await owner.PostAsJsonAsync("/api/workspaces/restore", new { backup }));
        var workspace = restored.GetProperty("workspace").GetProperty("id").GetString()!;
        using var copy = host.CreateClient(); copy.DefaultRequestHeaders.Add("X-Atlas-Workspace", workspace);
        var exported = (await copy.GetFromJsonAsync<JsonObject>("/api/export"))!;
        await Good<JsonElement>(await copy.PostAsJsonAsync("/api/workspaces/restore/validate", new { backup = exported }));
        var campaignId = exported["campaigns"]![0]!["id"]!.GetValue<string>(); Assert.NotEqual(original.Campaign, campaignId);
        var detail = (await copy.GetFromJsonAsync<CampaignDetail>($"/api/campaigns/{campaignId}"))!;
        Assert.Equal("paused", detail.Campaign.Status); Assert.Null(detail.Campaign.LeaseId); Assert.Equal(4, detail.Campaign.ModelCallsUsed);
        Assert.Equal("explicit", detail.Policy!.Source); Assert.Equal(20, detail.Policy.MaxModelCalls);
        Assert.Equal("Choose a durable evidence storage architecture.", detail.Campaign.Objective);
        var lifecycle = detail.Lifecycle!; Assert.Single(lifecycle.Milestones); Assert.Single(lifecycle.Hypotheses);
        var first = lifecycle.Experiments.Single(e => e.PriorExperimentId is null); var repeat = lifecycle.Experiments.Single(e => e.PriorExperimentId is not null);
        Assert.NotEqual(original.Experiment, first.Id); Assert.NotEqual(original.Key, first.SpecificationKey);
        Assert.Equal(first.Id, repeat.PriorExperimentId); Assert.Equal(lifecycle.Milestones[0].Id, first.MilestoneId);
        Assert.Equal(lifecycle.Hypotheses[0].Id, first.HypothesisId); Assert.Equal("evaluated", first.Status);
        Assert.Equal("awaitingResult", repeat.Status); Assert.Contains("second platform", repeat.RepeatReason);
        var result = Assert.Single(lifecycle.Results); Assert.Equal(first.Id, result.ExperimentId);
        var receipt = Assert.Single(detail.EvidenceReceipts); Assert.Equal(receipt.Id, result.ReceiptId);
        Assert.Equal("failed", result.ClaimedOutcome); Assert.Contains("not independently verified", result.ObservedOutcome);
        Assert.Equal("primary-external-request", receipt.RequestId); Assert.Equal("applied", receipt.Status);
        Assert.Equal("contradicted", lifecycle.Hypotheses[0].Status); Assert.Equal([receipt.Id], lifecycle.Hypotheses[0].EvidenceReceiptIds);
        Assert.Contains(lifecycle.Decisions, d => d.ExperimentIds.Contains(repeat.Id) && d.EvidenceReceiptIds.Contains(receipt.Id));
        Assert.Single(detail.Reviews, r => r.FreshResearchPerformed == true); Assert.Single(detail.Reviews, r => r.FreshResearchPerformed == false);
        Assert.Single(detail.Reviews, r => r.FreshResearchPerformed is null && r.Status == "interrupted");
        var fresh = detail.Reviews.Single(r => r.FreshResearchPerformed == true);
        Assert.Equal(Assert.Single(detail.Tasks).Id, Assert.Single(fresh.NewInvestigationTaskIds));
        Assert.Contains(detail.Accounting!.RecentInvocations, i => i.Outcome == "interrupted");
        Assert.Equal(0, host.Lead.Calls);

        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        var campaign = await db.Set<ResearchCampaign>().SingleAsync(c => c.Id == campaignId);
        var newReview = new CampaignReviewReceipt { CampaignId = campaignId, ObjectiveVersion = 1 };
        var duplicate = new CampaignReview("needsExperiment", "A duplicated old experiment", "", "Repeat the unchanged old specification.", [], [], [], [])
        { Experiments = [Proposal(first)], NextDecision = new("experiment", "This repeats an already reported experiment without a new reason.", "", []) };
        var error = await Assert.ThrowsAsync<AtlasProblem>(() => CampaignLifecycleLedger.ApplyReviewUnderGateAsync(db, campaign, newReview, duplicate,
            lifecycle.CurrentMilestoneId, new HashSet<string> { first.NodeId }, detail.Tasks, default));
        Assert.Contains("already", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, await db.Set<CampaignExperimentSpecification>().CountAsync(e => e.CampaignId == campaignId));
        Assert.Equal(4, await db.Set<CampaignInvocation>().CountAsync(i => i.CampaignId == campaignId));
    }

    [Theory]
    [InlineData("experimentNodeType")]
    [InlineData("foreignHypothesisMilestone")]
    [InlineData("foreignResultExperiment")]
    [InlineData("foreignDecisionEvidence")]
    [InlineData("foreignLineageTask")]
    [InlineData("futureMilestoneVersion")]
    [InlineData("repeatCycle")]
    [InlineData("forgedSpecificationKey")]
    [InlineData("fabricatedFreshResearch")]
    [InlineData("missingInvestigatorObservation")]
    [InlineData("verifiedHypothesis")]
    public async Task Typed_lifecycle_corruption_is_rejected_before_any_restore_write(string corruption)
    {
        using var host = new CampaignHost(); using var owner = host.CreateClient(); var setup = await host.Setup(owner);
        var original = await Seed(host, owner, setup, "primary"); var foreign = await Seed(host, owner, setup, "foreign");
        var backup = (await owner.GetFromJsonAsync<JsonObject>("/api/export"))!;
        JsonNode Owned(string array, string campaign) => backup[array]!.AsArray().First(n => n!["campaignId"]!.GetValue<string>() == campaign)!;
        switch (corruption)
        {
            case "experimentNodeType": Owned("campaignExperiments", original.Campaign)["nodeId"] = setup.Conversation; break;
            case "foreignHypothesisMilestone": Owned("campaignHypotheses", original.Campaign)["milestoneId"] = Owned("campaignMilestones", foreign.Campaign)["id"]!.GetValue<string>(); break;
            case "foreignResultExperiment": Owned("campaignExperimentResults", original.Campaign)["experimentId"] = foreign.Experiment; break;
            case "foreignDecisionEvidence":
                backup["campaignResearchDecisions"]!.AsArray().First(n => n!["campaignId"]!.GetValue<string>() == original.Campaign && n["evidenceReceiptIds"]!.AsArray().Count > 0)!["evidenceReceiptIds"]![0] =
                    Owned("campaignEvidenceReceipts", foreign.Campaign)["id"]!.GetValue<string>(); break;
            case "foreignLineageTask":
                var lineage = backup["campaignReviewLineage"]!.AsArray().First(n => n!["campaignId"]!.GetValue<string>() == original.Campaign && n["freshResearchPerformed"]?.GetValue<bool>() == true)!;
                lineage["investigationTaskIds"]![0] = Owned("campaignTasks", foreign.Campaign)["id"]!.GetValue<string>();
                lineage["newInvestigationTaskIds"]![0] = Owned("campaignTasks", foreign.Campaign)["id"]!.GetValue<string>(); break;
            case "futureMilestoneVersion": Owned("campaignMilestones", original.Campaign)["objectiveVersion"] = 2; break;
            case "repeatCycle":
                var repeat = backup["campaignExperiments"]!.AsArray().First(n => n!["campaignId"]!.GetValue<string>() == original.Campaign && n["priorExperimentId"] is not null)!;
                repeat["priorExperimentId"] = repeat["id"]!.GetValue<string>(); break;
            case "forgedSpecificationKey": Owned("campaignExperiments", original.Campaign)["specificationKey"] = "not-a-valid-fingerprint"; break;
            case "fabricatedFreshResearch":
                var alleged = backup["campaignReviewLineage"]!.AsArray().First(n => n!["campaignId"]!.GetValue<string>() == original.Campaign && n["freshResearchPerformed"]?.GetValue<bool>() == true)!;
                alleged["newInvestigationTaskIds"] = new JsonArray(); break;
            case "missingInvestigatorObservation":
                var invocation = backup["campaignInvocations"]!.AsArray().First(n => n!["campaignId"]!.GetValue<string>() == original.Campaign && n["purpose"]!.GetValue<string>() == "investigation")!;
                invocation["purpose"] = "evidenceLookup"; break;
            case "verifiedHypothesis": Owned("campaignHypotheses", original.Campaign)["status"] = "independentlyVerified"; break;
        }
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsJsonAsync("/api/workspaces/restore/validate", new { backup })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsJsonAsync("/api/workspaces/restore", new { backup })).StatusCode);
        using var scope = host.Services.CreateScope(); Assert.Single(await scope.ServiceProvider.GetRequiredService<AtlasDb>().Workspaces.ToListAsync());
    }

    [Theory]
    [InlineData("campaignMilestones")]
    [InlineData("campaignHypotheses")]
    [InlineData("campaignExperiments")]
    [InlineData("campaignExperimentResults")]
    [InlineData("campaignResearchDecisions")]
    [InlineData("campaignReviewLineage")]
    public async Task Version_ten_requires_each_lifecycle_array(string missing)
    {
        using var host = new CampaignHost(); using var owner = host.CreateClient(); await host.Setup(owner);
        var backup = (await owner.GetFromJsonAsync<JsonObject>("/api/export"))!; backup.Remove(missing);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsJsonAsync("/api/workspaces/restore", new { backup })).StatusCode);
    }

    [Fact]
    public async Task Version_nine_restores_without_lifecycle_data_and_does_not_trust_projected_review_claims()
    {
        using var host = new CampaignHost(); using var owner = host.CreateClient(); var setup = await host.Setup(owner); await Seed(host, owner, setup, "legacy");
        var backup = (await owner.GetFromJsonAsync<JsonObject>("/api/export"))!; backup["formatVersion"] = 9;
        foreach (var field in LifecycleArrays) backup.Remove(field);
        foreach (var review in backup["campaignReviews"]!.AsArray())
        {
            review!["freshResearchPerformed"] = true; review["investigationTaskIds"] = new JsonArray("fabricated-projected-task");
            review["newInvestigationTaskIds"] = new JsonArray("fabricated-projected-task"); review["milestoneId"] = "fabricated-projected-milestone";
        }
        var restored = await Good<JsonElement>(await owner.PostAsJsonAsync("/api/workspaces/restore", new { backup }));
        using var copy = host.CreateClient(); copy.DefaultRequestHeaders.Add("X-Atlas-Workspace", restored.GetProperty("workspace").GetProperty("id").GetString());
        var campaigns = (await copy.GetFromJsonAsync<ResearchCampaign[]>("/api/campaigns"))!;
        var detail = (await copy.GetFromJsonAsync<CampaignDetail>($"/api/campaigns/{campaigns[0].Id}"))!;
        Assert.Empty(detail.Lifecycle!.Milestones); Assert.Empty(detail.Lifecycle.Experiments); Assert.Empty(detail.Lifecycle.Results);
        Assert.All(detail.Reviews, r => { Assert.Null(r.FreshResearchPerformed); Assert.Empty(r.InvestigationTaskIds); Assert.Null(r.MilestoneId); });
        Assert.NotEmpty(detail.EvidenceReceipts); Assert.Equal("paused", detail.Campaign.Status);
    }

    [Fact]
    public async Task A_first_review_of_uninstrumented_legacy_tasks_keeps_fresh_research_unknown()
    {
        using var host = new CampaignHost(); using var owner = host.CreateClient(); var setup = await host.Setup(owner);
        var original = await Seed(host, owner, setup, "historical");
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        var campaign = await db.Set<ResearchCampaign>().SingleAsync(c => c.Id == original.Campaign);
        db.RemoveRange(await db.Set<CampaignReviewLineage>().Where(l => l.CampaignId == campaign.Id).ToListAsync());
        // Simulate a pre-observability archive with task results but no dispatch ledger or review receipts.
        db.RemoveRange(await db.Set<CampaignResearchDecision>().Where(d => d.CampaignId == campaign.Id).ToListAsync());
        db.RemoveRange(await db.Set<CampaignInvocation>().Where(i => i.CampaignId == campaign.Id).ToListAsync());
        db.RemoveRange(await db.Set<CampaignReviewReceipt>().Where(r => r.CampaignId == campaign.Id).ToListAsync()); await db.SaveChangesAsync();
        var tasks = await db.Set<CampaignTask>().Where(t => t.CampaignId == campaign.Id).ToListAsync();
        var review = new CampaignReviewReceipt { CampaignId = campaign.Id, ObjectiveVersion = 1, Status = "completed" };
        var output = new CampaignReview("concluded", "A review of saved historical findings.", "Historical results remain available.", "", [], [], [], [])
        { IncludedTaskIds = tasks.Select(t => t.Id).ToArray(), TaskLineageRecorded = true };
        await CampaignLifecycleLedger.RecordLineageUnderGateAsync(db, campaign, review, output, null, tasks, default); db.Add(review); await db.SaveChangesAsync();
        var lineage = await db.Set<CampaignReviewLineage>().SingleAsync(l => l.ReviewId == review.Id);
        Assert.Null(lineage.FreshResearchPerformed); Assert.Empty(lineage.NewInvestigationTaskIds); Assert.Equal(tasks[0].Id, Assert.Single(lineage.InvestigationTaskIds));
    }

    private static ProposedCampaignExperiment Proposal(CampaignExperimentSpecification source) => new(source.NodeId, source.HypothesisId,
        source.Title, source.Question, source.Setup, source.Procedure, source.Measurements, source.SuccessCriteria, source.FailureCriteria,
        source.Limitations, source.RequiredArtifacts, null, null);

    private static async Task<(string Campaign, string Experiment, string Key)> Seed(CampaignHost host, HttpClient owner,
        (string Workspace, string Root, string Conversation) setup, string instance)
    {
        var created = await Good<CampaignDetail>(await owner.PostAsJsonAsync("/api/campaigns", new CreateCampaignRequest(setup.Conversation, setup.Root,
            "Choose a durable evidence storage architecture.", new(20, 8, 10, 60))));
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        var campaign = await db.Set<ResearchCampaign>().SingleAsync(c => c.Id == created.Campaign.Id); var started = DateTime.UtcNow.AddMinutes(-10);
        var milestone = new CampaignMilestone { CampaignId = campaign.Id, ObjectiveVersion = 1, Title = "Controlled durability",
            Question = "Which implementation survives a controlled restart?", SuccessCriteria = "No acknowledged records are lost.", CreatedAt = started };
        var area = new CampaignScope { CampaignId = campaign.Id, ObjectiveVersion = 1, NodeId = setup.Root, Title = "Record identity", Description = "Compare record durability.",
            Question = "Which durability invariant matters?", ExpectedOutcome = "A discriminating experiment.", Boundaries = "Only persistence and record identity.",
            TaskQuestions = ["Which invariant controls restart identity?"], Status = "approved", MaxTasks = 5, TasksStarted = 1 };
        var source = new Source { NodeId = setup.Root, Title = "Generic record reference", Url = "https://example.org/records", Excerpt = "Controlled fixture reference." };
        var finding = new Finding { NodeId = setup.Root, Text = "Acknowledged records must retain their identity.", SourceIds = [source.Id], Confidence = "medium" };
        var task = new CampaignTask { CampaignId = campaign.Id, ScopeId = area.Id, ObjectiveVersion = 1, NodeId = setup.Root, Title = area.Title,
            Question = area.TaskQuestions[0], Status = "completed", Summary = "Preserve record identity through restarts.", FindingIds = [finding.Id], SourceIds = [source.Id],
            CreatedAt = started, StartedAt = started, CompletedAt = started.AddSeconds(10) };
        task.QuestionKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(task.Question.ToLowerInvariant()))).ToLowerInvariant();
        db.AddRange(milestone, area, source, finding, task); campaign.TasksCompleted = 1; campaign.ModelCallsUsed = 4; campaign.ResearchCallsUsed = 1;
        var investigator = new CampaignInvocation { CampaignId = campaign.Id, ObjectiveVersion = 1, TaskId = task.Id, Operation = "investigation", Purpose = "investigation",
            ResearchEnabled = true, Outcome = "completed", InputTokens = 40, OutputTokens = 15, ObservedSearchCalls = 1, CreatedAt = started, StartedAt = started, CompletedAt = task.CompletedAt };
        investigator.OperationId = investigator.Id; db.Add(investigator); await db.SaveChangesAsync();
        var firstReview = new CampaignReviewReceipt { CampaignId = campaign.Id, ObjectiveVersion = 1, Phase = "synthesis", Status = "completed",
            Summary = "A controlled restart will distinguish the implementation claim.", CreatedAt = started.AddMinutes(1), CompletedAt = started.AddMinutes(1).AddSeconds(10) };
        var proposal = new ProposedCampaignExperiment(setup.Root, null, "Controlled restart", "Do acknowledged records survive restart?",
            "Use a disposable store and a fixed generated input.", "Write, acknowledge, interrupt, restart, and compare record identities.", "Missing records, duplicate records, restore latency.",
            "No acknowledged record is lost or duplicated.", "Any missing or duplicated acknowledged record rejects this implementation.", "One controlled fixture and one platform.",
            ["Code revision", "Input fixture", "Raw record comparison"], null, null);
        var firstOutput = new CampaignReview("needsExperiment", firstReview.Summary, "", "Run the controlled restart and preserve its measurements.", [], [], [], [])
        { NextDecision = new("experiment", "A controlled implementation test can settle the durability uncertainty.", proposal.Question, []),
            Hypotheses = [new(null, "Durable record identities", "Acknowledged records survive a controlled restart exactly once.", "proposed", [], "Untested implementation claim.")],
            Experiments = [proposal], IncludedTaskIds = [task.Id], TaskLineageRecorded = true };
        db.Add(firstReview);
        await CampaignLifecycleLedger.RecordLineageUnderGateAsync(db, campaign, firstReview, firstOutput, milestone.Id, [task], default);
        await CampaignLifecycleLedger.ApplyReviewUnderGateAsync(db, campaign, firstReview, firstOutput, milestone.Id, new HashSet<string> { setup.Root }, [task], default);
        db.Add(new CampaignInvocation { CampaignId = campaign.Id, ObjectiveVersion = 1, OperationId = firstReview.Id, ReviewId = firstReview.Id,
            Operation = "synthesis", Purpose = "synthesis", Outcome = "completed", InputTokens = 50, OutputTokens = 20, ObservedSearchCalls = 0,
            CreatedAt = firstReview.CreatedAt, CompletedAt = firstReview.CompletedAt }); await db.SaveChangesAsync();
        var first = await db.Set<CampaignExperimentSpecification>().SingleAsync(e => e.CampaignId == campaign.Id);
        var hypothesis = await db.Set<CampaignHypothesis>().SingleAsync(h => h.CampaignId == campaign.Id);
        var reportFinding = new Finding { NodeId = setup.Root, Kind = "experiment", Confidence = "low", Text = "Externally reported: one acknowledged record was lost. This result is not independently verified." };
        var receipt = new CampaignEvidenceReceipt { CampaignId = campaign.Id, RequestId = instance + "-external-request", NodeId = setup.Root,
            Title = "Controlled restart result", ReceivedAt = started.AddMinutes(2) };
        db.AddRange(reportFinding, receipt); await db.SaveChangesAsync();
        await CampaignLifecycleLedger.BindResultUnderGateAsync(db, campaign.Id, receipt.Id, first.Id, milestone.Id, "failed", reportFinding.Text,
            "fixture-revision", "Single platform; independent replay is still needed.", ["https://example.org/artifact"], default);
        await CampaignEvidenceLedger.RecordAcceptedUnderGateAsync(db, campaign.Id, receipt.RequestId, reportFinding.Id, default); receipt.AcceptedAt = started.AddMinutes(2); await db.SaveChangesAsync();
        var secondReview = new CampaignReviewReceipt { CampaignId = campaign.Id, ObjectiveVersion = 1, Phase = "synthesis", Status = "running", CreatedAt = started.AddMinutes(3) };
        var secondOutput = new CampaignReview("needsExperiment", "The observed failure contradicts the claim on the tested platform.", "", "Repeat on a second platform to isolate platform dependence.", [], [], [], [])
        {
            NextDecision = new("reconsider", "The failed implementation claim needs a controlled comparison on a second platform.", proposal.Question, [receipt.Id]),
            EvidenceAssessments = [new(receipt.Id, "applied", "The external failure contradicts the claim, with single-platform limitations retained.")],
            Hypotheses = [new(hypothesis.Id, hypothesis.Title, hypothesis.Statement, "contradicted", [receipt.Id], "Single externally reported trial; not independent verification.")],
            Experiments = [proposal with { HypothesisId = hypothesis.Id, Setup = "Use an independent second platform with the same generated input.",
                PriorExperimentId = first.Id, RepeatReason = "Use a second platform to discriminate an implementation defect from platform-specific behavior." }],
            IncludedTaskIds = [task.Id], TaskLineageRecorded = true
        };
        db.Add(secondReview);
        await CampaignEvidenceLedger.CompleteReviewUnderGateAsync(db, campaign, secondReview, secondOutput,
            new([new(receipt.Id, receipt.RequestId, reportFinding.Id, receipt.Title, reportFinding.Text, true, receipt.AcceptedAt.Value)], []), new HashSet<string>(), default);
        await CampaignLifecycleLedger.RecordLineageUnderGateAsync(db, campaign, secondReview, secondOutput, milestone.Id, [task], default);
        await CampaignLifecycleLedger.ApplyReviewUnderGateAsync(db, campaign, secondReview, secondOutput, milestone.Id, new HashSet<string> { setup.Root }, [task], default);
        db.Add(new CampaignInvocation { CampaignId = campaign.Id, ObjectiveVersion = 1, OperationId = secondReview.Id, ReviewId = secondReview.Id,
            Operation = "synthesis", Purpose = "experimentEvaluation", Outcome = "completed", InputTokens = 60, OutputTokens = 20, ObservedSearchCalls = 0,
            CreatedAt = secondReview.CreatedAt, CompletedAt = secondReview.CompletedAt });
        var pending = new CampaignReviewReceipt { CampaignId = campaign.Id, ObjectiveVersion = 1, Phase = "synthesis", Status = "running" }; db.Add(pending);
        db.Add(new CampaignInvocation { CampaignId = campaign.Id, ObjectiveVersion = 1, OperationId = pending.Id, ReviewId = pending.Id,
            Operation = "synthesis", Purpose = "synthesis", Outcome = "running" });
        campaign.Status = "running"; campaign.Phase = "synthesizing"; campaign.LeaseId = pending.Id; campaign.ActiveSince = DateTime.UtcNow;
        await db.SaveChangesAsync(); return (campaign.Id, first.Id, first.SpecificationKey);
    }

    private static async Task<T> Good<T>(HttpResponseMessage response)
    { Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync()); return (await response.Content.ReadFromJsonAsync<T>())!; }
}
