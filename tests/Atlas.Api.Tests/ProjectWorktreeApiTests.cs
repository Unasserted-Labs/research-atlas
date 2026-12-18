using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Atlas.Api.Continuity;

namespace Atlas.Api.Tests;

public sealed partial class ProjectWorktreeTests
{
    private static HttpClient Agent(ProjectSetup setup)
    {
        var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri(setup.AgentUrl) };
        client.DefaultRequestHeaders.Authorization = new("Bearer", setup.Token);
        return client;
    }

    private static async Task<T> Post<T>(HttpClient client, string path, object request)
    {
        using var response = await client.PostAsJsonAsync(path, request);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }

    [Fact]
    public async Task Evidence_availability_and_source_revision_are_checked_against_the_current_checkout()
    {
        var first = Commit();
        using var host = new AtlasFactory();
        using var owner = host.CreateClient();
        const string api = "/agent/v1/project/";
        var setup = await Post<ProjectSetup>(owner, "/api/projects", new { name = "Solver", root = Source, writable = true });
        using var agent = Agent(setup);

        var tests = Directory.CreateDirectory(Path.Join(Source, "tests"));
        File.WriteAllText(Path.Join(tests.FullName, "transfer.case"), "fixture input");
        string[] sources = ["tests/transfer.case", "tests/missing.case", "https://example.org/case", "manual test run"];
        if (!OperatingSystem.IsWindows())
        {
            File.CreateSymbolicLink(Path.Join(tests.FullName, "linked.case"), Path.Join(Source, "solver"));
            sources = [.. sources, "tests/linked.case"];
        }
        var commit = await Post<CheckpointResult>(agent, api + "contribute", new CheckpointRequest("empty", "record",
            Changes: [new("Solver", "failure", "Uncapped credit inflated mass.", Basis: "3 became 5", Sources: sources)]));
        async Task<JsonElement> Read()
        {
            var page = await Post<JsonElement>(agent, api + "inspect", new { specialist = "Solver", pin = commit.Head });
            return Assert.Single(page.GetProperty("records").EnumerateArray());
        }
        var original = await Read();
        Assert.Equal(first, original.GetProperty("revision").GetString());
        Assert.False(original.GetProperty("sourceChanged").GetBoolean());
        var missing = original.GetProperty("missingSources").Deserialize<string[]>()!;
        Assert.Contains("tests/missing.case", missing);
        if (!OperatingSystem.IsWindows()) Assert.Contains("tests/linked.case", missing);
        Assert.DoesNotContain("tests/transfer.case", missing);
        Assert.DoesNotContain("https://example.org/case", missing);
        Assert.DoesNotContain("manual test run", missing);

        File.Delete(Path.Join(tests.FullName, "transfer.case"));
        File.WriteAllText(Path.Join(Source, "solver"), "changed");
        Git(Source, "-c", "user.name=Atlas", "-c", "user.email=test@example.org", "commit", "-am", "solver change");
        var later = await Read();
        Assert.True(later.GetProperty("sourceChanged").GetBoolean());
        Assert.Equal(first, later.GetProperty("revision").GetString());
        Assert.Contains("tests/transfer.case", later.GetProperty("missingSources").Deserialize<string[]>()!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Linked_checkout_shares_history_but_has_independent_grant_and_branch(bool existing)
    {
        var sha = Commit();
        using var host = new AtlasFactory();
        using var owner = host.CreateClient();
        const string api = "/agent/v1/project/";
        var first = await Post<ProjectSetup>(owner, "/api/projects", new { name = "Solver", root = Source });
        var url = "/api/projects/" + first.Project.Id;
        await Post<Project>(owner, url + "/options", new { writable = true });
        using var main = Agent(first);
        var commit = await Post<CheckpointResult>(main, api + "contribute", new CheckpointRequest("empty", "baseline",
            Changes: [new("Solver", "measurement", "CPU baseline costs 8ms.", Basis: "Manual run")]));
        var pin = commit.Head;
        const string branch = "experiment";
        (await owner.PostAsJsonAsync(url + "/fork", new { name = branch, pin })).EnsureSuccessStatusCode();
        if (existing) Git(Source, "worktree", "add", "--detach", Target, sha);
        var second = await Post<ProjectSetup>(owner, url + "/worktree", new { root = Target, branch, pin, existing });
        Assert.NotEqual(first.Project.Id, second.Project.Id);
        Assert.NotEqual(first.Token, second.Token);
        Assert.False(second.Project.Writable);
        Assert.Equal(sha, (await GitBinding.ReadAsync(Target, default)).Revision);
        var linked = "/api/projects/" + second.Project.Id;
        using var experiment = Agent(second);
        var inherited = await Post<JsonElement>(experiment, api + "context", new { });
        Assert.Equal(pin, inherited.GetProperty("head").GetString());
        Assert.Equal(branch, inherited.GetProperty("branch").GetString());
        var baseline = await Post<JsonElement>(experiment, api + "inspect", new { specialist = "Solver" });
        Assert.Contains("CPU baseline", baseline.GetRawText());
        var change = new CheckpointRequest(pin, "second-run", Changes: [new("Solver", "discovery", "Simd version loses mass.", Basis: "Conservation regression.")]);
        Assert.False((await experiment.PostAsJsonAsync(api + "contribute", change)).IsSuccessStatusCode);
        await Post<Project>(owner, linked + "/options", new { writable = true, branch });
        var next = await Post<CheckpointResult>(experiment, api + "contribute", change);
        Assert.NotEqual(pin, next.Head);
        var mainOpen = await Post<JsonElement>(main, api + "context", new { });
        Assert.Equal(pin, mainOpen.GetProperty("head").GetString());
        var control = await Post<JsonElement>(main, api + "inspect", new { specialist = "Solver" });
        Assert.DoesNotContain("loses mass", control.GetRawText());
        Assert.False((await main.PostAsJsonAsync(api + "inspect", new { pin = next.Head, specialist = "Solver" })).IsSuccessStatusCode);
        var shared = await Post<JsonElement>(owner, url + "/read", new { pin = next.Head, specialist = "Solver" });
        Assert.Contains("loses mass", shared.GetRawText());
        (await owner.PostAsJsonAsync(linked + "/pause", new { paused = true })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, (await experiment.PostAsJsonAsync(api + "context", new { })).StatusCode);
        Assert.Equal(pin, (await Post<JsonElement>(main, api + "context", new { })).GetProperty("head").GetString());
        (await owner.PostAsJsonAsync(linked + "/delete", new { })).EnsureSuccessStatusCode();
        Assert.True(Directory.Exists(Target));
        Assert.Equal(pin, (await Post<JsonElement>(main, api + "context", new { })).GetProperty("head").GetString());
    }
}
