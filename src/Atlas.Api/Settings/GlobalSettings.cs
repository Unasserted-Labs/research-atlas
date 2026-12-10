using System.Text.Json;
using Atlas.Api.Providers;
using Atlas.Api.Research;

namespace Atlas.Api.Settings;

public sealed record ResearchPreferences(int ConcurrentAgents = 2, int MaxModelCalls = 96,
    int MaxResearchCalls = 64, int MaxTasks = 48, int MaxDurationMinutes = 180, int RootModelCallLimit = 10000,
    bool EnableModelCallLimit = false, bool EnableResearchCallLimit = false, bool EnableTaskLimit = false,
    bool EnableDurationLimit = false, bool EnableRootCallLimit = false,
    bool StopOnNoProgress = true, int NoProgressRoundLimit = 3);
public sealed record ConversationPreferences(bool WebSearch = true);
public sealed record MemoryPreferences(bool AutomaticSummaries = true, bool AutomaticCompaction = true,
    int SummaryDailyCallLimit = 100, int CompactionThresholdTokens = 24000);
public sealed record ContextPreferences(bool Adaptive = true, int InputTokenLimit = 65536,
    int OutputReserveTokens = 8192, int? ModelContextTokens = null, string? ModelContextModel = null);
public sealed record GlobalPreferences(int Version, ResearchPreferences Research, MemoryPreferences Memory, ContextPreferences Context)
{
    public ConversationPreferences Conversation { get; init; } = new();
}
public sealed record GlobalSettingsChange(int ExpectedVersion, ResearchPreferences? Research = null,
    MemoryPreferences? Memory = null, ContextPreferences? Context = null, ConversationPreferences? Conversation = null);

/// <summary>One owner-controlled, nonsecret configuration for the entire local application.
/// Workspaces and exported research never carry execution permissions or preferences.</summary>
public sealed class GlobalSettingsStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly object sync = new();
    private readonly string path;
    private GlobalPreferences current;
    public event Action? Changed;

    public GlobalSettingsStore(ProviderSettings provider, IConfiguration configuration)
    {
        // Resolve the final host configuration here. ProviderSettings may have
        // been created before a host supplied its application data directory.
        var directory = Path.GetFullPath(configuration["Research:DataPath"] ?? provider.DataDirectory);
        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        path = Path.Combine(directory, "global-settings.json");
        current = new(1, new(ConcurrentAgents: configuration.GetValue("Research:Concurrency", 2),
                RootModelCallLimit: configuration.GetValue("Research:MaxModelCallsPerRootTopic", 10000),
                EnableRootCallLimit: configuration.GetValue("Research:EnableRootCallLimit", configuration["Research:MaxModelCallsPerRootTopic"] is not null)),
            new(AutomaticSummaries: configuration.GetValue("Memory:AutomaticSummaries", true),
                AutomaticCompaction: configuration.GetValue("Memory:AutomaticCompaction", true),
                SummaryDailyCallLimit: configuration.GetValue("Memory:SummaryDailyCallLimit", 100),
                CompactionThresholdTokens: configuration.GetValue("Memory:CompactionThresholdTokens", 24000)),
            new(OutputReserveTokens: configuration.GetValue("Context:OutputReserveTokens", 8192)));
        if (File.Exists(path))
        {
            var original = File.ReadAllText(path);
            current = JsonSerializer.Deserialize<GlobalPreferences>(original, Json)
                ?? throw new InvalidDataException("Global Atlas settings could not be read.");
            // An existing installation already chose these ceilings. A software
            // upgrade must not silently turn them off. New installations opt in.
            using var document = JsonDocument.Parse(original);
            if (document.RootElement.TryGetProperty("research", out var research)
                && !research.TryGetProperty("enableModelCallLimit", out _))
                current = current with { Research = current.Research with {
                    EnableModelCallLimit = true, EnableResearchCallLimit = true,
                    EnableTaskLimit = true, EnableDurationLimit = true, EnableRootCallLimit = true } };
        }
        Validate(current);
    }

    public GlobalPreferences Current { get { lock (sync) return current; } }
    public GlobalPreferences Update(GlobalSettingsChange change, string model, bool delegated = false)
    {
        GlobalPreferences saved;
        lock (sync)
        {
            if (change.ExpectedVersion != current.Version)
                throw AtlasProblem.Conflict("Settings changed in another window. Reload global Settings before saving.");
            if (delegated) RequireOwnerCeilings(current, change);
            var context = change.Context ?? current.Context;
            if (change.Context is not null)
            {
                // A Save of unrelated preferences must not transfer a capacity
                // declared for an earlier model onto a newly selected model.
                var changedCapacity = context.ModelContextTokens != current.Context.ModelContextTokens
                    || context.ModelContextModel != current.Context.ModelContextModel;
                context = context with { ModelContextModel = !context.ModelContextTokens.HasValue ? null
                    : changedCapacity ? model : current.Context.ModelContextModel };
            }
            saved = new(current.Version + 1, change.Research ?? current.Research, change.Memory ?? current.Memory, context)
                { Conversation = change.Conversation ?? current.Conversation };
            Validate(saved);
            ProviderSettings.WritePrivate(path, JsonSerializer.Serialize(saved, Json));
            current = saved;
        }
        Changed?.Invoke();
        return saved;
    }

    private static void Validate(GlobalPreferences value)
    {
        if (value.Version < 1 || value.Research is null || value.Memory is null || value.Context is null || value.Conversation is null)
            throw AtlasProblem.Invalid("Global settings must include research, memory and context preferences.");
        var r = value.Research; var m = value.Memory; var c = value.Context;
        if (r.ConcurrentAgents is < 1 or > 8 || r.MaxModelCalls is < 3 or > 1000 || r.MaxResearchCalls is < 1 or > 998
            || r.MaxResearchCalls > r.MaxModelCalls - 2 || r.MaxTasks is < 1 or > 1000 || r.MaxDurationMinutes is < 1 or > 1440
            || r.RootModelCallLimit is < 1 or > 1000000 || r.NoProgressRoundLimit is < 1 or > 20)
            throw AtlasProblem.Invalid("Research settings require 1–8 concurrent agents, 3–1,000 model calls, at least two calls outside the research allowance, 1–1,000 tasks, 1–1,440 active minutes and a positive root emergency ceiling.");
        if (m.SummaryDailyCallLimit is < 1 or > 5000 || m.CompactionThresholdTokens is < 2000 or > 262144)
            throw AtlasProblem.Invalid("Choose 1–5,000 summary calls per UTC day and a compaction threshold of 2,000–262,144 estimated tokens.");
        if (c.InputTokenLimit is < 12288 or > 262144 || c.OutputReserveTokens is < 1024 or > 32768
            || c.ModelContextTokens is not null && (c.ModelContextTokens is < 16384 or > 2000000 || c.ModelContextTokens - c.OutputReserveTokens < 12288)
            || c.ModelContextModel?.Length > 150 || c.ModelContextModel?.Any(char.IsControl) == true)
            throw AtlasProblem.Invalid("Choose an input allowance of 12,288–262,144 and output reserve of 1,024–32,768 estimated tokens. A configured model window must leave at least 12,288 input tokens.");
    }

    private static void RequireOwnerCeilings(GlobalPreferences current, GlobalSettingsChange change)
    {
        var old = current.Research; var next = change.Research ?? old;
        static bool Raised(bool enabled, int limit, bool nextEnabled, int nextLimit) => enabled && (!nextEnabled || nextLimit > limit);
        if (Raised(old.EnableModelCallLimit, old.MaxModelCalls, next.EnableModelCallLimit, next.MaxModelCalls)
            || Raised(old.EnableResearchCallLimit, old.MaxResearchCalls, next.EnableResearchCallLimit, next.MaxResearchCalls)
            || Raised(old.EnableTaskLimit, old.MaxTasks, next.EnableTaskLimit, next.MaxTasks)
            || Raised(old.EnableDurationLimit, old.MaxDurationMinutes, next.EnableDurationLimit, next.MaxDurationMinutes)
            || Raised(old.EnableRootCallLimit, old.RootModelCallLimit, next.EnableRootCallLimit, next.RootModelCallLimit)
            || (change.Memory?.SummaryDailyCallLimit ?? current.Memory.SummaryDailyCallLimit) > current.Memory.SummaryDailyCallLimit)
            throw new AtlasProblem(403, "Owner approval required", "Only the owner can raise or disable an existing global execution ceiling in Settings. Delegated agents can keep or tighten it, and can resume research within the allowance.");
    }
}
