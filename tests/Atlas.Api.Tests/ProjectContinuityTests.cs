using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Atlas.Api.Continuity;

namespace Atlas.Api.Tests;

public sealed partial class ProjectContinuityTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "atlas-projects-" + Guid.NewGuid());
    private string Data => Path.Combine(directory, "atlas");

    public void Dispose() => AtlasFactory.RemoveFixture(directory);

    private async Task<ProjectSetup> Bind(HttpClient owner, string name)
    {
        var root = Path.Combine(directory, name);
        Directory.CreateDirectory(Path.Combine(root, ".git", "objects"));
        File.WriteAllText(Path.Combine(root, ".git", "HEAD"), "ref: refs/heads/main\n");
        using var response = await owner.PostAsJsonAsync("/api/projects", new { name, root });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.True(response.Headers.CacheControl?.NoStore);
        return (await response.Content.ReadFromJsonAsync<ProjectSetup>())!;
    }

    private static HttpClient Adapter(ProjectSetup setup)
    {
        var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
            { BaseAddress = new Uri(setup.AgentUrl) };
        client.DefaultRequestHeaders.Authorization = new("Bearer", setup.Token);
        return client;
    }

    [Fact]
    public async Task Ordinary_folder_keeps_source_files_untouched_while_expertise_has_its_own_git_history()
    {
        using var host = new AtlasFactory(Data);
        using var owner = host.CreateClient();
        var root = Directory.CreateDirectory(Path.Join(directory, "Garden Planner")).FullName;
        var file = Path.Join(root, "proof.txt");
        File.WriteAllText(file, "original");
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsJsonAsync("/api/projects",
            new { name = "Overlap", root = directory })).StatusCode);
        var setup = (await KnowledgeCall(owner, "/api/projects", new { name = "Portal", root, writable = true }))
            .Deserialize<ProjectSetup>(JsonSerializerOptions.Web)!;
        var path = "/api/projects/" + setup.Project.Id;
        using var agent = Adapter(setup);
        var save = await KnowledgeCall(agent, Route + "contribute", new CheckpointRequest("empty", "save",
            Changes: [new("Portal", "decision", "Use the reference file.", Sources: ["proof.txt"])]));
        var pin = save.GetProperty("head").GetString()!;
        var open = await KnowledgeCall(owner, path + "/open", new { });
        Assert.Null(open.GetProperty("git").GetProperty("revision").GetString());
        var repo = open.GetProperty("repositoryPath").GetString()!;
        Assert.Equal("true", ExpertiseGit(repo, "rev-parse", "--is-bare-repository"));
        Assert.Equal(pin, ExpertiseGit(repo, "rev-parse", "refs/heads/main"));
        var page = await KnowledgeCall(agent, Route + "inspect", new { specialist = "Portal" });
        Assert.Empty(page.GetProperty("records")[0].GetProperty("missingSources").EnumerateArray());
        await KnowledgeCall(owner, path + "/fork", new { name = "alternate", pin });
        var target = Path.Join(directory, "detached");
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsJsonAsync(path + "/worktree",
            new { root = target, branch = "alternate", pin })).StatusCode);
        Assert.False(Path.Exists(target));
        Assert.Equal(file, Assert.Single(Directory.EnumerateFileSystemEntries(root)));
        (await owner.PostAsJsonAsync(path + "/delete", new { })).EnsureSuccessStatusCode();
        Assert.False(Directory.Exists(repo));
        Assert.Equal("original", File.ReadAllText(file));
    }

    [Fact]
    public async Task Nested_folder_intercepts_inherited_mcp_and_hook_access_even_while_paused()
    {
        using var host = new AtlasFactory(Data);
        using var owner = host.CreateClient();
        async Task<ProjectSetup> Register(string root) => (await KnowledgeCall(owner, "/api/projects",
            new { name = Path.GetFileName(root), root, writable = true, autoContinue = true }))
            .Deserialize<ProjectSetup>(JsonSerializerOptions.Web)!;
        var parent = Path.Join(directory, "workspace");
        var nested = Path.Join(parent, "child");
        var cwd = Directory.CreateDirectory(Path.Join(nested, "src")).FullName;
        using var outer = Adapter(await Register(parent));
        const string header = "X-Atlas-Checkout";
        var encoded = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(cwd));
        outer.DefaultRequestHeaders.Add(header, encoded);
        (await outer.PostAsJsonAsync(Route + "context", new { })).EnsureSuccessStatusCode();
        var child = await Register(nested);
        using var inner = Adapter(child);
        inner.DefaultRequestHeaders.Add(header, encoded);
        var prompt = new HostEvent("fixture", "prompt", cwd, "s", "turn", "e");
        Assert.True((await Report(inner, prompt)).Open);
        Assert.Equal(HttpStatusCode.Unauthorized, (await outer.PostAsJsonAsync(Route + "context", new { })).StatusCode);
        outer.DefaultRequestHeaders.Remove(header);
        (await owner.PostAsJsonAsync($"/api/projects/{child.Project.Id}/pause", new { paused = true })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, (await outer.PostAsJsonAsync(Route + "host", prompt)).StatusCode);

        // Checking evidence must not reveal whether a file in the child exists.
        File.WriteAllText(Path.Join(cwd, "file.cs"), "child only");
        const string reference = "child/src/file.cs";
        await KnowledgeCall(outer, Route + "contribute", new CheckpointRequest("empty", "ref",
            Changes: [new("Parent", "decision", "Review evidence.", Sources: [reference])]));
        var inspected = await KnowledgeCall(outer, Route + "inspect", new { specialist = "Parent" });
        Assert.Equal(reference, inspected.GetProperty("records")[0].GetProperty("missingSources")[0].GetString());

        // A parent session can report edits from its own folder, including relative file paths.
        var local = prompt with { Cwd = parent };
        var handle = (await Report(outer, local)).Handle;
        await KnowledgeCall(outer, Route + "context", new { handle });
        await Report(outer, local with { Kind = "edit", Paths = ["child/src/file.cs"] });
        Assert.False((await Report(outer, local with { Kind = "stop" })).Continue);
        local = local with { TurnId = "next" };
        await Report(outer, local);
        await Report(outer, local with { Kind = "edit", Paths = ["file.cs"] });
        Assert.True((await Report(outer, local with { Kind = "stop" })).Continue);
    }

    [Fact]
    public async Task Fresh_profile_ignores_prior_data_and_does_not_save_raw_tokens()
    {
        var prior = Directory.CreateDirectory(Path.Combine(Data, "specialists-v2", "projects")).FullName;
        var sentinel = Path.Combine(prior, "bindings.json");
        File.WriteAllText(sentinel, "Deliberately invalid abandoned profile");
        using var host = new AtlasFactory(Data);
        using var owner = host.CreateClient();
        Assert.Empty((await owner.GetFromJsonAsync<JsonElement>("/api/projects")).GetProperty("projects").EnumerateArray());
        var setup = await Bind(owner, "sandbox");
        Assert.False(setup.Project.Writable);
        Assert.False(setup.Project.AutoContinue);
        var bindings = File.ReadAllText(Path.Combine(Data, "expertise", "projects", "bindings.json"));
        Assert.Contains(setup.Project.Id, bindings);
        Assert.DoesNotContain(setup.Token, bindings);
        Assert.Equal("Deliberately invalid abandoned profile", File.ReadAllText(sentinel));
        Assert.Equal(sentinel, Assert.Single(Directory.EnumerateFiles(prior, "*", SearchOption.AllDirectories)));
    }

    [Fact]
    public async Task Independent_checkouts_never_share_expertise_and_rotating_credentials_invalidates_existing_sessions()
    {
        using var host = new AtlasFactory(Data);
        using var owner = host.CreateClient();
        var a = await Bind(owner, "game");
        var b = await Bind(owner, "game-copy");
        using var first = Adapter(a);
        using var other = Adapter(b);
        var path = "/api/projects/" + a.Project.Id;
        await ConfigureHost(owner, a, new { writable = true });
        var session = await Report(first, new HostEvent("fixture", "start", a.Project.Root, "s", null, "e"));
        Assert.NotNull(session.Handle);
        var request = new CheckpointRequest("empty", "test-a", Handle: session.Handle,
            Changes: [new("Fluids", "failure", "Uncapped transfers created mass.", Basis: "3 units became 5.")]);
        using var result = await first.PostAsJsonAsync(Route + "contribute", request);
        result.EnsureSuccessStatusCode();
        var pin = (await result.Content.ReadFromJsonAsync<CheckpointResult>())!.Head;
        using var lookup = await other.PostAsJsonAsync(Route + "search", new { query = "uncapped" });
        lookup.EnsureSuccessStatusCode();
        Assert.Empty((await lookup.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("records").EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsJsonAsync(Route + "inspect", new { pin })).StatusCode);

        using var rotate = await owner.PostAsJsonAsync(path + "/rotate", new { });
        rotate.EnsureSuccessStatusCode();
        var grant = (await rotate.Content.ReadFromJsonAsync<ProjectSetup>())!;
        Assert.NotEqual(grant.Token, a.Token);
        Assert.Equal(HttpStatusCode.Unauthorized, (await first.PostAsJsonAsync(Route + "context", new { })).StatusCode);
        using var next = Adapter(grant);
        Assert.Equal(HttpStatusCode.BadRequest, (await next.PostAsJsonAsync(Route + "context", new { session.Handle })).StatusCode);
        (await next.PostAsJsonAsync(Route + "context", new { })).EnsureSuccessStatusCode();
        (await owner.PostAsJsonAsync(path + "/pause", new { paused = true })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, (await next.PostAsJsonAsync(Route + "context", new { })).StatusCode);
        (await owner.PostAsJsonAsync(path + "/pause", new { paused = false })).EnsureSuccessStatusCode();
        (await next.PostAsJsonAsync(Route + "context", new { })).EnsureSuccessStatusCode();
        (await owner.PostAsJsonAsync(path + "/delete", new { })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, (await next.PostAsJsonAsync(Route + "context", new { })).StatusCode);
        Assert.False(Directory.Exists(Path.Combine(Data, "expertise", "projects", a.Project.Id)));
        Assert.True(Directory.Exists(a.Project.Root));
        (await other.PostAsJsonAsync(Route + "context", new { })).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Owner_and_agent_listeners_enforce_separate_trust_boundaries()
    {
        using var host = new AtlasFactory(Data);
        using var owner = host.CreateClient();
        var setup = await Bind(owner, "editor");
        using var agent = Adapter(setup);
        using var unauthenticated = new HttpClient(new HttpClientHandler { UseProxy = false })
            { BaseAddress = new Uri(setup.AgentUrl) };
        Assert.Equal(HttpStatusCode.Unauthorized, (await unauthenticated.PostAsJsonAsync(Route + "context", new { })).StatusCode);
        Assert.False((await agent.GetAsync("/api/projects")).IsSuccessStatusCode);
        agent.DefaultRequestHeaders.Add("Origin", "https://example.org");
        Assert.Equal(HttpStatusCode.Forbidden, (await agent.PostAsJsonAsync(Route + "context", new { })).StatusCode);
        owner.DefaultRequestHeaders.Authorization = new("Bearer", setup.Token);
        Assert.Equal(HttpStatusCode.Forbidden, (await owner.GetAsync("/api/projects")).StatusCode);
        owner.DefaultRequestHeaders.Authorization = null;
        var path = "/api/projects/" + setup.Project.Id + "/delete";
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await owner.PostAsync(path, new StringContent("{}"))).StatusCode);
        owner.DefaultRequestHeaders.Add("Origin", "https://example.org");
        Assert.Equal(HttpStatusCode.Forbidden, (await owner.PostAsJsonAsync(path, new { })).StatusCode);
    }
}
