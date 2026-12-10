using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Atlas.Api.Campaigns;
using Atlas.Api.Conversations;
using Atlas.Api.Data;
using Atlas.Api.Integrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Atlas.Api.Tests;

public sealed class ExperimentReceiptBackupTests
{
    private static async Task<T> Good<T>(HttpResponseMessage response)
    { Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync()); return (await response.Content.ReadFromJsonAsync<T>())!; }

    private static async Task<(CampaignDetail Campaign, AgentRequestDetail Report)> Report(IntegrationTestHost host, HttpClient owner, string root, bool accept)
    {
        var conversation = await Good<Conversation>(await owner.PostAsJsonAsync("/api/conversations", new CreateConversationRequest(Mode: "research", ScopeNodeIds: [root])));
        var campaign = await Good<CampaignDetail>(await owner.PostAsJsonAsync("/api/campaigns", new CreateCampaignRequest(conversation.Id, root, "Preserve durable evidence through export and recovery.")));
        var grant = await host.GrantAsync(owner, root, "read", "submitEvidence"); using var agent = IntegrationTestHost.Agent(grant.Url, grant.Token);
        var experiment = new AgentExperimentRequest("restart-result", root, "Recovery trial", "Does a receipt remain linked after restart?", "Disposable database.",
            "Save, restart, inspect references.", "Every receipt resolves to its original report.", "All report references resolved; broader durability remains untested.",
            "passed", CodeRevision: "synthetic-revision", Limitations: "Controlled fixture only.", CampaignId: campaign.Campaign.Id);
        var received = await Good<AgentRequestDetail>(await agent.PostAsJsonAsync("/agent/v1/experiments", experiment));
        Assert.Equal(campaign.Campaign.Id, received.CampaignId); Assert.NotNull(received.EvidenceReceipt);
        Assert.Equal("received", received.EvidenceReceipt.Status); Assert.Null(received.EvidenceReceipt.AcceptedAt);
        var repeated = await Good<AgentRequestDetail>(await agent.PostAsJsonAsync("/agent/v1/experiments", experiment)); Assert.Equal(received.Id, repeated.Id);
        var reviewed = await Good<AgentRequestDetail>(await owner.PostAsJsonAsync($"/api/integrations/requests/{received.Id}/decision", new ReviewAgentRequest(accept)));
        Assert.Equal(campaign.Campaign.Id, reviewed.CampaignId);
        Assert.Equal(accept ? "accepted" : "rejected", reviewed.EvidenceReceipt!.Status);
        Assert.Null(reviewed.EvidenceReceipt.EvaluatedAt); Assert.Null(reviewed.EvidenceReceipt.AppliedAt);
        return (campaign, reviewed);
    }

    [Fact]
    public async Task Submission_receipts_preserve_campaign_identity_and_rejection_is_not_pending_evidence()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient(); var (_, root) = await host.SetupAsync(owner);
        var (campaign, report) = await Report(host, owner, root, false);
        Assert.NotNull(report.EvidenceReceipt!.RejectedAt);
        var detail = (await owner.GetFromJsonAsync<CampaignDetail>($"/api/campaigns/{campaign.Campaign.Id}"))!;
        Assert.Equal(1, detail.Accounting!.ReceivedExperiments); Assert.Equal(0, detail.Accounting.AcceptedExperiments);
        Assert.Equal(0, detail.Campaign.ModelCallsUsed);
    }

    [Fact]
    public async Task Backup_roundtrip_preserves_accounting_and_evidence_coverage_without_replaying_calls_or_permissions()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient(); var (workspace, root) = await host.SetupAsync(owner);
        var (detail, report) = await Report(host, owner, root, true); var campaignId = detail.Campaign.Id;
        var reviewId = Guid.NewGuid().ToString(); var invocationId = Guid.NewGuid().ToString();
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>(); var campaign = await db.Set<ResearchCampaign>().SingleAsync(c => c.Id == campaignId);
            campaign.ModelCallsUsed = 1; campaign.Status = "needsExperiment";
            var receipt = await db.Set<CampaignEvidenceReceipt>().SingleAsync(r => r.RequestId == report.Id);
            receipt.EvaluatedAt = DateTime.UtcNow; receipt.AppliedAt = DateTime.UtcNow; receipt.LastReviewId = reviewId;
            receipt.Assessment = "The controlled recovery report resolves this criterion; production behavior is still uncertain."; receipt.Status = "applied";
            db.Add(new CampaignReviewReceipt { Id = reviewId, CampaignId = campaignId, ObjectiveVersion = 1, Phase = "synthesis", Status = "completed",
                IncludedEvidenceIds = [receipt.Id], EvaluatedEvidenceIds = [receipt.Id], AppliedEvidenceIds = [receipt.Id], Summary = "Recovery criterion satisfied in the fixture.",
                DecisionRationale = "Use the accepted result to select the next uncertainty.", CompletedAt = DateTime.UtcNow });
            db.Add(new CampaignInvocation { Id = invocationId, CampaignId = campaignId, ObjectiveVersion = 1, OperationId = reviewId, ReviewId = reviewId,
                Operation = "synthesis", Purpose = "experimentEvaluation", Outcome = "completed", InputTokens = 50, OutputTokens = 20, ObservedSearchCalls = 0 });
            await db.SaveChangesAsync();
        }
        var backup = (await owner.GetFromJsonAsync<JsonObject>("/api/export"))!;
        Assert.NotNull(backup["campaignInvocations"]); Assert.NotNull(backup["campaignEvidenceReceipts"]); Assert.Null(backup["integrationGrants"]);
        var restored = await Good<JsonElement>(await owner.PostAsJsonAsync("/api/workspaces/restore", new { backup }));
        var restoredWorkspace = restored.GetProperty("workspace").GetProperty("id").GetString()!;
        using var copy = host.CreateClient(); copy.DefaultRequestHeaders.Add("X-Atlas-Workspace", restoredWorkspace);
        var exported = (await copy.GetFromJsonAsync<JsonObject>("/api/export"))!;
        var restoredCampaign = exported["campaigns"]![0]!["id"]!.GetValue<string>();
        Assert.NotEqual(campaignId, restoredCampaign);
        var receiptCopy = exported["campaignEvidenceReceipts"]![0]!; var reviewCopy = exported["campaignReviews"]![0]!; var invocationCopy = exported["campaignInvocations"]![0]!;
        Assert.Equal("applied", receiptCopy["status"]!.GetValue<string>());
        Assert.Equal(report.Id, receiptCopy["requestId"]!.GetValue<string>()); // opaque original provenance
        Assert.NotEqual(report.EvidenceReceipt!.Id, receiptCopy["id"]!.GetValue<string>());
        Assert.Equal(reviewCopy["id"]!.GetValue<string>(), receiptCopy["lastReviewId"]!.GetValue<string>());
        Assert.Equal(receiptCopy["id"]!.GetValue<string>(), reviewCopy["appliedEvidenceIds"]![0]!.GetValue<string>());
        Assert.Equal(reviewCopy["id"]!.GetValue<string>(), invocationCopy["operationId"]!.GetValue<string>());
        Assert.Equal(50, invocationCopy["inputTokens"]!.GetValue<int>());
        await Good<JsonElement>(await copy.PostAsJsonAsync("/api/workspaces/restore/validate", new { backup = exported }));
        using var final = host.Services.CreateScope(); var finalDb = final.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Single(await finalDb.Set<AgentRequest>().ToListAsync()); Assert.Single(await finalDb.Set<IntegrationGrant>().ToListAsync()); Assert.Empty(await finalDb.Calls.ToListAsync());

        // A tampered review cannot claim it applied a report from a foreign objective.
        exported["campaignReviews"]![0]!["appliedEvidenceIds"]![0] = Guid.NewGuid().ToString();
        Assert.Equal(HttpStatusCode.BadRequest, (await copy.PostAsJsonAsync("/api/workspaces/restore", new { backup = exported })).StatusCode);
        Assert.Equal(2, await finalDb.Workspaces.CountAsync());
    }
}
