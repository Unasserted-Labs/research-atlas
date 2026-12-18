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
