using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Atlas.Api.Campaigns;
using Atlas.Api.Data;
using Atlas.Api.Integrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Atlas.Api.Tests;

public sealed class AgentExperimentLifecycleTests
{
    [Fact]
    public async Task Report_links_the_exact_specification_once_and_new_evidence_reopens_the_original_conclusion()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient();
        var (workspace, root) = await host.SetupAsync(owner);
        var topic = await AtlasFactory.CreateAsync(owner, root, "Durable citation IDs");
        var fixture = await Seed(host, workspace, topic, "concluded");
        Assert.Equal(HttpStatusCode.Conflict, (await owner.PostAsJsonAsync($"/api/campaigns/{fixture.Campaign}/control", new CampaignControlRequest("resume", 1))).StatusCode);
        var grant = await host.GrantAsync(owner, root, "read", "submitEvidence");
        using var agent = IntegrationTestHost.Agent(grant.Url, grant.Token);
        var report = Report(topic, fixture);
        var received = await Good<AgentRequestDetail>(await agent.PostAsJsonAsync("/agent/v1/experiments", report));
        Assert.Equal(fixture.Campaign, received.CampaignId);
        Assert.Equal("received", received.EvidenceReceipt!.Status);
        var retry = await Good<AgentRequestDetail>(await agent.PostAsJsonAsync("/agent/v1/experiments", report));
        Assert.Equal(received.Id, retry.Id);
        var accepted = await Good<AgentRequestDetail>(await owner.PostAsJsonAsync($"/api/integrations/requests/{received.Id}/decision", new { approve = true }));
        Assert.Equal("accepted", accepted.EvidenceReceipt!.Status);
        Assert.Null(accepted.EvidenceReceipt.EvaluatedAt);
        var resumed = await Good<CampaignDetail>(await owner.PostAsJsonAsync($"/api/campaigns/{fixture.Campaign}/control", new CampaignControlRequest("resume", 1)));
        Assert.Equal(fixture.Campaign, resumed.Campaign.Id); Assert.Equal(1, resumed.Campaign.Version);
        Assert.Equal("queued", resumed.Campaign.Status); Assert.Equal("", resumed.Campaign.Conclusion);
        Assert.Equal("Find a simple durable archive architecture.", resumed.Campaign.Objective);
        Assert.Contains(resumed.Events, e => e.Kind == "conclusionReopened");
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        var result = Assert.Single(await db.Set<CampaignExperimentResult>().ToListAsync());
        Assert.Equal(fixture.Specification, result.ExperimentId); Assert.Equal(received.Id, result.ReceiptId);
        Assert.Equal("failed", result.ClaimedOutcome); Assert.Equal("One acknowledged record was missing after restart.", result.ObservedOutcome);
        Assert.Equal("synthetic-revision", result.CodeRevision);
        Assert.Equal("reported", (await db.Set<CampaignExperimentSpecification>().SingleAsync()).Status);
        var finding = await db.Findings.SingleAsync(f => f.Id == accepted.FindingId);
        Assert.Equal("low", finding.Confidence); Assert.Contains("not independently verified", finding.Text);
        Assert.Single(await db.Set<AgentRequest>().ToListAsync());
    }

    [Fact]
    public async Task Invalid_specification_campaign_milestone_or_topic_links_leave_no_partial_receipt()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient();
        var (workspace, root) = await host.SetupAsync(owner);
        var topic = await AtlasFactory.CreateAsync(owner, root, "Durable citation IDs");
        var otherTopic = await AtlasFactory.CreateAsync(owner, root, "Independent retrieval ranking");
        var first = await Seed(host, workspace, topic); var other = await Seed(host, workspace, otherTopic);
        var grant = await host.GrantAsync(owner, root, "read", "submitEvidence");
        using var agent = IntegrationTestHost.Agent(grant.Url, grant.Token);
        var report = Report(topic, first);
        foreach (var invalid in new[]
        {
            report with { IdempotencyKey = "wrong-experiment", ExperimentId = other.Specification },
            report with { IdempotencyKey = "wrong-milestone", MilestoneId = other.Milestone },
            report with { IdempotencyKey = "wrong-topic", NodeId = otherTopic },
            report with { IdempotencyKey = "missing-campaign", CampaignId = null }
        })
        {
            var response = await agent.PostAsJsonAsync("/agent/v1/experiments", invalid);
            Assert.Contains(response.StatusCode, new[] { HttpStatusCode.BadRequest, HttpStatusCode.NotFound, HttpStatusCode.Conflict });
        }
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Empty(await db.Set<AgentRequest>().ToListAsync());
        Assert.Empty(await db.Set<CampaignEvidenceReceipt>().ToListAsync());
        Assert.Empty(await db.Set<CampaignExperimentResult>().ToListAsync());
    }

    [Fact]
    public void Unlinked_reports_preserve_the_previous_serialized_retry_identity()
    {
        var request = new AgentExperimentRequest("legacy-retry", null, "Trial", "Question", "Setup", "Procedure", "Criteria", "Observed", "inconclusive");
        var serialized = JsonSerializer.Serialize(request, AgentApplication.Json);
        Assert.DoesNotContain("experimentId", serialized); Assert.DoesNotContain("milestoneId", serialized);
        var roundTrip = JsonSerializer.Deserialize<AgentExperimentRequest>(serialized, AgentApplication.Json)!;
        Assert.Null(roundTrip.ExperimentId); Assert.Null(roundTrip.MilestoneId);
    }

    private static AgentExperimentRequest Report(string topic, (string Campaign, string Milestone, string Specification) fixture) =>
        new("restart-result", topic, "Controlled restart trial", "Can the archive preserve acknowledged records?", "A disposable citation archive.",
            "Write known records, restart, then compare IDs.", "Every acknowledged record survives exactly once.",
            "One acknowledged record was missing after restart.", "failed", ["https://example.org/artifacts/restart-trace"],
            "synthetic-revision", "Synthetic fixture; no production measurements.", fixture.Campaign, fixture.Specification, fixture.Milestone);

    private static async Task<(string Campaign, string Milestone, string Specification)> Seed(IntegrationTestHost host, string workspace, string topic, string status = "needsExperiment")
    {
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        var conversation = new Conversation { WorkspaceId = workspace, ScopeNodeIds = [topic], Title = "Durable archive research", Mode = "research" };
        var campaign = new ResearchCampaign { WorkspaceId = workspace, ConversationId = conversation.Id, ScopeNodeId = topic,
            Objective = "Find a simple durable archive architecture.", Status = status, Phase = "synthesizing", Provider = "demo", Model = "test",
            Conclusion = status == "concluded" ? "Previous conclusion before new measurements." : "" };
        var milestone = new CampaignMilestone { CampaignId = campaign.Id, ObjectiveVersion = 1, Title = "Restart durability",
            Question = "Can acknowledged records survive a restart?", SuccessCriteria = "No lost or duplicate records." };
        var review = new CampaignReviewReceipt { CampaignId = campaign.Id, ObjectiveVersion = 1, Status = "completed", CompletedAt = DateTime.UtcNow };
        var specification = new CampaignExperimentSpecification { CampaignId = campaign.Id, MilestoneId = milestone.Id, NodeId = topic,
            ReviewId = review.Id, Title = "Controlled restart", Question = milestone.Question, Setup = "A disposable archive.",
            Procedure = "Write, restart, compare IDs.", Measurements = "Missing and duplicate records.", SuccessCriteria = milestone.SuccessCriteria,
            FailureCriteria = "An acknowledged record is missing or duplicated.", Limitations = "Synthetic workload.", RequiredArtifacts = ["Trace"] };
        db.AddRange(conversation, campaign, milestone, review, specification); await db.SaveChangesAsync();
        return (campaign.Id, milestone.Id, specification.Id);
    }

    private static async Task<T> Good<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }
}
