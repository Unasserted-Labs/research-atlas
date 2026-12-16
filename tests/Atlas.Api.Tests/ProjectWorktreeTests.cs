using System.Diagnostics;
using Atlas.Api.Continuity;

namespace Atlas.Api.Tests;

public sealed partial class ProjectWorktreeTests : IDisposable
{
    private readonly string temp = Directory.CreateTempSubdirectory().FullName;
    private string Source => Path.Join(temp, "active repo");
    private string Target => Path.Join(temp, "earlier revision");

    private static string Git(string root, params string[] args)
    {
        var info = new ProcessStartInfo("git")
        {
            WorkingDirectory = root, UseShellExecute = false,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var key in info.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
            info.Environment.Remove(key);
        info.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        info.Environment["GIT_CONFIG_GLOBAL"] = Path.Join(root, ".absent");
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEnd().Trim();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
        return output;
    }

    private string Commit(string format = "sha1")
    {
        Directory.CreateDirectory(Source);
        Git(Source, "init", "--template=", "--object-format=" + format);
        File.WriteAllText(Path.Join(Source, "solver"), "initial");
        File.WriteAllText(Path.Join(Source, ".gitattributes"), "solver filter=custom\n");
        Git(Source, "add", ".");
        Git(Source, "-c", "user.name=Atlas", "-c", "user.email=test@example.org", "commit", "-m", "baseline");
        return Git(Source, "rev-parse", "HEAD");
    }

    [Theory]
    [InlineData("sha1")]
    [InlineData("sha256")]
    public async Task Materializes_exact_commit_in_separate_detached_checkout_without_filters(string format)
    {
        var first = Commit(format);
        File.WriteAllText(Path.Join(Source, "solver"), "second");
        Git(Source, "-c", "user.name=Atlas", "-c", "user.email=test@example.org", "commit", "-am", "second");
        var later = Git(Source, "rev-parse", "HEAD");
        File.WriteAllText(Path.Join(Source, "solver"), "staged");
        Git(Source, "add", "solver");
        File.WriteAllText(Path.Join(Source, "solver"), "dirty");
        Git(Source, "config", "filter.custom.smudge", "echo transformed");
        if (!OperatingSystem.IsWindows())
        {
            var hooks = Directory.CreateDirectory(Path.Join(Source, ".git", "hooks"));
            var hook = Path.Join(hooks.FullName, "post-checkout");
            File.WriteAllText(hook, "#!/bin/sh\necho fired > hook-was-here\n");
            File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }

        await ProjectWorktree.CreateAsync(Source, Target, first, default);

        Assert.True(ProjectWorktree.SameRepository(Source, Target));
        Assert.False(GitBinding.Contains(Source, Target));
        Assert.Equal(new GitState(null, first, null), await GitBinding.ReadAsync(Target, default));
        Assert.Equal("initial", File.ReadAllText(Path.Join(Target, "solver")));
        Assert.Equal("", Git(Target, "status", "--porcelain"));
        Assert.Equal(later, Git(Source, "rev-parse", "HEAD"));
        Assert.Equal("staged", Git(Source, "show", ":solver"));
        Assert.Equal("dirty", File.ReadAllText(Path.Join(Source, "solver")));
        Assert.False(File.Exists(Path.Join(Target, "hook-was-here")));
        Assert.False(File.Exists(Path.Join(Source, "hook-was-here")));
    }

    [Fact]
    public async Task Refuses_existing_nested_relative_and_unrelated_paths()
    {
        var first = Commit();
        Directory.CreateDirectory(Target);
        await Assert.ThrowsAsync<AtlasProblem>(() => ProjectWorktree.CreateAsync(Source, Target, first, default));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Target));
        Git(Target, "init", "--template=");
        Assert.False(ProjectWorktree.SameRepository(Source, Target));
        foreach (var path in new[] { Source, "relative", Path.Join(Source, "nested"), Path.Join(Source, ".git", "metadata") })
            await Assert.ThrowsAsync<AtlasProblem>(() => ProjectWorktree.CreateAsync(Source, path, first, default));
        if (OperatingSystem.IsWindows()) return;
        var alias = Path.Join(temp, "alias");
        Directory.CreateSymbolicLink(alias, Target);
        await Assert.ThrowsAsync<AtlasProblem>(() => ProjectWorktree.CreateAsync(Source, Path.Join(alias, "child"), first, default));
        Assert.False(Directory.Exists(Path.Join(Target, "child")));
    }

    [Fact]
    public async Task Does_not_substitute_an_available_branch_or_other_object_for_a_missing_commit()
    {
        var first = Commit();
        var blob = Git(Source, "rev-parse", "HEAD:solver");
        foreach (var revision in new[] { "", "HEAD", first[..12], "--help", new string('f', 40), blob })
        {
            await Assert.ThrowsAsync<AtlasProblem>(() => ProjectWorktree.CreateAsync(Source, Target, revision, default));
            Assert.False(Directory.Exists(Target));
        }
    }

    public void Dispose()
    {
        var objects = Path.Join(Source, ".git", "objects");
        if (OperatingSystem.IsWindows() && Directory.Exists(objects))
            foreach (var file in Directory.EnumerateFiles(objects, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(temp, recursive: true);
    }
}
