using System.Net.Http.Json;
using System.Text.Json;
using Atlas.Api.Continuity;

namespace Atlas.Api.Tests;

public sealed partial class ProjectContinuityTests
{
    [Fact]
    public async Task Old_wording_finds_current_corrections_after_65_unrelated_checkpoints_without_leaking_across_pins()
    {
        using var host = new AtlasFactory(Data);
        using var owner = host.CreateClient();
        var setup = await Bind(owner, "archive");
        using var client = Adapter(setup);
        var options = await owner.PostAsJsonAsync($"/api/projects/{setup.Project.Id}/options", new { writable = true });
        options.EnsureSuccessStatusCode();

        var head = "empty";
        async Task<string> Save(string key, KnowledgeChange change)
        {
            using var response = await client.PostAsJsonAsync("/agent/v1/project/contribute",
                new CheckpointRequest(head, key, Changes: [change]));
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            return head = (await response.Content.ReadFromJsonAsync<CheckpointResult>())!.Head;
        }
        async Task<JsonElement[]> Find(string query = "zebracloud", string? pin = null, bool includeHistory = false)
        {
            using var response = await client.PostAsJsonAsync("/agent/v1/project/search", new { query, pin, includeHistory });
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            var result = await response.Content.ReadFromJsonAsync<JsonElement>();
            return result.GetProperty("records").EnumerateArray().ToArray();
        }

        var original = await Save("original", new("Storage", "decision", "Archive with zebracloud."));
        var first = Assert.Single(await Find()).GetProperty("id").GetString();
        var middle = await Save("second", new("Storage", "correction", "Keep local copies.", Supersedes: first));
        var second = Assert.Single(await Find("local")).GetProperty("id").GetString();
        for (int i = 0; i < 65; i++)
            await Save($"seed-{i}", new("Storage", "measurement", $"Disk benchmark {i}"));
        Assert.Equal(second, Assert.Single(await Find()).GetProperty("id").GetString());
        await Save("third", new("Storage", "correction", "Use encrypted backups.", Supersedes: second));

        var active = Assert.Single(await Find());
        Assert.Equal("Use encrypted backups.", active.GetProperty("text").GetString());
        Assert.Equal("superseded wording", active.GetProperty("reason").GetString());
        Assert.Equal(first, Assert.Single(await Find(pin: original)).GetProperty("id").GetString());
        Assert.Equal(second, Assert.Single(await Find(pin: middle)).GetProperty("id").GetString());
        Assert.Empty(await Find("encrypted", pin: original));
        var history = await Find(includeHistory: true);
        Assert.True(history[0].GetProperty("active").GetBoolean());
        Assert.Contains(history, h => h.GetProperty("id").GetString() == first && !h.GetProperty("active").GetBoolean());
    }
}
