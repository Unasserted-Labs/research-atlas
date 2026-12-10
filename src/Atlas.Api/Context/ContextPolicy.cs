using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Atlas.Api.Research;

namespace Atlas.Api.Context;

/// <summary>Storage limits are independent from the estimated context allowance. No tokenizer
/// or undocumented provider context window is assumed by this local policy.</summary>
public sealed class ContextPolicy(IConfiguration configuration, IResearchEngine engine, Atlas.Api.Settings.GlobalSettingsStore? global = null)
{
    public const int MaxMessageCharacters = 100_000;
    public const int MaxAttachmentBytes = 1024 * 1024;
    public const int MaxAttachments = 4;
    public const int SystemReserveTokens = 4096;
    public const int ToolReserveTokens = 4096;
    public const string EstimateNotice = "Token counts are estimates (UTF-8 bytes ÷ 3), not provider tokenization. The full original text is retained. Provider usage is shown when reported.";
    // Used only for JSON model input, never embedded into an HTML document. Avoid turning
    // Unicode and code punctuation into repeated escape sequences before the model sees it.
    internal static readonly JsonSerializerOptions PromptJson = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    public int OutputReserveTokens => global?.Current.Context.OutputReserveTokens ?? Math.Clamp(configuration.GetValue("Context:OutputReserveTokens", 8192), 1024, 32768);
    public int? ModelContextTokens
    {
        get
        {
            var model = engine.Info.Model;
            var preference = global?.Current.Context;
            if (preference?.ModelContextTokens is { } declared && string.Equals(preference.ModelContextModel, model, StringComparison.Ordinal)) return declared;
            var entry = configuration.GetSection("Context:ModelContextTokens").GetChildren()
                .FirstOrDefault(x => string.Equals(x.Key, model, StringComparison.Ordinal));
            var configured = entry?.Get<int?>() ?? configuration.GetValue<int?>("Context:DefaultModelContextTokens");
            return configured is >= 16_384 and <= 2_000_000 ? configured : null;
        }
    }

    public ContextProfiles Profiles()
    {
        var max = ModelContextTokens;
        var limit = max.HasValue ? max.Value - OutputReserveTokens : int.MaxValue;
        var preferences = global?.Current.Context;
        var automatic = Math.Min(262_144, max.HasValue && (preferences?.Adaptive ?? true) ? limit : Math.Min(limit, preferences?.InputTokenLimit ?? 65_536));
        ContextProfile Profile(string id, string label, int value) => new(id, label, Math.Min(value, limit), limit >= 12_288,
            max.HasValue ? $"At most {Math.Min(value, limit):N0} estimated input tokens, within the configured {max:N0}-token model window."
                : $"At most {value:N0} estimated input tokens. The selected model's context window has not been configured; this is an application allowance, not a provider capability guarantee.");
        return new([new("auto", "Automatic", automatic, automatic >= 12_288,
                    max.HasValue ? "Uses global context settings and the configured capacity for this selected model, reserving output space."
                        : "Uses the global input allowance because this model's capacity is not configured. Counts remain estimates; no unsupported capacity is assumed."),
                Profile("economy", "Economy", 16_384), Profile("balanced", "Balanced", 32_768), Profile("extended", "Extended", 65_536),
                new("maximum", "Maximum", max.HasValue ? Math.Min(262_144, limit) : 0, max.HasValue && limit >= 12_288,
                    max.HasValue ? "Uses the configured model window, reserving output capacity. Application input ceiling: 262,144 estimated tokens."
                        : "Unavailable until the selected model's context window is configured on the server.")],
            engine.Info.Model, max, OutputReserveTokens, EstimateNotice, MaxMessageCharacters, MaxAttachmentBytes, MaxAttachments);
    }

    public ContextProfile RequireProfile(string? value)
    {
        var id = ProfileId(value);
        var profile = Profiles().Profiles.Single(x => x.Id == id);
        if (!profile.Available) throw AtlasProblem.Invalid(profile.Detail);
        return profile;
    }
    public string DefaultProfileId() => global is null ? "balanced" : "auto";
    public void RequireObjectiveFits(string objective, string instructions, string? profileId)
    {
        var profile = RequireProfile(profileId);
        var fixedTokens = EstimateTokens(JsonSerializer.Serialize(new { Objective = objective, Instructions = instructions }, PromptJson))
            + SystemReserveTokens + ToolReserveTokens + 2048;
        if (fixedTokens > profile.InputTokenBudget)
            throw AtlasProblem.Invalid("The complete objective and required instructions do not fit the current context allowance. Review the model capacity and input allowance in global Settings, or attach/import supporting documents. No part of the objective was removed and no model call was started.");
    }
    public static string ProfileId(string? value)
    {
        var id = value?.Trim().ToLowerInvariant() ?? "balanced";
        if (id is not ("auto" or "economy" or "balanced" or "extended" or "maximum"))
            throw AtlasProblem.Invalid("Choose automatic context from global Settings or a supported legacy context profile.");
        return id;
    }
    public static int EstimateTokens(string? text) => string.IsNullOrEmpty(text) ? 0 : checked((Encoding.UTF8.GetByteCount(text) + 2) / 3);
    // A structured campaign payload becomes a JSON string in Responses input.content.
    // Account for that outer escaping as well as the inner structured value, matching
    // the conservative serialized-request guard at the actual provider boundary.
    internal static int EstimateStructuredPromptTokens(object value) => EstimateTokens(
        JsonSerializer.Serialize(JsonSerializer.Serialize(value, PromptJson), PromptJson));
    public static string Message(string? text)
    {
        // Whitespace, indentation and trailing newlines may be meaningful research material.
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaxMessageCharacters)
            throw AtlasProblem.Invalid($"A message or research objective must contain 1–{MaxMessageCharacters:N0} characters. Attach longer text as a document; nothing will be silently cut off.");
        return text;
    }
    public static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public static IReadOnlyList<ChatAttachment> ValidateAttachments(IReadOnlyList<ChatAttachmentInput>? inputs)
    {
        if (inputs is null) return [];
        if (inputs.Count > MaxAttachments) throw AtlasProblem.Invalid($"Attach at most {MaxAttachments} documents to a message.");
        var result = new List<ChatAttachment>();
        var encoding = new UTF8Encoding(false, true);
        foreach (var input in inputs)
        {
            if (input is null) throw AtlasProblem.Invalid("An attachment is missing its file name and text.");
            var name = InputRules.Text(input.FileName, "Attachment file name", 200);
            if (name.Any(char.IsControl) || name.Contains('/') || name.Contains('\\')) throw AtlasProblem.Invalid("Use a file name without folder paths or control characters.");
            var extension = Path.GetExtension(name).ToLowerInvariant();
            var media = extension switch { ".md" or ".markdown" => "text/markdown", ".txt" => "text/plain", ".json" => "application/json", _ => "" };
            if (media.Length == 0) throw AtlasProblem.Invalid("Attach a Markdown (.md), plain text (.txt), or JSON (.json) document.");
            if (input.MediaType is not null && input.MediaType.Split(';')[0].Trim() is { } supplied && supplied.Length > 0
                && supplied != media && supplied != "text/plain")
                throw AtlasProblem.Invalid("The attachment's type does not match its file name.");
            if (input.Content is null || input.Content.Contains('\0')) throw AtlasProblem.Invalid("Attachments must contain UTF-8 text without binary NUL characters.");
            int bytes;
            try { bytes = encoding.GetByteCount(input.Content); }
            catch (EncoderFallbackException) { throw AtlasProblem.Invalid("An attachment contains invalid Unicode text. Save it as UTF-8 and attach it again."); }
            if (bytes > MaxAttachmentBytes) throw new AtlasProblem(413, "Attachment too large", "Each chat document may contain at most 1 MiB of UTF-8 text. Split this document or import the research separately.");
            result.Add(new() { FileName = name, Content = input.Content, MediaType = media, ByteCount = bytes, CharacterCount = input.Content.Length, Sha256 = Hash(input.Content) });
        }
        return result;
    }
}
