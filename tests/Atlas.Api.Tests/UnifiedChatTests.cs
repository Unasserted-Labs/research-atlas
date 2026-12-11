using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Atlas.Api.Backups;
using Atlas.Api.Campaigns;
using Atlas.Api.Conversations;
using Atlas.Api.Data;
using Atlas.Api.Research;
using Atlas.Api.Settings;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Atlas.Api.Tests;

public sealed class UnifiedChatTests
{
    [Fact]
    public async Task Clear_research_request_starts_once_from_ask_preserving_the_full_objective_and_global_defaults()
    {
        using var host = new UnifiedHost(); var (root, conversation) = await host.SetupAsync();
        var defaults = (await host.Client.GetFromJsonAsync<GlobalPreferences>("/api/settings"))!;
        var objective = "Research how a research archive can preserve citation identity.\n\n"
            + string.Concat(Enumerable.Repeat("Compare competing methods. Retain uncertainty and prototype success criteria.\n", 180))
            + "\nDo not commit to a storage design before testing restore behavior. EXACT_OBJECTIVE_END";
        var request = new MessageRequest(objective, RequestId: "start-from-chat", Unified: true);
        var first = await Good<Reply>(await host.Client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/messages", request));
        var repeated = await Good<Reply>(await host.Client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/messages", request));
        Assert.Equal(first.User.Id, repeated.User.Id); Assert.Equal(first.Assistant.Id, repeated.Assistant.Id);
        Assert.Equal(objective, first.User.Content); Assert.Equal("applied", first.Assistant.ResearchAction?.Status);
        Assert.Equal("startResearch", first.Assistant.ResearchAction?.Kind);
        var campaign = Assert.Single((await host.Client.GetFromJsonAsync<ResearchCampaign[]>("/api/campaigns"))!);
        Assert.Equal(objective, campaign.Objective); Assert.Equal(root, campaign.ScopeNodeId);
        Assert.Equal(conversation.Id, campaign.ConversationId); Assert.Equal("queued", campaign.Status);
        Assert.Equal(campaign.Id, first.Assistant.ResearchAction!.ResultCampaignId);
        AssertLimits(defaults.Research, campaign);
        Assert.Equal("ask", (await host.Client.GetFromJsonAsync<Conversation>($"/api/conversations/{conversation.Id}"))!.Mode);
        Assert.Null(host.Engine.LastChat);
        Assert.Equal(HttpStatusCode.Conflict, (await host.Client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/messages",
            request with { Content = "Research how an entirely different approach would work." })).StatusCode);
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Equal(2, await db.Messages.CountAsync(m => m.ConversationId == conversation.Id));
        Assert.Single(await db.Set<ResearchCampaign>().ToListAsync());
        Assert.Empty(await db.Proposals.ToListAsync()); Assert.Empty(await db.Jobs.ToListAsync());
        Assert.Empty(await db.Calls.ToListAsync()); Assert.Equal(1, await db.Nodes.CountAsync());
    }

    [Fact]
    public async Task Ordinary_unified_discussion_never_creates_work_even_when_a_legacy_research_chat_model_returns_proposals()
    {
        using var host = new UnifiedHost(); var (_, conversation) = await host.SetupAsync("research");
        host.Engine.ChatHandler = (_, _) => Task.FromResult(new ChatOutput("The experiment remains inconclusive.", [],
            [new("Unrequested research", "Investigate every numerical method?", "A model suggestion is not authorization.")]));
        var answer = await Send(host.Client, conversation.Id, "What did our last experiment establish?");
        Assert.Equal("ask", host.Engine.LastChat!.Mode); Assert.True(host.Engine.LastChat.Unified);
        Assert.Equal("research", (await host.Client.GetFromJsonAsync<Conversation>($"/api/conversations/{conversation.Id}"))!.Mode);
        Assert.Null(answer.Assistant.ResearchAction); Assert.Empty(answer.Assistant.ProposalIds);
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Empty(await db.Set<ResearchCampaign>().ToListAsync()); Assert.Empty(await db.Proposals.ToListAsync());
        Assert.Empty(await db.Jobs.ToListAsync()); Assert.Empty(await db.ResearchGoals.ToListAsync());
        Assert.Single(await db.Calls.ToListAsync()); Assert.Equal(1, await db.Nodes.CountAsync());
    }

    [Fact]
    public async Task Model_suggestion_is_a_pending_action_until_the_owner_executes_it_and_double_clicks_are_idempotent()
    {
        using var host = new UnifiedHost(); var (_, conversation) = await host.SetupAsync();
        host.Engine.ChatHandler = (_, _) => Task.FromResult(new ChatOutput("We could investigate this gap.", [])
            { ResearchAction = new("startResearch") });
        const string question = "Which uncertainties should we investigate before choosing a representation?";
        var reply = await Send(host.Client, conversation.Id, question);
        Assert.Equal("pending", reply.Assistant.ResearchAction?.Status);
        Assert.Equal(question, reply.Assistant.ResearchAction?.Objective);
        Assert.Empty((await host.Client.GetFromJsonAsync<ResearchCampaign[]>("/api/campaigns"))!);
        var first = await Apply(host.Client, conversation.Id, reply.Assistant.Id);
        var repeated = await Apply(host.Client, conversation.Id, reply.Assistant.Id);
        Assert.False(first.Reused); Assert.True(repeated.Reused); Assert.NotNull(first.Research);
        Assert.Equal(first.Research!.Campaign.Id, repeated.Research!.Campaign.Id);
        Assert.Equal(question, first.Research.Campaign.Objective);
        Assert.Equal("applied", repeated.Message.ResearchAction?.Status);
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Single(await db.Set<ResearchCampaign>().ToListAsync());
        Assert.Single(await db.Messages.Where(m => m.ReplyToMessageId == reply.Assistant.Id).ToListAsync());
        Assert.Single(await db.Calls.ToListAsync()); Assert.Empty(await db.Jobs.ToListAsync());
        Assert.Empty(await db.Proposals.ToListAsync());
    }

    [Fact]
    public async Task A_side_chat_keeps_even_a_clear_research_request_as_a_discussion_until_explicit_action()
    {
        using var host = new UnifiedHost(); var (_, parent) = await host.SetupAsync();
        var child = await Good<Conversation>(await host.Client.PostAsJsonAsync($"/api/conversations/{parent.Id}/branches",
            new BranchConversationRequest("Understand citation methods")));
        host.Engine.ChatHandler = (_, _) => Task.FromResult(new ChatOutput("Here is what that investigation would clarify.", [],
            [new("Unexpected proposal", "Start another topic?", "Must not be queued from a side discussion.")])
            { ResearchAction = new("startResearch") });
        var answer = await Send(host.Client, child.Id, "Research how citation matching behaves across document boundaries.");
        Assert.Equal(child.Id, host.Engine.LastChat!.ConversationId); Assert.Equal("ask", host.Engine.LastChat.Mode);
        Assert.Equal("pending", answer.Assistant.ResearchAction?.Status); Assert.Empty(answer.Assistant.ProposalIds);
        Assert.Empty((await host.Client.GetFromJsonAsync<ResearchCampaign[]>("/api/campaigns"))!);
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Equal(parent.Id, (await db.Conversations.SingleAsync(c => c.Id == child.Id)).ParentConversationId);
        Assert.Empty(await db.Jobs.ToListAsync()); Assert.Empty(await db.Proposals.ToListAsync());
        Assert.Equal(1, await db.Nodes.CountAsync());
    }

    [Fact]
    public async Task Pause_and_resume_keep_evidence_and_area_allowances_while_applying_current_global_ceilings()
    {
        using var host = new UnifiedHost(); var (root, conversation) = await host.SetupAsync();
        var started = await Send(host.Client, conversation.Id, "Research how citation identifiers can survive repeated export and restore.");
        var campaignId = started.Assistant.ResearchAction!.ResultCampaignId!;
        string areaId, taskId, findingId;
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            var campaign = await db.Set<ResearchCampaign>().SingleAsync(c => c.Id == campaignId);
            campaign.ModelCallsUsed = 8; campaign.ResearchCallsUsed = 4; campaign.TasksCompleted = 1;
            var area = new CampaignScope { CampaignId = campaignId, ObjectiveVersion = campaign.Version,
                NodeId = root, Title = "Citation retention", Description = "Test identifier retention rules.", Question = "What fails first?",
                Boundaries = "Citation retention only; do not broaden to source quality scoring.", ExpectedOutcome = "A falsifiable prototype.",
                TaskQuestions = ["Does restoring an export preserve citation identity?"], Status = "approved", MaxTasks = 3, TasksStarted = 1 };
            var finding = new Finding { NodeId = root, Text = "Restoring an export exposes an identifier mismatch.", Kind = "observation" };
            var task = new CampaignTask { CampaignId = campaignId, ScopeId = area.Id, ObjectiveVersion = campaign.Version,
                NodeId = root, Title = "Restore round trip", Question = area.TaskQuestions[0], Status = "completed",
                Summary = "Identifier retention was measured, not yet complete provenance recovery.", FindingIds = [finding.Id] };
            db.AddRange(area, finding, task); await db.SaveChangesAsync();
            areaId = area.Id; taskId = task.Id; findingId = finding.Id;
        }
        var paused = await Send(host.Client, conversation.Id, "Pause research.");
        Assert.Equal("applied", paused.Assistant.ResearchAction?.Status);
        var before = (await host.Client.GetFromJsonAsync<CampaignDetail>($"/api/campaigns/{campaignId}"))!;
        Assert.Equal("paused", before.Campaign.Status);
        var current = (await host.Client.GetFromJsonAsync<GlobalPreferences>("/api/settings"))!;
        var limits = current.Research with { MaxModelCalls = 24, MaxResearchCalls = 16, MaxTasks = 20, MaxDurationMinutes = 90,
            EnableModelCallLimit = true, EnableResearchCallLimit = true, EnableTaskLimit = true, EnableDurationLimit = true };
        var saved = await Good<GlobalPreferences>(await host.Client.PatchAsJsonAsync("/api/settings", new GlobalSettingsChange(current.Version, Research: limits)));
        var unchanged = (await host.Client.GetFromJsonAsync<CampaignDetail>($"/api/campaigns/{campaignId}"))!;
        Assert.Equal("paused", unchanged.Campaign.Status); Assert.Equal(limits.MaxModelCalls, unchanged.Campaign.MaxModelCalls);
        Assert.Equal(before.Events.Count, unchanged.Events.Count); Assert.Null(unchanged.Campaign.ActiveSince);
        Assert.Equal("completed", Assert.Single(unchanged.Tasks).Status);
        var resumed = await Send(host.Client, conversation.Id, "Resume research.");
        Assert.Equal(campaignId, resumed.Assistant.ResearchAction?.ResultCampaignId);
        var after = (await host.Client.GetFromJsonAsync<CampaignDetail>($"/api/campaigns/{campaignId}"))!;
        Assert.Equal("queued", after.Campaign.Status); Assert.Equal(before.Campaign.Objective, after.Campaign.Objective);
        Assert.Equal(before.Campaign.Version, after.Campaign.Version); Assert.Equal(root, after.Campaign.ScopeNodeId);
        AssertLimits(limits, after.Campaign); Assert.Equal(8, after.Campaign.ModelCallsUsed); Assert.Equal(4, after.Campaign.ResearchCallsUsed);
        var approved = Assert.Single(after.Scopes); Assert.Equal(areaId, approved.Id); Assert.Equal("approved", approved.Status);
        Assert.Equal(before.Scopes[0].Boundaries, approved.Boundaries); Assert.Equal(before.Scopes[0].MaxTasks, approved.MaxTasks);
        Assert.Equal(taskId, Assert.Single(after.Tasks).Id); Assert.Equal([findingId], after.Tasks[0].FindingIds);
        Assert.Null(host.Engine.LastChat);
        await Send(host.Client, conversation.Id, "Pause research.");
        await Good<GlobalPreferences>(await host.Client.PatchAsJsonAsync("/api/settings", new GlobalSettingsChange(saved.Version,
            Research: limits with { MaxModelCalls = 9, MaxResearchCalls = 7 })));
        Assert.Equal(HttpStatusCode.Conflict, (await host.Client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/messages",
            new MessageRequest("Resume research.", RequestId: "ceiling-reached", Unified: true))).StatusCode);
        Assert.Equal("paused", (await host.Client.GetFromJsonAsync<CampaignDetail>($"/api/campaigns/{campaignId}"))!.Campaign.Status);
        using var check = host.Services.CreateScope(); var database = check.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Equal("Restoring an export exposes an identifier mismatch.", (await database.Findings.SingleAsync(f => f.Id == findingId)).Text);
        Assert.Empty(await database.Calls.ToListAsync()); Assert.Empty(await database.Jobs.ToListAsync());
        Assert.Single(await database.Set<ResearchCampaign>().ToListAsync());
    }

    [Fact]
    public async Task Pending_actions_cannot_apply_after_the_chat_scope_or_research_objective_changes()
    {
        using var host = new UnifiedHost(); var (root, main) = await host.SetupAsync();
        var narrower = await AtlasFactory.CreateAsync(host.Client, root, "Document boundaries");
        var scoped = await Good<Conversation>(await host.Client.PostAsJsonAsync("/api/conversations",
            new CreateConversationRequest("Scope changes", ScopeNodeIds: [root])));
        host.Engine.ChatHandler = (_, _) => Task.FromResult(new ChatOutput("A research investigation could answer this.", [])
            { ResearchAction = new("startResearch") });
        var oldScopeAction = await Send(host.Client, scoped.Id, "What are the unknowns across the whole research archive?");
        await Good<Conversation>(await host.Client.PatchAsJsonAsync($"/api/conversations/{scoped.Id}", new UpdateConversationRequest(ScopeNodeIds: [narrower])));
        Assert.Equal(HttpStatusCode.Conflict, (await host.Client.PostAsJsonAsync(ActionUrl(scoped.Id, oldScopeAction.Assistant.Id), new ChatActionRequest())).StatusCode);
        Assert.Empty((await host.Client.GetFromJsonAsync<ResearchCampaign[]>("/api/campaigns"))!);
        var start = await Send(host.Client, main.Id, "Research how evidence records preserve source provenance.");
        host.Engine.ChatHandler = (_, _) => Task.FromResult(new ChatOutput("We could pause while reviewing this uncertainty.", [])
            { ResearchAction = new("pauseResearch") });
        var oldObjectiveAction = await Send(host.Client, main.Id, "Should we reconsider what we are testing?");
        Assert.Equal(1, oldObjectiveAction.Assistant.ResearchAction?.ExpectedVersion);
        const string revisedObjective = "Compare citation retention designs through small restore prototypes.";
        await Send(host.Client, main.Id, "/redirect " + revisedObjective);
        Assert.Equal(HttpStatusCode.Conflict, (await host.Client.PostAsJsonAsync(ActionUrl(main.Id, oldObjectiveAction.Assistant.Id), new ChatActionRequest())).StatusCode);
        var remaining = Assert.Single((await host.Client.GetFromJsonAsync<ResearchCampaign[]>("/api/campaigns"))!);
        Assert.Equal(start.Assistant.ResearchAction!.ResultCampaignId, remaining.Id);
        Assert.Equal(2, remaining.Version); Assert.Equal(revisedObjective, remaining.Objective); Assert.Equal("queued", remaining.Status);
    }

    [Fact]
    public async Task Restored_action_cards_are_historical_and_cannot_restart_research()
    {
        using var host = new UnifiedHost(); var (root, conversation) = await host.SetupAsync();
        var started = await Send(host.Client, conversation.Id, "Research how imported documents can retain stable source references.");
        var pending = await Send(host.Client, conversation.Id, "Research how citations remain connected when topics are reorganized.");
        Assert.Equal("redirectResearch", pending.Assistant.ResearchAction?.Kind);
        Assert.Equal("pending", pending.Assistant.ResearchAction?.Status);
        var backup = (await host.Client.GetFromJsonAsync<JsonObject>("/api/export"))!;
        var restored = await Good<BackupRestoreResult>(await host.Client.PostAsJsonAsync("/api/workspaces/restore", new { backup, name = "Restored research" }));
        host.Client.DefaultRequestHeaders.Add("X-Atlas-Workspace", restored.Workspace.Id);
        var restoredChat = Assert.Single((await host.Client.GetFromJsonAsync<Conversation[]>("/api/conversations"))!, c => c.Title == conversation.Title);
        var messages = (await host.Client.GetFromJsonAsync<ChatMessage[]>($"/api/conversations/{restoredChat.Id}/messages"))!;
        var restoredAction = Assert.Single(messages, m => m.ResearchAction?.Kind == "redirectResearch");
        Assert.NotEqual(pending.Assistant.Id, restoredAction.Id); Assert.Equal("dismissed", restoredAction.ResearchAction!.Status);
        Assert.Equal(restored.Workspace.RootNodeId, restoredAction.ResearchAction.ScopeNodeId);
        Assert.NotEqual(root, restoredAction.ResearchAction.ScopeNodeId);
        var restoredCampaign = Assert.Single((await host.Client.GetFromJsonAsync<ResearchCampaign[]>("/api/campaigns"))!);
        Assert.Equal("paused", restoredCampaign.Status); Assert.Equal(restoredCampaign.Id, restoredAction.ResearchAction.CampaignId);
        Assert.NotEqual(started.Assistant.ResearchAction!.ResultCampaignId, restoredCampaign.Id);
        var restoredStart = Assert.Single(messages, m => m.ResearchAction?.Kind == "startResearch");
        Assert.Equal(restoredCampaign.Id, restoredStart.ResearchAction!.ResultCampaignId);
        Assert.Equal(HttpStatusCode.Conflict, (await host.Client.PostAsJsonAsync(ActionUrl(restoredChat.Id, restoredAction.Id), new ChatActionRequest())).StatusCode);
        Assert.Equal("paused", (await host.Client.GetFromJsonAsync<CampaignDetail>($"/api/campaigns/{restoredCampaign.Id}"))!.Campaign.Status);
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Equal("pending", (await db.Messages.SingleAsync(m => m.Id == pending.Assistant.Id)).ResearchAction!.Status);
        Assert.Empty(await db.Calls.ToListAsync()); Assert.Empty(await db.Jobs.ToListAsync());
        Assert.Empty(await db.Set<CampaignTask>().ToListAsync()); Assert.Equal(2, await db.Set<ResearchCampaign>().CountAsync());
    }

    [Fact]
    public async Task Chat_controls_choose_live_research_over_newer_history_but_never_guess_between_multiple_live_campaigns()
    {
        using var host = new UnifiedHost(); var (root, conversation) = await host.SetupAsync("research");
        var active = await Post<CampaignDetail>(host.Client, "/api/campaigns",
            new CreateCampaignRequest(conversation.Id, root, "Compare citation retention methods."));
        var stopped = await Post<CampaignDetail>(host.Client, "/api/campaigns",
            new CreateCampaignRequest(conversation.Id, root, "A later investigation that the owner cancelled."));
        await Post<CampaignDetail>(host.Client, $"/api/campaigns/{stopped.Campaign.Id}/control", new CampaignControlRequest("cancel", 1));
        var paused = await Send(host.Client, conversation.Id, "Pause research.");
        Assert.Equal(active.Campaign.Id, paused.Assistant.ResearchAction?.ResultCampaignId);
        Assert.Equal("paused", (await host.Client.GetFromJsonAsync<CampaignDetail>($"/api/campaigns/{active.Campaign.Id}"))!.Campaign.Status);
        Assert.Equal("cancelled", (await host.Client.GetFromJsonAsync<CampaignDetail>($"/api/campaigns/{stopped.Campaign.Id}"))!.Campaign.Status);
        await Send(host.Client, conversation.Id, "Resume research.");
        var another = await Post<CampaignDetail>(host.Client, "/api/campaigns",
            new CreateCampaignRequest(conversation.Id, root, "Compare evidence quality scoring independently."));
        Assert.Equal(HttpStatusCode.Conflict, (await host.Client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/messages",
            new MessageRequest("Pause research.", RequestId: "ambiguous-control", Unified: true))).StatusCode);
        host.Engine.ChatHandler = (_, _) => Task.FromResult(new ChatOutput("We have separate citation and evidence quality investigations.", [])
            { ResearchAction = new("pauseResearch") });
        var discussion = await Send(host.Client, conversation.Id, "What are our investigations about?");
        Assert.Equal("We have separate citation and evidence quality investigations.", discussion.Assistant.Content);
        Assert.Null(discussion.Assistant.ResearchAction);
        Assert.Equal("queued", (await host.Client.GetFromJsonAsync<CampaignDetail>($"/api/campaigns/{active.Campaign.Id}"))!.Campaign.Status);
        Assert.Equal("queued", (await host.Client.GetFromJsonAsync<CampaignDetail>($"/api/campaigns/{another.Campaign.Id}"))!.Campaign.Status);
        Assert.Equal(3, (await host.Client.GetFromJsonAsync<ResearchCampaign[]>("/api/campaigns"))!.Length);
    }

    [Fact]
    public async Task A_model_answer_cannot_attach_an_action_to_research_redirected_while_the_answer_was_in_flight()
    {
        using var host = new UnifiedHost(); var (_, conversation) = await host.SetupAsync();
        var started = await Send(host.Client, conversation.Id, "Research how document boundaries can preserve source associations.");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource<ChatOutput>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Engine.ChatHandler = (_, _) => { entered.TrySetResult(); return finish.Task; };
        var pending = Send(host.Client, conversation.Id, "Would it help to pause and reconsider the current investigation?");
        var obsoleteAnswer = new ChatOutput("The original citation investigation could be paused.", []) { ResearchAction = new("pauseResearch") };
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            const string newObjective = "Evaluate source deduplication through a minimal prototype.";
            await Send(host.Client, conversation.Id, "/redirect " + newObjective);
            finish.TrySetResult(obsoleteAnswer);
            var response = await pending;
            Assert.Equal(obsoleteAnswer.Content, response.Assistant.Content); Assert.Null(response.Assistant.ResearchAction);
            var campaign = Assert.Single((await host.Client.GetFromJsonAsync<ResearchCampaign[]>("/api/campaigns"))!);
            Assert.Equal(started.Assistant.ResearchAction!.ResultCampaignId, campaign.Id);
            Assert.Equal(2, campaign.Version); Assert.Equal(newObjective, campaign.Objective); Assert.Equal("queued", campaign.Status);
        }
        finally { finish.TrySetResult(obsoleteAnswer); }
    }

    private static void AssertLimits(ResearchPreferences expected, ResearchCampaign actual)
    {
        Assert.Equal(expected.EnableModelCallLimit ? expected.MaxModelCalls : int.MaxValue, actual.MaxModelCalls);
        Assert.Equal(expected.EnableResearchCallLimit ? expected.MaxResearchCalls : int.MaxValue, actual.MaxResearchCalls);
        Assert.Equal(expected.EnableTaskLimit ? expected.MaxTasks : int.MaxValue, actual.MaxTasks);
        Assert.Equal(expected.EnableDurationLimit ? expected.MaxDurationMinutes : int.MaxValue, actual.MaxDurationMinutes);
    }

    private static string ActionUrl(string conversationId, string messageId) => $"/api/conversations/{conversationId}/messages/{messageId}/research-action";
    private static Task<ChatActionResult> Apply(HttpClient client, string conversationId, string messageId) =>
        Post<ChatActionResult>(client, ActionUrl(conversationId, messageId), new ChatActionRequest());
    private static Task<Reply> Send(HttpClient client, string conversationId, string content) =>
        Post<Reply>(client, $"/api/conversations/{conversationId}/messages", new MessageRequest(content, RequestId: Guid.NewGuid().ToString(), Unified: true));
    private static async Task<T> Post<T>(HttpClient client, string path, object request) => await Good<T>(await client.PostAsJsonAsync(path, request));
    private static async Task<T> Good<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }
    private sealed record Reply(ChatMessage User, ChatMessage Assistant);

    // No worker runs in the background. These tests exercise owner HTTP requests,
    // their persisted receipts, and state transitions without a scheduling race.
    private sealed class UnifiedHost : IDisposable
    {
        private readonly AtlasFactory factory = new();
        private readonly WebApplicationFactory<Program> application;
        public HttpClient Client { get; }
        public IServiceProvider Services => application.Services;
        public RecordingEngine Engine => factory.Engine;
        public UnifiedHost()
        {
            factory.Configuration["Campaigns:DisableWorker"] = "true";
            factory.Configuration["Memory:AutomaticSummaries"] = "false";
            factory.Configuration["Memory:AutomaticCompaction"] = "false";
            application = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            {
                foreach (var service in services.Where(s => s.ServiceType == typeof(IHostedService)
                    && s.ImplementationType?.Assembly == typeof(AtlasApplication).Assembly && s.ImplementationType != typeof(Atlas.Api.Conversations.ConversationExecutionWorker)).ToArray()) services.Remove(service);
            }));
            Client = application.CreateClient();
        }
        public async Task<(string Root, Conversation Conversation)> SetupAsync(string mode = "ask")
        {
            var root = await factory.SetupAsync(Client);
            var conversation = await Good<Conversation>(await Client.PostAsJsonAsync("/api/conversations", new CreateConversationRequest("Main research", mode, [root])));
            return (root, conversation);
        }
        public void Dispose() { Client.Dispose(); application.Dispose(); factory.Dispose(); }
    }
}
