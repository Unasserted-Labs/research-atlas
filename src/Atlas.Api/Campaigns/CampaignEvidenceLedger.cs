using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Atlas.Api.Data;
using Atlas.Api.Integrations;
using Atlas.Api.Research;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Api.Campaigns;

public static class CampaignEvidenceLedger
{
    /// <summary>The caller holds WorkRuntime.Writes and commits with the agent request.</summary>
    public static CampaignEvidenceReceipt RecordReceivedUnderGate(AtlasDb db, ResearchCampaign campaign,
        string requestId, string nodeId, string title, DateTime receivedAt)
    {
        var receipt = db.Set<CampaignEvidenceReceipt>().Local.FirstOrDefault(r => r.CampaignId == campaign.Id && r.RequestId == requestId);
        if (receipt is not null) return receipt;
        receipt = new() { Id = requestId, CampaignId = campaign.Id, RequestId = requestId, NodeId = nodeId,
            Title = WorkflowService.Bound(title, 300), ReceivedAt = receivedAt };
        db.Add(receipt); return receipt;
    }

    /// <summary>Acceptance attaches externally reported evidence. It neither evaluates nor verifies it.</summary>
    public static async Task<CampaignEvidenceReceipt> RecordAcceptedUnderGateAsync(AtlasDb db, string campaignId,
        string requestId, string findingId, CancellationToken ct)
    {
        var receipt = db.Set<CampaignEvidenceReceipt>().Local.FirstOrDefault(r => r.CampaignId == campaignId && r.RequestId == requestId)
            ?? await db.Set<CampaignEvidenceReceipt>().SingleOrDefaultAsync(r => r.CampaignId == campaignId && r.RequestId == requestId, ct);
        if (receipt is null)
        {
            var request = db.Set<AgentRequest>().Local.FirstOrDefault(r => r.Id == requestId)
                ?? await db.Set<AgentRequest>().SingleAsync(r => r.Id == requestId, ct);
            var campaign = await db.Set<ResearchCampaign>().SingleAsync(c => c.Id == campaignId, ct);
            receipt = RecordReceivedUnderGate(db, campaign, requestId, request.ScopeNodeId, Title(request), request.CreatedAt);
        }
        if (receipt.FindingId is not null && receipt.FindingId != findingId) throw AtlasProblem.Conflict("The experiment receipt already refers to different evidence.");
        receipt.FindingId = findingId; receipt.AcceptedAt ??= DateTime.UtcNow;
        if (receipt.Status == "received") receipt.Status = "accepted";
        await CampaignLifecycleLedger.MarkResultAcceptedUnderGateAsync(db, receipt.Id, ct);
        return receipt;
    }

    // Old accepted reports retain their IDs and provenance. Unknown historical evaluation stays unknown.
    public static async Task ReconcileHistoricalUnderGateAsync(AtlasDb db, ResearchCampaign campaign, CancellationToken ct)
    {
        var known = await db.Set<CampaignEvidenceReceipt>().Where(r => r.CampaignId == campaign.Id).Select(r => r.RequestId).ToListAsync(ct);
        known.AddRange(db.Set<CampaignEvidenceReceipt>().Local.Where(r => r.CampaignId == campaign.Id).Select(r => r.RequestId));
        var requests = await db.Set<AgentRequest>().Where(r => r.CampaignId == campaign.Id && r.Kind == "experiment").ToListAsync(ct);
        foreach (var request in requests.Where(r => !known.Contains(r.Id)))
        {
            var receipt = RecordReceivedUnderGate(db, campaign, request.Id, request.ScopeNodeId, Title(request), request.CreatedAt);
            if (request.FindingId is not null && request.Status == "approved")
            { receipt.FindingId = request.FindingId; receipt.AcceptedAt = request.UpdatedAt; receipt.Status = "accepted"; }
            if (request.Status == "rejected") { receipt.Status = "rejected"; receipt.RejectedAt = request.UpdatedAt; }
        }
    }

    public static async Task<CampaignEvidencePacket> PrepareAsync(AtlasDb db, ResearchCampaign campaign, int characterBudget, CancellationToken ct,
        int? inputTokenBudget = null)
    {
        var receipts = await db.Set<CampaignEvidenceReceipt>().AsNoTracking().Where(r => r.CampaignId == campaign.Id && r.AcceptedAt != null)
            .OrderBy(r => r.EvaluatedAt != null).ThenBy(r => r.AcceptedAt).ThenBy(r => r.Id).ToListAsync(ct);
        var findingIds = receipts.Select(r => r.FindingId).OfType<string>().ToArray();
        var findings = await db.Findings.AsNoTracking().Where(f => findingIds.Contains(f.Id)).ToDictionaryAsync(f => f.Id, ct);
        var nodes = await db.Nodes.AsNoTracking().Where(n => n.WorkspaceId == campaign.WorkspaceId && n.ArchivedAt == null).ToListAsync(ct);
        var allowed = ContextBuilder.Descendants(nodes, campaign.ScopeNodeId).Select(n => n.Id).ToHashSet();
        var included = new List<CampaignEvidenceInput>(); var omitted = new List<string>();
        var remaining = Math.Max(0, characterBudget);
        var remainingTokens = inputTokenBudget is null ? int.MaxValue : Math.Max(0, inputTokenBudget.Value);
        var priorReviewIds = receipts.Where(r => r.EvaluatedAt is not null && r.LastReviewId is not null).Select(r => r.LastReviewId!).Distinct().ToArray();
        var priorReviews = await db.Set<CampaignReviewReceipt>().AsNoTracking().Where(r => priorReviewIds.Contains(r.Id) && r.CampaignId == campaign.Id
            && r.ObjectiveVersion <= campaign.Version && r.CompletedAt != null && (r.Status == "completed" || r.Status == "partial")).ToDictionaryAsync(r => r.Id, ct);
        var priorCandidates = receipts.Where(r => r.EvaluatedAt is not null && r.LastReviewId is not null
                && r.FindingId is not null && findings.TryGetValue(r.FindingId, out var finding) && allowed.Contains(finding.NodeId)
                && !string.IsNullOrWhiteSpace(r.Assessment) && r.Assessment.Length <= 4000
                && priorReviews.TryGetValue(r.LastReviewId, out var review) && review.EvaluatedEvidenceIds.Contains(r.Id))
            .OrderByDescending(r => priorReviews[r.LastReviewId!].CompletedAt).ThenBy(r => r.Id)
            .Select(r => new CampaignPriorEvidenceAssessment(r.Id, r.FindingId!, r.LastReviewId!, r.Title, r.EvaluatedAt!.Value,
                r.Assessment, WorkflowService.Bound(priorReviews[r.LastReviewId!].Summary, 1000), priorReviews[r.LastReviewId!].Summary.Length > 1000)).ToArray();
        var carried = new List<CampaignPriorEvidenceAssessment>();
        var carryCharacters = Math.Min(12000, remaining / 4); var carryTokens = Math.Min(4000, remainingTokens / 4);
        foreach (var prior in priorCandidates)
        {
            var characters = JsonSerializer.Serialize(prior, Atlas.Api.Context.ContextPolicy.PromptJson).Length;
            var tokens = Atlas.Api.Context.ContextPolicy.EstimateStructuredPromptTokens(prior);
            // Preserve each selected assessment in full. A bounded carry packet is derived
            // orientation, never permission to claim its original report was read again.
            if (carried.Count >= 8 || characters > carryCharacters || tokens > carryTokens) continue;
            carried.Add(prior); remaining -= characters; remainingTokens -= tokens;
            carryCharacters -= characters; carryTokens -= tokens;
        }
        foreach (var receipt in receipts)
        {
            if (receipt.FindingId is null || !findings.TryGetValue(receipt.FindingId, out var finding) || !allowed.Contains(finding.NodeId))
            { omitted.Add(receipt.Id); continue; }
            var overhead = receipt.Title.Length + 500;
            CampaignEvidenceInput Entry(string body, bool full) => new(receipt.Id, receipt.RequestId, finding.Id, receipt.Title, body, full, receipt.AcceptedAt!.Value);
            static int Tokens(CampaignEvidenceInput entry) => Atlas.Api.Context.ContextPolicy.EstimateStructuredPromptTokens(entry);
            var complete = finding.Text.Length + overhead <= remaining && Tokens(Entry(finding.Text, true)) <= remainingTokens;
            var text = complete ? finding.Text : WorkflowService.Bound(finding.Text, Math.Min(800, Math.Max(0, remaining - overhead)));
            while (text.Length > 0 && Tokens(Entry(text, complete)) > remainingTokens)
                text = text[..(text.Length / 2)];
            if (text.Length == 0) { omitted.Add(receipt.Id); continue; }
            var entry = Entry(text, complete); included.Add(entry); remainingTokens -= Tokens(entry);
            remaining -= text.Length + overhead;
            if (!complete) omitted.Add(receipt.Id);
        }
        return new(included, omitted) { PriorAssessments = carried, OmittedPriorAssessments = priorCandidates.Length - carried.Count };
    }

    public static async Task CompleteReviewUnderGateAsync(AtlasDb db, ResearchCampaign campaign, CampaignReviewReceipt review,
        CampaignReview output, CampaignEvidencePacket packet, IReadOnlySet<string> fullyReadFindingIds, CancellationToken ct)
    {
        var assessments = output.EvidenceAssessments ?? [];
        if (assessments.Count > 100 || assessments.Select(a => a.ReceiptId).Distinct().Count() != assessments.Count)
            throw AtlasProblem.Invalid("Each accepted experiment may have one assessment per review.");
        var receipts = await db.Set<CampaignEvidenceReceipt>().Where(r => r.CampaignId == campaign.Id && r.AcceptedAt != null).ToListAsync(ct);
        var available = packet.Evidence.Where(e => e.Complete).Select(e => e.ReceiptId).ToHashSet();
        available.UnionWith(receipts.Where(r => r.FindingId is not null && fullyReadFindingIds.Contains(r.FindingId)).Select(r => r.Id));
        foreach (var assessment in assessments)
        {
            if (assessment.Disposition is not ("evaluated" or "applied" or "deferred") || string.IsNullOrWhiteSpace(assessment.Assessment) || assessment.Assessment.Length > 4000)
                throw new AtlasProblem(502, "Invalid evidence assessment", "Evidence must be evaluated, applied, or explicitly deferred with a reason. Model review cannot independently verify an experiment.");
            if (!receipts.Any(r => r.Id == assessment.ReceiptId) || assessment.Disposition != "deferred" && !available.Contains(assessment.ReceiptId))
                throw new AtlasProblem(502, "Evidence was not inspected", "The review tried to evaluate evidence whose complete report was not supplied or read. Omitted reports remain awaiting evaluation.");
        }
        var now = DateTime.UtcNow;
        foreach (var assessment in assessments)
        {
            var receipt = receipts.Single(r => r.Id == assessment.ReceiptId);
            if (assessment.Disposition == "deferred") continue;
            receipt.EvaluatedAt ??= now; receipt.LastReviewId = review.Id; receipt.Assessment = assessment.Assessment.Trim();
            if (assessment.Disposition == "applied") { receipt.AppliedAt ??= now; receipt.Status = "applied"; }
            else if (receipt.Status != "applied") receipt.Status = "evaluated";
        }
        review.IncludedEvidenceIds = available.Order().ToArray();
        review.EvaluatedEvidenceIds = assessments.Where(a => a.Disposition != "deferred").Select(a => a.ReceiptId).ToArray();
        review.AppliedEvidenceIds = assessments.Where(a => a.Disposition == "applied").Select(a => a.ReceiptId).ToArray();
        var referenced = (output.NextDecision?.EvidenceReceiptIds ?? []).Concat(output.Hypotheses.SelectMany(h => h.EvidenceReceiptIds)).ToHashSet();
        var priorReviews = await db.Set<CampaignReviewReceipt>().AsNoTracking().Where(r => r.CampaignId == campaign.Id && r.Id != review.Id
            && r.ObjectiveVersion <= campaign.Version && r.CompletedAt != null && (r.Status == "completed" || r.Status == "partial")).ToListAsync(ct);
        var nodes = await db.Nodes.AsNoTracking().Where(n => n.WorkspaceId == campaign.WorkspaceId && n.ArchivedAt == null).ToListAsync(ct);
        var allowedNodes = ContextBuilder.Descendants(nodes, campaign.ScopeNodeId).Select(n => n.Id).ToHashSet();
        review.ReusedEvidenceAssessments = packet.PriorAssessments.Where(a => referenced.Contains(a.ReceiptId) && !review.EvaluatedEvidenceIds.Contains(a.ReceiptId)
            && receipts.Any(r => r.Id == a.ReceiptId && r.FindingId == a.FindingId && r.EvaluatedAt is not null && allowedNodes.Contains(r.NodeId))
            && priorReviews.Any(r => r.Id == a.PriorReviewId && r.EvaluatedEvidenceIds.Contains(a.ReceiptId))).ToArray();
        foreach (var reused in review.ReusedEvidenceAssessments)
        {
            var receipt = receipts.Single(r => r.Id == reused.ReceiptId);
            receipt.AppliedAt ??= now; receipt.Status = "applied";
            // The original evaluation and its latest raw-reading attribution remain unchanged.
        }
        review.OmittedEvidenceIds = receipts.Where(r => r.EvaluatedAt is null && !review.EvaluatedEvidenceIds.Contains(r.Id)).Select(r => r.Id).ToArray();
        review.Status = review.OmittedEvidenceIds.Length > 0 ? "partial" : "completed";
        review.CompletedAt = now; review.Summary = output.Summary; review.DecisionRationale = output.DecisionRationale ?? "";
        review.DecisionHash = Hash(JsonSerializer.Serialize(new { output.Status, output.Conclusion, output.PrototypeBrief,
            Tasks = output.Tasks.Select(t => new { t.ScopeId, Question = CampaignApplication.QuestionKey(t.Question) }),
            Scopes = output.Scopes.Select(s => new { s.NodeId, Question = CampaignApplication.QuestionKey(s.Question) }) }));
    }

    public static string Basis(ResearchCampaign campaign, IEnumerable<CampaignTask> tasks, CampaignEvidencePacket packet) =>
        Hash(JsonSerializer.Serialize(new { campaign.Version, campaign.Objective,
            Tasks = tasks.OrderBy(t => t.Id).Select(t => new { t.Id, t.Status, t.ResultKey }),
            Evidence = packet.Evidence.OrderBy(e => e.ReceiptId).Select(e => new { e.ReceiptId, TextHash = Hash(e.Text), e.Complete }),
            PriorAssessments = packet.PriorAssessments.OrderBy(a => a.ReceiptId).Select(a => new { a.ReceiptId, a.PriorReviewId, AssessmentHash = Hash(a.Assessment) }),
            Omitted = packet.OmittedReceiptIds.Order() }));
    internal static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    private static string Title(AgentRequest request)
    {
        try { using var json = JsonDocument.Parse(request.PayloadJson); return json.RootElement.TryGetProperty("title", out var title) ? title.GetString() ?? "External experiment" : "External experiment"; }
        catch (JsonException) { return "External experiment"; }
    }
}
