using System.Text.Json;
using Atlas.Api.Continuity;

namespace Atlas.Api.Tests;

public sealed partial class ProjectContinuityTests
{
    [Fact]
    public async Task Keyword_ranking_handles_natural_tasks_symbols_aliases_and_paths()
    {
        using var host = new AtlasFactory(Data);
        using var owner = host.CreateClient();
        var path = "/api/projects/" + (await Bind(owner, "ranking")).Project.Id;
        await KnowledgeCall(owner, path + "/checkpoint", new CheckpointRequest("empty", "seed", Changes: [
            new("Memory", "decision", "Release the GPUBuffer at the fence.",
                Paths: ["src/Store/PageAllocator.cs"], Aliases: ["mémoire"]),
            new("Display", "failure", "The cached image freezes.", Basis: "The GPU was busy.",
                Paths: ["src/Display/View.cs"]),
            new("Networking", "measurement", "Buffer buffer buffer buffer buffer."),
            new("Transfer", "procedure", "Use the mass_transfer check."),
            new("Layout", "decision", "The massive image should be on the left.")
        ]));

        async Task<JsonElement[]> Find(string query) =>
            (await KnowledgeCall(owner, path + "/find", new { query })).GetProperty("records").EnumerateArray().ToArray();

        var first = await Find("How should we release the GPU buffer?");
        Assert.Equal("Memory", first[0].GetProperty("specialist").GetString());
        Assert.Equal(3, first.Length);
        var repeated = await Find("gpu gpu BUFFER release");
        Assert.Equal(first.Select(x => x.GetProperty("id").GetString()), repeated.Select(x => x.GetProperty("id").GetString()));
        Assert.Equal("Memory", Assert.Single(await Find(@"src\Store\PageAllocator.cs")).GetProperty("specialist").GetString());
        Assert.Empty(await Find("src/Unrelated.cs"));
        Assert.Equal("specialist or path", Assert.Single(await Find("MÉMOIRE")).GetProperty("reason").GetString());
        Assert.Equal("Memory", Assert.Single(await Find("allocator")).GetProperty("specialist").GetString());
        Assert.Equal("Transfer", Assert.Single(await Find("mass")).GetProperty("specialist").GetString());
        Assert.Empty(await Find("what should we do?"));
        Assert.Empty(await Find("..."));
        Assert.Equal(5, (await Find("")).Length);
    }
}
