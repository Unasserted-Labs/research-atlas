namespace Atlas.Api.Continuity;

/// <summary>
/// Resolve portable file references only against the active checkout. Never retrieve URLs,
/// follow links or open evidence contents. Missing means inaccessible here, not disproved.
/// </summary>
internal static class EvidenceFiles
{
    internal static string[] Missing(string sourceRoot, string[] sources, IReadOnlySet<string>? roots)
    {
        var unavailable = new List<string>();
        foreach (var source in sources.Distinct(StringComparer.Ordinal))
        {
            var path = source.Replace('\\', '/');
            // References may also be prose, URLs or opaque experiment names.
            if (path.Contains(':') || path.StartsWith('/') || !ChangePaths.Candidate(path)) continue;
            if (!Path.HasExtension(path) && (!path.Contains('/') || path.Any(char.IsWhiteSpace))) continue;
            try
            {
                var file = Path.GetFullPath(path, sourceRoot);
                var parent = Path.GetDirectoryName(file);
                if (parent != null && GitBinding.Contains(sourceRoot, parent, roots) &&
                    (File.GetAttributes(file) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0)
                    continue;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // Missing, inaccessible, and unsupported files all require a local recheck.
            }
            unavailable.Add(source);
        }
        return [..unavailable];
    }
}
