using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace Atlas.Api.Continuity;

/// <summary>Protect only this folder's local Codex file. Never stage files or change the shared .gitignore.</summary>
internal sealed class CodexExclusion(string top, string git, string common, string relative, string id, string scratch)
{
    internal const string TrackedMessage = "Git tracks or has staged .codex/config.toml. ATLAS left it unchanged. Local exclusions cannot hide tracked changes. Keep team settings in Git and review any existing ATLAS entries before committing.";
    private static AtlasProblem Unsafe() => AtlasProblem.Conflict(
        "Cannot verify local Git protection for .codex/config.toml. Check the checkout, index and permissions on info/exclude.");
    private static bool FileError(Exception e) => e is IOException or UnauthorizedAccessException or DecoderFallbackException;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly string info = Path.Combine(common, "info");
    private string FilePath => Path.Combine(info, "exclude");
    private string Marker => "# ATLAS Codex " + id;
    private string Pattern => "/" + relative.Replace("\\", "\\\\").Replace("*", "\\*").Replace("?", "\\?").Replace("[", "\\[").Replace("]", "\\]");

    internal static CodexExclusion? Find(string root, string id, string scratch)
    {
        try
        {
            root = GitBinding.ValidateRoot(root);
            // Only exclusion checks look above a nested project. Its credential and history stay scoped to root.
            for (var dir = new DirectoryInfo(root); dir != null; dir = dir.Parent)
            {
                if (!GitBinding.HasGitMarker(dir.FullName)) continue;
                var (_, common, git) = GitBinding.Checkout(dir.FullName);
                var path = Path.GetRelativePath(dir.FullName, Path.Join(root, ".codex", "config.toml"));
                return new(dir.FullName, git, common, path.Replace(Path.DirectorySeparatorChar, '/'), id, scratch);
            }
            return null;
        }
        catch (Exception e) when (FileError(e)) { throw Unsafe(); }
    }

    private int Query(params string[] args)
    {
        var start = GitRuntime.Local(top, scratch, null, "--git-dir=" + git, "--work-tree=" + top, "--no-optional-locks");
        foreach (var arg in args) start.ArgumentList.Add(arg);
        try
        {
            using var process = Process.Start(start) ?? throw Unsafe();
            process.StandardInput.Close();
            var output = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
            if (!process.WaitForExit(5000))
            {
                process.Kill(entireProcessTree: true);
                throw Unsafe();
            }
            Task.WhenAll(output, errors).GetAwaiter().GetResult();
            return process.ExitCode is 0 or 1 ? process.ExitCode : throw Unsafe();
        }
        catch (Win32Exception) { throw AtlasProblem.Conflict(GitRuntime.Unavailable); }
        catch (Exception e) when (FileError(e)) { throw Unsafe(); }
    }

    internal bool Tracked()
    {
        var pathspec = (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? ":(icase,literal)" : ":(literal)") + relative;
        // Include staged additions, conflicts, sparse entries and staged deletions.
        return Query("ls-files", "--cached", "--error-unmatch", "--", pathspec) == 0 ||
            Query("diff", "--cached", "--quiet", "--no-ext-diff", "--no-renames", "--", pathspec) == 1;
    }

    internal bool Ignored() => Query("check-ignore", "-q", "--", relative) == 0;

    private string? Read()
    {
        try
        {
            if ((File.GetAttributes(info) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory ||
                (File.GetAttributes(FilePath) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
                new FileInfo(FilePath).Length > 1024 * 1024) throw Unsafe();
            return Utf8.GetString(File.ReadAllBytes(FilePath));
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
        catch (Exception e) when (FileError(e)) { throw Unsafe(); }
    }

    private void Write(string? before, string? after)
    {
        var temp = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(info);
            if (Read() != before) throw Unsafe();
            if (after == null) { File.Delete(FilePath); return; }
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(Utf8.GetBytes(after));
                stream.Flush(true);
            }
            if (before != null && !OperatingSystem.IsWindows()) File.SetUnixFileMode(temp, File.GetUnixFileMode(FilePath));
            if (Read() != before) throw Unsafe();
            File.Move(temp, FilePath, overwrite: before != null);
        }
        catch (Exception e) when (FileError(e)) { throw Unsafe(); }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private bool HasSharedRule(string text)
    {
        var marker = false;
        foreach (var line in text.AsSpan().EnumerateLines())
        {
            if (marker && line.SequenceEqual(Pattern)) return true;
            marker = line.StartsWith("# ATLAS Codex ", StringComparison.Ordinal);
        }
        return false;
    }

    // Keep independent ownership for linked worktrees sharing an info directory.
    internal bool Protect()
    {
        var before = Read();
        var text = before ?? "";
        var ignored = Ignored();
        if (text.Contains(Marker))
        {
            if (!ignored) throw Unsafe();
            return false;
        }
        if (ignored && !HasSharedRule(text)) return false;
        var newline = text.Contains("\r\n") ? "\r\n" : "\n";
        var joined = text.Length > 0 && !text.EndsWith('\n');
        var suffix = before == null ? " created" : joined ? " joined" : "";
        var after = text + (joined ? newline : "") + Marker + suffix + newline + Pattern + newline;
        Write(before, after);
        try
        {
            // A higher-priority negation in .gitignore can override info/exclude.
            if (!Ignored()) throw AtlasProblem.Conflict("Git still includes .codex/config.toml. Check for an overriding .gitignore rule.");
            return true;
        }
        catch { Write(after, before); throw; }
    }

    internal void Remove()
    {
        if (Read() is not { } text) return;
        foreach (var newline in new[] { "\n", "\r\n" })
        foreach (var suffix in new[] { "", " created", " joined" })
        {
            var block = Marker + suffix + newline + Pattern + newline;
            var at = text.IndexOf(block, StringComparison.Ordinal);
            if (at < 0 || at > 0 && text[at - 1] != '\n') continue;
            var after = text.Remove(at, block.Length);
            if (suffix == " joined" && at == after.Length && after.EndsWith(newline, StringComparison.Ordinal))
                after = after[..^newline.Length];
            Write(text, after.Length == 0 && suffix == " created" ? null : after);
            return;
        }
    }
}
