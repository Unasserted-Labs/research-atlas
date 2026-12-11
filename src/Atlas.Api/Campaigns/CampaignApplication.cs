using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Atlas.Api.Data;
using Atlas.Api.Context;
using Atlas.Api.Settings;
using Atlas.Api.Conversations;
using Atlas.Api.Research;
using Atlas.Api.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Api.Campaigns;

public sealed class CampaignApplication(AtlasDb db, WorkspaceScope workspaces, WorkRuntime runtime,
    IResearchEngine engine, BudgetService budgets, CampaignLimits limits, CampaignRuntime campaigns, ContextPolicy contextPolicy, GlobalSettingsStore globalSettings)
{
    public async Task<IReadOnlyList<ResearchCampaign>> ListAsync(string? conversationId, CancellationToken ct)
    {
        var workspace = await workspaces.RequireAsync(ct, true);
        var linked = db.Set<CampaignConversationLink>().Where(l => l.ConversationId == conversationId).Select(l => l.CampaignId);
        var discussions = db.Set<CampaignScope>().Where(s => s.DiscussionConversationId == conversationId).Select(s => s.CampaignId);
        return await db.Set<ResearchCampaign>().AsNoTracking().Where(c => c.WorkspaceId == workspace.Id
            && (conversationId == null || c.ConversationId == conversationId || linked.Contains(c.Id) || discussions.Contains(c.Id))).OrderByDescending(c => c.CreatedAt).ToListAsync(ct);
    }

    public async Task<CampaignDetail> DetailAsync(string id, CancellationToken ct)
    {
        await runtime.Writes.WaitAsync(ct);
        try { return await DetailUnderGateAsync(await RequireAsync(id, ct, true), ct); }
        finally { runtime.Writes.Release(); }
    }

    public async Task<CampaignDetail> DetailForScopeAsync(string scopeId, CancellationToken ct)
    {
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var workspace = await workspaces.RequireAsync(ct, true);
            var campaign = await (from area in db.Set<CampaignScope>()
                join research in db.Set<ResearchCampaign>() on area.CampaignId equals research.Id
                where area.Id == scopeId && research.WorkspaceId == workspace.Id
                select research).SingleOrDefaultAsync(ct) ?? throw AtlasProblem.NotFound("Research area");
            return await DetailUnderGateAsync(campaign, ct);
        }
        finally { runtime.Writes.Release(); }
    }

    public async Task<CampaignDetail> CreateAsync(CreateCampaignRequest request, CancellationToken ct)
    {
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var campaign = await StageCreateUnderGateAsync(request, ct);
            await db.SaveChangesAsync(ct);
            return await DetailUnderGateAsync(campaign, ct);
        }
        finally { runtime.Writes.Release(); }
    }

    /// <summary>Stages validated owner-authorized work without a nested gate or save.
    /// Owner review uses this to accept an agent request and create its campaign atomically.</summary>
    public async Task<ResearchCampaign> StageCreateUnderGateAsync(CreateCampaignRequest request, CancellationToken ct, bool fromChat = false, bool addObjectiveMessage = true)
    {
        var objective = ContextPolicy.Message(request.Objective);
        var requestId = string.IsNullOrWhiteSpace(request.RequestId) ? null : InputRules.Text(request.RequestId, "Request ID", 160);
        var configured = globalSettings.Current.Research;
        var budget = request.Budget ?? new(configured.MaxModelCalls, configured.MaxResearchCalls, configured.MaxTasks, configured.MaxDurationMinutes); ValidateBudget(budget);
        var fingerprint = Hash(JsonSerializer.Serialize(new { request.ConversationId, request.ScopeNodeId, objective, budget = request.Budget }));
        var workspace = await workspaces.RequireAsync(ct);
        if (requestId is not null && await db.Set<ResearchCampaign>().FirstOrDefaultAsync(c => c.WorkspaceId == workspace.Id && c.RequestId == requestId, ct) is { } previous)
        {
            var legacyFingerprint = Hash(JsonSerializer.Serialize(new { request.ConversationId, request.ScopeNodeId, objective, budget = request.Budget ?? new CampaignBudgetRequest() }));
            if (previous.RequestFingerprint != fingerprint && previous.RequestFingerprint != legacyFingerprint)
                throw AtlasProblem.Conflict("This request ID already belongs to a different research objective or budget.");
            return previous;
        }
        var conversation = db.Set<Conversation>().Local.FirstOrDefault(c => c.Id == request.ConversationId && c.WorkspaceId == workspace.Id)
            ?? await db.Set<Conversation>().SingleOrDefaultAsync(c => c.Id == request.ConversationId && c.WorkspaceId == workspace.Id, ct)
            ?? throw AtlasProblem.NotFound("Conversation");
        if (conversation.ArchivedAt is not null) throw AtlasProblem.Conflict("Restore the conversation before starting research.");
        if (!fromChat && conversation.Mode != "research") throw AtlasProblem.Conflict("Switch this conversation to Research before starting a campaign.");
        RequireObjectiveFits(objective, workspace.Instructions, conversation.ContextProfile);
        var node = await workspaces.RequireNodeAsync(request.ScopeNodeId, ct);
        var nodes = await db.Nodes.AsNoTracking().Where(n => n.WorkspaceId == workspace.Id && n.ArchivedAt == null).ToListAsync(ct);
        var allowed = conversation.ScopeNodeIds.SelectMany(scope => ContextBuilder.Descendants(nodes, scope)).Select(n => n.Id).ToHashSet();
        if (!allowed.Contains(node.Id)) throw AtlasProblem.Invalid("The campaign scope must belong to this conversation's selected knowledge scope.");
        var selectedProvider = engine.Info;
        if (!selectedProvider.Configured) throw AtlasProblem.Conflict("Connect the selected provider before starting research.");
        if (await db.Set<ResearchCampaign>().CountAsync(c => c.WorkspaceId == workspace.Id && (c.Status == "queued" || c.Status == "running" || c.Status == "awaitingApproval"), ct) >= 20)
            throw AtlasProblem.Conflict("Pause or finish an existing campaign before starting another one. At most 20 campaigns can be active in a workspace.");
        var campaign = new ResearchCampaign
        {
            WorkspaceId = workspace.Id, ConversationId = conversation.Id, ScopeNodeId = node.Id, Objective = objective,
            ContextProfile = conversation.ContextProfile,
            Provider = selectedProvider.Mode, Model = selectedProvider.Model, RequestId = requestId, RequestFingerprint = fingerprint,
            MaxModelCalls = budget.MaxModelCalls, MaxResearchCalls = budget.MaxResearchCalls,
            MaxTasks = budget.MaxTasks, MaxDurationMinutes = budget.MaxDurationMinutes
        };
        db.Add(campaign);
        CampaignExecutionPolicy.Create(db, campaign, request.Budget);
        await CampaignExecutionPolicy.ApplyUnderGateAsync(db, campaign, globalSettings, ct);
        Event(campaign, "requested", "Research requested. Atlas will first review saved knowledge and propose bounded areas for approval.");
        if (addObjectiveMessage) db.Messages.Add(new ChatMessage { NodeId = node.Id, ConversationId = conversation.Id, Role = "user", Content = objective,
            ScopeNodeIds = [node.Id], ResponseStatus = "completed" });
        conversation.UpdatedAt = DateTime.UtcNow;
        if (conversation.Title == "New chat") conversation.Title = WorkflowService.Bound(objective.Split('\n').First(line => !string.IsNullOrWhiteSpace(line)).Trim(), 160);
        return campaign;
    }

    public async Task<CampaignDetail> ControlAsync(string id, CampaignControlRequest request, CancellationToken ct)
    {
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var campaign = await StageControlUnderGateAsync(id, request, ct);
            await db.SaveChangesAsync(ct);
            return await DetailUnderGateAsync(campaign, ct);
        }
        finally { runtime.Writes.Release(); }
    }

    public async Task<CampaignDetail> RetryAsync(string id, CampaignRetryRequest request, CancellationToken ct)
    {
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var campaign = await RequireAsync(id, ct);
            if (campaign.Version != request.ExpectedVersion)
                throw AtlasProblem.Conflict("The objective changed. Refresh before retrying its investigation.");
            if (campaign.Status is "queued" or "running" or "awaitingApproval" || campaign.LeaseId is not null
                || await db.Set<CampaignTask>().AnyAsync(t => t.CampaignId == id && t.Status == "running", ct))
                throw AtlasProblem.Conflict("Pause the campaign before selecting one failed investigation to retry.");
            if (campaign.Status is "cancelled" or "concluded")
                throw AtlasProblem.Conflict("A cancelled or concluded campaign cannot retry old work. Review its objective before starting further research.");
            var area = await db.Set<CampaignScope>().SingleOrDefaultAsync(s => s.Id == request.ScopeId && s.CampaignId == id, ct)
                ?? throw AtlasProblem.NotFound("Research area in this campaign");
            if (area.ObjectiveVersion != campaign.Version || area.Status != "approved")
                throw AtlasProblem.Conflict("Retry requires a currently approved area belonging to this objective version.");
            var eligible = await db.Set<CampaignTask>().Where(t => t.CampaignId == id && t.ScopeId == area.Id
                && t.ObjectiveVersion == campaign.Version && (t.Status == "failed" || t.Status == "cancelled" && t.StartedAt != null)
                && (request.TaskId == null || t.Id == request.TaskId)).ToListAsync(ct);
            if (eligible.Count != 1)
                throw AtlasProblem.Conflict(eligible.Count == 0
                    ? "This area has no matching failed or interrupted investigation to retry. Completed and unstarted tasks are not retry targets."
                    : "Several investigations in this area failed. Specify the task ID to retry exactly one.");
            var task = eligible[0];
            if (task.NodeId != area.NodeId) throw AtlasProblem.Conflict("The failed investigation no longer matches its approved area.");
            await RequireCurrentNodeAsync(campaign, task.NodeId, ct);
            await CampaignExecutionPolicy.ApplyUnderGateAsync(db, campaign, globalSettings, ct);
            if (!HasBudget(campaign) || campaign.ResearchCallsUsed >= campaign.MaxResearchCalls
                || campaign.ModelCallsUsed >= campaign.MaxModelCalls - 1)
                throw AtlasProblem.Conflict("The remaining authorized allowance must cover one investigation and one review. Retry does not increase or reset the budget.");
            await SelectCurrentProviderUnderGateAsync(campaign, ct);

            // Preserve the entire previous attempt before resetting only this logical task.
            // Research/model/time charges, task counts, approvals and sibling work stay cumulative.
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await CampaignRetryLedger.StopAsync(db, id, "superseded", ct);
            // Close an older selection before inserting its replacement so the durable
            // one-active-selection index holds on both SQLite and PostgreSQL.
            await db.SaveChangesAsync(ct);
            var retry = new CampaignRetrySelection
            {
                CampaignId = id, ScopeId = area.Id, TaskId = task.Id, ObjectiveVersion = campaign.Version,
                PreviousStatus = task.Status, PreviousSummary = task.Summary, PreviousError = task.Error,
                PreviousStartedAt = task.StartedAt, PreviousCompletedAt = task.CompletedAt,
                PreviousInputTokens = task.InputTokens, PreviousOutputTokens = task.OutputTokens,
                PreviousObservedSearchCalls = task.ObservedSearchCalls, PreviousContextTruncated = task.ContextTruncated,
                PreviousFindingIds = task.FindingIds.ToArray(), PreviousSourceIds = task.SourceIds.ToArray(),
                PreviousReusedFindingIds = task.ReusedFindingIds.ToArray(), PreviousReusedSourceIds = task.ReusedSourceIds.ToArray()
            };
            db.Add(retry);
            task.Status = "queued"; task.Summary = ""; task.Error = null; task.StartedAt = null; task.CompletedAt = null;
            task.InputTokens = null; task.OutputTokens = null; task.ObservedSearchCalls = null; task.ContextTruncated = false;
            task.FindingIds = []; task.SourceIds = []; task.ReusedFindingIds = []; task.ReusedSourceIds = [];
            task.ReuseKey = ""; task.ResultKey = "";
            campaign.Status = "queued"; campaign.Phase = "researching"; campaign.CompletedAt = null; campaign.Error = null;
            campaign.Conclusion = ""; campaign.UpdatedAt = DateTime.UtcNow;
            Event(campaign, "retryRequested", $"Retry {retry.Id} authorizes one new attempt at this failed investigation and one review. Existing approvals, sibling tasks and all consumed allowances are retained; further work will be proposed, not dispatched.", area.Id, task.Id);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return await DetailUnderGateAsync(campaign, ct);
        }
        finally { runtime.Writes.Release(); }
    }

    public async Task<CampaignDetail> StopRetryAsync(string id, CampaignRetryStopRequest request, CancellationToken ct)
    {
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var campaign = await RequireAsync(id, ct);
            if (campaign.Version != request.ExpectedVersion)
                throw AtlasProblem.Conflict("The objective changed. Refresh before stopping its selected retry.");
            if (campaign.Status is "queued" or "running" or "awaitingApproval" || campaign.LeaseId is not null
                || await db.Set<CampaignTask>().AnyAsync(t => t.CampaignId == id && t.Status == "running", ct))
                throw AtlasProblem.Conflict("Pause the campaign before stopping its selected retry.");
            if (campaign.Status is "cancelled" or "concluded")
                throw AtlasProblem.Conflict("This campaign has already stopped; its retry cannot be reopened.");
            var retry = await CampaignRetryLedger.ActiveAsync(db, id, ct);
            if (retry is null || retry.Id != request.RetryId || retry.ObjectiveVersion != campaign.Version)
                throw AtlasProblem.Conflict("This is not the campaign's active retry. Refresh before changing it.");
            var task = await db.Set<CampaignTask>().SingleAsync(t => t.Id == retry.TaskId, ct);
            if (task.Status == "queued" && retry.InvestigationOperationId is null)
            {
                // No new attempt was dispatched. Restore the last actual attempt so a later
                // general resume cannot accidentally execute this abandoned reservation.
                task.Status = retry.PreviousStatus; task.Summary = retry.PreviousSummary; task.Error = retry.PreviousError;
                task.StartedAt = retry.PreviousStartedAt; task.CompletedAt = retry.PreviousCompletedAt;
                task.InputTokens = retry.PreviousInputTokens; task.OutputTokens = retry.PreviousOutputTokens;
                task.ObservedSearchCalls = retry.PreviousObservedSearchCalls; task.ContextTruncated = retry.PreviousContextTruncated;
                task.FindingIds = retry.PreviousFindingIds.ToArray(); task.SourceIds = retry.PreviousSourceIds.ToArray();
                task.ReusedFindingIds = retry.PreviousReusedFindingIds.ToArray(); task.ReusedSourceIds = retry.PreviousReusedSourceIds.ToArray();
            }
            retry.Status = "cancelled"; retry.CompletedAt = DateTime.UtcNow;
            StopClock(campaign); campaign.Status = "paused"; campaign.UpdatedAt = DateTime.UtcNow;
            Event(campaign, "retryStopped", "The selected retry was explicitly stopped. Its failure, evidence and charged usage are retained. The campaign remains paused; general continuation or evaluation of fallback evidence is a separate action.", retry.ScopeId, retry.TaskId);
            await db.SaveChangesAsync(ct);
            return await DetailUnderGateAsync(campaign, ct);
        }
        finally { runtime.Writes.Release(); }
    }

    public async Task<CampaignDetail> SetMilestoneAsync(string id, SetCampaignMilestoneRequest request, CancellationToken ct)
    {
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var campaign = await RequireAsync(id, ct);
            if (campaign.Version != request.ExpectedVersion) throw AtlasProblem.Conflict("The objective changed. Refresh before setting the next milestone.");
            var title = InputRules.Text(request.Title, "Milestone title", 300);
            var question = InputRules.Text(request.Question, "Milestone question", 8000);
            var criteria = InputRules.Text(request.SuccessCriteria, "Milestone success criteria", 4000);
            var current = await db.Set<CampaignMilestone>().Where(m => m.CampaignId == id && (m.Status == "active" || m.Status == "blocked")).ToListAsync(ct);
            if (current.Any(m => m.ObjectiveVersion == campaign.Version && m.Title == title && m.Question == question && m.SuccessCriteria == criteria))
                return await DetailUnderGateAsync(campaign, ct);
            await SelectCurrentProviderUnderGateAsync(campaign, ct);
            foreach (var previous in current) { previous.Status = "superseded"; previous.UpdatedAt = DateTime.UtcNow; }
            var milestone = new CampaignMilestone { CampaignId = id, ObjectiveVersion = campaign.Version, Title = title, Question = question, SuccessCriteria = criteria };
            db.Add(milestone); campaign.NoProgressRounds = 0; campaign.UpdatedAt = DateTime.UtcNow; campaign.CompletedAt = null;
            await CampaignExecutionPolicy.ApplyUnderGateAsync(db, campaign, globalSettings, ct);
            if (campaign.Status is not ("running" or "queued"))
            {
                campaign.Status = HasBudget(campaign) ? "queued" : "budgetExhausted"; campaign.Phase = "synthesizing";
                campaign.Error = HasBudget(campaign) ? null : "The milestone was saved. Its assessment awaits an increase to the owner-controlled ceiling.";
            }
            Event(campaign, "milestoneChanged", $"Current milestone: {title}. Atlas will explicitly decide whether saved evidence, a fresh investigation, or an experiment is the useful next step. The overall objective and approved research areas are retained.");
            await db.SaveChangesAsync(ct); return await DetailUnderGateAsync(campaign, ct);
        }
        finally { runtime.Writes.Release(); }
    }

    internal async Task<ResearchCampaign> StageControlUnderGateAsync(string id, CampaignControlRequest request, CancellationToken ct)
    {
        if (request.Action is not ("pause" or "resume" or "cancel" or "redirect")) throw AtlasProblem.Invalid("Choose pause, resume, cancel, or redirect.");
        var campaign = await RequireAsync(id, ct);
        if (request.ExpectedVersion != campaign.Version) throw AtlasProblem.Conflict("The objective changed. Refresh the campaign before controlling it.");
        await CampaignExecutionPolicy.ApplyUnderGateAsync(db, campaign, globalSettings, ct);
        if (request.UseGlobalSettings && request.Action is "resume" or "redirect")
        {
            var configured = globalSettings.Current.Research;
            if (configured.EnableModelCallLimit && configured.MaxModelCalls <= campaign.ModelCallsUsed + 1
                || configured.EnableDurationLimit && configured.MaxDurationMinutes * 60d <= ElapsedSeconds(campaign))
                throw AtlasProblem.Conflict("This research has reached the current global emergency ceiling. Increase it in Settings before continuing.");
            // A convenience resume is not permission to replace explicit caller allowances.
            // Applying global settings changes only ceilings/policy already owned globally.
            await CampaignExecutionPolicy.ApplyUnderGateAsync(db, campaign, globalSettings, ct);
            campaign.ContextProfile = contextPolicy.DefaultProfileId();
            Event(campaign, "globalSettingsApplied", "Applied current global policy and emergency ceilings. Explicit allowances, approved area task limits and existing evidence are retained.");
        }
        if (request.Action == "pause")
        {
            if (campaign.Status == "paused") return campaign;
            if (Terminal(campaign.Status)) throw AtlasProblem.Conflict("This campaign has already stopped. Redirect it to begin another objective.");
            if (campaign.Status == "running") campaign.UsageComplete = false;
            StopClock(campaign); campaign.Status = "paused"; campaign.LeaseId = null;
            await CancelRunningAsync(campaign, "Paused by the user. This attempt will not be replayed automatically.", ct);
            Event(campaign, "paused", "Research paused. Completed findings are retained; no additional calls will be scheduled.");
        }
        else if (request.Action == "cancel")
        {
            if (campaign.Status == "cancelled") return campaign;
            if (campaign.Status == "running") campaign.UsageComplete = false;
            StopClock(campaign); campaign.Status = "cancelled"; campaign.LeaseId = null; campaign.CompletedAt = DateTime.UtcNow;
            await CancelRunningAsync(campaign, "Cancelled by the user.", ct, queued: true);
            await CampaignRetryLedger.StopAsync(db, id, "cancelled", ct);
            Event(campaign, "cancelled", "Research cancelled. Existing evidence and the campaign history are retained.");
        }
        else if (request.Action == "redirect")
        {
            var objective = ContextPolicy.Message(request.Objective);
            var conversation = await db.Conversations.SingleAsync(c => c.Id == campaign.ConversationId, ct);
            var workspace = await workspaces.RequireAsync(ct);
            var profile = ContextPolicy.ProfileId(request.ContextProfile ?? (request.UseGlobalSettings ? contextPolicy.DefaultProfileId() : conversation.ContextProfile));
            RequireObjectiveFits(objective, workspace.Instructions, profile);
            if (objective == campaign.Objective) throw AtlasProblem.Invalid("The objective is unchanged. Update global Settings if needed, then Resume to keep its approved areas and research history.");
            await SelectCurrentProviderUnderGateAsync(campaign, ct);
            if (campaign.Status == "running") campaign.UsageComplete = false;
            StopClock(campaign); campaign.LeaseId = null;
            await CancelRunningAsync(campaign, "The objective changed before this task finished.", ct, queued: true);
            await CampaignRetryLedger.StopAsync(db, id, "superseded", ct);
            foreach (var scope in await db.Set<CampaignScope>().Where(s => s.CampaignId == id && (s.Status == "approved" || s.Status == "pending" || s.Status == "deferred")).ToListAsync(ct))
                scope.Status = "superseded";
            campaign.Version = checked(campaign.Version + 1); campaign.Objective = objective; campaign.Status = "queued"; campaign.Phase = "planning";
            campaign.ContextProfile = profile;
            campaign.Conclusion = ""; campaign.PrototypeBrief = ""; campaign.CitedSourceIds = []; campaign.OpenQuestions = [];
            campaign.CompletedAt = null; campaign.Error = null; campaign.NoProgressRounds = 0;
            Event(campaign, "redirected", "The objective was revised. Earlier findings remain available; previous scope approvals do not authorize the new objective. Budget usage is retained.");
        }
        else
        {
            if (campaign.Status is "queued" or "running" or "awaitingApproval")
            {
                await SelectCurrentProviderUnderGateAsync(campaign, ct);
                return campaign;
            }
            if (await CampaignRetryLedger.ActiveAsync(db, id, ct) is { } selectedRetry
                && !await db.Set<CampaignTask>().AnyAsync(t => t.Id == selectedRetry.TaskId && (t.Status == "queued" || t.Status == "completed"), ct))
                throw AtlasProblem.Conflict("The selected retry failed or was interrupted before producing a result. Inspect its failure and explicitly retry that task; Resume will not replay it or run unrelated work.");
            var reopeningConclusion = campaign.Status == "concluded" && await db.Set<CampaignEvidenceReceipt>()
                .AnyAsync(r => r.CampaignId == campaign.Id && r.AcceptedAt != null && r.EvaluatedAt == null, ct);
            if (!reopeningConclusion && campaign.Status is not ("paused" or "failed" or "budgetExhausted" or "needsExperiment" or "noProgress"))
                throw AtlasProblem.Conflict(campaign.Status == "concluded"
                    ? "This objective is concluded. Submit new evidence to reassess it, or set the next milestone to extend the same goal. Redirect only when the overall objective changes."
                    : "This campaign is cancelled. Set an explicit new milestone or redirect it before starting more work.");
            if (!HasBudget(campaign)) throw AtlasProblem.Conflict("This research has reached its allowance. Review global Settings before resuming.");
            var selectedProfile = ContextPolicy.ProfileId(request.ContextProfile ?? campaign.ContextProfile);
            var workspace = await workspaces.RequireAsync(ct);
            RequireObjectiveFits(campaign.Objective, workspace.Instructions, selectedProfile);
            await SelectCurrentProviderUnderGateAsync(campaign, ct);
            campaign.ContextProfile = selectedProfile;
            campaign.Status = "queued"; campaign.Phase = await db.Set<CampaignTask>().AnyAsync(t => t.CampaignId == id && t.ObjectiveVersion == campaign.Version && t.Status == "queued", ct) ? "researching" : "synthesizing";
            campaign.Error = null; campaign.CompletedAt = null;
            if (reopeningConclusion)
            {
                campaign.Conclusion = "";
                Event(campaign, "conclusionReopened", "Newly accepted experiment evidence requires reassessment of the previous conclusion. The original objective, version and approved areas remain unchanged.");
            }
            Event(campaign, "resumed", "Research resumed. Interrupted attempts remain stopped; Atlas will reconsider completed evidence and remaining approved work.");
        }
        campaign.UpdatedAt = DateTime.UtcNow;
        return campaign;
    }

    public async Task<CampaignDetail> DecideAsync(string id, string scopeId, CampaignScopeDecision request, CancellationToken ct)
    {
        if (request.Decision is not ("approve" or "reject" or "defer")) throw AtlasProblem.Invalid("Choose approve, reject, or defer.");
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var campaign = await RequireAsync(id, ct);
            var scope = await db.Set<CampaignScope>().SingleOrDefaultAsync(s => s.Id == scopeId && s.CampaignId == id, ct) ?? throw AtlasProblem.NotFound("Research scope");
            var status = request.Decision == "approve" ? "approved" : request.Decision == "reject" ? "rejected" : "deferred";
            if (scope.Status == "approved" && request.Decision == "approve" && request.MaxTasks is { } revisedLimit && revisedLimit != scope.MaxTasks)
            {
                if (scope.ObjectiveVersion != campaign.Version)
                    throw AtlasProblem.Conflict("This approval belongs to an earlier objective. Review the current research plan before expanding its allowance.");
                await CampaignExecutionPolicy.ApplyUnderGateAsync(db, campaign, globalSettings, ct);
                var maximum = Math.Min(limits.TasksPerScope, campaign.MaxTasks);
                if (revisedLimit < scope.MaxTasks || revisedLimit < scope.TasksStarted || revisedLimit > maximum)
                    throw AtlasProblem.Invalid($"Explicit area revisions may only increase its authorized allowance, up to {maximum} tasks under the current campaign policy. Increase the campaign budget first if needed; pause or cancel to stop work.");
                await RequireCurrentNodeAsync(campaign, scope.NodeId, ct);
                var previousLimit = scope.MaxTasks; scope.MaxTasks = revisedLimit;
                Event(campaign, "scopeAllowanceChanged", $"Explicitly increased the approved area allowance from {previousLimit} to {revisedLimit} tasks. Its boundaries, existing tasks and spent usage are unchanged. No investigation was queued and the campaign was not resumed.", scope.Id);
                await db.SaveChangesAsync(ct);
                return await DetailUnderGateAsync(campaign, ct);
            }
            if (scope.Status == status) return await DetailUnderGateAsync(campaign, ct);
            if (scope.ObjectiveVersion != campaign.Version || scope.Status == "superseded") throw AtlasProblem.Conflict("This proposal belongs to an earlier objective. Review the current research plan.");
            if (Terminal(campaign.Status)) throw AtlasProblem.Conflict("This campaign has stopped. Redirect it before approving a new area.");
            if (scope.Status == "approved") throw AtlasProblem.Conflict("This area is already authorized. Pause or cancel the campaign to stop its work.");
            if (request.MaxTasks is not null && (request.MaxTasks < 1 || request.MaxTasks > limits.TasksPerScope))
                throw AtlasProblem.Invalid($"Authorize between 1 and {limits.TasksPerScope} tasks in this area.");
            // A model may have changed while Atlas waited for area approval. This
            // deliberate continuation adopts it; an already active batch stays fixed.
            // Rejection and deferral remain available while disconnected; saving a
            // review decision must not depend on being able to dispatch a model call.
            var providerUnavailable = !engine.Info.Configured && request.Decision != "approve";
            if (campaign.Status != "paused" && !providerUnavailable) await SelectCurrentProviderUnderGateAsync(campaign, ct);
            if (request.Decision == "approve")
            {
                var node = await RequireCurrentNodeAsync(campaign, scope.NodeId, ct);
                if (scope.CreateTopic)
                {
                    await budgets.CheckNewNodeAsync(node, ct);
                    var child = new ResearchNode
                    {
                        WorkspaceId = campaign.WorkspaceId, ParentId = node.Id, BudgetRootId = node.Depth == 0 ? "" : node.BudgetRootId,
                        Depth = node.Depth + 1, Title = scope.Title, Question = scope.Question, Category = "topic"
                    };
                    if (child.BudgetRootId.Length == 0) child.BudgetRootId = child.Id;
                    db.Nodes.Add(child); scope.NodeId = child.Id; scope.CreateTopic = false;
                    (await workspaces.RequireAsync(ct)).StructureVersion++;
                }
                scope.MaxTasks = request.MaxTasks ?? limits.TasksPerScope;
                var remaining = campaign.MaxTasks - await db.Set<CampaignTask>().CountAsync(t => t.CampaignId == id, ct);
                if (remaining <= 0) throw AtlasProblem.Conflict("The campaign task budget is exhausted. Increase it deliberately before approving another area.");
                scope.Status = status;
                foreach (var question in scope.TaskQuestions.Take(Math.Min(scope.MaxTasks, remaining)))
                    StageTask(campaign, scope, question);
                Event(campaign, "scopeApproved", $"Approved area: {scope.Title}. Up to {scope.MaxTasks} routine investigations may run within its stated boundaries.", scope.Id);
            }
            else Event(campaign, status == "deferred" ? "scopeDeferred" : "scopeRejected", $"{(status == "deferred" ? "Saved for later" : "Rejected")}: {scope.Title}.", scope.Id);
            scope.Status = status; scope.DecidedAt = DateTime.UtcNow;
            if (campaign.Status != "paused")
            {
                campaign.Phase = request.Decision == "approve" ? "researching" : "synthesizing";
                if (providerUnavailable)
                {
                    StopClock(campaign); campaign.Status = "paused"; campaign.LeaseId = null;
                    campaign.Error = "The area decision was saved. Connect the current provider and explicitly resume when ready to continue research.";
                    await CancelRunningAsync(campaign, campaign.Error, ct);
                    Event(campaign, "paused", campaign.Error);
                }
                else campaign.Status = "queued";
            }
            campaign.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            return await DetailUnderGateAsync(campaign, ct);
        }
        finally { runtime.Writes.Release(); }
    }

    public async Task<CampaignDetail> BudgetAsync(string id, CampaignBudgetChange request, CancellationToken ct)
    {
        var budget = new CampaignBudgetRequest(request.MaxModelCalls, request.MaxResearchCalls, request.MaxTasks, request.MaxDurationMinutes); ValidateBudget(budget);
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var campaign = await RequireAsync(id, ct);
            if (campaign.Version != request.ExpectedVersion) throw AtlasProblem.Conflict("Refresh the revised objective before changing its budget.");
            var policy = await CampaignExecutionPolicy.StateAsync(db, campaign, ct);
            if (policy.Source != "global" && (budget.MaxModelCalls < policy.MaxModelCalls || budget.MaxResearchCalls < policy.MaxResearchCalls || budget.MaxTasks < policy.MaxTasks || budget.MaxDurationMinutes < policy.MaxDurationMinutes))
                throw AtlasProblem.Invalid("Budget changes only increase authorized limits. Pause or cancel to stop spending immediately.");
            var profile = ContextPolicy.ProfileId(request.ContextProfile ?? campaign.ContextProfile);
            if (profile != campaign.ContextProfile)
            {
                if (campaign.Status is "queued" or "running" or "awaitingApproval")
                    throw AtlasProblem.Conflict("Pause this campaign before changing its context profile.");
                var workspace = await workspaces.RequireAsync(ct);
                RequireObjectiveFits(campaign.Objective, workspace.Instructions, profile);
                campaign.ContextProfile = profile;
            }
            campaign.MaxModelCalls = budget.MaxModelCalls; campaign.MaxResearchCalls = budget.MaxResearchCalls;
            campaign.MaxTasks = budget.MaxTasks; campaign.MaxDurationMinutes = budget.MaxDurationMinutes;
            policy.Source = "explicit"; policy.MaxModelCalls = budget.MaxModelCalls; policy.MaxResearchCalls = budget.MaxResearchCalls;
            policy.MaxTasks = budget.MaxTasks; policy.MaxDurationMinutes = budget.MaxDurationMinutes;
            await CampaignExecutionPolicy.ApplyUnderGateAsync(db, campaign, globalSettings, ct);
            campaign.UpdatedAt = DateTime.UtcNow;
            Event(campaign, "budgetIncreased", $"Authorized limits: {budget.MaxModelCalls} model calls, {budget.MaxResearchCalls} research calls, {budget.MaxTasks} tasks, and {budget.MaxDurationMinutes} active minutes. Context profile: {campaign.ContextProfile}. Resume is a separate action.");
            await db.SaveChangesAsync(ct);
            return await DetailUnderGateAsync(campaign, ct);
        }
        finally { runtime.Writes.Release(); }
    }

    public async Task<Conversation> DiscussAsync(string id, string scopeId, CancellationToken ct)
    {
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var campaign = await RequireAsync(id, ct);
            var area = await db.Set<CampaignScope>().SingleOrDefaultAsync(s => s.Id == scopeId && s.CampaignId == id, ct) ?? throw AtlasProblem.NotFound("Research area");
            if (area.DiscussionConversationId is not null && await db.Set<Conversation>().FirstOrDefaultAsync(c => c.Id == area.DiscussionConversationId && c.WorkspaceId == campaign.WorkspaceId, ct) is { ArchivedAt: null } existing)
                return existing;
            await RequireCurrentNodeAsync(campaign, area.NodeId, ct);
            var conversation = new Conversation { WorkspaceId = campaign.WorkspaceId, Mode = "ask", Title = WorkflowService.Bound("Discuss: " + area.Title, 160), ScopeNodeIds = [area.NodeId] };
            await ConversationBranchRules.AttachAsync(db, conversation, campaign.ConversationId, null, ct);
            db.Add(conversation); area.DiscussionConversationId = conversation.Id;
            db.Messages.Add(new ChatMessage { NodeId = area.NodeId, ConversationId = conversation.Id, Role = "assistant", ScopeNodeIds = [area.NodeId], CampaignScopeIds = [area.Id], Content =
                $"## Research area for discussion\n\n**{area.Title}**\n\n{area.Description}\n\n**Objective:** {campaign.Objective}\n\n**Question:** {area.Question}\n\n**Boundaries:** {area.Boundaries}\n\n**Expected outcome:** {area.ExpectedOutcome}\n\nThis is a saved proposal snapshot from {DateTime.UtcNow:O}. At that time its status was {area.Status}. Discussing it does not authorize research. Return to the campaign to review its current status and make a decision." });
            await db.SaveChangesAsync(ct); return conversation;
        }
        finally { runtime.Writes.Release(); }
    }

    public async Task<CampaignDetail> LinkConversationAsync(string id, LinkCampaignConversation request, CancellationToken ct)
    {
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var campaign = await RequireAsync(id, ct);
            var conversation = await db.Set<Conversation>().SingleOrDefaultAsync(c => c.Id == request.ConversationId && c.WorkspaceId == campaign.WorkspaceId && c.ArchivedAt == null, ct)
                ?? throw AtlasProblem.NotFound("Conversation");
            var nodes = await db.Nodes.AsNoTracking().Where(n => n.WorkspaceId == campaign.WorkspaceId && n.ArchivedAt == null).ToListAsync(ct);
            if (!conversation.ScopeNodeIds.SelectMany(id => ContextBuilder.Descendants(nodes, id)).Any(n => n.Id == campaign.ScopeNodeId))
                throw AtlasProblem.Invalid("Choose a conversation knowledge scope that includes the campaign before linking it.");
            if (campaign.ConversationId != conversation.Id && !await db.Set<CampaignConversationLink>().AnyAsync(l => l.CampaignId == campaign.Id && l.ConversationId == conversation.Id, ct))
            {
                db.Add(new CampaignConversationLink { CampaignId = campaign.Id, ConversationId = conversation.Id });
                Event(campaign, "conversationLinked", "An additional conversation now follows this campaign. No new research was started.");
                await db.SaveChangesAsync(ct);
            }
            return await DetailUnderGateAsync(campaign, ct);
        }
        finally { runtime.Writes.Release(); }
    }

    public async Task<ResearchCampaign> RequireAsync(string id, CancellationToken ct, bool allowArchived = false)
    {
        var workspace = await workspaces.RequireAsync(ct, allowArchived);
        return await db.Set<ResearchCampaign>().SingleOrDefaultAsync(c => c.Id == id && c.WorkspaceId == workspace.Id, ct) ?? throw AtlasProblem.NotFound("Research campaign");
    }
    public async Task<CampaignDetail> DetailUnderGateAsync(ResearchCampaign campaign, CancellationToken ct)
    {
        await CampaignEvidenceLedger.ReconcileHistoricalUnderGateAsync(db, campaign, ct);
        var policy = await CampaignExecutionPolicy.ApplyUnderGateAsync(db, campaign, globalSettings, ct);
        await db.SaveChangesAsync(ct);
        var events = await db.Set<CampaignEvent>().AsNoTracking().Where(e => e.CampaignId == campaign.Id).OrderByDescending(e => e.CreatedAt).Take(200).OrderBy(e => e.CreatedAt).ToListAsync(ct);
        var reviews = await db.Set<CampaignReviewReceipt>().AsNoTracking().Where(r => r.CampaignId == campaign.Id).OrderByDescending(r => r.CreatedAt).Take(50).ToListAsync(ct);
        await CampaignLifecycleLedger.PopulateLineageAsync(db, reviews, ct);
        var selected = engine.Info;
        var canSelect = selected.Configured && !await HasActiveExecutionAsync(campaign, ct);
        return new(campaign,
            await db.Set<CampaignScope>().AsNoTracking().Where(s => s.CampaignId == campaign.Id).OrderBy(s => s.CreatedAt).ToListAsync(ct),
            await db.Set<CampaignTask>().AsNoTracking().Where(t => t.CampaignId == campaign.Id).OrderBy(t => t.CreatedAt).ToListAsync(ct), events,
            await db.Set<CampaignConversationLink>().AsNoTracking().Where(l => l.CampaignId == campaign.Id).ToListAsync(ct))
        {
            ProviderSelection = new(selected.Mode, selected.Model, selected.Configured,
                selected.Mode != campaign.Provider || selected.Model != campaign.Model, canSelect),
            Accounting = await CampaignAccountingLedger.ReadAsync(db, campaign, events.Count, ct), Policy = policy,
            EvidenceReceipts = await db.Set<CampaignEvidenceReceipt>().AsNoTracking().Where(r => r.CampaignId == campaign.Id).OrderByDescending(r => r.ReceivedAt).ToListAsync(ct),
            Reviews = reviews, Lifecycle = await CampaignLifecycleLedger.ReadAsync(db, campaign, ct),
            Retries = await db.Set<CampaignRetrySelection>().AsNoTracking().Where(r => r.CampaignId == campaign.Id).OrderBy(r => r.CreatedAt).ToListAsync(ct)
        };
    }

    internal async Task<ResearchNode> RequireCurrentNodeAsync(ResearchCampaign campaign, string id, CancellationToken ct)
    {
        var nodes = await db.Nodes.Where(n => n.WorkspaceId == campaign.WorkspaceId && n.ArchivedAt == null).ToListAsync(ct);
        return ContextBuilder.Descendants(nodes, campaign.ScopeNodeId).FirstOrDefault(n => n.Id == id) ?? throw AtlasProblem.Invalid("The research area no longer belongs to the campaign's active knowledge scope.");
    }

    private async Task SelectCurrentProviderUnderGateAsync(ResearchCampaign campaign, CancellationToken ct)
    {
        var selected = engine.Info;
        if (!selected.Configured)
            throw AtlasProblem.Conflict("Connect the currently selected provider before continuing this campaign. Its saved research and remaining allowances are retained.");
        if (campaign.Provider == selected.Mode && campaign.Model == selected.Model) return;
        if (await HasActiveExecutionAsync(campaign, ct))
            throw AtlasProblem.Conflict("Pause the campaign and wait for its current response to stop before continuing with another provider or model. Already accepted work keeps its original selection.");
        var previousProvider = campaign.Provider; var previousModel = campaign.Model;
        campaign.Provider = selected.Mode; campaign.Model = selected.Model;
        campaign.UpdatedAt = DateTime.UtcNow;
        Event(campaign, "providerChanged", $"The next explicitly requested execution uses {selected.Model} ({selected.Mode}); the previous selection was {previousModel} ({previousProvider}). Existing evidence, approvals and consumed allowances are retained. Historical invocations keep their recorded provider and model; missing legacy provenance remains unknown.");
    }

    private async Task<bool> HasActiveExecutionAsync(ResearchCampaign campaign, CancellationToken ct) =>
        campaign.Status is "queued" or "running" || campaign.LeaseId is not null || campaigns.IsRunning(campaign.Id)
        || await db.Set<CampaignTask>().AnyAsync(t => t.CampaignId == campaign.Id && t.Status == "running", ct);
    internal CampaignTask StageTask(ResearchCampaign campaign, CampaignScope scope, string question)
    {
        var task = new CampaignTask { CampaignId = campaign.Id, ScopeId = scope.Id, NodeId = scope.NodeId, ObjectiveVersion = campaign.Version,
            Title = scope.Title, Question = question, QuestionKey = QuestionKey(question) };
        db.Add(task); scope.TasksStarted++; Event(campaign, "taskQueued", question, scope.Id, task.Id); return task;
    }
    internal void Event(ResearchCampaign campaign, string kind, string summary, string? scopeId = null, string? taskId = null) => db.Add(new CampaignEvent
    { CampaignId = campaign.Id, ObjectiveVersion = campaign.Version, Kind = kind, Summary = summary, ScopeId = scopeId, TaskId = taskId });
    private async Task CancelRunningAsync(ResearchCampaign campaign, string reason, CancellationToken ct, bool queued = false)
    {
        campaigns.Cancel(campaign.Id);
        await CampaignAccountingLedger.StopOpenUnderGateAsync(db, campaign.Id, "cancelled", ct);
        foreach (var task in await db.Set<CampaignTask>().Where(t => t.CampaignId == campaign.Id && (t.Status == "running" || queued && t.Status == "queued")).ToListAsync(ct))
        { task.Status = "cancelled"; task.CompletedAt = DateTime.UtcNow; task.Error = reason; }
    }
    private void ValidateBudget(CampaignBudgetRequest budget)
    {
        if (budget.MaxModelCalls is < 3 || budget.MaxModelCalls > limits.MaxModelCalls || budget.MaxResearchCalls is < 1 || budget.MaxResearchCalls > limits.MaxResearchCalls
            || budget.MaxTasks is < 1 || budget.MaxTasks > limits.MaxTasks || budget.MaxDurationMinutes is < 1 || budget.MaxDurationMinutes > limits.MaxDurationMinutes
            || budget.MaxResearchCalls > budget.MaxModelCalls - 2)
            throw AtlasProblem.Invalid($"Choose 3–{limits.MaxModelCalls} model calls, 1–{limits.MaxResearchCalls} research calls, 1–{limits.MaxTasks} tasks and 1–{limits.MaxDurationMinutes} active minutes. Reserve at least two model calls for planning and synthesis.");
    }
    private void RequireObjectiveFits(string objective, string instructions, string profileId)
        => contextPolicy.RequireObjectiveFits(objective, instructions, profileId);
    internal static bool Terminal(string status) => status is "concluded" or "needsExperiment" or "noProgress" or "cancelled";
    internal static bool HasBudget(ResearchCampaign campaign) => campaign.ModelCallsUsed < campaign.MaxModelCalls && ElapsedSeconds(campaign) < campaign.MaxDurationMinutes * 60d;
    internal static double ElapsedSeconds(ResearchCampaign campaign) => campaign.ActiveSeconds + (campaign.ActiveSince is null ? 0 : Math.Max(0, (DateTime.UtcNow - campaign.ActiveSince.Value).TotalSeconds));
    internal static void StopClock(ResearchCampaign campaign) { campaign.ActiveSeconds = ElapsedSeconds(campaign); campaign.ActiveSince = null; }
    internal static string QuestionKey(string question) => Hash(string.Join(' ', question.Trim().ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
