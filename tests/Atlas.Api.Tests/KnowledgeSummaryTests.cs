using System.Text.Json;
using Atlas.Api.Data;
using Atlas.Api.KnowledgeSummaries;
using Atlas.Api.Research;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Atlas.Api.Tests;

public sealed class KnowledgeSummaryTests
{
    [Fact]
    public async Task Reads_remain_free_and_stale_summary_text_is_withheld_after_source_edit()
    {
        await using var fixture = await SummaryFixture.CreateAsync();
        var topic = await fixture.TopicAsync(fixture.RootId, "Delivery guarantees");
        var evidence = await fixture.EvidenceAsync(topic);
        var missing = await fixture.GetAsync(topic);
        Assert.Equal("missing", missing.Status); Assert.Null(missing.Content);
        Assert.Equal(0, fixture.Reasoner.Calls);
        await fixture.DbAsync(async db => { Assert.Empty(await db.Calls.ToListAsync()); Assert.Empty(await db.Set<KnowledgeSummaryRun>().ToListAsync()); });
        await fixture.RefreshAsync(topic); Assert.True(await fixture.Worker.ProcessOneAsync(default));
        var fresh = await fixture.GetAsync(topic); Assert.True(fresh.IsFresh); Assert.NotNull(fresh.Content);
        Assert.Contains(evidence.Source, fresh.Content!.CurrentConclusions.Single().SourceIds);
        await fixture.DbAsync(async db => { var source = await db.Sources.SingleAsync(s => s.Id == evidence.Source); source.Excerpt = "The independent replication failed."; await db.SaveChangesAsync(); });
        var stale = await fixture.GetAsync(topic);
        Assert.False(stale.IsFresh); Assert.Equal("stale", stale.Status); Assert.Null(stale.Content);
        Assert.NotEqual(fresh.CurrentRevision, stale.CurrentRevision); Assert.Equal(1, fixture.Reasoner.Calls);
    }

    [Fact]
    public async Task Freshness_propagates_to_ancestors_but_unchanged_child_conclusions_reuse_parent_summary()
    {
        await using var fixture = await SummaryFixture.CreateAsync();
        var topic = await fixture.TopicAsync(fixture.RootId, "Receipt reuse"); var evidence = await fixture.EvidenceAsync(topic);
        await fixture.RefreshAndProcessAsync(topic); await fixture.RefreshAndProcessAsync(fixture.RootId);
        var root = await fixture.GetAsync(fixture.RootId); Assert.True(root.IsFresh);
        await fixture.DbAsync(async db =>
        {
            var finding = await db.Findings.SingleAsync(f => f.Id == evidence.Finding); finding.Text += " Additional measurements remain inconclusive.";
            // Research completion also updates its raw per-run summary. This is not
            // an additional parent dependency once a maintained child brief exists.
            (await db.Nodes.SingleAsync(n => n.Id == topic)).Summary = "RAW_LATEST_RESEARCH_SUMMARY: another bounded measurement.";
            await db.SaveChangesAsync();
        });
        Assert.False((await fixture.GetAsync(topic)).IsFresh); Assert.False((await fixture.GetAsync(fixture.RootId)).IsFresh);
        // This test reasoner deliberately returns the same supported, provisional
        // conclusion; a changed measurement did not change the summary's meaning.
        await fixture.RefreshAndProcessAsync(topic);
        var unchanged = await fixture.GetAsync(fixture.RootId); Assert.True(unchanged.IsFresh);
        Assert.Equal(root.GeneratedAt, unchanged.GeneratedAt);
        using (var scope = fixture.Services.CreateScope())
        {
            var parentInput = (await scope.ServiceProvider.GetRequiredService<SummarySnapshotReader>().ReadAsync(fixture.WorkspaceId, fixture.RootId, default)).Input;
            Assert.DoesNotContain("RAW_LATEST_RESEARCH_SUMMARY", parentInput.Evidence);
        }
        await fixture.RefreshAsync(fixture.RootId); Assert.False(await fixture.Worker.ProcessOneAsync(default));
        Assert.Equal(3, fixture.Reasoner.Calls);
    }

    [Fact]
    public async Task Parent_uses_fresh_child_briefs_and_trust_changes_invalidate_even_when_child_wording_does_not_change()
    {
        await using var fixture = await SummaryFixture.CreateAsync(); var child = await fixture.TopicAsync(fixture.RootId, "Measured delivery");
        var evidence = await fixture.EvidenceAsync(child);
        await fixture.DbAsync(async db => { (await db.Sources.SingleAsync()).Excerpt = "RAW_SOURCE_DETAIL_NOT_REPEATED_AT_PARENT"; await db.SaveChangesAsync(); });
        await fixture.RefreshAndProcessAsync(child);
        using (var scope = fixture.Services.CreateScope())
        {
            var snapshot = await scope.ServiceProvider.GetRequiredService<SummarySnapshotReader>().ReadAsync(fixture.WorkspaceId, fixture.RootId, default);
            Assert.Contains("derivedChildSummary", snapshot.Input.Evidence);
            Assert.DoesNotContain("RAW_SOURCE_DETAIL_NOT_REPEATED_AT_PARENT", snapshot.Input.Evidence);
            Assert.Contains("externalAgent", snapshot.Input.Evidence);
        }
        await fixture.RefreshAndProcessAsync(fixture.RootId);
        await fixture.DbAsync(async db => { (await db.Sources.SingleAsync(s => s.Id == evidence.Source)).Origin = "web"; await db.SaveChangesAsync(); });
        await fixture.RefreshAndProcessAsync(child);
        Assert.False((await fixture.GetAsync(fixture.RootId)).IsFresh);
    }

    [Fact]
    public async Task Branch_moves_archives_and_evidence_links_invalidate_without_exposing_sibling_material()
    {
        await using var fixture = await SummaryFixture.CreateAsync();
        var selected = await fixture.TopicAsync(fixture.RootId, "Selected scope");
        var hidden = await fixture.TopicAsync(fixture.RootId, "PRIVATE_SIBLING_TITLE");
        var shared = await fixture.EvidenceAsync(hidden);
        await fixture.DbAsync(async db =>
        {
            db.Findings.Add(new Finding { NodeId = hidden, Text = "PRIVATE_SIBLING_FINDING" });
            db.EvidenceLinks.Add(new EvidenceLink { WorkspaceId = fixture.WorkspaceId, NodeId = selected, FindingId = shared.Finding });
            await db.SaveChangesAsync();
        });
        using (var scope = fixture.Services.CreateScope())
        {
            var snapshot = await scope.ServiceProvider.GetRequiredService<SummarySnapshotReader>().ReadAsync(fixture.WorkspaceId, selected, default);
            Assert.Contains(shared.Finding, snapshot.Input.Evidence); Assert.Contains("Agent-supplied, unverified", snapshot.Input.Evidence);
            Assert.DoesNotContain("PRIVATE_SIBLING", snapshot.Input.Evidence); Assert.DoesNotContain(hidden, snapshot.Input.AllowedNodeIds);
        }
        await fixture.RefreshAndProcessAsync(selected);
        await fixture.DbAsync(async db => { (await db.EvidenceLinks.SingleAsync()).ArchivedAt = DateTime.UtcNow; await db.SaveChangesAsync(); });
        Assert.False((await fixture.GetAsync(selected)).IsFresh);
        var child = await fixture.TopicAsync(selected, "Nested concept"); await fixture.EvidenceAsync(child);
        await fixture.RefreshAndProcessAsync(child); await fixture.RefreshAndProcessAsync(selected);
        await fixture.DbAsync(async db => { var node = await db.Nodes.SingleAsync(n => n.Id == child); node.ParentId = hidden; await db.SaveChangesAsync(); });
        Assert.False((await fixture.GetAsync(selected)).IsFresh);
        await fixture.RefreshAndProcessAsync(selected);
        await fixture.DbAsync(async db => { var node = await db.Nodes.SingleAsync(n => n.Id == selected); node.ArchivedAt = DateTime.UtcNow; await db.SaveChangesAsync(); });
        await Assert.ThrowsAsync<AtlasProblem>(() => fixture.GetAsync(selected));
    }

    [Fact]
    public async Task Changed_evidence_during_model_call_discards_output_and_does_not_overwrite_originals()
    {
        await using var fixture = await SummaryFixture.CreateAsync(); var evidence = await fixture.EvidenceAsync(fixture.RootId);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Reasoner.Handler = async (input, ct) => { started.SetResult(); await release.Task.WaitAsync(ct); return SummaryReasonerFixture.Output(input); };
        await fixture.RefreshAsync(fixture.RootId); var processing = fixture.Worker.ProcessOneAsync(default);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await fixture.DbAsync(async db => { var finding = await db.Findings.SingleAsync(f => f.Id == evidence.Finding); finding.Text = "NEW_RESULT_UNCHANGED_BY_SUMMARY"; await db.SaveChangesAsync(); });
        release.SetResult(); await processing;
        var view = await fixture.GetAsync(fixture.RootId); Assert.False(view.IsFresh); Assert.Null(view.Content);
        Assert.Equal("discarded", view.LastRun!.Status);
        await fixture.DbAsync(async db => { Assert.Empty(await db.Set<KnowledgeSummary>().ToListAsync()); Assert.Equal("NEW_RESULT_UNCHANGED_BY_SUMMARY", (await db.Findings.SingleAsync()).Text); });
    }

    [Fact]
    public async Task Invalid_citations_are_rejected_and_attempts_consume_visible_bounded_allowance()
    {
        await using var fixture = await SummaryFixture.CreateAsync(); await fixture.EvidenceAsync(fixture.RootId);
        using (var scope = fixture.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<SummaryMaintenance>().UpdateSettingsAsync(fixture.WorkspaceId, new(false, 1), default);
        fixture.Reasoner.Handler = (input, ct) => Task.FromResult(SummaryReasonerFixture.Output(input) with
        {
            Content = SummaryReasonerFixture.Output(input).Content with { CurrentConclusions = [new("Unsupported cross-scope reference", [], ["outside-source"], [])] }
        });
        await fixture.RefreshAndProcessAsync(fixture.RootId);
        var failed = await fixture.GetAsync(fixture.RootId); Assert.Equal("failed", failed.Status); Assert.Null(failed.Content);
        Assert.Contains("unsupported", failed.LastRun!.Error);
        await Assert.ThrowsAsync<AtlasProblem>(() => fixture.RefreshAsync(fixture.RootId));
        using (var scope = fixture.Services.CreateScope())
        {
            var settings = await scope.ServiceProvider.GetRequiredService<SummaryMaintenance>().SettingsAsync(fixture.WorkspaceId, default);
            Assert.Equal(1, settings.CallsUsedToday); Assert.Equal(0, settings.CallsRemainingToday); Assert.Single(settings.RecentRuns);
        }
        await fixture.DbAsync(async db => { Assert.Single(await db.Calls.Where(c => c.Kind == "knowledgeSummary").ToListAsync()); Assert.Empty(await db.Set<KnowledgeSummary>().ToListAsync()); });
    }

    [Fact]
    public async Task Automatic_maintenance_is_opt_in_deepest_first_and_does_not_retry_failures_or_restart_work()
    {
        await using var fixture = await SummaryFixture.CreateAsync(); var child = await fixture.TopicAsync(fixture.RootId, "Leaf concept"); await fixture.EvidenceAsync(child);
        await fixture.Worker.ScheduleAutomaticAsync(default);
        await fixture.DbAsync(async db => Assert.Empty(await db.Set<KnowledgeSummaryRun>().ToListAsync()));
        using (var scope = fixture.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<SummaryMaintenance>().UpdateSettingsAsync(fixture.WorkspaceId, new(true, 6), default);
        await fixture.Worker.ScheduleAutomaticAsync(default);
        await fixture.DbAsync(async db => { var run = await db.Set<KnowledgeSummaryRun>().SingleAsync(); Assert.Equal(child, run.NodeId); Assert.True(run.Automatic); });
        fixture.Reasoner.Handler = (_, _) => throw new InvalidOperationException("Simulated failed provider");
        await fixture.Worker.ProcessOneAsync(default);
        await fixture.Worker.ScheduleAutomaticAsync(default); // ancestor may use saved raw evidence; the failed leaf cannot replay
        await fixture.DbAsync(async db => Assert.Single(await db.Set<KnowledgeSummaryRun>().Where(r => r.NodeId == child).ToListAsync()));
        var restarted = fixture.NewWorker(); await restarted.RecoverInterruptedAsync(default);
        await fixture.DbAsync(async db => Assert.DoesNotContain(await db.Set<KnowledgeSummaryRun>().ToListAsync(), r => r.Status is "queued" or "running"));
        await restarted.ScheduleAutomaticAsync(default);
        await fixture.DbAsync(async db => Assert.DoesNotContain(await db.Set<KnowledgeSummaryRun>().ToListAsync(), r => r.Status == "queued"));
        Assert.Equal(1, fixture.Reasoner.Calls);
    }

    [Fact]
    public async Task Provider_switch_does_not_silently_transfer_opted_in_summary_spend()
    {
        await using var fixture = await SummaryFixture.CreateAsync(); await fixture.EvidenceAsync(fixture.RootId);
        using (var scope = fixture.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<SummaryMaintenance>().UpdateSettingsAsync(fixture.WorkspaceId, new(true, 6), default);
        fixture.Engine.InfoHandler = () => new("openai", "A changed provider", true, "Test only", "new-model");
        await fixture.Worker.ScheduleAutomaticAsync(default);
        await fixture.DbAsync(async db => Assert.Empty(await db.Set<KnowledgeSummaryRun>().ToListAsync()));
        using var current = fixture.Services.CreateScope();
        Assert.Contains("paused", (await current.ServiceProvider.GetRequiredService<SummaryMaintenance>().SettingsAsync(fixture.WorkspaceId, default)).Notice);
        Assert.Equal(0, fixture.Reasoner.Calls);
    }

    [Fact]
    public async Task Relationship_notes_shared_evidence_notes_and_workspace_methodology_are_revisioned()
    {
        await using var fixture = await SummaryFixture.CreateAsync();
        var first = await fixture.TopicAsync(fixture.RootId, "Transport"); var second = await fixture.TopicAsync(fixture.RootId, "Storage");
        var evidence = await fixture.EvidenceAsync(first);
        await fixture.DbAsync(async db =>
        {
            db.NodeRelations.Add(new() { WorkspaceId = fixture.WorkspaceId, FromNodeId = first, ToNodeId = second, Kind = "dependsOn", Notes = "RELATION_ASSUMPTION" });
            db.EvidenceLinks.Add(new() { WorkspaceId = fixture.WorkspaceId, NodeId = second, FindingId = evidence.Finding, Notes = "SHARED_EVIDENCE_LIMIT" });
            await db.SaveChangesAsync();
        });
        using (var scope = fixture.Services.CreateScope())
        {
            var input = (await scope.ServiceProvider.GetRequiredService<SummarySnapshotReader>().ReadAsync(fixture.WorkspaceId, fixture.RootId, default)).Input;
            Assert.Contains("RELATION_ASSUMPTION", input.Evidence); Assert.Contains("SHARED_EVIDENCE_LIMIT", input.Evidence);
        }
        await fixture.RefreshAndProcessAsync(fixture.RootId);
        await fixture.DbAsync(async db => { (await db.NodeRelations.SingleAsync()).Notes = "The dependency was disproved."; await db.SaveChangesAsync(); });
        Assert.False((await fixture.GetAsync(fixture.RootId)).IsFresh);
        await fixture.RefreshAndProcessAsync(second);
        await fixture.DbAsync(async db => { (await db.EvidenceLinks.SingleAsync()).Notes = "The shared observation did not reproduce."; await db.SaveChangesAsync(); });
        Assert.False((await fixture.GetAsync(second)).IsFresh);
        await fixture.RefreshAndProcessAsync(first);
        await fixture.DbAsync(async db => { (await db.Workspaces.SingleAsync()).Instructions = "Compare competing interpretations explicitly."; await db.SaveChangesAsync(); });
        Assert.False((await fixture.GetAsync(first)).IsFresh);
    }

    [Fact]
    public async Task Additive_schema_and_new_workspace_do_not_restore_cached_claims_or_upkeep_permission()
    {
        await using var fixture = await SummaryFixture.CreateAsync(); await fixture.EvidenceAsync(fixture.RootId);
        await fixture.RefreshAndProcessAsync(fixture.RootId);
        await fixture.DbAsync(async db =>
        {
            await db.Database.ExecuteSqlRawAsync("DROP TABLE KnowledgeSummaryRuns;");
            await db.Database.ExecuteSqlRawAsync("DROP TABLE KnowledgeSummaries;");
            await db.Database.ExecuteSqlRawAsync("DROP TABLE KnowledgeSummarySettings;");
            await KnowledgeSummarySchema.ApplyAsync(db); await KnowledgeSummarySchema.ApplyAsync(db);
            Assert.Single(await db.Findings.ToListAsync()); Assert.Single(await db.Sources.ToListAsync());
        });
        Assert.Null((await fixture.GetAsync(fixture.RootId)).Content);
        using var scope = fixture.Services.CreateScope();
        Assert.False((await scope.ServiceProvider.GetRequiredService<SummaryMaintenance>().SettingsAsync(fixture.WorkspaceId, default)).AutoRefresh);
        Assert.Equal(1, fixture.Reasoner.Calls);
    }

    [Fact]
    public async Task Input_is_bounded_and_partial_coverage_preserves_full_originals()
    {
        await using var fixture = await SummaryFixture.CreateAsync();
        await fixture.DbAsync(async db =>
        {
            for (var i = 0; i < 30; i++) db.Findings.Add(new Finding { NodeId = fixture.RootId, Text = new string('x', 6000), Kind = i == 0 ? "contradiction" : "hypothesis" });
            await db.SaveChangesAsync();
        });
        using var scope = fixture.Services.CreateScope();
        var snapshot = await scope.ServiceProvider.GetRequiredService<SummarySnapshotReader>().ReadAsync(fixture.WorkspaceId, fixture.RootId, default);
        Assert.True(snapshot.Input.Evidence.Length <= 24000); Assert.True(snapshot.Input.Coverage.Partial);
        Assert.True(snapshot.Input.Coverage.IncludedFindings < snapshot.Input.Coverage.TotalFindings);
        Assert.Contains("contradiction", snapshot.Input.Evidence);
        await fixture.DbAsync(async db => { Assert.Equal(30, await db.Findings.CountAsync()); Assert.All(await db.Findings.ToListAsync(), f => Assert.Equal(6000, f.Text.Length)); });
    }
}

internal sealed class SummaryReasonerFixture : IKnowledgeSummaryReasoner
{
    public int Calls { get; private set; }
    public Func<SummaryInput, CancellationToken, Task<SummaryOutput>>? Handler { get; set; }
    public Task<SummaryOutput> SummarizeKnowledgeAsync(SummaryInput input, CancellationToken ct)
    { Calls++; return Handler?.Invoke(input, ct) ?? Task.FromResult(Output(input)); }
    internal static SummaryOutput Output(SummaryInput input) => new(new("Current research remains provisional.", "Resolve the objective using concrete evidence.", [],
        [new("The saved experiment has limits; inspect the original before relying on it.", input.AllowedFindingIds.Take(1).ToArray(), input.AllowedSourceIds.Take(1).ToArray(), [input.NodeId])],
        [], [], [], [], [new("Unverified evidence is not independently established.", [], [], [])]), new(100, 50, 0));
}

internal sealed class SummaryFixture : IAsyncDisposable
{
    private readonly string path = Path.Combine(Path.GetTempPath(), "atlas-summary-" + Guid.NewGuid() + ".db");
    public ServiceProvider Services { get; private set; } = null!;
    public RecordingEngine Engine { get; } = new();
    public SummaryReasonerFixture Reasoner { get; } = new();
    public string WorkspaceId { get; } = Guid.NewGuid().ToString();
    public string RootId { get; } = Guid.NewGuid().ToString();
    public KnowledgeSummaryWorker Worker { get; private set; } = null!;
    public static async Task<SummaryFixture> CreateAsync(bool globalSettings = false)
    {
        var fixture = new SummaryFixture();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["Summaries:DisableWorker"] = "true", ["Summaries:DebounceSeconds"] = "0", ["Research:DataPath"] = fixture.path + "-settings" }).Build();
        var services = new ServiceCollection(); services.AddSingleton<IConfiguration>(configuration);
        if (globalSettings)
        { services.AddSingleton<Atlas.Api.Providers.ProviderSettings>(); services.AddSingleton<Atlas.Api.Settings.GlobalSettingsStore>(); }
        services.AddSingleton<ResearchLimits>(); services.AddSingleton<WorkRuntime>(); services.AddScoped<BudgetService>();
        services.AddSingleton<IResearchEngine>(fixture.Engine); services.AddDbContext<AtlasDb>(options => options.UseSqlite("Data Source=" + fixture.path));
        services.AddKnowledgeSummaries(configuration); services.AddSingleton<IKnowledgeSummaryReasoner>(fixture.Reasoner);
        fixture.Services = services.BuildServiceProvider(); fixture.Worker = fixture.NewWorker();
        await fixture.DbAsync(async db =>
        {
            await db.Database.EnsureCreatedAsync();
            db.Workspaces.Add(new() { Id = fixture.WorkspaceId, RootNodeId = fixture.RootId, Name = "Research summaries", Instructions = "Preserve uncertainty." });
            db.Nodes.Add(new() { Id = fixture.RootId, WorkspaceId = fixture.WorkspaceId, BudgetRootId = fixture.RootId, Title = "Research summaries", Kind = "workspace" });
            await db.SaveChangesAsync();
        });
        return fixture;
    }
    public KnowledgeSummaryWorker NewWorker() => new(Services.GetRequiredService<IServiceScopeFactory>(),
        Services.GetRequiredService<WorkRuntime>(), Services.GetRequiredService<KnowledgeSummaryRuntime>(),
        Services.GetRequiredService<KnowledgeSummaryLimits>(), Services.GetRequiredService<ResearchLimits>(), NullLogger<KnowledgeSummaryWorker>.Instance,
        Services.GetService<Atlas.Api.Settings.GlobalSettingsStore>());
    public async Task DbAsync(Func<AtlasDb, Task> action)
    { using var scope = Services.CreateScope(); await action(scope.ServiceProvider.GetRequiredService<AtlasDb>()); }
    public async Task<string> TopicAsync(string parent, string title)
    {
        var id = Guid.NewGuid().ToString();
        await DbAsync(async db => { var owner = await db.Nodes.SingleAsync(n => n.Id == parent); db.Nodes.Add(new()
        { Id = id, WorkspaceId = WorkspaceId, ParentId = parent, BudgetRootId = owner.Kind == "workspace" ? id : owner.BudgetRootId,
            Title = title, Question = "What does saved evidence establish?", Depth = owner.Depth + 1 }); await db.SaveChangesAsync(); });
        return id;
    }
    public async Task<(string Finding, string Source)> EvidenceAsync(string topic)
    {
        var source = new Source { NodeId = topic, Title = "Prototype record", Url = "https://example.org/trial", Excerpt = "A bounded experiment reported a limitation.", Origin = "externalAgent" };
        var finding = new Finding { NodeId = topic, Text = "The prototype result remains provisional.", Kind = "experiment", SourceIds = [source.Id] };
        await DbAsync(async db => { db.Sources.Add(source); db.Findings.Add(finding); await db.SaveChangesAsync(); }); return (finding.Id, source.Id);
    }
    public async Task<SummaryView> GetAsync(string nodeId)
    { using var scope = Services.CreateScope(); return await scope.ServiceProvider.GetRequiredService<KnowledgeSummaryService>().GetAsync(WorkspaceId, nodeId, default); }
    public async Task RefreshAsync(string nodeId)
    { using var scope = Services.CreateScope(); await scope.ServiceProvider.GetRequiredService<SummaryMaintenance>().RefreshAsync(WorkspaceId, nodeId, default); }
    public async Task RefreshAndProcessAsync(string nodeId) { await RefreshAsync(nodeId); Assert.True(await Worker.ProcessOneAsync(default)); }
    public async ValueTask DisposeAsync()
    {
        await Services.DisposeAsync();
        foreach (var file in new[] { path, path + "-wal", path + "-shm" }) try { File.Delete(file); } catch (IOException) { }
        if (Directory.Exists(path + "-settings")) Directory.Delete(path + "-settings", true);
    }
}
