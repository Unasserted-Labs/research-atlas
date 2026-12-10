using System.Net.Http.Json;
using Atlas.Api.Context;
using Atlas.Api.Conversations;
using Atlas.Api.Data;
using Atlas.Api.KnowledgeSummaries;
using Atlas.Api.Providers;
using Atlas.Api.Research;
using Atlas.Api.Settings;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Atlas.Api.Tests;

public sealed class GlobalSettingsTests
{
    [Fact]
    public void Global_preferences_persist_and_reject_stale_or_invalid_writes()
    {
        using var fixture = new PreferencesFixture(); var store = fixture.Store;
        Assert.True(store.Current.Memory.AutomaticSummaries); Assert.True(store.Current.Memory.AutomaticCompaction);
        Assert.Equal(96, store.Current.Research.MaxModelCalls); Assert.Equal(10000, store.Current.Research.RootModelCallLimit);
        var saved = store.Update(new(store.Current.Version, Memory: store.Current.Memory with { AutomaticSummaries = false },
            Context: store.Current.Context with { ModelContextTokens = 131072, ModelContextModel = "client-cannot-bind-another-model" }), "test-model");
        Assert.Equal("test-model", saved.Context.ModelContextModel);
        var reopened = new GlobalSettingsStore(new ProviderSettings(fixture.Configuration), fixture.Configuration);
        Assert.Equal(saved, reopened.Current);
        Assert.Equal(409, Assert.Throws<AtlasProblem>(() => reopened.Update(new(1, Memory: new()), "test-model")).Status);
        Assert.Equal(400, Assert.Throws<AtlasProblem>(() => reopened.Update(new(saved.Version,
            Research: saved.Research with { MaxResearchCalls = saved.Research.MaxModelCalls }), "test-model")).Status);
        Assert.Equal(saved, reopened.Current);
    }

    [Fact]
    public async Task Concurrency_changes_preserve_active_work_and_provider_acquire_all_guard()
    {
        using var fixture = new PreferencesFixture(); var store = fixture.Store;
        var limits = new ResearchLimits(fixture.Configuration, store); using var runtime = new WorkRuntime(limits);
        await runtime.Executions.WaitAsync(); await runtime.Executions.WaitAsync();
        var waiting = runtime.Executions.WaitAsync(); Assert.False(waiting.IsCompleted);
        store.Update(new(store.Current.Version, Research: store.Current.Research with { ConcurrentAgents = 1 }), "test-model");
        runtime.Executions.Release(); Assert.False(waiting.IsCompleted);
        store.Update(new(store.Current.Version, Research: store.Current.Research with { ConcurrentAgents = 3 }), "test-model");
        await waiting.WaitAsync(TimeSpan.FromSeconds(2));
        // Two operations still hold permits; provider replacement cannot acquire all.
        Assert.True(runtime.Executions.Wait(0)); Assert.False(runtime.Executions.Wait(0));
        runtime.Executions.Release(3);
        for (var i = 0; i < limits.Concurrency; i++) Assert.True(runtime.Executions.Wait(0));
        using var cancelled = new CancellationTokenSource(); var blocked = runtime.Executions.WaitAsync(cancelled.Token); cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => blocked);
        runtime.Executions.Release(3);
        for (var i = 0; i < limits.Concurrency; i++) Assert.True(runtime.Executions.Wait(0));
        runtime.Executions.Release(3);
    }

    [Fact]
    public void Automatic_context_uses_global_capacity_only_for_its_bound_model()
    {
        using var fixture = new PreferencesFixture(); var engine = new MemoryEngine();
        var policy = new ContextPolicy(fixture.Configuration, engine, fixture.Store);
        Assert.Equal("auto", policy.DefaultProfileId()); Assert.Null(policy.ModelContextTokens);
        Assert.Equal(65536, policy.RequireProfile("auto").InputTokenBudget);
        fixture.Store.Update(new(fixture.Store.Current.Version, Context: fixture.Store.Current.Context with { ModelContextTokens = 131072 }), engine.Info.Model);
        Assert.Equal(131072 - 8192, policy.RequireProfile("auto").InputTokenBudget);
        engine.Model = "different-model";
        Assert.Null(policy.ModelContextTokens); Assert.Equal(65536, policy.RequireProfile("auto").InputTokenBudget);
        fixture.Store.Update(new(fixture.Store.Current.Version, Context: fixture.Store.Current.Context with { Adaptive = false, InputTokenLimit = 32768 }), engine.Info.Model);
        Assert.Null(policy.ModelContextTokens); Assert.Equal("test-model", fixture.Store.Current.Context.ModelContextModel);
        Assert.Equal(32768, policy.RequireProfile("auto").InputTokenBudget);
    }

    [Fact]
    public async Task Automatic_summaries_cover_all_workspaces_and_share_one_global_ceiling()
    {
        await using var fixture = await SummaryFixture.CreateAsync(globalSettings: true);
        var settings = fixture.Services.GetRequiredService<GlobalSettingsStore>();
        settings.Update(new(settings.Current.Version, Memory: settings.Current.Memory with { SummaryDailyCallLimit = 2 }), fixture.Engine.Info.Model);
        var child = await fixture.TopicAsync(fixture.RootId, "Source identity"); await fixture.EvidenceAsync(child);
        var secondWorkspace = Guid.NewGuid().ToString(); var secondRoot = Guid.NewGuid().ToString();
        await fixture.DbAsync(async db =>
        {
            db.Workspaces.Add(new() { Id = secondWorkspace, RootNodeId = secondRoot, Name = "Another research workspace" });
            db.Nodes.Add(new() { Id = secondRoot, WorkspaceId = secondWorkspace, BudgetRootId = secondRoot, Kind = "workspace", Title = "Independent evidence" });
            db.Findings.Add(new() { NodeId = secondRoot, Text = "This observation remains unverified.", Kind = "hypothesis" });
            await db.SaveChangesAsync();
        });
        for (var i = 0; i < 2; i++) { await fixture.Worker.ScheduleAutomaticAsync(default); Assert.True(await fixture.Worker.ProcessOneAsync(default)); }
        using (var scope = fixture.Services.CreateScope())
        {
            var maintenance = scope.ServiceProvider.GetRequiredService<SummaryMaintenance>();
            var first = await maintenance.SettingsAsync(fixture.WorkspaceId, default); var second = await maintenance.SettingsAsync(secondWorkspace, default);
            Assert.True(first.AutoRefresh); Assert.True(second.AutoRefresh); Assert.Equal(2, first.CallsUsedToday); Assert.Equal(2, second.CallsUsedToday);
            Assert.Equal(0, first.CallsRemainingToday);
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            Assert.Equal(2, await db.Set<KnowledgeSummaryRun>().Select(r => r.WorkspaceId).Distinct().CountAsync());
            Assert.Empty(await db.Set<KnowledgeSummarySettings>().ToListAsync()); // no hidden workspace opt-in required
        }
        await fixture.Worker.ScheduleAutomaticAsync(default); Assert.False(await fixture.Worker.ProcessOneAsync(default));
        settings.Update(new(settings.Current.Version, Memory: settings.Current.Memory with { AutomaticSummaries = false, SummaryDailyCallLimit = 100 }), fixture.Engine.Info.Model);
        await fixture.Worker.ScheduleAutomaticAsync(default); Assert.False(await fixture.Worker.ProcessOneAsync(default));
        Assert.Equal(2, fixture.Reasoner.Calls);
    }

    [Fact]
    public async Task Automatic_compaction_keeps_originals_and_does_not_repeat_failed_input()
    {
        using var factory = new AtlasFactory(); var engine = new MemoryEngine();
        factory.Configuration["Memory:CompactionThresholdTokens"] = "2000";
        using var host = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IResearchEngine>(); services.AddSingleton<IResearchEngine>(engine); services.AddSingleton<GlobalSettingsStore>();
            foreach (var registration in services.Where(s => s.ServiceType == typeof(IHostedService) && s.ImplementationType == typeof(KnowledgeSummaryWorker)).ToArray()) services.Remove(registration);
        }));
        using var client = host.CreateClient(); var root = await factory.SetupAsync(client);
        var conversation = (await (await client.PostAsJsonAsync("/api/conversations", new CreateConversationRequest(ScopeNodeIds: [root]))).Content.ReadFromJsonAsync<Conversation>())!;
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            for (var i = 0; i < 5; i++)
            {
                var message = new ChatMessage { ConversationId = conversation.Id, NodeId = root, ScopeNodeIds = [root], Content = "Original constraint " + i + new string('x', 1500), CreatedAt = DateTime.UtcNow.AddHours(-1).AddMinutes(i) };
                db.Messages.Add(message); db.Messages.Add(new() { ConversationId = conversation.Id, NodeId = root, ScopeNodeIds = [root], Role = "assistant", ReplyToMessageId = message.Id,
                    Content = "An unverified explanation " + new string('y', 1500), CreatedAt = message.CreatedAt.AddSeconds(1) });
            }
            await db.SaveChangesAsync();
        }
        var before = (await client.GetFromJsonAsync<ChatMessage[]>($"/api/conversations/{conversation.Id}/messages"))!;
        engine.Fail = true;
        using (var scope = host.Services.CreateScope())
            Assert.Equal("paused", (await scope.ServiceProvider.GetRequiredService<ConversationMemoryService>().TryAutomaticAsync(conversation.Id, default)).Status);
        Assert.Equal(1, engine.Compactions);
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            await db.Calls.ExecuteUpdateAsync(s => s.SetProperty(c => c.CreatedAt, DateTime.UtcNow.AddMinutes(-10)));
            Assert.Equal("paused", (await scope.ServiceProvider.GetRequiredService<ConversationMemoryService>().TryAutomaticAsync(conversation.Id, default)).Status);
            Assert.Single(await db.Calls.ToListAsync());
        }
        Assert.Equal(1, engine.Compactions);
        // A changed original input can legitimately produce a new memory attempt.
        engine.Fail = false;
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>(); var oldest = await db.Messages.OrderBy(m => m.CreatedAt).FirstAsync();
            oldest.Content += " Corrected constraint."; await db.SaveChangesAsync(); before.First(m => m.Id == oldest.Id).Content = oldest.Content;
            Assert.Equal("completed", (await scope.ServiceProvider.GetRequiredService<ConversationMemoryService>().TryAutomaticAsync(conversation.Id, default)).Status);
            Assert.Equal(2, await db.Calls.CountAsync()); Assert.Single(await db.Set<ConversationMemory>().ToListAsync());
        }
        Assert.Equal(2, engine.Compactions);
        var after = (await client.GetFromJsonAsync<ChatMessage[]>($"/api/conversations/{conversation.Id}/messages"))!;
        Assert.Equal(before.Select(m => (m.Id, m.Content)), after.Select(m => (m.Id, m.Content)));
    }

    [Fact]
    public async Task Disabling_global_automatic_memory_cancels_an_inflight_compaction()
    {
        using var factory = new AtlasFactory(); var engine = new MemoryEngine();
        factory.Configuration["Memory:CompactionThresholdTokens"] = "2000";
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.BeforeOutput = async ct => { started.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); };
        using var host = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IResearchEngine>(); services.AddSingleton<IResearchEngine>(engine); services.AddSingleton<GlobalSettingsStore>();
            foreach (var registration in services.Where(s => s.ServiceType == typeof(IHostedService) && s.ImplementationType == typeof(KnowledgeSummaryWorker)).ToArray()) services.Remove(registration);
        }));
        using var client = host.CreateClient(); var root = await factory.SetupAsync(client);
        var conversation = (await (await client.PostAsJsonAsync("/api/conversations", new CreateConversationRequest(ScopeNodeIds: [root]))).Content.ReadFromJsonAsync<Conversation>())!;
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        for (var i = 0; i < 5; i++)
        {
            var message = new ChatMessage { ConversationId = conversation.Id, NodeId = root, ScopeNodeIds = [root], Content = new string('x', 1500), CreatedAt = DateTime.UtcNow.AddHours(-1).AddMinutes(i) };
            db.Messages.Add(message); db.Messages.Add(new() { ConversationId = conversation.Id, NodeId = root, ScopeNodeIds = [root], Role = "assistant", ReplyToMessageId = message.Id,
                Content = new string('y', 1500), CreatedAt = message.CreatedAt.AddSeconds(1) });
        }
        await db.SaveChangesAsync();
        var memory = scope.ServiceProvider.GetRequiredService<ConversationMemoryService>();
        var pending = memory.TryAutomaticAsync(conversation.Id, default); await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var settings = host.Services.GetRequiredService<GlobalSettingsStore>();
        settings.Update(new(settings.Current.Version, Memory: settings.Current.Memory with { AutomaticCompaction = false }), engine.Info.Model);
        var result = await pending.WaitAsync(TimeSpan.FromSeconds(5)); Assert.Equal("paused", result.Status); Assert.Contains("disabled", result.Notice!);
        Assert.Empty(await db.Set<ConversationMemory>().ToListAsync()); Assert.Equal(10, await db.Messages.CountAsync()); Assert.Single(await db.Calls.ToListAsync());
        Assert.Equal("disabled", (await memory.TryAutomaticAsync(conversation.Id, default)).Status); Assert.Equal(1, engine.Compactions);
    }

    private sealed class PreferencesFixture : IDisposable
    {
        private readonly string directory = Path.Combine(Path.GetTempPath(), "atlas-global-settings-" + Guid.NewGuid());
        public IConfiguration Configuration { get; }
        public GlobalSettingsStore Store { get; }
        public PreferencesFixture()
        {
            Configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Research:DataPath"] = directory }).Build();
            Store = new(new ProviderSettings(Configuration), Configuration);
        }
        public void Dispose() { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    private sealed class MemoryEngine : IResearchEngine, IConversationCompactor
    {
        public string Model { get; set; } = "test-model";
        public bool Fail { get; set; }
        public int Compactions { get; private set; }
        public Func<CancellationToken, Task>? BeforeOutput { get; set; }
        public EngineInfo Info => new("demo", "Controlled memory", true, "Test only", Model);
        public Task<ResearchOutput> ResearchAsync(ResearchInput input, CancellationToken ct) => Task.FromResult(new ResearchOutput("Unused", [], [], []));
        public Task<ChatOutput> ChatAsync(ChatInput input, CancellationToken ct) => Task.FromResult(new ChatOutput("Saved explanation.", []));
        public async Task<ConversationCompactionOutput> CompactAsync(ConversationCompactionInput input, CancellationToken ct)
        {
            Compactions++; if (Fail) throw new ProviderException("Controlled test failure.");
            if (BeforeOutput is not null) await BeforeOutput(ct);
            return new ConversationCompactionOutput("Recorded constraints remain provisional; consult the original turns.", input.Turns.Select(t => t.Id).ToArray(), new(100, 20, 0));
        }
    }
}
