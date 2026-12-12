using System.Net;
using System.Net.Http.Json;
using Atlas.Api.Specialists;
using Atlas.Api.Hosting;
using Atlas.Api.Research;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Atlas.Api.Tests;

public sealed class SpecialistIntegrationTests
{
    private static async Task<T> Good<T>(HttpResponseMessage response)
    {
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }

    [Fact]
    public async Task Ordinary_chats_and_native_handoffs_pin_context_while_authorized_learning_creates_history()
    {
        using var host = new AtlasFactory(); using var owner = host.CreateClient();
        var cold = await Good<SpecialistContext>(await owner.PostAsJsonAsync("/api/specialists/context", new ContextRequest("chunked granular simulation")));
        Assert.Empty(cold.SnapshotIds);
        var original = await Good<Publication>(await owner.PostAsJsonAsync("/api/specialists/remember",
            new ContributionRequest("fixture", "Granular simulation", "CONTROLLED_FIXTURE: conserve mass across chunk boundaries", "procedure", "Simulated test input")));
        var package = await Good<SpecialistContext>(await owner.PostAsJsonAsync("/api/specialists/context", new ContextRequest("chunked granular simulation")));
        Assert.Contains("CONTROLLED_FIXTURE", package.Brief);
        Assert.DoesNotContain("CONTROLLED_FIXTURE", cold.Brief);
        Assert.Equal(original.SnapshotId, Assert.Single(package.SnapshotIds));
        Assert.Single(package.ArtifactIds);
        var call = new SpecialistRunRequest("ordinary", "chunked granular simulation", SnapshotIds: [original.SnapshotId]);
        var first = await Good<SpecialistRun>(await owner.PostAsJsonAsync("/api/specialists/run", call));
        Assert.Equal("completed", first.Status);
        Assert.Contains("CONTROLLED_FIXTURE", host.Engine.LastChat!.Context);
        Assert.False(host.Engine.LastChat.AllowWebSearch);
        Assert.Null(first.Publication);
        var second = await Good<SpecialistRun>(await owner.PostAsJsonAsync("/api/specialists/run", call with { IdempotencyKey = "independent" }));
        Assert.NotEqual(first.SessionId, second.SessionId);
        Assert.Empty(host.Engine.LastChat!.History);
        var calls = 0;
        host.Engine.ResearchHandler = (input, _) =>
        {
            calls++;
            Assert.Contains("CONTROLLED_FIXTURE", input.Context);
            return Task.FromResult(new ResearchOutput("Simulated research only", [], [new("Simulated conflicting result", [], "low")], []));
        };
        var learning = new SpecialistRunRequest("learn", "investigate granular simulation", "learn", SpecialistName: "Granular simulation");
        var learned = await Good<SpecialistRun>(await owner.PostAsJsonAsync("/api/specialists/run", learning));
        Assert.Equal("completed", learned.Status); Assert.NotNull(learned.Publication);
        var retry = await Good<SpecialistRun>(await owner.PostAsJsonAsync("/api/specialists/run", learning));
        Assert.Equal(learned.Publication, retry.Publication); Assert.Equal(1, calls);
        Assert.Equal(2, learned.Publication!.Revision);
        var followup = await Good<SpecialistRun>(await owner.PostAsJsonAsync("/api/specialists/run",
            new SpecialistRunRequest("followup", "What did we know then?", SessionId: first.SessionId)));
        Assert.Equal(original.SnapshotId, Assert.Single(followup.SnapshotIds));
        Assert.DoesNotContain("Simulated conflicting result", host.Engine.LastChat!.Context);
        Assert.Equal(2, host.Engine.LastChat.History.Count);
        var fresh = await Good<SpecialistContext>(await owner.PostAsJsonAsync("/api/specialists/context", new ContextRequest("granular simulation")));
        Assert.Contains("simulated-fixture", fresh.Brief);
        Assert.Contains("Simulated conflicting result", fresh.Brief);
        Assert.Equal(2, Assert.Single((await owner.GetFromJsonAsync<SpecialistHead[]>("/api/specialists/"))!).Revision);
    }

    [Fact]
    public async Task Full_control_mcp_roundtrip_preserves_legacy_data_and_scoped_grants_are_denied()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient();
        var (_, root) = await host.SetupAsync(owner);
        await AtlasFactory.CreateAsync(owner, root, "LEGACY_TOPIC_PRESERVED");
        var read = await host.GrantAsync(owner, root, "read");
        var full = await host.GrantAsync(owner, root, "controlAtlas");
        using var scoped = IntegrationTestHost.Agent(read.Url, read.Token);
        Assert.Equal(HttpStatusCode.Forbidden, (await scoped.PostAsJsonAsync("/agent/v1/specialists/context", new ContextRequest("granular simulation"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await scoped.PostAsJsonAsync("/agent/v1/specialists/remember",
            new ContributionRequest("denied", "Granular simulation", "Forbidden", Provenance: "fixture"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await scoped.PostAsJsonAsync("/agent/v1/specialists/learn",
            new SpecialistRunRequest("denied", "investigate", "learn", SpecialistName: "Granular simulation"))).StatusCode);
        var (command, arguments) = LocalAppHost.McpCommand();
        var transport = new StdioClientTransport(new()
        {
            Name = "Atlas specialist protocol test", Command = command, Arguments = arguments,
            EnvironmentVariables = new Dictionary<string, string?> { ["ATLAS_AGENT_URL"] = full.Url, ["ATLAS_AGENT_TOKEN"] = full.Token,
                ["DOTNET_ROOT"] = Environment.GetEnvironmentVariable("DOTNET_ROOT"), ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1" }
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var client = await McpClient.CreateAsync(transport, cancellationToken: timeout.Token);
        var remember = await client.CallToolAsync("atlas_remember", new Dictionary<string, object?>
        {
            ["name"] = "Granular simulation", ["text"] = "MCP_FIXTURE: chunk border conservation failed",
            ["provenance"] = "Simulated benchmark, test harness", ["kind"] = "rejectedApproach", ["idempotencyKey"] = "fixture"
        }, cancellationToken: timeout.Token);
        Assert.NotEqual(true, remember.IsError);
        var context = await client.CallToolAsync("atlas_context", new Dictionary<string, object?> { ["task"] = "granular simulation" }, cancellationToken: timeout.Token);
        Assert.NotEqual(true, context.IsError);
        Assert.Contains("MCP_FIXTURE", string.Join("\n", context.Content.OfType<TextContentBlock>().Select(t => t.Text)));
        var list = await client.CallToolAsync("atlas_specialists", new Dictionary<string, object?>(), cancellationToken: timeout.Token);
        Assert.NotEqual(true, list.IsError);
        Assert.Contains("Granular simulation", string.Join("\n", list.Content.OfType<TextContentBlock>().Select(t => t.Text)));
        Assert.Equal(1, Assert.Single((await owner.GetFromJsonAsync<SpecialistHead[]>("/api/specialists/"))!).Revision);
        Assert.Contains("LEGACY_TOPIC_PRESERVED", await scoped.GetStringAsync("/agent/v1/research"));
    }

    [Fact]
    public async Task Cancelled_execution_is_not_replayed()
    {
        using var host = new AtlasFactory(); using var owner = host.CreateClient();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        host.Engine.ChatHandler = async (_, ct) =>
        {
            Interlocked.Increment(ref calls); entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return new ChatOutput("not reached", []);
        };
        var request = new SpecialistRunRequest("cancel-me", "question");
        var running = owner.PostAsJsonAsync("/api/specialists/run", request);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        (await owner.PostAsJsonAsync("/api/specialists/cancel", new RunKey("cancel-me"))).EnsureSuccessStatusCode();
        var result = await Good<SpecialistRun>(await running.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal("interrupted", result.Status);
        var retry = await Good<SpecialistRun>(await owner.PostAsJsonAsync("/api/specialists/run", request));
        Assert.Equal("interrupted", retry.Status); Assert.Equal(1, calls);
    }
}
