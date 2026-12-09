using System.Text.Json;
using Atlas.Api.Ingestion;
using Atlas.Api.Research;

namespace Atlas.Api.Organization;

public static class OrganizationRules
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public static OrganizationDetail Detail(OrganizationPreview item) => new(item.Id, item.WorkspaceId, item.TargetNodeId,
        item.Status, item.Provider, item.Model, item.StructureVersion, item.CreatedAt, item.UpdatedAt,
        item.Error, item.HistoryId, item.AppliedStructureVersion,
        item.PlanJson is null ? null : JsonSerializer.Deserialize<OrganizationPlan>(item.PlanJson, Json));

    public static OrganizationPlan Validate(OrganizationPlan plan, OrganizationAnalysisInput input)
    {
        if (plan is null || plan.NewNodes is null || plan.Changes is null || plan.Warnings is null)
            throw AtlasProblem.Invalid("The organization plan is incomplete.");
        InputRules.Text(plan.Summary, "Organization summary", 12000, false);
        if (plan.NewNodes.Count > 120 || plan.Changes.Count > input.Nodes.Count || plan.NewNodes.Count + plan.Changes.Count * 2 > 500 || plan.Warnings.Count > 20)
            throw AtlasProblem.Invalid("The organization preview exceeds its bounded change or warning limit.");
        foreach (var warning in plan.Warnings) InputRules.Text(warning, "Organization warning", 2000, false);
        var existing = input.Nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);
        if (!existing.ContainsKey(input.TargetNodeId)) throw AtlasProblem.Invalid("The selected organization root was not supplied.");
        var created = new Dictionary<string, OrganizationNewNode>(StringComparer.Ordinal);
        foreach (var item in plan.NewNodes)
        {
            if (item is null) throw AtlasProblem.Invalid("An organization parent is missing.");
            InputRules.Text(item.Key, "Organization key", 128);
            if (existing.ContainsKey(item.Key) || !created.TryAdd(item.Key, item)) throw AtlasProblem.Invalid("Organization parent keys must be unique and distinct from existing IDs.");
            InputRules.Text(item.Title, "Organization parent title", 160);
            InputRules.Text(item.Question, "Organization parent question", 8000);
            InputRules.Text(item.Rationale, "Organization rationale", 1600, false);
            ConceptTaxonomy.Require(item.Category);
        }
        var changes = new Dictionary<string, OrganizationChange>(StringComparer.Ordinal);
        foreach (var item in plan.Changes)
        {
            if (item is null || !existing.TryGetValue(item.NodeId, out var previous) || !changes.TryAdd(item.NodeId, item))
                throw AtlasProblem.Invalid("Organization changes must reference unique existing IDs in the selected scope.");
            ConceptTaxonomy.Require(item.Category); InputRules.Text(item.Rationale, "Organization rationale", 1600, false);
            if (item.NodeId == input.TargetNodeId)
                throw AtlasProblem.Invalid("Organization preserves its selected root; change categories on its child concepts instead.");
            changes[item.NodeId] = item with { PreviousParentId = previous.ParentId, PreviousCategory = previous.Category };
        }
        var parents = existing.ToDictionary(x => x.Key, x => x.Value.ParentId, StringComparer.Ordinal);
        foreach (var item in created.Values) parents.Add(item.Key, item.ParentRef);
        foreach (var item in changes.Values) parents[item.NodeId] = item.ParentRef;
        foreach (var key in parents.Keys.Where(k => k != input.TargetNodeId))
        {
            var seen = new HashSet<string>(StringComparer.Ordinal); var cursor = key;
            while (cursor != input.TargetNodeId)
            {
                if (!seen.Add(cursor)) throw AtlasProblem.Invalid("The organization preview contains a parent cycle.");
                if (!parents.TryGetValue(cursor, out var parent) || parent is null || !parents.ContainsKey(parent))
                    throw AtlasProblem.Invalid("Every organized topic must remain beneath the selected root.");
                cursor = parent;
            }
        }
        var actual = changes.Values.Where(change => change.ParentRef != change.PreviousParentId || change.Category != change.PreviousCategory).ToArray();
        return plan with { Changes = actual };
    }
}
