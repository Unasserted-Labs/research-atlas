using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Atlas.Api.Campaigns;
using Atlas.Api.Context;
using Atlas.Api.Conversations;
using Atlas.Api.Data;
using Atlas.Api.Integrations;
using Atlas.Api.Knowledge;
using Atlas.Api.Research;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Atlas.Api.Tests;

public sealed class AdaptiveCampaignContextTests
{
    [Fact]
    public async Task Paused_campaign_can_change_context_profile_without_changing_objective_approvals_or_starting_calls()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var setup = await host.Setup(client);
        const string objective = "Identify the smallest useful evidence review prototype without committing to an architecture.";
        var created = await Good<CampaignDetail>(await client.PostAsJsonAsync("/api/campaigns", new CreateCampaignRequest(setup.Conversation, setup.Root, objective)));
        var activeChange = await client.PostAsJsonAsync($"/api/campaigns/{created.Campaign.Id}/budget", new CampaignBudgetChange(1, 12, 6, 8, 30, "extended"));
        Assert.Equal(HttpStatusCode.Conflict, activeChange.StatusCode);
        var paused = await Good<CampaignDetail>(await client.PostAsJsonAsync($"/api/campaigns/{created.Campaign.Id}/control", new CampaignControlRequest("pause", 1)));
        Assert.Equal("paused", paused.Campaign.Status);
        string areaId, taskId;
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            var area = new CampaignScope { CampaignId = created.Campaign.Id, NodeId = setup.Root, ObjectiveVersion = 1,
                Status = "approved", Title = "Source provenance", Description = "Inspect existing source identities.", Question = "Which identifiers need preservation?",
                Boundaries = "Use the saved provenance records.", ExpectedOutcome = "A minimal testable contract.", TasksStarted = 1 };
            var task = new CampaignTask { CampaignId = created.Campaign.Id, ScopeId = area.Id, NodeId = setup.Root, ObjectiveVersion = 1,
                Status = "completed", Title = "Saved observation", Question = "Which identifiers need preservation?", Summary = "Original IDs remain authoritative.", CompletedAt = DateTime.UtcNow };
            db.AddRange(area, task); await db.SaveChangesAsync(); areaId = area.Id; taskId = task.Id;
        }
        var changed = await Good<CampaignDetail>(await client.PostAsJsonAsync($"/api/campaigns/{created.Campaign.Id}/budget", new CampaignBudgetChange(1, 12, 6, 8, 30, "extended")));
        Assert.Equal("extended", changed.Campaign.ContextProfile); Assert.Equal("paused", changed.Campaign.Status);
        Assert.Equal(objective, changed.Campaign.Objective); Assert.Equal(1, changed.Campaign.Version);
        Assert.Equal(0, changed.Campaign.ModelCallsUsed); Assert.Equal(0, changed.Campaign.ResearchCallsUsed);
        Assert.Equal(areaId, Assert.Single(changed.Scopes).Id); Assert.Equal("approved", changed.Scopes[0].Status);
        Assert.Equal(taskId, Assert.Single(changed.Tasks).Id); Assert.Equal("completed", changed.Tasks[0].Status);
        Assert.DoesNotContain(changed.Events, e => e.Kind is "redirected" or "resumed");
        Assert.Contains(changed.Events, e => e.Kind == "budgetIncreased" && e.Summary.Contains("Resume is a separate action"));
        using var check = host.Services.CreateScope(); var database = check.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Empty(await database.Calls.ToListAsync()); Assert.Equal(0, host.Lead.Calls); Assert.Null(host.Engine.LastChat);
        var original = Assert.Single(await database.Messages.Where(m => m.ConversationId == setup.Conversation).ToListAsync());
        Assert.Equal(objective, original.Content);
    }

    [Fact]
    public async Task Long_objective_fails_balanced_preflight_before_queueing_and_extended_preserves_it_in_full()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var setup = await host.Setup(client);
        var objective = "\n  Complete objective and original requirements:\n" + new string('x', 99_900) + "\nFINAL_REQUIREMENT\n  ";
        Assert.True(objective.Length < ContextPolicy.MaxMessageCharacters);
        var request = new CreateCampaignRequest(setup.Conversation, setup.Root, objective, RequestId: "long-objective");
        var rejected = await client.PostAsJsonAsync("/api/campaigns", request);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Contains("No part of the objective was removed", await rejected.Content.ReadAsStringAsync());
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            Assert.Empty(await db.Set<ResearchCampaign>().ToListAsync()); Assert.Empty(await db.Messages.ToListAsync()); Assert.Empty(await db.Calls.ToListAsync());
        }
        await Good<Conversation>(await client.PatchAsJsonAsync($"/api/conversations/{setup.Conversation}", new UpdateConversationRequest(Title: "New chat", ContextProfile: "extended")));
        var accepted = await Good<CampaignDetail>(await client.PostAsJsonAsync("/api/campaigns", request));
        Assert.Equal("extended", accepted.Campaign.ContextProfile); Assert.Equal("queued", accepted.Campaign.Status);
        Assert.Equal(ContextPolicy.Hash(objective), ContextPolicy.Hash(accepted.Campaign.Objective));
        // A later study-chat preference does not silently change an already approved campaign's allowance.
        await Good<Conversation>(await client.PatchAsJsonAsync($"/api/conversations/{setup.Conversation}", new UpdateConversationRequest(ContextProfile: "economy")));
        var persisted = (await client.GetFromJsonAsync<CampaignDetail>($"/api/campaigns/{accepted.Campaign.Id}"))!;
        Assert.Equal("extended", persisted.Campaign.ContextProfile);
        using var check = host.Services.CreateScope(); var database = check.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Equal("Complete objective and original requirements:", (await database.Conversations.SingleAsync(c => c.Id == setup.Conversation)).Title);
        Assert.Equal(ContextPolicy.Hash(objective), ContextPolicy.Hash((await database.Messages.SingleAsync()).Content));
        Assert.Empty(await database.Calls.ToListAsync()); Assert.Equal(0, host.Lead.Calls);
    }

    [Fact]
    public async Task Approved_in_flight_task_keeps_reading_when_another_area_is_approved_but_pause_stops_continuations()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var setup = await host.Setup(client);
        var created = await Good<CampaignDetail>(await client.PostAsJsonAsync("/api/campaigns", new CreateCampaignRequest(setup.Conversation, setup.Root, "Compare the source provenance approaches.")));
        var fixture = await RunningTask(host, created.Campaign.Id, setup.Root);
        string secondArea;
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            var area = new CampaignScope { CampaignId = created.Campaign.Id, ObjectiveVersion = 1, NodeId = setup.Root,
                Title = "Contradiction handling", Description = "Review conflicting observations.", Question = "How should contradictory observations remain visible?",
                ExpectedOutcome = "A minimal contradiction handling test.", Boundaries = "Only the existing provenance topic.", TaskQuestions = ["Which contradictory observations need to be preserved?"] };
            db.Add(area); await db.SaveChangesAsync(); secondArea = area.Id;
        }
        using var readerScope = host.Services.CreateScope();
        var session = await readerScope.ServiceProvider.GetRequiredService<KnowledgeSessionFactory>().ForCampaignAsync(fixture.Campaign, fixture.Task,
            new([setup.Root], [], 0, 0, false, "", []), CancellationToken.None);
        Assert.Equal(3, session.MaximumModelRequests);
        var reviewed = await Good<CampaignDetail>(await client.PostAsJsonAsync($"/api/campaigns/{created.Campaign.Id}/scopes/{secondArea}/decision", new CampaignScopeDecision("approve")));
        Assert.Equal("queued", reviewed.Campaign.Status); Assert.Equal("running", reviewed.Tasks.Single(t => t.Id == fixture.Task.Id).Status);
        var read = await session.ExecuteAsync("list_subtopics", JsonSerializer.SerializeToElement(new { nodeId = setup.Root, offset = 0, limit = 5 }), CancellationToken.None);
        using (var json = JsonDocument.Parse(read)) Assert.True(json.RootElement.TryGetProperty("topics", out _));
        await session.ReserveContinuationAsync(CancellationToken.None);
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>(); var campaign = await db.Set<ResearchCampaign>().SingleAsync();
            Assert.Equal(3, campaign.ModelCallsUsed); Assert.Equal(2, campaign.ResearchCallsUsed); Assert.Equal(3, await db.Calls.CountAsync());
            Assert.Single(await db.Set<CampaignEvent>().Where(e => e.Kind == "contextLookup").ToListAsync());
        }
        await Good<CampaignDetail>(await client.PostAsJsonAsync($"/api/campaigns/{created.Campaign.Id}/control", new CampaignControlRequest("pause", 1)));
        var denied = await Assert.ThrowsAsync<AtlasProblem>(() => session.ReserveContinuationAsync(CancellationToken.None)); Assert.Equal(409, denied.Status);
        using var check = host.Services.CreateScope(); var database = check.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Equal(3, await database.Calls.CountAsync()); Assert.Equal("paused", (await database.Set<ResearchCampaign>().SingleAsync()).Status);
        Assert.Equal(0, host.Lead.Calls); Assert.Null(host.Engine.LastChat);
    }

    [Fact]
    public async Task Task_lookup_reservations_preserve_the_final_synthesis_call_and_never_exceed_research_allowance()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var setup = await host.Setup(client);
        var created = await Good<CampaignDetail>(await client.PostAsJsonAsync("/api/campaigns", new CreateCampaignRequest(setup.Conversation, setup.Root,
            "Resolve one evidence identity uncertainty.", new(4, 2, 3, 30))));
        var fixture = await RunningTask(host, created.Campaign.Id, setup.Root);
        using var readerScope = host.Services.CreateScope();
        var session = await readerScope.ServiceProvider.GetRequiredService<KnowledgeSessionFactory>().ForCampaignAsync(fixture.Campaign, fixture.Task,
            new([setup.Root], [], 0, 0, false, "", []), CancellationToken.None);
        Assert.Equal(2, session.MaximumModelRequests);
        await session.ReserveContinuationAsync(CancellationToken.None);
        var denied = await Assert.ThrowsAsync<AtlasProblem>(() => session.ReserveContinuationAsync(CancellationToken.None)); Assert.Equal(409, denied.Status);
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>(); var campaign = await db.Set<ResearchCampaign>().SingleAsync();
        Assert.Equal(3, campaign.ModelCallsUsed); Assert.Equal(4, campaign.MaxModelCalls);
        Assert.Equal(2, campaign.ResearchCallsUsed); Assert.Equal(campaign.MaxResearchCalls, campaign.ResearchCallsUsed);
        Assert.Equal(3, await db.Calls.CountAsync()); Assert.Single(await db.Calls.Where(c => c.Kind == "campaignContextLookup").ToListAsync());
        Assert.Equal("running", (await db.Set<CampaignTask>().SingleAsync()).Status); Assert.Equal(0, host.Lead.Calls);
    }

    [Fact]
    public async Task Agent_objective_requires_a_fitting_reviewable_profile_before_entering_the_approval_inbox()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient(); var (_, root) = await host.SetupAsync(owner);
        var grant = await host.GrantAsync(owner, root, "read", "requestResearch"); using var agent = IntegrationTestHost.Agent(grant.Url, grant.Token);
        var objective = "\nComplete research objective:\n" + new string('x', 99_900) + "\nFINAL_CONSTRAINT\n  ";
        var input = new AgentCampaignRequest("large-reviewed-objective", null, "Evidence provenance investigation", objective, new(6, 3, 4, 10), "balanced");
        Assert.Equal(HttpStatusCode.BadRequest, (await agent.PostAsJsonAsync("/agent/v1/campaigns", input)).StatusCode);
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            Assert.Empty(await db.Set<AgentRequest>().ToListAsync()); Assert.Empty(await db.Set<ResearchCampaign>().ToListAsync());
            Assert.Empty(await db.Conversations.ToListAsync()); Assert.Empty(await db.Calls.ToListAsync());
        }
        var pending = await Good<AgentRequestDetail>(await agent.PostAsJsonAsync("/agent/v1/campaigns", input with { ContextProfile = "extended" }));
        Assert.Equal("pendingReview", pending.Status); Assert.Null(pending.CampaignId);
        var review = (await owner.GetFromJsonAsync<JsonElement>($"/api/integrations/requests/{pending.Id}"));
        Assert.Equal("extended", review.GetProperty("payload").GetProperty("contextProfile").GetString());
        Assert.Equal(ContextPolicy.Hash(objective), ContextPolicy.Hash(review.GetProperty("payload").GetProperty("objective").GetString()!));
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            Assert.Single(await db.Set<AgentRequest>().ToListAsync()); Assert.Empty(await db.Set<ResearchCampaign>().ToListAsync()); Assert.Empty(await db.Calls.ToListAsync());
        }
        var accepted = await Good<AgentRequestDetail>(await owner.PostAsJsonAsync($"/api/integrations/requests/{pending.Id}/decision", new ReviewAgentRequest(true)));
        Assert.Equal("queued", accepted.Status); Assert.NotNull(accepted.CampaignId);
        using var check = host.Services.CreateScope(); var database = check.ServiceProvider.GetRequiredService<AtlasDb>();
        var campaign = await database.Set<ResearchCampaign>().SingleAsync(); var conversation = await database.Conversations.SingleAsync();
        Assert.Equal("extended", campaign.ContextProfile); Assert.Equal("extended", conversation.ContextProfile);
        Assert.Equal(ContextPolicy.Hash(objective), ContextPolicy.Hash(campaign.Objective));
        Assert.Equal(ContextPolicy.Hash(objective), ContextPolicy.Hash((await database.Messages.SingleAsync()).Content));
        Assert.Empty(await database.Calls.ToListAsync()); Assert.Empty(await database.Set<CampaignTask>().ToListAsync());
    }

    private static async Task<(ResearchCampaign Campaign, CampaignTask Task)> RunningTask(CampaignHost host, string campaignId, string root)
    {
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        var campaign = await db.Set<ResearchCampaign>().SingleAsync(c => c.Id == campaignId);
        campaign.Status = "running"; campaign.Phase = "researching"; campaign.ModelCallsUsed = 2; campaign.ResearchCallsUsed = 1;
        var area = new CampaignScope { CampaignId = campaignId, ObjectiveVersion = 1, NodeId = root, Status = "approved", TasksStarted = 1,
            Title = "Source provenance", Description = "Examine original evidence identities.", Question = "Which identifiers should be retained?",
            Boundaries = "Stay within source provenance.", ExpectedOutcome = "A small testable preservation rule." };
        var task = new CampaignTask { CampaignId = campaignId, ScopeId = area.Id, NodeId = root, ObjectiveVersion = 1,
            Status = "running", Title = "Inspect original evidence", Question = "Which identifiers should be retained?", StartedAt = DateTime.UtcNow };
        db.AddRange(area, task);
        db.Calls.AddRange(new ModelCall { NodeId = root, BudgetRootId = root, Kind = "campaignPlanning" }, new ModelCall { NodeId = root, BudgetRootId = root, Kind = "campaignResearch" });
        await db.SaveChangesAsync();
        return (campaign, task);
    }
    private static async Task<T> Good<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }
}
