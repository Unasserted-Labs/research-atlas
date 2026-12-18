using System.Net.Http.Json;
using System.Text.Json;
using Atlas.Api.Continuity;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Atlas.Api.Tests;

public sealed class ProjectMcpTests
{
    [Fact]
    public async Task Independent_stdio_sessions_share_only_writable_project_knowledge_and_respect_pins()
    {
        using var host = new AtlasFactory();
        using var owner = host.CreateClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = timeout.Token;
        using var checkout = new TemporaryCheckout();
        using var create = await owner.PostAsJsonAsync("/api/projects", new { name = "Simulation", root = checkout.Root }, ct);
        create.EnsureSuccessStatusCode();
        var grant = (await create.Content.ReadFromJsonAsync<ProjectSetup>(ct))!;
        var url = "/api/projects/" + grant.Project.Id;

        async Task Configure(object options)
        {
            using var response = await owner.PostAsJsonAsync(url + "/options", options, ct);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(ct));
        }

        Task<McpClient> Connect(string? cwd = null)
        {
            var transport = new StdioClientTransport(new()
            {
                Name = "ATLAS project", Command = "dotnet",
                Arguments = [typeof(Program).Assembly.Location, "--project-mcp"],
                WorkingDirectory = cwd ?? checkout.Root,
                EnvironmentVariables = new Dictionary<string, string?>
                {
                    ["ATLAS_AGENT_URL"] = grant.AgentUrl, ["ATLAS_PROJECT_TOKEN"] = grant.Token,
                    ["DOTNET_ROOT"] = Environment.GetEnvironmentVariable("DOTNET_ROOT")
                }
            });
            return McpClient.CreateAsync(transport, cancellationToken: ct);
        }

        async Task<JsonElement> Call(McpClient client, string tool, object body, bool expectError = false)
        {
            var args = JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(body));
            var response = await client.CallToolAsync(tool, args, cancellationToken: ct);
            var text = string.Concat(response.Content.OfType<TextContentBlock>().Select(x => x.Text));
            Assert.DoesNotContain(grant.Token, text);
            Assert.True((response.IsError == true) == expectError, text);
            return expectError ? default : JsonSerializer.Deserialize<JsonElement>(text);
        }

        const string first = "Uncapped credits create mass during overdraft.";
        const string second = "The clamped transfer now conserves mass in the serial case.";
        const string when = "Requested transfer exceeds available volume.";
        const string check = "Compare total before and after transferring 5 from 3.";
        var initial = new
        {
            expectedHead = "empty", retryKey = "transfer-failure",
            changes = new[] { new { specialist = "Fluids", kind = "failure", text = first,
                basis = "step(3, 5) produced (0, 5).", appliesWhen = when, check, aliases = new[] { "water" } } }
        };

        string pin;
        await using (var a = await Connect())
        {
            var names = (await a.ListToolsAsync(cancellationToken: ct)).Select(x => x.Name).Order().ToArray();
            Assert.Equal(["atlas_context", "atlas_contribute", "atlas_history", "atlas_inspect", "atlas_search"], names);
            Assert.False((await Call(a, "atlas_context", new { })).GetProperty("writable").GetBoolean());
            await Call(a, "atlas_contribute", initial, expectError: true);
            await Configure(new { writable = true });
            pin = (await Call(a, "atlas_contribute", initial)).GetProperty("head").GetString()!;
            Assert.Matches("^[0-9a-f]{40}$", pin);
            Assert.Equal(pin, (await Call(a, "atlas_contribute", initial)).GetProperty("head").GetString());
            await Call(a, "atlas_contribute", initial with { retryKey = "stale" }, expectError: true);
        }

        using (var other = new TemporaryCheckout())
        await using (var misplaced = await Connect(other.Root))
        {
            await Call(misplaced, "atlas_context", new { }, expectError: true);
            await Call(misplaced, "atlas_contribute", initial with { expectedHead = pin, retryKey = "wrong-place" }, expectError: true);
        }

        string head;
        await using (var b = await Connect())
        {
            var brief = await Call(b, "atlas_context", new { task = "How do we fix overdraft?", budget = 256 });
            Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(brief.GetRawText()), 1, 768);
            await Call(b, "atlas_context", new { budget = -100 }, expectError: true);
            Assert.Equal(pin, brief.GetProperty("head").GetString());
            Assert.Contains("Fluids", brief.GetRawText());
            var found = await Call(b, "atlas_search", new { query = "water", kind = "failure" });
            var id = Assert.Single(found.GetProperty("records").EnumerateArray()).GetProperty("id").GetString();
            var record = await Call(b, "atlas_inspect", new { pin, id });
            var prior = Assert.Single(record.GetProperty("records").EnumerateArray());
            Assert.Equal(first, prior.GetProperty("text").GetString());
            Assert.Equal(when, prior.GetProperty("appliesWhen").GetString());
            Assert.Equal(check, prior.GetProperty("check").GetString());
            var unrelated = await Call(b, "atlas_search", new { query = "footer" });
            Assert.Empty(unrelated.GetProperty("records").EnumerateArray());
            var correction = new
            {
                expectedHead = pin, retryKey = "transfer-fix",
                changes = new[] { new { specialist = "Fluids", kind = "correction", text = second,
                    basis = "step(3, 5) produced (0, 3).", check, supersedes = id, limitations = "GPU untested" } }
            };
            head = (await Call(b, "atlas_contribute", correction)).GetProperty("head").GetString()!;
            Assert.NotEqual(pin, head);
            Assert.Equal(head, (await Call(b, "atlas_contribute", new
            {
                expectedHead = head, retryKey = "skip", noChange = true
            })).GetProperty("head").GetString());
        }

        await using (var c = await Connect())
        {
            var records = await Call(c, "atlas_inspect", new { specialist = "Fluids" });
            var active = Assert.Single(records.GetProperty("records").EnumerateArray());
            Assert.Equal(second, active.GetProperty("text").GetString());
            Assert.Equal("GPU untested", active.GetProperty("limitations").GetString());
            var found = await Call(c, "atlas_search", new { query = "overdraft" });
            Assert.Equal(second, Assert.Single(found.GetProperty("records").EnumerateArray()).GetProperty("text").GetString());
            var history = await Call(c, "atlas_history", new { from = pin, to = head });
            Assert.NotEmpty(history.GetProperty("changes").EnumerateArray());
            await Configure(new { pin, writable = false });
            var historical = await Call(c, "atlas_inspect", new { specialist = "Fluids" });
            Assert.Contains(first, historical.GetRawText());
            Assert.DoesNotContain(second, historical.GetRawText());
            var search = await Call(c, "atlas_search", new { query = "clamped" });
            Assert.Empty(search.GetProperty("records").EnumerateArray());
            await Call(c, "atlas_history", new { from = head }, expectError: true);
            await Call(c, "atlas_inspect", new { pin = head, specialist = "Fluids" }, expectError: true);
            await Call(c, "atlas_contribute", initial with { expectedHead = head, retryKey = "pinned" }, expectError: true);
            (await owner.PostAsJsonAsync(url + "/pause", new { paused = true }, ct)).EnsureSuccessStatusCode();
            await Call(c, "atlas_context", new { }, expectError: true);
        }
    }

    private sealed class TemporaryCheckout : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "atlas-mcp-" + Guid.NewGuid());
        public TemporaryCheckout()
        {
            Directory.CreateDirectory(Path.Combine(Root, ".git", "objects"));
            File.WriteAllText(Path.Combine(Root, ".git", "HEAD"), "ref: refs/heads/main\n");
        }
        public void Dispose() => Directory.Delete(Root, true);
    }
}
