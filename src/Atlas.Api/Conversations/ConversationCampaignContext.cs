using System.Text;
using Atlas.Api.Campaigns;
using Atlas.Api.Data;
using Atlas.Api.Research;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Api.Conversations;

/// <summary>Saved campaign state for explanation-only conversations; never grants research permission.</summary>
public static class ConversationCampaignContext
{
    public sealed record Result(string Text, string[] ScopeIds, bool Truncated);

    public static IQueryable<ResearchCampaign> Associated(AtlasDb db, Conversation conversation) =>
        db.Set<ResearchCampaign>().Where(c => c.WorkspaceId == conversation.WorkspaceId
            && (c.ConversationId == conversation.Id
                || db.Set<CampaignConversationLink>().Any(l => l.CampaignId == c.Id && l.ConversationId == conversation.Id)
                || db.Set<CampaignScope>().Any(s => s.CampaignId == c.Id && s.DiscussionConversationId == conversation.Id)));

    public static Task<bool> IsDiscussionAsync(AtlasDb db, Conversation conversation, CancellationToken ct) =>
        Associated(db, conversation).AnyAsync(ct);

    public static async Task GuardChangesAsync(AtlasDb db, Conversation conversation, string[]? roots, bool archive, CancellationToken ct)
    {
        var changesScope = roots is not null && !roots.SequenceEqual(conversation.ScopeNodeIds);
        if ((changesScope || archive && conversation.ArchivedAt is null)
            && await Associated(db, conversation).AnyAsync(c => c.Status == "queued" || c.Status == "running", ct))
            throw AtlasProblem.Conflict("Pause the linked research campaign before changing this conversation's knowledge scope or archiving it. Chat mode does not pause research.");
        if (!changesScope) return;
        var anchors = await db.Set<CampaignScope>().Where(s => s.DiscussionConversationId == conversation.Id
            && Associated(db, conversation).Any(c => c.Id == s.CampaignId)).Select(s => s.NodeId).ToListAsync(ct);
        if (anchors.Count == 0) return;
        var nodes = await db.Nodes.AsNoTracking().Where(n => n.WorkspaceId == conversation.WorkspaceId && n.ArchivedAt == null).ToListAsync(ct);
        var permitted = roots!.SelectMany(root => ContextBuilder.Descendants(nodes, root)).Select(n => n.Id).ToHashSet();
        if (anchors.Any(id => !permitted.Contains(id)))
            throw AtlasProblem.Invalid("Keep the research area inside its discussion's knowledge scope. Use a separate chat to discuss other topics.");
    }

    public static async Task<string[]> ValidateReferencesAsync(AtlasDb db, Conversation conversation,
        ScopeContext context, IReadOnlyList<string>? requested, CancellationToken ct)
    {
        var supplied = context.AllowedCampaignScopeIds.ToHashSet();
        var ids = (requested ?? []).Where(supplied.Contains).Distinct().Take(20).ToArray();
        if (ids.Length == 0) return [];
        return await db.Set<CampaignScope>().Where(s => ids.Contains(s.Id) && context.NodeIds.Contains(s.NodeId)
            && Associated(db, conversation).Any(c => c.Id == s.CampaignId
                && (s.ObjectiveVersion == c.Version || s.DiscussionConversationId == conversation.Id)))
            .Select(s => s.Id).ToArrayAsync(ct);
    }

    public static async Task<Result> BuildAsync(AtlasDb db, Conversation conversation, string[] nodeIds,
        int characterBudget, CancellationToken ct)
    {
        var campaigns = await Associated(db, conversation).AsNoTracking()
            .OrderByDescending(c => c.UpdatedAt).ThenBy(c => c.Id).Take(5).ToListAsync(ct);
        if (campaigns.Count == 0) return new("", [], false);
        var truncated = campaigns.Count > 4;
        campaigns = campaigns.Take(4).ToList();
        var text = new StringBuilder("SAVED CAMPAIGN STATE (read-only)\nThis conversation explains saved research. Use explicit campaign controls to start, pause, resume, redirect, or decide scope approvals. Chat messages do not authorize research.\n");
        var allowed = new List<string>();
        var campaignBudget = Math.Max(0, (characterBudget - text.Length - 160) / campaigns.Count);
        foreach (var campaign in campaigns)
        {
            var areas = await db.Set<CampaignScope>().AsNoTracking().Where(s => s.CampaignId == campaign.Id && nodeIds.Contains(s.NodeId)
                    && (s.ObjectiveVersion == campaign.Version || s.DiscussionConversationId == conversation.Id))
                .OrderBy(s => s.DiscussionConversationId == conversation.Id ? 0 : s.Status == "pending" ? 1 : s.Status == "deferred" ? 2 : 3)
                .ThenBy(s => s.CreatedAt).Take(21).ToListAsync(ct);
            if (areas.Count > 8) truncated = true;
            var hasWholeCampaign = nodeIds.Contains(campaign.ScopeNodeId);
            var header = new StringBuilder($"CAMPAIGN [{campaign.Id}]\nStatus: {campaign.Status}; phase: {campaign.Phase}; objective version: {campaign.Version}; updated at {campaign.UpdatedAt:O}\nObjective: {Bound(campaign.Objective, 1400)}\n");
            header.AppendLine($"Progress: {campaign.TasksCompleted} completed tasks; model calls {campaign.ModelCallsUsed}/{campaign.MaxModelCalls}; research calls {campaign.ResearchCallsUsed}/{campaign.MaxResearchCalls}.");
            if (hasWholeCampaign)
            {
                header.AppendLine($"Summary: {Bound(campaign.Summary, 1400)}\nConclusion: {Bound(campaign.Conclusion, 1400)}\nPrototype brief: {Bound(campaign.PrototypeBrief, 1800)}");
                header.AppendLine("Open questions: " + string.Join(" | ", campaign.OpenQuestions.Take(6).Select(q => Bound(q, 350))));
            }
            else header.AppendLine("The campaign covers broader knowledge than this chat. Its whole-campaign synthesis is omitted; only this area's records are supplied below.");
            if (!string.IsNullOrWhiteSpace(campaign.Error)) header.AppendLine("Stopped reason: " + Bound(campaign.Error, 400));
            var headerBudget = areas.Count == 0 ? campaignBudget : campaignBudget * 2 / 5;
            var headerText = header.ToString();
            if (headerText.Length > headerBudget) { headerText = Bound(headerText, headerBudget); truncated = true; }
            text.AppendLine(headerText);
            var remaining = campaignBudget - headerText.Length - 1;
            var included = areas.Take(8).ToArray();
            var areaBudget = included.Length == 0 ? 0 : remaining / included.Length;
            foreach (var area in included)
            {
                // Keep the full identity/status prefix intact before exposing a clickable reference.
                var prefix = $"CAMPAIGN SCOPE [{area.Id}] {Bound(area.Title, 160)}\nStatus: {area.Status}; requested at {area.CreatedAt:O}; campaign [{campaign.Id}]; objective version {area.ObjectiveVersion}\n";
                if (prefix.Length + 80 > areaBudget) { truncated = true; continue; }
                var detail = $"Question: {Bound(area.Question, 650)}\nWhy: {Bound(area.Description, 600)}\nExpected outcome: {Bound(area.ExpectedOutcome, 500)}\nBoundaries: {Bound(area.Boundaries, 650)}\nRoutine task allowance: {area.TasksStarted}/{area.MaxTasks}; decided at: {area.DecidedAt?.ToString("O") ?? "not decided"}\n";
                detail += "Planned investigations: " + string.Join(" | ", area.TaskQuestions.Take(3).Select(q => Bound(q, 300))) + "\n";
                var record = prefix + detail;
                if (record.Length > areaBudget) { record = Bound(record, areaBudget); truncated = true; }
                text.AppendLine(record); allowed.Add(area.Id);
            }
        }
        if (truncated) text.AppendLine("[Campaign context is bounded. Other campaigns, approval areas, or details may be omitted. Do not claim exhaustive coverage.]");
        return new(text.ToString(), allowed.ToArray(), truncated);
    }

    private static string Bound(string? value, int maximum) => WorkflowService.Bound(value, Math.Max(0, maximum));
}
