using System.Text;
using Atlas.Api.Continuity;

namespace Atlas.Api.Tests;

public sealed class CodexConfigFileTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory().FullName;
    private string Folder => Path.Join(root, ".codex");
    private string Config => Path.Join(Folder, "config.toml");
    private const string Id = "aa111111111111111111111111111111";
    private const string Body = """
        [mcp_servers.atlas_project]
        command = "Atlas"
        args = ["--project-mcp"]

        [[hooks.SessionStart]]
        [[hooks.SessionStart.hooks]]
        type = "command"
        command = "Atlas --codex-hook"
        """;

    public void Dispose() => Directory.Delete(root, true);
    private string Install(string? prior = null) => CodexConfigFile.Install(root, Id, Body, prior);

    [Fact]
    public void New_config_is_repairable_and_uninstall_leaves_an_empty_project_untouched()
    {
        var block = Install();
        Assert.Equal(block, File.ReadAllText(Config));
        Assert.True(CodexConfigFile.Matches(root, block));
        Assert.Equal(block, Install(block));
        File.Delete(Config);
        Assert.False(CodexConfigFile.Matches(root, block));
        var repaired = Install(block);
        Assert.True(CodexConfigFile.Matches(root, repaired));
        CodexConfigFile.Remove(root, repaired);
        Assert.False(File.Exists(Config));
        CodexConfigFile.Remove(root, repaired);
    }

    [Theory]
    [InlineData("")]
    [InlineData("# keep my comment\n[mcp_servers.docs]\ncommand = 'docs'")]
    [InlineData("\uFEFFmodel = 'example'\r\n# --codex-hook in a comment\r\n")]
    [InlineData("[[hooks.SessionStart]]\n[[hooks.SessionStart.hooks]]\ntype = 'command'\ncommand = 'echo my-hook'\n")]
    public void Reapplying_after_an_app_move_preserves_other_settings_byte_for_byte(string original)
    {
        Directory.CreateDirectory(Folder);
        var bytes = Encoding.UTF8.GetBytes(original);
        File.WriteAllBytes(Config, bytes);
        var block = Install();
        Assert.Equal(original + block, Encoding.UTF8.GetString(File.ReadAllBytes(Config)));
        if (original.Contains("\r\n")) Assert.DoesNotContain("\n", block.Replace("\r\n", ""));
        var next = CodexConfigFile.Install(root, Id, Body.Replace("Atlas", "New Atlas"), block);
        Assert.True(CodexConfigFile.Matches(root, next));
        Assert.False(CodexConfigFile.Matches(root, block));
        CodexConfigFile.Remove(root, next);
        Assert.Equal(bytes, File.ReadAllBytes(Config));
    }

    [Fact]
    public void Subsequent_tables_survive_and_stay_on_separate_lines()
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllText(Config, "model = 'example'");
        var block = Install();
        const string later = "[features]\nmy_feature = true\n";
        File.AppendAllText(Config, later);
        Assert.True(CodexConfigFile.Matches(root, block));
        CodexConfigFile.Remove(root, block);
        Assert.Equal("model = 'example'\n" + later, File.ReadAllText(Config));
    }

    [Fact]
    public void Edited_sections_are_never_silently_overwritten_or_removed()
    {
        var block = Install();
        var edited = block.Replace("--codex-hook", "my-hook");
        File.WriteAllText(Config, edited);
        Assert.False(CodexConfigFile.Matches(root, block));
        Assert.Throws<AtlasProblem>(() => Install(block));
        Assert.Throws<AtlasProblem>(() => CodexConfigFile.Remove(root, block));
        Assert.Equal(edited, File.ReadAllText(Config));
    }

    [Theory]
    [InlineData("[bad")]
    [InlineData("model = 'one'\nmodel = 'two'")]
    [InlineData("hooks = {}")]
    [InlineData("mcp_servers = {other = {command = 'other'}}")]
    [InlineData("[mcp_servers.'atlas_project']\ncommand = 'custom'")]
    [InlineData("[mcp_servers.other]\nargs = ['--project-mcp']")]
    [InlineData("[[hooks.Stop]]\n[[hooks.Stop.hooks]]\ncommand = 'Atlas --codex-hook'")]
    [InlineData("hooks = { Stop = [{hooks = [{command = 'Atlas --codex-hook'}]}] }")]
    public void Refuses_invalid_or_conflicting_config(string original)
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllText(Config, original);
        Assert.Throws<AtlasProblem>(() => Install());
        Assert.Equal(original, File.ReadAllText(Config));
        Assert.Single(Directory.EnumerateFileSystemEntries(Folder));
    }

    [Fact]
    public void Standalone_hooks_cannot_silently_duplicate_the_adapter()
    {
        Directory.CreateDirectory(Folder);
        var hooks = Path.Join(Folder, "hooks.json");
        File.WriteAllText(hooks, """{"hooks":{"Stop":[{"hooks":[{"command":"Atlas --codex-hook"}]}]}}""");
        Assert.Throws<AtlasProblem>(() => Install());
        Assert.False(File.Exists(Config));
    }

    [Fact]
    public void Removal_is_safe_after_the_folder_moves()
    {
        var block = Install();
        var moved = root + "-moved";
        Directory.Move(root, moved);
        try
        {
            CodexConfigFile.Remove(root, block);
            Assert.False(Directory.Exists(root));
            Assert.Equal(block, File.ReadAllText(Path.Join(moved, ".codex", "config.toml")));
        }
        finally { Directory.Move(moved, root); }
    }

    [Fact]
    public void Removal_preserves_later_files_in_new_codex_directory()
    {
        var block = Install();
        var custom = Path.Join(Folder, "custom.txt");
        File.WriteAllText(custom, "user data");
        CodexConfigFile.Remove(root, block);
        Assert.False(File.Exists(Config));
        Assert.Equal("user data", File.ReadAllText(custom));
    }

    [Fact]
    public void Never_write_through_a_linked_directory_or_config()
    {
        if (OperatingSystem.IsWindows()) return; // Creating links may require additional privileges.
        var other = Directory.CreateDirectory(Path.Join(root, "elsewhere")).FullName;
        Directory.CreateSymbolicLink(Folder, other);
        Assert.Throws<AtlasProblem>(() => Install());
        Assert.Empty(Directory.EnumerateFileSystemEntries(other));
        Directory.Delete(Folder);
        Directory.CreateDirectory(Folder);
        var otherFile = Path.Join(other, "user-settings");
        File.WriteAllText(otherFile, "# private");
        File.CreateSymbolicLink(Config, otherFile);
        Assert.Throws<AtlasProblem>(() => Install());
        Assert.Equal("# private", File.ReadAllText(otherFile));
    }
}
