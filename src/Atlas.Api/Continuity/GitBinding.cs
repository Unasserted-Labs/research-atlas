namespace Atlas.Api.Continuity;

public sealed record GitState(string? Branch, string? Revision, bool? Dirty);

/// <summary>A binding covers the selected project folder. Only a checkout at that exact path supplies a source revision.</summary>
public static class GitBinding
{
    private static readonly char[] Separators = [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar];
    private static readonly StringComparison Comparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static bool PathError(Exception e) =>
        e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;

    public static string ValidateRoot(string root)
    {
        string path;
        try { path = LocalPath(root); }
        catch (Exception e) when (PathError(e))
        {
            throw AtlasProblem.Invalid("Choose an absolute local project folder outside .git, without parent traversal.");
        }
        if (Path.GetDirectoryName(path) == null)
            throw AtlasProblem.Invalid("Choose a project folder inside the drive.");
        try { CheckAncestors(path); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            throw AtlasProblem.Invalid("The selected project folder does not exist. Choose an existing folder.");
        }
        catch (UnauthorizedAccessException)
        {
            throw AtlasProblem.Invalid("ATLAS cannot access this project folder. Check its permissions.");
        }
        catch (Exception e) when (PathError(e))
        {
            throw AtlasProblem.Invalid("Choose a folder with no symbolic links or junctions in its path.");
        }
        try
        {
            // A missing marker is normal. Never follow a malformed worktree pointer as an ordinary folder.
            if (HasGitMarker(path)) _ = ReadCheckout(path);
        }
        catch (Exception e) when (PathError(e))
        {
            throw AtlasProblem.Invalid("ATLAS could not verify this folder’s .git metadata. Check its permissions and worktree links.");
        }
        return path;
    }

    internal static void EnsureSeparateData(string root, string data)
    {
        static string Prefix(string path) => Path.EndsInDirectorySeparator(path) ? path : path + Path.DirectorySeparatorChar;
        if (Prefix(data).StartsWith(Prefix(root), StringComparison.OrdinalIgnoreCase) ||
            Prefix(root).StartsWith(Prefix(data), StringComparison.OrdinalIgnoreCase))
            throw AtlasProblem.Invalid("Keep the project folder and ATLAS data directory separate.");
    }

    // Only owner setup can import a local clone. Avoid repository discovery above the selected path.
    internal static string ValidateClonePath(string input)
    {
        try
        {
            var path = LocalPath(input);
            CheckAncestors(path);
            if (HasGitMarker(path)) _ = ReadCheckout(path);
            else
            {
                _ = ReadSmall(Path.Join(path, "HEAD"));
                if (!PlainDirectory(new DirectoryInfo(Path.Join(path, "objects")))) throw new IOException();
            }
            return path;
        }
        catch (Exception e) when (PathError(e))
        {
            throw AtlasProblem.Invalid("Choose an absolute path to a trusted local expertise repository or its clone.");
        }
    }

    public static bool Contains(string root, string cwd, IReadOnlySet<string>? registeredRoots = null)
    {
        try
        {
            root = LocalPath(root);
            cwd = LocalPath(cwd);
            var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
            if (!cwd.Equals(root, Comparison) && !cwd.StartsWith(prefix, Comparison)) return false;
            CheckAncestors(root);
            if (HasGitMarker(root)) _ = ReadCheckout(root);
            if (cwd.Equals(root, Comparison)) return true;
            var current = root;
            foreach (var part in cwd[prefix.Length..].Split(Separators))
            {
                current = Path.Join(current, part);
                if (registeredRoots?.Contains(current) == true ||
                    !PlainDirectory(new DirectoryInfo(current)) || HasGitMarker(current)) return false;
            }
            return true;
        }
        catch (Exception e) when (PathError(e)) { return false; }
    }

    internal static bool HasGitMarker(string path)
    {
        try { File.GetAttributes(Path.Join(path, ".git")); return true; }
        catch (FileNotFoundException) { return false; }
    }

    private static string LocalPath(string input)
    {
        if (string.IsNullOrWhiteSpace(input) || input.Length > 4096 || input.Any(char.IsControl) ||
            !Path.IsPathFullyQualified(input) || input.StartsWith("//", StringComparison.Ordinal) ||
            input.StartsWith(@"\\", StringComparison.Ordinal))
            throw new IOException();
        if (OperatingSystem.IsWindows() && (input[1] != ':' || input.AsSpan(2).Contains(':') ||
            new DriveInfo(input[..2]).DriveType == DriveType.Network)) throw new IOException();
        foreach (var part in input.Split(Separators, StringSplitOptions.RemoveEmptyEntries))
            if (part == ".." || part.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
                (OperatingSystem.IsWindows() && (part.EndsWith(' ') || part.EndsWith('.') && part != ".")))
                throw new IOException();
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(input));
        // macOS exposes these system aliases to CLI tools and temporary-directory callers.
        if (OperatingSystem.IsMacOS() && (path.StartsWith("/tmp/", StringComparison.Ordinal) ||
            path.StartsWith("/var/", StringComparison.Ordinal))) path = "/private" + path;
        return path;
    }

    internal static string NewWorktreePath(string root)
    {
        var path = LocalPath(root);
        CheckAncestors(Path.GetDirectoryName(path) ?? throw new IOException());
        // Exists also reports dangling symbolic links on supported platforms.
        if (Path.Exists(path) || new DirectoryInfo(path).LinkTarget != null)
            throw AtlasProblem.Conflict("Choose a new directory. The destination already exists.");
        return path;
    }

    private static bool PlainDirectory(DirectoryInfo dir) =>
        (File.GetAttributes(dir.FullName) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory;

    private static void CheckAncestors(string path)
    {
        // Inspect top down so we do not stat descendants through a link or junction.
        var chain = new Stack<DirectoryInfo>();
        for (var dir = new DirectoryInfo(path); dir != null; dir = dir.Parent) chain.Push(dir);
        foreach (var dir in chain)
            if (!PlainDirectory(dir)) throw new IOException();
    }

    internal static (string Head, string Common, string Git) Checkout(string root)
    {
        CheckAncestors(root);
        return ReadCheckout(root);
    }

    // Only standard Git layouts. A linked worktree must point back to this checkout.
    // The caller must first check the path to root for links.
    private static (string Head, string Common, string Git) ReadCheckout(string root)
    {
        var marker = Path.Join(root, ".git");
        var git = marker;
        var common = marker;
        if (!PlainDirectory(new DirectoryInfo(marker)))
        {
            var pointer = ReadSmall(marker);
            if (!pointer.StartsWith("gitdir: ", StringComparison.Ordinal)) throw new IOException();
            git = ResolvePointer(root, pointer[8..]);
            var worktrees = Directory.GetParent(git);
            if (worktrees?.Name != "worktrees" || worktrees.Parent?.Name != ".git") throw new IOException();
            common = worktrees.Parent.FullName;
            CheckAncestors(git);
            if (!ResolvePointer(git, ReadSmall(Path.Join(git, "gitdir"))).Equals(marker, Comparison) ||
                !ResolvePointer(git, ReadSmall(Path.Join(git, "commondir"))).Equals(common, Comparison))
                throw new IOException();
        }
        if (!PlainDirectory(new DirectoryInfo(Path.Join(common, "objects")))) throw new IOException();
        return (ReadSmall(Path.Join(git, "HEAD")), common, git);
    }

    private static string ResolvePointer(string directory, string value)
    {
        if (value.Length == 0 || value.Any(char.IsControl) || value.StartsWith("//", StringComparison.Ordinal) ||
            value.StartsWith(@"\\", StringComparison.Ordinal)) throw new IOException();
        var path = Path.GetFullPath(value, directory);
        if (path.StartsWith("//", StringComparison.Ordinal) || path.StartsWith(@"\\", StringComparison.Ordinal) ||
            (OperatingSystem.IsWindows() && (path[1] != ':' || new DriveInfo(path[..2]).DriveType == DriveType.Network)))
            throw new IOException();
        return Path.TrimEndingDirectorySeparator(path);
    }

    private static string ReadSmall(string path, int limit = 4096)
    {
        var info = new FileInfo(path);
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint) ||
            info.Length <= 0 || info.Length > limit) throw new IOException();
        using var input = info.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var buffer = new byte[(int)info.Length];
        input.ReadExactly(buffer);
        return System.Text.Encoding.UTF8.GetString(buffer).TrimEnd('\r', '\n');
    }

    private static string? Revision(string text) =>
        text.Length is 40 or 64 && text.All(char.IsAsciiHexDigit) ? text : null;

    // Never run Git or repository-configured filters. Without scanning the checkout, dirty state is unknown.
    public static Task<GitState> ReadAsync(string root, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string? branch = null, revision = null;
        try
        {
            var path = LocalPath(root);
            CheckAncestors(path);
            if (!HasGitMarker(path)) return Task.FromResult(new GitState(null, null, null));
            var (head, common, _) = ReadCheckout(path);
            const string prefix = "ref: refs/heads/";
            if (head.StartsWith(prefix, StringComparison.Ordinal))
            {
                var name = head[prefix.Length..];
                if (name.Length is 0 or > 255 || name.Any(char.IsControl) || name.IndexOfAny(['\\', ':', ' ']) >= 0 ||
                    name.Split('/').Any(part => part.Length == 0 || part.StartsWith('.') || part.EndsWith('.')))
                    throw new IOException();
                branch = name;
                var reference = head[5..];
                var loose = Path.Join(common, reference);
                try
                {
                    CheckAncestors(Path.GetDirectoryName(loose)!);
                    revision = Revision(ReadSmall(loose));
                }
                catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
                {
                    foreach (var line in ReadSmall(Path.Join(common, "packed-refs"), 1024 * 1024).AsSpan().EnumerateLines())
                    {
                        ct.ThrowIfCancellationRequested();
                        var split = line.IndexOf(' ');
                        if (split is 40 or 64 && line[(split + 1)..].SequenceEqual(reference))
                        {
                            revision = Revision(line[..split].ToString());
                            break;
                        }
                    }
                }
            }
            else revision = Revision(head);
        }
        catch (Exception e) when (PathError(e)) { }
        return Task.FromResult(new GitState(branch, revision, null));
    }
}
