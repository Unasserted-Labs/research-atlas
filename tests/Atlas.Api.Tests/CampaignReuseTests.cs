using System.Net.Http.Json;
using Atlas.Api.Campaigns;
using Atlas.Api.Data;
using Atlas.Api.Knowledge;
using Atlas.Api.Research;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Atlas.Api.Tests;

public sealed class CampaignReuseTests
{
    private const string Objective = "Identify the simplest useful evidence provenance architecture.";
    private static void ConfigureLead(CampaignHost host) => host.Lead.Handler = (input, _) => Task.FromResult(
        input.Tasks.Any(t => t.Status == "completed")
            ? new CampaignReview("needsExperiment", "Saved evidence supports a targeted prototype.", "", "Check stable citation identity across restart; pass if identity is preserved.", input.Context.AllowedSourceIds, [], [], [])
            : new CampaignReview("continue", "Review the identity invariant.", "", "", [], [],
                [new(input.Campaign.ScopeNodeId, false, "Evidence identity", "Understand saved citation identity.", "Which invariant is sufficient?", "A minimal useful prototype.", "Saved evidence identity only.", ["Which invariants preserve evidence identity?"])], []));
    private static ResearchOutput Output() => new("Stable identity can be verified with a small replay experiment.",
        [new("Reference", "https://example.org/reuse", "The original identity must survive replay.")],
        [new("Stable evidence identifiers preserve citation links.", [0], "medium")], []);
    private static async Task<CampaignDetail> Wait(HttpClient client, string id, string status)
    {
        for (var attempt = 0; attempt < 400; attempt++)
        {
            var detail = (await client.GetFromJsonAsync<CampaignDetail>($"/api/campaigns/{id}"))!;
            if (detail.Campaign.Status == status) return detail;
            Assert.NotEqual("failed", detail.Campaign.Status);
            await Task.Delay(25);
        }
        throw new TimeoutException($"Campaign did not reach {status}.");
    }
    private static async Task<CampaignDetail> Start(HttpClient client, string conversation, string root, string objective = Objective)
    {
        var response = await client.PostAsJsonAsync("/api/campaigns", new CreateCampaignRequest(conversation, root, objective));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return await Wait(client, (await response.Content.ReadFromJsonAsync<CampaignDetail>())!.Campaign.Id, "awaitingApproval");
    }
    private static async Task Approve(HttpClient client, CampaignDetail detail)
    {
        var response = await client.PostAsJsonAsync($"/api/campaigns/{detail.Campaign.Id}/scopes/{detail.Scopes.Single().Id}/decision", new CampaignScopeDecision("approve"));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
    }
    private static async Task<string> Conversation(CampaignHost host, string workspace, string root)
    {
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        var conversation = new Conversation { WorkspaceId = workspace, Title = "Independent review", Mode = "research", ScopeNodeIds = [root] };
        db.Add(conversation); await db.SaveChangesAsync(); return conversation.Id;
    }

    [Fact]
    public async Task Identical_investigation_reuses_its_evidence_and_changed_result_invalidates_saved_summary()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var setup = await host.Setup(client);
        ConfigureLead(host); var researchCalls = 0;
        host.Engine.ResearchHandler = (_, _) => { Interlocked.Increment(ref researchCalls); return Task.FromResult(Output()); };
        using var worker = host.Worker(); await worker.StartAsync(default);
        try
        {
            var first = await Start(client, setup.Conversation, setup.Root); await Approve(client, first);
            first = await Wait(client, first.Campaign.Id, "needsExperiment");
            Assert.Equal(1, researchCalls); var originalTask = Assert.Single(first.Tasks); Assert.NotEmpty(originalTask.ReuseKey); Assert.NotEmpty(originalTask.ResultKey);
            var second = await Start(client, await Conversation(host, setup.Workspace, setup.Root), setup.Root); await Approve(client, second);
            second = await Wait(client, second.Campaign.Id, "needsExperiment");
            Assert.Equal(1, researchCalls); Assert.Equal(0, second.Campaign.ResearchCallsUsed); Assert.Equal(2, second.Campaign.ModelCallsUsed);
            var reused = Assert.Single(second.Tasks); Assert.Empty(reused.FindingIds); Assert.Equal(originalTask.FindingIds, reused.ReusedFindingIds);
            Assert.Equal(originalTask.SourceIds, reused.ReusedSourceIds); Assert.Contains(second.Events, e => e.Kind == "taskReused");
            using (var scope = host.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AtlasDb>(); Assert.Single(await db.Findings.ToListAsync());
                var finding = await db.Findings.SingleAsync(); finding.Text = "The recorded trial contradicts the previous identity claim."; finding.Kind = "contradiction";
                await db.SaveChangesAsync();
            }
            var third = await Start(client, await Conversation(host, setup.Workspace, setup.Root), setup.Root); await Approve(client, third);
            third = await Wait(client, third.Campaign.Id, "needsExperiment");
            Assert.Equal(2, researchCalls); Assert.Equal(1, third.Campaign.ResearchCallsUsed);
            Assert.DoesNotContain(third.Events, e => e.Kind == "taskReused");
        }
        finally { await worker.StopAsync(default); }
    }

    [Fact]
    public async Task Concurrent_identical_authorized_investigations_share_one_call_then_both_leads_integrate_the_result()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var setup = await host.Setup(client);
        ConfigureLead(host); var researchCalls = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Engine.ResearchHandler = async (_, ct) => { Interlocked.Increment(ref researchCalls); started.TrySetResult(); await release.Task.WaitAsync(ct); return Output(); };
        using var worker = host.Worker(); await worker.StartAsync(default);
        try
        {
            var first = await Start(client, setup.Conversation, setup.Root); await Approve(client, first);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var second = await Start(client, await Conversation(host, setup.Workspace, setup.Root), setup.Root); await Approve(client, second);
            CampaignDetail? waiting = null;
            for (var i = 0; i < 200; i++)
            {
                waiting = await client.GetFromJsonAsync<CampaignDetail>($"/api/campaigns/{second.Campaign.Id}");
                if (waiting!.Events.Any(e => e.Kind == "sharedInvestigation")) break;
                await Task.Delay(25);
            }
            Assert.Contains(waiting!.Events, e => e.Kind == "sharedInvestigation"); Assert.Equal(1, researchCalls);
            release.TrySetResult();
            var firstResult = await Wait(client, first.Campaign.Id, "needsExperiment");
            var secondResult = await Wait(client, second.Campaign.Id, "needsExperiment");
            Assert.Equal(1, researchCalls); Assert.Equal(1, firstResult.Campaign.ResearchCallsUsed); Assert.Equal(0, secondResult.Campaign.ResearchCallsUsed);
            Assert.Contains(secondResult.Events, e => e.Kind == "taskReused"); Assert.NotEmpty(secondResult.Campaign.PrototypeBrief);
        }
        finally { release.TrySetResult(); await worker.StopAsync(default); }
    }

    [Fact]
    public async Task Different_objective_does_not_reuse_a_task_merely_because_its_question_matches()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var setup = await host.Setup(client);
        ConfigureLead(host); var calls = 0; host.Engine.ResearchHandler = (_, _) => { Interlocked.Increment(ref calls); return Task.FromResult(Output()); };
        using var worker = host.Worker(); await worker.StartAsync(default);
        try
        {
            var first = await Start(client, setup.Conversation, setup.Root); await Approve(client, first); await Wait(client, first.Campaign.Id, "needsExperiment");
            var second = await Start(client, await Conversation(host, setup.Workspace, setup.Root), setup.Root, "Identify evidence provenance limits in hostile imported documents.");
            await Approve(client, second); var result = await Wait(client, second.Campaign.Id, "needsExperiment");
            Assert.Equal(2, calls); Assert.DoesNotContain(result.Events, e => e.Kind == "taskReused");
        }
        finally { await worker.StopAsync(default); }
    }

    [Fact]
    public async Task Saved_results_are_reused_after_research_allowance_is_spent_while_preserving_final_synthesis()
    {
        using var host = new CampaignHost(); using var client = host.CreateClient(); var setup = await host.Setup(client);
        var known = await AtlasFactory.CreateAsync(client, setup.Root, "Evidence identity");
        var other = await AtlasFactory.CreateAsync(client, setup.Root, "Write recovery");
        ProposedCampaignScope Identity() => new(known, false, "Evidence identity", "Understand saved citation identity.", "Which invariant is sufficient?", "A minimal useful prototype.", "Saved evidence identity only.", ["Which invariants preserve evidence identity?"]);
        host.Lead.Handler = (input, _) => Task.FromResult(input.Tasks.Any(t => t.Status == "completed")
            ? new CampaignReview("needsExperiment", "The saved and newly investigated evidence support a controlled prototype.", "", "Test stable identity and recovery across a restart.", input.Context.AllowedSourceIds, [], [], [])
            : new CampaignReview("continue", "Two bounded checks can answer the objective.", "", "", [], [],
                input.Campaign.ScopeNodeId == known ? [Identity()] :
                [new(other, false, "Recovery", "Understand incomplete writes.", "Can an incomplete write be rejected?", "Recovery evidence.", "Incomplete writes only.", ["Can an incomplete write be rejected?"]), Identity()], []));
        var calls = 0; var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Engine.ResearchHandler = async (input, ct) =>
        {
            Interlocked.Increment(ref calls);
            if (input.Question.Contains("Can an incomplete write be rejected?")) { entered.TrySetResult(); await release.Task.WaitAsync(ct); }
            return Output();
        };
        using var worker = host.Worker(); await worker.StartAsync(default);
        try
        {
            var original = await Start(client, setup.Conversation, known); await Approve(client, original);
            await Wait(client, original.Campaign.Id, "needsExperiment");
            var response = await client.PostAsJsonAsync("/api/campaigns", new CreateCampaignRequest(setup.Conversation, setup.Root, Objective, new(3, 1, 2, 30)));
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            var next = await Wait(client, (await response.Content.ReadFromJsonAsync<CampaignDetail>())!.Campaign.Id, "awaitingApproval");
            var recovery = next.Scopes.Single(s => s.NodeId == other); var saved = next.Scopes.Single(s => s.NodeId == known);
            Assert.True((await client.PostAsJsonAsync($"/api/campaigns/{next.Campaign.Id}/scopes/{recovery.Id}/decision", new CampaignScopeDecision("approve", 1))).IsSuccessStatusCode);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True((await client.PostAsJsonAsync($"/api/campaigns/{next.Campaign.Id}/scopes/{saved.Id}/decision", new CampaignScopeDecision("approve", 1))).IsSuccessStatusCode);
            release.TrySetResult(); var result = await Wait(client, next.Campaign.Id, "needsExperiment");
            Assert.Equal(2, calls); Assert.Equal(3, result.Campaign.ModelCallsUsed); Assert.Equal(1, result.Campaign.ResearchCallsUsed);
            Assert.Equal(2, result.Campaign.TasksCompleted); Assert.All(result.Tasks, t => Assert.Equal("completed", t.Status));
            Assert.Single(result.Events, e => e.Kind == "taskReused"); Assert.NotEmpty(result.Campaign.PrototypeBrief);
        }
        finally { release.TrySetResult(); await worker.StopAsync(default); }
    }

    [Fact]
    public async Task Overlapping_scopes_have_one_bounded_context_without_duplicate_evidence_counts()
    {
        using var host = new AtlasFactory(); host.Configuration["Research:ContextCharacters"] = "2400";
        using var client = host.CreateClient(); var root = await host.SetupAsync(client); var child = await AtlasFactory.CreateAsync(client, root, "Identity");
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        var source = new Source { Id = child, NodeId = child, Title = "Reference", Url = "https://example.org/identity", Excerpt = "Stable identity." };
        db.Sources.Add(source); db.Findings.Add(new Finding { Id = child, NodeId = child, Text = "Stable identity persists across replay.", SourceIds = [source.Id] }); await db.SaveChangesAsync();
        var builder = scope.ServiceProvider.GetRequiredService<ContextBuilder>();
        var one = await builder.BuildForQuestionAsync(root, "identity", default);
        var overlap = await builder.BuildForScopesAsync([root, child], "identity", default);
        Assert.Equal(one.FindingCount, overlap.FindingCount); Assert.Equal(one.SourceCount, overlap.SourceCount);
        Assert.Single(overlap.AllowedSourceIds); Assert.True(overlap.Text.Length <= 2400); Assert.Equal(one.Text, overlap.Text);
    }
}
