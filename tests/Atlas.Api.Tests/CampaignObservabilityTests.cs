using System.Net.Http.Json;
using System.Text.Json;
using Atlas.Api.Campaigns;
using Atlas.Api.Data;
using Atlas.Api.Research;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Atlas.Api.Tests;

public sealed class CampaignObservabilityTests
{
    [Fact]
    public async Task Lifetime_accounting_does_not_infer_totals_from_the_event_window_and_research_is_a_subset()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var setup = await host.Setup(client);
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        var campaign = new ResearchCampaign { WorkspaceId = setup.Workspace, ScopeNodeId = setup.Root, ConversationId = setup.Conversation,
            ModelCallsUsed = 9, ResearchCallsUsed = 2, Status = "paused" };
        db.Add(campaign);
        string[] purposes = ["planning", "investigation", "investigation", "synthesis", "synthesis", "experimentEvaluation", "evidenceLookup", "evidenceLookup", "evidenceLookup"];
        foreach (var purpose in purposes)
        {
            var item = CampaignAccountingLedger.Reserve(db, campaign, Guid.NewGuid().ToString(), purpose, purpose,
                purpose == "investigation" ? "external-task-reference" : null);
            item.Outcome = "completed"; item.InputTokens = 10; item.OutputTokens = 3; item.ObservedSearchCalls = purpose == "investigation" ? 1 : 0;
        }
        for (var index = 0; index < 230; index++) db.Add(new CampaignEvent { CampaignId = campaign.Id, Kind = "synthesized", Summary = "History entry", CreatedAt = DateTime.UtcNow.AddSeconds(index - 230) });
        await db.SaveChangesAsync();
        var detail = (await client.GetFromJsonAsync<CampaignDetail>($"/api/campaigns/{campaign.Id}"))!;
        Assert.Equal(200, detail.Events.Count); Assert.Equal(230, detail.Accounting!.TotalEvents);
        Assert.Equal(9, detail.Accounting.ModelCalls); Assert.Equal(2, detail.Accounting.ResearchCalls);
        Assert.Equal(2, detail.Accounting.InvestigatorCalls); Assert.Equal(3, detail.Accounting.EvidenceLookupCalls);
        Assert.Equal(1, detail.Accounting.ExperimentEvaluationCalls); Assert.Equal(0, detail.Accounting.UnknownLegacyCalls);
        Assert.Equal(90, detail.Accounting.InputTokens); Assert.True(detail.Accounting.UsageComplete);
        Assert.Equal(detail.Accounting.ModelCalls, detail.Accounting.ByPurpose.Sum(p => p.Calls));
    }

    [Fact]
    public async Task Legacy_calls_remain_unknown_instead_of_fabricating_a_lifetime_purpose_breakdown()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var setup = await host.Setup(client);
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        var campaign = new ResearchCampaign { WorkspaceId = setup.Workspace, ScopeNodeId = setup.Root, ConversationId = setup.Conversation,
            ModelCallsUsed = 7, ResearchCallsUsed = 2, Status = "paused" };
        db.Add(campaign);
        var invocation = CampaignAccountingLedger.Reserve(db, campaign, "one-operation", "synthesis", "synthesis");
        invocation.Outcome = "failed";
        await db.SaveChangesAsync();
        var detail = (await client.GetFromJsonAsync<CampaignDetail>($"/api/campaigns/{campaign.Id}"))!;
        Assert.Equal(6, detail.Accounting!.UnknownLegacyCalls); Assert.False(detail.Accounting.UsageComplete);
        Assert.Equal("legacy", detail.Policy!.Source);
        Assert.Equal(6, detail.Accounting.ByPurpose.Single(p => p.Purpose == "unknownLegacy").Calls);
    }

    [Fact]
    public async Task Newly_accepted_report_is_explicit_context_and_evaluation_is_attributable_without_promoting_confidence()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var setup = await host.Setup(client);
        using var worker = host.Worker();
        var fixture = await SeedReport(host, setup, "The cache prototype lost a record after a controlled restart.");
        host.Lead.Handler = (input, _) =>
        {
            var report = Assert.Single(input.AcceptedEvidence.Evidence);
            Assert.Equal(fixture.Finding, report.FindingId); Assert.True(report.Complete);
            Assert.Contains("controlled restart", report.Text);
            return Task.FromResult(new CampaignReview("needsExperiment", "The result rules out the current cache durability claim.", "",
                "Compare append-only storage with a controlled power-loss test.", [], [], [], [])
            {
                DecisionRationale = "The accepted report changes which durability property needs testing.",
                EvidenceAssessments = [new(report.ReceiptId, "applied", "The external result contradicts crash durability; the setup has not been independently replayed.")],
            });
        };
        await worker.StartAsync(default);
        try
        {
            var detail = await Wait(client, fixture.Campaign, "needsExperiment");
            var receipt = Assert.Single(detail.EvidenceReceipts); Assert.Equal("applied", receipt.Status);
            Assert.NotNull(receipt.AcceptedAt); Assert.NotNull(receipt.EvaluatedAt); Assert.NotNull(receipt.AppliedAt);
            var review = Assert.Single(detail.Reviews); Assert.Contains(receipt.Id, review.AppliedEvidenceIds); Assert.Equal(review.Id, receipt.LastReviewId);
            Assert.Equal(1, detail.Accounting!.ExperimentEvaluationCalls); Assert.Equal(0, detail.Accounting.ResearchCalls);
            Assert.NotEqual(Assert.Single(detail.Accounting.RecentInvocations).Id, review.Id);
            using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            Assert.Equal("low", (await db.Findings.SingleAsync(f => f.Id == fixture.Finding)).Confidence);
        }
        finally { await worker.StopAsync(default); }
    }

    [Theory]
    [InlineData("applied", true)]
    [InlineData("independentlyVerified", false)]
    public async Task A_review_cannot_mark_unread_or_independently_verified_evidence(string disposition, bool longReport)
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var setup = await host.Setup(client);
        using var worker = host.Worker();
        var fixture = await SeedReport(host, setup, longReport ? new string('x', 100000) : "An external test reports a positive result, not an independent replication.");
        host.Lead.Handler = (input, _) =>
        {
            var report = Assert.Single(input.AcceptedEvidence.Evidence);
            if (longReport) Assert.False(report.Complete);
            return Task.FromResult(new CampaignReview("needsExperiment", "A proposed follow-up", "", "Test a changed condition.", [], [], [], [])
            { EvidenceAssessments = [new(report.ReceiptId, disposition, "Unsupported review claim.")] });
        };
        await worker.StartAsync(default);
        try
        {
            var detail = await Wait(client, fixture.Campaign, "failed"); var receipt = Assert.Single(detail.EvidenceReceipts);
            Assert.Equal("accepted", receipt.Status); Assert.Null(receipt.EvaluatedAt); Assert.Null(receipt.AppliedAt);
            Assert.Equal("failed", Assert.Single(detail.Reviews).Status);
        }
        finally { await worker.StopAsync(default); }
    }

    [Fact]
    public async Task A_report_accepted_during_review_queues_one_reassessment_and_cannot_be_lost_behind_a_conclusion()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var setup = await host.Setup(client);
        using var worker = host.Worker();
        var fixture = await SeedReport(host, setup, "The first external durability report.");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reviews = 0;
        host.Lead.Handler = async (input, token) =>
        {
            if (Interlocked.Increment(ref reviews) == 1) { entered.TrySetResult(); await release.Task.WaitAsync(token); }
            return new CampaignReview("concluded", "The complete supplied reports support a bounded conclusion.", "The evidence record now includes all accepted reports.", "", [], [], [], [])
            { EvidenceAssessments = input.AcceptedEvidence.Evidence.Where(e => e.Complete).Select(e => new CampaignEvidenceAssessment(e.ReceiptId,
                "applied", "Used this external report with its stated limitations.")).ToArray() };
        };
        await worker.StartAsync(default);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using (var scope = host.Services.CreateScope())
            {
                var gate = scope.ServiceProvider.GetRequiredService<WorkRuntime>(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
                await gate.Writes.WaitAsync();
                try
                {
                    var finding = new Finding { NodeId = setup.Root, Kind = "experiment", Text = "A later external report adds an important counterexample." };
                    db.Add(finding); db.Add(new CampaignEvidenceReceipt { CampaignId = fixture.Campaign, RequestId = "late-experiment", NodeId = setup.Root,
                        Title = "Late replay", FindingId = finding.Id, AcceptedAt = DateTime.UtcNow, Status = "accepted" });
                    await db.SaveChangesAsync();
                }
                finally { gate.Writes.Release(); }
            }
            release.TrySetResult(); var detail = await Wait(client, fixture.Campaign, "concluded");
            Assert.Equal(2, reviews); Assert.Equal(2, detail.Reviews.Count); Assert.All(detail.EvidenceReceipts, r => Assert.Equal("applied", r.Status));
            Assert.Contains(detail.Events, e => e.Kind == "evidenceReassessmentQueued"); Assert.Contains(detail.Reviews, r => r.Status == "partial");
        }
        finally { release.TrySetResult(); await worker.StopAsync(default); }
    }

    [Fact]
    public async Task Finding_read_coverage_requires_all_ranges_and_only_counts_content_actually_supplied()
    {
        var text = new string('x', 1200);
        var session = new ReadOnlyKnowledgeSession((_, args, _) =>
        {
            var offset = args.GetProperty("offset").GetInt32(); var length = args.GetProperty("length").GetInt32();
            return Task.FromResult(new KnowledgeReadResult(new { id = "finding-a", text = text.Substring(offset, length), offset,
                totalCharacters = text.Length }, [], true));
        }, _ => Task.CompletedTask, characterBudget: 10000);
        await session.ExecuteAsync("get_finding", JsonSerializer.SerializeToElement(new { offset = 0, length = 600 }), default);
        Assert.Empty(session.FullyReadFindingIds);
        await session.ExecuteAsync("get_finding", JsonSerializer.SerializeToElement(new { offset = 600, length = 600 }), default);
        Assert.Contains("finding-a", session.FullyReadFindingIds);
        var tooSmall = new ReadOnlyKnowledgeSession((_, _, _) => Task.FromResult(new KnowledgeReadResult(new { id = "too-long", text,
            offset = 0, totalCharacters = text.Length }, [])), _ => Task.CompletedTask, characterBudget: 1000);
        Assert.Contains("exceeds", await tooSmall.ExecuteAsync("get_finding", JsonSerializer.SerializeToElement(new { }), default));
        Assert.Empty(tooSmall.FullyReadFindingIds);
    }

    [Fact]
    public async Task Provider_usage_is_not_duplicated_across_lookup_rounds_and_survives_a_failed_operation()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var setup = await host.Setup(client);
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        var campaign = new ResearchCampaign { WorkspaceId = setup.Workspace, ScopeNodeId = setup.Root, ConversationId = setup.Conversation, ModelCallsUsed = 2 };
        db.Add(campaign);
        var first = CampaignAccountingLedger.Reserve(db, campaign, "operation", "synthesis", "synthesis");
        var lookup = CampaignAccountingLedger.Reserve(db, campaign, "operation", "synthesis", "evidenceLookup");
        await db.SaveChangesAsync();
        await CampaignAccountingLedger.ObserveUnderGateAsync(db, first.Id, new(0, "completed", new(20, 6, 0), "response-one"), default);
        await CampaignAccountingLedger.ObserveUnderGateAsync(db, lookup.Id, new(1, "failed", new(12, 2, 0)), default);
        await CampaignAccountingLedger.StopOpenUnderGateAsync(db, campaign.Id, "failed", default); await db.SaveChangesAsync();
        var accounting = await CampaignAccountingLedger.ReadAsync(db, campaign, 0, default);
        Assert.Equal(32, accounting.InputTokens); Assert.Equal(8, accounting.OutputTokens);
        Assert.Equal("completed", accounting.RecentInvocations.Single(i => i.Id == first.Id).Outcome);
        Assert.Equal("failed", accounting.RecentInvocations.Single(i => i.Id == lookup.Id).Outcome);
    }

    [Fact]
    public async Task Repeated_synthesis_without_new_evidence_stops_independently_of_call_ceiling()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var setup = await host.Setup(client);
        using var worker = host.Worker();
        host.Lead.Handler = (_, _) => Task.FromResult(new CampaignReview("needsExperiment", "Awaiting the same durability result.", "", "Run the controlled durability experiment.", [], [], [], []));
        var response = await client.PostAsJsonAsync("/api/campaigns", new CreateCampaignRequest(setup.Conversation, setup.Root, "Find a durable record format."));
        response.EnsureSuccessStatusCode(); var created = (await response.Content.ReadFromJsonAsync<CampaignDetail>())!;
        await worker.StartAsync(default);
        try
        {
            var detail = await Wait(client, created.Campaign.Id, "needsExperiment"); Assert.False(detail.Policy!.EnableModelCallLimit);
            for (var index = 0; index < 3; index++)
            {
                var resumed = await client.PostAsJsonAsync($"/api/campaigns/{created.Campaign.Id}/control", new CampaignControlRequest("resume", 1)); resumed.EnsureSuccessStatusCode();
                detail = await Wait(client, created.Campaign.Id, "needsExperiment", "noProgress");
            }
            Assert.Equal("noProgress", detail.Campaign.Status); var calls = detail.Campaign.ModelCallsUsed;
            var lastResume = await client.PostAsJsonAsync($"/api/campaigns/{created.Campaign.Id}/control", new CampaignControlRequest("resume", 1)); lastResume.EnsureSuccessStatusCode();
            detail = await Wait(client, created.Campaign.Id, "noProgress"); Assert.Equal(calls, detail.Campaign.ModelCallsUsed);
        }
        finally { await worker.StopAsync(default); }
    }

    [Fact]
    public async Task Prior_assessment_schema_upgrade_preserves_old_reviews_and_original_evidence_without_inventing_reuse()
    {
        using var host = new CampaignHost(); using var owner = host.CreateClient(); var setup = await host.Setup(owner);
        const string original = "Original externally reported durability observation; no independent verification.";
        var fixture = await SeedReport(host, setup, original);
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        var review = new CampaignReviewReceipt { CampaignId = fixture.Campaign, ObjectiveVersion = 1, Status = "completed",
            Summary = "Historical review with no recorded derived reuse.", CompletedAt = DateTime.UtcNow };
        db.Add(review); await db.SaveChangesAsync(); var id = review.Id;
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"CampaignReviewReceipts\" DROP COLUMN \"ReusedEvidenceAssessments\"");
        await WorkflowSchemaUpgrade.ApplyAsync(db); await WorkflowSchemaUpgrade.ApplyAsync(db); db.ChangeTracker.Clear();
        var restored = await db.Set<CampaignReviewReceipt>().SingleAsync(r => r.Id == id);
        Assert.Empty(restored.ReusedEvidenceAssessments); Assert.Equal(review.Summary, restored.Summary);
        Assert.Equal(original, (await db.Findings.SingleAsync(f => f.Id == fixture.Finding)).Text);
        Assert.Single(await db.Set<CampaignEvidenceReceipt>().Where(r => r.CampaignId == fixture.Campaign).ToListAsync());
    }

    private static async Task<(string Campaign, string Finding)> SeedReport(CampaignHost host, (string Workspace, string Root, string Conversation) setup, string text)
    {
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        var campaign = new ResearchCampaign { WorkspaceId = setup.Workspace, ScopeNodeId = setup.Root, ConversationId = setup.Conversation,
            Objective = "Choose a useful durable evidence store.", Provider = host.Engine.Info.Mode, Model = host.Engine.Info.Model, Phase = "synthesizing" };
        var finding = new Finding { NodeId = setup.Root, Text = text, Kind = "experiment", Confidence = "low" };
        db.Add(campaign); db.Add(finding);
        db.Add(new CampaignEvidenceReceipt { CampaignId = campaign.Id, RequestId = "external-report", NodeId = setup.Root, Title = "Durability replay",
            FindingId = finding.Id, Status = "accepted", AcceptedAt = DateTime.UtcNow });
        await db.SaveChangesAsync(); return (campaign.Id, finding.Id);
    }
    private static async Task<CampaignDetail> Wait(HttpClient client, string id, params string[] statuses)
    {
        for (var attempt = 0; attempt < 300; attempt++)
        {
            var detail = (await client.GetFromJsonAsync<CampaignDetail>($"/api/campaigns/{id}"))!;
            if (statuses.Contains(detail.Campaign.Status)) return detail;
            if (detail.Campaign.Status == "failed") throw new InvalidOperationException(detail.Campaign.Error);
            await Task.Delay(25);
        }
        throw new TimeoutException("Campaign did not reach the expected state.");
    }
}
