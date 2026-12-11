using System.Text.Json;
using Atlas.Api.Campaigns;
using Atlas.Api.Context;
using Atlas.Api.Conversations;
using Atlas.Api.Data;
using Atlas.Api.Research;
using Atlas.Api.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Api.Integrations;

public record AskAtlasRequest(string Question, string? NodeId = null, string? ConversationId = null);
public record ResearchWithAtlasRequest(string? Objective = null, string? NodeId = null, string? ConversationId = null,
    string? CampaignId = null, int? ExpectedVersion = null, AuthorizedResearchScopeRequest? AuthorizedScope = null,
    CampaignBudgetRequest? Budget = null, string? RetryScopeId = null, string? RetryTaskId = null);
public record AtlasBriefRequest(string CampaignId);
public record ReportAtlasExperimentRequest(AgentExperimentRequest Experiment, bool ContinueResearch = true);
public record AtlasWorkflowStatusRequest(string? CampaignId = null, string? ReportId = null);
public record AtlasNextAction(string Kind, string Reason, string? Tool = null, string? Action = null, object? Arguments = null, string? WorkspaceId = null);

/// <summary>Convenience operations over Atlas's existing services and authority.
/// They do not execute code, validate reported measurements, or change grant policy.</summary>
public sealed class AgentWorkflows(AtlasDb db, WorkRuntime runtime, WorkspaceScope workspace,
    GrantAuthorization authorization, AgentActionContext actor, ConversationApplication conversations,
    AtlasApplication chat, CampaignApplication campaigns, AgentApplication agents, IntegrationApplication integration,
    ContextPolicy contextPolicy, IConfiguration configuration)
{
    private IntegrationGrant Grant => actor.Grant ?? throw new InvalidOperationException("A delegated action context is required.");

    public async Task<object> AskAsync(AskAtlasRequest request, CancellationToken ct)
    {
        await RequireCurrentAsync(ct);
        var question = ContextPolicy.Message(request.Question);
        var selected = await workspace.RequireAsync(ct);
        Conversation conversation;
        if (request.ConversationId is null)
        {
            var node = await workspace.RequireNodeAsync(request.NodeId ?? selected.RootNodeId, ct);
            conversation = await conversations.CreateAsync(new(WorkflowService.Bound(question, 100), "ask", [node.Id], ContextProfile: contextPolicy.DefaultProfileId()), ct);
        }
        else
        {
            conversation = await conversations.RequireAsync(request.ConversationId, ct);
            if (request.NodeId is not null && !await conversations.ContainsAsync(conversation.ScopeNodeIds, request.NodeId, ct))
                throw AtlasProblem.Invalid("The requested topic is outside this conversation. Choose its conversation or start a new scoped discussion.");
            if (conversation.Mode != "ask" && !await ConversationCampaignContext.IsDiscussionAsync(db, conversation, ct))
                throw AtlasProblem.Invalid("ask_atlas uses a discussion conversation. Omit conversationId to create one, or select a campaign-linked discussion.");
        }
        await RequireCurrentAsync(ct);
        // Ordinary discussion never interprets a pasted /research command as a
        // mutation. Starting or resuming work has its own explicitly named tool.
        var answer = await chat.ChatConversationAsync(conversation.Id,
            new(question, RequestId: "workflow:" + actor.ActionId, Unified: false), ct);
        return new { WorkspaceId = selected.Id, ConversationId = conversation.Id, ScopeNodeIds = conversation.ScopeNodeIds, Answer = answer,
            Notice = "A scoped discussion answer. Web lookup follows global conversation settings. This tool does not start or approve a research campaign; use research_with_atlas for investigative work." };
    }

    public async Task<object> ResearchAsync(ResearchWithAtlasRequest request, CancellationToken ct)
    {
        if (request.RetryTaskId is not null && request.RetryScopeId is null)
            throw AtlasProblem.Invalid("A focused retry requires retryScopeId and the original campaignId.");
        if (request.RetryScopeId is not null && (request.CampaignId is null || request.ExpectedVersion is null))
            throw AtlasProblem.Invalid("A focused retry requires campaignId, expectedVersion and retryScopeId. Read the failure before retrying it.");
        if (request.CampaignId is not null)
        {
            await RequireCurrentAsync(ct);
            if (request.AuthorizedScope is not null || request.Budget is not null)
                throw AtlasProblem.Conflict("Existing campaigns retain their approved boundaries and allowance. Use campaign.decide or campaign.budget for an explicit change; resume never expands them.");
            var detail = await campaigns.DetailAsync(request.CampaignId, ct);
            if (request.Objective is not null && request.Objective.Trim() != detail.Campaign.Objective)
                throw AtlasProblem.Conflict("The supplied objective differs from the existing goal. Use campaign.control with action=redirect to revise it, preserving its history.");
            if (request.ExpectedVersion is not null && request.ExpectedVersion != detail.Campaign.Version)
                throw AtlasProblem.Conflict("The research objective changed. Read its current brief before resuming.");
            if (request.NodeId is not null && request.NodeId != detail.Campaign.ScopeNodeId)
                throw AtlasProblem.Conflict("An existing campaign keeps its fixed research scope. Omit nodeId when resuming it, or explicitly redirect the goal.");
            if (request.ConversationId is not null && request.ConversationId != detail.Campaign.ConversationId
                && !(detail.Conversations ?? []).Any(link => link.ConversationId == request.ConversationId))
                throw AtlasProblem.Conflict("That conversation does not follow this campaign. Link the existing goal explicitly before resuming from another chat.");
            if (request.RetryScopeId is not null)
                await campaigns.RetryAsync(detail.Campaign.Id, new(request.ExpectedVersion!.Value, request.RetryScopeId, request.RetryTaskId), ct);
            else if (detail.Campaign.Status is not ("running" or "queued"))
                await campaigns.ControlAsync(detail.Campaign.Id, new("resume", detail.Campaign.Version, UseGlobalSettings: true), ct);
            return await StatusAsync(new(detail.Campaign.Id), ct);
        }
        if (request.Objective is null) throw AtlasProblem.Invalid("Provide an objective for new research, or campaignId to resume the same goal.");
        var objective = ContextPolicy.Message(request.Objective);
        string id;
        await runtime.Writes.WaitAsync(ct);
        try
        {
            await authorization.RequireCurrentCapabilityAsync(Grant, GrantTokens.ControlCapability, ct);
            var selected = await workspace.RequireAsync(ct);
            Conversation conversation;
            if (request.ConversationId is null)
            {
                var initial = await workspace.RequireNodeAsync(request.NodeId ?? selected.RootNodeId, ct);
                conversation = new() { WorkspaceId = selected.Id, ScopeNodeIds = [initial.Id], Mode = "ask",
                    Title = WorkflowService.Bound(objective, 100), ContextProfile = contextPolicy.DefaultProfileId() };
                db.Add(conversation);
            }
            else conversation = await conversations.RequireAsync(request.ConversationId, ct);
            var linked = db.Set<CampaignConversationLink>().Where(l => l.ConversationId == conversation.Id).Select(l => l.CampaignId);
            var existing = await db.Set<ResearchCampaign>().Where(c => c.WorkspaceId == selected.Id
                && (c.ConversationId == conversation.Id || linked.Contains(c.Id)) && c.Status != "cancelled"
                && (c.Status != "concluded" || c.Objective == objective)).ToListAsync(ct);
            if (existing.Count > 1)
                throw AtlasProblem.Conflict("This discussion follows several research goals. Supply campaignId to select the existing goal explicitly.");
            var node = await workspace.RequireNodeAsync(request.NodeId ?? existing.SingleOrDefault()?.ScopeNodeId ?? conversation.ScopeNodeIds[0], ct);
            ResearchCampaign campaign;
            if (existing.SingleOrDefault() is { } current)
            {
                if (request.AuthorizedScope is not null || request.Budget is not null)
                    throw AtlasProblem.Conflict("This discussion already has a goal. Resume it by campaignId; use explicit area and budget actions to revise its authorization.");
                if (request.ExpectedVersion is not null && request.ExpectedVersion != current.Version)
                    throw AtlasProblem.Conflict("The research objective changed. Read its current brief before resuming.");
                if (current.Objective != objective || current.ScopeNodeId != node.Id)
                    throw AtlasProblem.Conflict("This conversation already follows another research goal or scope. Resume it by campaignId, or use campaign.control with action=redirect to change it deliberately.");
                campaign = current.Status is "running" or "queued" or "awaitingApproval" ? current
                    : await campaigns.StageControlUnderGateAsync(current.Id, new("resume", current.Version, UseGlobalSettings: true), ct);
            }
            else
            {
                // A caller's explicit scope is authority; model-generated proposals
                // are not. Delegated autonomy always starts with finite allowances.
                var budget = request.Budget ?? (request.AuthorizedScope is null ? null : new CampaignBudgetRequest());
                campaign = await campaigns.StageCreateUnderGateAsync(new(conversation.Id, node.Id, objective,
                    Budget: budget, RequestId: "workflow:" + actor.ActionId), ct, fromChat: true);
                if (request.AuthorizedScope is not null)
                    CampaignDelegation.Stage(db, campaign, request.AuthorizedScope, actor.Actor);
            }
            await db.SaveChangesAsync(ct); id = campaign.Id;
        }
        finally { runtime.Writes.Release(); }
        return await StatusAsync(new(id), ct);
    }

    public async Task<object> ReportExperimentAsync(ReportAtlasExperimentRequest request, CancellationToken ct)
    {
        if (request.Experiment.CampaignId is null)
            throw AtlasProblem.Invalid("Provide the original campaignId so Atlas can associate and evaluate this result against its goal.");
        await RequireCurrentAsync(ct);
        var selected = await workspace.RequireAsync(ct);
        var originalCampaign = await campaigns.RequireAsync(request.Experiment.CampaignId, ct);
        CampaignExperimentSpecification? specification = null;
        if (request.Experiment.ExperimentId is not null)
            specification = await db.Set<CampaignExperimentSpecification>().AsNoTracking().SingleOrDefaultAsync(
                e => e.Id == request.Experiment.ExperimentId && e.CampaignId == originalCampaign.Id, ct)
                ?? throw AtlasProblem.NotFound("Experiment specification in the original research goal");
        var experiment = request.Experiment with { NodeId = request.Experiment.NodeId ?? specification?.NodeId ?? originalCampaign.ScopeNodeId,
            MilestoneId = request.Experiment.MilestoneId ?? specification?.MilestoneId };
        var report = await agents.SubmitExperimentAsync(Grant, experiment, ct, operatorWorkspaceId: selected.Id);
        // A report is durable before acceptance or continuation. If the following
        // step is blocked, return those actual states instead of losing its ID.
        string continuation = "notRequested"; string? blocked = null;
        try
        {
            await RequireCurrentAsync(ct);
            report = await integration.DecideAsync(report.Id, new(true), ct, actor.Actor);
            if (request.ContinueResearch)
            {
                await RequireCurrentAsync(ct);
                var detail = await campaigns.DetailAsync(request.Experiment.CampaignId, ct);
                if (detail.Campaign.Status is "running" or "queued") continuation = "alreadyRunning";
                else
                {
                    var resumed = await campaigns.ControlAsync(detail.Campaign.Id, new("resume", detail.Campaign.Version, UseGlobalSettings: true), ct);
                    continuation = resumed.Campaign.Status == "awaitingApproval" ? "awaitingApproval" : "queued";
                }
            }
        }
        catch (AtlasProblem error) when (error.Status is 400 or 409)
        { continuation = "blocked"; blocked = error.Message; }
        var state = await ReportStateAsync(report.Id, ct);
        return new { WorkspaceId = selected.Id, CampaignId = request.Experiment.CampaignId, ReportId = report.Id, Report = state,
            Continuation = new { Requested = request.ContinueResearch, Status = continuation, Reason = blocked },
            NextAction = new AtlasNextAction(continuation == "blocked" ? "resolveBlock" : continuation == "awaitingApproval" ? "reviewArea" : request.ContinueResearch ? "awaitEvaluation" : "resumeWhenReady",
                blocked ?? (continuation == "awaitingApproval" ? "The report is accepted, but this campaign still requires an area decision before work can continue. Read its pending areas and decide explicitly."
                    : "Acceptance retains the report as unverified evidence. Evaluation and application are separate recorded states."),
                "get_atlas_status", Arguments: new { campaignId = request.Experiment.CampaignId, reportId = report.Id, workspaceId = selected.Id }, WorkspaceId: selected.Id),
            Notice = "No code or artifact URL was executed. The submitted measurements remain externally reported and unverified. Exact action retries return the original receipt; query get_atlas_status for the latest evidence state." };
    }

    public async Task<object> BriefAsync(AtlasBriefRequest request, CancellationToken ct)
    {
        await RequireCurrentAsync(ct);
        var detail = await campaigns.DetailAsync(request.CampaignId, ct);
        var c = detail.Campaign; var view = View(c.Id, c.WorkspaceId);
        var accepted = detail.EvidenceReceipts?.Where(r => r.AcceptedAt is not null).OrderByDescending(r => r.AcceptedAt).ToArray() ?? [];
        var citationIds = c.CitedSourceIds.Take(12).ToArray();
        var sources = await db.Sources.AsNoTracking().Where(s => citationIds.Contains(s.Id) && db.Nodes.Any(n => n.Id == s.NodeId && n.WorkspaceId == c.WorkspaceId))
            .Select(s => new { s.Id, s.Title, s.Url, s.Origin, s.RetrievedAt }).ToListAsync(ct);
        var next = Next(detail);
        var projection = new { c.Id, CampaignId = c.Id, c.WorkspaceId, c.ConversationId, c.ScopeNodeId,
            Objective = view.Text("objective", c.Objective, 2400), ObjectiveVersion = c.Version, c.Status, c.Phase,
            Summary = view.Text("summary", c.Summary, 2400), Conclusion = view.Text("conclusion", c.Conclusion, 2400),
            PrototypeBrief = view.Text("prototypeBrief", c.PrototypeBrief, 1600),
            OpenQuestions = view.Rows("openQuestions", c.OpenQuestions.Select((q, i) => view.Text($"openQuestions[{i}]", q, 400)), 8, 2000),
            Basis = Basis(view, detail), Lifecycle = Lifecycle(view, detail), Handoff = Handoff(view, detail),
            Evidence = view.Rows("evidence", accepted.Select(r => new { r.Id, r.RequestId, r.FindingId, r.Title, r.Status,
                r.AcceptedAt, r.EvaluatedAt, r.AppliedAt, Assessment = view.Text($"evidence[{r.Id}].assessment", r.Assessment, 600),
                OriginalFinding = r.FindingId is null ? null : new { Tool = "perform_atlas_action", Action = "knowledge.read", WorkspaceId = c.WorkspaceId, Arguments = new { Tool = "get_finding",
                    Arguments = new { findingId = r.FindingId, offset = 0, length = 4000 }, NodeId = c.ScopeNodeId } } }), 6, 5000),
            Sources = view.Rows("sources", sources.Select(s => new { s.Id, Title = view.Text($"sources[{s.Id}].title", s.Title, 300),
                Url = view.Text($"sources[{s.Id}].url", s.Url, 1000), s.Origin, s.RetrievedAt }), 8, 4000),
            SourceReferenceCount = c.CitedSourceIds.Length, SourceRecordsNotLoaded = Math.Max(0, c.CitedSourceIds.Length - sources.Count),
            PendingEvaluation = accepted.Count(r => r.EvaluatedAt is null),
            Usage = CompactUsage(detail.Accounting), Policy = detail.Policy, ProviderSelection = detail.ProviderSelection,
            ExecutionSelection = new { c.Provider, c.Model }, NextAction = next,
            Notice = "This is a compact recorded research brief. Atlas recommends research and experiments; the caller owns engineering decisions. A completed investigation can leave its question unresolved. Read the handoff and original evidence when detail matters; accepted external measurements remain unverified, and omitted reports are not inspected reports." };
        return view.Finish(projection, new { CampaignId = c.Id, c.ConversationId, c.Status, c.Phase, ObjectiveVersion = c.Version, ProviderSelection = detail.ProviderSelection,
            PendingEvaluation = accepted.Count(r => r.EvaluatedAt is null), NextAction = next });
    }

    public async Task<object> NextExperimentAsync(AtlasBriefRequest request, CancellationToken ct)
    {
        await RequireCurrentAsync(ct);
        var detail = await campaigns.DetailAsync(request.CampaignId, ct);
        var c = detail.Campaign; var view = View(c.Id, c.WorkspaceId); var lifecycle = detail.Lifecycle ?? CampaignLifecycle.Empty;
        var applicable = lifecycle.Experiments.Where(e => lifecycle.CurrentMilestoneId is null || e.MilestoneId == lifecycle.CurrentMilestoneId).ToArray();
        var pending = applicable.Where(e => e.Status == "awaitingResult").ToArray();
        var experiment = pending.FirstOrDefault(e => lifecycle.NextAction?.ExperimentIds.Contains(e.Id) == true) ?? pending.FirstOrDefault();
        // A reported structured test must never reappear as its old prose brief.
        // Legacy fallback exists only where this milestone has no specification.
        var legacy = applicable.Length == 0 && c.Status == "needsExperiment" && !string.IsNullOrWhiteSpace(c.PrototypeBrief);
        var selectedHypothesis = lifecycle.Hypotheses.FirstOrDefault(h => h.Id == experiment?.HypothesisId);
        var priorResults = experiment is null ? [] : lifecycle.Results.Where(r => r.ExperimentId == experiment.Id || r.ExperimentId == experiment.PriorExperimentId).ToArray();
        var projection = new { CampaignId = c.Id, c.ConversationId, ObjectiveVersion = c.Version,
            Objective = view.Text("objective", c.Objective, 2000), CurrentMilestone = CurrentMilestone(view, lifecycle),
            Available = experiment is not null || legacy, SpecificationKind = experiment is not null ? "structured" : legacy ? "legacyBrief" : "none",
            Experiment = experiment is null ? null : Experiment(view, experiment, detailed: true),
            Hypothesis = selectedHypothesis is null ? null : Hypothesis(view, selectedHypothesis),
            PriorResults = view.Rows("priorResults", priorResults.Select(r => Result(view, r, detail)), 4, 6000),
            OtherPendingExperiments = Math.Max(0, pending.Length - (experiment is null ? 0 : 1)),
            ProposedExperiment = legacy ? view.Text("proposedExperiment", c.PrototypeBrief, 8000) : null,
            Basis = Basis(view, detail), NextAction = Next(detail),
            ReportWith = new { Tool = "report_experiment", WorkspaceId = c.WorkspaceId, CampaignId = c.Id, NodeId = experiment?.NodeId ?? c.ScopeNodeId,
                ExperimentId = experiment?.Id, MilestoneId = experiment?.MilestoneId ?? lifecycle.CurrentMilestoneId,
                Required = new[] { "idempotencyKey", "title", "question", "setup", "procedure", "expectedOutcome", "observedOutcome", "outcome" } },
            Notice = "This specification is proposed work, not a successful result. Preserve measurements, failure criteria, artifacts and limitations. Expand any shortened field before running the experiment. Supply experimentId and milestoneId when reporting to retain exact lineage; an explicit repeat reason distinguishes reproduction from duplicated work." };
        return view.Finish(projection, new { CampaignId = c.Id, ObjectiveVersion = c.Version, Available = experiment is not null || legacy,
            ExperimentId = experiment?.Id, MilestoneId = experiment?.MilestoneId, NextAction = Next(detail),
            Notice = "The full experiment specification exceeds this compact view. Read the expansion, including success/failure criteria, before running it." });
    }

    public async Task<object> StatusAsync(AtlasWorkflowStatusRequest request, CancellationToken ct)
    {
        await RequireCurrentAsync(ct);
        var selected = await workspace.RequireAsync(ct);
        if (request.CampaignId is null)
        {
            var listView = View(null, selected.Id);
            var total = await db.Set<ResearchCampaign>().CountAsync(c => c.WorkspaceId == selected.Id, ct);
            var campaignsList = await db.Set<ResearchCampaign>().AsNoTracking().Where(c => c.WorkspaceId == selected.Id)
                .OrderByDescending(c => c.UpdatedAt).Take(20).Select(c => new { c.Id, c.ConversationId, c.ScopeNodeId, c.Objective, c.Version, c.Status, c.Phase, c.UpdatedAt }).ToListAsync(ct);
            var next = new AtlasNextAction("chooseGoal", "Select an existing campaign to continue its evidence history, or provide an objective to research_with_atlas.", WorkspaceId: selected.Id);
            return listView.Finish(new { WorkspaceId = selected.Id, TotalCampaigns = total, RecordsNotLoaded = Math.Max(0, total - campaignsList.Count),
                Campaigns = listView.Rows("campaigns", campaignsList.Select(c => new { c.Id, c.ConversationId, c.ScopeNodeId,
                    Objective = listView.Text($"campaigns[{c.Id}].objective", c.Objective, 800), c.Version, c.Status, c.Phase, c.UpdatedAt }), 20, 18000),
                Report = request.ReportId is null ? null : await ReportStateAsync(request.ReportId, ct),
                NextAction = next }, new { WorkspaceId = selected.Id, TotalCampaigns = total, NextAction = next });
        }
        var detail = await campaigns.DetailAsync(request.CampaignId, ct);
        if (request.ReportId is not null && !await db.Set<AgentRequest>().AnyAsync(r => r.Id == request.ReportId && r.WorkspaceId == selected.Id && r.CampaignId == request.CampaignId, ct))
            throw AtlasProblem.NotFound("Experiment report for this campaign");
        var view = View(detail.Campaign.Id, selected.Id);
        var pending = detail.Scopes.Where(s => s.ObjectiveVersion == detail.Campaign.Version && s.Status == "pending").ToArray();
        var lifecycle = detail.Lifecycle ?? CampaignLifecycle.Empty;
        var projection = new { CampaignId = detail.Campaign.Id, detail.Campaign.ConversationId,
            Objective = view.Text("objective", detail.Campaign.Objective, 1800), ObjectiveVersion = detail.Campaign.Version,
            detail.Campaign.Status, detail.Campaign.Phase, detail.Campaign.UpdatedAt, Usage = CompactUsage(detail.Accounting), Policy = detail.Policy,
            ProviderSelection = detail.ProviderSelection, ExecutionSelection = new { detail.Campaign.Provider, detail.Campaign.Model },
            CurrentMilestone = CurrentMilestone(view, lifecycle),
            ResearchDecision = lifecycle.NextAction is null ? null : Decision(view, lifecycle.NextAction), Basis = Basis(view, detail), Handoff = Handoff(view, detail),
            PendingAreaCount = pending.Length,
            PendingAreas = view.Rows("pendingAreas", pending.Select(s => new { s.Id, s.Title,
                Description = view.Text($"pendingAreas[{s.Id}].description", s.Description, 500),
                ExpectedOutcome = view.Text($"pendingAreas[{s.Id}].expectedOutcome", s.ExpectedOutcome, 400),
                Boundaries = view.Text($"pendingAreas[{s.Id}].boundaries", s.Boundaries, 500), s.CreatedAt }), 6, 7000),
            AwaitingExperimentResults = lifecycle.Experiments.Count(e => e.Status == "awaitingResult"),
            PendingEvaluation = detail.EvidenceReceipts?.Count(r => r.AcceptedAt is not null && r.EvaluatedAt is null) ?? 0,
            Report = request.ReportId is null ? null : await ReportStateAsync(request.ReportId, ct), NextAction = Next(detail) };
        return view.Finish(projection, new { CampaignId = detail.Campaign.Id, detail.Campaign.Status, detail.Campaign.Phase,
            ObjectiveVersion = detail.Campaign.Version, PendingAreaCount = pending.Length, ProviderSelection = detail.ProviderSelection,
            PendingEvaluation = detail.EvidenceReceipts?.Count(r => r.AcceptedAt is not null && r.EvaluatedAt is null) ?? 0, NextAction = Next(detail) });
    }

    private async Task<object> ReportStateAsync(string reportId, CancellationToken ct)
    {
        var selected = await workspace.RequireAsync(ct);
        var report = await db.Set<AgentRequest>().AsNoTracking().SingleOrDefaultAsync(r => r.Id == reportId && r.WorkspaceId == selected.Id && r.Kind == "experiment", ct)
            ?? throw AtlasProblem.NotFound("Experiment report in the selected workspace");
        var receipt = await db.Set<CampaignEvidenceReceipt>().AsNoTracking().SingleOrDefaultAsync(r => r.RequestId == report.Id, ct);
        var result = receipt is null ? null : await db.Set<CampaignExperimentResult>().AsNoTracking().SingleOrDefaultAsync(r => r.ReceiptId == receipt.Id && r.CampaignId == report.CampaignId, ct);
        var specification = result is null ? null : await db.Set<CampaignExperimentSpecification>().AsNoTracking().SingleOrDefaultAsync(e => e.Id == result.ExperimentId && e.CampaignId == report.CampaignId, ct);
        return new { ReportId = report.Id, report.CampaignId, report.FindingId, SubmissionStatus = report.Status, EvidenceState = receipt?.Status ?? "unknownLegacy",
            ResultId = result?.Id, ExperimentId = result?.ExperimentId, MilestoneId = specification?.MilestoneId,
            ReceivedAt = receipt?.ReceivedAt ?? report.CreatedAt, receipt?.AcceptedAt, receipt?.EvaluatedAt, receipt?.AppliedAt, receipt?.RejectedAt,
            receipt?.LastReviewId, receipt?.Assessment, Verification = "externallyReportedUnverified" };
    }

    private static AtlasNextAction Next(CampaignDetail detail)
    {
        var c = detail.Campaign;
        if (c.Status == "cancelled")
            return new("stopped", "This campaign was cancelled. Its records remain readable, but resume does not restart it. Start or explicitly redirect a goal only when you intend new work.",
                "get_research_brief", Arguments: new { campaignId = c.Id, workspaceId = c.WorkspaceId }, WorkspaceId: c.WorkspaceId);
        var activeRetry = detail.Retries.FirstOrDefault(r => r.CompletedAt is null);
        if (activeRetry is not null && c.Status is not ("running" or "queued")
            && detail.Tasks.Any(t => t.Id == activeRetry.TaskId && t.Status is "failed" or "cancelled"))
            return new("resolveFocusedRetry", "The focused attempt has no completed result. Inspect its retained failure before deliberately retrying, or end the focused restriction to continue from saved evidence. Newly accepted evidence is retained; ordinary resume cannot bypass this restriction.",
                "get_research_brief", Arguments: new { campaignId = c.Id, workspaceId = c.WorkspaceId }, WorkspaceId: c.WorkspaceId);
        if (c.Status == "budgetExhausted")
            return new("budgetExhausted", "The authorized allowance stopped execution; the question may remain unresolved. Read the conclusion and remaining uncertainty before requesting an explicit budget change. Resume does not enlarge a caller's allowance; an existing global ceiling remains owner-controlled.", "get_research_brief", Arguments: new { campaignId = c.Id, workspaceId = c.WorkspaceId }, WorkspaceId: c.WorkspaceId);
        if (c.Status is "concluded" or "needsExperiment" or "paused" or "noProgress"
            && detail.EvidenceReceipts.Any(r => r.AcceptedAt is not null && r.EvaluatedAt is null && r.RejectedAt is null))
            return new("reassessEvidence", "New accepted evidence has not informed a decision. Resume this same goal to reconsider it before repeating a proposed experiment or applying the previous conclusion.",
                "research_with_atlas", Arguments: new { campaignId = c.Id, expectedVersion = c.Version, workspaceId = c.WorkspaceId }, WorkspaceId: c.WorkspaceId);
        var latestRetry = detail.Retries.OrderByDescending(r => r.CreatedAt).FirstOrDefault();
        if (c.Status == "paused" && latestRetry?.Status == "completed" && latestRetry.CompletedAt >= c.UpdatedAt)
            return new("reviewRetryResult", "The selected investigation and its single assessment finished. Read the result and any unexecuted follow-up proposal before deciding whether the question is answered, an experiment is needed, or general research should continue.",
                "get_research_brief", Arguments: new { campaignId = c.Id, workspaceId = c.WorkspaceId }, WorkspaceId: c.WorkspaceId);
        if (c.Status == "needsExperiment" && detail.Lifecycle?.NextAction?.Action is ("implement" or "reconsider"))
        {
            var decision = detail.Lifecycle.NextAction;
            return new(decision.Action, decision.Action == "implement"
                ? "Atlas recommends a bounded implementation. The caller must decide whether to adopt it and record why; this recommendation is not an architecture decision. Read its evidence and limitations, then report measured behavior."
                : "The recorded decision calls for reconsidering the approach. Inspect conflicting evidence and competing hypotheses before choosing another experiment.",
                "get_research_brief", Arguments: new { campaignId = c.Id, workspaceId = c.WorkspaceId }, WorkspaceId: c.WorkspaceId);
        }
        var pending = CampaignApplication.Terminal(c.Status) ? null
            : detail.Scopes.FirstOrDefault(s => s.ObjectiveVersion == c.Version && s.Status == "pending");
        if (pending is not null)
            return new("reviewArea", "A proposed research area needs a decision. Full-control agents may approve useful work within the owner's goal.",
                "perform_atlas_action", "campaign.decide", new { campaignId = c.Id, scopeId = pending.Id, decision = "approve" }, c.WorkspaceId);
        return c.Status switch
        {
            "queued" or "running" => new("wait", "Research or evidence evaluation is in progress. Query status after useful implementation work or a reasonable interval.", "get_atlas_status", Arguments: new { campaignId = c.Id, workspaceId = c.WorkspaceId }, WorkspaceId: c.WorkspaceId),
            "needsExperiment" => new("runExperiment", "Run the proposed discriminating experiment in your coding environment and return measured results and limitations.", "get_next_experiment", Arguments: new { campaignId = c.Id, workspaceId = c.WorkspaceId }, WorkspaceId: c.WorkspaceId),
            "concluded" => new("readConclusion", "Read the conclusion, uncertainty and evidence coverage before applying the result. A concluded milestone may leave the overarching goal unfinished.", "get_research_brief", Arguments: new { campaignId = c.Id, workspaceId = c.WorkspaceId }, WorkspaceId: c.WorkspaceId),
            "noProgress" => new("reconsider", "Recent work did not add evidence or change the decision. Inspect the omissions and change the question, supply new evidence, or choose another approach.", "get_research_brief", Arguments: new { campaignId = c.Id, workspaceId = c.WorkspaceId }, WorkspaceId: c.WorkspaceId),
            "failed" => new("inspectFailure", WorkflowService.Bound(c.Error ?? "Inspect the saved failure before authorizing another attempt.", 400), "get_research_brief", Arguments: new { campaignId = c.Id, workspaceId = c.WorkspaceId }, WorkspaceId: c.WorkspaceId),
            _ => new("resume", "Resume this same goal when ready; its evidence, approvals and call history remain attached.", "research_with_atlas", Arguments: new { campaignId = c.Id, expectedVersion = c.Version, workspaceId = c.WorkspaceId }, WorkspaceId: c.WorkspaceId)
        };
    }

    private static object? CompactUsage(CampaignAccounting? usage) => usage is null ? null : new
    {
        usage.ModelCalls, usage.ResearchCalls, usage.ByPurpose, usage.UnknownLegacyCalls,
        usage.InputTokens, usage.OutputTokens, usage.ObservedSearchCalls, usage.UsageComplete,
        usage.ReceivedExperiments, usage.AcceptedExperiments, usage.EvaluatedExperiments, usage.AppliedExperiments,
        RecentInvocationModels = usage.RecentInvocations.Take(8).Select(i => new { i.Id, i.Provider, i.Model, i.Purpose, i.Outcome, i.CreatedAt }).ToArray(),
        InvocationModelsNotShown = Math.Max(0, usage.ModelCalls - Math.Min(8, usage.RecentInvocations.Count)),
        Notice = "Research-enabled calls are included in model calls. External experiment execution is not an Atlas model call. Unknown provider usage is not zero. Invocation models describe recorded execution, not the current Settings selection; missing legacy provider/model provenance is unknown."
    };

    private static string EvidenceMode(CampaignAccounting? usage)
    {
        // A campaign's latest selected model cannot relabel its earlier research.
        // This summary is conservative when the recorded history is incomplete.
        if (usage is null || usage.ModelCalls == 0 || usage.UnknownLegacyCalls > 0
            || usage.RecentInvocations.Count < usage.ModelCalls
            || usage.RecentInvocations.Any(i => string.IsNullOrEmpty(i.Provider) || string.IsNullOrEmpty(i.Model)))
            return "unknownHistoricalProvenance";
        var demo = usage.RecentInvocations.Count(i => i.Provider == "demo");
        return demo == usage.RecentInvocations.Count ? "illustrativeDemo" : demo > 0 ? "mixedDemoAndProviderEvidence" : "recordedProviderEvidence";
    }

    private static object Handoff(AgentWorkflowView view, CampaignDetail detail)
    {
        var c = detail.Campaign;
        var tasks = detail.Tasks.Where(t => t.ObjectiveVersion == c.Version).ToArray();
        var approved = detail.Scopes.Where(s => s.ObjectiveVersion == c.Version && s.Status == "approved").ToArray();
        var failed = tasks.Where(t => t.Status is "failed" or "cancelled").OrderByDescending(t => t.CompletedAt).ToArray();
        var review = detail.Reviews.Where(r => r.ObjectiveVersion == c.Version)
            .OrderByDescending(r => r.CreatedAt).FirstOrDefault();
        var lifecycle = detail.Lifecycle ?? CampaignLifecycle.Empty;
        return new
        {
            Authority = "researchRecommendationsOnly",
            QuestionState = c.Status == "concluded" ? "answeredByRecordedAssessment"
                : c.Status == "needsExperiment" ? "awaitingExternalValidation" : "unresolved",
            ExecutionStopped = c.Status is not ("running" or "queued"), StopReason = c.Status,
            AuthorizedAreas = view.Rows("handoff.authorizedAreas", approved.Select(s => new
            {
                s.Id, s.Title, Boundaries = view.Text($"handoff.authorizedAreas[{s.Id}].boundaries", s.Boundaries, 800),
                s.MaxTasks, s.TasksStarted, RemainingNewTasks = Math.Max(0, s.MaxTasks - s.TasksStarted),
                Method = detail.Events.Any(e => e.Kind == "scopeAuthorized" && e.ScopeId == s.Id) ? "callerDelegated" : "recordedApproval"
            }), 4, 5200),
            Investigations = new
            {
                Queued = tasks.Count(t => t.Status == "queued"), Running = tasks.Count(t => t.Status == "running"),
                CompletedWithStoredFindingsAndSources = tasks.Count(t => t.Status == "completed"
                    && t.FindingIds.Concat(t.ReusedFindingIds).Any() && t.SourceIds.Concat(t.ReusedSourceIds).Any()),
                CompletedWithNewFindings = tasks.Count(t => t.Status == "completed" && t.FindingIds.Length > 0),
                ReusedSavedEvidence = tasks.Count(t => t.Status == "completed" && t.FindingIds.Length == 0 && t.ReusedFindingIds.Length > 0),
                Failed = tasks.Count(t => t.Status == "failed"), Cancelled = tasks.Count(t => t.Status == "cancelled"),
                EvidenceMode = EvidenceMode(detail.Accounting),
                Notice = "These are saved task outcomes, not call counts or proof that a claim is correct. A completed investigation can still leave a question unresolved. Evidence mode comes from recorded invocation history, never the latest model selection; inspect original source provenance when history is mixed or unknown."
            },
            LatestReview = review is null ? null : new { review.Id, review.Phase, review.Status, review.CompletedAt },
            Experiments = new
            {
                Proposed = lifecycle.Experiments.Count(e => e.Status == "awaitingResult"), Reported = lifecycle.Results.Count,
                Accepted = detail.EvidenceReceipts.Count(r => r.AcceptedAt is not null),
                Evaluated = detail.EvidenceReceipts.Count(r => r.EvaluatedAt is not null), Applied = detail.EvidenceReceipts.Count(r => r.AppliedAt is not null)
            },
            Failures = view.Rows("handoff.failures", failed.Select(t => new
            {
                TaskId = t.Id, t.ScopeId, t.Status,
                Question = view.Text($"handoff.failures[{t.Id}].question", t.Question, 600),
                Error = view.Text($"handoff.failures[{t.Id}].error", t.Error, 1000), t.StartedAt, t.CompletedAt,
                Retry = c.Status is not ("failed" or "paused" or "budgetExhausted" or "needsExperiment" or "noProgress")
                    || t.Status == "cancelled" && t.StartedAt is null || !approved.Any(s => s.Id == t.ScopeId) ? null
                    : new { Tool = "research_with_atlas", WorkspaceId = c.WorkspaceId,
                        Arguments = new { campaignId = c.Id, expectedVersion = c.Version, retryScopeId = t.ScopeId, retryTaskId = t.Id, workspaceId = c.WorkspaceId },
                        Notice = "Inspect the failure, then explicitly authorize one attempt with a new stable idempotencyKey. Remaining call/time allowance is checked; other queued work stays untouched." }
            }), 4, 6000),
            RecentProviderFailures = view.Rows("handoff.recentProviderFailures", (detail.Accounting?.RecentInvocations ?? [])
                .Where(i => i.Outcome is "failed" or "interrupted").Select(i => new { i.Id, i.Operation, i.TaskId, i.ReviewId, i.Outcome, i.ProviderResponseId, i.Provider, i.Model }), 4, 1500),
            RetryHistory = view.Rows("handoff.retryHistory", detail.Retries.OrderByDescending(r => r.CreatedAt).Select(r => new
            {
                r.Id, r.ScopeId, r.TaskId, r.Status, r.PreviousStatus,
                PreviousError = view.Text($"handoff.retryHistory[{r.Id}].previousError", r.PreviousError, 700),
                r.InvestigationOperationId, r.ReviewId, r.CreatedAt, r.CompletedAt,
                FollowUpProposal = view.Text($"handoff.retryHistory[{r.Id}].followUpProposal", r.FollowUpProposal, 1200),
                RestrictedToSelectedTask = r.CompletedAt is null,
                EndRestriction = r.CompletedAt is not null || c.Status is "queued" or "running" ? null : new
                {
                    Tool = "perform_atlas_action", Action = "campaign.retry.stop", WorkspaceId = c.WorkspaceId,
                    Arguments = new { id = c.Id, request = new { expectedVersion = c.Version, retryId = r.Id } },
                    Notice = "Explicitly end this inactive retry before choosing general continuation or a fallback. No work starts; the campaign stays paused and failure history is retained."
                }
            }), 3, 4400),
            RemainingUncertainty = view.Rows("handoff.remainingUncertainty", c.OpenQuestions.Select((q, i) => view.Text($"handoff.remainingUncertainty[{i}]", q, 500)), 4, 1800),
            DecisionRecording = new { Tool = "perform_atlas_action", Action = "note.add", WorkspaceId = c.WorkspaceId,
                Notice = "Only the caller records an engineering decision after considering the recommendation. Read note.add's schema and retain the supporting sources, rejected alternatives and limitations." }
        };
    }

    private AgentWorkflowView View(string? campaignId, string workspaceId) => new(configuration.GetValue("Integrations:ContextCharacters", 32000), campaignId, workspaceId);

    private static object Basis(AgentWorkflowView view, CampaignDetail detail)
    {
        var review = detail.Reviews.OrderByDescending(r => r.CreatedAt).FirstOrDefault(r => r.Status is "completed" or "partial");
        var reused = review?.ReusedEvidenceAssessments ?? [];
        return new
        {
            ReviewId = review?.Id, ProducedBy = review?.Phase ?? "unknown", review?.MilestoneId,
            ReviewObjectiveVersion = review?.ObjectiveVersion,
            AppliesToCurrentObjective = review is null ? (bool?)null : review.ObjectiveVersion == detail.Campaign.Version,
            FreshResearchPerformed = review?.FreshResearchPerformed,
            ResearchBasis = review?.FreshResearchPerformed switch { true => "newInvestigationsIncluded", false => "savedEvidenceOnly", _ => "unknownHistoricalLineage" },
            DecisionRationale = view.Text("basis.decisionRationale", review?.DecisionRationale, 1200),
            ReviewCompletedAt = review?.CompletedAt,
            IncludedInvestigationTaskIds = view.Ids("basis.includedInvestigationTaskIds", review?.InvestigationTaskIds ?? []),
            NewInvestigationTaskIds = view.Ids("basis.newInvestigationTaskIds", review?.NewInvestigationTaskIds ?? []),
            IncludedEvidenceIds = view.Ids("basis.includedEvidenceIds", review?.IncludedEvidenceIds ?? []),
            EvaluatedEvidenceIds = view.Ids("basis.evaluatedEvidenceIds", review?.EvaluatedEvidenceIds ?? []),
            AppliedEvidenceIds = view.Ids("basis.appliedEvidenceIds", review?.AppliedEvidenceIds ?? []),
            OmittedEvidenceIds = view.Ids("basis.omittedEvidenceIds", review?.OmittedEvidenceIds ?? []),
            OmittedEvidenceCount = review?.OmittedEvidenceIds.Length ?? 0,
            ReusedEvidenceIds = view.Ids("basis.reusedEvidenceIds", reused.Select(a => a.ReceiptId)),
            ReusedAssessmentCount = reused.Length,
            ReusedEvidenceAssessments = view.Rows("basis.reusedEvidenceAssessments", reused.Select(a => new
            {
                a.ReceiptId, a.FindingId, a.PriorReviewId, a.EvaluatedAt,
                Title = view.Text($"basis.reusedEvidenceAssessments[{a.ReceiptId}].title", a.Title, 300),
                Assessment = view.Text($"basis.reusedEvidenceAssessments[{a.ReceiptId}].assessment", a.Assessment, 600),
                ReviewSummary = view.Text($"basis.reusedEvidenceAssessments[{a.ReceiptId}].reviewSummary", a.ReviewSummary, 500),
                a.ReviewSummaryTruncated, a.Provenance,
                OriginalFinding = new { Tool = "perform_atlas_action", Action = "knowledge.read", WorkspaceId = detail.Campaign.WorkspaceId,
                    Arguments = new { Tool = "get_finding", Arguments = new { findingId = a.FindingId, offset = 0, length = 4000 }, NodeId = detail.Campaign.ScopeNodeId } }
            }), 4, 4000),
            Notice = "Included/evaluated/applied evidence IDs describe raw reports in this review. Reused assessments are derived snapshots from an earlier review; they do not mean the original report was reread or independently verified. A web citation or a new synthesis is not itself a newly commissioned investigation. Null investigation lineage is unknown, not a recorded absence."
        };
    }

    private static object Lifecycle(AgentWorkflowView view, CampaignDetail detail)
    {
        var data = detail.Lifecycle ?? CampaignLifecycle.Empty;
        return new
        {
            data.CurrentMilestoneId, CurrentMilestone = CurrentMilestone(view, data),
            Milestones = view.Rows("lifecycle.milestones", data.Milestones.Select(m => new { m.Id, m.ObjectiveVersion, m.Title, m.Status,
                Question = view.Text($"milestones[{m.Id}].question", m.Question, 400), Outcome = view.Text($"milestones[{m.Id}].outcome", m.OutcomeSummary, 500) }), 3, 2500),
            Hypotheses = view.Rows("lifecycle.hypotheses", data.Hypotheses.Select(h => Hypothesis(view, h)), 4, 3600),
            Experiments = view.Rows("lifecycle.experiments", data.Experiments.Select(e => Experiment(view, e, detailed: false)), 3, 4300),
            Results = view.Rows("lifecycle.results", data.Results.Select(r => Result(view, r, detail)), 4, 4000),
            Decisions = view.Rows("lifecycle.decisions", data.Decisions.Select(d => Decision(view, d)), 3, 3000),
            NextDecision = data.NextAction is null ? null : Decision(view, data.NextAction)
        };
    }

    private static object? CurrentMilestone(AgentWorkflowView view, CampaignLifecycle data)
    {
        var milestone = data.Milestones.FirstOrDefault(m => m.Id == data.CurrentMilestoneId);
        return milestone is null ? null : new { milestone.Id, milestone.ObjectiveVersion, milestone.Title, milestone.Status,
            Question = view.Text("currentMilestone.question", milestone.Question, 700),
            SuccessCriteria = view.Text("currentMilestone.successCriteria", milestone.SuccessCriteria, 1000),
            Outcome = view.Text("currentMilestone.outcome", milestone.OutcomeSummary, 600) };
    }

    private static object Hypothesis(AgentWorkflowView view, CampaignHypothesis h) => new
    {
        h.Id, h.MilestoneId, h.Title, h.Status, Statement = view.Text($"hypotheses[{h.Id}].statement", h.Statement, 650),
        EvidenceReceiptIds = view.Ids($"hypotheses[{h.Id}].evidenceReceiptIds", h.EvidenceReceiptIds),
        Limitations = view.Text($"hypotheses[{h.Id}].limitations", h.Limitations, 400),
        Notice = "A hypothesis is a candidate explanation, not an architectural commitment."
    };

    private static object Experiment(AgentWorkflowView view, CampaignExperimentSpecification e, bool detailed) => new
    {
        e.Id, e.MilestoneId, e.HypothesisId, e.NodeId, e.Title, e.Status, e.ReviewId,
        Question = view.Text($"experiments[{e.Id}].question", e.Question, detailed ? 1000 : 350),
        Setup = detailed ? view.Text($"experiments[{e.Id}].setup", e.Setup, 2000) : null,
        Procedure = detailed ? view.Text($"experiments[{e.Id}].procedure", e.Procedure, 3000) : null,
        Measurements = view.Text($"experiments[{e.Id}].measurements", e.Measurements, detailed ? 2500 : 500),
        SuccessCriteria = view.Text($"experiments[{e.Id}].successCriteria", e.SuccessCriteria, detailed ? 2000 : 500),
        FailureCriteria = view.Text($"experiments[{e.Id}].failureCriteria", e.FailureCriteria, detailed ? 2000 : 500),
        Limitations = view.Text($"experiments[{e.Id}].limitations", e.Limitations, detailed ? 1000 : 250),
        RequiredArtifacts = view.Rows($"experiments[{e.Id}].requiredArtifacts", e.RequiredArtifacts.Select((a, i) => view.Text($"experiments[{e.Id}].requiredArtifacts[{i}]", a, detailed ? 700 : 250)), detailed ? 8 : 3, detailed ? 3500 : 1000),
        e.PriorExperimentId, RepeatReason = view.Text($"experiments[{e.Id}].repeatReason", e.RepeatReason, 700),
        SpecificationExpansion = view.Expansion("lifecycle.experiments", e.Id)
    };

    private static object Result(AgentWorkflowView view, CampaignExperimentResult r, CampaignDetail detail)
    {
        var receipt = detail.EvidenceReceipts.FirstOrDefault(e => e.Id == r.ReceiptId);
        return new { r.Id, r.ExperimentId, r.ReceiptId, r.ClaimedOutcome, r.CodeRevision, r.ReceivedAt,
            ObservedOutcome = view.Text($"results[{r.Id}].observedOutcome", r.ObservedOutcome, 700),
            Limitations = view.Text($"results[{r.Id}].limitations", r.Limitations, 400),
            ArtifactUrls = view.Rows($"results[{r.Id}].artifactUrls", r.ArtifactUrls, 4, 2500),
            EvidenceState = receipt?.Status ?? "unknown", receipt?.AcceptedAt, receipt?.EvaluatedAt, receipt?.AppliedAt,
            Verification = "externallyReportedUnverified" };
    }

    private static object Decision(AgentWorkflowView view, CampaignResearchDecision d) => new
    {
        d.Id, d.MilestoneId, d.ReviewId, d.Action, d.CreatedAt, Authority = "researchRecommendation", DecisionOwner = "caller",
        Question = view.Text($"decisions[{d.Id}].question", d.Question, 500),
        Rationale = view.Text($"decisions[{d.Id}].rationale", d.Rationale, 1000),
        EvidenceReceiptIds = view.Ids($"decisions[{d.Id}].evidenceReceiptIds", d.EvidenceReceiptIds),
        InvestigationTaskIds = view.Ids($"decisions[{d.Id}].investigationTaskIds", d.InvestigationTaskIds),
        ExperimentIds = view.Ids($"decisions[{d.Id}].experimentIds", d.ExperimentIds)
    };

    private async Task RequireCurrentAsync(CancellationToken ct)
    {
        await runtime.Writes.WaitAsync(ct);
        try { await authorization.RequireCurrentCapabilityAsync(Grant, GrantTokens.ControlCapability, ct); await workspace.RequireAsync(ct); }
        finally { runtime.Writes.Release(); }
    }
}

public static class AgentWorkflowRegistration
{
    public static IServiceCollection AddAgentWorkflows(this IServiceCollection services)
    {
        services.AddScoped<AgentWorkflows>();
        Add<AskAtlasRequest>("workflow.ask", "Ask a scoped research question in a discussion conversation. May use model/web lookup; never starts a research campaign.", true, true, (s, a, ct) => s.AskAsync(a, ct));
        Add<ResearchWithAtlasRequest>("workflow.research", "Start a goal, optionally with explicit authorizedScope and finite budget for autonomous research within its boundaries; or resume the same campaign. Supply retryScopeId and expectedVersion to retry only one failed task plus its assessment. New areas and budget expansions still require explicit authority.", true, true, (s, a, ct) => s.ResearchAsync(a, ct));
        Add<AtlasBriefRequest>("workflow.brief", "Get a compact implementation brief with evidence coverage, uncertainty, call purposes and the next useful action.", false, false, (s, a, ct) => s.BriefAsync(a, ct));
        Add<AtlasBriefRequest>("workflow.nextExperiment", "Read the proposed next experiment and its acceptance criteria before running code in your coding environment.", false, false, (s, a, ct) => s.NextExperimentAsync(a, ct));
        Add<ReportAtlasExperimentRequest>("workflow.reportExperiment", "Submit and accept an external experiment, optionally queueing reassessment of its original campaign. Returns received/accepted/evaluated/applied and continuation states separately.", true, true, (s, a, ct) => s.ReportExperimentAsync(a, ct));
        Add<AtlasWorkflowStatusRequest>("workflow.status", "Read a goal's actual next action and the latest state of a submitted experiment without a model call.", false, false, (s, a, ct) => s.StatusAsync(a, ct));
        return services;

        void Add<T>(string name, string description, bool mutates, bool model, Func<AgentWorkflows, T, CancellationToken, Task<object>> execute) =>
            services.AddSingleton(new AtlasActionDefinition(name, description, typeof(T), mutates, model,
                async (provider, args, ct) => await execute(provider.GetRequiredService<AgentWorkflows>(), args.Deserialize<T>(AgentActionApplication.Json)!, ct)));
    }
}
