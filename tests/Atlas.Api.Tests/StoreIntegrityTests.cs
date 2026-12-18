using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Atlas.Api.Continuity;

namespace Atlas.Api.Tests;

public sealed partial class ProjectContinuityTests
{
    [Fact]
    public async Task Registration_creates_a_bare_repository_and_rejects_a_clone_with_a_stale_link()
    {
        using var host = new AtlasFactory(Data);
        using var owner = host.CreateClient();
        var setup = await Bind(owner, "source");
        var path = "/api/projects/" + setup.Project.Id;
        var repo = Path.Join(Data, "expertise", "projects", setup.Project.Id, "expertise.git");
        Assert.Equal("true", ExpertiseGit(repo, "rev-parse", "--is-bare-repository"));

        var head = "empty";
        async Task Save(string key, KnowledgeChange change) =>
            head = (await KnowledgeCall(owner, path + "/checkpoint", new CheckpointRequest(head, key, Changes: [change])))
                .GetProperty("head").GetString()!;
        await Save("first", new("Fluids", "failure", "Loses mass"));
        var id = (await KnowledgeCall(owner, path + "/read", new { })).GetProperty("records")[0].GetProperty("id").GetString();
        await Save("link", new("GPU", "link", "", LinkId: id));
        await Save("fix", new("Fluids", "correction", "Conserved", Supersedes: id));

        var clone = Path.Join(directory, "donor");
        ExpertiseGit(directory, "clone", "--no-local", repo, clone);
        var file = Directory.GetFiles(Path.Join(clone, "specialists"))
            .Single(f => JsonNode.Parse(File.ReadAllText(f))!["name"]!.GetValue<string>() == "GPU");
        var topic = JsonNode.Parse(File.ReadAllText(file))!;
        topic["records"]!.AsArray().RemoveAt(1);
        File.WriteAllText(file, topic.ToJsonString());
        ExpertiseGit(clone, "-c", "user.name=Fixture", "-c", "user.email=test@example.org", "commit", "-am", "Incomplete link");

        var root = Directory.CreateDirectory(Path.Join(directory, "target")).FullName;
        ExpertiseGit(root, "init", "-b", "main");
        var result = await owner.PostAsJsonAsync("/api/projects", new { name = "Copy", root, clonePath = clone });
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        Assert.Contains("missing its correction", await result.Content.ReadAsStringAsync());
        (await owner.PostAsJsonAsync("/api/projects", new { name = "Retry", root })).EnsureSuccessStatusCode();
    }
}
