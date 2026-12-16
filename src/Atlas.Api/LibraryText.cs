using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Atlas.Api;

internal static class LibraryText
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal static string Encode<T>(T value) => JsonSerializer.Serialize(value, Json);
    internal static T Decode<T>(string json) => JsonSerializer.Deserialize<T>(json, Json) ?? throw new InvalidDataException();
    internal static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    internal static string Clip(string text, int limit) => text.Length <= limit ? text :
        text[..(char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit)] + "…";

    // Reject credential-shaped input before writing agent-supplied text, including source URLs.
    private static readonly Regex Secrets = new(
        @"atlas_(?:agent|project)_|xox[baprs]-|AKIA[A-Z0-9]{16}|sk-[\w-]{12,}|gh[pousr]_\w{12,}|github_pat_|eyJ[\w-]+\.[\w-]+\.[\w-]+|bearer\s+[\w.+/-]{6,}|-----BEGIN [\w ]*PRIVATE KEY|https?://[^\s/]+@|(?:api[-_ ]?key|password|passwd|client[-_]?secret|authorization|access[-_]?token|refresh[-_]?token|token|secret|signature|sig)[\s""']*[:=]\s*[^,\s}]+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static void Check(string text)
    {
        if (Secrets.IsMatch(text))
            throw AtlasProblem.Invalid("Possible credential detected. Remove keys, tokens and signed URLs before saving.");
    }

    // Portable lessons use repository-relative locations. Check both OS path styles regardless of host.
    private static readonly Regex LocalPath = new(
        @"file:[/\\]|(?:^|[\s""'(`=<>\[{:])(?:[a-z]:[/\\]|\\\\|~[/\\]|/[^\s/])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static void CheckPortable(string? text)
    {
        if (text is null) return;
        Check(text);
        if (LocalPath.IsMatch(text))
            throw AtlasProblem.Invalid("Remove local paths from project expertise. Use repository-relative paths instead.");
    }

    internal static string Required(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > max || value.Contains('\0'))
            throw AtlasProblem.Invalid($"Provide text between 1 and {max} characters.");
        Check(value);
        return value.Trim();
    }
}
