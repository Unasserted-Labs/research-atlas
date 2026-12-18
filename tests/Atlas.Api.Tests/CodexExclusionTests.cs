using System.Net;
using System.Net.Http.Json;
using Atlas.Api.Continuity;

namespace Atlas.Api.Tests;

public sealed partial class ProjectWorktreeTests
{
    private const string Config = ".codex/config.toml";
    private string Exclude => Path.Join(Source, ".git", "info", "exclude");

    private static async Task<string> Connect(HttpClient client, string root)
    {
        var result = await Post<ProjectSetup>(client, "/api/projects", new { name = "Example", root });
        return "/api/projects/" + result.Project.Id + "/codex";
    }

    [Theory]
    [InlineData("", "# personal\r\n*.local\r\n")]
    [InlineData("Game [abc]", "# personal")]
    public async Task Exclusion_protects_only_the_selected_file_and_is_reversible(string subfolder, string initial)
    {
        var head = Commit();
        var root = Directory.CreateDirectory(Path.Join(Source, subfolder)).FullName;
        Directory.CreateDirectory(Path.GetDirectoryName(Exclude)!);
        File.WriteAllText(Exclude, initial);
        File.WriteAllText(Path.Join(Source, "solver"), "staged");
        Git(Source, "add", "solver");
        var index = Git(Source, "ls-files", "--stage");
        using var host = new AtlasFactory();
        using var client = host.CreateClient();
        var path = await Connect(client, root);
        Assert.True((await Post<CodexStatus>(client, path + "/install", new { })).Configured);
        var installed = File.ReadAllText(Exclude);
        Assert.StartsWith(initial, installed);
        Assert.True((await Post<CodexStatus>(client, path + "/install", new { })).Configured);
        Assert.Equal(installed, File.ReadAllText(Exclude));
        Assert.Empty(Git(Source, "add", "--dry-run", "."));
        Assert.Equal(head, Git(Source, "rev-parse", "HEAD"));
        Assert.Equal(index, Git(Source, "ls-files", "--stage"));
        File.WriteAllText(Path.Join(root, ".codex", "other.toml"), "x=1");
        Assert.Contains("other.toml", Git(Source, "add", "--dry-run", "."));
        if (subfolder != "")
        {
            var sibling = Directory.CreateDirectory(Path.Join(Source, "Game a", ".codex"));
            File.WriteAllText(Path.Join(sibling.FullName, "config.toml"), "x=1");
            Assert.Contains("Game a/.codex/config.toml", Git(Source, "add", "--dry-run", "."));
        }
        await Post<CodexStatus>(client, path + "/remove", new { });
        Assert.Equal(initial, File.ReadAllText(Exclude));
    }

    [Theory]
    [InlineData("committed")]
    [InlineData("staged")]
    [InlineData("deleted")]
    public async Task Team_settings_remain_unchanged(string state)
    {
        Commit();
        Directory.CreateDirectory(Path.Join(Source, ".codex"));
        var file = Path.Join(Source, Config);
        File.WriteAllText(file, "# shared");
        Git(Source, "add", Config);
        if (state != "staged") Git(Source, "-c", "user.name=Test", "-c", "user.email=test@example.org", "commit", "-m", "Shared settings");
        if (state == "deleted") Git(Source, "rm", Config);
        else File.AppendAllText(file, "\n# my edit");
        var index = Git(Source, "ls-files", "--stage");
        using var host = new AtlasFactory();
        using var client = host.CreateClient();
        var path = await Connect(client, Source);
        Assert.True((await client.GetFromJsonAsync<CodexStatus>(path))!.Tracked);
        var skipped = await Post<CodexStatus>(client, path + "/install", new { });
        Assert.True(skipped.Tracked);
        Assert.False(skipped.Configured);
        Assert.False(File.Exists(Exclude));
        Assert.Equal(index, Git(Source, "ls-files", "--stage"));
        if (state == "deleted") Assert.False(File.Exists(file));
        else Assert.Equal("# shared\n# my edit", File.ReadAllText(file));
    }

    [Fact]
    public async Task Linked_worktrees_keep_independent_protection()
    {
        var sha = Commit();
        Git(Source, "worktree", "add", "--detach", Target, sha);
        using var host = new AtlasFactory();
        using var client = host.CreateClient();
        var main = await Connect(client, Source);
        var linked = await Connect(client, Target);
        await Post<CodexStatus>(client, main + "/install", new { });
        await Post<CodexStatus>(client, linked + "/install", new { });
        await Post<CodexStatus>(client, main + "/remove", new { });
        Assert.Empty(Git(Target, "add", "--dry-run", "."));
        await Post<CodexStatus>(client, linked + "/remove", new { });
        Assert.True(!File.Exists(Exclude) || File.ReadAllText(Exclude) == "");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Respects_existing_ignore_and_refuses_an_explicit_include(bool ignored)
    {
        Commit();
        var pattern = ignored ? "/" + Config : "!/" + Config;
        File.WriteAllText(Path.Join(Source, ".gitignore"), pattern);
        using var host = new AtlasFactory();
        using var client = host.CreateClient();
        var path = await Connect(client, Source);
        var result = await client.PostAsJsonAsync(path + "/install", new { });
        Assert.Equal(ignored, result.IsSuccessStatusCode);
        Assert.Equal(ignored, File.Exists(Path.Join(Source, Config)));
        Assert.Equal(pattern, File.ReadAllText(Path.Join(Source, ".gitignore")));
        Assert.False(File.Exists(Exclude));
    }

    [Fact]
    public async Task Invalid_config_rolls_back_the_exclusion_and_linked_excludes_are_rejected()
    {
        Commit();
        using var host = new AtlasFactory();
        using var client = host.CreateClient();
        var path = await Connect(client, Source);
        Directory.CreateDirectory(Path.Join(Source, ".codex"));
        File.WriteAllText(Path.Join(Source, Config), "[bad");
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(path + "/install", new { })).StatusCode);
        Assert.False(File.Exists(Exclude));
        if (OperatingSystem.IsWindows()) return;
        File.Delete(Path.Join(Source, Config));
        File.WriteAllText(Target, "# unchanged");
        File.CreateSymbolicLink(Exclude, Target);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(path + "/install", new { })).StatusCode);
        Assert.Equal("# unchanged", File.ReadAllText(Target));
        Assert.False(File.Exists(Path.Join(Source, Config)));
    }
}
