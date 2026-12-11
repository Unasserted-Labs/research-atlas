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

public sealed class CampaignProviderContinuationTests
{
    private sealed record Fixture(string CampaignId, string ScopeId, string FailedTaskId, string CompletedTaskId, string FindingId);
    private static string Key(string question) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(question.ToLowerInvariant()))).ToLowerInvariant();
    private static EngineInfo Selection(string model, string provider = "chatgpt", bool configured = true) =>
        new(provider, "Controlled provider", configured, "No live provider is called by this test.", model);
    private static async Task<T> Good<T>(HttpResponseMessage response)
    { Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync()); return (await response.Content.ReadFromJsonAsync<T>())!; }
    private static async Task<CampaignDetail> Detail(HttpClient client, string id) =>
        (await client.GetFromJsonAsync<CampaignDetail>($"/api/campaigns/{id}"))!;
    private static async Task<CampaignDetail> Wait(HttpClient client, string id, Func<CampaignDetail, bool> ready)
    {
        for (var attempt = 0; attempt < 300; attempt++)
        {
            var detail = await Detail(client, id);
            if (ready(detail)) return detail;
            await Task.Delay(25);
        }
        throw new TimeoutException("Campaign did not reach the expected transition.");
    }
    private static async Task<Fixture> Seed(CampaignHost host, HttpClient client)
    {
        host.Engine.InfoHandler = () => Selection("model-before");
        var setup = await host.Setup(client);
        var created = await Good<CampaignDetail>(await client.PostAsJsonAsync("/api/campaigns",
            new CreateCampaignRequest(setup.Conversation, setup.Root, "Choose a useful evidence storage architecture.", new(12, 6, 3, 30))));
        using var services = host.Services.CreateScope(); var db = services.ServiceProvider.GetRequiredService<AtlasDb>();
        var campaign = await db.Set<ResearchCampaign>().SingleAsync();
        campaign.Status = "failed"; campaign.Phase = "researching"; campaign.ModelCallsUsed = 3;
        campaign.ResearchCallsUsed = 2; campaign.TasksCompleted = 1; campaign.ActiveSeconds = 4;
        var area = new CampaignScope { CampaignId = campaign.Id, ObjectiveVersion = 1, NodeId = setup.Root,
            Title = "Evidence retention", Description = "Assess durable storage.", Question = "Which records should persist?",
            Boundaries = "Only evidence storage.", ExpectedOutcome = "A discriminating persistence pilot.",
            TaskQuestions = ["Which records must be retained?", "Which corruption cases matter?"],
            Status = "approved", TasksStarted = 2, MaxTasks = 3, DecidedAt = DateTime.UtcNow.AddMinutes(-1) };
        var source = new Source { NodeId = setup.Root, Title = "Storage reference", Url = "https://example.org/storage", Excerpt = "Retain original records." };
        var finding = new Finding { NodeId = setup.Root, Text = "A retained record permits a later audit.", SourceIds = [source.Id], Confidence = "medium" };
        var completed = new CampaignTask { CampaignId = campaign.Id, ScopeId = area.Id, NodeId = setup.Root, ObjectiveVersion = 1,
            Title = area.Title, Question = area.TaskQuestions[0], QuestionKey = Key(area.TaskQuestions[0]),
            Status = "completed", Summary = "Existing evidence must remain intact.", FindingIds = [finding.Id], SourceIds = [source.Id],
            StartedAt = DateTime.UtcNow.AddMinutes(-2), CompletedAt = DateTime.UtcNow.AddMinutes(-1) };
        var failed = new CampaignTask { CampaignId = campaign.Id, ScopeId = area.Id, NodeId = setup.Root, ObjectiveVersion = 1,
            Title = area.Title, Question = area.TaskQuestions[1], QuestionKey = Key(area.TaskQuestions[1]),
            Status = "failed", Error = "A prior attempt failed.", StartedAt = DateTime.UtcNow.AddSeconds(-20), CompletedAt = DateTime.UtcNow.AddSeconds(-10) };
        var review = new CampaignReviewReceipt { CampaignId = campaign.Id, ObjectiveVersion = 1, Phase = "planning", Status = "completed",
            Summary = "An existing plan.", CreatedAt = DateTime.UtcNow.AddMinutes(-3), CompletedAt = DateTime.UtcNow.AddMinutes(-2) };
        db.AddRange(area, source, finding, completed, failed, review);
        var oldReview = CampaignAccountingLedger.Reserve(db, campaign, review.Id, "planning", "planning");
        oldReview.Outcome = "completed"; oldReview.CompletedAt = review.CompletedAt;
        var first = CampaignAccountingLedger.Reserve(db, campaign, Guid.NewGuid().ToString(), "investigation", "investigation", completed.Id);
        first.OperationId = first.Id; first.Outcome = "completed"; first.CompletedAt = completed.CompletedAt;
        var legacy = CampaignAccountingLedger.Reserve(db, campaign, Guid.NewGuid().ToString(), "investigation", "investigation", failed.Id);
        legacy.OperationId = legacy.Id; legacy.Outcome = "failed"; legacy.CompletedAt = failed.CompletedAt;
        legacy.Provider = null; legacy.Model = null;
        await db.SaveChangesAsync();
        host.Lead.Handler = (input, _) => Task.FromResult(new CampaignReview("needsExperiment", "The retained evidence supports a pilot.", "",
            "Compare record durability across process restarts.", input.Context.AllowedSourceIds, [], [], [], new(10, 5, 0)));
        return new(created.Campaign.Id, area.Id, failed.Id, completed.Id, finding.Id);
    }
    private static async Task<CampaignDetail> Resume(HttpClient client, Fixture fixture) => await Good<CampaignDetail>(await client.PostAsJsonAsync(
        $"/api/campaigns/{fixture.CampaignId}/control", new CampaignControlRequest("resume", 1)));

    [Fact]
    public async Task Resume_uses_current_selection_preserves_evidence_and_counters_and_exports_mixed_provenance()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var fixture = await Seed(host, client);
        host.Engine.InfoHandler = () => Selection("model-after", "openai");
        var preview = await Detail(client, fixture.CampaignId);
        Assert.True(preview.ProviderSelection!.SelectionChanged); Assert.True(preview.ProviderSelection.CanContinueWithCurrent);
        Assert.Equal("model-before", preview.Campaign.Model); Assert.Equal("model-after", preview.ProviderSelection.CurrentModel);
        using var worker = host.Worker(); await worker.StartAsync(default);
        try
        {
            var resumed = await Resume(client, fixture);
            Assert.Equal("model-after", resumed.Campaign.Model); Assert.Equal("openai", resumed.Campaign.Provider);
            var done = await Wait(client, fixture.CampaignId, d => d.Campaign.Status == "needsExperiment");
            Assert.Equal(1, done.Campaign.Version); Assert.Equal(4, done.Campaign.ModelCallsUsed); Assert.Equal(2, done.Campaign.ResearchCallsUsed);
            Assert.True(done.Campaign.ActiveSeconds >= 4); Assert.Equal(12, done.Campaign.MaxModelCalls); Assert.Equal(6, done.Campaign.MaxResearchCalls);
            Assert.Equal("explicit", done.Policy!.Source); Assert.Equal(3, done.Scopes.Single().MaxTasks); Assert.Equal("approved", done.Scopes.Single().Status);
            Assert.Equal([fixture.FindingId], done.Tasks.Single(t => t.Id == fixture.CompletedTaskId).FindingIds);
            Assert.Equal("failed", done.Tasks.Single(t => t.Id == fixture.FailedTaskId).Status);
            Assert.Equal(2, done.Accounting!.RecentInvocations.Count(i => i.Model == "model-before"));
            Assert.Single(done.Accounting.RecentInvocations, i => i.Model == "model-after" && i.Provider == "openai");
            Assert.Single(done.Accounting.RecentInvocations, i => i.Model is null && i.Provider is null);
            var changed = Assert.Single(done.Events, e => e.Kind == "providerChanged");
            Assert.Contains("model-before", changed.Summary); Assert.Contains("model-after", changed.Summary);

            var backup = (await client.GetFromJsonAsync<JsonObject>("/api/export"))!;
            var restored = await Good<JsonElement>(await client.PostAsJsonAsync("/api/workspaces/restore", new { backup }));
            using var copy = host.CreateClient(); copy.DefaultRequestHeaders.Add("X-Atlas-Workspace", restored.GetProperty("workspace").GetProperty("id").GetString());
            var exported = (await copy.GetFromJsonAsync<JsonObject>("/api/export"))!;
            var invocations = exported["campaignInvocations"]!.AsArray();
            Assert.Equal(2, invocations.Count(i => i!["model"]?.GetValue<string>() == "model-before"));
            Assert.Single(invocations, i => i!["model"]?.GetValue<string>() == "model-after");
            Assert.Single(invocations, i => i!["model"] is null && i["provider"] is null);
            Assert.Equal(4, exported["campaigns"]![0]!["modelCallsUsed"]!.GetValue<int>());
            Assert.Equal(1, host.Lead.Calls);
        }
        finally { await worker.StopAsync(default); }
    }

    [Fact]
    public async Task Focused_retry_and_context_lookup_use_new_selection_without_replaying_siblings_or_resetting_allowance()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var fixture = await Seed(host, client);
        host.Engine.InfoHandler = () => Selection("model-after");
        var calls = 0;
        host.Engine.ResearchHandler = async (input, ct) =>
        {
            calls++; Assert.Contains("Which corruption cases", input.Question);
            await input.Knowledge!.ObserveInvocationAsync(new(1, "completed", new(12, 4, 1), "first-response"), ct);
            await input.Knowledge.ReserveContinuationAsync(ct);
            await input.Knowledge.ObserveInvocationAsync(new(2, "completed", new(8, 3, 0), "lookup-response"), ct);
            return new("The next step is a corruption pilot.", [new("Corruption reference", "https://example.org/corruption", "Checksums expose corruption.")],
                [new("A checksum pilot distinguishes the options.", [0], "medium")], [], new(20, 7, 1));
        };
        using var worker = host.Worker(); await worker.StartAsync(default);
        try
        {
            await Good<CampaignDetail>(await client.PostAsJsonAsync($"/api/campaigns/{fixture.CampaignId}/retry", new CampaignRetryRequest(1, fixture.ScopeId, fixture.FailedTaskId)));
            var done = await Wait(client, fixture.CampaignId, d => d.Retries.SingleOrDefault()?.Status == "completed");
            Assert.Equal(1, calls); Assert.Equal(1, host.Lead.Calls); Assert.Equal(6, done.Campaign.ModelCallsUsed); Assert.Equal(4, done.Campaign.ResearchCallsUsed);
            Assert.Equal(2, done.Tasks.Count); Assert.Equal(2, done.Scopes.Single().TasksStarted); Assert.Equal(1, done.Campaign.Version);
            Assert.Equal(3, done.Accounting!.RecentInvocations.Count(i => i.Model == "model-after"));
            Assert.Single(done.Accounting.RecentInvocations, i => i.Model == "model-after" && i.Purpose == "evidenceLookup");
            Assert.Single(done.Accounting.RecentInvocations, i => i.Model is null);
            Assert.Equal("failed", done.Retries.Single().PreviousStatus); Assert.Equal("A prior attempt failed.", done.Retries.Single().PreviousError);
        }
        finally { await worker.StopAsync(default); }
    }

    [Theory]
    [InlineData("milestone")]
    [InlineData("approval")]
    [InlineData("redirect")]
    public async Task Deliberate_continuation_adopts_current_model_and_only_redirect_changes_the_objective(string action)
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var fixture = await Seed(host, client);
        if (action == "approval")
        {
            using var services = host.Services.CreateScope(); var db = services.ServiceProvider.GetRequiredService<AtlasDb>();
            (await db.Set<ResearchCampaign>().SingleAsync()).Status = "awaitingApproval";
            var area = await db.Set<CampaignScope>().SingleAsync(); area.Status = "pending"; area.TaskQuestions = ["A newly approved question?"];
            await db.SaveChangesAsync();
        }
        host.Engine.InfoHandler = () => Selection("model-after");
        var response = action switch
        {
            "milestone" => await client.PostAsJsonAsync($"/api/campaigns/{fixture.CampaignId}/milestones", new SetCampaignMilestoneRequest(1, "Next pilot", "Which prototype should be built?", "Select a measurable pilot.")),
            "approval" => await client.PostAsJsonAsync($"/api/campaigns/{fixture.CampaignId}/scopes/{fixture.ScopeId}/decision", new CampaignScopeDecision("approve", 3)),
            _ => await client.PostAsJsonAsync($"/api/campaigns/{fixture.CampaignId}/control", new CampaignControlRequest("redirect", 1, "Assess a different evidence portability objective."))
        };
        var changed = await Good<CampaignDetail>(response);
        Assert.Equal("model-after", changed.Campaign.Model); Assert.Equal("queued", changed.Campaign.Status);
        Assert.Equal(action == "redirect" ? 2 : 1, changed.Campaign.Version);
        Assert.Equal(3, changed.Campaign.ModelCallsUsed); Assert.Equal(2, changed.Campaign.ResearchCallsUsed);
        Assert.Equal(12, changed.Campaign.MaxModelCalls); Assert.Single(changed.Events, e => e.Kind == "providerChanged");
    }

    [Theory]
    [InlineData("queued")]
    [InlineData("running")]
    public async Task Active_execution_cannot_be_rebound_and_owner_provider_configuration_remains_guarded(string status)
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var fixture = await Seed(host, client);
        using (var services = host.Services.CreateScope())
        { var db = services.ServiceProvider.GetRequiredService<AtlasDb>(); (await db.Set<ResearchCampaign>().SingleAsync()).Status = status; await db.SaveChangesAsync(); }
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync("/api/provider/config", new { mode = "demo" })).StatusCode);
        host.Engine.InfoHandler = () => Selection("model-after"); // Simulate an external change after acceptance.
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"/api/campaigns/{fixture.CampaignId}/control", new CampaignControlRequest("resume", 1))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"/api/campaigns/{fixture.CampaignId}/milestones", new SetCampaignMilestoneRequest(1, "A milestone", "A new question?", "Some criteria."))).StatusCode);
        var unchanged = await Detail(client, fixture.CampaignId);
        Assert.Equal("model-before", unchanged.Campaign.Model); Assert.DoesNotContain(unchanged.Events, e => e.Kind == "providerChanged");
        Assert.False(unchanged.ProviderSelection!.CanContinueWithCurrent);
    }

    [Fact]
    public async Task Selection_changed_after_acceptance_pauses_without_dispatching_under_another_model()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var fixture = await Seed(host, client);
        using var worker = host.Worker();
        host.Engine.InfoHandler = () => Selection("model-after"); await Resume(client, fixture);
        host.Engine.InfoHandler = () => Selection("unexpected-model");
        await worker.StartAsync(default);
        try
        {
            var paused = await Wait(client, fixture.CampaignId, d => d.Campaign.Status == "paused");
            Assert.Equal(0, host.Lead.Calls); Assert.Equal(3, paused.Campaign.ModelCallsUsed);
            Assert.Equal("model-after", paused.Campaign.Model); Assert.Contains("explicitly resume", paused.Campaign.Error);
            Assert.Equal(3, paused.Accounting!.RecentInvocations.Count);
        }
        finally { await worker.StopAsync(default); }
    }

    [Fact]
    public async Task Paused_old_response_cannot_change_model_until_stopped_or_publish_into_a_new_retry()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var fixture = await Seed(host, client);
        var oldEntered = new TaskCompletionSource<ReadOnlyKnowledgeSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldRelease = new TaskCompletionSource<ResearchOutput>(TaskCreationOptions.RunContinuationsAsynchronously);
        var newEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var newRelease = new TaskCompletionSource<ResearchOutput>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Engine.ResearchHandler = (input, _) => { oldEntered.SetResult(input.Knowledge!); return oldRelease.Task; };
        using var worker = host.Worker(); await worker.StartAsync(default);
        try
        {
            await Good<CampaignDetail>(await client.PostAsJsonAsync($"/api/campaigns/{fixture.CampaignId}/retry", new CampaignRetryRequest(1, fixture.ScopeId, fixture.FailedTaskId)));
            var oldKnowledge = await oldEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Good<CampaignDetail>(await client.PostAsJsonAsync($"/api/campaigns/{fixture.CampaignId}/control", new CampaignControlRequest("pause", 1)));
            host.Engine.InfoHandler = () => Selection("model-after");
            Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"/api/campaigns/{fixture.CampaignId}/retry", new CampaignRetryRequest(1, fixture.ScopeId, fixture.FailedTaskId))).StatusCode);
            await Assert.ThrowsAsync<AtlasProblem>(() => oldKnowledge.ReserveContinuationAsync(default));
            await oldKnowledge.ObserveInvocationAsync(new(1, "completed", new(17, 3, 0), "late-response"), default);
            oldRelease.SetResult(new("This stale answer must not be saved.", [], [new("Late old-model finding must be discarded.", [], "low")], []));
            var runtime = host.Services.GetRequiredService<CampaignRuntime>();
            for (var i = 0; i < 100 && runtime.IsRunning(fixture.CampaignId); i++) await Task.Delay(25);
            Assert.False(runtime.IsRunning(fixture.CampaignId));
            var stopped = await Detail(client, fixture.CampaignId);
            var lateReceipt = Assert.Single(stopped.Accounting!.RecentInvocations, i => i.ProviderResponseId == "late-response");
            Assert.Equal("model-before", lateReceipt.Model); Assert.Equal("cancelled", lateReceipt.Outcome); Assert.Equal(17, lateReceipt.InputTokens);

            host.Engine.ResearchHandler = (_, _) => { newEntered.SetResult(); return newRelease.Task; };
            await Good<CampaignDetail>(await client.PostAsJsonAsync($"/api/campaigns/{fixture.CampaignId}/retry", new CampaignRetryRequest(1, fixture.ScopeId, fixture.FailedTaskId)));
            await newEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            // Even though the same task and objective are now running again, the old
            // lookup session cannot reserve a call against the new model's execution.
            await Assert.ThrowsAsync<AtlasProblem>(() => oldKnowledge.ReserveContinuationAsync(default));
            newRelease.SetResult(new("The new-model pilot is useful.", [], [new("Demo new-model finding.", [], "low")], []));
            var done = await Wait(client, fixture.CampaignId, d => d.Retries.Any(r => r.Status == "completed"));
            Assert.Equal("model-after", done.Campaign.Model); Assert.Equal(6, done.Campaign.ModelCallsUsed);
            Assert.Equal(1, done.Campaign.Version); Assert.Equal(2, done.Retries.Count);
            using var services = host.Services.CreateScope(); var db = services.ServiceProvider.GetRequiredService<AtlasDb>();
            Assert.False(await db.Findings.AnyAsync(f => f.Text.Contains("Late old-model")));
            Assert.True(await db.Findings.AnyAsync(f => f.Text.Contains("new-model finding")));
        }
        finally
        {
            oldRelease.TrySetResult(new("Stopped old attempt.", [], [], [])); newRelease.TrySetResult(new("Stopped new attempt.", [], [], []));
            await worker.StopAsync(default);
        }
    }

    [Theory]
    [InlineData("reject", "rejected")]
    [InlineData("defer", "deferred")]
    public async Task Scope_review_is_saved_when_provider_is_disconnected_without_starting_work(string decision, string expected)
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var fixture = await Seed(host, client);
        using (var services = host.Services.CreateScope())
        {
            var db = services.ServiceProvider.GetRequiredService<AtlasDb>();
            (await db.Set<ResearchCampaign>().SingleAsync()).Status = "awaitingApproval";
            (await db.Set<CampaignScope>().SingleAsync()).Status = "pending"; await db.SaveChangesAsync();
        }
        host.Engine.InfoHandler = () => Selection("model-after", configured: false);
        var reviewed = await Good<CampaignDetail>(await client.PostAsJsonAsync($"/api/campaigns/{fixture.CampaignId}/scopes/{fixture.ScopeId}/decision", new CampaignScopeDecision(decision)));
        Assert.Equal(expected, reviewed.Scopes.Single().Status); Assert.Equal("paused", reviewed.Campaign.Status);
        Assert.Equal("model-before", reviewed.Campaign.Model); Assert.Equal(3, reviewed.Campaign.ModelCallsUsed);
        Assert.False(reviewed.ProviderSelection!.Configured); Assert.Contains("decision was saved", reviewed.Campaign.Error);
    }

    [Fact]
    public async Task Existing_database_and_old_exports_keep_unknown_invocation_models_instead_of_inheriting_campaign_model()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); await Seed(host, client);
        using (var services = host.Services.CreateScope())
        {
            var db = services.ServiceProvider.GetRequiredService<AtlasDb>();
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"CampaignInvocations\" DROP COLUMN \"Provider\";");
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"CampaignInvocations\" DROP COLUMN \"Model\";");
            await WorkflowSchemaUpgrade.ApplyAsync(db); await WorkflowSchemaUpgrade.ApplyAsync(db);
            Assert.All(await db.Set<CampaignInvocation>().AsNoTracking().ToListAsync(), i => { Assert.Null(i.Provider); Assert.Null(i.Model); });
        }
        var backup = (await client.GetFromJsonAsync<JsonObject>("/api/export"))!;
        foreach (var invocation in backup["campaignInvocations"]!.AsArray())
        { invocation!.AsObject().Remove("provider"); invocation.AsObject().Remove("model"); }
        var restored = await Good<JsonElement>(await client.PostAsJsonAsync("/api/workspaces/restore", new { backup }));
        var workspaceId = restored.GetProperty("workspace").GetProperty("id").GetString();
        using var check = host.Services.CreateScope(); var database = check.ServiceProvider.GetRequiredService<AtlasDb>();
        var campaign = await database.Set<ResearchCampaign>().SingleAsync(c => c.WorkspaceId == workspaceId);
        Assert.Equal("model-before", campaign.Model);
        Assert.All(await database.Set<CampaignInvocation>().Where(i => i.CampaignId == campaign.Id).ToListAsync(),
            i => { Assert.Null(i.Provider); Assert.Null(i.Model); });
    }
}
