using System.Net.Http.Json;
using System.Text.Json;
using Atlas.Api.Campaigns;
using Atlas.Api.Context;
using Atlas.Api.Data;
using Atlas.Api.Research;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Atlas.Api.Tests;

public sealed class CampaignEvidenceContextTests
{
    [Theory]
    [InlineData(47000, 0, 1, "concluded")]
    [InlineData(40000, 40000, 2, "concluded")]
    [InlineData(1000, 100000, 2, "noProgress")]
    public async Task Complete_reports_use_available_context_and_followups_require_new_evaluation_progress(int firstLength, int secondLength, int expectedCalls, string expectedStatus)
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var setup = await host.Setup(client);
        using var worker = host.Worker();
        var campaignId = await Seed(host, setup, firstLength, secondLength);
        var calls = 0;
        host.Lead.Handler = (input, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(new CampaignReview("concluded", "The supplied reports were assessed with their stated limitations.",
                "Retain the observed failures and use a controlled correction.", "", [], [], [], [])
            {
                EvidenceAssessments = input.AcceptedEvidence.Evidence.Where(e => e.Complete)
                    .Select(e => new CampaignEvidenceAssessment(e.ReceiptId, "applied", "The complete reported observation informs this bounded assessment; no independent replay was performed.")).ToArray()
            });
        };
        await worker.StartAsync(default);
        try
        {
            CampaignDetail? done = null;
            for (var attempt = 0; attempt < 400; attempt++)
            {
                var detail = (await client.GetFromJsonAsync<CampaignDetail>($"/api/campaigns/{campaignId}"))!;
                Assert.NotEqual("failed", detail.Campaign.Status);
                if (detail.Campaign.Status == expectedStatus) { done = detail; break; }
                await Task.Delay(25);
            }
            Assert.NotNull(done); Assert.Equal(expectedCalls, calls); Assert.Equal(expectedCalls, done.Campaign.ModelCallsUsed);
            Assert.Equal(0, done.Campaign.ResearchCallsUsed);
            if (expectedStatus == "concluded") Assert.All(done.EvidenceReceipts, receipt => Assert.Equal("applied", receipt.Status));
            else Assert.Single(done.EvidenceReceipts, receipt => receipt.Status == "accepted" && receipt.EvaluatedAt is null);
            if (expectedCalls > 1) Assert.Single(done.Events, item => item.Kind == "evidenceReassessmentQueued");
        }
        finally { await worker.StopAsync(default); }
    }

    [Fact]
    public async Task Unicode_reports_respect_estimated_token_allowance_without_claiming_complete_coverage()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var setup = await host.Setup(client);
        var campaignId = await Seed(host, setup, 28000, 0);
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        var finding = await db.Findings.SingleAsync(); finding.Text = new string('界', 28000); await db.SaveChangesAsync();
        var campaign = await db.Set<ResearchCampaign>().SingleAsync(c => c.Id == campaignId);
        var packet = await CampaignEvidenceLedger.PrepareAsync(db, campaign, 64000, default, inputTokenBudget: 1000);
        var report = Assert.Single(packet.Evidence); Assert.False(report.Complete); Assert.Contains(report.ReceiptId, packet.OmittedReceiptIds);
        var json = JsonSerializer.Serialize(report, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        Assert.True(ContextPolicy.EstimateTokens(json) <= 1000);
        Assert.Equal(28000, (await db.Findings.AsNoTracking().SingleAsync()).Text.Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Remaining_reports_are_assessed_before_partial_review_can_schedule_new_investigations(bool reportArrivesDuringReview)
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var setup = await host.Setup(client);
        using var worker = host.Worker();
        var campaignId = await Seed(host, setup, 40000, reportArrivesDuringReview ? 0 : 40000);
        string approvedAreaId;
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            var area = new CampaignScope { CampaignId = campaignId, ObjectiveVersion = 1, NodeId = setup.Root,
                Status = "approved", Title = "Archive durability", Question = "Do acknowledged records survive restart?",
                Description = "Assess archive restart behavior.", Boundaries = "Only archive persistence and recovery.",
                ExpectedOutcome = "Determine the minimum durable write protocol.", DecidedAt = DateTime.UtcNow };
            db.Add(area); await db.SaveChangesAsync(); approvedAreaId = area.Id;
        }
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0; var researchCalls = 0;
        host.Engine.ResearchHandler = (_, _) =>
        {
            Interlocked.Increment(ref researchCalls);
            return Task.FromResult(new ResearchOutput("This investigation should have been avoided by assessing the remaining report.", [], [], []));
        };
        host.Lead.Handler = async (input, token) =>
        {
            var call = Interlocked.Increment(ref calls);
            Assert.Empty(input.Tasks);
            Assert.Single(input.Scopes);
            var complete = Assert.Single(input.AcceptedEvidence.Evidence, evidence => evidence.Complete);
            var assessments = new[] { new CampaignEvidenceAssessment(complete.ReceiptId, "applied",
                "The complete reported observation informs this assessment; no independent replay was performed.") };
            if (call == 1)
            {
                firstEntered.TrySetResult(); await releaseFirst.Task.WaitAsync(token);
                return new CampaignReview("continue", "The first report appears to leave a recovery question.", "", "", [], [],
                    [new(setup.Root, false, "Archive transport", "Check a possible transport-related cause.", "Can transport reorder archive writes?",
                        "Identify whether transport changes durability.", "Only transport effects on archive writes.", ["Can transport reorder archive writes?"])],
                    [new(approvedAreaId, "Does the flush sequence preserve acknowledgments across restart?")])
                {
                    EvidenceAssessments = assessments,
                    NextDecision = new("investigate", "Inspect the apparent recovery gap after considering the supplied report.", "", [complete.ReceiptId])
                };
            }
            Assert.Equal(0, Volatile.Read(ref researchCalls));
            return new CampaignReview("concluded", "The remaining report already answers the recovery question.",
                "Use the observed durable write sequence; no additional investigation is needed.", "", [], [], [], [])
            { EvidenceAssessments = assessments, NextDecision = new("conclude", "The remaining report resolves the apparent gap.", "", [complete.ReceiptId]) };
        };
        await worker.StartAsync(default);
        try
        {
            await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (reportArrivesDuringReview)
            {
                using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
                var runtime = scope.ServiceProvider.GetRequiredService<WorkRuntime>(); await runtime.Writes.WaitAsync();
                try
                {
                    var finding = new Finding { NodeId = setup.Root, Kind = "experiment", Text = new string('x', 40000) };
                    db.Add(finding); db.Add(new CampaignEvidenceReceipt { CampaignId = campaignId, NodeId = setup.Root,
                        RequestId = "late-recovery-report", Title = "Recorded recovery trial", FindingId = finding.Id,
                        Status = "accepted", AcceptedAt = DateTime.UtcNow });
                    await db.SaveChangesAsync();
                }
                finally { runtime.Writes.Release(); }
            }
            releaseFirst.TrySetResult(); CampaignDetail? done = null;
            for (var attempt = 0; attempt < 400; attempt++)
            {
                var detail = (await client.GetFromJsonAsync<CampaignDetail>($"/api/campaigns/{campaignId}"))!;
                Assert.NotEqual("failed", detail.Campaign.Status);
                if (detail.Campaign.Status == "concluded") { done = detail; break; }
                await Task.Delay(25);
            }
            Assert.NotNull(done); Assert.Equal(2, calls); Assert.Equal(0, researchCalls);
            Assert.Equal(0, done.Campaign.ResearchCallsUsed); Assert.Empty(done.Tasks);
            var retainedArea = Assert.Single(done.Scopes); Assert.Equal(approvedAreaId, retainedArea.Id);
            Assert.Equal("approved", retainedArea.Status); Assert.Equal(0, retainedArea.TasksStarted);
            Assert.All(done.EvidenceReceipts, receipt => Assert.Equal("applied", receipt.Status));
            Assert.Single(done.Events, item => item.Kind == "evidenceReassessmentQueued");
            Assert.DoesNotContain(done.Events, item => item.Kind is "taskQueued" or "taskRunning" or "scopeProposed");
            var partial = Assert.Single(done.Reviews, review => review.Status == "partial");
            var decision = Assert.Single(done.Lifecycle!.Decisions, item => item.ReviewId == partial.Id);
            Assert.Equal("blocked", decision.Action); Assert.Empty(decision.InvestigationTaskIds);
        }
        finally { releaseFirst.TrySetResult(); await worker.StopAsync(default); }
    }

    private static async Task<string> Seed(CampaignHost host, (string Workspace, string Root, string Conversation) setup, int firstLength, int secondLength)
    {
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        var campaign = new ResearchCampaign { WorkspaceId = setup.Workspace, ScopeNodeId = setup.Root, ConversationId = setup.Conversation,
            Objective = "Assess the controlled archive measurements.", Provider = host.Engine.Info.Mode, Model = host.Engine.Info.Model, Phase = "synthesizing" };
        db.Add(campaign);
        foreach (var (length, index) in new[] { firstLength, secondLength }.Select((length, index) => (length, index)).Where(x => x.length > 0))
        {
            var finding = new Finding { NodeId = setup.Root, Kind = "experiment", Confidence = "low", Text = new string('x', length) };
            db.Add(finding); db.Add(new CampaignEvidenceReceipt { CampaignId = campaign.Id, NodeId = setup.Root, RequestId = "external-report-" + index,
                Title = "Recorded archive trial", FindingId = finding.Id, Status = "accepted", AcceptedAt = DateTime.UtcNow.AddMinutes(index - 2) });
        }
        await db.SaveChangesAsync(); return campaign.Id;
    }
}
