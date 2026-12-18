using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Atlas.Api.Continuity;

namespace Atlas.Api.Tests;

public sealed partial class ProjectContinuityTests
{
    private static string ExpertiseGit(string path, params string[] args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = path, RedirectStandardOutput = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var result = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
        return result.Trim();
    }

    [Fact]
    public async Task Clone_reconstructs_shared_lessons_corrections_and_pins_without_local_state()
    {
        using var host = new AtlasFactory(Data);
        using var owner = host.CreateClient();
        var first = await Bind(owner, "solver");
        var path = "/api/projects/" + first.Project.Id;
        var before = File.ReadAllBytes(Path.Join(first.Project.Root, ".git", "HEAD"));
        async Task<string> Save(string current, string key, KnowledgeChange change) =>
            (await KnowledgeCall(owner, path + "/checkpoint", new CheckpointRequest(current, key, Changes: [change])))
                .GetProperty("head").GetString()!;
        var pin = await Save("empty", "original", new("Fluids", "failure", "Clamping the donor creates mass",
            Basis: "3 became 5", AppliesWhen: "Overdraft", Check: "Recheck mass", Sources: ["tests/run.json"]));
        var original = (await KnowledgeCall(owner, path + "/read", new { })).GetProperty("records")[0].GetProperty("id").GetString();
        var linked = await Save(pin, "add", new("GPU", "link", "", Parent: "Fluids", LinkId: original));
        var tip = await Save(linked, "fix", new("Fluids", "correction", "Cap both sides once", Supersedes: original));
        var repo = (await KnowledgeCall(owner, path + "/open", new { })).GetProperty("repositoryPath").GetString()!;
        Assert.Equal(tip, ExpertiseGit(repo, "rev-parse", "refs/heads/main"));
        Assert.Equal("3", ExpertiseGit(repo, "rev-list", "--count", "main"));
        Assert.Equal(before, File.ReadAllBytes(Path.Join(first.Project.Root, ".git", "HEAD")));
        Assert.False(File.Exists(Path.Join(first.Project.Root, ".git", "index")));
        var clone = Path.Join(directory, "copy");
        ExpertiseGit(directory, "clone", "--no-local", repo, clone);
        var files = ExpertiseGit(clone, "ls-files").Split('\n');
        Assert.Equal(5, files.Length);
        Assert.Equal(2, files.Count(p => p.StartsWith("lessons/")));
        foreach (var file in files)
        {
            var json = File.ReadAllText(Path.Join(clone, file.TrimEnd()));
            Assert.DoesNotContain(first.Token, json);
            Assert.DoesNotContain(first.Project.Root, json);
            Assert.DoesNotContain(first.Project.Id, json);
        }
        await KnowledgeCall(owner, path + "/delete", new { });
        Assert.False(Directory.Exists(repo));
        var root = Directory.CreateDirectory(Path.Join(directory, "next")).FullName;
        ExpertiseGit(root, "init", "-b", "main");
        var next = await KnowledgeCall(owner, "/api/projects", new { name = "Fresh", root, clonePath = clone });
        var setup = next.Deserialize<ProjectSetup>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.False(setup.Project.Writable);
        Assert.NotEqual(first.Token, setup.Token);
        using var agent = Adapter(setup);
        var open = await KnowledgeCall(agent, "/agent/v1/project/context", new { });
        Assert.Equal(tip, open.GetProperty("head").GetString());
        Assert.False(open.TryGetProperty("repositoryPath", out _));
        var read = await KnowledgeCall(agent, "/agent/v1/project/inspect", new { specialist = "GPU" });
        var current = Assert.Single(read.GetProperty("records").EnumerateArray());
        Assert.Equal("Cap both sides once", current.GetProperty("text").GetString());
        var earlier = await KnowledgeCall(agent, "/agent/v1/project/inspect", new { specialist = "GPU", pin = linked });
        Assert.Contains("Overdraft", earlier.GetRawText());
        Assert.Contains("Recheck mass", earlier.GetRawText());
        Assert.DoesNotContain("Cap both", earlier.GetRawText());
        var found = await KnowledgeCall(agent, "/agent/v1/project/search", new { query = "overdraft" });
        Assert.Equal("Cap both sides once", Assert.Single(found.GetProperty("records").EnumerateArray()).GetProperty("text").GetString());
        Assert.Empty((await KnowledgeCall(agent, "/agent/v1/project/search", new { query = "lagoon" }))
            .GetProperty("records").EnumerateArray());
    }

    [Fact]
    public async Task Receipt_survives_restart_while_git_contains_no_local_acknowledgments()
    {
        var request = new CheckpointRequest("empty", "replay",
            Changes: [new("Architecture", "decision", "Use two passes")]);
        string path, original, tip;
        using (var host = new AtlasFactory(Data))
        using (var owner = host.CreateClient())
        {
            path = "/api/projects/" + (await Bind(owner, "restart")).Project.Id;
            original = (await KnowledgeCall(owner, path + "/checkpoint", request)).GetProperty("head").GetString()!;
            tip = (await KnowledgeCall(owner, path + "/checkpoint", request with { ExpectedHead = original,
                RetryKey = "later", Changes = [new("Physics", "measurement", "12 ms")] })).GetProperty("head").GetString()!;
        }
        using var next = new AtlasFactory(Data);
        using var client = next.CreateClient();
        Assert.Equal(original, (await KnowledgeCall(client, path + "/checkpoint", request)).GetProperty("head").GetString());
        var acknowledge = new CheckpointRequest(tip, "no-op", NoChange: true);
        Assert.True((await KnowledgeCall(client, path + "/checkpoint", acknowledge)).GetProperty("noChange").GetBoolean());
        var history = await KnowledgeCall(client, path + "/history", new { });
        Assert.Equal(tip, history.GetProperty("head").GetString());
        Assert.Equal(2, history.GetProperty("commits").GetArrayLength());
        foreach (var value in new[] { "invalid/path", "..", "HEAD", "-d" })
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(path + "/fork", new { name = value, pin = tip })).StatusCode);
        foreach (var value in new[] { "/home/myname/input.txt", @"C:\temp\private.txt", "../secrets.txt" })
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(path + "/checkpoint",
                new CheckpointRequest(tip, "bad", Changes: [new("Private", "failure", "Rejected", Sources: [value])]))).StatusCode);
    }
}
