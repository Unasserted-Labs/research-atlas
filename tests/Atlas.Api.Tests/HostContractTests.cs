using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Atlas.Api.Continuity;

namespace Atlas.Api.Tests;

// The synthetic adapter below has no Codex fields. Exercise the real grant, hook and MCP endpoints.
public sealed partial class ProjectContinuityTests
{
    private const string Route = "/agent/v1/project/";

    private static async Task ConfigureHost(HttpClient owner, ProjectSetup setup, object options)
    {
        using var response = await owner.PostAsJsonAsync($"/api/projects/{setup.Project.Id}/options", options);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
    }

    private static async Task<HostReply> Report(HttpClient client, HostEvent evt)
    {
        using var response = await client.PostAsJsonAsync(Route + "host", evt);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<HostReply>())!;
    }

    [Fact]
    public async Task Synthetic_client_requires_an_active_open_and_fresh_edit_and_a_writable_binding()
    {
        using var host = new AtlasFactory(Data);
        using var owner = host.CreateClient();
        var setup = await Bind(owner, "fixture");
        using var client = Adapter(setup);
        using var other = Adapter(await Bind(owner, "other"));
        HostEvent Event(string kind, string turn = "t", string id = "e") =>
            new("fixture", kind, setup.Project.Root, "s", turn, id, Paths: ["Solver.cs"]);

        var first = await Report(client, Event("start"));
        Assert.True(first.Open);
        Assert.False(first.Writable);
        Assert.Equal(HttpStatusCode.Unauthorized, (await other.PostAsJsonAsync(Route + "host", Event("start"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(Route + "host", Event("unknown"))).StatusCode);
        await ConfigureHost(owner, setup, new { writable = true, autoContinue = true });
        var handle = (await Report(client, Event("prompt"))).Handle;
        Assert.NotNull(handle);
        Assert.NotEqual(first.Handle, handle);
        Assert.False((await client.PostAsJsonAsync(Route + "context", new { first.Handle })).IsSuccessStatusCode);
        Assert.False((await other.PostAsJsonAsync(Route + "context", new { handle })).IsSuccessStatusCode);
        await Report(client, Event("edit"));
        Assert.False((await Report(client, Event("stop"))).Continue);
        (await client.PostAsJsonAsync(Route + "context", new { handle })).EnsureSuccessStatusCode();

        // Retried acknowledgements never clear later edits.
        var receipt = new { handle, expectedHead = "empty", retryKey = "seen", noChange = true };
        await Report(client, Event("prompt", "two"));
        await Report(client, Event("edit", "two"));
        (await client.PostAsJsonAsync(Route + "contribute", receipt)).EnsureSuccessStatusCode();
        await Report(client, Event("edit", "two")); // duplicate event
        Assert.False((await Report(client, Event("stop", "two"))).Continue);
        await Report(client, Event("prompt", "three"));
        await Report(client, Event("edit", "three"));
        (await client.PostAsJsonAsync(Route + "contribute", receipt)).EnsureSuccessStatusCode();
        Assert.True((await Report(client, Event("stop", "three"))).Continue);
        Assert.False((await Report(client, Event("stop", "three", "new-id"))).Continue);

        await Report(client, Event("prompt", "four"));
        await Report(client, Event("edit", "four"));
        await Report(client, Event("interrupt", "four"));
        Assert.False((await Report(client, Event("stop", "four"))).Continue);
        await Report(client, Event("prompt", "five"));
        await Report(client, Event("edit", "five"));
        Assert.False((await Report(client, Event("stop", "five") with { IsContinuation = true })).Continue);
        await Report(client, Event("prompt", "six"));
        await Report(client, Event("edit", "six"));
        Assert.False((await Report(client, Event("stop", "six") with { Replay = true })).Continue);
    }

    [Fact]
    public async Task Diagnostics_separate_session_hints_from_tool_fetches_and_writes()
    {
        using var factory = new AtlasFactory(Data);
        using var owner = factory.CreateClient();
        var setup = await Bind(owner, "diagnostics");
        await ConfigureHost(owner, setup, new { writable = true, autoContinue = true });
        using var agent = Adapter(setup);
        async Task<HookHealth> Health()
        {
            using var response = await owner.PostAsJsonAsync($"/api/projects/{setup.Project.Id}/open", new { });
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("health")
                .Deserialize<HookHealth>(JsonSerializerOptions.Web)!;
        }
        var prompt = new HostEvent("fixture", "prompt", setup.Project.Root, "s", "t", "e");
        var handle = (await Report(agent, prompt)).Handle;
        var hinted = await Health();
        Assert.NotNull(hinted.LastHint);
        Assert.Null(hinted.LastOpen);
        Assert.Null(hinted.LastCheckpoint);
        (await agent.PostAsJsonAsync(Route + "context", new { handle })).EnsureSuccessStatusCode();
        Assert.NotNull((await Health()).LastOpen);

        await Report(agent, prompt with { Kind = "edit", Paths = ["Solver.cs"] });
        Assert.Equal(1, (await Health()).Pending);
        var noChange = new CheckpointRequest("empty", "seen", NoChange: true, Handle: handle);
        (await agent.PostAsJsonAsync(Route + "contribute", noChange)).EnsureSuccessStatusCode();
        var reviewed = await Health();
        Assert.Equal(0, reviewed.Pending);
        Assert.Null(reviewed.LastCheckpoint);

        var write = new CheckpointRequest("empty", "record", Handle: handle, Changes: [
            new("Fluids", "measurement", "Updated transfer stays within budget.", Basis: "Measured at 6 ms.")]);
        (await agent.PostAsJsonAsync(Route + "contribute", write)).EnsureSuccessStatusCode();
        Assert.NotNull((await Health()).LastCheckpoint);
    }

    [Fact]
    public async Task Desktop_fixtures_resume_after_compaction_and_stop_once_across_restart()
    {
        using var fixtures = typeof(ProjectContinuityTests).Assembly.GetManifestResourceStream("CodexDesktopEvents.json")!;
        var events = (await JsonNode.ParseAsync(fixtures))!.AsArray();
        ProjectSetup setup;
        string handle;
        MemoryStream Fixture(int index) => new(JsonSerializer.SerializeToUtf8Bytes(events[index]));
        using (var host = new AtlasFactory(Data))
        using (var owner = host.CreateClient())
        {
            setup = await Bind(owner, "solver");
            foreach (var item in events) item!["cwd"] = setup.Project.Root;
            await ConfigureHost(owner, setup, new { writable = true, autoContinue = true });
            using var client = Adapter(setup);
            using var adapter = new CodexAdapter(setup.AgentUrl, setup.Token);
            var start = await adapter.HandleAsync(Fixture(0), default);
            using var startup = JsonDocument.Parse(start);
            var context = startup.RootElement.GetProperty("hookSpecificOutput")
                .GetProperty("additionalContext").GetString()!;
            handle = Regex.Match(context, "ATLAS handle \"([a-f0-9]{32})\"").Groups[1].Value;
            Assert.NotEmpty(handle);
            Assert.Contains("atlas_context", start);
            (await client.PostAsJsonAsync(Route + "context", new { handle })).EnsureSuccessStatusCode();
            await adapter.HandleAsync(Fixture(1), default);
            await adapter.HandleAsync(Fixture(2), default);
            Assert.Contains(handle, await adapter.HandleAsync(Fixture(3), default));
            var result = await adapter.HandleAsync(Fixture(4), default);
            using var stop = JsonDocument.Parse(result);
            Assert.Equal("block", stop.RootElement.GetProperty("decision").GetString());
            var reason = stop.RootElement.GetProperty("reason").GetString();
            Assert.Contains("atlas_contribute", reason);
            Assert.Contains(handle, reason);
            Assert.DoesNotContain("Fixed overlapping", result);
            foreach (var file in Directory.EnumerateFiles(Data, "*.json", SearchOption.AllDirectories))
            {
                var json = File.ReadAllText(file);
                Assert.DoesNotContain("Fixed overlapping cells.", json);
                Assert.DoesNotContain("Check the conservation test.", json);
                Assert.DoesNotContain("Solver.cs", json);
                Assert.DoesNotContain("thread-one", json);
            }
        }
        using (var host = new AtlasFactory(Data))
        using (var owner = host.CreateClient())
        {
            var url = (await owner.GetFromJsonAsync<JsonElement>("/api/projects")).GetProperty("agentUrl").GetString()!;
            using var adapter = new CodexAdapter(url, setup.Token);
            Assert.Equal("{}", await adapter.HandleAsync(Fixture(4), default));
            Assert.Equal("{}", await adapter.HandleAsync(Fixture(5), default));
            Assert.Contains(handle, await adapter.HandleAsync(Fixture(3), default));
        }
    }

    [Fact]
    public async Task Retry_spool_only_replays_metadata_under_the_original_grant()
    {
        var directory = Path.Combine(Data, "pending");
        var token = ProjectRegistry.Prefix + new string('a', 43);
        const string url = "http://127.0.0.1:5189";
        MemoryStream Prompt() => new(JsonSerializer.SerializeToUtf8Bytes(new
        {
            hook_event_name = "UserPromptSubmit", cwd = "/private", session_id = "evidence", turn_id = "turnId",
            prompt = "password=neverwrite"
        }));
        using (var offline = new CodexAdapter(url, token, new StubHost(false), directory))
            Assert.Equal("{}", await offline.HandleAsync(Prompt(), default));
        var file = Assert.Single(Directory.GetFiles(directory, "*.json", SearchOption.AllDirectories));
        var text = File.ReadAllText(file);
        foreach (var secret in new[] { "private", "neverwrite", "evidence", token }) Assert.DoesNotContain(secret, text);
        var handler = new StubHost(true);
        using (var other = new CodexAdapter(url, ProjectRegistry.Prefix + new string('b', 43), handler, directory))
            await other.HandleAsync(Prompt(), default);
        Assert.Single(handler.Seen);
        Assert.True(File.Exists(file));
        using var online = new CodexAdapter(url, token, handler, directory);
        await online.HandleAsync(Prompt(), default);
        Assert.Equal(3, handler.Seen.Count);
        Assert.True(handler.Seen.Last().Replay);
        Assert.Null(handler.Seen.Last().Paths);
        Assert.False(File.Exists(file));
    }

    private sealed class StubHost(bool online) : HttpMessageHandler
    {
        public List<HostEvent> Seen { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!online) throw new HttpRequestException("Service stopped");
            Seen.Add((await request.Content!.ReadFromJsonAsync<HostEvent>(cancellationToken))!);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new HostReply()) };
        }
    }
}
