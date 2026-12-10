using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Atlas.Api.Campaigns;
using Atlas.Api.Conversations;
using Atlas.Api.Data;
using Atlas.Api.Research;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Atlas.Api.Tests;

public sealed class CampaignConversationTests
{
    private static async Task<T> Success<T>(HttpResponseMessage response)
    { Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync()); return (await response.Content.ReadFromJsonAsync<T>())!; }
    private static async Task<CampaignDetail> Start(HttpClient client, string conversation, string root) =>
        await Success<CampaignDetail>(await client.PostAsJsonAsync("/api/campaigns", new CreateCampaignRequest(conversation, root, "Choose a testable evidence retention design.")));

    [Fact]
    public async Task Canonical_linked_and_area_discussion_chats_explain_saved_state_without_legacy_research_and_export_real_refs()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var setup = await host.Setup(client);
        var campaign = (await Start(client, setup.Conversation, setup.Root)).Campaign;
        var linked = await Success<Conversation>(await client.PostAsJsonAsync("/api/conversations", new CreateConversationRequest(Mode: "research", ScopeNodeIds: [setup.Root])));
        var unrelated = await Success<Conversation>(await client.PostAsJsonAsync("/api/conversations", new CreateConversationRequest(Mode: "research", ScopeNodeIds: [setup.Root])));
        var unrelatedCampaign = (await Start(client, unrelated.Id, setup.Root)).Campaign;
        CampaignScope area, elsewhere;
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            var saved = await db.Set<ResearchCampaign>().SingleAsync(c => c.Id == campaign.Id);
            saved.Status = "awaitingApproval"; saved.Summary = "SAVED_CAMPAIGN_SUMMARY"; saved.PrototypeBrief = "SAVED_PROTOTYPE_BRIEF";
            saved.OpenQuestions = ["SAVED_OPEN_QUESTION"];
            area = new() { CampaignId = campaign.Id, ObjectiveVersion = 1, NodeId = setup.Root, Title = "Evidence identity", Description = "Saved reason for this research area.",
                Question = "Which identity invariants must survive?", ExpectedOutcome = "A minimal test plan.", Boundaries = "Only citation identity and storage.", TaskQuestions = ["Measure identity retention."], CreatedAt = DateTime.UtcNow.AddHours(-8) };
            elsewhere = new() { CampaignId = unrelatedCampaign.Id, ObjectiveVersion = 1, NodeId = setup.Root, Title = "UNRELATED_CAMPAIGN_SCOPE", Question = "An unrelated question" };
            db.AddRange(area, elsewhere); await db.SaveChangesAsync();
        }
        await Success<CampaignDetail>(await client.PostAsJsonAsync($"/api/campaigns/{campaign.Id}/conversations", new LinkCampaignConversation(linked.Id)));
        var discussion = await Success<Conversation>(await client.PostAsJsonAsync($"/api/campaigns/{campaign.Id}/scopes/{area.Id}/discussion", new { }));
        host.Engine.ChatHandler = (_, _) => Task.FromResult(new ChatOutput("The saved area explains the remaining uncertainty.", [],
            [new("Unauthorized", "Do extra research?", "Must be discarded")], [], [area.Id, elsewhere.Id, "invented-scope", area.Id]));
        foreach (var conversationId in new[] { setup.Conversation, linked.Id, discussion.Id })
        {
            var reply = await Success<JsonElement>(await client.PostAsJsonAsync($"/api/conversations/{conversationId}/messages", new MessageRequest("What needs approval and why?")));
            var input = host.Engine.LastChat!;
            Assert.Equal("ask", input.Mode); Assert.Contains(campaign.Objective, input.Context);
            Assert.Contains("SAVED_CAMPAIGN_SUMMARY", input.Context); Assert.Contains("SAVED_PROTOTYPE_BRIEF", input.Context); Assert.Contains("SAVED_OPEN_QUESTION", input.Context);
            Assert.Contains($"CAMPAIGN SCOPE [{area.Id}]", input.Context); Assert.Contains("Status: pending", input.Context); Assert.Contains(area.CreatedAt.ToString("yyyy-MM-ddTHH:mm:ss"), input.Context);
            Assert.DoesNotContain("UNRELATED_CAMPAIGN_SCOPE", input.Context);
            Assert.Equal(area.Id, Assert.Single(reply.GetProperty("assistant").GetProperty("campaignScopeIds").EnumerateArray()).GetString());
            Assert.Empty(reply.GetProperty("assistant").GetProperty("proposalIds").EnumerateArray());
        }
        Assert.Equal("research", (await client.GetFromJsonAsync<Conversation>($"/api/conversations/{linked.Id}"))!.Mode);
        var export = await client.GetFromJsonAsync<JsonElement>($"/api/conversations/{linked.Id}/export?format=json");
        Assert.Equal(area.Id, Assert.Single(export.GetProperty("campaignScopes").EnumerateArray()).GetProperty("id").GetString());
        var markdown = await client.GetStringAsync($"/api/conversations/{linked.Id}/export?format=md");
        Assert.Contains("Referenced campaign areas", markdown); Assert.Contains(area.Id, markdown); Assert.Contains(area.Description, markdown);
        using var check = host.Services.CreateScope(); var database = check.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Empty(await database.Proposals.ToListAsync()); Assert.Empty(await database.ResearchGoals.ToListAsync()); Assert.Empty(await database.Jobs.ToListAsync());
        Assert.Empty(await database.Set<CampaignTask>().ToListAsync()); Assert.Equal("pending", (await database.Set<CampaignScope>().SingleAsync(s => s.Id == area.Id)).Status);
    }

    [Fact]
    public async Task Active_campaign_blocks_scope_and_archive_changes_but_allows_Ask_and_paused_narrowing_preserves_campaign_grants()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var setup = await host.Setup(client);
        var child = await AtlasFactory.CreateAsync(client, setup.Root, "Citation identity");
        var campaign = (await Start(client, setup.Conversation, setup.Root)).Campaign;
        var linked = await Success<Conversation>(await client.PostAsJsonAsync("/api/conversations", new CreateConversationRequest(Mode: "research", ScopeNodeIds: [setup.Root])));
        await Success<CampaignDetail>(await client.PostAsJsonAsync($"/api/campaigns/{campaign.Id}/conversations", new LinkCampaignConversation(linked.Id)));
        string scopeId;
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            var stored = await db.Set<ResearchCampaign>().SingleAsync(c => c.Id == campaign.Id); stored.Summary = "BROADER_CAMPAIGN_PRIVATE_SUMMARY";
            var area = new CampaignScope { CampaignId = campaign.Id, ObjectiveVersion = 1, NodeId = child, Title = "Citation identity", Status = "approved", Description = "Scoped explanation.", Question = "What identity is required?", Boundaries = "Only this area.", MaxTasks = 2 };
            db.Add(area); await db.SaveChangesAsync(); scopeId = area.Id;
        }
        var discussion = await Success<Conversation>(await client.PostAsJsonAsync($"/api/campaigns/{campaign.Id}/scopes/{scopeId}/discussion", new { }));
        foreach (var id in new[] { setup.Conversation, linked.Id, discussion.Id })
            Assert.Equal(HttpStatusCode.Conflict, (await client.PatchAsJsonAsync($"/api/conversations/{id}", new UpdateConversationRequest(Archived: true))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PatchAsJsonAsync($"/api/conversations/{linked.Id}", new UpdateConversationRequest(ScopeNodeIds: [child]))).StatusCode);
        await Success<Conversation>(await client.PatchAsJsonAsync($"/api/conversations/{setup.Conversation}", new UpdateConversationRequest(Mode: "ask")));
        Assert.Equal("queued", (await client.GetFromJsonAsync<CampaignDetail>($"/api/campaigns/{campaign.Id}"))!.Campaign.Status);
        await Success<CampaignDetail>(await client.PostAsJsonAsync($"/api/campaigns/{campaign.Id}/control", new CampaignControlRequest("pause", 1)));
        await Success<Conversation>(await client.PatchAsJsonAsync($"/api/conversations/{linked.Id}", new UpdateConversationRequest(ScopeNodeIds: [child])));
        host.Engine.ChatHandler = (input, _) =>
        {
            Assert.Equal("ask", input.Mode); Assert.DoesNotContain("BROADER_CAMPAIGN_PRIVATE_SUMMARY", input.Context);
            Assert.Contains("Scoped explanation", input.Context); Assert.Contains("Status: paused", input.Context);
            return Task.FromResult(new ChatOutput("Only this area's saved information is included.", [], [], [], [scopeId]));
        };
        await Success<JsonElement>(await client.PostAsJsonAsync($"/api/conversations/{linked.Id}/messages", new MessageRequest("Explain the approved area")));
        var after = (await client.GetFromJsonAsync<CampaignDetail>($"/api/campaigns/{campaign.Id}"))!;
        Assert.Equal(setup.Root, after.Campaign.ScopeNodeId); Assert.Equal("paused", after.Campaign.Status);
        var approved = Assert.Single(after.Scopes); Assert.Equal("approved", approved.Status); Assert.Equal(child, approved.NodeId); Assert.Equal(2, approved.MaxTasks);
        await Success<Conversation>(await client.PatchAsJsonAsync($"/api/conversations/{linked.Id}", new UpdateConversationRequest(Archived: true)));
    }

    [Fact]
    public async Task Creating_campaign_while_a_research_reply_is_in_flight_discards_legacy_proposals_at_commit()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var setup = await host.Setup(client);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Engine.ChatHandler = async (input, ct) =>
        {
            Assert.Equal("research", input.Mode); entered.TrySetResult(); await finish.Task.WaitAsync(ct);
            return new("A response generated before a campaign existed.", [], [new("Stale work", "Must not become a proposal", "An active campaign owns the work")]);
        };
        var pending = client.PostAsJsonAsync($"/api/conversations/{setup.Conversation}/messages", new MessageRequest("Investigate evidence storage"));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try { await Start(client, setup.Conversation, setup.Root); }
        finally { finish.TrySetResult(); }
        var reply = await Success<JsonElement>(await pending);
        Assert.Empty(reply.GetProperty("assistant").GetProperty("proposalIds").EnumerateArray());
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Empty(await db.Proposals.ToListAsync()); Assert.Empty(await db.ResearchGoals.ToListAsync()); Assert.Empty(await db.Jobs.ToListAsync());
        Assert.Single(await db.Set<ResearchCampaign>().ToListAsync()); Assert.Empty(await db.Set<CampaignTask>().ToListAsync());
    }
}
