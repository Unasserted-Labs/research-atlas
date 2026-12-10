using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Atlas.Api.Data;
using Atlas.Api.Ingestion;
using Atlas.Api.Organization;
using Atlas.Api.Research;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Atlas.Api.Tests;

public class ImportTestHost : WebApplicationFactory<Program>
{
    public string Folder { get; } = Path.Combine(Path.GetTempPath(), "atlas-import-test-" + Guid.NewGuid());
    public Dictionary<string, string?> Configuration { get; } = [];
    public RecordingEngine Engine { get; } = new();
    public ImportPlannerDouble Planner { get; } = new();
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Data:SqlitePath"] = Path.Combine(Folder, "atlas.db"), ["Research:DataPath"] = Path.Combine(Folder, "provider"),
            ["ConnectionStrings:atlas"] = "", ["Research:DisableWorker"] = "true", ["Imports:DisableWorker"] = "true",
            ["Research:Provider"] = "demo", ["Omnigraph:Url"] = ""
        }.Concat(Configuration)));
        builder.ConfigureServices(services =>
        {
            // Minimal hosting evaluates Program's conditional registrations before this
            // factory's configuration callbacks. Only tests may start these workers.
            foreach (var worker in services.Where(service => service.ServiceType == typeof(IHostedService)
                         && (service.ImplementationType == typeof(Atlas.Api.KnowledgeSummaries.KnowledgeSummaryWorker) || service.ImplementationType == typeof(ImportWorker) || service.ImplementationType == typeof(ResearchWorker) || service.ImplementationType == typeof(OrganizationWorker))).ToArray())
                services.Remove(worker);
            services.RemoveAll<IResearchEngine>(); services.AddSingleton<IResearchEngine>(Engine);
            services.RemoveAll<IImportPlanner>(); services.AddSingleton<IImportPlanner>(Planner);
        });
    }
    public async Task<string> SetupAsync(HttpClient client)
    {
        var response = await client.PostAsJsonAsync("/api/setup", new { name = "Imports", instructions = "Continue from saved decisions.", seedExample = false });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("workspace").GetProperty("rootNodeId").GetString()!;
    }
    public async Task<ImportDetail> CreateAsync(HttpClient client, string target, string markdown = ImportTests.Markdown)
    {
        var response = await client.PostAsJsonAsync("/api/imports", new CreateImportRequest(target, "research.md", markdown));
        response.EnsureSuccessStatusCode(); return (await response.Content.ReadFromJsonAsync<ImportDetail>())!;
    }
    public async Task<ImportDetail> AnalyzeAsync(HttpClient client, string id)
    {
        using var worker = ActivatorUtilities.CreateInstance<ImportWorker>(Services);
        await worker.StartAsync(CancellationToken.None);
        try { return await WaitAsync(client, id, "ready"); }
        finally { await worker.StopAsync(CancellationToken.None); }
    }
    public static async Task<ImportDetail> WaitAsync(HttpClient client, string id, string expected)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            var item = (await client.GetFromJsonAsync<ImportDetail>($"/api/imports/{id}"))!;
            if (item.Status == expected) return item;
            if (item.Status == "failed" && expected != "failed") throw new Exception("Import failed: " + item.Error);
            await Task.Delay(25);
        }
        throw new TimeoutException("Import did not reach " + expected);
    }
    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        try { Directory.Delete(Folder, true); } catch (IOException) { }
    }
}

public sealed class ImportPlannerDouble : IImportPlanner
{
    public Func<ImportAnalysisInput, Func<int, int, CancellationToken, Task>, CancellationToken, Task<ImportPlan>>? Handler { get; set; }
    public ImportAnalysisInput? LastInput { get; private set; }
    public async Task<ImportPlan> AnalyzeAsync(ImportAnalysisInput input, Func<int, int, CancellationToken, Task> beforeStep, CancellationToken ct)
    {
        LastInput = input;
        if (Handler is not null) return await Handler(input, beforeStep, ct);
        await beforeStep(1, 2, ct); await beforeStep(2, 2, ct);
        return ImportTests.Plan();
    }
}

public sealed class ImportTests
{
    public const string Markdown = "# Evidence retrieval\r\n## Retrieval model\r\nDecision: retrieve scoped evidence. https://example.com/paper\r\nRejected: unbounded context.\r\nNext: measure evidence coverage.\r\nSource: https://example.com/paper\r\n";
    public static ImportPlan Plan() => new("The supplied notes explored agent-assisted research.", "Resume with the chosen retrieval model and measure evidence coverage.",
    [
        new("matter", null, null, "Evidence retrieval", "How should agents represent evidence?", "Scoped evidence is the chosen direction.", [], []),
        new("bonds", "matter", null, "Retrieval model", "How can relevant sources be retrieved?", "Preserve the retrieval decision and rejected unbounded approach.",
        [new("decision", "Retrieve scoped evidence.", 3, 3, ["https://example.com/paper"]),
         new("rejectedApproach", "Do not use unbounded context.", 4, 4, []),
         new("nextStep", "Measure evidence coverage.", 5, 5, [])],
        [new("Evidence coverage", "Which retrieval strategy improves evidence coverage?", "Follow up on the next step.", 5, 5)])
    ], []);
    private static ApplyImportRequest Choices(ImportPlan plan) => new(plan.Nodes.Select(n => new ImportNodeChoice(n.Key, true, n.Title, n.ExistingNodeId)).ToArray());

    [Fact]
    public async Task Archived_topics_and_workspaces_preserve_import_reads_but_reject_mutations_and_other_workspaces()
    {
        using var host = new ImportTestHost(); using var client = host.CreateClient(); var root = await host.SetupAsync(client);
        var initial = await client.GetFromJsonAsync<JsonElement>("/api/state");
        var workspaceId = initial.GetProperty("workspace").GetProperty("id").GetString()!;
        client.DefaultRequestHeaders.Add("X-Atlas-Workspace", workspaceId);
        var topic = await AtlasFactory.CreateAsync(client, root, "Archived source");
        var item = await host.CreateAsync(client, topic); await host.AnalyzeAsync(client, item.Id);
        var state = await client.GetFromJsonAsync<JsonElement>("/api/state");
        (await client.PostAsJsonAsync($"/api/nodes/{topic}/archive", new { expectedVersion = state.GetProperty("workspace").GetProperty("structureVersion").GetInt64() })).EnsureSuccessStatusCode();
        Assert.Single((await client.GetFromJsonAsync<ImportSummary[]>($"/api/imports?nodeId={topic}"))!);
        Assert.Equal("ready", (await client.GetFromJsonAsync<ImportDetail>($"/api/imports/{item.Id}"))!.Status);
        Assert.Equal(Markdown, await client.GetStringAsync($"/api/imports/{item.Id}/source"));
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"/api/imports/{item.Id}/cancel", new { })).StatusCode);
        (await client.PostAsJsonAsync($"/api/workspaces/{workspaceId}/archive", new { })).EnsureSuccessStatusCode();
        Assert.Single((await client.GetFromJsonAsync<ImportSummary[]>("/api/imports"))!);
        Assert.Equal(item.Id, (await client.GetFromJsonAsync<ImportDetail>($"/api/imports/{item.Id}"))!.Id);
        Assert.Equal("Decision: retrieve scoped evidence. https://example.com/paper", await client.GetStringAsync($"/api/imports/{item.Id}/source?startLine=3&endLine=3"));
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"/api/imports/{item.Id}/retry", new { })).StatusCode);
        var otherResponse = await client.PostAsJsonAsync("/api/workspaces", new { name = "Other workspace" }); otherResponse.EnsureSuccessStatusCode();
        var other = (await otherResponse.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        using var outside = host.CreateClient(); outside.DefaultRequestHeaders.Add("X-Atlas-Workspace", other);
        Assert.Equal(HttpStatusCode.NotFound, (await outside.GetAsync($"/api/imports/{item.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await outside.GetAsync($"/api/imports/{item.Id}/source")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await outside.GetAsync($"/api/imports?nodeId={topic}")).StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Test_host_does_not_run_automatic_workers_alongside_explicit_test_workers(bool imports)
    {
        using WebApplicationFactory<Program> host = imports ? new ImportTestHost() : new AtlasFactory();
        Assert.DoesNotContain(host.Services.GetServices<IHostedService>(), service => service is ImportWorker or ResearchWorker);
    }

    [Fact]
    public async Task Import_analysis_preserves_source_and_only_apply_materializes_research()
    {
        using var host = new ImportTestHost(); using var client = host.CreateClient(); var root = await host.SetupAsync(client);
        var queued = await host.CreateAsync(client, root); Assert.Equal("queued", queued.Status);
        var ready = await host.AnalyzeAsync(client, queued.Id);
        Assert.Equal(2, ready.CompletedSteps); Assert.Equal(2, ready.TotalSteps);
        Assert.Equal(Markdown, await client.GetStringAsync($"/api/imports/{queued.Id}/source"));
        var state = await client.GetFromJsonAsync<JsonElement>("/api/state");
        Assert.Equal(1, state.GetProperty("nodes").GetArrayLength()); Assert.Equal(0, state.GetProperty("jobs").GetArrayLength());
        Assert.Equal(0, state.GetProperty("proposals").GetArrayLength());
        var appliedResponse = await client.PostAsJsonAsync($"/api/imports/{queued.Id}/apply", Choices(ready.Plan!));
        appliedResponse.EnsureSuccessStatusCode();
        Assert.Equal("applied", (await appliedResponse.Content.ReadFromJsonAsync<ImportDetail>())!.Status);
        state = await client.GetFromJsonAsync<JsonElement>("/api/state");
        Assert.Equal(3, state.GetProperty("nodes").GetArrayLength()); Assert.Equal(0, state.GetProperty("jobs").GetArrayLength());
        Assert.Single(state.GetProperty("proposals").EnumerateArray());
        Assert.Equal("pending", state.GetProperty("proposals")[0].GetProperty("status").GetString());
        var bond = state.GetProperty("nodes").EnumerateArray().Single(n => n.GetProperty("title").GetString() == "Retrieval model");
        var notes = bond.GetProperty("findings").EnumerateArray().ToArray();
        Assert.Contains(notes, n => n.GetProperty("kind").GetString() == "decision");
        Assert.Contains(notes, n => n.GetProperty("kind").GetString() == "rejectedApproach");
        Assert.All(notes, n => Assert.Equal("low", n.GetProperty("confidence").GetString()));
        var source = bond.GetProperty("sources").EnumerateArray().First(s => s.GetProperty("origin").GetString() == "importedMarkdown" && s.GetProperty("startLine").GetInt32() == 3 && s.GetProperty("endLine").GetInt32() == 3);
        var sourceResponse = await client.GetAsync(source.GetProperty("url").GetString());
        Assert.Equal("text/plain", sourceResponse.Content.Headers.ContentType!.MediaType);
        Assert.Equal("nosniff", sourceResponse.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("Decision: retrieve scoped evidence. https://example.com/paper", await sourceResponse.Content.ReadAsStringAsync());
        (await client.PostAsJsonAsync($"/api/imports/{queued.Id}/apply", Choices(ready.Plan!))).EnsureSuccessStatusCode();
        Assert.Equal(3, (await client.GetFromJsonAsync<JsonElement>("/api/state")).GetProperty("nodes").GetArrayLength());
        var export = await client.GetFromJsonAsync<JsonElement>("/api/export");
        Assert.Equal(Markdown, export.GetProperty("imports")[0].GetProperty("markdown").GetString());
        Assert.Equal("applied", export.GetProperty("imports")[0].GetProperty("detail").GetProperty("status").GetString());
    }

    [Fact]
    public async Task Duplicate_content_and_target_returns_same_import_without_duplicate_work()
    {
        using var host = new ImportTestHost(); using var client = host.CreateClient(); var root = await host.SetupAsync(client);
        var one = await host.CreateAsync(client, root);
        var response = await client.PostAsJsonAsync("/api/imports", new CreateImportRequest(root, "different-name.txt", Markdown));
        response.EnsureSuccessStatusCode(); Assert.Equal(one.Id, (await response.Content.ReadFromJsonAsync<ImportDetail>())!.Id);
        Assert.Single((await client.GetFromJsonAsync<ImportSummary[]>("/api/imports"))!);
        using var scope = host.Services.CreateScope(); Assert.Equal(0, await scope.ServiceProvider.GetRequiredService<AtlasDb>().Calls.CountAsync());
    }

    [Fact]
    public async Task Oversized_utf8_and_overlong_lines_are_rejected_before_queueing()
    {
        using var host = new ImportTestHost(); using var client = host.CreateClient(); var root = await host.SetupAsync(client);
        var utf8 = string.Join('\n', Enumerable.Repeat(new string('界', 1000), 350));
        Assert.True(Encoding.UTF8.GetByteCount(utf8) > ImportRules.MaxBytes);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await client.PostAsJsonAsync("/api/imports", new CreateImportRequest(root, "large.md", utf8))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/imports", new CreateImportRequest(root, "line.md", new string('a', 16001)))).StatusCode);
        Assert.Empty((await client.GetFromJsonAsync<ImportSummary[]>("/api/imports"))!);
    }

    [Fact]
    public async Task Partial_apply_never_includes_excluded_brief_source_or_descendants_in_chat()
    {
        using var host = new ImportTestHost(); using var client = host.CreateClient(); var root = await host.SetupAsync(client);
        const string markdown = "# Keep\nAPPROVED_MATERIAL\n# Exclude\nSECRET_EXCLUDED_MATERIAL\n# Excluded child\nSECRET_CHILD";
        var plan = new ImportPlan("SECRET_EXCLUDED_MATERIAL global summary", "SECRET_CHILD global resume", [
            new("keep",null,null,"Keep","Question involving SECRET_CHILD?","Parent summary mentioning SECRET_CHILD",[new("decision","APPROVED_MATERIAL",2,2,[]), new("finding","Broad shared note containing SECRET_EXCLUDED_MATERIAL",2,4,[])],[]),
            new("skip","keep",null,"Exclude","SECRET_EXCLUDED_MATERIAL?","SECRET_EXCLUDED_MATERIAL",[new("finding","SECRET_EXCLUDED_MATERIAL",4,4,[])],[]),
            new("child","skip",null,"Excluded child","SECRET_CHILD?","SECRET_CHILD",[new("finding","SECRET_CHILD",6,6,[])],[])
        ], []);
        host.Planner.Handler = (_, _, _) => Task.FromResult(plan);
        var item = await host.CreateAsync(client, root, markdown); var ready = await host.AnalyzeAsync(client, item.Id);
        var choices = new ApplyImportRequest(ready.Plan!.Nodes.Select(n => new ImportNodeChoice(n.Key,n.Key != "skip",n.Title,null)).ToArray());
        (await client.PostAsJsonAsync($"/api/imports/{item.Id}/apply", choices)).EnsureSuccessStatusCode();
        (await client.PostAsJsonAsync($"/api/nodes/{root}/messages", new { content = "Where did we leave off?" })).EnsureSuccessStatusCode();
        Assert.Contains("APPROVED_MATERIAL", host.Engine.LastChat!.Context);
        Assert.DoesNotContain("SECRET", host.Engine.LastChat.Context);
        var appliedState = await client.GetFromJsonAsync<JsonElement>("/api/state");
        Assert.Equal(2, appliedState.GetProperty("nodes").GetArrayLength());
        foreach (var node in appliedState.GetProperty("nodes").EnumerateArray())
        {
            Assert.DoesNotContain("SECRET", node.GetProperty("summary").GetString());
            Assert.DoesNotContain("SECRET", node.GetProperty("question").GetString());
            foreach (var source in node.GetProperty("sources").EnumerateArray()) Assert.DoesNotContain("SECRET", source.GetProperty("excerpt").GetString());
        }
        var applied = (await client.GetFromJsonAsync<ImportDetail>($"/api/imports/{item.Id}"))!;
        Assert.Contains(applied.Plan!.Warnings, warning => warning.Contains("overlapped"));
    }

    [Fact]
    public async Task Existing_topic_is_enriched_without_overwriting_summary_and_siblings_are_not_in_analysis()
    {
        using var host = new ImportTestHost(); using var client = host.CreateClient(); var root = await host.SetupAsync(client);
        var selected = await AtlasFactory.CreateAsync(client, root, "Selected"); var sibling = await AtlasFactory.CreateAsync(client, root, "SIBLING_SECRET");
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>(); var node = await db.Nodes.FindAsync(selected);
            node!.Summary = "Existing authoritative summary"; db.Findings.Add(new() { NodeId = selected, Text = "Existing decision", Kind = "decision" });
            await db.SaveChangesAsync();
        }
        host.Planner.Handler = (input, _, _) => Task.FromResult(new ImportPlan("Imported overview", "Continue from imported notes", [
            new("merge",null,selected,"Suggested rename ignored","Suggested question","Imported resume summary",[new("decision","Keep the new choice.",3,3,[])],[])
        ], []));
        var item = await host.CreateAsync(client, selected); var ready = await host.AnalyzeAsync(client, item.Id);
        Assert.DoesNotContain(host.Planner.LastInput!.ExistingNodes, n => n.Id == sibling);
        Assert.Equal("Continue from saved decisions.", host.Planner.LastInput.Instructions);
        (await client.PostAsJsonAsync($"/api/imports/{item.Id}/apply", Choices(ready.Plan!))).EnsureSuccessStatusCode();
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>(); var node = await db.Nodes.Include(n=>n.Findings).SingleAsync(n=>n.Id==selected);
            Assert.Equal("Existing authoritative summary",node.Summary); Assert.Equal("Selected",node.Title);
            Assert.Contains(node.Findings,f=>f.Text=="Existing decision"); Assert.Contains(node.Findings,f=>f.Kind=="resumeBrief" && f.ImportId==item.Id);
        }
        Assert.Empty((await client.GetFromJsonAsync<ImportSummary[]>($"/api/imports?nodeId={sibling}"))!);
    }

    [Fact]
    public async Task Nested_review_can_reuse_an_existing_topic_without_reparenting_it()
    {
        using var host = new ImportTestHost(); using var client = host.CreateClient(); var root = await host.SetupAsync(client);
        var existingParent = await AtlasFactory.CreateAsync(client, root, "Existing parent");
        var existingChild = await AtlasFactory.CreateAsync(client, existingParent, "Existing child");
        var item = await host.CreateAsync(client, root); var ready = await host.AnalyzeAsync(client, item.Id);
        var choices = new ApplyImportRequest(ready.Plan!.Nodes.Select(n => new ImportNodeChoice(n.Key, true, n.Title, n.Key == "bonds" ? existingChild : null)).ToArray());
        (await client.PostAsJsonAsync($"/api/imports/{item.Id}/apply", choices)).EnsureSuccessStatusCode();
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        var reused = await db.Nodes.Include(n => n.Findings).SingleAsync(n => n.Id == existingChild);
        Assert.Equal(existingParent, reused.ParentId); Assert.Equal("Existing child", reused.Title);
        Assert.Contains(reused.Findings, f => f.ImportId == item.Id && f.Kind == "decision");
        Assert.Single((await client.GetFromJsonAsync<ImportSummary[]>($"/api/imports?nodeId={existingChild}"))!);
    }

    [Theory]
    [InlineData("cycle")]
    [InlineData("range")]
    [InlineData("outside")]
    [InlineData("inventedUrl")]
    public async Task Corrupt_or_out_of_scope_plan_is_rejected_atomically(string failure)
    {
        using var host = new ImportTestHost(); using var client = host.CreateClient(); var root = await host.SetupAsync(client);
        var selected = await AtlasFactory.CreateAsync(client,root,"Selected"); var sibling=await AtlasFactory.CreateAsync(client,root,"Outside");
        var item=await host.CreateAsync(client,selected); var ready=await host.AnalyzeAsync(client,item.Id);
        var plan=ready.Plan!;
        if(failure=="cycle") plan=plan with { Nodes=[plan.Nodes[0] with { ParentKey="bonds" },plan.Nodes[1]] };
        if(failure=="range") plan=plan with { Nodes=[plan.Nodes[0],plan.Nodes[1] with { Notes=[new("finding","Bad range",1,999,[])] }] };
        if(failure=="outside") plan=plan with { Nodes=[plan.Nodes[0] with { ExistingNodeId=sibling },plan.Nodes[1]] };
        if(failure=="inventedUrl") plan=plan with { Nodes=[plan.Nodes[0],plan.Nodes[1] with { Notes=[new("finding","Invented source",3,3,["https://invented.example/no-source"])] }] };
        using(var scope=host.Services.CreateScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<AtlasDb>(); var stored=await db.Imports.FindAsync(item.Id);stored!.PlanJson=JsonSerializer.Serialize(plan,ImportRules.Json);await db.SaveChangesAsync();
        }
        Assert.Equal(HttpStatusCode.BadRequest,(await client.PostAsJsonAsync($"/api/imports/{item.Id}/apply",Choices(plan))).StatusCode);
        using(var scope=host.Services.CreateScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<AtlasDb>();Assert.Equal(3,await db.Nodes.CountAsync());Assert.Equal(0,await db.Findings.CountAsync());Assert.Equal(0,await db.Sources.CountAsync());Assert.Equal("ready",(await db.Imports.FindAsync(item.Id))!.Status);
        }
    }

    [Theory]
    [InlineData("Research:MaxDepth", "1")]
    [InlineData("Research:MaxNodes", "2")]
    public async Task Apply_enforces_final_tree_depth_and_workspace_node_limit(string setting, string value)
    {
        using var host = new ImportTestHost();host.Configuration[setting]=value;
        using var client=host.CreateClient();var root=await host.SetupAsync(client);var item=await host.CreateAsync(client,root);var ready=await host.AnalyzeAsync(client,item.Id);
        Assert.Equal(HttpStatusCode.Conflict,(await client.PostAsJsonAsync($"/api/imports/{item.Id}/apply",Choices(ready.Plan!))).StatusCode);
        Assert.Equal(1,(await client.GetFromJsonAsync<JsonElement>("/api/state")).GetProperty("nodes").GetArrayLength());
    }

    [Fact]
    public async Task Imported_followups_at_depth_limit_remain_pending_and_cannot_start_work()
    {
        using var host = new ImportTestHost(); host.Configuration["Research:MaxDepth"] = "1";
        using var client = host.CreateClient(); var root = await host.SetupAsync(client);
        host.Planner.Handler = (_, _, _) => Task.FromResult(Plan() with { Nodes = [Plan().Nodes[1] with { ParentKey = null }] });
        var item = await host.CreateAsync(client, root); var ready = await host.AnalyzeAsync(client, item.Id);
        (await client.PostAsJsonAsync($"/api/imports/{item.Id}/apply", Choices(ready.Plan!))).EnsureSuccessStatusCode();
        var state = await client.GetFromJsonAsync<JsonElement>("/api/state");
        Assert.Equal(1, state.GetProperty("proposals").GetArrayLength());
        var proposalId = state.GetProperty("proposals")[0].GetProperty("id").GetString();
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"/api/proposals/{proposalId}/decision", new { decision = "approve" })).StatusCode);
        Assert.Equal(0, (await client.GetFromJsonAsync<JsonElement>("/api/state")).GetProperty("jobs").GetArrayLength());
    }

    [Fact]
    public async Task Import_analysis_reserves_each_step_and_fails_when_root_request_budget_is_exhausted()
    {
        using var host = new ImportTestHost(); host.Configuration["Research:MaxModelCallsPerRootTopic"] = "1";
        using var client = host.CreateClient(); var root = await host.SetupAsync(client); var item = await host.CreateAsync(client, root);
        using var worker = ActivatorUtilities.CreateInstance<ImportWorker>(host.Services);
        await worker.StartAsync(CancellationToken.None);
        ImportDetail failed;
        try { failed = await ImportTestHost.WaitAsync(client, item.Id, "failed"); }
        finally { await worker.StopAsync(CancellationToken.None); }
        Assert.Contains("budget", failed.Error); Assert.Null(failed.Plan);
        Assert.Equal(Markdown, await client.GetStringAsync($"/api/imports/{item.Id}/source"));
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Equal(1, await db.Calls.CountAsync()); Assert.Equal(1, await db.Nodes.CountAsync()); Assert.Equal(0, await db.Jobs.CountAsync());
    }

    [Fact]
    public async Task Cancelling_then_retrying_prevents_old_attempt_from_committing_a_late_plan()
    {
        using var host=new ImportTestHost();using var client=host.CreateClient();var root=await host.SetupAsync(client);
        var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var late=new TaskCompletionSource<ImportPlan>(TaskCreationOptions.RunContinuationsAsynchronously);var calls=0;
        host.Planner.Handler=(_,_,_)=>{if(Interlocked.Increment(ref calls)==1){entered.SetResult();return late.Task;}return Task.FromResult(Plan() with { Summary="NEW ATTEMPT" });};
        var item=await host.CreateAsync(client,root);using var worker=ActivatorUtilities.CreateInstance<ImportWorker>(host.Services);await worker.StartAsync(CancellationToken.None);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            (await client.PostAsJsonAsync($"/api/imports/{item.Id}/cancel",new{})).EnsureSuccessStatusCode();
            (await client.PostAsJsonAsync($"/api/imports/{item.Id}/retry",new{})).EnsureSuccessStatusCode();
            var ready=await ImportTestHost.WaitAsync(client,item.Id,"ready");Assert.Equal("NEW ATTEMPT",ready.Plan!.Summary);
            late.SetResult(Plan() with { Summary="STALE ATTEMPT" });
        }
        finally {late.TrySetResult(Plan());await worker.StopAsync(CancellationToken.None);}
        var final=(await client.GetFromJsonAsync<ImportDetail>($"/api/imports/{item.Id}"))!;
        Assert.Equal("ready",final.Status);Assert.Equal("NEW ATTEMPT",final.Plan!.Summary);
        Assert.Equal(0,(await client.GetFromJsonAsync<JsonElement>("/api/state")).GetProperty("jobs").GetArrayLength());
    }

    [Fact]
    public async Task Restart_fails_interrupted_analysis_and_provider_changes_are_blocked_while_queued()
    {
        using var host=new ImportTestHost();using var client=host.CreateClient();var root=await host.SetupAsync(client);var item=await host.CreateAsync(client,root);
        Assert.Equal(HttpStatusCode.Conflict,(await client.PostAsJsonAsync("/api/provider/config",new{mode="demo",model="different"})).StatusCode);
        using(var scope=host.Services.CreateScope()) {var db=scope.ServiceProvider.GetRequiredService<AtlasDb>();(await db.Imports.FindAsync(item.Id))!.Status="analyzing";await db.SaveChangesAsync();}
        using var worker=ActivatorUtilities.CreateInstance<ImportWorker>(host.Services);await worker.RecoverInterruptedAsync(CancellationToken.None);
        var failed=(await client.GetFromJsonAsync<ImportDetail>($"/api/imports/{item.Id}"))!;Assert.Equal("failed",failed.Status);Assert.Contains("Explicitly",failed.Error);
        Assert.Equal(Markdown,await client.GetStringAsync($"/api/imports/{item.Id}/source"));
    }

    [Fact]
    public async Task Additive_upgrade_preserves_a_legacy_sqlite_workspace_and_is_idempotent()
    {
        var folder=Path.Combine(Path.GetTempPath(),"atlas-legacy-"+Guid.NewGuid());Directory.CreateDirectory(folder);
        try
        {
            var options=new DbContextOptionsBuilder<AtlasDb>().UseSqlite($"Data Source={Path.Combine(folder,"legacy.db")}").Options;
            await using var db=new AtlasDb(options);await db.Database.EnsureCreatedAsync();
            var root=new ResearchNode{Kind="workspace",Title="Legacy root",Summary="Keep this summary"};db.Nodes.Add(root);db.Workspaces.Add(new(){RootNodeId=root.Id,Name="Legacy"});
            db.Findings.Add(new(){NodeId=root.Id,Text="Keep this finding"});db.Sources.Add(new(){NodeId=root.Id,Title="Legacy source",Url="https://example.com",Excerpt="Keep excerpt"});await db.SaveChangesAsync();db.ChangeTracker.Clear();
            await db.Database.ExecuteSqlRawAsync("DROP TABLE \"MarkdownImports\"");
            foreach(var statement in new[]
            {
                "ALTER TABLE \"Findings\" DROP COLUMN \"Kind\"", "ALTER TABLE \"Findings\" DROP COLUMN \"ImportId\"",
                "ALTER TABLE \"Findings\" DROP COLUMN \"StartLine\"", "ALTER TABLE \"Findings\" DROP COLUMN \"EndLine\""
            }) await db.Database.ExecuteSqlRawAsync(statement);
            foreach (var statement in new[] { "ALTER TABLE \"Sources\" DROP COLUMN \"Origin\"", "ALTER TABLE \"Sources\" DROP COLUMN \"ImportId\"", "ALTER TABLE \"Sources\" DROP COLUMN \"StartLine\"", "ALTER TABLE \"Sources\" DROP COLUMN \"EndLine\"", "ALTER TABLE \"Sources\" DROP COLUMN \"ImportedAt\"" }) await db.Database.ExecuteSqlRawAsync(statement);
            await ImportSchemaUpgrade.ApplyAsync(db);await ImportSchemaUpgrade.ApplyAsync(db);
            Assert.Equal("Keep this summary",(await db.Nodes.SingleAsync()).Summary);Assert.Equal("Keep this finding",(await db.Findings.SingleAsync()).Text);
            Assert.Equal("finding",(await db.Findings.SingleAsync()).Kind);Assert.Equal("web",(await db.Sources.SingleAsync()).Origin);Assert.Empty(await db.Imports.ToListAsync());
        }
        finally {Directory.Delete(folder,true);}
    }
}
