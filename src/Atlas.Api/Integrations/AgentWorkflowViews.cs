using System.Text.Json;
using System.Text.Json.Nodes;

namespace Atlas.Api.Integrations;

/// <summary>Compact projections never change the underlying records. Every omitted
/// row or shortened field has an explicit count and a route to the complete record.</summary>
internal sealed class AgentWorkflowView(int characterBudget, string? campaignId, string workspaceId)
{
    private static readonly JsonSerializerOptions Json = AgentActionApplication.Json;
    private readonly Dictionary<string, int> omitted = new(StringComparer.Ordinal);
    private readonly List<object> shortened = [];
    public int Budget { get; } = Math.Clamp(characterBudget, 8000, 48000);

    public string Text(string path, string? value, int budget)
    {
        value ??= "";
        if (JsonSerializer.Serialize(value, Json).Length <= budget) return value;
        var low = 0; var high = Math.Min(value.Length, budget);
        while (low < high)
        {
            var middle = (low + high + 1) / 2;
            if (JsonSerializer.Serialize(value[..middle] + "…", Json).Length <= budget) low = middle;
            else high = middle - 1;
        }
        if (low > 0 && char.IsHighSurrogate(value[low - 1])) low--;
        shortened.Add(new { Path = path, TotalCharacters = value.Length, IncludedCharacters = low });
        return value[..low] + "…";
    }

    public T[] Rows<T>(string path, IEnumerable<T> records, int maximum, int budget)
    {
        // Count list/array projections without materializing every large record;
        // only the selected prefix needs its compact field projections evaluated.
        if (!records.TryGetNonEnumeratedCount(out var total))
        { records = records.ToArray(); total = records.Count(); }
        var selected = new List<T>(); var length = 2;
        foreach (var item in records.Take(maximum))
        {
            var size = JsonSerializer.Serialize(item, Json).Length + 1;
            if (length + size > budget) break;
            selected.Add(item); length += size;
        }
        omitted[path] = total - selected.Count;
        return selected.ToArray();
    }

    public string[] Ids(string path, IEnumerable<string> ids, int maximum = 16) => Rows(path, ids, maximum, 1400);

    public object Expansion(string section, string? recordId = null) => new
    {
        Tool = "perform_atlas_action", Action = campaignId is null ? "campaign.list" : "campaign.get",
        WorkspaceId = workspaceId,
        Arguments = campaignId is null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["id"] = campaignId },
        Section = section, RecordId = recordId,
        Paging = "If the action result is paged, use get_atlas_action with its receipt ID and nextOffset."
    };

    public object Finish(object projection, object minimum)
    {
        var result = JsonSerializer.SerializeToNode(projection, Json)!.AsObject();
        result["workspaceId"] = workspaceId;
        result["coverage"] = JsonSerializer.SerializeToNode(new
        {
            CharacterBudget = Budget, ViewShortened = omitted.Values.Any(n => n > 0) || shortened.Count > 0,
            OmittedRecords = omitted, ShortenedFields = shortened,
            Notice = "Counts describe this compact projection. Original records and evidence remain stored; absence from this view is not absence from Atlas."
        }, Json);
        result["expansion"] = JsonSerializer.SerializeToNode(Expansion(campaignId is null ? "campaigns" : "campaign"), Json);
        var length = result.ToJsonString(Json).Length;
        if (length <= Budget) return result;
        var reduced = JsonSerializer.SerializeToNode(minimum, Json)!.AsObject();
        reduced["workspaceId"] = workspaceId;
        var removed = result.Select(p => p.Key).Where(key => !reduced.ContainsKey(key) && key is not ("coverage" or "expansion")).ToArray();
        reduced["coverage"] = JsonSerializer.SerializeToNode(new
        {
            CharacterBudget = Budget, ViewShortened = true, CompleteProjectionCharacters = length,
            OmittedSections = removed, OmittedRecords = omitted,
            Notice = "The compact projection itself exceeded the context allowance. Read the expansion before relying on omitted evidence, decisions, specifications or criteria. No original text was discarded."
        }, Json);
        reduced["expansion"] = JsonSerializer.SerializeToNode(Expansion(campaignId is null ? "campaigns" : "campaign"), Json);
        return reduced;
    }
}
