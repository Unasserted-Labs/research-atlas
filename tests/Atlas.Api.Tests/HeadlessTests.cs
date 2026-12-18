using System.Diagnostics;
using System.Text.Json;
using Atlas.Api.Continuity;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Atlas.Api.Tests;

public sealed class HeadlessTests
{
    private sealed record Server(string Command, string[] Args, string Cwd, Dictionary<string, string?> Env);

    [Fact]
    public async Task Direct_stdio_respects_ownership_even_across_simultaneous_clients_and_rotation()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = timeout.Token;
        var fixture = Directory.CreateTempSubdirectory("atlas-local-").FullName;
        var data = Path.Join(fixture, "data");
        string Checkout(string name)
        {
            var path = Path.Join(fixture, name);
            Directory.CreateDirectory(Path.Join(path, ".git", "objects"));
            File.WriteAllText(Path.Join(path, ".git", "HEAD"), "ref: refs/heads/main\n");
            return path;
        }

        async Task<Server> Setup(string cwd, string[] args, bool rejected = false)
        {
            var start = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false
            };
            foreach (var arg in new[] { typeof(Program).Assembly.Location }.Concat(args).Concat(["--data-dir", data]))
                start.ArgumentList.Add(arg);
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync(ct);
            var errors = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            Assert.DoesNotContain(ProjectRegistry.Prefix, await errors);
            Assert.True(process.ExitCode == (rejected ? 1 : 0), await errors);
            if (rejected)
            {
                Assert.Empty(await output);
                return null!;
            }
            var server = JsonSerializer.Deserialize<Server>(await output, JsonSerializerOptions.Web)!;
            Assert.Equal(cwd, server.Cwd);
            Assert.Contains("--local-mcp", server.Args);
            Assert.DoesNotContain(server.Args, arg => arg.Contains(ProjectRegistry.Prefix));
            Assert.StartsWith(ProjectRegistry.Prefix, server.Env["ATLAS_PROJECT_TOKEN"]);
            return server;
        }

        Task<McpClient> Connect(Server config) => McpClient.CreateAsync(new StdioClientTransport(new()
        {
            Name = "ATLAS local", Command = config.Command, Arguments = config.Args,
            WorkingDirectory = config.Cwd, EnvironmentVariables = config.Env
        }), cancellationToken: ct);

        async Task<string> Call(McpClient client, string tool, object body, bool rejected = false)
        {
            var args = JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(body));
            var response = await client.CallToolAsync(tool, args, cancellationToken: ct);
            var content = string.Concat(response.Content.OfType<TextContentBlock>().Select(x => x.Text));
            Assert.DoesNotContain(ProjectRegistry.Prefix, content);
            Assert.True((response.IsError == true) == rejected, content);
            return content;
        }

        var query = new { task = "volume" };
        var save = new
        {
            expectedHead = "empty", retryKey = "test-volume",
            changes = new[] { new { specialist = "Fluids", kind = "requirement", text = "Preserve volume." } }
        };
        try
        {
            var root = Checkout("example checkout");
            var other = Checkout("read only");
            var config = await Setup(root, ["init", "--write"]);
            await Setup(root, ["init", "--write"], rejected: true);
            await using var first = await Connect(config);
            await using var second = await Connect(config);
            var responses = await Task.WhenAll(Call(first, "atlas_context", query), Call(second, "atlas_context", query));
            Assert.All(responses, response => Assert.Contains("empty", response));
            var receipt = await Call(second, "atlas_contribute", save);
            Assert.Equal(receipt, await Call(first, "atlas_contribute", save));
            Assert.Contains("Preserve volume.", await Call(first, "atlas_context", query));
            await using (var misplaced = await Connect(config with { Cwd = other }))
                await Call(misplaced, "atlas_context", query, rejected: true);

            var readOnly = await Setup(other, ["init"]);
            await Setup(other, ["init", "--write"], rejected: true);
            await using (var reader = await Connect(readOnly))
            {
                Assert.DoesNotContain("Preserve volume.", await Call(reader, "atlas_context", query));
                await Call(reader, "atlas_contribute", save, rejected: true);
            }

            var replacement = await Setup(root, ["rotate"]);
            await Call(first, "atlas_context", query, rejected: true);
            await using var rotated = await Connect(replacement);
            Assert.Contains("Preserve volume.", await Call(rotated, "atlas_context", query));
        }
        finally { AtlasFactory.RemoveFixture(fixture); }
    }
}
