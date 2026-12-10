using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Atlas.Api.Campaigns;
using Atlas.Api.Data;
using Atlas.Api.Research;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Atlas.Api.Tests;

public sealed class CampaignHost : WebApplicationFactory<Program>
{
    public string DatabasePath { get; } = Path.Combine(Path.GetTempPath(), $"atlas-campaign-{Guid.NewGuid()}.db");
    public RecordingEngine Engine { get; } = new();
    public CampaignRecorder Lead { get; } = new();
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Data:SqlitePath"] = DatabasePath, ["Research:DataPath"] = DatabasePath + "-provider", ["ConnectionStrings:atlas"] = "",
            ["Research:Provider"] = "demo", ["Research:DisableWorker"] = "true", ["Campaigns:DisableWorker"] = "true", ["Omnigraph:Enabled"] = "false"
        }));
        builder.ConfigureServices(services =>
        {
            foreach (var descriptor in services.Where(s => s.ServiceType == typeof(IHostedService)
                && s.ImplementationType != null && new[] { typeof(Atlas.Api.KnowledgeSummaries.KnowledgeSummaryWorker), typeof(ResearchWorker), typeof(CampaignWorker), typeof(Atlas.Api.Ingestion.ImportWorker), typeof(Atlas.Api.Organization.OrganizationWorker) }.Contains(s.ImplementationType)).ToArray()) services.Remove(descriptor);
            services.RemoveAll<IResearchEngine>(); services.AddSingleton<IResearchEngine>(Engine);
            services.RemoveAll<ICampaignReasoner>(); services.AddSingleton<ICampaignReasoner>(Lead);
        });
    }
    public async Task<(string Workspace, string Root, string Conversation)> Setup(HttpClient client, string mode = "research")
    {
        var response = await client.PostAsJsonAsync("/api/setup", new { name = "Research workflow", instructions = "Prefer useful evidence and explicit test criteria.", seedExample = false });
        response.EnsureSuccessStatusCode(); var state = await response.Content.ReadFromJsonAsync<JsonElement>();
        var workspace = state.GetProperty("workspace").GetProperty("id").GetString()!;
        var root = state.GetProperty("workspace").GetProperty("rootNodeId").GetString()!;
        using var scope = Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        var conversation = new Conversation { WorkspaceId = workspace, Title = "Feasibility research", Mode = mode, ScopeNodeIds = [root] };
        db.Add(conversation); await db.SaveChangesAsync();
        return (workspace, root, conversation.Id);
    }
    public CampaignWorker Worker() => ActivatorUtilities.CreateInstance<CampaignWorker>(Services);
    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        foreach (var path in new[] { DatabasePath, DatabasePath + "-wal", DatabasePath + "-shm" }) try { File.Delete(path); } catch (IOException) { }
        try { Directory.Delete(DatabasePath + "-provider", true); } catch (IOException) { }
    }
}
public sealed class CampaignRecorder : ICampaignReasoner
{
    public int Calls { get; private set; }
    public Func<CampaignReviewInput, CancellationToken, Task<CampaignReview>> Handler { get; set; } = (input, _) => Task.FromResult(
        input.Tasks.Any(t => t.Status == "completed")
            ? new CampaignReview("needsExperiment", "Evidence narrows the question; a prototype must settle feasibility.", "", "Implement a minimal source provenance prototype. Record correctness, latency and evidence retention. Pass when citations survive a restart; fail if their identity changes.", input.Context.AllowedSourceIds, [], [], [])
            : new CampaignReview("continue", "Review existing provenance knowledge before running targeted investigations.", "", "", [], ["Which uncertainty would the prototype resolve?"],
                [new(input.Campaign.ScopeNodeId, false, "Evidence provenance", "Understand evidence identity and reuse.", "What evidence tracking is sufficient?", "A small testable implementation brief.", "Only investigate saved evidence identity and provenance; exclude model training and unrelated products.", ["Which invariants preserve evidence identity?", "Which failures can a minimal provenance prototype detect?"])], []));
    public Task<CampaignReview> ReviewCampaignAsync(CampaignReviewInput input, CancellationToken ct) { Calls++; return Handler(input, ct); }
}

public sealed class CampaignTests
{
    private static async Task<T> Success<T>(HttpResponseMessage response)
    { Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync()); return (await response.Content.ReadFromJsonAsync<T>())!; }
    private static async Task<CampaignDetail> Wait(HttpClient client, string id, params string[] statuses)
    {
        for (var attempt = 0; attempt < 300; attempt++)
        {
            var detail = (await client.GetFromJsonAsync<CampaignDetail>($"/api/campaigns/{id}"))!;
            if (statuses.Contains(detail.Campaign.Status)) return detail;
            if (detail.Campaign.Status == "failed") throw new Exception(detail.Campaign.Error);
            await Task.Delay(25);
        }
        throw new TimeoutException("Campaign did not reach " + string.Join('/', statuses));
    }
    private static async Task<CampaignDetail> Start(HttpClient client, string conversation, string root, CampaignBudgetRequest? budget = null, string? request = null) =>
        await Success<CampaignDetail>(await client.PostAsJsonAsync("/api/campaigns", new CreateCampaignRequest(conversation, root, "Identify the simplest useful evidence provenance architecture.", budget, request)));

    [Fact]
    public async Task Objective_reviews_saved_work_then_scope_approval_runs_a_batch_and_returns_a_testable_conclusion()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var setup = await host.Setup(client);
        var researchCalls = 0;
        host.Engine.ResearchHandler = (input, _) =>
        {
            Interlocked.Increment(ref researchCalls);
            Assert.Contains("Campaign objective:", input.Question); Assert.Contains("Boundaries:", input.Question);
            return Task.FromResult(new ResearchOutput("Provenance invariants support a concrete experiment.", [new("Reference", "https://example.org/provenance", "A primary reference")],
                [new("Stable evidence identifiers preserve citation links.", [0], "medium")], [new("Unapproved expansion", "Should we train a model?", "Worker suggestions cannot expand a campaign.")]));
        };
        using var worker = host.Worker(); await worker.StartAsync(default);
        try
        {
            var created = await Start(client, setup.Conversation, setup.Root, request: "campaign-a");
            var awaiting = await Wait(client, created.Campaign.Id, "awaitingApproval");
            Assert.Equal(1, host.Lead.Calls); Assert.Equal(0, researchCalls); Assert.Empty(awaiting.Tasks);
            var area = Assert.Single(awaiting.Scopes);
            var approved = await Success<CampaignDetail>(await client.PostAsJsonAsync($"/api/campaigns/{created.Campaign.Id}/scopes/{area.Id}/decision", new CampaignScopeDecision("approve")));
            Assert.Equal(2, approved.Tasks.Count);
            await Success<CampaignDetail>(await client.PostAsJsonAsync($"/api/campaigns/{created.Campaign.Id}/scopes/{area.Id}/decision", new CampaignScopeDecision("approve")));
            var finished = await Wait(client, created.Campaign.Id, "needsExperiment");
            Assert.Equal(2, researchCalls); Assert.Equal(2, host.Lead.Calls); Assert.Equal(4, finished.Campaign.ModelCallsUsed);
            Assert.Equal(2, finished.Campaign.TasksCompleted); Assert.NotEmpty(finished.Campaign.PrototypeBrief); Assert.Single(finished.Campaign.CitedSourceIds);
            Assert.All(finished.Tasks, t => Assert.Equal("completed", t.Status)); Assert.False(finished.Campaign.UsageComplete); Assert.Null(finished.Campaign.InputTokens);
            Assert.Equal(2, finished.Events.Count(e => e.Kind == "taskCompleted")); Assert.Contains(finished.Events, e => e.Kind == "needsExperiment");
            using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            Assert.Single(await db.Nodes.ToListAsync()); Assert.Single(await db.Findings.ToListAsync()); Assert.Empty(await db.Jobs.ToListAsync()); Assert.Empty(await db.Proposals.ToListAsync());
            Assert.Single(await db.Messages.Where(m => m.ConversationId == setup.Conversation).ToListAsync());
            Assert.Equal(4, await db.Calls.CountAsync());
        }
        finally { await worker.StopAsync(default); }
    }

    [Fact]
    public async Task Ask_conversations_cannot_start_campaigns_and_start_idempotence_survives_repeated_requests()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var setup = await host.Setup(client, "ask");
        var request = new CreateCampaignRequest(setup.Conversation, setup.Root, "Understand source provenance", RequestId: "repeat");
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync("/api/campaigns", request)).StatusCode);
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>(); var conversation = await db.Set<Conversation>().SingleAsync(c => c.Id == setup.Conversation);
            conversation.Mode = "research"; await db.SaveChangesAsync();
        }
        var first = await Success<CampaignDetail>(await client.PostAsJsonAsync("/api/campaigns", request));
        var same = await Success<CampaignDetail>(await client.PostAsJsonAsync("/api/campaigns", request)); Assert.Equal(first.Campaign.Id, same.Campaign.Id);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync("/api/campaigns", request with { Objective = "Changed objective" })).StatusCode);
        Assert.Equal(0, host.Lead.Calls);
        using var check = host.Services.CreateScope(); var database = check.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Single(await database.Set<ResearchCampaign>().ToListAsync()); Assert.Single(await database.Messages.Where(m => m.ConversationId == setup.Conversation).ToListAsync());
    }

    [Fact]
    public async Task Model_cannot_schedule_an_unapproved_scope_and_invalid_plan_is_not_partially_saved()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var setup = await host.Setup(client);
        host.Lead.Handler = (input, _) => Task.FromResult(new CampaignReview("continue", "Untrusted plan", "", "", [], [],
            [new(setup.Root, false, "Valid pending area", "Needs human review", "Question?", "Answer", "Only provenance", ["Which invariant?"])],
            [new("invented-approved-scope", "Run without human permission?")]));
        using var worker = host.Worker(); await worker.StartAsync(default);
        try
        {
            var created = await Start(client, setup.Conversation, setup.Root); var failed = await Wait(client, created.Campaign.Id, "failed");
            Assert.Empty(failed.Scopes); Assert.Empty(failed.Tasks); Assert.Equal(0, failed.Campaign.ResearchCallsUsed);
            Assert.Contains("outside an approved area", failed.Campaign.Error);
        }
        finally { await worker.StopAsync(default); }
    }

    [Fact]
    public async Task Budget_reserves_final_synthesis_and_never_starts_excess_research_calls()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var setup = await host.Setup(client);
        using var worker = host.Worker(); await worker.StartAsync(default);
        try
        {
            var created = await Start(client, setup.Conversation, setup.Root, new(3, 1, 3, 30));
            var awaiting = await Wait(client, created.Campaign.Id, "awaitingApproval");
            await Success<CampaignDetail>(await client.PostAsJsonAsync($"/api/campaigns/{created.Campaign.Id}/scopes/{awaiting.Scopes[0].Id}/decision", new CampaignScopeDecision("approve")));
            var finished = await Wait(client, created.Campaign.Id, "needsExperiment");
            Assert.Equal(3, finished.Campaign.ModelCallsUsed); Assert.Equal(1, finished.Campaign.ResearchCallsUsed);
            Assert.Single(finished.Tasks, t => t.Status == "completed"); Assert.Single(finished.Tasks, t => t.Status == "cancelled");
            Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"/api/campaigns/{created.Campaign.Id}/control", new CampaignControlRequest("resume", 1))).StatusCode);
            var increased = await Success<CampaignDetail>(await client.PostAsJsonAsync($"/api/campaigns/{created.Campaign.Id}/budget", new CampaignBudgetChange(1, 5, 2, 3, 30)));
            Assert.Equal("needsExperiment", increased.Campaign.Status); Assert.Equal(3, increased.Campaign.ModelCallsUsed);
            await Success<CampaignDetail>(await client.PostAsJsonAsync($"/api/campaigns/{created.Campaign.Id}/control", new CampaignControlRequest("resume", 1)));
            var reassessed = await Wait(client, created.Campaign.Id, "needsExperiment"); Assert.Equal(4, reassessed.Campaign.ModelCallsUsed); Assert.Equal(1, reassessed.Campaign.ResearchCallsUsed);
        }
        finally { await worker.StopAsync(default); }
    }

    [Fact]
    public async Task Pause_and_redirect_reject_late_results_and_preserve_spent_allowance()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var setup = await host.Setup(client);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Engine.ResearchHandler = async (_, _) => { entered.TrySetResult(); await release.Task; return new("Late completion", [], [new("LATE_EVIDENCE", [], "low")], []); };
        using var worker = host.Worker(); await worker.StartAsync(default);
        try
        {
            var created = await Start(client, setup.Conversation, setup.Root);
            var awaiting = await Wait(client, created.Campaign.Id, "awaitingApproval");
            await Success<CampaignDetail>(await client.PostAsJsonAsync($"/api/campaigns/{created.Campaign.Id}/scopes/{awaiting.Scopes[0].Id}/decision", new CampaignScopeDecision("approve", 1)));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var paused = await Success<CampaignDetail>(await client.PostAsJsonAsync($"/api/campaigns/{created.Campaign.Id}/control", new CampaignControlRequest("pause", 1)));
            Assert.Equal("paused", paused.Campaign.Status); Assert.Equal(2, paused.Campaign.ModelCallsUsed); release.TrySetResult();
            await Task.Delay(100);
            var redirected = await Success<CampaignDetail>(await client.PostAsJsonAsync($"/api/campaigns/{created.Campaign.Id}/control", new CampaignControlRequest("redirect", 1, "Compare two approaches with a minimal reproduction.")));
            Assert.Equal(2, redirected.Campaign.Version); Assert.Equal(2, redirected.Campaign.ModelCallsUsed); Assert.Equal("superseded", redirected.Scopes[0].Status);
            Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"/api/campaigns/{created.Campaign.Id}/control", new CampaignControlRequest("pause", 1))).StatusCode);
            await Wait(client, created.Campaign.Id, "awaitingApproval");
            using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>(); Assert.Empty(await db.Findings.ToListAsync());
        }
        finally { release.TrySetResult(); await worker.StopAsync(default); }
    }

    [Fact]
    public async Task Unknown_citations_and_cross_workspace_scope_suggestions_are_rejected()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var setup = await host.Setup(client);
        host.Lead.Handler = (_, _) => Task.FromResult(new CampaignReview("concluded", "Untrusted conclusion", "Unsupported claim", "", ["forged-source-id"], [], [], []));
        using var worker = host.Worker(); await worker.StartAsync(default);
        try
        {
            var created = await Start(client, setup.Conversation, setup.Root); var failed = await Wait(client, created.Campaign.Id, "failed");
            Assert.Empty(failed.Campaign.Conclusion); Assert.Empty(failed.Campaign.CitedSourceIds);
            host.Lead.Handler = (_, _) => Task.FromResult(new CampaignReview("continue", "Outside plan", "", "", [], [],
                [new(Guid.NewGuid().ToString(), false, "Outside", "Invalid foreign topic", "Question?", "Answer", "Any", ["Question?"])], []));
            var another = await Start(client, setup.Conversation, setup.Root); var outside = await Wait(client, another.Campaign.Id, "failed"); Assert.Empty(outside.Scopes);
        }
        finally { await worker.StopAsync(default); }
    }

    [Fact]
    public async Task Restart_pauses_queued_and_running_campaigns_without_spending_more_calls()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var setup = await host.Setup(client);
        var created = await Start(client, setup.Conversation, setup.Root);
        using var worker = host.Worker(); await worker.RecoverInterruptedAsync(default);
        var paused = (await client.GetFromJsonAsync<CampaignDetail>($"/api/campaigns/{created.Campaign.Id}"))!;
        Assert.Equal("paused", paused.Campaign.Status); Assert.Equal(0, host.Lead.Calls); Assert.Equal(0, paused.Campaign.ModelCallsUsed);
        Assert.Contains("restarted", paused.Campaign.Error);
        await worker.StartAsync(default);
        try
        {
            await Success<CampaignDetail>(await client.PostAsJsonAsync($"/api/campaigns/{created.Campaign.Id}/control", new CampaignControlRequest("resume", 1)));
            await Wait(client, created.Campaign.Id, "awaitingApproval"); Assert.Equal(1, host.Lead.Calls);
        }
        finally { await worker.StopAsync(default); }
    }

    [Fact]
    public async Task Discussing_a_scope_creates_one_ask_chat_without_authorizing_or_calling_a_model()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var setup = await host.Setup(client);
        using var worker = host.Worker(); await worker.StartAsync(default);
        try
        {
            var created = await Start(client, setup.Conversation, setup.Root); var awaiting = await Wait(client, created.Campaign.Id, "awaitingApproval"); var area = awaiting.Scopes[0];
            var discussion = await Success<Conversation>(await client.PostAsJsonAsync($"/api/campaigns/{created.Campaign.Id}/scopes/{area.Id}/discussion", new { }));
            var again = await Success<Conversation>(await client.PostAsJsonAsync($"/api/campaigns/{created.Campaign.Id}/scopes/{area.Id}/discussion", new { }));
            Assert.Equal(discussion.Id, again.Id); Assert.Equal("ask", discussion.Mode); Assert.Equal(1, host.Lead.Calls);
            using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            Assert.Equal("pending", (await db.Set<CampaignScope>().SingleAsync()).Status); Assert.Empty(await db.Set<CampaignTask>().ToListAsync());
            var message = await db.Messages.SingleAsync(m => m.ConversationId == discussion.Id); Assert.Contains(area.Boundaries, message.Content); Assert.Contains("saved proposal snapshot", message.Content);
            Assert.Equal([area.Id], message.CampaignScopeIds);
            var reference = (await client.GetFromJsonAsync<CampaignDetail>($"/api/campaigns/scopes/{area.Id}"))!; Assert.Equal(created.Campaign.Id, reference.Campaign.Id);
            var linked = (await client.GetFromJsonAsync<ResearchCampaign[]>($"/api/campaigns?conversationId={discussion.Id}"))!; Assert.Equal(created.Campaign.Id, Assert.Single(linked).Id);
        }
        finally { await worker.StopAsync(default); }
    }

    [Fact]
    public async Task Campaign_scope_and_controls_are_isolated_by_selected_workspace()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var setup = await host.Setup(client);
        var created = await Start(client, setup.Conversation, setup.Root);
        var other = await Success<Workspace>(await client.PostAsJsonAsync("/api/workspaces", new { name = "Another workspace", instructions = "", seedExample = false }));
        client.DefaultRequestHeaders.Add("X-Atlas-Workspace", other.Id);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/campaigns/{created.Campaign.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync($"/api/campaigns/{created.Campaign.Id}/control", new CampaignControlRequest("cancel", 1))).StatusCode);
        Assert.Empty((await client.GetFromJsonAsync<ResearchCampaign[]>("/api/campaigns"))!);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync("/api/campaigns", new CreateCampaignRequest(setup.Conversation, setup.Root, "Cross workspace"))).StatusCode);
    }

    [Fact]
    public async Task Reported_usage_is_measured_and_redundant_task_batches_stop_without_more_research()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var setup = await host.Setup(client);
        var policy = host.Services.GetRequiredService<Atlas.Api.Settings.GlobalSettingsStore>();
        policy.Update(new(policy.Current.Version, Research: policy.Current.Research with { NoProgressRoundLimit = 2 }), host.Engine.Info.Model);
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>(); db.Findings.Add(new() { NodeId = setup.Root, Text = "Unverified: saved invariant" }); await db.SaveChangesAsync();
        }
        var firstReview = host.Lead.Handler;
        host.Lead.Handler = async (input, ct) => input.Tasks.Count == 0 ? (await firstReview(input, ct)) with { Usage = new(10, 20, 0) }
            : new("continue", "Repeated evidence does not reduce uncertainty.", "", "", [], [], [], [new(input.Scopes.Single().Id, "Try another wording of the same question?")], new(10, 20, 0));
        host.Engine.ResearchHandler = (_, _) => Task.FromResult(new ResearchOutput("Repeated saved evidence", [], [new("saved invariant", [], "low")], [], new(30, 40, 2)));
        using var worker = host.Worker(); await worker.StartAsync(default);
        try
        {
            var created = await Start(client, setup.Conversation, setup.Root); var awaiting = await Wait(client, created.Campaign.Id, "awaitingApproval");
            await Success<CampaignDetail>(await client.PostAsJsonAsync($"/api/campaigns/{created.Campaign.Id}/scopes/{awaiting.Scopes[0].Id}/decision", new CampaignScopeDecision("approve")));
            var stopped = await Wait(client, created.Campaign.Id, "noProgress");
            Assert.Equal(2, stopped.Tasks.Count); Assert.Equal(4, stopped.Campaign.ModelCallsUsed); Assert.Equal(2, stopped.Campaign.ResearchCallsUsed);
            Assert.Equal(80, stopped.Campaign.InputTokens); Assert.Equal(120, stopped.Campaign.OutputTokens); Assert.Equal(4, stopped.Campaign.ObservedSearchCalls); Assert.True(stopped.Campaign.UsageComplete);
            Assert.Contains("without new evidence", stopped.Campaign.Summary); Assert.Equal(2, stopped.Campaign.NoProgressRounds);
        }
        finally { await worker.StopAsync(default); }
    }

    [Fact]
    public async Task Linking_a_new_conversation_follows_existing_work_without_restarting_or_widening_scope()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var setup = await host.Setup(client);
        var created = await Start(client, setup.Conversation, setup.Root);
        var another = await Success<Conversation>(await client.PostAsJsonAsync("/api/conversations", new { title = "Study saved research", mode = "ask", scopeNodeIds = new[] { setup.Root } }));
        var linked = await Success<CampaignDetail>(await client.PostAsJsonAsync($"/api/campaigns/{created.Campaign.Id}/conversations", new LinkCampaignConversation(another.Id)));
        var again = await Success<CampaignDetail>(await client.PostAsJsonAsync($"/api/campaigns/{created.Campaign.Id}/conversations", new LinkCampaignConversation(another.Id)));
        Assert.Single(linked.Conversations!); Assert.Single(again.Conversations!);
        var fromChat = (await client.GetFromJsonAsync<ResearchCampaign[]>($"/api/campaigns?conversationId={another.Id}"))!;
        Assert.Equal(created.Campaign.Id, Assert.Single(fromChat).Id); Assert.Equal(0, host.Lead.Calls);
        var child = await AtlasFactory.CreateAsync(client, setup.Root, "Narrow topic");
        var narrower = await Success<Conversation>(await client.PostAsJsonAsync("/api/conversations", new { title = "Narrow view", mode = "ask", scopeNodeIds = new[] { child } }));
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync($"/api/campaigns/{created.Campaign.Id}/conversations", new LinkCampaignConversation(narrower.Id))).StatusCode);
    }

    [Fact]
    public async Task Owner_review_can_stage_conversation_and_campaign_in_one_atomic_transaction()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var setup = await host.Setup(client);
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>(); var app = scope.ServiceProvider.GetRequiredService<CampaignApplication>();
            var runtime = scope.ServiceProvider.GetRequiredService<WorkRuntime>(); await runtime.Writes.WaitAsync();
            try
            {
                var conversation = new Conversation { WorkspaceId = setup.Workspace, Mode = "research", ScopeNodeIds = [setup.Root] }; db.Add(conversation);
                var campaign = await app.StageCreateUnderGateAsync(new(conversation.Id, setup.Root, "Review an external research request"), default);
                Assert.Equal(EntityState.Added, db.Entry(campaign).State); Assert.Equal(0, await db.Set<ResearchCampaign>().CountAsync());
                // Reject/abort the encompassing owner review: disposing the scope must leave no campaign/message behind.
            }
            finally { runtime.Writes.Release(); }
        }
        using var check = host.Services.CreateScope(); var database = check.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Empty(await database.Set<ResearchCampaign>().ToListAsync()); Assert.Empty(await database.Messages.ToListAsync());
        Assert.Single(await database.Conversations.Where(c => c.Id == setup.Conversation).ToListAsync());
    }

    [Fact]
    public async Task Backup_round_trip_preserves_campaign_results_and_links_and_never_resumes_work()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var setup = await host.Setup(client);
        using var worker = host.Worker(); await worker.StartAsync(default);
        CampaignDetail finished;
        try
        {
            var created = await Start(client, setup.Conversation, setup.Root); var awaiting = await Wait(client, created.Campaign.Id, "awaitingApproval");
            await Success<Conversation>(await client.PostAsJsonAsync($"/api/campaigns/{created.Campaign.Id}/scopes/{awaiting.Scopes[0].Id}/discussion", new { }));
            await Success<CampaignDetail>(await client.PostAsJsonAsync($"/api/campaigns/{created.Campaign.Id}/scopes/{awaiting.Scopes[0].Id}/decision", new CampaignScopeDecision("approve")));
            finished = await Wait(client, created.Campaign.Id, "needsExperiment");
        }
        finally { await worker.StopAsync(default); }
        var linked = await Success<Conversation>(await client.PostAsJsonAsync("/api/conversations", new { title = "Follow the campaign", mode = "ask", scopeNodeIds = new[] { setup.Root } }));
        await Success<CampaignDetail>(await client.PostAsJsonAsync($"/api/campaigns/{finished.Campaign.Id}/conversations", new LinkCampaignConversation(linked.Id)));
        var unfinished = await Start(client, setup.Conversation, setup.Root, request: "restore-queued");
        Assert.All(finished.Tasks, task => { Assert.NotEmpty(task.ReuseKey); Assert.NotEmpty(task.ResultKey); });
        var backup = (await client.GetFromJsonAsync<JsonObject>("/api/export"))!;
        Assert.Equal(10, backup["formatVersion"]!.GetValue<int>()); Assert.Equal(2, backup["campaigns"]!.AsArray().Count);
        await Success<JsonElement>(await client.PostAsJsonAsync("/api/workspaces/restore/validate", new { backup }));
        var restored = await Success<JsonElement>(await client.PostAsJsonAsync("/api/workspaces/restore", new { backup, name = "Restored objective research" }));
        var restoredWorkspace = restored.GetProperty("workspace").GetProperty("id").GetString()!;
        client.DefaultRequestHeaders.Add("X-Atlas-Workspace", restoredWorkspace);
        var campaigns = (await client.GetFromJsonAsync<ResearchCampaign[]>("/api/campaigns"))!;
        var result = campaigns.Single(c => c.Status == "needsExperiment"); Assert.NotEqual(finished.Campaign.Id, result.Id);
        Assert.Equal(finished.Campaign.ModelCallsUsed, result.ModelCallsUsed); Assert.Equal(finished.Campaign.PrototypeBrief, result.PrototypeBrief);
        var details = (await client.GetFromJsonAsync<CampaignDetail>($"/api/campaigns/{result.Id}"))!;
        Assert.Single(details.Conversations!); Assert.NotEqual(linked.Id, details.Conversations![0].ConversationId);
        Assert.NotEqual(finished.Scopes[0].Id, details.Scopes[0].Id); Assert.All(details.Tasks, t => Assert.Equal(result.Id, t.CampaignId));
        Assert.All(details.Tasks, task => { Assert.Empty(task.ReuseKey); Assert.Empty(task.ResultKey); });
        foreach (var original in finished.Tasks)
        {
            var restoredTask = details.Tasks.Single(t => t.QuestionKey == original.QuestionKey);
            Assert.Equal(original.Status, restoredTask.Status); Assert.Equal(original.Summary, restoredTask.Summary);
            Assert.Equal(original.FindingIds.Length, restoredTask.FindingIds.Length); Assert.Equal(original.SourceIds.Length, restoredTask.SourceIds.Length);
            Assert.Equal(original.ReusedFindingIds.Length, restoredTask.ReusedFindingIds.Length); Assert.Equal(original.ReusedSourceIds.Length, restoredTask.ReusedSourceIds.Length);
            Assert.Empty(original.FindingIds.Intersect(restoredTask.FindingIds)); Assert.Empty(original.SourceIds.Intersect(restoredTask.SourceIds));
        }
        Assert.NotEqual(finished.Scopes[0].DiscussionConversationId, details.Scopes[0].DiscussionConversationId);
        using (var scope = host.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            var restoredDiscussion = await database.Messages.SingleAsync(m => m.ConversationId == details.Scopes[0].DiscussionConversationId);
            Assert.Equal([details.Scopes[0].Id], restoredDiscussion.CampaignScopeIds);
        }
        Assert.Contains(campaigns, c => c.Status == "paused" && c.RequestId == "restore-queued"); Assert.Equal(2, host.Lead.Calls);
        var broken = backup.DeepClone().AsObject(); broken["campaignTasks"]![0]!["scopeId"] = Guid.NewGuid().ToString();
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/workspaces/restore", new { backup = broken })).StatusCode);
        var badChatReference = backup.DeepClone().AsObject();
        badChatReference["messages"]!.AsArray().Single(m => m!["campaignScopeIds"]!.AsArray().Count > 0)!["campaignScopeIds"] = new JsonArray("missing-area");
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/workspaces/restore", new { backup = badChatReference })).StatusCode);
        using var check = host.Services.CreateScope(); var db = check.ServiceProvider.GetRequiredService<AtlasDb>(); Assert.Equal(2, await db.Workspaces.CountAsync());
    }

    [Fact]
    public async Task One_area_approval_allows_lead_directed_followup_tasks_without_growing_the_tree()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var setup = await host.Setup(client);
        host.Lead.Handler = (input, _) => Task.FromResult(input.Tasks.Count switch
        {
            0 => new CampaignReview("continue", "A provenance topic needs one initial check.", "", "", [], [],
                [new(input.Campaign.ScopeNodeId, true, "Provenance", "Preserve evidence identity.", "Which identity scheme suffices?", "A tested identity scheme.", "Only stable evidence identity and its boundary cases.", ["Does identity survive a save?"])], []),
            1 => new CampaignReview("continue", "The saved result exposes one remaining boundary case inside the approved area.", "", "", [], [], [],
                [new(input.Scopes.Single().Id, "Does identity survive a failed save?")]),
            _ => new CampaignReview("concluded", "The two targeted checks resolve the objective.", "Use stable evidence IDs and reject incomplete writes.", "", input.Context.AllowedSourceIds, [], [], [])
        });
        host.Engine.ResearchHandler = (input, _) => Task.FromResult(new ResearchOutput("The assigned invariant is supported.",
            [new("Reference", "https://example.org/provenance", "Reference evidence")], [new(input.Question, [0], "medium")], []));
        using var worker = host.Worker(); await worker.StartAsync(default);
        try
        {
            var created = await Start(client, setup.Conversation, setup.Root); var awaiting = await Wait(client, created.Campaign.Id, "awaitingApproval");
            await Success<CampaignDetail>(await client.PostAsJsonAsync($"/api/campaigns/{created.Campaign.Id}/scopes/{awaiting.Scopes[0].Id}/decision", new CampaignScopeDecision("approve")));
            var done = await Wait(client, created.Campaign.Id, "concluded");
            Assert.Single(done.Scopes); Assert.Equal(2, done.Tasks.Count); Assert.Equal(2, done.Scopes[0].TasksStarted);
            Assert.Equal(5, done.Campaign.ModelCallsUsed); Assert.Equal(2, done.Campaign.ResearchCallsUsed); Assert.Equal(3, host.Lead.Calls);
            Assert.NotEmpty(done.Campaign.Conclusion); Assert.Single(done.Campaign.CitedSourceIds);
            using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            Assert.Equal(2, await db.Nodes.CountAsync()); Assert.All(done.Tasks, t => Assert.Equal(done.Scopes[0].NodeId, t.NodeId));
            Assert.Single(done.Events, e => e.Kind == "scopeApproved");
        }
        finally { await worker.StopAsync(default); }
    }

    [Fact]
    public async Task Area_approved_during_synthesis_is_completed_before_a_conclusion_is_published()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var setup = await host.Setup(client);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Lead.Handler = async (input, _) =>
        {
            if (input.Tasks.Count == 0)
                return new("continue", "Two related uncertainties need separate permission.", "", "", [], [],
                    [new(input.Campaign.ScopeNodeId, false, "Identity", "Stable identity.", "Does identity persist?", "Identity evidence.", "Only evidence identity.", ["Does identity persist?"]),
                    new(input.Campaign.ScopeNodeId, false, "Recovery", "Failure recovery.", "Are incomplete writes rejected?", "Recovery evidence.", "Only incomplete writes.", ["Are incomplete writes rejected?"])], []);
            if (input.Tasks.Count == 1) { entered.TrySetResult(); await release.Task; }
            return new("concluded", "The available checks appear sufficient.", "Choose stable IDs with atomic writes.", "", input.Context.AllowedSourceIds, [], [], [])
            { NextDecision = new("conclude", "The available checks appear sufficient for the scoped objective.", "", []) };
        };
        host.Engine.ResearchHandler = (input, _) => Task.FromResult(new ResearchOutput("A checked invariant.", [], [new(input.Question, [], "low")], []));
        using var worker = host.Worker(); await worker.StartAsync(default);
        try
        {
            var created = await Start(client, setup.Conversation, setup.Root); var awaiting = await Wait(client, created.Campaign.Id, "awaitingApproval");
            await Success<CampaignDetail>(await client.PostAsJsonAsync($"/api/campaigns/{created.Campaign.Id}/scopes/{awaiting.Scopes[0].Id}/decision", new CampaignScopeDecision("approve", 1)));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Success<CampaignDetail>(await client.PostAsJsonAsync($"/api/campaigns/{created.Campaign.Id}/scopes/{awaiting.Scopes[1].Id}/decision", new CampaignScopeDecision("approve", 1)));
            release.TrySetResult(); var done = await Wait(client, created.Campaign.Id, "concluded");
            Assert.Equal(2, done.Tasks.Count); Assert.All(done.Tasks, t => Assert.Equal("completed", t.Status));
            Assert.Equal(3, host.Lead.Calls); Assert.Equal(5, done.Campaign.ModelCallsUsed);
            Assert.Contains(done.Events, e => e.Summary.Contains("approved during this review"));
            var deferred = Assert.Single(done.Reviews, r => r.Summary.Contains("approved during this review"));
            var decision = Assert.Single(done.Lifecycle!.Decisions, d => d.ReviewId == deferred.Id);
            Assert.Equal("investigate", decision.Action); Assert.Single(decision.InvestigationTaskIds);
        }
        finally { release.TrySetResult(); await worker.StopAsync(default); }
    }

    [Fact]
    public async Task Queued_campaigns_protect_workspace_structure_and_provider_and_expired_time_prevents_calls()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var setup = await host.Setup(client);
        var first = await AtlasFactory.CreateAsync(client, setup.Root, "Evidence identity"); var second = await AtlasFactory.CreateAsync(client, setup.Root, "Recovery");
        var created = await Start(client, setup.Conversation, setup.Root, new(5, 2, 3, 1));
        var state = await client.GetFromJsonAsync<JsonElement>("/api/state"); var version = state.GetProperty("workspace").GetProperty("structureVersion").GetInt64();
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"/api/nodes/{first}/move", new { parentId = second, expectedVersion = version })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"/api/workspaces/{setup.Workspace}/archive", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync("/api/provider/config", new { mode = "demo" })).StatusCode);
        await Success<CampaignDetail>(await client.PostAsJsonAsync($"/api/campaigns/{created.Campaign.Id}/control", new CampaignControlRequest("pause", 1)));
        using var worker = host.Worker(); await worker.StartAsync(default);
        try
        {
            using (var scope = host.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AtlasDb>(); var runtime = scope.ServiceProvider.GetRequiredService<WorkRuntime>(); await runtime.Writes.WaitAsync();
                try { var campaign = await db.Set<ResearchCampaign>().SingleAsync(); campaign.ActiveSeconds = 61; campaign.Status = "queued"; campaign.UpdatedAt = DateTime.UtcNow; await db.SaveChangesAsync(); }
                finally { runtime.Writes.Release(); }
            }
            var stopped = await Wait(client, created.Campaign.Id, "budgetExhausted");
            Assert.Equal(0, stopped.Campaign.ModelCallsUsed); Assert.Equal(0, host.Lead.Calls);
            Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"/api/campaigns/{created.Campaign.Id}/control", new CampaignControlRequest("resume", 1))).StatusCode);
        }
        finally { await worker.StopAsync(default); }
    }

    [Fact]
    public async Task Startup_recovery_does_not_pause_new_requests_accepted_during_host_startup()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var setup = await host.Setup(client);
        using var worker = host.Worker();
        var created = await Start(client, setup.Conversation, setup.Root);
        await worker.RecoverInterruptedAsync(default);
        var detail = (await client.GetFromJsonAsync<CampaignDetail>($"/api/campaigns/{created.Campaign.Id}"))!;
        Assert.Equal("queued", detail.Campaign.Status); Assert.Equal(0, detail.Campaign.ModelCallsUsed);
    }
}
