using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Atlas.Api.Campaigns;
using Atlas.Api.Data;
using Atlas.Api.Research;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Api.Knowledge;

public enum TaskReuseDecision { Run, Wait, Reused }

/// <summary>Shares only exact bounded investigations with matching objective, instructions, provider,
/// boundaries and evidence revision. Relevance scores are never permission to skip an investigation.</summary>
public static class CampaignKnowledgeReuse
{
    // Called under the application's write gate, before reserving any model allowance.
    public static async Task<TaskReuseDecision> TryReuseAsync(AtlasDb db, ResearchCampaign campaign,
        CampaignScope area, CampaignTask task, CancellationToken ct)
    {
        var currentKey = await KeyAsync(db, campaign, area, task, [], [], ct);
        task.ReuseKey = currentKey;
        var earliest = DateTime.UtcNow.AddHours(-24);
        var possible = await db.Set<CampaignTask>().Where(t => t.Id != task.Id && t.NodeId == task.NodeId &&
            t.QuestionKey == task.QuestionKey && t.ReuseKey != "" && (t.Status == "running" || t.Status == "completed") &&
            t.CreatedAt >= earliest).OrderByDescending(t => t.CompletedAt ?? t.CreatedAt).Take(20).ToListAsync(ct);
        foreach (var existing in possible)
        {
            var origin = await db.Set<ResearchCampaign>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == existing.CampaignId, ct);
            if (origin is null || origin.WorkspaceId != campaign.WorkspaceId || origin.Version != existing.ObjectiveVersion || origin.Status == "cancelled") continue;
            if (existing.Status == "running")
            {
                if (existing.ReuseKey != currentKey) continue;
                if (!await db.Set<CampaignEvent>().AnyAsync(e => e.CampaignId == campaign.Id && e.TaskId == task.Id && e.Kind == "sharedInvestigation", ct))
                    db.Add(new CampaignEvent { CampaignId = campaign.Id, ObjectiveVersion = campaign.Version, TaskId = task.Id, ScopeId = area.Id,
                        Kind = "sharedInvestigation", Summary = "An identical authorized investigation is already running with the same evidence and requirements. Atlas is waiting for that result instead of starting a duplicate call." });
                return TaskReuseDecision.Wait;
            }
            if (existing.CompletedAt is null || string.IsNullOrEmpty(existing.ResultKey) || existing.FindingIds.Length + existing.ReusedFindingIds.Length == 0) continue;
            // The original investigation's newly saved evidence is an expected addition to its input.
            // Every other changed record invalidates this exact reuse key.
            var beforeResult = await KeyAsync(db, campaign, area, task, existing.FindingIds, existing.SourceIds, ct);
            if (existing.ReuseKey != beforeResult) continue;
            var findings = existing.FindingIds.Concat(existing.ReusedFindingIds).Distinct().ToArray();
            var sources = existing.SourceIds.Concat(existing.ReusedSourceIds).Distinct().ToArray();
            var active = db.Nodes.Where(n => n.WorkspaceId == campaign.WorkspaceId && n.ArchivedAt == null).Select(n => n.Id);
            var resultFindings = await db.Findings.AsNoTracking().Where(f => active.Contains(f.NodeId) && findings.Contains(f.Id)).ToListAsync(ct);
            var resultSources = await db.Sources.AsNoTracking().Where(s => active.Contains(s.NodeId) && sources.Contains(s.Id)).ToListAsync(ct);
            if (resultFindings.Count != findings.Length || resultSources.Count != sources.Length ||
                ResultFingerprint(resultFindings, resultSources) != existing.ResultKey) continue;
            task.Summary = WorkflowService.Bound($"Reused saved investigation completed {existing.CompletedAt:O}. No new model call was made.\n{existing.Summary}", 12000);
            task.Status = "completed"; task.CompletedAt = DateTime.UtcNow; task.FindingIds = []; task.SourceIds = [];
            task.ReusedFindingIds = findings; task.ReusedSourceIds = sources; task.ContextTruncated = existing.ContextTruncated;
            task.InputTokens = 0; task.OutputTokens = 0; task.ObservedSearchCalls = 0;
            // A reused receipt is not another canonical reusable execution and cannot form a reuse chain.
            task.ReuseKey = ""; campaign.TasksCompleted++; campaign.NoProgressRounds++;
            campaign.UpdatedAt = DateTime.UtcNow; campaign.ContextTruncated |= task.ContextTruncated;
            db.Add(new CampaignEvent { CampaignId = campaign.Id, ObjectiveVersion = campaign.Version, TaskId = task.Id, ScopeId = area.Id,
                Kind = "taskReused", Summary = $"Reused the completed investigation for {task.Question}. The original {findings.Length} evidence records and {sources.Length} citations retain their IDs and uncertainty. The lead researcher will assess them for this objective." });
            return TaskReuseDecision.Reused;
        }
        return TaskReuseDecision.Run;
    }

    private static async Task<string> KeyAsync(AtlasDb db, ResearchCampaign campaign, CampaignScope area,
        CampaignTask task, string[] excludedFindings, string[] excludedSources, CancellationToken ct)
    {
        var workspace = await db.Workspaces.AsNoTracking().SingleAsync(w => w.Id == campaign.WorkspaceId, ct);
        var nodes = await db.Nodes.AsNoTracking().Where(n => n.WorkspaceId == campaign.WorkspaceId && n.ArchivedAt == null).ToListAsync(ct);
        var selected = ContextBuilder.Descendants(nodes, task.NodeId); var selectedIds = selected.Select(n => n.Id).ToArray();
        var links = await db.EvidenceLinks.AsNoTracking().Where(l => l.WorkspaceId == campaign.WorkspaceId && l.ArchivedAt == null && selectedIds.Contains(l.NodeId)).ToListAsync(ct);
        var activeIds = nodes.Select(n => n.Id).ToArray();
        var linked = links.Where(l => l.FindingId != null).Select(l => l.FindingId!).ToArray();
        var findings = await db.Findings.AsNoTracking().Where(f => activeIds.Contains(f.NodeId) && (selectedIds.Contains(f.NodeId) || linked.Contains(f.Id)) && !excludedFindings.Contains(f.Id)).ToListAsync(ct);
        var referenced = links.Where(l => l.SourceId != null).Select(l => l.SourceId!).Concat(findings.SelectMany(f => f.SourceIds)).Distinct().ToArray();
        var sources = await db.Sources.AsNoTracking().Where(s => activeIds.Contains(s.NodeId) && (selectedIds.Contains(s.NodeId) || referenced.Contains(s.Id)) && !excludedSources.Contains(s.Id)).ToListAsync(ct);
        var revisions = selected.Select(n => Record(new { n.Id, n.ParentId, n.Title, n.Question, n.Summary, n.Category }))
            .Concat(findings.Select(f => Record(new { f.Id, f.NodeId, f.Text, f.Kind, f.Confidence, f.SourceIds, f.ImportId })))
            .Concat(sources.Select(s => Record(new { s.Id, s.NodeId, s.Title, s.Url, s.Excerpt, s.Origin, s.ImportId, RetrievedAtTicks = s.RetrievedAt.Ticks })))
            .Concat(links.Select(l => Record(new { l.Id, l.NodeId, l.FindingId, l.SourceId, l.Notes })));
        var instructions = JsonSerializer.Serialize(new { campaign.Objective, campaign.Provider, campaign.Model, workspace.Instructions,
            area.Title, area.Description, area.Question, area.Boundaries, area.ExpectedOutcome });
        return KnowledgeRetrieval.Fingerprint(task.NodeId, task.Question, instructions, revisions);
    }
    public static string ResultFingerprint(IEnumerable<Finding> findings, IEnumerable<Source> sources) =>
        Record(new {
            Findings = findings.OrderBy(f => f.Id, StringComparer.Ordinal).Select(f => new { f.Id, f.NodeId, f.Text, f.Kind, f.Confidence, f.SourceIds, f.ImportId }).ToArray(),
            Sources = sources.OrderBy(s => s.Id, StringComparer.Ordinal).Select(s => new { s.Id, s.NodeId, s.Title, s.Url, s.Excerpt, s.Origin, s.ImportId, RetrievedAtTicks = s.RetrievedAt.Ticks }).ToArray()
        });
    private static string Record(object value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value))));
}
