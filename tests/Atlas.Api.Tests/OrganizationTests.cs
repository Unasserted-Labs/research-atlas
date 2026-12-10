using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Atlas.Api.Data;
using Atlas.Api.Ingestion;
using Atlas.Api.Organization;
using Atlas.Api.Research;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Atlas.Api.Tests;

public sealed class OrganizationTestHost : ImportTestHost
{
    public OrganizationPlannerDouble Organizer { get; } = new();
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(services => { services.RemoveAll<IOrganizationPlanner>(); services.AddSingleton<IOrganizationPlanner>(Organizer); });
    }
    public async Task<OrganizationDetail> AnalyzeOrganizationAsync(HttpClient client, string id, string expected = "ready")
    {
        using var worker = ActivatorUtilities.CreateInstance<OrganizationWorker>(Services);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            for (var attempt = 0; attempt < 200; attempt++)
            {
                var detail = (await client.GetFromJsonAsync<OrganizationDetail>($"/api/organization/{id}"))!;
                if (detail.Status == expected) return detail;
                if (detail.Status == "failed") throw new Exception(detail.Error);
                await Task.Delay(25);
            }
            throw new TimeoutException("Organization preview did not complete.");
        }
        finally { await worker.StopAsync(CancellationToken.None); }
    }
}
public sealed class OrganizationPlannerDouble : IOrganizationPlanner
{
    public OrganizationAnalysisInput? LastInput { get; private set; }
    public Func<OrganizationAnalysisInput, OrganizationPlan>? Plan { get; set; }
    public Func<OrganizationAnalysisInput, Func<CancellationToken, Task>, CancellationToken, Task<OrganizationPlan>>? Handler { get; set; }
    public async Task<OrganizationPlan> AnalyzeAsync(OrganizationAnalysisInput input, Func<CancellationToken, Task> beforeCall, CancellationToken ct)
    {
        LastInput = input;
        if (Handler is not null) return await Handler(input, beforeCall, ct);
        await beforeCall(ct);
        return Plan?.Invoke(input) ?? new("Organize concepts.", [], [], []);
    }
}

public sealed class OrganizationTests
{
    private static async Task<OrganizationDetail> Create(HttpClient client, string target)
    {
        var response = await client.PostAsJsonAsync("/api/organization", new CreateOrganizationRequest(target));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<OrganizationDetail>())!;
    }
    private static ApplyOrganizationRequest All(OrganizationPlan plan) => new(plan.NewNodes.Select(n => n.Key).ToArray(), plan.Changes.Select(n => n.NodeId).ToArray());
    private static OrganizationPlan Group(OrganizationAnalysisInput input) => new("Review grouping under a method family.",
        [new("family", input.TargetNodeId, "Constraint methods", "How do the saved methods compare?", "methodFamily", "The selected methods share a problem scope.")],
        input.Nodes.Where(n => n.Id != input.TargetNodeId).Select(n => new OrganizationChange(n.Id, "family", "method", "Keep original evidence attached.")).ToArray(), []);

    [Fact]
    public async Task Organization_preview_apply_and_undo_preserve_original_records_and_budget_ownership()
    {
        using var host = new OrganizationTestHost(); using var client = host.CreateClient(); var root = await host.SetupAsync(client);
        var first = await AtlasFactory.CreateAsync(client, root, "PBD"); var second = await AtlasFactory.CreateAsync(client, root, "XPBD");
        string findingId, sourceId, proposalId, messageId, importId;
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            var source = new Source { NodeId = first, Title = "Original paper", Url = "https://example.org/paper", Excerpt = "Original excerpt" };
            var finding = new Finding { NodeId = first, Kind = "experiment", Text = "Historical result remains unchanged.", SourceIds = [source.Id] };
            var proposal = new Proposal { ParentNodeId = first, Title = "Pending", Question = "Compare methods?", Rationale = "Keep pending", Status = "pending" };
            var message = new ChatMessage { NodeId = second, Role = "user", Content = "Keep this exact conversation", ScopeNodeIds = [second] };
            var import = new MarkdownImport { TargetNodeId = root, FileName = "history.md", Markdown = "ORIGINAL_MARKDOWN", ContentHash = "fixture", LineCount = 1, Status = "applied" };
            db.Sources.Add(source); db.Findings.Add(finding); db.Proposals.Add(proposal); db.Messages.Add(message); db.Imports.Add(import); await db.SaveChangesAsync();
            findingId = finding.Id; sourceId = source.Id; proposalId = proposal.Id; messageId = message.Id; importId = import.Id;
        }
        host.Organizer.Plan = Group;
        var queued = await Create(client, root);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync("/api/provider/config", new { mode = "openai", model = "another" })).StatusCode);
        var ready = await host.AnalyzeOrganizationAsync(client, queued.Id);
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>(); Assert.Equal(3, await db.Nodes.CountAsync());
            Assert.Equal(1, await db.Calls.CountAsync(c => c.Kind == "organization"));
        }
        var response = await client.PostAsJsonAsync($"/api/organization/{ready.Id}/apply", All(ready.Plan!));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var applied = (await response.Content.ReadFromJsonAsync<OrganizationDetail>())!; Assert.Equal("applied", applied.Status); Assert.NotNull(applied.HistoryId);
        string newParent;
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            newParent = (await db.Nodes.SingleAsync(n => n.Id == first)).ParentId!;
            Assert.NotEqual(root, newParent); Assert.Equal(newParent, (await db.Nodes.SingleAsync(n => n.Id == second)).ParentId);
            Assert.Equal(first, (await db.Nodes.SingleAsync(n => n.Id == first)).BudgetRootId);
            Assert.Equal("Historical result remains unchanged.", (await db.Findings.SingleAsync(f => f.Id == findingId)).Text);
            Assert.Equal(sourceId, Assert.Single((await db.Findings.SingleAsync(f => f.Id == findingId)).SourceIds));
            Assert.Equal("pending", (await db.Proposals.SingleAsync(p => p.Id == proposalId)).Status);
            Assert.Equal("Keep this exact conversation", (await db.Messages.SingleAsync(m => m.Id == messageId)).Content);
            Assert.Equal("ORIGINAL_MARKDOWN", (await db.Imports.SingleAsync(i => i.Id == importId)).Markdown);
            Assert.Equal(0, await db.Jobs.CountAsync());
        }
        var undo = await client.PostAsJsonAsync($"/api/organization/{ready.Id}/undo", new { });
        Assert.True(undo.IsSuccessStatusCode, await undo.Content.ReadAsStringAsync()); Assert.Equal("undone", (await undo.Content.ReadFromJsonAsync<OrganizationDetail>())!.Status);
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            Assert.Equal(root, (await db.Nodes.SingleAsync(n => n.Id == first)).ParentId); Assert.Equal(root, (await db.Nodes.SingleAsync(n => n.Id == second)).ParentId);
            Assert.NotNull((await db.Nodes.SingleAsync(n => n.Id == newParent)).ArchivedAt); Assert.Single(await db.Findings.ToListAsync()); Assert.Single(await db.Sources.ToListAsync());
        }
    }

    [Fact]
    public async Task Review_dependency_and_stale_versions_fail_without_partial_tree_changes()
    {
        using var host = new OrganizationTestHost(); using var client = host.CreateClient(); var root = await host.SetupAsync(client);
        var topic = await AtlasFactory.CreateAsync(client, root, "PBD"); host.Organizer.Plan = Group;
        var ready = await host.AnalyzeOrganizationAsync(client, (await Create(client, root)).Id);
        var invalid = await client.PostAsJsonAsync($"/api/organization/{ready.Id}/apply", new ApplyOrganizationRequest([], [topic]));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        await AtlasFactory.CreateAsync(client, root, "New subject invalidates old structure snapshot");
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"/api/organization/{ready.Id}/apply", All(ready.Plan!))).StatusCode);
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Equal(3, await db.Nodes.CountAsync()); Assert.Equal(root, (await db.Nodes.SingleAsync(n => n.Id == topic)).ParentId);
        Assert.Equal("ready", (await db.OrganizationPreviews.SingleAsync(p => p.Id == ready.Id)).Status);
    }

    [Fact]
    public async Task Organization_and_import_routes_do_not_cross_selected_workspaces()
    {
        using var host = new OrganizationTestHost(); using var global = host.CreateClient();
        var a = (await (await global.PostAsJsonAsync("/api/workspaces", new { name = "A" })).Content.ReadFromJsonAsync<Workspace>())!;
        var b = (await (await global.PostAsJsonAsync("/api/workspaces", new { name = "B" })).Content.ReadFromJsonAsync<Workspace>())!;
        using var ca = host.CreateClient(); ca.DefaultRequestHeaders.Add("X-Atlas-Workspace", a.Id);
        using var cb = host.CreateClient(); cb.DefaultRequestHeaders.Add("X-Atlas-Workspace", b.Id);
        await AtlasFactory.CreateAsync(ca, a.RootNodeId, "A_ONLY_TOPIC"); await AtlasFactory.CreateAsync(cb, b.RootNodeId, "B_ONLY_TOPIC");
        var queued = await Create(ca, a.RootNodeId); host.Organizer.Plan = Group;
        Assert.Equal(HttpStatusCode.NotFound, (await cb.GetAsync($"/api/organization/{queued.Id}")).StatusCode);
        Assert.Empty((await cb.GetFromJsonAsync<OrganizationDetail[]>("/api/organization"))!);
        Assert.Equal(HttpStatusCode.NotFound, (await cb.PostAsJsonAsync($"/api/organization/{queued.Id}/cancel", new { })).StatusCode);
        var ready = await host.AnalyzeOrganizationAsync(ca, queued.Id);
        Assert.DoesNotContain(host.Organizer.LastInput!.Nodes, n => n.Title == "B_ONLY_TOPIC");
        Assert.Equal(HttpStatusCode.NotFound, (await cb.PostAsJsonAsync($"/api/organization/{ready.Id}/apply", All(ready.Plan!))).StatusCode);
        var imported = await host.CreateAsync(ca, a.RootNodeId);
        Assert.Equal(HttpStatusCode.NotFound, (await cb.GetAsync($"/api/imports/{imported.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await cb.GetAsync($"/api/imports/{imported.Id}/source")).StatusCode);
        Assert.Empty((await cb.GetFromJsonAsync<ImportSummary[]>("/api/imports"))!);
    }

    [Fact]
    public async Task Archived_organization_history_is_readable_but_mutations_and_other_workspaces_are_blocked()
    {
        using var host = new OrganizationTestHost(); using var client = host.CreateClient(); var root = await host.SetupAsync(client);
        var initial = await client.GetFromJsonAsync<JsonElement>("/api/state");
        var workspaceId = initial.GetProperty("workspace").GetProperty("id").GetString()!;
        client.DefaultRequestHeaders.Add("X-Atlas-Workspace", workspaceId);
        var branch = await AtlasFactory.CreateAsync(client, root, "History branch");
        var method = await AtlasFactory.CreateAsync(client, branch, "PBD");
        host.Organizer.Plan = Group;
        var appliedPreview = await host.AnalyzeOrganizationAsync(client, (await Create(client, branch)).Id);
        var apply = await client.PostAsJsonAsync($"/api/organization/{appliedPreview.Id}/apply", All(appliedPreview.Plan!));
        Assert.True(apply.IsSuccessStatusCode, await apply.Content.ReadAsStringAsync());
        var pendingPreview = await host.AnalyzeOrganizationAsync(client, (await Create(client, method)).Id);
        var state = await client.GetFromJsonAsync<JsonElement>("/api/state");
        var archived = await client.PostAsJsonAsync($"/api/nodes/{branch}/archive", new { expectedVersion = state.GetProperty("workspace").GetProperty("structureVersion").GetInt64() });
        Assert.True(archived.IsSuccessStatusCode, await archived.Content.ReadAsStringAsync());

        async Task AssertReadableAndProtected(string errorDetail)
        {
            var detail = await client.GetFromJsonAsync<OrganizationDetail>($"/api/organization/{pendingPreview.Id}");
            Assert.Equal("ready", detail!.Status); Assert.NotNull(detail.Plan);
            Assert.Equal("applied", (await client.GetFromJsonAsync<OrganizationDetail>($"/api/organization/{appliedPreview.Id}"))!.Status);
            var underBranch = (await client.GetFromJsonAsync<OrganizationDetail[]>($"/api/organization?nodeId={branch}"))!;
            Assert.Equal(2, underBranch.Length); Assert.Contains(underBranch, p => p.TargetNodeId == method);
            Assert.Equal(2, (await client.GetFromJsonAsync<OrganizationDetail[]>($"/api/organization?nodeId={root}"))!.Length);
            Assert.Equal(2, (await client.GetFromJsonAsync<OrganizationDetail[]>("/api/organization"))!.Length);
            var cancel = await client.PostAsJsonAsync($"/api/organization/{pendingPreview.Id}/cancel", new { });
            var blockedApply = await client.PostAsJsonAsync($"/api/organization/{pendingPreview.Id}/apply", All(pendingPreview.Plan!));
            var undo = await client.PostAsJsonAsync($"/api/organization/{appliedPreview.Id}/undo", new { });
            foreach (var response in new[] { cancel, blockedApply, undo })
            {
                Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
                Assert.Contains(errorDetail, await response.Content.ReadAsStringAsync());
            }
            Assert.Equal("ready", (await client.GetFromJsonAsync<OrganizationDetail>($"/api/organization/{pendingPreview.Id}"))!.Status);
        }
        await AssertReadableAndProtected("archived topic");
        var archivedWorkspace = await client.PostAsJsonAsync($"/api/workspaces/{workspaceId}/archive", new { });
        Assert.True(archivedWorkspace.IsSuccessStatusCode, await archivedWorkspace.Content.ReadAsStringAsync());
        await AssertReadableAndProtected("archived workspace");

        using var other = host.CreateClient();
        var createdOther = await other.PostAsJsonAsync("/api/workspaces", new { name = "Other workspace" });
        Assert.True(createdOther.IsSuccessStatusCode, await createdOther.Content.ReadAsStringAsync());
        other.DefaultRequestHeaders.Add("X-Atlas-Workspace", (await createdOther.Content.ReadFromJsonAsync<Workspace>())!.Id);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/organization/{pendingPreview.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/organization?nodeId={branch}")).StatusCode);
        Assert.Empty((await other.GetFromJsonAsync<OrganizationDetail[]>("/api/organization"))!);
    }

    [Fact]
    public async Task Cancelling_analysis_prevents_ready_plan_and_preserves_the_reserved_call()
    {
        using var host = new OrganizationTestHost(); using var client = host.CreateClient(); var root = await host.SetupAsync(client);
        await AtlasFactory.CreateAsync(client, root, "PBD");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Organizer.Handler = async (input, beforeCall, ct) =>
        {
            await beforeCall(ct); entered.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); return Group(input);
        };
        var queued = await Create(client, root);
        using var worker = ActivatorUtilities.CreateInstance<OrganizationWorker>(host.Services); await worker.StartAsync(default);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var cancelled = await client.PostAsJsonAsync($"/api/organization/{queued.Id}/cancel", new { });
            Assert.True(cancelled.IsSuccessStatusCode, await cancelled.Content.ReadAsStringAsync());
            Assert.Equal("cancelled", (await cancelled.Content.ReadFromJsonAsync<OrganizationDetail>())!.Status);
        }
        finally { await worker.StopAsync(default); }
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Equal(1, await db.Calls.CountAsync(c => c.Kind == "organization")); Assert.Equal(2, await db.Nodes.CountAsync());
        var stored = await db.OrganizationPreviews.SingleAsync(); Assert.Equal("cancelled", stored.Status); Assert.Null(stored.PlanJson);
    }

    [Fact]
    public async Task Shared_import_evidence_is_linked_to_additional_concepts_with_one_original_record()
    {
        using var host = new ImportTestHost(); using var client = host.CreateClient(); var root = await host.SetupAsync(client);
        const string markdown = "Shared measurement: 4 ms. https://example.org/paper\nOpen question: Compare stability.";
        var note = new ImportNote("benchmark", "Shared measurement: 4 ms.", 1, 1, ["https://example.org/paper"]);
        host.Planner.Handler = (_, _, _) => Task.FromResult(new ImportPlan("Shared evidence", "Review both concepts", [
            new("a", null, null, "Contact stability", "How stable?", "", [note], [new("Validate timing", "Which test validates timing?", "Derived from a benchmark premise.", 1, 1, "inferred")], "problem"),
            new("b", null, null, "XPBD", "How does XPBD behave?", "", [note], [], "method")], []));
        var ready = await host.AnalyzeAsync(client, (await host.CreateAsync(client, root, markdown)).Id);
        var apply = await client.PostAsJsonAsync($"/api/imports/{ready.Id}/apply", new ApplyImportRequest(ready.Plan!.Nodes.Select(n => new ImportNodeChoice(n.Key, true, n.Title, null)).ToArray()));
        Assert.True(apply.IsSuccessStatusCode, await apply.Content.ReadAsStringAsync());
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        var finding = Assert.Single(await db.Findings.Where(f => f.Kind == "benchmark").ToListAsync());
        var second = await db.Nodes.SingleAsync(n => n.Title == "XPBD");
        Assert.Contains(await db.EvidenceLinks.ToListAsync(), l => l.NodeId == second.Id && l.FindingId == finding.Id);
        Assert.Single(await db.Sources.Where(s => s.Origin == "importedCitation").ToListAsync());
        Assert.Equal("inferred", (await db.Proposals.SingleAsync()).Origin);
        var context = await scope.ServiceProvider.GetRequiredService<ContextBuilder>().BuildAsync(second.Id, default);
        Assert.Contains("Shared measurement: 4 ms.", context.Text); Assert.All(finding.SourceIds, id => Assert.Contains(id, context.AllowedSourceIds));
    }
}
