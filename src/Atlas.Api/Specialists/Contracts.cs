using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Atlas.Api.Research;

namespace Atlas.Api.Specialists;

public sealed record Reference(string Title, string Url, string Excerpt, string? OriginalId = null, string? Origin = null);
public sealed record Claim(string Text, int[] SourceIndexes, string Confidence, string? OriginalId = null, string? Kind = null);
public sealed record Contribution(string Kind, string Text, string Provenance, string Limitations, Claim[] Findings, Reference[] Sources);
public sealed record Revision(string SpecialistId, string Name, string Scope, string Instructions, int Version,
    string? Previous, string? Parent, string[] Basis, DateTime Created, string Author, Contribution Added, string[] Parents, string[] ArtifactIds);
public sealed record Snapshot(string Id, Revision Revision);
public sealed record Specialist(string SpecialistId, string Name, int Version, string Current, string? Parent, string Description,
    string? ParentName, int? ParentVersion, string? ParentSpecialistId);

// Only the first turn may explicitly pin an instance. Each turn also records the exact discovery result.
public sealed record TurnRequest(string Text, string IdempotencyKey, string Mode = "auto", string? SessionId = null,
    string[]? Pins = null, string? Specialist = null, string? Provenance = null, string? Limitations = null,
    string? Parent = null, int Seconds = 180, int Depth = 0);
public sealed record Plan(string Text, string Mode, string[] Pins, string[] Basis, string? Target, string? Parent,
    string? Provenance, string? Limitations, string Provider, string Model, int Seconds);
public sealed record Result(string Answer, Snapshot? Published = null, ResearchUsage? Usage = null);
public sealed record Execution(string Id, string SessionId, string Actor, DateTime Created, string Status,
    Plan Plan, Result? Result = null, string? Error = null, string? Progress = null);
public sealed record Lookup(string Task, string[]? Pins = null, int Characters = 6000);
public sealed record Package(string Task, string[] SnapshotIds, string[] EvidenceSnapshotIds, string[] ArtifactIds, string Evidence,
    string Guidance, string Limitations, bool Truncated);
public sealed record Change(string Id, int Version, string Kind, string Excerpt);
public sealed record Inspection(Snapshot Snapshot, Specialist Specialist, string[] Related, string[] History, Change[] Earlier);

internal static class LibraryText
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal static string Encode<T>(T value) => JsonSerializer.Serialize(value, Json);
    internal static T Decode<T>(string json) => JsonSerializer.Deserialize<T>(json, Json) ?? throw new InvalidDataException();
    internal static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    internal static string Clip(string text, int limit) => text.Length <= limit ? text :
        text[..(char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit)] + "…";

    // Reject credential-shaped input before writing any user or provider text, including source URLs.
    private static readonly Regex Secrets = new(
        @"atlas_agent_|xox[baprs]-|AKIA[A-Z0-9]{16}|sk-[\w-]{12,}|gh[pousr]_\w{12,}|github_pat_|eyJ[\w-]+\.[\w-]+\.[\w-]+|bearer\s+[\w.+/-]{6,}|-----BEGIN [\w ]*PRIVATE KEY|https?://[^\s/]+@|(?:api[-_ ]?key|password|passwd|client[-_]?secret|authorization|access[-_]?token|refresh[-_]?token|token|secret|signature|sig)[\s""']*[:=]\s*[^,\s}]+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static void Check(string text)
    {
        if (Secrets.IsMatch(text))
            throw AtlasProblem.Invalid("Possible credential detected. Remove keys, tokens and signed URLs before saving.");
    }

    internal static string Required(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > max || value.Contains('\0'))
            throw AtlasProblem.Invalid($"Provide text between 1 and {max} characters.");
        Check(value);
        return value.Trim();
    }
}
