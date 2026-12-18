using System.ComponentModel;
using System.Diagnostics;

namespace Atlas.Api.Continuity;

/// <summary>Only an explicit owner request may run Git. Passive project capture never invokes this.</summary>
public static class ProjectWorktree
{
    private static readonly StringComparison Comparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static bool SameRepository(string sourceRoot, string root)
    {
        try
        {
            var source = GitBinding.Checkout(GitBinding.ValidateRoot(sourceRoot));
            var target = GitBinding.Checkout(GitBinding.ValidateRoot(root));
            return source.Common.Equals(target.Common, Comparison);
        }
        catch (Exception e) when (e is AtlasProblem or IOException or UnauthorizedAccessException) { return false; }
    }

    public static async Task CreateAsync(string sourceRoot, string root, string revision, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (revision is not { Length: 40 or 64 } || !revision.All(char.IsAsciiHexDigit))
            throw AtlasProblem.Invalid("This checkpoint has no full Git commit ID. Inspect its knowledge without a worktree.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        try
        {
            sourceRoot = GitBinding.ValidateRoot(sourceRoot);
            root = GitBinding.NewWorktreePath(root);
            var source = GitBinding.Checkout(sourceRoot);
            var main = Path.GetDirectoryName(source.Common)!;
            foreach (var ancestor in new[] { sourceRoot, main })
                if (root.StartsWith(ancestor + Path.DirectorySeparatorChar, Comparison))
                    throw AtlasProblem.Invalid("Choose a destination outside the source checkout.");
            var metadata = new DirectoryInfo(Path.Join(source.Common, "worktrees"));
            if (metadata.LinkTarget != null || metadata.Exists && metadata.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw AtlasProblem.Invalid("The repository uses a linked worktree metadata directory.");

            // Keep the user's filters, sparse checkout, fsmonitor, and indexes out of file materialization.
            // The isolated index reads local Git objects only, including during partial-clone failures.
            var temp = Directory.CreateTempSubdirectory("atlas-git-");
            try
            {
                var token = timeout.Token;
                var scratch = temp.FullName;
                var objects = Path.Join(source.Common, "objects");
                var format = revision.Length == 64 ? "sha256" : "sha1";
                await RunAsync(scratch, scratch, null, token, "init", "--quiet", "--template=", "--object-format=" + format);
                if (await RunAsync(scratch, scratch, objects, token, "cat-file", "-t", revision) != "commit")
                    throw AtlasProblem.Invalid("The saved Git object is not a commit.");
                await RunAsync(scratch, scratch, objects, token, "read-tree", revision);

                // Ask Git to register the new checkout. No forced updates, branch creation or source checkout.
                await RunAsync(sourceRoot, scratch, null, token, "worktree", "add", "--detach", "--no-checkout", "--", root, revision);
                var target = GitBinding.Checkout(root);
                if (!target.Common.Equals(source.Common, Comparison) || target.Git.Equals(target.Common, Comparison)
                    || !target.Head.Equals(revision, StringComparison.OrdinalIgnoreCase))
                    throw AtlasProblem.Conflict("Git created an unexpected checkout. Inspect the new worktree before using it.");

                await RunAsync(scratch, scratch, objects, token, "--work-tree=" + root, "checkout-index", "--all", "--index");
                File.Copy(Path.Join(scratch, ".git", "index"), Path.Join(target.Git, "index"), overwrite: false);
            }
            finally { temp.Delete(recursive: true); }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw AtlasProblem.Conflict("Worktree creation timed out. Inspect any partial checkout before retrying.");
        }
        catch (Win32Exception)
        {
            throw AtlasProblem.Conflict(GitRuntime.Unavailable);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw AtlasProblem.Invalid("Use a new absolute local path with an existing parent and no links. Inspect any partial checkout.");
        }
    }

    private static async Task<string> RunAsync(string cwd, string scratch, string? objects, CancellationToken ct, params string[] args)
    {
        var info = new ProcessStartInfo(GitRuntime.Executable)
        {
            WorkingDirectory = cwd, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true
        };
        foreach (var key in info.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)
            || k.StartsWith("ATLAS_", StringComparison.OrdinalIgnoreCase)).ToArray())
            info.Environment.Remove(key);
        GitRuntime.Configure(info);
        info.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        info.Environment["GIT_CONFIG_GLOBAL"] = Path.Join(scratch, "no-config");
        info.Environment["GIT_ALLOW_PROTOCOL"] = "";
        info.Environment["GIT_NO_LAZY_FETCH"] = "1";
        info.Environment["GIT_NO_REPLACE_OBJECTS"] = "1";
        info.Environment["GIT_TERMINAL_PROMPT"] = "0";
        if (objects != null) info.Environment["GIT_OBJECT_DIRECTORY"] = objects;
        foreach (var arg in new[] { "-c", "core.hooksPath=" + Path.Join(scratch, "no-hooks"), "-c", "core.fsmonitor=false" }.Concat(args))
            info.ArgumentList.Add(arg);
        ct.ThrowIfCancellationRequested();
        using var process = Process.Start(info) ?? throw AtlasProblem.Conflict(GitRuntime.Unavailable);
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync(ct);
        var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, ct);
        try
        {
            await process.WaitForExitAsync(ct);
            await errors;
            var value = await output;
            if (process.ExitCode != 0)
                throw AtlasProblem.Conflict("Git could not prepare that local commit. Verify the checkout and local objects, or inspect knowledge only. Check for a partial worktree before retrying.");
            return value.Trim();
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw;
        }
    }
}
