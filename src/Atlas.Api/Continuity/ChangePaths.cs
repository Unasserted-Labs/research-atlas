using System.Text.RegularExpressions;

namespace Atlas.Api.Continuity;

public static class ChangePaths
{
    internal const int Limit = 32;
    private static readonly Regex Sensitive = new(
        @"(?:^|[/._ -])(?:credentials?|secrets?|tokens?|passwords?|passwd|api[-_]?key|private[-_]?key|id_rsa|id_ed25519)(?:[/._ -]|$)|\.(?:pfx|p12|pem|key|jks|kdbx|env)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    // Treat the hook as untrusted. Revalidate each path against the authorized project folder before offering a checkpoint reminder.
    public static string[] Relative(string root, string cwd, string[]? paths, IReadOnlySet<string>? registeredRoots = null)
    {
        if (paths is not { Length: > 0 } || !GitBinding.Contains(root, cwd, registeredRoots)) return [];
        HashSet<string> result = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var path in paths.Take(Limit))
        {
            if (!Candidate(path)) continue;
            try
            {
                var file = Path.GetFullPath(path, cwd);
                if (Path.GetDirectoryName(file) is not { } parent || !GitBinding.Contains(root, parent, registeredRoots)) continue;
                var relative = Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/');
                if (relative.Length > 512 || !Candidate(relative)) continue;
                try
                {
                    if ((File.GetAttributes(file) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) continue;
                }
                catch (FileNotFoundException) { } // Deleted or moved by the same patch.
                result.Add(relative);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        }
        return [..result.Order(StringComparer.Ordinal)];
    }

    internal static bool Candidate(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 4096 || path.Any(char.IsControl) ||
            !OperatingSystem.IsWindows() && path.Contains('\\')) return false;
        var normalized = path.Replace('\\', '/');
        if (normalized.StartsWith("//", StringComparison.Ordinal) ||
            Path.IsPathRooted(path) && !Path.IsPathFullyQualified(path)) return false;
        var local = normalized[(Path.GetPathRoot(path)?.Length ?? 0)..];
        if (local.IndexOfAny([':', '*', '?', '"', '<', '>', '|']) >= 0 || Sensitive.IsMatch(normalized)) return false;
        foreach (var part in local.Split('/'))
        {
            if (part == ".") continue;
            if (part.Length == 0 || part.StartsWith('.') || part.EndsWith('.') || part.Trim() != part) return false;
            if (OperatingSystem.IsWindows() && Regex.IsMatch(part, @"^(?:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\.|$)",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return false;
        }
        try { LibraryText.Check(path); return true; }
        catch (AtlasProblem) { return false; }
    }
}
