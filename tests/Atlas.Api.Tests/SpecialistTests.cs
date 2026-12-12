using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Atlas.Api.Data;
using Atlas.Api.Hosting;
using Atlas.Api.Integrations;
using Atlas.Api.Research;
using Atlas.Api.Specialists;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace Atlas.Api.Tests;

public sealed class SpecialistTests
{
    private const string Url = "/api/library";
    private const string Agent = "/agent/v1/library/";
    private static async Task<Execution> Send(HttpClient client, TurnRequest request, bool wait = true)
    {
        var response = await client.PostAsJsonAsync(Url + "/turns", request);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var turn = (await response.Content.ReadFromJsonAsync<Execution>())!;
        for (var i = 0; wait && i < 200 && turn.Status is "queued" or "running"; i++)
        {
            await Task.Delay(25);
            turn = (await client.GetFromJsonAsync<Execution>(Url + "/turns/" + turn.Id))!;
        }
        return turn;
    }

    private static Snapshot Published(Execution turn)
    {
        Assert.Equal("completed", turn.Status);
        return Assert.IsType<Snapshot>(turn.Result!.Published);
    }

    [Fact]
    public async Task SorcerySandbox_simulated_handoff_reuses_pinned_expertise_without_transcripts()
    {
        using var host = new AtlasFactory();
        using var client = host.CreateClient();
        var store = host.Services.GetRequiredService<SpecialistLibrary>();
        int calls = 0;
        host.Engine.ResearchHandler = (input, _) =>
        {
            calls++;
            Assert.Null(input.Knowledge);
            return Task.FromResult(new ResearchOutput($"Simulated {input.Title} evidence {calls}",
                [new("Simulation fixture", "https://example.org/fixture", "Synthetic only")],
                [new($"Simulated advice {calls}: validate chunk halos.", [0], "low")], []));
        };
        var general = await Send(client, new("Research matter simulation.", "a"));
        var granular = await Send(client, new("Research granular matter.", "b", SessionId: general.SessionId));
        var cells = await Send(client, new("Research cellular automata.", "c", SessionId: general.SessionId));
        var deeper = await Send(client, new("Investigate GPU kernels more deeply.", "d", SessionId: general.SessionId));
        Assert.Equal(Published(general).Id, Published(granular).Revision.Parent);
        Assert.Equal(Published(granular).Id, Published(cells).Revision.Parent);
        Assert.Equal(Published(cells).Id, Published(deeper).Revision.Previous);
        Assert.Equal(3, store.Heads().Length);
        Assert.Equal(4, calls);

        const string task = "Implement a chunked three-dimensional granular solver using cellular automata";
        var ordinary = new { Task = task };
        var specialist = store.Context(new(task, Characters: 2000));
        Assert.DoesNotContain("chunk halos", JsonSerializer.Serialize(ordinary));
        Assert.Contains("chunk halos", specialist.Evidence);
        Assert.Contains(Published(deeper).Id, specialist.SnapshotIds);
        Assert.InRange(specialist.Evidence.Length, 1, 2000);

        var before = JsonSerializer.Serialize(store.Inspect(Published(cells).Id).Snapshot);
        var report = new TurnRequest("Simulated benchmark: 7 ms at 64³", "e", "remember",
            Pins: [Published(deeper).Id], Provenance: "SorcerySandbox mock solver r1", Limitations: "Synthetic only");
        var benchmark = Published(await Send(client, report));
        Assert.Equal(3, benchmark.Revision.Version);
        Assert.Equal(benchmark.Id, Published(await Send(client, report)).Id);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(Url + "/turns", report with { Text = "different" })).StatusCode);
        await Send(client, new("Parent changed", "f", "remember", Pins: [Published(granular).Id]));
        var old = store.Context(new(task, [Published(cells).Id]));
        Assert.DoesNotContain("Parent changed", old.Evidence);
        Assert.DoesNotContain("7 ms", old.Evidence);
        Assert.Contains(Published(granular).Id, old.EvidenceSnapshotIds);
        Assert.Contains(Assert.Single(Published(granular).Revision.ArtifactIds), old.ArtifactIds);
        Assert.Equal(before, JsonSerializer.Serialize(store.Inspect(Published(cells).Id).Snapshot));
        Assert.Equal(4, calls);
    }

    [Fact]
    public async Task Independent_sessions_do_not_promote_questions_and_history_survives_restart()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        string id, session, run;
        using (var host = new IntegrationTestHost(directory))
        using (var client = host.CreateClient())
        {
            var library = host.Services.GetRequiredService<SpecialistLibrary>();
            var engine = (RecordingEngine)host.Services.GetRequiredService<IResearchEngine>();
            var first = await Send(client, new("Explain cellular automata.", "0"));
            Assert.Empty(library.Heads());
            Assert.Null(first.Result!.Published);
            var snap = Published(await Send(client, new("A known limitation", "1", "remember", Specialist: "Automata")));
            id = snap.Id;
            var turns = await Task.WhenAll(new[] { "Private A", "Private B" }.Select(t => Send(client, new(t, t, Pins: [id]))));
            Assert.NotEqual(turns[0].SessionId, turns[1].SessionId);
            session = turns[0].SessionId;
            var follow = await Send(client, new("What did we learn?", "follow", SessionId: session));
            Assert.False(engine.LastChat!.AllowWebSearch);
            Assert.Equal("Private A", engine.LastChat.History.First().Content);
            Assert.DoesNotContain("Private B", JsonSerializer.Serialize(engine.LastChat));
            Assert.Null(follow.Result!.Published);
            Assert.DoesNotContain("Private A", JsonSerializer.Serialize(library.Export()));
            Assert.Equal(id, Assert.Single(library.Heads()).Current);
            run = follow.Id;
        }
        using (var host = new IntegrationTestHost(directory))
        using (var client = host.CreateClient())
        {
            var library = host.Services.GetRequiredService<SpecialistLibrary>();
            Assert.Equal("A known limitation", library.Inspect(id).Snapshot.Revision.Added.Text);
            Assert.Equal(run, library.Session(session).Last().Id);
            var root = Path.Combine(directory, "provider", "specialists-v1");
            var file = Path.Combine(root, "snapshots", id + ".json");
            var data = await File.ReadAllTextAsync(file);
            await File.WriteAllTextAsync(file, "{}");
            Assert.Throws<InvalidDataException>(() => library.Inspect(id));
            await File.WriteAllTextAsync(file, data);
            var checkpoint = Path.Combine(root, "runs", run + ".json");
            var json = JsonNode.Parse(await File.ReadAllTextAsync(checkpoint))!;
            json["status"] = "running";
            json["answer"] = null;
            await File.WriteAllTextAsync(checkpoint, json.ToJsonString());
        }
        using (var host = new IntegrationTestHost(directory))
        using (var client = host.CreateClient())
        {
            var retry = await Send(client, new("What did we learn?", "follow", SessionId: session));
            Assert.Equal("interrupted", retry.Status);
            Assert.Null(((RecordingEngine)host.Services.GetRequiredService<IResearchEngine>()).LastChat);
        }
    }

    [Fact]
    public async Task Concurrent_reports_form_one_chain_preserving_conflicts_and_limits()
    {
        using var host = new AtlasFactory();
        using var client = host.CreateClient();
        var library = host.Services.GetRequiredService<SpecialistLibrary>();
        var reports = await Task.WhenAll(Enumerable.Range(1, 12).Select(i => Send(client,
            new($"Conflicting measurement {i} ms " + new string('x', 1500), $"key{i}", "remember",
                Specialist: "Solver", Provenance: $"fixture {i}", Limitations: "Not live"))));
        var head = Assert.Single(library.Heads());
        Assert.Equal(12, head.Version);
        var chain = library.Inspect(head.Current).History;
        Assert.Equal(12, chain.Length);
        Assert.All(reports, r => Assert.Contains(Published(r).Id, chain));
        Assert.Equal(12, chain.Select(id => library.Inspect(id).Snapshot.Revision.Added.Provenance).Distinct().Count());
        var package = library.Context(new("Solver", Characters: 512));
        Assert.True(package.Truncated);
        Assert.True(package.Evidence.Length <= 512);
        foreach (var request in new TurnRequest[] {
            new("Recursive", "a", "learn", Depth: 1), new("Too long", "b", "learn", Seconds: 301),
            new("secret " + GrantTokens.Create(), "c", "remember"), new("Research.", "d", Pins: [.. Enumerable.Repeat(head.Current, 5)]) })
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(Url + "/turns", request)).StatusCode);
        Assert.Single(library.Heads());
    }

    [Fact]
    public async Task Identical_paid_requests_share_one_invocation_and_cancel_without_publication()
    {
        using var host = new AtlasFactory();
        using var client = host.CreateClient();
        int calls = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Engine.ResearchHandler = async (_, ct) =>
        {
            Interlocked.Increment(ref calls);
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException();
        };
        var request = new TurnRequest("Research sparse chunks", "stable");
        var runs = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Send(client, request, false)));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var id = Assert.Single(runs.Select(r => r.Id).Distinct());
        (await client.PostAsJsonAsync($"{Url}/turns/{id}/cancel", new { })).EnsureSuccessStatusCode();
        Assert.Equal("cancelled", (await Send(client, request)).Status);
        Assert.Equal(1, calls);
        Assert.Empty(host.Services.GetRequiredService<SpecialistLibrary>().Heads());
    }

    [Fact]
    public async Task Explicit_import_copies_original_ids_without_fabricating_chats_or_changing_export()
    {
        using var host = new AtlasFactory();
        using var client = host.CreateClient();
        var root = await host.SetupAsync(client);
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        var source = new Source { NodeId = root, Title = "Old article", Url = "https://example.org" };
        var finding = new Finding { NodeId = root, Text = "Old observation", SourceIds = [source.Id] };
        db.AddRange(source, finding);
        await db.SaveChangesAsync();
        var imported = (await (await client.PostAsJsonAsync(Url + "/import/" + root, new { })).Content.ReadFromJsonAsync<Snapshot>())!;
        var library = scope.ServiceProvider.GetRequiredService<SpecialistLibrary>();
        (await client.PostAsJsonAsync(Url + "/import/" + root, new { })).EnsureSuccessStatusCode();
        Assert.Equal(1, Assert.Single(library.Heads()).Version);
        Assert.Equal(source.Id, Assert.Single(imported.Revision.Added.Sources).OriginalId);
        Assert.Equal(finding.Id, Assert.Single(imported.Revision.Added.Findings).OriginalId);
        Assert.Equal("[]", await client.GetStringAsync(Url + "/activity"));
        var backup = await client.GetStringAsync("/api/export");
        Assert.Contains(finding.Id, backup);
        Assert.DoesNotContain(imported.Id, backup);
        Assert.Equal("Old observation", (await db.Findings.AsNoTracking().SingleAsync()).Text);
    }

    [Fact]
    public async Task Ambiguous_intent_and_historical_questions_are_read_only_even_when_research_is_mentioned()
    {
        using var host = new AtlasFactory();
        using var client = host.CreateClient();
        var library = host.Services.GetRequiredService<SpecialistLibrary>();
        var original = Published(await Send(client, new("Simulated rejection of sweep-and-prune", "first", "remember", Specialist: "Broad phase")));
        await Send(client, new("More recent unrelated evidence", "second", "remember", Pins: [original.Id]));
        foreach (var text in new[] { "Research suggests fewer allocations.", "Remember the result?", "Explain clustering.", "Research this if warranted." })
            Assert.Equal("ask", (await Send(client, new(text, text))).Plan.Mode);
        Assert.Equal("ask", (await Send(client, new("Investigate sparse chunks", "pin", Pins: [original.Id]))).Plan.Mode);
        Assert.Contains("sweep-and-prune", library.Context(new("sweep-and-prune")).Evidence);
        var other = Published(await Send(client, new("Grid collision fixture", "third", "remember", Specialist: "Grid")));
        var package = library.Context(new("Compare", [other.Id, original.Id]));
        Assert.Contains("Grid collision fixture", package.Evidence);
        Assert.Contains("sweep-and-prune", package.Evidence);
        Assert.DoesNotContain("More recent unrelated evidence", package.Evidence);
        Assert.Equal(2, library.Heads().Length);
    }

    [Fact]
    public async Task Removing_control_during_research_prevents_publication_and_other_grants_cannot_cancel()
    {
        using var host = new IntegrationTestHost();
        using var owner = host.CreateClient();
        var (_, root) = await host.SetupAsync(owner);
        var grant = await host.GrantAsync(owner, root, "controlAtlas");
        var second = await host.GrantAsync(owner, root, "controlAtlas");
        using var agent = IntegrationTestHost.Agent(grant.Url, grant.Token);
        using var other = IntegrationTestHost.Agent(second.Url, second.Token);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var engine = (RecordingEngine)host.Services.GetRequiredService<IResearchEngine>();
        engine.ResearchHandler = async (input, ct) =>
        {
            started.TrySetResult();
            await finish.Task.WaitAsync(ct);
            return new("Simulated", [], [new("fixture", [], "low")], []);
        };
        var receipt = await agent.PostAsJsonAsync(Agent + "learn", new { turn = new TurnRequest("Foams", "once") });
        receipt.EnsureSuccessStatusCode();
        var turn = (await receipt.Content.ReadFromJsonAsync<Execution>())!;
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsJsonAsync(Agent + "cancel", new { turn.Id })).StatusCode);
        (await owner.PatchAsJsonAsync("/api/integrations/grants/" + grant.Id, new { capabilities = new[] { "readSpecialists" } })).EnsureSuccessStatusCode();
        finish.TrySetResult();
        var library = host.Services.GetRequiredService<SpecialistLibrary>();
        for (int i = 0; i < 200 && library.Status(turn.Id).Status == "running"; i++) await Task.Delay(25);
        Assert.Equal("failed", library.Status(turn.Id).Status);
        Assert.Empty(library.Heads());
    }

    [Fact]
    public async Task Live_contract_rejects_unsupported_outputs_and_sensitive_content_before_persistence()
    {
        using var host = new AtlasFactory();
        using var client = host.CreateClient();
        host.Engine.InfoHandler = () => new("openai", "Fixture", true, "Offline", "test");
        var token = GrantTokens.Create();
        host.Engine.ResearchHandler = (_, _) => Task.FromResult(new ResearchOutput("Unsourced", [], [new("Guess", [], "low")], []));
        Assert.Equal("failed", (await Send(client, new("Research algorithms", "bad"))).Status);
        host.Engine.ResearchHandler = (_, _) => Task.FromResult(new ResearchOutput("Sensitive",
            [new("Source", "https://example.org", token)], [new("Claim", [0], "low")], []));
        var failed = await Send(client, new("Research algorithms", "secret"));
        Assert.Equal("failed", failed.Status);
        Assert.DoesNotContain(token, await client.GetStringAsync(Url + "/sessions/" + failed.SessionId));
        Assert.Empty(host.Services.GetRequiredService<SpecialistLibrary>().Heads());
        host.Engine.ResearchHandler = (_, _) => Task.FromResult(new ResearchOutput("Sourced fixture",
            [new("Observed source", "https://example.org", "fixture")], [new("Claim", [0], "high"), new("Guess", [], "low")], [], new(100, 50, 1)));
        var done = await Send(client, new("Research algorithms", "good"));
        Assert.Equal("Claim", Assert.Single(Published(done).Revision.Added.Findings).Text);
        Assert.Equal(100, done.Result!.Usage!.InputTokens);
    }

    [Fact]
    public async Task Preview_and_chat_share_one_history_and_recover_published_work_after_a_missing_checkpoint()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        var request = new TurnRequest("Investigate chunk sizes", "same", "learn", Specialist: "Sparse grids");
        string id;
        using (var host = new IntegrationTestHost(directory))
        using (var client = host.CreateClient())
        {
            var old = await client.PostAsJsonAsync("/api/specialists/remember", new ContributionRequest(
                "original", "Sparse grids", "Controlled original v1 note", Provenance: "legacy fixture", Instructions: "Measure stalls separately."));
            var first = (await old.Content.ReadFromJsonAsync<Publication>())!;
            var library = host.Services.GetRequiredService<SpecialistLibrary>();
            var evidence = library.Context(new("Sparse grids")).Evidence;
            Assert.Contains("original v1 note", evidence);
            Assert.Contains("Measure stalls separately.", evidence);
            var completed = await Send(client, request);
            var next = Published(completed);
            id = next.Id;
            Assert.Equal(first.SnapshotId, next.Revision.Previous);
            var preview = await client.GetFromJsonAsync<SnapshotView>("/api/specialists/snapshot/" + next.Id);
            Assert.Equal(first.SpecialistId, preview!.Snapshot.SpecialistId);
            Assert.Equal(2, preview.Snapshot.Revision);

            var file = Path.Combine(directory, "provider", "specialists-v1", "runs", completed.Id + ".json");
            var run = JsonNode.Parse(await File.ReadAllTextAsync(file))!;
            run["status"] = "running";
            run["answer"] = null;
            run["publication"] = null;
            await File.WriteAllTextAsync(file, run.ToJsonString());
        }
        using (var host = new IntegrationTestHost(directory))
        using (var client = host.CreateClient())
        {
            ((RecordingEngine)host.Services.GetRequiredService<IResearchEngine>()).ResearchHandler =
                (_, _) => throw new InvalidOperationException("No automatic replay");
            Assert.Equal(id, Published(await Send(client, request)).Id);
            Assert.Equal(2, host.Services.GetRequiredService<SpecialistLibrary>().Inspect(id).History.Length);
        }
    }

    [Fact]
    public async Task Actual_compact_stdio_tools_and_library_read_grant_are_isolated_from_legacy_scope()
    {
        using var host = new IntegrationTestHost();
        using var owner = host.CreateClient();
        var (_, root) = await host.SetupAsync(owner);
        var legacy = await host.GrantAsync(owner, root, "read");
        using var scoped = IntegrationTestHost.Agent(legacy.Url, legacy.Token);
        Assert.Equal(HttpStatusCode.Forbidden, (await scoped.PostAsJsonAsync(Agent + "inspect", new { })).StatusCode);
        var reader = await host.GrantAsync(owner, root, "readSpecialists");
        using var read = IntegrationTestHost.Agent(reader.Url, reader.Token);
        foreach (string action in new[] { "learn", "remember", "status", "cancel" })
            Assert.Equal(HttpStatusCode.Forbidden, (await read.PostAsJsonAsync(Agent + action, new { turn = new TurnRequest("try", "x") })).StatusCode);
        var grant = await host.GrantAsync(owner, root, "controlAtlas");
        var (command, arguments) = LocalAppHost.McpCommand();
        var transport = new StdioClientTransport(new()
        {
            Name = "Specialist tools", Command = command, Arguments = arguments,
            EnvironmentVariables = new Dictionary<string, string?> { ["ATLAS_AGENT_URL"] = grant.Url,
                ["ATLAS_AGENT_TOKEN"] = grant.Token, ["ATLAS_SPECIALISTS_ONLY"] = "1",
                ["DOTNET_ROOT"] = Environment.GetEnvironmentVariable("DOTNET_ROOT") }
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var mcp = await McpClient.CreateAsync(transport, cancellationToken: timeout.Token);
        var names = (await mcp.ListToolsAsync(cancellationToken: timeout.Token)).Select(t => t.Name).Order().ToArray();
        Assert.Equal(["atlas_consult","atlas_context","atlas_execution","atlas_inspect","atlas_learn","atlas_remember"], names);
        async Task<JsonElement> Call(string tool, object input)
        {
            var args = JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(input));
            var response = await mcp.CallToolAsync(tool, args, cancellationToken: timeout.Token);
            var result = string.Join("", response.Content.OfType<TextContentBlock>().Select(t => t.Text));
            Assert.True(response.IsError != true, result);
            return JsonSerializer.Deserialize<JsonElement>(result);
        }
        var data = new { text = "Simulated solver 12 ms", provenance = "mock bench", specialist = "Granular solver", idempotencyKey = "one" };
        var receipt = await Call("atlas_remember", data);
        Assert.Equal(receipt.GetProperty("id").GetString(), (await Call("atlas_remember", data)).GetProperty("id").GetString());
        var context = await Call("atlas_context", new { task = "implement granular solver" });
        Assert.Contains("12 ms", context.GetProperty("evidence").GetString());
        var artifactId = context.GetProperty("artifactIds")[0];
        Assert.NotEqual(context.GetProperty("snapshotIds")[0].GetString(), artifactId.GetString());
        var record = await Call("atlas_inspect", new { id = artifactId });
        Assert.Equal(data.text, record.GetProperty("artifact").GetProperty("item").GetProperty("text").GetString());
        Assert.Equal(data.provenance, record.GetProperty("artifact").GetProperty("item").GetProperty("provenance").GetString());
        Assert.Contains("mock bench", (await Call("atlas_consult", new { question = "solver" })).GetProperty("answer").GetString());
        Assert.Contains("12 ms", await (await read.PostAsJsonAsync(Agent + "inspect", new { id = context.GetProperty("snapshotIds")[0] })).Content.ReadAsStringAsync());
        var run = await Call("atlas_learn", new { task = "Granular solver", idempotencyKey = "two" });
        var status = await Call("atlas_execution", new { id = run.GetProperty("id") });
        Assert.Equal(run.GetProperty("id").GetString(), status.GetProperty("id").GetString());
        Assert.DoesNotContain(grant.Token, JsonSerializer.Serialize(host.Services.GetRequiredService<SpecialistLibrary>().Export()));
    }
}
