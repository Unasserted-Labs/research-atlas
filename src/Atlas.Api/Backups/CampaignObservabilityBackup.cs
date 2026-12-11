using Atlas.Api.Campaigns;
using Atlas.Api.Research;

namespace Atlas.Api.Backups;

internal static class CampaignObservabilityBackup
{
    internal static IEnumerable<string> Ids(BackupSnapshot data) => data.CampaignInvocations.Select(i => i.Id)
        .Concat(data.CampaignEvidenceReceipts.Select(r => r.Id)).Concat(data.CampaignReviews.Select(r => r.Id));
    internal static IEnumerable<object> Records(BackupSnapshot data) => data.CampaignInvocations.Cast<object>()
        .Concat(data.CampaignEvidenceReceipts).Concat(data.CampaignReviews).Concat(data.CampaignPolicies);

    internal static void Validate(BackupSnapshot data)
    {
        if (data.CampaignInvocations.Count > 500000 || data.CampaignEvidenceReceipts.Count > 100000 || data.CampaignReviews.Count > 100000)
            throw AtlasProblem.Invalid("The backup exceeds the supported campaign accounting record limits.");
        var campaigns = data.Campaigns.ToDictionary(c => c.Id);
        var tasks = data.CampaignTasks.ToDictionary(t => t.Id);
        var reviews = data.CampaignReviews.ToDictionary(r => r.Id);
        var receipts = data.CampaignEvidenceReceipts.ToDictionary(r => r.Id);
        var invocations = data.CampaignInvocations.ToDictionary(i => i.Id);
        var nodes = data.Nodes.Select(n => n.Id).ToHashSet();
        var findings = data.Nodes.SelectMany(n => n.Findings).ToDictionary(f => f.Id);
        void Campaign(string id, int? version = null)
        {
            if (!campaigns.TryGetValue(id, out var campaign) || version is not null && (version < 1 || version > campaign.Version))
                throw AtlasProblem.Invalid("Campaign accounting references a missing objective or invalid revision.");
        }
        foreach (var invocation in data.CampaignInvocations)
        {
            Campaign(invocation.CampaignId, invocation.ObjectiveVersion);
            if (invocation.Outcome is not ("reserved" or "running" or "completed" or "failed" or "cancelled" or "interrupted")
                || invocation.InputTokens < 0 || invocation.OutputTokens < 0 || invocation.ObservedSearchCalls < 0)
                throw AtlasProblem.Invalid("A model invocation has invalid status or observed usage.");
            InputRules.Text(invocation.Purpose, "Invocation purpose", 80); InputRules.Text(invocation.Operation, "Invocation operation", 80);
            InputRules.Text(invocation.ProviderResponseId, "Provider response identity", 300, false);
            if ((invocation.Provider is null) != (invocation.Model is null))
                throw AtlasProblem.Invalid("A model invocation must identify both its provider and model, or retain unknown legacy provenance.");
            if (invocation.Provider is not null)
            {
                InputRules.Text(invocation.Provider, "Invocation provider", 80);
                InputRules.Text(invocation.Model, "Invocation model", 300);
            }
            if (invocation.TaskId is not null && (!tasks.TryGetValue(invocation.TaskId, out var task) || task.CampaignId != invocation.CampaignId)
                || invocation.ReviewId is not null && (!reviews.TryGetValue(invocation.ReviewId, out var review) || review.CampaignId != invocation.CampaignId))
                throw AtlasProblem.Invalid("A model invocation references another objective's work.");
            if (!(reviews.TryGetValue(invocation.OperationId, out var operationReview) && operationReview.CampaignId == invocation.CampaignId)
                && !(invocations.TryGetValue(invocation.OperationId, out var initial) && initial.CampaignId == invocation.CampaignId))
                throw AtlasProblem.Invalid("A model invocation has no matching operation receipt.");
        }
        foreach (var group in data.CampaignInvocations.GroupBy(i => i.CampaignId))
            if (group.Count() > campaigns[group.Key].ModelCallsUsed || group.Count(i => i.ResearchEnabled) > campaigns[group.Key].ResearchCallsUsed)
                throw AtlasProblem.Invalid("Invocation history exceeds its campaign usage counters.");
        foreach (var receipt in data.CampaignEvidenceReceipts)
        {
            Campaign(receipt.CampaignId);
            if (!nodes.Contains(receipt.NodeId) || receipt.FindingId is not null && (!findings.TryGetValue(receipt.FindingId, out var finding) || finding.NodeId != receipt.NodeId)
                || receipt.LastReviewId is not null && (!reviews.TryGetValue(receipt.LastReviewId, out var review) || review.CampaignId != receipt.CampaignId))
                throw AtlasProblem.Invalid("An experiment receipt references missing or unrelated evidence.");
            InputRules.Text(receipt.Title, "Experiment receipt title", 300); InputRules.Text(receipt.RequestId, "External request identity", 160);
            InputRules.Text(receipt.Assessment, "Evidence assessment", 4000, false);
            if (receipt.Status is not ("received" or "rejected" or "accepted" or "evaluated" or "applied")
                || receipt.AcceptedAt is not null && receipt.FindingId is null
                || receipt.EvaluatedAt is not null && receipt.AcceptedAt is null
                || receipt.AppliedAt is not null && receipt.EvaluatedAt is null
                || receipt.RejectedAt is not null && receipt.AcceptedAt is not null)
                throw AtlasProblem.Invalid("An experiment receipt has inconsistent evidence transitions.");
        }
        if (data.CampaignEvidenceReceipts.GroupBy(r => (r.CampaignId, r.RequestId)).Any(g => g.Count() > 1))
            throw AtlasProblem.Invalid("The backup duplicates an experiment submission receipt.");
        foreach (var review in data.CampaignReviews)
        {
            Campaign(review.CampaignId, review.ObjectiveVersion);
            InputRules.Text(review.Summary, "Research review summary", 16000, false);
            InputRules.Text(review.DecisionRationale, "Research decision rationale", 8000, false);
            if (review.IncludedEvidenceIds is null || review.EvaluatedEvidenceIds is null || review.AppliedEvidenceIds is null || review.OmittedEvidenceIds is null
                || review.ReusedEvidenceAssessments is null)
                throw AtlasProblem.Invalid("Research review evidence coverage is missing.");
            foreach (var id in review.IncludedEvidenceIds.Concat(review.EvaluatedEvidenceIds).Concat(review.AppliedEvidenceIds).Concat(review.OmittedEvidenceIds))
                if (!receipts.TryGetValue(id, out var receipt) || receipt.CampaignId != review.CampaignId)
                    throw AtlasProblem.Invalid("A research review references another objective's experiment.");
            if (review.EvaluatedEvidenceIds.Except(review.IncludedEvidenceIds).Any() || review.AppliedEvidenceIds.Except(review.EvaluatedEvidenceIds).Any())
                throw AtlasProblem.Invalid("Research review coverage does not support its evidence transitions.");
            if (review.ReusedEvidenceAssessments.Length > 8 || review.ReusedEvidenceAssessments.Any(a => a is null)
                || review.ReusedEvidenceAssessments.Select(a => a.ReceiptId).Distinct().Count() != review.ReusedEvidenceAssessments.Length)
                throw AtlasProblem.Invalid("A research review has invalid prior-assessment provenance.");
            foreach (var assessment in review.ReusedEvidenceAssessments)
            {
                InputRules.Text(assessment.Assessment, "Prior evidence assessment", 4000);
                InputRules.Text(assessment.Title, "Prior assessment title", 300);
                InputRules.Text(assessment.ReviewSummary, "Prior review summary", 1000, false);
                if (!receipts.TryGetValue(assessment.ReceiptId, out var receipt) || receipt.CampaignId != review.CampaignId
                    || receipt.FindingId != assessment.FindingId || receipt.EvaluatedAt is null || receipt.EvaluatedAt != assessment.EvaluatedAt
                    || !findings.ContainsKey(assessment.FindingId)
                    || !reviews.TryGetValue(assessment.PriorReviewId, out var prior) || prior.CampaignId != review.CampaignId
                    || prior.Id == review.Id || prior.ObjectiveVersion > review.ObjectiveVersion || prior.CompletedAt is null
                    || prior.Status is not ("completed" or "partial") || prior.CompletedAt > review.CreatedAt
                    || !prior.EvaluatedEvidenceIds.Contains(assessment.ReceiptId) || assessment.EvaluatedAt > prior.CompletedAt
                    || review.EvaluatedEvidenceIds.Contains(assessment.ReceiptId))
                    throw AtlasProblem.Invalid("A reused assessment has no matching earlier raw-evidence evaluation in this campaign.");
            }
        }
        if (data.CampaignPolicies.GroupBy(p => p.CampaignId).Any(g => g.Count() > 1))
            throw AtlasProblem.Invalid("The backup repeats a campaign execution policy.");
        foreach (var policy in data.CampaignPolicies)
        {
            Campaign(policy.CampaignId);
            if (policy.Source is not ("global" or "legacy" or "explicit") || policy.MaxModelCalls < 3 || policy.MaxResearchCalls < 1
                || policy.MaxTasks < 1 || policy.MaxDurationMinutes < 1)
                throw AtlasProblem.Invalid("The backup contains an invalid campaign execution policy.");
        }
    }

    internal static void Remap(BackupSnapshot data, Func<string, string> map)
    {
        string? Maybe(string? id) => id is null ? null : map(id);
        foreach (var invocation in data.CampaignInvocations)
        {
            invocation.Id = map(invocation.Id); invocation.CampaignId = map(invocation.CampaignId);
            invocation.OperationId = map(invocation.OperationId); invocation.TaskId = Maybe(invocation.TaskId); invocation.ReviewId = Maybe(invocation.ReviewId);
            if (invocation.Outcome is "reserved" or "running") { invocation.Outcome = "interrupted"; invocation.CompletedAt = DateTime.UtcNow; }
        }
        foreach (var receipt in data.CampaignEvidenceReceipts)
        {
            receipt.Id = map(receipt.Id); receipt.CampaignId = map(receipt.CampaignId); receipt.NodeId = map(receipt.NodeId);
            receipt.FindingId = Maybe(receipt.FindingId); receipt.LastReviewId = Maybe(receipt.LastReviewId);
            // RequestId is opaque external provenance. Grants, pending requests,
            // authority, and bearer credentials are deliberately not restored.
        }
        foreach (var review in data.CampaignReviews)
        {
            review.Id = map(review.Id); review.CampaignId = map(review.CampaignId);
            review.IncludedEvidenceIds = review.IncludedEvidenceIds.Select(map).ToArray(); review.EvaluatedEvidenceIds = review.EvaluatedEvidenceIds.Select(map).ToArray();
            review.AppliedEvidenceIds = review.AppliedEvidenceIds.Select(map).ToArray(); review.OmittedEvidenceIds = review.OmittedEvidenceIds.Select(map).ToArray();
            review.ReusedEvidenceAssessments = review.ReusedEvidenceAssessments.Select(a => a with
                { ReceiptId = map(a.ReceiptId), FindingId = map(a.FindingId), PriorReviewId = map(a.PriorReviewId) }).ToArray();
            // Fingerprints refer to the original identity graph. Restoring a
            // historical review must not turn it into an execution cache.
            review.BasisHash = ""; review.DecisionHash = "";
            if (review.Status is "preparing" or "running") { review.Status = "interrupted"; review.CompletedAt = DateTime.UtcNow; }
        }
        foreach (var policy in data.CampaignPolicies) policy.CampaignId = map(policy.CampaignId);
    }
}
