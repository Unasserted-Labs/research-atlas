using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Atlas.Api.Data;
using Atlas.Api.Ingestion;
using Atlas.Api.Organization;
using Atlas.Api.Providers;
using Atlas.Api.Research;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Atlas.Api.Tests;

public sealed class AtlasFactory : WebApplicationFactory<Program>
{
    public string DatabasePath { get; } = Path.Combine(Path.GetTempPath(), $"atlas-test-{Guid.NewGuid()}.db");
    public RecordingEngine Engine { get; } = new();
    public Dictionary<string, string?> Configuration { get; } = [];
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Data:SqlitePath"] = DatabasePath,
            ["Research:DataPath"] = DatabasePath + "-provider",
            ["ConnectionStrings:atlas"] = "",
            ["Research:DisableWorker"] = "true",
            ["Research:Provider"] = "demo",
            ["Omnigraph:Enabled"] = "false"
        }.Concat(Configuration)));
        builder.ConfigureServices(services =>
        {
            // Program's conditional registrations run before the factory configuration.
            // Worker tests create and control their own instance explicitly.
            foreach (var worker in services.Where(service => service.ServiceType == typeof(IHostedService)
                         && (service.ImplementationType == typeof(Atlas.Api.KnowledgeSummaries.KnowledgeSummaryWorker) || service.ImplementationType == typeof(ImportWorker) || service.ImplementationType == typeof(ResearchWorker) || service.ImplementationType == typeof(OrganizationWorker))).ToArray())
                services.Remove(worker);
            services.RemoveAll<IResearchEngine>();
            services.AddSingleton<IResearchEngine>(Engine);
        });
    }
    public async Task<string> SetupAsync(HttpClient client, bool seed = false)
    {
        var response = await client.PostAsJsonAsync("/api/setup", new { name = "Test workspace", instructions = "Prefer primary sources.", seedExample = seed });
        response.EnsureSuccessStatusCode();
        var state = await response.Content.ReadFromJsonAsync<JsonElement>();
        return state.GetProperty("workspace").GetProperty("rootNodeId").GetString()!;
    }
    public static async Task<string> CreateAsync(HttpClient client, string parent, string title, bool run = false)
    {
        var response = await client.PostAsJsonAsync("/api/nodes", new { parentId = parent, title, question = $"Research {title}", runResearch = run });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
    }
    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        foreach (var path in new[] { DatabasePath, DatabasePath + "-wal", DatabasePath + "-shm" })
            try { File.Delete(path); } catch (IOException) { }
        try { Directory.Delete(DatabasePath + "-provider", true); } catch (IOException) { }
    }
}

public sealed class RecordingEngine : IResearchEngine
{
    public Func<EngineInfo>? InfoHandler { get; set; }
    public EngineInfo Info => InfoHandler?.Invoke() ?? new("demo", "Test engine", true, "Deterministic test double", "test");
    public Func<ChatInput, CancellationToken, Task<ChatOutput>>? ChatHandler { get; set; }
    public ChatInput? LastChat { get; private set; }
    public Func<ResearchInput, CancellationToken, Task<ResearchOutput>>? ResearchHandler { get; set; }
    public Task<ResearchOutput> ResearchAsync(ResearchInput input, CancellationToken ct) => ResearchHandler?.Invoke(input, ct)
        ?? Task.FromResult(new ResearchOutput("Demo completed", [], [new("Demo fixture finding", [], "low")], [new("Next question", "A bounded child question?", "A useful gap")]));
    public Task<ChatOutput> ChatAsync(ChatInput input, CancellationToken ct)
    {
        LastChat = input;
        return ChatHandler?.Invoke(input, ct) ?? Task.FromResult(new ChatOutput("Scoped response.", ["outside-source-id"]));
    }
}

public sealed class WorkspaceTests
{
    [Fact]
    public async Task Setup_is_persistent_and_cannot_create_a_second_root()
    {
        using var factory = new AtlasFactory(); using var client = factory.CreateClient();
        var root = await factory.SetupAsync(client);
        var again = await client.PostAsJsonAsync("/api/setup", new { name = "Duplicate", instructions = "", seedExample = false });
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        using var scope = factory.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Equal(1, await db.Workspaces.CountAsync());
        Assert.Equal(root, (await db.Workspaces.SingleAsync()).RootNodeId);
        Assert.Equal("workspace", (await db.Nodes.SingleAsync()).Kind);
        Assert.True(File.Exists(factory.DatabasePath));
    }

    [Fact]
    public async Task Nested_chat_excludes_siblings_but_root_includes_every_branch()
    {
        using var factory = new AtlasFactory(); using var client = factory.CreateClient(); var root = await factory.SetupAsync(client);
        var branch = await AtlasFactory.CreateAsync(client, root, "Research");
        var deep = await AtlasFactory.CreateAsync(client, branch, "Context");
        var sibling = await AtlasFactory.CreateAsync(client, root, "Other private topic");
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            db.Findings.AddRange(new Finding { NodeId = deep, Text = "DESCENDANT_EVIDENCE" }, new Finding { NodeId = sibling, Text = "SIBLING_SECRET" });
            await db.SaveChangesAsync();
        }
        var chat = await client.PostAsJsonAsync($"/api/nodes/{branch}/messages", new { content = "What did we learn?" });
        chat.EnsureSuccessStatusCode();
        Assert.Contains("DESCENDANT_EVIDENCE", factory.Engine.LastChat!.Context);
        Assert.DoesNotContain("SIBLING_SECRET", factory.Engine.LastChat.Context);
        Assert.DoesNotContain("Other private topic", factory.Engine.LastChat.Context);
        Assert.Equal("Prefer primary sources.", factory.Engine.LastChat.Instructions);
        var result = await chat.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(0, result.GetProperty("assistant").GetProperty("citations").GetArrayLength());
        var history = await client.GetFromJsonAsync<JsonElement>($"/api/nodes/{branch}/messages");
        Assert.Equal(2, history.GetArrayLength());
        Assert.Equal(0, (await client.GetFromJsonAsync<JsonElement>($"/api/nodes/{deep}/messages")).GetArrayLength());
        (await client.PostAsJsonAsync($"/api/nodes/{root}/messages", new { content = "Summarize everything" })).EnsureSuccessStatusCode();
        Assert.Contains("SIBLING_SECRET", factory.Engine.LastChat.Context);
        Assert.Contains("DESCENDANT_EVIDENCE", factory.Engine.LastChat.Context);
        var scopeResult = await client.GetFromJsonAsync<JsonElement>($"/api/nodes/{branch}/scope");
        Assert.Equal(2, scopeResult.GetProperty("nodeIds").GetArrayLength());
        Assert.Equal(1, scopeResult.GetProperty("ancestorIds").GetArrayLength());
    }

    [Fact]
    public async Task Approval_atomically_creates_one_node_and_job_even_when_submitted_twice()
    {
        using var factory = new AtlasFactory(); using var client = factory.CreateClient(); await factory.SetupAsync(client, true);
        var state = await client.GetFromJsonAsync<JsonElement>("/api/state");
        var proposal = state.GetProperty("proposals")[0].GetProperty("id").GetString();
        var nodeCount = state.GetProperty("nodes").GetArrayLength();
        Assert.Equal(0, state.GetProperty("jobs").GetArrayLength());
        var responses = await Task.WhenAll(
            client.PostAsJsonAsync($"/api/proposals/{proposal}/decision", new { decision = "approve" }),
            client.PostAsJsonAsync($"/api/proposals/{proposal}/decision", new { decision = "approve" }));
        foreach (var response in responses) response.EnsureSuccessStatusCode();
        var first = await responses[0].Content.ReadFromJsonAsync<JsonElement>();
        var second = await responses[1].Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(first.GetProperty("node").GetProperty("id").GetString(), second.GetProperty("node").GetProperty("id").GetString());
        state = await client.GetFromJsonAsync<JsonElement>("/api/state");
        Assert.Equal(nodeCount + 1, state.GetProperty("nodes").GetArrayLength());
        Assert.Equal(1, state.GetProperty("jobs").GetArrayLength());
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"/api/proposals/{proposal}/decision", new { decision = "reject" })).StatusCode);
    }

    [Fact]
    public async Task Deferral_and_rejection_never_launch_work()
    {
        using var factory = new AtlasFactory(); using var client = factory.CreateClient(); await factory.SetupAsync(client, true);
        var state = await client.GetFromJsonAsync<JsonElement>("/api/state");
        var proposal = state.GetProperty("proposals")[0].GetProperty("id").GetString();
        (await client.PostAsJsonAsync($"/api/proposals/{proposal}/decision", new { decision = "defer" })).EnsureSuccessStatusCode();
        (await client.PostAsJsonAsync($"/api/proposals/{proposal}/decision", new { decision = "reject" })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"/api/proposals/{proposal}/decision", new { decision = "approve" })).StatusCode);
        Assert.Equal(0, (await client.GetFromJsonAsync<JsonElement>("/api/state")).GetProperty("jobs").GetArrayLength());
    }

    [Fact]
    public async Task Root_cannot_run_research_and_duplicate_active_jobs_are_rejected()
    {
        using var factory = new AtlasFactory(); using var client = factory.CreateClient(); var root = await factory.SetupAsync(client);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync($"/api/nodes/{root}/research", new { })).StatusCode);
        var node = await AtlasFactory.CreateAsync(client, root, "Question", true);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"/api/nodes/{node}/research", new { })).StatusCode);
        var state = await client.GetFromJsonAsync<JsonElement>("/api/state");
        Assert.Equal(1, state.GetProperty("jobs").GetArrayLength());
    }

    [Fact]
    public async Task Depth_limit_is_enforced_on_the_server()
    {
        using var factory = new AtlasFactory(); factory.Configuration["Research:MaxDepth"] = "2";
        using var client = factory.CreateClient(); var root = await factory.SetupAsync(client);
        var branch = await AtlasFactory.CreateAsync(client, root, "First"); var nested = await AtlasFactory.CreateAsync(client, branch, "Second");
        var response = await client.PostAsJsonAsync("/api/nodes", new { parentId = nested, title = "Too deep", question = "Why?", runResearch = false });
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public async Task Model_call_budget_counts_chat_and_cannot_be_bypassed_by_new_child()
    {
        using var factory = new AtlasFactory(); factory.Configuration["Research:MaxModelCallsPerRootTopic"] = "1";
        using var client = factory.CreateClient(); var root = await factory.SetupAsync(client);
        var branch = await AtlasFactory.CreateAsync(client, root, "First"); var child = await AtlasFactory.CreateAsync(client, branch, "Nested");
        (await client.PostAsJsonAsync($"/api/nodes/{branch}/messages", new { content = "One" })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"/api/nodes/{child}/messages", new { content = "Two" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"/api/nodes/{child}/research", new { })).StatusCode);
    }

    [Fact]
    public async Task Cross_origin_mutation_and_form_posts_are_rejected()
    {
        using var factory = new AtlasFactory(); using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/setup") { Content = JsonContent.Create(new { name = "Unsafe", instructions = "", seedExample = false }) };
        request.Headers.Add("Origin", "https://untrusted.example");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(request)).StatusCode);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await client.PostAsync("/api/setup", new StringContent("x=1"))).StatusCode);
    }

    [Fact]
    public async Task Interrupted_jobs_fail_on_restart_and_are_not_retried_automatically()
    {
        using var factory = new AtlasFactory(); using var client = factory.CreateClient(); var root = await factory.SetupAsync(client);
        var nodeId = await AtlasFactory.CreateAsync(client, root, "Interrupted", true);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>(); var job = await db.Jobs.SingleAsync();
            job.Status = "running"; job.StartedAt = DateTime.UtcNow; await db.SaveChangesAsync();
        }
        var worker = ActivatorUtilities.CreateInstance<ResearchWorker>(factory.Services);
        await worker.RecoverInterruptedAsync(CancellationToken.None);
        var state = await client.GetFromJsonAsync<JsonElement>("/api/state");
        Assert.Equal("failed", state.GetProperty("jobs")[0].GetProperty("status").GetString());
        Assert.Contains("explicitly", state.GetProperty("jobs")[0].GetProperty("error").GetString());
        worker.Dispose();
    }

    [Fact]
    public async Task Completed_research_persists_evidence_but_only_proposes_child_work()
    {
        using var factory = new AtlasFactory(); using var client = factory.CreateClient(); var root = await factory.SetupAsync(client);
        factory.Engine.ResearchHandler = (_, _) => Task.FromResult(new ResearchOutput("A completed research summary",
            [new("Evidence", "https://example.com/paper", "Observed evidence"), new("Unsafe", "javascript:alert(1)", "Discard")],
            [new("Supported statement", [0], "high"), new("Uncited claim", [1], "high")],
            [new("Next topic", "Follow-up question?", "A discovered gap")]));
        var nodeId = await AtlasFactory.CreateAsync(client, root, "Research", true);
        var worker = ActivatorUtilities.CreateInstance<ResearchWorker>(factory.Services);
        await worker.StartAsync(CancellationToken.None);
        JsonElement state = default;
        for (var attempt = 0; attempt < 100; attempt++)
        {
            state = await client.GetFromJsonAsync<JsonElement>("/api/state");
            if (state.GetProperty("jobs")[0].GetProperty("status").GetString() == "completed") break;
            await Task.Delay(50);
        }
        await worker.StopAsync(CancellationToken.None); worker.Dispose();
        Assert.Equal("completed", state.GetProperty("jobs")[0].GetProperty("status").GetString());
        Assert.Equal(2, state.GetProperty("nodes").GetArrayLength());
        Assert.Equal(1, state.GetProperty("jobs").GetArrayLength());
        Assert.Equal("pending", state.GetProperty("proposals")[0].GetProperty("status").GetString());
        var node = state.GetProperty("nodes").EnumerateArray().Single(n => n.GetProperty("id").GetString() == nodeId);
        Assert.Equal(1, node.GetProperty("sources").GetArrayLength());
        Assert.Equal(2, node.GetProperty("findings").GetArrayLength());
        var unverified = node.GetProperty("findings").EnumerateArray().Single(f => f.GetProperty("text").GetString()!.Contains("Uncited"));
        Assert.Equal("low", unverified.GetProperty("confidence").GetString());
        Assert.Equal(0, unverified.GetProperty("sourceIds").GetArrayLength());
    }

    [Fact]
    public async Task State_does_not_mix_old_evidence_with_a_concurrently_completed_job()
    {
        using var factory = new AtlasFactory(); using var client = factory.CreateClient(); var root = await factory.SetupAsync(client);
        var nodeId = await AtlasFactory.CreateAsync(client, root, "Snapshot consistency", true);
        var runtime = factory.Services.GetRequiredService<WorkRuntime>();
        using var readerScope = factory.Services.CreateScope();
        var pause = new PauseBeforeProposalRead();
        var options = new DbContextOptionsBuilder<AtlasDb>(readerScope.ServiceProvider.GetRequiredService<DbContextOptions<AtlasDb>>())
            .AddInterceptors(pause).Options;
        await using var readerDb = new AtlasDb(options);
        var application = ActivatorUtilities.CreateInstance<AtlasApplication>(readerScope.ServiceProvider, readerDb);
        var reading = application.StateAsync(CancellationToken.None);
        Task writing = Task.CompletedTask;
        JsonElement snapshot;
        try
        {
            // Stop after Nodes, Findings, and Sources were read, before Proposals and Jobs.
            await pause.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var writeGate = runtime.Writes.WaitAsync();
            writing = CommitResearchCompletionAsync(writeGate);
            // Without a consistent read boundary the writer can finish between queries.
            // With the boundary it must wait until this snapshot has been assembled.
            if (writeGate.IsCompletedSuccessfully) await writing.WaitAsync(TimeSpan.FromSeconds(10));
            pause.Resume.TrySetResult();
            snapshot = JsonSerializer.SerializeToElement(await reading.WaitAsync(TimeSpan.FromSeconds(10)), JsonSerializerOptions.Web);
            await writing.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            pause.Resume.TrySetResult();
            await reading.WaitAsync(TimeSpan.FromSeconds(10));
            await writing.WaitAsync(TimeSpan.FromSeconds(10));
        }

        var selected = snapshot.GetProperty("nodes").EnumerateArray().Single(n => n.GetProperty("id").GetString() == nodeId);
        var completed = snapshot.GetProperty("jobs")[0].GetProperty("status").GetString() == "completed";
        Assert.Equal(completed ? 1 : 0, selected.GetProperty("sources").GetArrayLength());
        Assert.Equal(completed ? 1 : 0, selected.GetProperty("findings").GetArrayLength());
        Assert.Equal(completed ? 1 : 0, snapshot.GetProperty("proposals").GetArrayLength());

        var after = await client.GetFromJsonAsync<JsonElement>("/api/state");
        Assert.Equal("completed", after.GetProperty("jobs")[0].GetProperty("status").GetString());
        var persisted = after.GetProperty("nodes").EnumerateArray().Single(n => n.GetProperty("id").GetString() == nodeId);
        Assert.Single(persisted.GetProperty("sources").EnumerateArray());
        Assert.Single(persisted.GetProperty("findings").EnumerateArray());
        Assert.Single(after.GetProperty("proposals").EnumerateArray());

        async Task CommitResearchCompletionAsync(Task writeGate)
        {
            await writeGate;
            try
            {
                using var writerScope = factory.Services.CreateScope();
                var db = writerScope.ServiceProvider.GetRequiredService<AtlasDb>();
                var source = new Source { NodeId = nodeId, Title = "Evidence", Url = "https://example.com/paper", Excerpt = "Observed evidence" };
                db.Sources.Add(source);
                db.Findings.Add(new() { NodeId = nodeId, Text = "Supported statement", SourceIds = [source.Id], Confidence = "high" });
                db.Proposals.Add(new() { ParentNodeId = nodeId, Title = "Next topic", Question = "Follow-up question?", Rationale = "A discovered gap" });
                var node = await db.Nodes.SingleAsync(n => n.Id == nodeId);
                node.Status = "complete"; node.Summary = "Completed research";
                var job = await db.Jobs.SingleAsync();
                job.Status = "completed"; job.CompletedAt = DateTime.UtcNow;
                await db.SaveChangesAsync();
            }
            finally { runtime.Writes.Release(); }
        }
    }

    private sealed class PauseBeforeProposalRead : DbCommandInterceptor
    {
        private int _paused;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("FROM \"Proposals\"", StringComparison.Ordinal) && Interlocked.Exchange(ref _paused, 1) == 0)
            {
                Entered.TrySetResult();
                await Resume.Task.WaitAsync(cancellationToken);
            }
            return result;
        }
    }

    [Fact]
    public async Task Provider_configuration_is_blocked_during_queued_research_and_active_chat()
    {
        using var factory = new AtlasFactory(); using var client = factory.CreateClient(); var root = await factory.SetupAsync(client);
        var node = await AtlasFactory.CreateAsync(client, root, "Billing selection", true);
        var settings = factory.Services.GetRequiredService<ProviderSettings>();
        var before = settings.Current;
        var blockedJob = await client.PostAsJsonAsync("/api/provider/config", new { mode = "openai", model = "new-model" });
        Assert.Equal(HttpStatusCode.Conflict, blockedJob.StatusCode);
        Assert.Equal(before, settings.Current);
        var state = await client.GetFromJsonAsync<JsonElement>("/api/state");
        var jobId = state.GetProperty("jobs")[0].GetProperty("id").GetString();
        (await client.PostAsJsonAsync($"/api/jobs/{jobId}/cancel", new { })).EnsureSuccessStatusCode();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource<ChatOutput>(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Engine.ChatHandler = (_, _) => { entered.SetResult(); return finish.Task; };
        var message = client.PostAsJsonAsync($"/api/nodes/{node}/messages", new { content = "Keep this provider" });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            var blockedChat = await client.PostAsJsonAsync("/api/provider/config", new { mode = "openai", model = "new-model" });
            Assert.Equal(HttpStatusCode.Conflict, blockedChat.StatusCode);
            Assert.Equal(before, settings.Current);
        }
        finally { finish.TrySetResult(new("Done", [])); }
        (await message).EnsureSuccessStatusCode();
        (await client.PostAsJsonAsync("/api/provider/config", new { mode = "demo", model = "chosen-model" })).EnsureSuccessStatusCode();
        Assert.Equal("chosen-model", settings.Current.Model);
    }

    [Fact]
    public async Task Chat_waiting_on_same_scope_preserves_the_question_but_rejects_a_changed_provider_before_spending()
    {
        using var factory = new AtlasFactory(); using var client = factory.CreateClient(); var root = await factory.SetupAsync(client);
        var node = await AtlasFactory.CreateAsync(client, root, "Waiting chat");
        var settings = factory.Services.GetRequiredService<ProviderSettings>();
        var runtime = factory.Services.GetRequiredService<WorkRuntime>();
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Engine.InfoHandler = () =>
        {
            var selection = settings.Current;
            captured.TrySetResult();
            return new(selection.Mode, "Test engine", true, "Deterministic", selection.Model);
        };
        var gate = runtime.ChatGate(node);
        await gate.WaitAsync();
        var message = client.PostAsJsonAsync($"/api/nodes/{node}/messages", new { content = "Submitted under original model" });
        try
        {
            await captured.Task.WaitAsync(TimeSpan.FromSeconds(10));
            for (var i = 0; i < 200; i++)
            {
                using var check = factory.Services.CreateScope();
                if (await check.ServiceProvider.GetRequiredService<AtlasDb>().Set<Atlas.Api.Conversations.ConversationExecution>().AnyAsync()) break;
                await Task.Delay(10);
            }
            Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync("/api/provider/config", new { mode = "demo", model = "different-model" })).StatusCode);
            // Simulate an external provider-setting replacement after acceptance.
            // The normal settings endpoint correctly refuses this while queued.
            settings.Update("demo", "different-model");
        }
        finally { gate.Release(); }
        Assert.Equal(HttpStatusCode.Conflict, (await message).StatusCode);
        Assert.Null(factory.Engine.LastChat);
        var saved = Assert.Single((await client.GetFromJsonAsync<ChatMessage[]>($"/api/nodes/{node}/messages"))!);
        Assert.Equal("Submitted under original model", saved.Content); Assert.Equal("failed", saved.ResponseStatus);
        using var scope = factory.Services.CreateScope();
        Assert.Equal(0, await scope.ServiceProvider.GetRequiredService<AtlasDb>().Calls.CountAsync());
    }

    [Fact]
    public async Task Root_chat_proposes_research_but_only_approval_creates_a_child_and_job()
    {
        using var factory = new AtlasFactory(); using var client = factory.CreateClient(); var root = await factory.SetupAsync(client);
        factory.Engine.ChatHandler = (_, _) => Task.FromResult(new ChatOutput("I proposed a focused research task for your approval.", [],
            [new("Agentic research", "How should an agent select relevant evidence?", "Investigate the requested design."),
             new("Duplicate", "  how should an agent select relevant evidence?  ", "This must be deduplicated.")]));
        (await client.PostAsJsonAsync($"/api/nodes/{root}/messages", new { content = "Research agent evidence selection" })).EnsureSuccessStatusCode();
        var state = await client.GetFromJsonAsync<JsonElement>("/api/state");
        Assert.Equal(1, state.GetProperty("nodes").GetArrayLength());
        Assert.Equal(0, state.GetProperty("jobs").GetArrayLength());
        Assert.Equal(1, state.GetProperty("proposals").GetArrayLength());
        Assert.Equal("pending", state.GetProperty("proposals")[0].GetProperty("status").GetString());
        Assert.Equal(root, state.GetProperty("proposals")[0].GetProperty("parentNodeId").GetString());
        var proposalId = state.GetProperty("proposals")[0].GetProperty("id").GetString();
        (await client.PostAsJsonAsync($"/api/proposals/{proposalId}/decision", new { decision = "approve" })).EnsureSuccessStatusCode();
        state = await client.GetFromJsonAsync<JsonElement>("/api/state");
        Assert.Equal(2, state.GetProperty("nodes").GetArrayLength());
        Assert.Equal(1, state.GetProperty("jobs").GetArrayLength());
        (await client.PostAsJsonAsync($"/api/nodes/{root}/messages", new { content = "Propose that same topic again" })).EnsureSuccessStatusCode();
        Assert.Equal(1, (await client.GetFromJsonAsync<JsonElement>("/api/state")).GetProperty("proposals").GetArrayLength());
    }

    [Fact]
    public async Task Cancellation_wins_over_a_provider_that_returns_a_late_result()
    {
        using var factory = new AtlasFactory(); using var client = factory.CreateClient(); var root = await factory.SetupAsync(client);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource<ResearchOutput>(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Engine.ResearchHandler = (_, _) => { entered.SetResult(); return finish.Task; };
        var node = await AtlasFactory.CreateAsync(client, root, "Cancelled", true);
        var worker = ActivatorUtilities.CreateInstance<ResearchWorker>(factory.Services);
        await worker.StartAsync(CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var state = await client.GetFromJsonAsync<JsonElement>("/api/state");
        var jobId = state.GetProperty("jobs")[0].GetProperty("id").GetString();
        (await client.PostAsJsonAsync($"/api/jobs/{jobId}/cancel", new { })).EnsureSuccessStatusCode();
        finish.SetResult(new("This must never be saved", [], [new("Late finding", [], "low")], []));
        await worker.StopAsync(CancellationToken.None); worker.Dispose();
        state = await client.GetFromJsonAsync<JsonElement>("/api/state");
        Assert.Equal("cancelled", state.GetProperty("jobs")[0].GetProperty("status").GetString());
        var selected = state.GetProperty("nodes").EnumerateArray().Single(n => n.GetProperty("id").GetString() == node);
        Assert.Equal(0, selected.GetProperty("findings").GetArrayLength());
        Assert.NotEqual("This must never be saved", selected.GetProperty("summary").GetString());
    }
}
