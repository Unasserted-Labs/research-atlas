using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Atlas.Api.Continuity;

namespace Atlas.Api.Tests;

public sealed partial class ProjectContinuityTests
{
    private static async Task<JsonElement> KnowledgeCall(HttpClient client, string path, object input)
    {
        using var response = await client.PostAsJsonAsync(path, input);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    [Fact]
    public async Task Concurrent_publishes_retry_atomically_and_leave_no_partial_topic_on_validation_failure()
    {
        using var host = new AtlasFactory(Data);
        using var owner = host.CreateClient();
        var project = await Bind(owner, "game");
        var path = "/api/projects/" + project.Project.Id;
        var checkpoint = path + "/checkpoint";
        var invalid = new CheckpointRequest("empty", "bad", Changes: [
            new("Main", "requirement", "Important"),
            new("Sub", "decision", "token=secret123", Parent: "Main")]);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsJsonAsync(checkpoint, invalid)).StatusCode);
        Assert.Empty((await KnowledgeCall(owner, path + "/open", new {})).GetProperty("specialists").EnumerateArray());
        var change = new CheckpointRequest("empty", "author", Changes: [
            new("Main", "requirement", "Important"),
            new("Sub", "decision", "Choice", Parent: "Main", Paths: ["dir/file.cpp"])]);
        var other = change with { RetryKey = "other", Summary = "Alternative" };
        var results = await Task.WhenAll(owner.PostAsJsonAsync(checkpoint, change), owner.PostAsJsonAsync(checkpoint, other));
        Assert.Single(results, x => x.StatusCode == HttpStatusCode.Conflict);
        var saved = await Assert.Single(results, x => x.IsSuccessStatusCode).Content.ReadFromJsonAsync<CheckpointResult>();
        var accepted = results[0].IsSuccessStatusCode ? change : other;
        var head = saved!.Head;
        Assert.Equal(head, (await KnowledgeCall(owner, checkpoint, accepted)).GetProperty("head").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await owner.PostAsJsonAsync(checkpoint, accepted with { Summary = "Different" })).StatusCode);
        var cycle = new CheckpointRequest(head, "back", Changes: [new("Main", "decision", "Loop", Parent: "Sub")]);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsJsonAsync(checkpoint, cycle)).StatusCode);
        var updated = await KnowledgeCall(owner, checkpoint, new CheckpointRequest(head, "next",
            Changes: [new("Main", "discovery", "Fresh"), new("Sub", "discovery", "Moved", RenameTo: "Child")]));
        var topics = (await KnowledgeCall(owner, path + "/open", new {})).GetProperty("specialists").EnumerateArray().ToArray();
        Assert.Equal("Main", topics.Single(t => t.GetProperty("name").GetString() == "Child").GetProperty("parent").GetString());
        using var agent = Adapter(project);
        var inherited = await KnowledgeCall(agent, "/agent/v1/project/inspect", new { specialist = "Child", parentDepth = 1 });
        Assert.Contains("Important", inherited.GetRawText());
        Assert.Contains("Fresh", inherited.GetRawText());
        Assert.Equal(HttpStatusCode.NotFound, (await agent.PostAsJsonAsync("/agent/v1/project/inspect",
            new { specialist = "Child", parentDepth = 2 })).StatusCode);
        var snapshot = await KnowledgeCall(owner, path + "/read", new { pin = head });
        Assert.DoesNotContain("Fresh", snapshot.GetRawText());
        Assert.Contains("Sub", snapshot.GetRawText());
        var diff = await KnowledgeCall(owner, path + "/history", new { from = head, to = updated.GetProperty("head") });
        Assert.Contains("Child", diff.GetProperty("changes").GetRawText());
    }

    [Fact]
    public async Task Branch_pins_cannot_read_future_or_sibling_content()
    {
        using var host = new AtlasFactory(Data);
        using var owner = host.CreateClient();
        var grant = await Bind(owner, "cpu");
        using var client = Adapter(grant);
        var path = "/api/projects/" + grant.Project.Id;
        const string agent = "/agent/v1/project/";
        async Task<string> Save(string basis, string key, KnowledgeChange change) =>
            (await KnowledgeCall(owner, path + "/checkpoint", new CheckpointRequest(basis, key, Changes: [change]))).GetProperty("head").GetString()!;
        var first = await Save("empty", "init", new("Solver", "decision", "Use version 1"));
        var original = (await KnowledgeCall(owner, path + "/read", new {})).GetProperty("records")[0].GetProperty("id").GetString();
        await KnowledgeCall(owner, path + "/fork", new { name = "gpu", pin = first });
        var cpu = await Save(first, "cpu", new("Solver", "correction", "CPU", Supersedes: original));
        await KnowledgeCall(owner, path + "/options", new { branch = "gpu", writable = true });
        var gpu = await Save(first, "gpu", new("Solver", "correction", "GPU", Supersedes: original));
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync(agent + "inspect", new { pin = cpu })).StatusCode);
        await KnowledgeCall(owner, path + "/options", new { pin = first, writable = true });
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync(agent + "history", new { from = cpu })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync(agent + "search", new { pin = gpu })).StatusCode);
        Assert.DoesNotContain(cpu, (await KnowledgeCall(client, agent + "context", new {})).GetRawText());
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(agent + "contribute",
            new CheckpointRequest(first, "mutate", NoChange: true))).StatusCode);
        await KnowledgeCall(owner, path + "/options", new { branch = "main" });
        Assert.Contains("CPU", (await KnowledgeCall(owner, path + "/read", new { pin = cpu })).GetRawText());
    }
}
