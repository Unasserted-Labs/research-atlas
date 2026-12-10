using Atlas.Api.Campaigns;
using Atlas.Api.Research;

namespace Atlas.Api.Backups;

internal static class CampaignLifecycleBackup
{
    internal static IEnumerable<string> Ids(BackupSnapshot data) => data.CampaignMilestones.Select(m => m.Id)
        .Concat(data.CampaignHypotheses.Select(h => h.Id)).Concat(data.CampaignExperiments.Select(e => e.Id))
        .Concat(data.CampaignExperimentResults.Select(r => r.Id)).Concat(data.CampaignResearchDecisions.Select(d => d.Id))
        .Concat(data.CampaignReviewLineage.Select(l => l.Id));
    internal static IEnumerable<object> Records(BackupSnapshot data) => data.CampaignMilestones.Cast<object>()
        .Concat(data.CampaignHypotheses).Concat(data.CampaignExperiments).Concat(data.CampaignExperimentResults)
        .Concat(data.CampaignResearchDecisions).Concat(data.CampaignReviewLineage);

    internal static void Validate(BackupSnapshot data)
    {
        if (data.CampaignMilestones.Count > 100000 || data.CampaignHypotheses.Count > 100000 || data.CampaignExperiments.Count > 100000
            || data.CampaignExperimentResults.Count > 100000 || data.CampaignResearchDecisions.Count > 100000 || data.CampaignReviewLineage.Count > 100000)
            throw AtlasProblem.Invalid("The backup exceeds the supported research lifecycle record limits.");
        var campaigns = data.Campaigns.ToDictionary(c => c.Id); var milestones = data.CampaignMilestones.ToDictionary(m => m.Id);
        var hypotheses = data.CampaignHypotheses.ToDictionary(h => h.Id); var experiments = data.CampaignExperiments.ToDictionary(e => e.Id);
        var reviews = data.CampaignReviews.ToDictionary(r => r.Id); var receipts = data.CampaignEvidenceReceipts.ToDictionary(r => r.Id);
        var tasks = data.CampaignTasks.ToDictionary(t => t.Id);
        var nodes = data.Nodes.ToDictionary(n => n.Id);
        bool WithinScope(string nodeId, string campaignId)
        {
            if (!nodes.TryGetValue(nodeId, out var node)) return false;
            var root = campaigns[campaignId].ScopeNodeId;
            while (true)
            {
                if (node.Id == root) return true;
                if (node.ParentId is null) return false;
                node = nodes[node.ParentId]; // The workspace tree was already validated as acyclic.
            }
        }
        ResearchCampaign Campaign(string id)
        {
            if (!campaigns.TryGetValue(id, out var campaign)) throw AtlasProblem.Invalid("Research lifecycle history references a missing campaign.");
            return campaign;
        }
        CampaignMilestone? Milestone(string? id, string campaignId, int? version = null)
        {
            if (id is null) return null;
            if (!milestones.TryGetValue(id, out var milestone) || milestone.CampaignId != campaignId
                || version is not null && milestone.ObjectiveVersion != version)
                throw AtlasProblem.Invalid("Research lifecycle history references a missing, foreign, or differently versioned milestone.");
            return milestone;
        }
        CampaignReviewReceipt Review(string id, string campaignId)
        {
            if (!reviews.TryGetValue(id, out var review) || review.CampaignId != campaignId)
                throw AtlasProblem.Invalid("Research lifecycle history references another campaign's review.");
            return review;
        }
        CampaignEvidenceReceipt Receipt(string id, string campaignId)
        {
            if (!receipts.TryGetValue(id, out var receipt) || receipt.CampaignId != campaignId)
                throw AtlasProblem.Invalid("Research lifecycle history references another campaign's experiment receipt.");
            return receipt;
        }
        CampaignTask Task(string id, string campaignId, int version)
        {
            if (!tasks.TryGetValue(id, out var task) || task.CampaignId != campaignId || task.ObjectiveVersion != version)
                throw AtlasProblem.Invalid("Research lifecycle history references another campaign's investigation or objective version.");
            return task;
        }
        foreach (var milestone in data.CampaignMilestones)
        {
            var campaign = Campaign(milestone.CampaignId);
            if (milestone.ObjectiveVersion < 1 || milestone.ObjectiveVersion > campaign.Version
                || milestone.Status is not ("active" or "blocked" or "completed" or "superseded"))
                throw AtlasProblem.Invalid("A research milestone has an invalid objective version or status.");
            InputRules.Text(milestone.Title, "Milestone title", 300); InputRules.Text(milestone.Question, "Milestone question", 8000);
            InputRules.Text(milestone.SuccessCriteria, "Milestone success criteria", 4000); InputRules.Text(milestone.OutcomeSummary, "Milestone outcome", 4000, false);
        }
        if (data.CampaignMilestones.Where(m => m.Status is "active" or "blocked").GroupBy(m => (m.CampaignId, m.ObjectiveVersion)).Any(g => g.Count() > 1))
            throw AtlasProblem.Invalid("A campaign objective version has more than one current milestone.");
        foreach (var hypothesis in data.CampaignHypotheses)
        {
            Campaign(hypothesis.CampaignId); Milestone(hypothesis.MilestoneId, hypothesis.CampaignId);
            InputRules.Text(hypothesis.Title, "Hypothesis title", 300); InputRules.Text(hypothesis.Statement, "Hypothesis statement", 4000);
            InputRules.Text(hypothesis.Limitations, "Hypothesis limitations", 4000, false); Array(hypothesis.EvidenceReceiptIds, 50, "hypothesis evidence");
            if (hypothesis.Status is not ("proposed" or "uncertain" or "supported" or "contradicted"))
                throw AtlasProblem.Invalid("A hypothesis has an unsupported status. Model assessments cannot assert independent verification.");
            foreach (var id in hypothesis.EvidenceReceiptIds)
                if (Receipt(id, hypothesis.CampaignId).EvaluatedAt is null) throw AtlasProblem.Invalid("A hypothesis cites an experiment that has not been evaluated.");
            if (hypothesis.Status is "supported" or "contradicted" && hypothesis.EvidenceReceiptIds.Length == 0)
                throw AtlasProblem.Invalid("A supported or contradicted hypothesis has no evaluated evidence.");
        }
        foreach (var experiment in data.CampaignExperiments)
        {
            Campaign(experiment.CampaignId); var review = Review(experiment.ReviewId, experiment.CampaignId);
            Milestone(experiment.MilestoneId, experiment.CampaignId, review.ObjectiveVersion);
            if (!WithinScope(experiment.NodeId, experiment.CampaignId)) throw AtlasProblem.Invalid("An experiment belongs to a topic outside its campaign scope.");
            if (experiment.HypothesisId is not null && (!hypotheses.TryGetValue(experiment.HypothesisId, out var hypothesis) || hypothesis.CampaignId != experiment.CampaignId))
                throw AtlasProblem.Invalid("An experiment references another campaign's hypothesis.");
            InputRules.Text(experiment.Title, "Experiment title", 300); InputRules.Text(experiment.Question, "Experiment question", 4000);
            InputRules.Text(experiment.Setup, "Experiment setup", 6000); InputRules.Text(experiment.Procedure, "Experiment procedure", 6000);
            InputRules.Text(experiment.Measurements, "Experiment measurements", 4000); InputRules.Text(experiment.SuccessCriteria, "Experiment success criteria", 4000);
            InputRules.Text(experiment.FailureCriteria, "Experiment failure criteria", 4000); InputRules.Text(experiment.Limitations, "Experiment limitations", 4000, false);
            Array(experiment.RequiredArtifacts, 12, "required experiment artifacts", distinct: false);
            if (experiment.RequiredArtifacts.Length == 0) throw AtlasProblem.Invalid("An experiment specification must identify reproducible artifacts.");
            foreach (var artifact in experiment.RequiredArtifacts) InputRules.Text(artifact, "Required artifact", 600);
            InputRules.Text(experiment.RepeatReason, "Experiment repeat reason", 4000, false);
            if (experiment.PriorExperimentId is not null && (!experiments.TryGetValue(experiment.PriorExperimentId, out var prior)
                || prior.CampaignId != experiment.CampaignId || prior.Id == experiment.Id || (experiment.RepeatReason?.Trim().Length ?? 0) < 20))
                throw AtlasProblem.Invalid("A repeat must reference a prior experiment in the same campaign and retain its discriminating reason.");
            if (experiment.Status is not ("awaitingResult" or "reported" or "evaluated" or "superseded") || experiment.SpecificationKey != Key(experiment))
                throw AtlasProblem.Invalid("An experiment has an invalid state or specification fingerprint.");
        }
        CheckRepeatCycles(experiments);
        if (data.CampaignExperimentResults.GroupBy(r => (r.CampaignId, r.ReceiptId)).Any(g => g.Count() > 1))
            throw AtlasProblem.Invalid("An experiment receipt is associated with more than one result.");
        foreach (var result in data.CampaignExperimentResults)
        {
            Campaign(result.CampaignId); var receipt = Receipt(result.ReceiptId, result.CampaignId);
            if (!experiments.TryGetValue(result.ExperimentId, out var experiment) || experiment.CampaignId != result.CampaignId || receipt.NodeId != experiment.NodeId)
                throw AtlasProblem.Invalid("An experiment result references another campaign or research topic.");
            if (result.ClaimedOutcome is not ("passed" or "failed" or "inconclusive")) throw AtlasProblem.Invalid("An experiment result has an invalid claimed outcome.");
            InputRules.Text(result.ObservedOutcome, "Reported experiment result", 8000); InputRules.Text(result.CodeRevision, "Experiment code revision", 200, false);
            InputRules.Text(result.Limitations, "Result limitations", 4000, false); Array(result.ArtifactUrls, 10, "result artifacts");
            if (result.ArtifactUrls.Any(url => url.Length > 2048 || !InputRules.IsSourceUrl(url))) throw AtlasProblem.Invalid("An experiment artifact pointer must be an HTTP(S) URL without credentials.");
        }
        var resultReceipts = data.CampaignExperimentResults.ToLookup(r => r.ExperimentId, r => receipts[r.ReceiptId]);
        foreach (var experiment in data.CampaignExperiments)
        {
            var results = resultReceipts[experiment.Id];
            if (experiment.Status == "reported" && !results.Any(r => r.AcceptedAt is not null)
                || experiment.Status == "evaluated" && !results.Any(r => r.EvaluatedAt is not null))
                throw AtlasProblem.Invalid("An experiment's reported or evaluated state has no corresponding evidence transition.");
        }
        foreach (var decision in data.CampaignResearchDecisions)
        {
            Campaign(decision.CampaignId); var review = Review(decision.ReviewId, decision.CampaignId);
            Milestone(decision.MilestoneId, decision.CampaignId, review.ObjectiveVersion);
            if (decision.Action is not ("reuse" or "investigate" or "experiment" or "implement" or "reconsider" or "conclude" or "blocked"))
                throw AtlasProblem.Invalid("A research decision has an unsupported next action.");
            InputRules.Text(decision.Rationale, "Research decision rationale", 8000); InputRules.Text(decision.Question, "Decision question", 4000, false);
            Array(decision.EvidenceReceiptIds, 100, "decision evidence"); Array(decision.InvestigationTaskIds, 100000, "decision tasks"); Array(decision.ExperimentIds, 3, "decision experiments");
            foreach (var id in decision.EvidenceReceiptIds)
                if (Receipt(id, decision.CampaignId).EvaluatedAt is null
                    || !review.EvaluatedEvidenceIds.Contains(id) && !review.ReusedEvidenceAssessments.Any(a => a.ReceiptId == id))
                    throw AtlasProblem.Invalid("A research decision claims evidence neither evaluated nor supplied as a prior assessment to its review.");
            foreach (var id in decision.InvestigationTaskIds) Task(id, decision.CampaignId, review.ObjectiveVersion);
            foreach (var id in decision.ExperimentIds)
                if (!experiments.TryGetValue(id, out var experiment) || experiment.CampaignId != decision.CampaignId)
                    throw AtlasProblem.Invalid("A research decision references another campaign's experiment.");
        }
        if (data.CampaignReviewLineage.GroupBy(l => (l.CampaignId, l.ReviewId)).Any(g => g.Count() > 1))
            throw AtlasProblem.Invalid("A research review has duplicate investigation provenance.");
        var observedInvestigations = data.CampaignInvocations.Where(i => i.TaskId is not null && i.Purpose == "investigation" && i.ResearchEnabled
            && i.Outcome == "completed" && i.CompletedAt != null).ToLookup(i => (i.CampaignId, i.ObjectiveVersion, i.TaskId));
        var priorReviews = new Dictionary<string, DateTime?>();
        foreach (var group in data.CampaignReviews.GroupBy(r => r.CampaignId))
        {
            DateTime? previous = null;
            foreach (var at in group.GroupBy(r => r.CreatedAt).OrderBy(g => g.Key))
            {
                foreach (var review in at) priorReviews[review.Id] = previous;
                if (at.Any(r => r.CompletedAt is not null && r.Status is "completed" or "partial")) previous = at.Key;
            }
        }
        foreach (var lineage in data.CampaignReviewLineage)
        {
            Campaign(lineage.CampaignId); var review = Review(lineage.ReviewId, lineage.CampaignId);
            Milestone(lineage.MilestoneId, lineage.CampaignId, review.ObjectiveVersion);
            Array(lineage.InvestigationTaskIds, 100000, "review investigation provenance"); Array(lineage.NewInvestigationTaskIds, 100000, "new investigation provenance");
            foreach (var id in lineage.InvestigationTaskIds)
                if (Task(id, lineage.CampaignId, review.ObjectiveVersion).Status != "completed")
                    throw AtlasProblem.Invalid("A review claims a result from an investigation that did not complete.");
            if (lineage.NewInvestigationTaskIds.Except(lineage.InvestigationTaskIds).Any()
                || lineage.FreshResearchPerformed == true && lineage.NewInvestigationTaskIds.Length == 0
                || lineage.FreshResearchPerformed != true && lineage.NewInvestigationTaskIds.Length > 0)
                throw AtlasProblem.Invalid("A review's fresh-investigation claim is inconsistent with its recorded provenance.");
            var priorReviewAt = priorReviews[review.Id];
            foreach (var taskId in lineage.NewInvestigationTaskIds)
                if (!observedInvestigations[(lineage.CampaignId, review.ObjectiveVersion, taskId)]
                    .Any(i => (priorReviewAt is null || i.CompletedAt > priorReviewAt) && i.CompletedAt <= review.CreatedAt))
                    throw AtlasProblem.Invalid("A fresh-investigation claim has no matching completed investigator invocation.");
        }
        // These review properties are a projection, never an alternative source of provenance.
        // Earlier exports and reviews without a lineage row must remain unknown.
        var lineageByReview = data.CampaignReviewLineage.ToDictionary(l => l.ReviewId);
        foreach (var review in data.CampaignReviews)
        {
            lineageByReview.TryGetValue(review.Id, out var lineage);
            review.InvestigationTaskIds = lineage?.InvestigationTaskIds ?? []; review.NewInvestigationTaskIds = lineage?.NewInvestigationTaskIds ?? [];
            review.FreshResearchPerformed = lineage?.FreshResearchPerformed; review.MilestoneId = lineage?.MilestoneId;
        }
    }

    internal static void Remap(BackupSnapshot data, Func<string, string> map)
    {
        string? Maybe(string? id) => id is null ? null : map(id);
        foreach (var milestone in data.CampaignMilestones) { milestone.Id = map(milestone.Id); milestone.CampaignId = map(milestone.CampaignId); }
        foreach (var hypothesis in data.CampaignHypotheses)
        {
            hypothesis.Id = map(hypothesis.Id); hypothesis.CampaignId = map(hypothesis.CampaignId); hypothesis.MilestoneId = Maybe(hypothesis.MilestoneId);
            hypothesis.EvidenceReceiptIds = hypothesis.EvidenceReceiptIds.Select(map).ToArray();
        }
        foreach (var experiment in data.CampaignExperiments)
        {
            experiment.Id = map(experiment.Id); experiment.CampaignId = map(experiment.CampaignId); experiment.MilestoneId = Maybe(experiment.MilestoneId);
            experiment.HypothesisId = Maybe(experiment.HypothesisId); experiment.NodeId = map(experiment.NodeId);
            experiment.PriorExperimentId = Maybe(experiment.PriorExperimentId); experiment.ReviewId = map(experiment.ReviewId);
            // Unlike an execution cache, this identity-dependent key protects against repeated
            // completed experiments. Recompute it using the remapped topic instead of dropping it.
            experiment.SpecificationKey = Key(experiment);
        }
        foreach (var result in data.CampaignExperimentResults)
        {
            result.Id = map(result.Id); result.CampaignId = map(result.CampaignId); result.ExperimentId = map(result.ExperimentId); result.ReceiptId = map(result.ReceiptId);
        }
        foreach (var decision in data.CampaignResearchDecisions)
        {
            decision.Id = map(decision.Id); decision.CampaignId = map(decision.CampaignId); decision.MilestoneId = Maybe(decision.MilestoneId); decision.ReviewId = map(decision.ReviewId);
            decision.EvidenceReceiptIds = decision.EvidenceReceiptIds.Select(map).ToArray(); decision.InvestigationTaskIds = decision.InvestigationTaskIds.Select(map).ToArray();
            decision.ExperimentIds = decision.ExperimentIds.Select(map).ToArray();
        }
        foreach (var lineage in data.CampaignReviewLineage)
        {
            lineage.Id = map(lineage.Id); lineage.CampaignId = map(lineage.CampaignId); lineage.ReviewId = map(lineage.ReviewId); lineage.MilestoneId = Maybe(lineage.MilestoneId);
            lineage.InvestigationTaskIds = lineage.InvestigationTaskIds.Select(map).ToArray(); lineage.NewInvestigationTaskIds = lineage.NewInvestigationTaskIds.Select(map).ToArray();
        }
        var lineageByReview = data.CampaignReviewLineage.ToDictionary(l => l.ReviewId);
        foreach (var review in data.CampaignReviews)
        {
            lineageByReview.TryGetValue(review.Id, out var lineage);
            review.InvestigationTaskIds = lineage?.InvestigationTaskIds ?? []; review.NewInvestigationTaskIds = lineage?.NewInvestigationTaskIds ?? [];
            review.FreshResearchPerformed = lineage?.FreshResearchPerformed; review.MilestoneId = lineage?.MilestoneId;
        }
    }

    private static string Key(CampaignExperimentSpecification experiment) => CampaignLifecycleLedger.SpecificationKey(new(experiment.NodeId,
        experiment.HypothesisId, experiment.Title, experiment.Question, experiment.Setup, experiment.Procedure, experiment.Measurements,
        experiment.SuccessCriteria, experiment.FailureCriteria, experiment.Limitations, experiment.RequiredArtifacts, experiment.PriorExperimentId, experiment.RepeatReason));
    private static void Array(string[]? values, int maximum, string label, bool distinct = true)
    {
        if (values is null || values.Length > maximum || values.Any(string.IsNullOrWhiteSpace) || distinct && values.Distinct(StringComparer.Ordinal).Count() != values.Length)
            throw AtlasProblem.Invalid($"The backup contains missing, excessive, or repeated {label}.");
    }
    private static void CheckRepeatCycles(IReadOnlyDictionary<string, CampaignExperimentSpecification> experiments)
    {
        var finished = new HashSet<string>();
        foreach (var experiment in experiments.Values)
        {
            if (finished.Contains(experiment.Id)) continue;
            var path = new HashSet<string>(); var cursor = experiment;
            while (!finished.Contains(cursor.Id))
            {
                if (!path.Add(cursor.Id)) throw AtlasProblem.Invalid("Experiment repeat links contain a cycle.");
                if (cursor.PriorExperimentId is null) break;
                cursor = experiments[cursor.PriorExperimentId];
            }
            finished.UnionWith(path);
        }
    }
}
