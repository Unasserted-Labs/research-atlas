using Atlas.Api.Research;

namespace Atlas.Api.Backups;

internal static class CampaignRetryBackup
{
    internal static void Validate(BackupSnapshot data)
    {
        if (data.CampaignRetries.Count > 100000)
            throw AtlasProblem.Invalid("The backup exceeds the supported investigation retry history limit.");
        var campaigns = data.Campaigns.ToDictionary(c => c.Id);
        var tasks = data.CampaignTasks.ToDictionary(t => t.Id);
        var scopes = data.CampaignScopes.ToDictionary(s => s.Id);
        var findings = data.Nodes.SelectMany(n => n.Findings).Select(f => f.Id).ToHashSet();
        var sources = data.Nodes.SelectMany(n => n.Sources).Select(s => s.Id).ToHashSet();
        if (data.CampaignRetries.Where(r => r.CompletedAt is null).GroupBy(r => r.CampaignId).Any(g => g.Count() > 1))
            throw AtlasProblem.Invalid("A campaign has more than one unfinished focused retry.");
        foreach (var retry in data.CampaignRetries)
        {
            if (!campaigns.TryGetValue(retry.CampaignId, out var campaign)
                || retry.ObjectiveVersion < 1 || retry.ObjectiveVersion > campaign.Version
                || !tasks.TryGetValue(retry.TaskId, out var task) || task.CampaignId != retry.CampaignId
                || task.ObjectiveVersion != retry.ObjectiveVersion || task.ScopeId != retry.ScopeId
                || !scopes.TryGetValue(retry.ScopeId, out var area) || area.CampaignId != retry.CampaignId
                || area.ObjectiveVersion != retry.ObjectiveVersion)
                throw AtlasProblem.Invalid("An investigation retry references a missing or differently scoped task.");
            if (retry.Status is not ("queued" or "researching" or "awaitingReview" or "reviewing" or "completed" or "failed" or "interrupted" or "superseded" or "cancelled")
                || retry.PreviousStatus is not ("failed" or "cancelled")
                || retry.PreviousInputTokens < 0 || retry.PreviousOutputTokens < 0 || retry.PreviousObservedSearchCalls < 0)
                throw AtlasProblem.Invalid("An investigation retry has invalid attempt state or provider usage.");
            if (retry.Status is "completed" or "superseded" or "cancelled" && retry.CompletedAt is null
                || retry.Status is not ("completed" or "superseded" or "cancelled") && retry.CompletedAt is not null)
                throw AtlasProblem.Invalid("An investigation retry has an inconsistent completion state.");
            if (retry.CompletedAt is null && (retry.ObjectiveVersion != campaign.Version || area.Status != "approved"))
                throw AtlasProblem.Invalid("An unfinished retry has no current approved research area.");
            InputRules.Text(retry.PreviousSummary, "Previous attempt summary", 12000, false);
            InputRules.Text(retry.PreviousError, "Previous attempt error", 4000, false);
            InputRules.Text(retry.FollowUpProposal, "Retry follow-up proposal", 20000, false);
            CheckReferences(retry.PreviousFindingIds, findings); CheckReferences(retry.PreviousReusedFindingIds, findings);
            CheckReferences(retry.PreviousSourceIds, sources); CheckReferences(retry.PreviousReusedSourceIds, sources);
            if (retry.InvestigationOperationId is not null && !data.CampaignInvocations.Any(i =>
                i.OperationId == retry.InvestigationOperationId && i.CampaignId == retry.CampaignId
                && i.TaskId == retry.TaskId && i.ObjectiveVersion == retry.ObjectiveVersion))
                throw AtlasProblem.Invalid("A retry's provider attempt is missing or belongs to another investigation.");
            if (retry.ReviewId is not null && !data.CampaignReviews.Any(r => r.Id == retry.ReviewId
                && r.CampaignId == retry.CampaignId && r.ObjectiveVersion == retry.ObjectiveVersion))
                throw AtlasProblem.Invalid("A retry's assessment is missing or belongs to another objective.");
        }
    }

    internal static void Remap(BackupSnapshot data, Func<string, string> map)
    {
        foreach (var retry in data.CampaignRetries)
        {
            retry.Id = map(retry.Id); retry.CampaignId = map(retry.CampaignId);
            retry.ScopeId = map(retry.ScopeId); retry.TaskId = map(retry.TaskId);
            retry.InvestigationOperationId = retry.InvestigationOperationId is null ? null : map(retry.InvestigationOperationId);
            retry.ReviewId = retry.ReviewId is null ? null : map(retry.ReviewId);
            retry.PreviousFindingIds = retry.PreviousFindingIds.Select(map).ToArray();
            retry.PreviousSourceIds = retry.PreviousSourceIds.Select(map).ToArray();
            retry.PreviousReusedFindingIds = retry.PreviousReusedFindingIds.Select(map).ToArray();
            retry.PreviousReusedSourceIds = retry.PreviousReusedSourceIds.Select(map).ToArray();
            // Restore never dispatches a paid attempt. Keep its restriction so a
            // deliberate resume still cannot launch unrelated queued work.
            if (retry.CompletedAt is null) retry.Status = "interrupted";
        }
    }

    private static void CheckReferences(string[]? ids, HashSet<string> available)
    {
        if (ids is null || ids.Length > 100000 || ids.Distinct(StringComparer.Ordinal).Count() != ids.Length
            || ids.Any(id => !available.Contains(id)))
            throw AtlasProblem.Invalid("An investigation retry contains missing or repeated evidence references.");
    }
}
