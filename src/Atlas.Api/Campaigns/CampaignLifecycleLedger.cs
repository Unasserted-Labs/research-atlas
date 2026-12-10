using System.Text.Json;
using Atlas.Api.Data;
using Atlas.Api.Research;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Api.Campaigns;

public static class CampaignLifecycleLedger
{
    public static async Task PopulateLineageAsync(AtlasDb db, IReadOnlyList<CampaignReviewReceipt> reviews, CancellationToken ct)
    {
        var ids = reviews.Select(r => r.Id).ToArray();
        var lineage = await db.Set<CampaignReviewLineage>().AsNoTracking().Where(l => ids.Contains(l.ReviewId)).ToListAsync(ct);
        foreach (var review in reviews)
        {
            var record = lineage.SingleOrDefault(l => l.ReviewId == review.Id);
            if (record is null) continue; // Historical provenance was not recorded, not a recorded absence.
            review.InvestigationTaskIds = record.InvestigationTaskIds; review.NewInvestigationTaskIds = record.NewInvestigationTaskIds;
            review.FreshResearchPerformed = record.FreshResearchPerformed; review.MilestoneId = record.MilestoneId;
        }
    }

    public static async Task RecordLineageUnderGateAsync(AtlasDb db, ResearchCampaign campaign, CampaignReviewReceipt review,
        CampaignReview output, string? milestoneId, IReadOnlyList<CampaignTask> tasks, CancellationToken ct)
    {
        if (output.IncludedTaskIds.Any(id => tasks.All(t => t.Id != id))) throw AtlasProblem.Invalid("The review lineage referenced an unknown task.");
        var completed = tasks.Where(t => t.Status == "completed" && output.IncludedTaskIds.Contains(t.Id)).ToArray();
        var priorReviewAt = await db.Set<CampaignReviewReceipt>().Where(r => r.CampaignId == campaign.Id && r.Id != review.Id && r.CompletedAt != null && (r.Status == "completed" || r.Status == "partial"))
            .Select(r => (DateTime?)r.CreatedAt).MaxAsync(ct);
        var candidateTasks = completed.Where(t => t.CompletedAt is not null && (priorReviewAt is null || t.CompletedAt > priorReviewAt)).ToArray();
        var candidateIds = candidateTasks.Select(t => t.Id).ToArray();
        var observed = await db.Set<CampaignInvocation>().AsNoTracking().Where(i => i.CampaignId == campaign.Id && i.ObjectiveVersion == campaign.Version
            && i.TaskId != null && candidateIds.Contains(i.TaskId) && i.Purpose == "investigation" && i.ResearchEnabled
            && i.Outcome == "completed" && i.CompletedAt != null).ToListAsync(ct);
        var fresh = candidateTasks.Where(t => observed.Any(i => i.TaskId == t.Id && (priorReviewAt is null || i.CompletedAt > priorReviewAt)))
            .Select(t => t.Id).ToArray();
        var uninstrumented = candidateTasks.Any(t => observed.All(i => i.TaskId != t.Id));
        var coverageKnown = output.TaskLineageRecorded || output.IncludedTaskIds.Count > 0 || tasks.All(t => t.Status != "completed");
        var lineage = new CampaignReviewLineage { CampaignId = campaign.Id, ReviewId = review.Id, MilestoneId = milestoneId,
            InvestigationTaskIds = completed.Select(t => t.Id).ToArray(), NewInvestigationTaskIds = fresh,
            FreshResearchPerformed = fresh.Length > 0 ? true : uninstrumented || !coverageKnown ? null : false };
        db.Add(lineage);
    }

    public static async Task<CampaignLifecycle> ReadAsync(AtlasDb db, ResearchCampaign campaign, CancellationToken ct)
    {
        var milestones = await db.Set<CampaignMilestone>().AsNoTracking().Where(m => m.CampaignId == campaign.Id).OrderByDescending(m => m.CreatedAt).ToListAsync(ct);
        var hypotheses = await db.Set<CampaignHypothesis>().AsNoTracking().Where(h => h.CampaignId == campaign.Id).OrderByDescending(h => h.UpdatedAt).ToListAsync(ct);
        var experiments = await db.Set<CampaignExperimentSpecification>().AsNoTracking().Where(e => e.CampaignId == campaign.Id).OrderByDescending(e => e.CreatedAt).ToListAsync(ct);
        var results = await db.Set<CampaignExperimentResult>().AsNoTracking().Where(r => r.CampaignId == campaign.Id).OrderByDescending(r => r.ReceivedAt).ToListAsync(ct);
        var decisions = await db.Set<CampaignResearchDecision>().AsNoTracking().Where(d => d.CampaignId == campaign.Id).OrderByDescending(d => d.CreatedAt).ToListAsync(ct);
        return new(milestones, hypotheses, experiments, results, decisions,
            milestones.FirstOrDefault(m => m.Status is "active" or "blocked" && m.ObjectiveVersion == campaign.Version)?.Id, decisions.FirstOrDefault());
    }

    public static object PromptView(CampaignLifecycle lifecycle) => new
    {
        CurrentMilestone = lifecycle.Milestones.FirstOrDefault(m => m.Id == lifecycle.CurrentMilestoneId),
        RecentMilestones = lifecycle.Milestones.Take(3).Select(m => new { m.Id, m.Title, Question = WorkflowService.Bound(m.Question, 400), m.Status, Outcome = WorkflowService.Bound(m.OutcomeSummary, 400) }),
        Hypotheses = lifecycle.Hypotheses.Take(4).Select(h => new { h.Id, h.Title, Statement = WorkflowService.Bound(h.Statement, 600), h.Status,
            h.EvidenceReceiptIds, Limitations = WorkflowService.Bound(h.Limitations, 400) }),
        ExperimentSpecifications = lifecycle.Experiments.Take(3).Select(e => new { e.Id, e.NodeId, e.MilestoneId, e.HypothesisId, e.Title, e.Status,
            Question = WorkflowService.Bound(e.Question, 500), Setup = WorkflowService.Bound(e.Setup, 300), Procedure = WorkflowService.Bound(e.Procedure, 300),
            Measurements = WorkflowService.Bound(e.Measurements, 500), SuccessCriteria = WorkflowService.Bound(e.SuccessCriteria, 400),
            FailureCriteria = WorkflowService.Bound(e.FailureCriteria, 400), e.PriorExperimentId }),
        ExperimentResults = lifecycle.Results.Take(4).Select(r => new { r.Id, r.ExperimentId, r.ReceiptId, r.ClaimedOutcome, r.CodeRevision,
            Limitations = WorkflowService.Bound(r.Limitations, 300), ResultExcerpt = WorkflowService.Bound(r.ObservedOutcome, 400), DetailIsInOriginalReceipt = true }),
        PreviousDecisions = lifecycle.Decisions.Take(2).Select(d => new { d.Id, d.MilestoneId, d.Action, Rationale = WorkflowService.Bound(d.Rationale, 800),
            d.EvidenceReceiptIds, d.ExperimentIds, d.InvestigationTaskIds }),
        Coverage = new { Milestones = lifecycle.Milestones.Count, Hypotheses = lifecycle.Hypotheses.Count, Experiments = lifecycle.Experiments.Count,
            Results = lifecycle.Results.Count, Truncated = true, Notice = "Lifecycle entries are bounded orientation. Use original accepted evidence for evaluations; omitted experiments are not absent. Duplicate specifications are checked against the full ledger." }
    };

    /// <summary>Attaches a caller-reported result to its specification without accepting or verifying it.
    /// Existing reports without a specification remain valid campaign evidence.</summary>
    public static async Task<CampaignExperimentResult?> BindResultUnderGateAsync(AtlasDb db, string campaignId, string receiptId,
        string? experimentId, string? milestoneId, string claimedOutcome, string observedOutcome, string? codeRevision,
        string? limitations, IReadOnlyList<string>? artifactUrls, CancellationToken ct)
    {
        if (milestoneId is not null && !await db.Set<CampaignMilestone>().AnyAsync(m => m.Id == milestoneId && m.CampaignId == campaignId, ct))
            throw AtlasProblem.NotFound("Milestone in this campaign");
        if (experimentId is null) return null;
        var specification = await db.Set<CampaignExperimentSpecification>().SingleOrDefaultAsync(e => e.Id == experimentId && e.CampaignId == campaignId, ct)
            ?? throw AtlasProblem.NotFound("Experiment specification in this campaign");
        if (milestoneId is not null && specification.MilestoneId != milestoneId)
            throw AtlasProblem.Conflict("This experiment belongs to a different milestone.");
        var receipt = db.Set<CampaignEvidenceReceipt>().Local.FirstOrDefault(r => r.Id == receiptId)
            ?? await db.Set<CampaignEvidenceReceipt>().SingleOrDefaultAsync(r => r.Id == receiptId && r.CampaignId == campaignId, ct)
            ?? throw AtlasProblem.NotFound("Experiment submission receipt");
        if (receipt.CampaignId != campaignId || receipt.NodeId != specification.NodeId)
            throw AtlasProblem.Conflict("Report this experiment under its specified research topic and campaign.");
        var existing = db.Set<CampaignExperimentResult>().Local.FirstOrDefault(r => r.ReceiptId == receiptId)
            ?? await db.Set<CampaignExperimentResult>().SingleOrDefaultAsync(r => r.CampaignId == campaignId && r.ReceiptId == receiptId, ct);
        if (existing is not null)
        {
            if (existing.ExperimentId != experimentId) throw AtlasProblem.Conflict("This receipt already belongs to another experiment.");
            return existing;
        }
        var result = new CampaignExperimentResult { CampaignId = campaignId, ExperimentId = specification.Id, ReceiptId = receipt.Id,
            ClaimedOutcome = claimedOutcome, ObservedOutcome = observedOutcome, CodeRevision = codeRevision, Limitations = limitations ?? "",
            ArtifactUrls = (artifactUrls ?? []).ToArray(), ReceivedAt = receipt.ReceivedAt };
        db.Add(result); return result;
    }

    public static async Task MarkResultAcceptedUnderGateAsync(AtlasDb db, string receiptId, CancellationToken ct)
    {
        var result = db.Set<CampaignExperimentResult>().Local.FirstOrDefault(r => r.ReceiptId == receiptId)
            ?? await db.Set<CampaignExperimentResult>().SingleOrDefaultAsync(r => r.ReceiptId == receiptId, ct);
        if (result is null) return;
        var experiment = await db.Set<CampaignExperimentSpecification>().SingleAsync(e => e.Id == result.ExperimentId, ct);
        if (experiment.Status == "awaitingResult") experiment.Status = "reported";
    }

    public static async Task ApplyReviewUnderGateAsync(AtlasDb db, ResearchCampaign campaign, CampaignReviewReceipt review,
        CampaignReview output, string? milestoneId, IReadOnlySet<string> permittedNodeIds, IReadOnlyList<CampaignTask> tasks, CancellationToken ct)
    {
        if (output.Hypotheses.Count > 6 || output.Experiments.Count > 3)
            throw new AtlasProblem(502, "Invalid lifecycle review", "A review can update at most six hypotheses and propose three discriminating experiments.");
        var receipts = await db.Set<CampaignEvidenceReceipt>().Where(r => r.CampaignId == campaign.Id).ToListAsync(ct);
        var evaluated = review.EvaluatedEvidenceIds.Concat(review.ReusedEvidenceAssessments.Select(a => a.ReceiptId)).ToHashSet();
        var hypotheses = await db.Set<CampaignHypothesis>().Where(h => h.CampaignId == campaign.Id).ToListAsync(ct);
        foreach (var proposed in output.Hypotheses)
        {
            InputRules.Text(proposed.Title, "Hypothesis title", 300); InputRules.Text(proposed.Statement, "Hypothesis", 4000);
            if (proposed.Status is not ("proposed" or "supported" or "contradicted" or "uncertain")
                || proposed.EvidenceReceiptIds is null || proposed.EvidenceReceiptIds.Count > 50 || proposed.Limitations is null || proposed.Limitations.Length > 4000)
                throw AtlasProblem.Invalid("A hypothesis needs a supported status and explicit limitations; verification is not a model-controlled status.");
            var existing = proposed.Id is null ? hypotheses.FirstOrDefault(h => h.MilestoneId == milestoneId
                && CampaignApplication.QuestionKey(h.Statement) == CampaignApplication.QuestionKey(proposed.Statement))
                : hypotheses.FirstOrDefault(h => h.Id == proposed.Id) ?? throw AtlasProblem.Invalid("The hypothesis belongs to a different campaign.");
            var unchanged = existing is not null && existing.Status == proposed.Status && existing.Statement == proposed.Statement
                && existing.EvidenceReceiptIds.Order().SequenceEqual(proposed.EvidenceReceiptIds.Order());
            if (!unchanged && proposed.EvidenceReceiptIds.Any(id => !evaluated.Contains(id)))
                throw AtlasProblem.Invalid("Changing a hypothesis requires evidence evaluated in this review or a prior assessment actually supplied to it.");
            if (proposed.Status is "supported" or "contradicted" && proposed.EvidenceReceiptIds.Count == 0)
                throw AtlasProblem.Invalid("Support or contradiction must name evaluated experiment evidence; otherwise keep the hypothesis proposed or uncertain.");
            if (existing is null)
            { existing = new() { CampaignId = campaign.Id, MilestoneId = milestoneId }; db.Add(existing); hypotheses.Add(existing); }
            existing.Title = proposed.Title.Trim(); existing.Statement = proposed.Statement.Trim(); existing.Status = proposed.Status;
            existing.EvidenceReceiptIds = proposed.EvidenceReceiptIds.Distinct().ToArray(); existing.Limitations = proposed.Limitations; existing.UpdatedAt = DateTime.UtcNow;
        }
        var specifications = await db.Set<CampaignExperimentSpecification>().Where(e => e.CampaignId == campaign.Id).ToListAsync(ct);
        var selectedExperiments = new List<string>();
        foreach (var proposed in output.Experiments)
        {
            ValidateExperiment(proposed, permittedNodeIds);
            if (proposed.HypothesisId is not null && hypotheses.All(h => h.Id != proposed.HypothesisId))
                throw AtlasProblem.Invalid("The experiment must refer to a hypothesis in this campaign.");
            var key = SpecificationKey(proposed);
            var same = specifications.Where(e => e.SpecificationKey == key).OrderByDescending(e => e.CreatedAt).FirstOrDefault();
            var prior = proposed.PriorExperimentId is null ? null : specifications.FirstOrDefault(e => e.Id == proposed.PriorExperimentId)
                ?? throw AtlasProblem.Invalid("The prior experiment must belong to this campaign.");
            if (same is not null && same.Status == "awaitingResult" && proposed.PriorExperimentId is null)
            { selectedExperiments.Add(same.Id); continue; }
            if (same is not null && prior?.Id != same.Id)
                throw new AtlasProblem(502, "Duplicate experiment", "This experiment already has a specification or result. Inspect its report; a repeat must identify the prior experiment and explain the changed conditions or independent-replay value.");
            if (prior is not null && (string.IsNullOrWhiteSpace(proposed.RepeatReason) || proposed.RepeatReason.Trim().Length < 20))
                throw AtlasProblem.Invalid("A repeated experiment needs a concrete reason explaining its additional discriminating value.");
            var linkedHypothesisId = proposed.HypothesisId;
            if (linkedHypothesisId is null && output.Hypotheses.Count == 1)
                linkedHypothesisId = hypotheses.FirstOrDefault(h => h.MilestoneId == milestoneId
                    && CampaignApplication.QuestionKey(h.Statement) == CampaignApplication.QuestionKey(output.Hypotheses[0].Statement))?.Id;
            var experiment = new CampaignExperimentSpecification { CampaignId = campaign.Id, MilestoneId = milestoneId,
                HypothesisId = linkedHypothesisId, NodeId = proposed.NodeId, Title = proposed.Title.Trim(), Question = proposed.Question.Trim(),
                Setup = proposed.Setup.Trim(), Procedure = proposed.Procedure.Trim(), Measurements = proposed.Measurements.Trim(),
                SuccessCriteria = proposed.SuccessCriteria.Trim(), FailureCriteria = proposed.FailureCriteria.Trim(), Limitations = proposed.Limitations,
                RequiredArtifacts = proposed.RequiredArtifacts.ToArray(), PriorExperimentId = prior?.Id, RepeatReason = proposed.RepeatReason,
                SpecificationKey = key, ReviewId = review.Id };
            db.Add(experiment); specifications.Add(experiment); selectedExperiments.Add(experiment.Id);
        }
        foreach (var result in await db.Set<CampaignExperimentResult>().Where(r => r.CampaignId == campaign.Id).ToListAsync(ct))
            if (receipts.Any(r => r.Id == result.ReceiptId && r.EvaluatedAt is not null))
            { var experiment = specifications.Single(e => e.Id == result.ExperimentId); experiment.Status = "evaluated"; }
        if (output.MilestoneAssessment is { } milestoneAssessment)
        {
            if (milestoneAssessment.MilestoneId != milestoneId || milestoneAssessment.Status is not ("active" or "completed" or "blocked")
                || string.IsNullOrWhiteSpace(milestoneAssessment.OutcomeSummary) || milestoneAssessment.OutcomeSummary.Length > 4000)
                throw AtlasProblem.Invalid("The milestone assessment must refer to the active milestone and explain its outcome.");
            if (milestoneAssessment.Status == "completed" && review.OmittedEvidenceIds.Length > 0)
                throw AtlasProblem.Invalid("An active milestone cannot be completed while accepted evidence still awaits evaluation.");
            var milestone = await db.Set<CampaignMilestone>().SingleAsync(m => m.Id == milestoneId && m.CampaignId == campaign.Id, ct);
            milestone.Status = milestoneAssessment.Status; milestone.OutcomeSummary = milestoneAssessment.OutcomeSummary; milestone.UpdatedAt = DateTime.UtcNow;
        }
        var proposedDecision = output.NextDecision ?? new(
            output.Status == "concluded" ? "conclude" : output.Status == "needsExperiment" ? "experiment" : output.Status == "noProgress" ? "blocked"
                : output.Tasks.Count + output.Scopes.Count > 0 ? "investigate" : "reuse",
            string.IsNullOrWhiteSpace(output.DecisionRationale) ? output.Summary : output.DecisionRationale, "", review.AppliedEvidenceIds);
        if (proposedDecision.Action is not ("reuse" or "investigate" or "experiment" or "implement" or "reconsider" or "conclude" or "blocked")
            || string.IsNullOrWhiteSpace(proposedDecision.Rationale) || proposedDecision.Rationale.Length > 6000
            || proposedDecision.Question is null || proposedDecision.Question.Length > 4000 || proposedDecision.EvidenceReceiptIds is null
            || proposedDecision.EvidenceReceiptIds.Any(id => !evaluated.Contains(id)))
            throw AtlasProblem.Invalid("The next action needs a concrete rationale and references to evidence evaluated in this review or prior assessments actually supplied to it.");
        var taskIds = tasks.Where(t => t.ObjectiveVersion == campaign.Version && t.Status == "queued").Select(t => t.Id).ToArray();
        var decision = new CampaignResearchDecision { CampaignId = campaign.Id, MilestoneId = milestoneId, ReviewId = review.Id,
            Action = proposedDecision.Action, Rationale = proposedDecision.Rationale, Question = proposedDecision.Question,
            EvidenceReceiptIds = proposedDecision.EvidenceReceiptIds.Distinct().ToArray(), InvestigationTaskIds = taskIds,
            ExperimentIds = selectedExperiments.Distinct().ToArray() };
        if (decision.Action == "investigate" && taskIds.Length == 0 && output.Scopes.Count == 0)
        { decision.Action = "blocked"; decision.Rationale += " No new authorized investigation was queued."; }
        db.Add(decision); review.DecisionRationale = decision.Rationale;
    }

    private static void ValidateExperiment(ProposedCampaignExperiment proposed, IReadOnlySet<string> allowed)
    {
        if (!allowed.Contains(proposed.NodeId)) throw AtlasProblem.Invalid("The experiment topic must stay inside the campaign knowledge scope.");
        InputRules.Text(proposed.Title, "Experiment title", 300); InputRules.Text(proposed.Question, "Experiment question", 4000);
        InputRules.Text(proposed.Setup, "Experiment setup", 6000); InputRules.Text(proposed.Procedure, "Experiment procedure", 6000);
        InputRules.Text(proposed.Measurements, "Measured variables", 4000); InputRules.Text(proposed.SuccessCriteria, "Success criteria", 4000);
        InputRules.Text(proposed.FailureCriteria, "Failure criteria", 4000);
        if (proposed.Limitations is null || proposed.Limitations.Length > 4000 || proposed.RequiredArtifacts is null || proposed.RequiredArtifacts.Count is < 1 or > 12
            || proposed.RequiredArtifacts.Any(a => string.IsNullOrWhiteSpace(a) || a.Length > 600) || proposed.RepeatReason?.Length > 4000)
            throw AtlasProblem.Invalid("An experiment must identify reproducible artifacts and explicit limitations.");
    }
    internal static string SpecificationKey(ProposedCampaignExperiment experiment) => CampaignEvidenceLedger.Hash(JsonSerializer.Serialize(new
    {
        experiment.NodeId, Question = CampaignApplication.QuestionKey(experiment.Question), Setup = CampaignApplication.QuestionKey(experiment.Setup),
        Procedure = CampaignApplication.QuestionKey(experiment.Procedure), Measurements = CampaignApplication.QuestionKey(experiment.Measurements),
        Pass = CampaignApplication.QuestionKey(experiment.SuccessCriteria), Fail = CampaignApplication.QuestionKey(experiment.FailureCriteria)
    }));
}
