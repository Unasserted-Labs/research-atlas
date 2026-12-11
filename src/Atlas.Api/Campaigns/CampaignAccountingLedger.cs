using Atlas.Api.Data;
using Atlas.Api.Research;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Api.Campaigns;

public static class CampaignAccountingLedger
{
    public static CampaignInvocation Reserve(AtlasDb db, ResearchCampaign campaign, string operationId,
        string operation, string purpose, string? taskId = null, string? invocationId = null)
    {
        var invocation = new CampaignInvocation { Id = invocationId ?? Guid.NewGuid().ToString(), CampaignId = campaign.Id,
            ObjectiveVersion = campaign.Version, OperationId = operationId, Operation = operation, Purpose = purpose,
            TaskId = taskId, ReviewId = taskId is null ? operationId : null, ResearchEnabled = taskId is not null,
            Provider = campaign.Provider, Model = campaign.Model };
        db.Add(invocation); return invocation;
    }

    public static async Task ObserveUnderGateAsync(AtlasDb db, string invocationId, ResearchInvocationObservation observation, CancellationToken ct)
    {
        var invocation = await db.Set<CampaignInvocation>().SingleOrDefaultAsync(i => i.Id == invocationId, ct);
        if (invocation is null) return;
        if (observation.Outcome is not ("running" or "completed" or "failed" or "cancelled"))
            throw new InvalidOperationException("Unexpected provider invocation outcome.");
        var stopped = invocation.Outcome is "cancelled" or "interrupted" or "failed";
        if (observation.Outcome == "running")
        {
            if (!stopped) { invocation.StartedAt ??= DateTime.UtcNow; invocation.Outcome = "running"; }
            return;
        }
        // A late provider receipt can report cost, but cannot reactivate a stopped
        // operation or authorize its next context-lookup invocation.
        if (!stopped) { invocation.Outcome = observation.Outcome; invocation.CompletedAt = DateTime.UtcNow; }
        invocation.ProviderResponseId = observation.ResponseId;
        if (observation.Usage?.InputTokens is >= 0) invocation.InputTokens = observation.Usage.InputTokens;
        if (observation.Usage?.OutputTokens is >= 0) invocation.OutputTokens = observation.Usage.OutputTokens;
        if (observation.Usage?.SearchCalls is >= 0) invocation.ObservedSearchCalls = observation.Usage.SearchCalls;
    }

    // Alternate engines may expose aggregate usage without per-response observations. Attribute it
    // only when exactly one reservation exists; never copy a batch aggregate onto every invocation.
    public static async Task CompleteOperationUnderGateAsync(AtlasDb db, string operationId, ResearchUsage? usage, CancellationToken ct)
    {
        var invocations = await db.Set<CampaignInvocation>().Where(i => i.OperationId == operationId).ToListAsync(ct);
        foreach (var invocation in invocations.Where(i => i.Outcome is "reserved" or "running"))
        { invocation.Outcome = "completed"; invocation.CompletedAt = DateTime.UtcNow; }
        if (invocations.Count == 1 && invocations[0].ProviderResponseId is null && invocations[0].InputTokens is null)
        {
            var invocation = invocations[0]; invocation.InputTokens = usage?.InputTokens;
            invocation.OutputTokens = usage?.OutputTokens; invocation.ObservedSearchCalls = usage?.SearchCalls;
        }
    }

    public static async Task StopOpenUnderGateAsync(AtlasDb db, string campaignId, string outcome, CancellationToken ct)
    {
        foreach (var invocation in (await db.Set<CampaignInvocation>().Where(i => i.CampaignId == campaignId && (i.Outcome == "reserved" || i.Outcome == "running")).ToListAsync(ct)).Where(i => i.Outcome is "reserved" or "running"))
        { invocation.Outcome = outcome; invocation.CompletedAt = DateTime.UtcNow; }
        foreach (var review in (await db.Set<CampaignReviewReceipt>().Where(r => r.CampaignId == campaignId && (r.Status == "preparing" || r.Status == "running")).ToListAsync(ct)).Where(r => r.Status is "preparing" or "running"))
        { review.Status = outcome; review.CompletedAt = DateTime.UtcNow; }
    }

    public static async Task StopOperationUnderGateAsync(AtlasDb db, string operationId, string outcome, CancellationToken ct)
    {
        foreach (var invocation in (await db.Set<CampaignInvocation>().Where(i => i.OperationId == operationId && (i.Outcome == "reserved" || i.Outcome == "running")).ToListAsync(ct)).Where(i => i.Outcome is "reserved" or "running"))
        { invocation.Outcome = outcome; invocation.CompletedAt = DateTime.UtcNow; }
        var review = await db.Set<CampaignReviewReceipt>().SingleOrDefaultAsync(r => r.Id == operationId, ct);
        if (review?.Status is "preparing" or "running") { review.Status = outcome; review.CompletedAt = DateTime.UtcNow; }
    }

    public static async Task<CampaignAccounting> ReadAsync(AtlasDb db, ResearchCampaign campaign, int returnedEvents, CancellationToken ct)
    {
        var invocations = await db.Set<CampaignInvocation>().AsNoTracking().Where(i => i.CampaignId == campaign.Id).ToListAsync(ct);
        var receipts = await db.Set<CampaignEvidenceReceipt>().AsNoTracking().Where(r => r.CampaignId == campaign.Id).ToListAsync(ct);
        var legacy = Math.Max(0, campaign.ModelCallsUsed - invocations.Count);
        var purposes = invocations.GroupBy(i => i.Purpose).Select(g => new CampaignPurposeUsage(g.Key, g.Count(),
            g.Count(i => i.Outcome == "completed"), g.Count(i => i.Outcome is "failed" or "cancelled" or "interrupted"),
            g.Count(i => i.InputTokens is null || i.OutputTokens is null || i.ObservedSearchCalls is null), g.Count(i => i.ResearchEnabled))).ToList();
        if (legacy > 0) purposes.Add(new("unknownLegacy", legacy, 0, 0, legacy,
            Math.Max(0, campaign.ResearchCallsUsed - invocations.Count(i => i.ResearchEnabled))));
        int Count(string purpose) => invocations.Count(i => i.Purpose == purpose);
        var complete = legacy == 0 && invocations.All(i => i.InputTokens is not null && i.OutputTokens is not null && i.ObservedSearchCalls is not null);
        return new(campaign.ModelCallsUsed, campaign.ResearchCallsUsed, Count("investigation"), Count("planning"), Count("synthesis"),
            Count("evidenceLookup"), Count("experimentEvaluation"), legacy, receipts.Count, receipts.Count(r => r.AcceptedAt is not null), receipts.Count(r => r.EvaluatedAt is not null),
            receipts.Count(r => r.AppliedAt is not null),
            legacy > 0 ? campaign.InputTokens : invocations.Any(i => i.InputTokens is not null) ? invocations.Sum(i => i.InputTokens ?? 0) : null,
            legacy > 0 ? campaign.OutputTokens : invocations.Any(i => i.OutputTokens is not null) ? invocations.Sum(i => i.OutputTokens ?? 0) : null,
            legacy > 0 ? campaign.ObservedSearchCalls : invocations.Any(i => i.ObservedSearchCalls is not null) ? invocations.Sum(i => i.ObservedSearchCalls ?? 0) : null,
            complete, purposes, invocations.OrderByDescending(i => i.CreatedAt).Take(100).ToArray(),
            await db.Set<CampaignEvent>().CountAsync(e => e.CampaignId == campaign.Id, ct), returnedEvents);
    }
}
