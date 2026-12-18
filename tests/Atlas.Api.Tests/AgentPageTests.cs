using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Atlas.Api.Continuity;

namespace Atlas.Api.Tests;

public sealed partial class ProjectContinuityTests
{
    private static async Task<JsonElement> Page(HttpClient agent, string operation, object request, int budget = 256)
    {
        using var response = await agent.PostAsJsonAsync(Route + operation, request);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        Assert.True(response.IsSuccessStatusCode, Encoding.UTF8.GetString(bytes));
        Assert.InRange(bytes.Length, 1, 3 * budget);
        return JsonSerializer.Deserialize<JsonElement>(bytes);
    }

    [Fact]
    public async Task Context_narrows_the_task_and_paginates_without_repeating_or_injecting_unrelated_content()
    {
        using var host = new AtlasFactory(Data);
        using var owner = host.CreateClient();
        var setup = await Bind(owner, "context");
        await ConfigureHost(owner, setup, new { writable = true });
        using var agent = Adapter(setup);
        var changes = Enumerable.Range(0, 8).Select(i => new KnowledgeChange("Solver", "measurement",
            $"Fracture run {i} took 4 ms", Basis: "Read on demand", AppliesWhen: "CPU only", Limitations: "Synthetic"));
        var pin = (await KnowledgeCall(agent, Route + "contribute", new CheckpointRequest("empty", "seed",
            Changes: [.. changes, new("Editor", "decision", "Unrelated formatting")]))).GetProperty("head").GetString();

        var ids = new HashSet<string>();
        int? offset = 0;
        while (offset != null)
        {
            var page = await Page(agent, "context", new { task = "How much time does fracture take?", budget = 256, offset, pin });
            Assert.DoesNotContain("Unrelated", page.GetRawText());
            Assert.DoesNotContain("Read on demand", page.GetRawText());
            Assert.Contains("CPU only", page.GetRawText());
            foreach (var item in page.GetProperty("records").EnumerateArray())
                Assert.True(ids.Add(item.GetProperty("id").GetString()!));
            offset = page.GetProperty("nextOffset").Deserialize<int?>();
        }
        Assert.Equal(8, ids.Count);
        var miss = await Page(agent, "context", new { task = "ocean", budget = 256 });
        Assert.Empty(miss.GetProperty("records").EnumerateArray());
        Assert.True(miss.GetProperty("writable").GetBoolean());
        var expanded = await Page(agent, "inspect", new { pin, id = ids.First(), budget = 500 }, 500);
        Assert.Contains("Read on demand", expanded.GetRawText());
        foreach (var budget in new[] { -1, 0, 255, 16001, int.MaxValue })
            Assert.Equal(HttpStatusCode.BadRequest, (await agent.PostAsJsonAsync(Route + "context", new { budget })).StatusCode);
    }

    [Fact]
    public async Task Minimum_budget_preserves_large_unicode_evidence_and_history_across_part_boundaries()
    {
        using var host = new AtlasFactory(Data);
        using var owner = host.CreateClient();
        var setup = await Bind(owner, "parts");
        await ConfigureHost(owner, setup, new { writable = true });
        using var agent = Adapter(setup);
        var text = string.Concat(Enumerable.Repeat("液体☃😀 \"test\"\n", 85));
        var pin = (await KnowledgeCall(agent, Route + "contribute", new CheckpointRequest("empty", "parts", text[..800],
            [new("Solver", "decision", text, Sources: ["tests/trace.log"])]))).GetProperty("head").GetString();
        var search = await Page(agent, "search", new { query = "solver", budget = 256 });
        var preview = Assert.Single(search.GetProperty("records").EnumerateArray());
        Assert.True(preview.GetProperty("truncated").GetBoolean());
        var id = preview.GetProperty("id").GetString();

        async Task<JsonElement> Reassemble(string operation)
        {
            int? part = 0;
            var data = new StringBuilder();
            while (part != null)
            {
                var page = await Page(agent, operation, new { budget = 256, pin, id, part });
                Assert.Equal(pin, page.GetProperty("head").GetString());
                data.Append(page.GetProperty("fragment").GetString());
                var next = page.GetProperty("nextPart").Deserialize<int?>();
                Assert.True(next == null || next > part);
                part = next;
            }
            return JsonSerializer.Deserialize<JsonElement>(data.ToString());
        }

        var record = await Reassemble("inspect");
        Assert.Equal(text.Trim(), record.GetProperty("text").GetString());
        Assert.Equal("tests/trace.log", record.GetProperty("missingSources")[0].GetString());
        Assert.Equal(text[..800].Trim(), (await Reassemble("history")).GetProperty("summary").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await agent.PostAsJsonAsync(Route + "inspect",
            new { id, part = int.MaxValue })).StatusCode);
    }
}
