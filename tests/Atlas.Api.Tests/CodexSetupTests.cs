using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Atlas.Api.Continuity;

namespace Atlas.Api.Tests;

public sealed class CodexSetupTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory().FullName;
    private string Data => Path.Join(root, "ATLAS data");
    private string Folder => Path.Join(root, "A project's folder");
    private string Config => Path.Join(Folder, ".codex", "config.toml");
    public void Dispose() => AtlasFactory.RemoveFixture(root);

    private async Task<ProjectSetup> Register(HttpClient owner)
    {
        Directory.CreateDirectory(Folder);
        var response = await owner.PostAsJsonAsync("/api/projects", new { name = "Example", root = Folder });
        return (await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<ProjectSetup>())!;
    }

    private static async Task<CodexStatus> Install(HttpClient owner, string path)
    {
        using var response = await owner.PostAsJsonAsync(path + "/codex/install", new { });
        return (await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<CodexStatus>())!;
    }

    [Fact]
    public async Task Managed_transport_recovers_after_restart_and_revokes_independently_of_manual_tokens()
    {
        using var host = new AtlasFactory(Data);
        using var owner = host.CreateClient();
        var setup = await Register(owner);
        var path = "/api/projects/" + setup.Project.Id;
        Assert.False(File.Exists(Config));
        Assert.False((await owner.GetFromJsonAsync<CodexStatus>(path + "/codex"))!.Managed);
        Assert.True((await Install(owner, path)).Configured);
        var file = Assert.Single(Directory.GetFiles(Data, CodexSession.FileName, SearchOption.AllDirectories));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
        var first = CodexSession.Read(file);
        var toml = File.ReadAllText(Config);
        Assert.DoesNotContain(first.Token, toml);
        Assert.DoesNotContain(setup.Token, toml);
        Assert.DoesNotContain("ATLAS_PROJECT_TOKEN", toml);
        Assert.DoesNotContain(first.Token, File.ReadAllText(Path.Join(Data, "expertise", "projects", "bindings.json")));
        Assert.True((await Install(owner, path)).Configured);
        Assert.Equal(toml, File.ReadAllText(Config));

        using var transport = new ProjectTransport(file);
        async Task<HttpResponseMessage> Fetch(string cwd)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/agent/v1/project/context") { Content = JsonContent.Create(new { }) };
            request.Headers.Add("X-Atlas-Checkout", Convert.ToBase64String(Encoding.UTF8.GetBytes(cwd)));
            return await transport.Client.SendAsync(request);
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await Fetch(root)).StatusCode);
        Assert.False((await (await Fetch(Folder)).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("writable").GetBoolean());
        (await owner.PostAsJsonAsync(path + "/pause", new { paused = true })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, (await Fetch(Folder)).StatusCode);
        (await owner.PostAsJsonAsync(path + "/pause", new { paused = false })).EnsureSuccessStatusCode();
        (await owner.PostAsJsonAsync(path + "/options", new { writable = true })).EnsureSuccessStatusCode();
        Assert.True((await (await Fetch(Folder)).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("writable").GetBoolean());
        host.Dispose();
        Assert.False(File.Exists(file));
        await Assert.ThrowsAsync<HttpRequestException>(() => Fetch(Folder));

        using var restarted = new AtlasFactory(Data);
        using var next = restarted.CreateClient();
        Assert.True((await next.GetFromJsonAsync<CodexStatus>(path + "/codex"))!.Configured);
        var second = CodexSession.Read(file);
        Assert.NotEqual(first.Token, second.Token);
        using var expired = new ProjectTransport(second.Url, first.Token);
        const string context = "/agent/v1/project/context";
        Assert.Equal(HttpStatusCode.Unauthorized, (await expired.Client.PostAsJsonAsync(context, new { })).StatusCode);
        (await Fetch(Folder)).EnsureSuccessStatusCode();
        (await next.PostAsJsonAsync(path + "/codex/remove", new { })).EnsureSuccessStatusCode();
        Assert.False(File.Exists(file));
        Assert.False(File.Exists(Config));
        using var revoked = new ProjectTransport(second.Url, second.Token);
        Assert.Equal(HttpStatusCode.Unauthorized, (await revoked.Client.PostAsJsonAsync(context, new { })).StatusCode);
        using var manual = new ProjectTransport(second.Url, setup.Token);
        (await manual.Client.PostAsJsonAsync(context, new { })).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Owner_can_repair_missing_setup_and_a_changed_block_is_never_overwritten()
    {
        using var host = new AtlasFactory(Data);
        using var owner = host.CreateClient();
        var setup = await Register(owner);
        var path = "/api/projects/" + setup.Project.Id;
        using var agent = new ProjectTransport(setup.AgentUrl, setup.Token);
        Assert.False((await agent.Client.PostAsJsonAsync(path + "/codex/install", new { })).IsSuccessStatusCode);
        Assert.False(File.Exists(Config));
        await Install(owner, path);
        File.Delete(Config);
        Assert.Equal(false, (await owner.GetFromJsonAsync<CodexStatus>(path + "/codex"))?.Configured);
        Assert.True((await Install(owner, path)).Configured);
        var edited = File.ReadAllText(Config).Replace("timeout = 6", "timeout = 4");
        File.WriteAllText(Config, edited);
        var status = await owner.GetFromJsonAsync<CodexStatus>(path + "/codex");
        Assert.True(status!.Managed);
        Assert.False(status.Configured);
        foreach (var action in new[] { "install", "remove" })
            Assert.Equal(HttpStatusCode.Conflict, (await owner.PostAsJsonAsync(path + "/codex/" + action, new { })).StatusCode);
        Assert.Equal(edited, File.ReadAllText(Config));
    }

    [Fact]
    public void Hook_commands_quote_each_argument_and_limit_interrupt_timeout()
    {
        var windows = CodexConnection.Render(@"C:\program files\ATLAS\Atlas.exe", [], @"C:\O'Brien\codex-session.json", true);
        Assert.Contains("O''Brien", windows);
        Assert.EndsWith("timeout = 3", windows);
        Assert.Throws<AtlasProblem>(() => CodexConnection.Render(@"C:\$app\Atlas.exe", [], "session", true));
        var unix = CodexConnection.Render("/path/with spaces/Atlas", [], "/O'Brien/codex-session.json", false);
        Assert.Contains(@"O'\\''Brien", unix);
        Assert.Contains("command = \"'/path/with spaces/Atlas' '--codex-hook'", unix);
        Assert.DoesNotContain("cwd =", unix);
    }
}
