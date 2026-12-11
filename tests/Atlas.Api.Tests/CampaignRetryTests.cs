using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Atlas.Api.Campaigns;
using Atlas.Api.Data;
using Atlas.Api.Research;
using Atlas.Api.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Atlas.Api.Tests;

public sealed class CampaignRetryTests
{
    private sealed record Fixture(string CampaignId, string ScopeId, string FailedId, string CompletedId, string QueuedId);

    private static string Key(string question) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(question.ToLowerInvariant()))).ToLowerInvariant();
    private static async Task<T> Success<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }
    private static async Task<Fixture> Seed(CampaignHost host, HttpClient client)
    {
        var setup = await host.Setup(client);
        var detail = await Success<CampaignDetail>(await client.PostAsJsonAsync("/api/campaigns",
            new CreateCampaignRequest(setup.Conversation, setup.Root, "Compare useful approaches without repeating finished research.", new(12, 6, 3, 30))));
        using var services = host.Services.CreateScope(); var db = services.ServiceProvider.GetRequiredService<AtlasDb>();
        var campaign = await db.Set<ResearchCampaign>().SingleAsync(c => c.Id == detail.Campaign.Id);
        campaign.Status = "failed"; campaign.Phase = "researching"; campaign.Error = "Original investigator failed.";
        campaign.ModelCallsUsed = 3; campaign.ResearchCallsUsed = 2; campaign.TasksCompleted = 1;
        campaign.ActiveSeconds = 4; campaign.InputTokens = 70; campaign.OutputTokens = 20; campaign.ObservedSearchCalls = 1;
        var area = new CampaignScope { CampaignId = campaign.Id, ObjectiveVersion = 1, NodeId = setup.Root, Title = "Activation concepts",
            Description = "Compare independent fragment motion.", Question = "Which activation approach is suitable?", Boundaries = "Only fragment activation.",
            ExpectedOutcome = "An evidence-backed discriminating pilot.", Status = "approved", MaxTasks = 3, TasksStarted = 3, DecidedAt = DateTime.UtcNow.AddMinutes(-3),
            TaskQuestions = ["What is already known?", "When does released matter acquire independent motion?", "Which unrelated followup remains queued?"] };
        db.Add(area);
        var source = new Source { NodeId = setup.Root, Title = "Existing reference", Url = "https://example.org/existing", Excerpt = "Completed earlier." };
        var finding = new Finding { NodeId = setup.Root, Text = "Previously reviewed evidence.", SourceIds = [source.Id], Confidence = "medium" };
        db.AddRange(source, finding);
        CampaignTask Task(string question, string status) => new() { CampaignId = campaign.Id, ScopeId = area.Id, ObjectiveVersion = 1,
            NodeId = setup.Root, Title = area.Title, Question = question, QuestionKey = Key(question), Status = status, CreatedAt = DateTime.UtcNow.AddMinutes(-2) };
        var completed = Task("What is already known?", "completed"); completed.Summary = "Keep this completed sibling intact.";
        completed.FindingIds = [finding.Id]; completed.SourceIds = [source.Id]; completed.StartedAt = DateTime.UtcNow.AddMinutes(-2); completed.CompletedAt = DateTime.UtcNow.AddMinutes(-1);
        var failed = Task("When does released matter acquire independent motion?", "failed"); failed.Error = "[investigator] Original provider failure.";
        failed.Summary = "Previous partial diagnostic."; failed.StartedAt = DateTime.UtcNow.AddSeconds(-40); failed.CompletedAt = DateTime.UtcNow.AddSeconds(-30);
        failed.InputTokens = 50; failed.OutputTokens = 10; failed.ObservedSearchCalls = 1;
        var queued = Task("Which unrelated followup remains queued?", "queued");
        db.AddRange(completed, failed, queued);
        db.Add(new CampaignEvent { CampaignId = campaign.Id, ObjectiveVersion = 1, Kind = "failed", TaskId = failed.Id, ScopeId = area.Id, Summary = failed.Error });
        await db.SaveChangesAsync();
        return new(campaign.Id, area.Id, failed.Id, completed.Id, queued.Id);
    }
    private static async Task<CampaignDetail> Retry(HttpClient client, Fixture fixture) => await Success<CampaignDetail>(await client.PostAsJsonAsync(
        $"/api/campaigns/{fixture.CampaignId}/retry", new CampaignRetryRequest(1, fixture.ScopeId, fixture.FailedId)));
    private static async Task<CampaignDetail> Wait(HttpClient client, Fixture fixture, Func<CampaignDetail, bool> reached)
    {
        for (var i = 0; i < 240; i++)
        {
            var detail = (await client.GetFromJsonAsync<CampaignDetail>($"/api/campaigns/{fixture.CampaignId}"))!;
            if (reached(detail)) return detail;
            await Task.Delay(25);
        }
        throw new TimeoutException("Selected retry did not reach the expected state.");
    }
    private static ResearchOutput Result() => new("A source-backed candidate is ready for a pilot.",
        [new("Activation reference", "https://example.org/activation", "Release timing changes independent motion.")],
        [new("Release timing needs a discriminating pilot.", [0], "medium")], [], new(20, 10, 1));

    [Fact]
    public async Task Retry_preserves_prior_attempt_and_only_runs_selected_task_and_one_review_at_exhausted_logical_task_limit()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var fixture = await Seed(host, client);
        using (var services = host.Services.CreateScope())
        {
            var db = services.ServiceProvider.GetRequiredService<AtlasDb>();
            db.Add(new CampaignMilestone { CampaignId = fixture.CampaignId, ObjectiveVersion = 1, Title = "Choose a pilot",
                Question = "Which concepts merit an experiment?", SuccessCriteria = "Complete the authorized concept comparison." });
            await db.SaveChangesAsync();
        }
        var calls = 0;
        host.Engine.ResearchHandler = (input, _) => { Interlocked.Increment(ref calls); Assert.Contains("When does released matter", input.Question); return Task.FromResult(Result()); };
        host.Lead.Handler = (input, _) =>
        {
            Assert.Contains("single review", input.Instructions); Assert.DoesNotContain(input.Tasks, t => t.Id == fixture.QueuedId);
            return Task.FromResult(new CampaignReview("continue", "The result suggests one optional followup.", "", "", input.Context.AllowedSourceIds, ["Does the pilot support this mechanism?"],
                [new(input.Campaign.ScopeNodeId, false, "New optional area", "Additional direction.", "Should another method be tried?", "Another candidate.", "A separate direction.", ["Which alternative is useful?"])],
                [new(fixture.ScopeId, "A followup that must not run automatically.")], new(10, 5, 0))
            { MilestoneAssessment = new(input.Lifecycle.CurrentMilestoneId!, "completed", "The selected finding is claimed to resolve the entire milestone.") });
        };
        using var worker = host.Worker(); await worker.StartAsync(default);
        try
        {
            var requested = await Retry(client, fixture);
            Assert.Equal(3, requested.Tasks.Count); Assert.Equal(3, requested.Scopes.Single().TasksStarted);
            Assert.Equal(3, requested.Campaign.ModelCallsUsed); Assert.Equal(2, requested.Campaign.ResearchCallsUsed);
            var old = requested.Retries.Single(); Assert.Equal("failed", old.PreviousStatus); Assert.Contains("Original provider failure", old.PreviousError);
            Assert.Equal(50, old.PreviousInputTokens); Assert.Equal(10, old.PreviousOutputTokens); Assert.Equal(1, old.PreviousObservedSearchCalls);
            Assert.NotNull(old.PreviousStartedAt); Assert.NotNull(old.PreviousCompletedAt);
            var done = await Wait(client, fixture, d => d.Retries.Single().Status == "completed");
            Assert.Equal("paused", done.Campaign.Status); Assert.Equal(1, calls); Assert.Equal(1, host.Lead.Calls);
            Assert.Equal(5, done.Campaign.ModelCallsUsed); Assert.Equal(3, done.Campaign.ResearchCallsUsed); Assert.Equal(2, done.Campaign.TasksCompleted);
            Assert.True(done.Campaign.ActiveSeconds >= 4); Assert.Equal(3, done.Tasks.Count); Assert.Single(done.Scopes);
            Assert.Equal("queued", done.Tasks.Single(t => t.Id == fixture.QueuedId).Status);
            var preserved = done.Tasks.Single(t => t.Id == fixture.CompletedId);
            Assert.Equal("Keep this completed sibling intact.", preserved.Summary); Assert.Single(preserved.FindingIds); Assert.Single(preserved.SourceIds);
            Assert.Equal("completed", done.Tasks.Single(t => t.Id == fixture.FailedId).Status);
            Assert.Contains("must not run automatically", done.Retries.Single().FollowUpProposal);
            Assert.Contains("New optional area", done.Retries.Single().FollowUpProposal);
            Assert.NotNull(done.Retries.Single().InvestigationOperationId); Assert.NotNull(done.Retries.Single().ReviewId);
            Assert.Contains(done.Events, e => e.Kind == "failed" && e.TaskId == fixture.FailedId);
            Assert.Equal("active", done.Lifecycle!.Milestones.Single().Status); Assert.Contains("does not complete the broader milestone", done.Campaign.Summary);
        }
        finally { await worker.StopAsync(default); }
    }

    [Theory]
    [InlineData("version")]
    [InlineData("cancelled")]
    [InlineData("running")]
    [InlineData("superseded")]
    [InlineData("completedTask")]
    [InlineData("ambiguous")]
    [InlineData("researchBudget")]
    [InlineData("modelBudget")]
    [InlineData("timeBudget")]
    public async Task Retry_rejects_invalid_scope_target_state_and_exhausted_allowances_without_resetting_usage(string condition)
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var fixture = await Seed(host, client);
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>(); var campaign = await db.Set<ResearchCampaign>().SingleAsync();
            if (condition is "cancelled" or "running") campaign.Status = condition;
            if (condition == "superseded") (await db.Set<CampaignScope>().SingleAsync()).Status = "superseded";
            if (condition == "completedTask") (await db.Set<CampaignTask>().SingleAsync(t => t.Id == fixture.FailedId)).Status = "completed";
            if (condition == "ambiguous") (await db.Set<CampaignTask>().SingleAsync(t => t.Id == fixture.QueuedId)).Status = "failed";
            if (condition == "researchBudget") campaign.ResearchCallsUsed = 6;
            if (condition == "modelBudget") campaign.ModelCallsUsed = 11;
            if (condition == "timeBudget") campaign.ActiveSeconds = 1800;
            await db.SaveChangesAsync();
        }
        var response = await client.PostAsJsonAsync($"/api/campaigns/{fixture.CampaignId}/retry",
            new CampaignRetryRequest(condition == "version" ? 2 : 1, fixture.ScopeId, condition == "ambiguous" ? null : fixture.FailedId));
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using var check = host.Services.CreateScope(); var database = check.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Empty(await database.Set<CampaignRetrySelection>().ToListAsync());
        var preserved = await database.Set<ResearchCampaign>().SingleAsync();
        Assert.Equal(condition == "modelBudget" ? 11 : 3, preserved.ModelCallsUsed);
        Assert.Equal(condition == "researchBudget" ? 6 : 2, preserved.ResearchCallsUsed);
        Assert.Equal(3, (await database.Set<CampaignScope>().SingleAsync()).TasksStarted);
    }

    [Fact]
    public async Task Restart_keeps_retry_selection_and_explicit_resume_cannot_dispatch_queued_siblings()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var fixture = await Seed(host, client);
        var requested = await Retry(client, fixture); var retryId = requested.Retries.Single().Id;
        using (var recovery = host.Worker()) { await recovery.RecoverInterruptedAsync(default); }
        var recovered = (await client.GetFromJsonAsync<CampaignDetail>($"/api/campaigns/{fixture.CampaignId}"))!;
        Assert.Equal("paused", recovered.Campaign.Status); Assert.Equal("interrupted", recovered.Retries.Single().Status);
        Assert.Equal(retryId, recovered.Retries.Single().Id); Assert.Equal(3, recovered.Campaign.ModelCallsUsed);
        var calls = 0; host.Engine.ResearchHandler = (input, _) => { calls++; Assert.Contains("When does released matter", input.Question); return Task.FromResult(Result()); };
        host.Lead.Handler = (input, _) => Task.FromResult(new CampaignReview("needsExperiment", "Pilot needed.", "", "Compare the leading concepts with intact and detached controls.", input.Context.AllowedSourceIds, [], [], []));
        using var worker = host.Worker(); await worker.StartAsync(default);
        try
        {
            await Success<CampaignDetail>(await client.PostAsJsonAsync($"/api/campaigns/{fixture.CampaignId}/control", new CampaignControlRequest("resume", 1, UseGlobalSettings: true)));
            var done = await Wait(client, fixture, d => d.Retries.Single().Status == "completed");
            Assert.Equal(1, calls); Assert.Equal(1, host.Lead.Calls); Assert.Equal("queued", done.Tasks.Single(t => t.Id == fixture.QueuedId).Status);
            Assert.Equal(3, done.Scopes.Single().MaxTasks); Assert.Equal(12, done.Campaign.MaxModelCalls); Assert.Equal("explicit", done.Policy!.Source);
        }
        finally { await worker.StopAsync(default); }
    }

    [Fact]
    public async Task Failed_retry_requires_another_explicit_retry_and_preserves_both_attempts_and_all_charges()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var fixture = await Seed(host, client);
        var calls = 0;
        host.Engine.ResearchHandler = (_, _) => ++calls == 1 ? throw new InvalidOperationException("A failed retry.") : Task.FromResult(Result());
        host.Lead.Handler = (input, _) => Task.FromResult(new CampaignReview("needsExperiment", "Pilot needed.", "", "Compare independent fragment motion.", input.Context.AllowedSourceIds, [], [], []));
        using var worker = host.Worker(); await worker.StartAsync(default);
        try
        {
            await Retry(client, fixture);
            var failed = await Wait(client, fixture, d => d.Campaign.Status == "failed");
            Assert.Equal("failed", failed.Retries.Single().Status); Assert.Equal(4, failed.Campaign.ModelCallsUsed); Assert.Equal(3, failed.Campaign.ResearchCallsUsed);
            var resume = await client.PostAsJsonAsync($"/api/campaigns/{fixture.CampaignId}/control", new CampaignControlRequest("resume", 1));
            Assert.Equal(HttpStatusCode.Conflict, resume.StatusCode); Assert.Equal(1, calls); Assert.Equal(0, host.Lead.Calls);
            await Retry(client, fixture);
            var done = await Wait(client, fixture, d => d.Retries.Count == 2 && d.Retries.Last().Status == "completed");
            Assert.Equal(2, calls); Assert.Equal(1, host.Lead.Calls); Assert.Equal(6, done.Campaign.ModelCallsUsed); Assert.Equal(4, done.Campaign.ResearchCallsUsed);
            Assert.Equal("superseded", done.Retries[0].Status); Assert.Contains("Original provider failure", done.Retries[0].PreviousError);
            Assert.Contains("[investigator]", done.Retries[1].PreviousError);
            Assert.NotEqual(done.Retries[0].InvestigationOperationId, done.Retries[1].InvestigationOperationId);
            Assert.Equal(3, done.Scopes.Single().TasksStarted); Assert.Equal("queued", done.Tasks.Single(t => t.Id == fixture.QueuedId).Status);
        }
        finally { await worker.StopAsync(default); }
    }

    [Fact]
    public async Task Global_settings_resume_preserves_explicit_budget_and_approved_area_allowances()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var fixture = await Seed(host, client);
        var settings = host.Services.GetRequiredService<GlobalSettingsStore>();
        settings.Update(new(settings.Current.Version, Research: settings.Current.Research with
        { EnableModelCallLimit = false, EnableResearchCallLimit = false, EnableTaskLimit = false, EnableDurationLimit = false }), host.Engine.Info.Model);
        var resumed = await Success<CampaignDetail>(await client.PostAsJsonAsync($"/api/campaigns/{fixture.CampaignId}/control", new CampaignControlRequest("resume", 1, UseGlobalSettings: true)));
        Assert.Equal("explicit", resumed.Policy!.Source); Assert.Equal(12, resumed.Campaign.MaxModelCalls); Assert.Equal(6, resumed.Campaign.MaxResearchCalls);
        Assert.Equal(3, resumed.Campaign.MaxTasks); Assert.Equal(30, resumed.Campaign.MaxDurationMinutes); Assert.Equal(3, resumed.Scopes.Single().MaxTasks);
        Assert.Equal(3, resumed.Campaign.ModelCallsUsed); Assert.Equal(2, resumed.Campaign.ResearchCallsUsed);
    }

    [Fact]
    public async Task Explicitly_stopping_failed_retry_preserves_failure_and_allows_later_general_continuation()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var fixture = await Seed(host, client);
        var questions = new List<string>();
        host.Engine.ResearchHandler = (input, _) =>
        {
            questions.Add(input.Question);
            if (questions.Count == 1) throw new InvalidOperationException("Stop after this failed retry.");
            return Task.FromResult(Result());
        };
        host.Lead.Handler = (input, _) => Task.FromResult(new CampaignReview("needsExperiment", "The remaining evidence supports a pilot.", "", "Compare the candidate with controls.", input.Context.AllowedSourceIds, [], [], []));
        using var worker = host.Worker(); await worker.StartAsync(default);
        try
        {
            await Retry(client, fixture);
            var failed = await Wait(client, fixture, d => d.Campaign.Status == "failed");
            var retry = failed.Retries.Single();
            var stale = await client.PostAsJsonAsync($"/api/campaigns/{fixture.CampaignId}/retry/stop", new CampaignRetryStopRequest(2, retry.Id));
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
            var stopped = await Success<CampaignDetail>(await client.PostAsJsonAsync($"/api/campaigns/{fixture.CampaignId}/retry/stop", new CampaignRetryStopRequest(1, retry.Id)));
            Assert.Equal("paused", stopped.Campaign.Status); Assert.Equal("cancelled", stopped.Retries.Single().Status);
            Assert.Equal(4, stopped.Campaign.ModelCallsUsed); Assert.Equal(3, stopped.Campaign.ResearchCallsUsed);
            Assert.Equal("failed", stopped.Tasks.Single(t => t.Id == fixture.FailedId).Status); Assert.Single(questions); Assert.Equal(0, host.Lead.Calls);
            Assert.Equal("queued", stopped.Tasks.Single(t => t.Id == fixture.QueuedId).Status);
            await Success<CampaignDetail>(await client.PostAsJsonAsync($"/api/campaigns/{fixture.CampaignId}/control", new CampaignControlRequest("resume", 1)));
            var done = await Wait(client, fixture, d => d.Campaign.Status == "needsExperiment");
            Assert.Equal(2, questions.Count); Assert.Contains("When does released matter", questions[0]);
            Assert.Contains("Which unrelated followup", questions[1]); Assert.Equal("failed", done.Tasks.Single(t => t.Id == fixture.FailedId).Status);
            Assert.Equal(6, done.Campaign.ModelCallsUsed); Assert.Equal(4, done.Campaign.ResearchCallsUsed);
        }
        finally { await worker.StopAsync(default); }
    }

    [Fact]
    public async Task Stopping_undispatched_retry_restores_prior_failure_without_queueing_it_on_a_later_resume()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var fixture = await Seed(host, client);
        var requested = await Retry(client, fixture);
        var active = await client.PostAsJsonAsync($"/api/campaigns/{fixture.CampaignId}/retry/stop", new CampaignRetryStopRequest(1, requested.Retries.Single().Id));
        Assert.Equal(HttpStatusCode.Conflict, active.StatusCode);
        await Success<CampaignDetail>(await client.PostAsJsonAsync($"/api/campaigns/{fixture.CampaignId}/control", new CampaignControlRequest("pause", 1)));
        var stopped = await Success<CampaignDetail>(await client.PostAsJsonAsync($"/api/campaigns/{fixture.CampaignId}/retry/stop", new CampaignRetryStopRequest(1, requested.Retries.Single().Id)));
        var task = stopped.Tasks.Single(t => t.Id == fixture.FailedId);
        Assert.Equal("failed", task.Status); Assert.Equal("[investigator] Original provider failure.", task.Error);
        Assert.Equal(50, task.InputTokens); Assert.Equal(3, stopped.Campaign.ModelCallsUsed); Assert.Equal(2, stopped.Campaign.ResearchCallsUsed);
        Assert.Equal("queued", stopped.Tasks.Single(t => t.Id == fixture.QueuedId).Status);
    }

    [Fact]
    public async Task Export_restore_retains_selected_retry_and_failed_attempt_snapshot_with_remapped_references()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var fixture = await Seed(host, client);
        var requested = await Retry(client, fixture);
        var backup = (await client.GetFromJsonAsync<JsonObject>("/api/export"))!;
        Assert.Single(backup["campaignRetries"]!.AsArray());
        await Success<JsonElement>(await client.PostAsJsonAsync("/api/workspaces/restore/validate", new { backup }));
        var restored = await Success<JsonElement>(await client.PostAsJsonAsync("/api/workspaces/restore", new { backup, name = "Restored focused retry" }));
        client.DefaultRequestHeaders.Add("X-Atlas-Workspace", restored.GetProperty("workspace").GetProperty("id").GetString());
        var campaign = Assert.Single((await client.GetFromJsonAsync<ResearchCampaign[]>("/api/campaigns"))!);
        var detail = (await client.GetFromJsonAsync<CampaignDetail>($"/api/campaigns/{campaign.Id}"))!;
        var selection = Assert.Single(detail.Retries);
        Assert.Equal("paused", campaign.Status); Assert.Equal("interrupted", selection.Status); Assert.Null(selection.CompletedAt);
        Assert.NotEqual(requested.Retries.Single().Id, selection.Id); Assert.NotEqual(fixture.FailedId, selection.TaskId); Assert.NotEqual(fixture.ScopeId, selection.ScopeId);
        Assert.Equal("[investigator] Original provider failure.", selection.PreviousError); Assert.Equal(50, selection.PreviousInputTokens);
        Assert.Equal(3, campaign.ModelCallsUsed); Assert.Equal(2, campaign.ResearchCallsUsed);
        Assert.Equal("queued", detail.Tasks.Single(t => t.Id == selection.TaskId).Status);
        Assert.Equal(detail.Scopes.Single().Id, selection.ScopeId); Assert.Equal(3, detail.Tasks.Count);
        var broken = backup.DeepClone().AsObject(); broken["campaignRetries"]![0]!["taskId"] = Guid.NewGuid().ToString();
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/workspaces/restore/validate", new { backup = broken })).StatusCode);
    }

    [Fact]
    public async Task Milestone_changed_during_retry_review_stops_after_that_assessment_and_preserves_a_followup_proposal()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var fixture = await Seed(host, client);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        host.Engine.ResearchHandler = (_, _) => { calls++; return Task.FromResult(Result()); };
        host.Lead.Handler = async (input, _) =>
        {
            entered.TrySetResult(); await release.Task;
            return new("needsExperiment", "Original milestone assessment.", "", "Test fragment activation with controls.", input.Context.AllowedSourceIds, [], [], [], new(10, 5, 0));
        };
        using var worker = host.Worker(); await worker.StartAsync(default);
        try
        {
            await Retry(client, fixture); await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Success<CampaignDetail>(await client.PostAsJsonAsync($"/api/campaigns/{fixture.CampaignId}/milestones",
                new SetCampaignMilestoneRequest(1, "Revised pilot", "Which candidate preserves momentum?", "A controlled comparison of fragment motion.")));
            release.TrySetResult();
            var done = await Wait(client, fixture, d => d.Retries.Single().CompletedAt != null);
            Assert.Equal("paused", done.Campaign.Status); Assert.Equal(1, calls); Assert.Equal(1, host.Lead.Calls);
            Assert.Equal("superseded", done.Reviews.Single().Status); Assert.Contains("revised milestone", done.Retries.Single().FollowUpProposal);
            Assert.Equal("queued", done.Tasks.Single(t => t.Id == fixture.QueuedId).Status);
            Assert.Equal(5, done.Campaign.ModelCallsUsed); Assert.Equal(3, done.Campaign.ResearchCallsUsed);
        }
        finally { release.TrySetResult(); await worker.StopAsync(default); }
    }

    [Fact]
    public async Task Increasing_an_approved_area_requires_explicit_limits_and_never_queues_or_resumes_work()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var fixture = await Seed(host, client);
        var route = $"/api/campaigns/{fixture.CampaignId}/scopes/{fixture.ScopeId}/decision";
        var original = await Success<CampaignDetail>(await client.PostAsJsonAsync(route, new CampaignScopeDecision("approve")));
        Assert.Equal(3, original.Scopes.Single().MaxTasks);
        Assert.DoesNotContain(original.Events, e => e.Kind == "scopeAllowanceChanged");
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(route, new CampaignScopeDecision("approve", 2))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(route, new CampaignScopeDecision("approve", 4))).StatusCode);
        await Success<CampaignDetail>(await client.PostAsJsonAsync($"/api/campaigns/{fixture.CampaignId}/budget", new CampaignBudgetChange(1, 12, 6, 6, 30)));
        var expanded = await Success<CampaignDetail>(await client.PostAsJsonAsync(route, new CampaignScopeDecision("approve", 5)));
        Assert.Equal(5, expanded.Scopes.Single().MaxTasks); Assert.Equal(3, expanded.Scopes.Single().TasksStarted);
        Assert.Equal(original.Scopes.Single().DecidedAt, expanded.Scopes.Single().DecidedAt);
        Assert.Equal(original.Campaign.Status, expanded.Campaign.Status); Assert.Equal(original.Campaign.Phase, expanded.Campaign.Phase);
        Assert.Equal(3, expanded.Campaign.ModelCallsUsed); Assert.Equal(2, expanded.Campaign.ResearchCallsUsed); Assert.Equal(3, expanded.Tasks.Count);
        Assert.Equal(original.Tasks.Select(t => (t.Id, t.Status)), expanded.Tasks.Select(t => (t.Id, t.Status)));
        Assert.Single(expanded.Events, e => e.Kind == "scopeAllowanceChanged"); Assert.Equal(0, host.Lead.Calls);
        var repeated = await Success<CampaignDetail>(await client.PostAsJsonAsync(route, new CampaignScopeDecision("approve")));
        Assert.Equal(5, repeated.Scopes.Single().MaxTasks); Assert.Single(repeated.Events, e => e.Kind == "scopeAllowanceChanged");
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(route, new CampaignScopeDecision("approve", 4))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(route, new CampaignScopeDecision("approve", 7))).StatusCode);
    }
}
