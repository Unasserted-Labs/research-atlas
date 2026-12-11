using System.Collections.Concurrent;
using Atlas.Api.Data;
using Atlas.Api.Context;
using Atlas.Api.Knowledge;
using Atlas.Api.Research;
using Atlas.Api.Settings;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Api.Campaigns;

public sealed class CampaignRuntime
{
    private readonly ConcurrentDictionary<string, (string Campaign, CancellationTokenSource Cancellation)> running = new();
    public void Register(string key, string campaignId, CancellationTokenSource cancellation) => running[key] = (campaignId, cancellation);
    public void Remove(string key) => running.TryRemove(key, out _);
    public bool IsRunning(string campaignId) => running.Values.Any(v => v.Campaign == campaignId);
    public void Cancel(string campaignId)
    {
        foreach (var operation in running.Values.Where(v => v.Campaign == campaignId))
            try { operation.Cancellation.Cancel(); } catch (ObjectDisposedException) { }
    }
}

internal record CampaignClaim(string CampaignId, int Version, string LeaseId, string? TaskId, double RemainingSeconds,
    string InvocationId, string Provider, string Model, bool NewSavedEvidence = false, string? RetryId = null);

public sealed class CampaignWorker(IServiceScopeFactory scopes, WorkRuntime runtime, CampaignRuntime campaignRuntime,
    ResearchLimits limits, ILogger<CampaignWorker> logger) : BackgroundService
{
    private readonly DateTime startupTime = DateTime.UtcNow;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await RecoverInterruptedAsync(stoppingToken);
        var active = new List<Task>();
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                active.RemoveAll(task => task.IsCompleted);
                if (active.Count < limits.Concurrency)
                {
                    var claim = await ClaimAsync(stoppingToken);
                    if (claim is not null) { active.Add(ExecuteClaimAsync(claim, stoppingToken)); continue; }
                }
                await Task.Delay(350, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally { await Task.WhenAll(active); }
    }

    public async Task RecoverInterruptedAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var interrupted = await db.Set<ResearchCampaign>().Where(c => (c.Status == "running" || c.Status == "queued") && c.UpdatedAt < startupTime).ToListAsync(ct);
            foreach (var campaign in interrupted)
            {
                // A database restart is never permission to replay a paid campaign call.
                if (campaign.Status == "running") campaign.UsageComplete = false;
                await CampaignAccountingLedger.StopOpenUnderGateAsync(db, campaign.Id, "interrupted", ct);
                CampaignApplication.StopClock(campaign); campaign.Status = "paused"; campaign.LeaseId = null;
                campaign.Error = "The application restarted. Review completed work and explicitly resume this campaign.";
                campaign.UpdatedAt = DateTime.UtcNow;
                foreach (var task in await db.Set<CampaignTask>().Where(t => t.CampaignId == campaign.Id && t.Status == "running").ToListAsync(ct))
                { task.Status = "failed"; task.CompletedAt = DateTime.UtcNow; task.Error = "Interrupted by application restart; no automatic retry."; }
                if (await CampaignRetryLedger.ActiveAsync(db, campaign.Id, ct) is { } retry) retry.Status = "interrupted";
                Event(db, campaign, "paused", campaign.Error);
            }
            await db.SaveChangesAsync(ct);
        }
        finally { runtime.Writes.Release(); }
    }

    private async Task<CampaignClaim?> ClaimAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        var engine = scope.ServiceProvider.GetRequiredService<IResearchEngine>();
        var budgets = scope.ServiceProvider.GetRequiredService<BudgetService>();
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var candidates = await db.Set<ResearchCampaign>().Where(c => c.Status == "queued" || c.Status == "running")
                .OrderBy(c => c.UpdatedAt).Take(40).ToListAsync(ct);
            foreach (var campaign in candidates)
            {
                if (campaign.LeaseId is not null) continue;
                try
                {
                    var policy = await CampaignExecutionPolicy.ApplyUnderGateAsync(db, campaign, scope.ServiceProvider.GetRequiredService<GlobalSettingsStore>(), ct);
                    await CampaignEvidenceLedger.ReconcileHistoricalUnderGateAsync(db, campaign, ct);
                    var node = await db.Nodes.FirstOrDefaultAsync(n => n.Id == campaign.ScopeNodeId && n.WorkspaceId == campaign.WorkspaceId, ct);
                    var conversation = await db.Set<Conversation>().FirstOrDefaultAsync(c => c.Id == campaign.ConversationId && c.WorkspaceId == campaign.WorkspaceId, ct);
                    if (node is null || node.ArchivedAt is not null || conversation is null || conversation.ArchivedAt is not null
                        || await db.Workspaces.AnyAsync(w => w.Id == campaign.WorkspaceId && w.ArchivedAt != null, ct))
                        throw AtlasProblem.Conflict("The campaign's workspace, conversation, or scope is archived or unavailable.");
                    var activeNodes = await db.Nodes.Where(n => n.WorkspaceId == campaign.WorkspaceId && n.ArchivedAt == null).ToListAsync(ct);
                    if (!conversation.ScopeNodeIds.SelectMany(id => ContextBuilder.Descendants(activeNodes, id)).Any(n => n.Id == campaign.ScopeNodeId))
                        throw AtlasProblem.Conflict("The originating conversation no longer includes this campaign's fixed knowledge scope. Restore its scope before resuming.");
                    var selected = engine.Info;
                    if (!selected.Configured || campaign.Provider != selected.Mode || campaign.Model != selected.Model)
                        throw AtlasProblem.Conflict("The provider selection changed after this execution was accepted. Review the current provider and explicitly resume to continue with it; no call was silently switched.");
                    if (!CampaignApplication.HasBudget(campaign))
                    { await StopBudgetAsync(db, campaign, ct); continue; }
                    var tasks = await db.Set<CampaignTask>().Where(t => t.CampaignId == campaign.Id && t.ObjectiveVersion == campaign.Version).OrderBy(t => t.CreatedAt).ToListAsync(ct);
                    var retry = await CampaignRetryLedger.ActiveAsync(db, campaign.Id, ct);
                    if (retry is not null && (retry.ObjectiveVersion != campaign.Version || !tasks.Any(t => t.Id == retry.TaskId && t.ScopeId == retry.ScopeId)))
                        throw AtlasProblem.Conflict("The selected retry no longer belongs to the current objective. Review its scope before continuing.");
                    if (retry is not null && tasks.Single(t => t.Id == retry.TaskId).Status is "failed" or "cancelled")
                        throw AtlasProblem.Conflict("The selected retry has no completed result. Inspect its failure and explicitly retry that task before further research; unrelated queued work remains untouched.");
                    var queued = tasks.FirstOrDefault(t => t.Status == "queued" && (retry == null || t.Id == retry.TaskId));
                    if (queued is not null)
                    {
                        var area = await db.Set<CampaignScope>().SingleAsync(s => s.Id == queued.ScopeId, ct);
                        if (area.Status != "approved" || area.ObjectiveVersion != campaign.Version)
                            throw AtlasProblem.Conflict("A queued task has no current human-approved research area.");
                        if (!ContextBuilder.Descendants(activeNodes, campaign.ScopeNodeId).Any(n => n.Id == queued.NodeId) || queued.NodeId != area.NodeId)
                            throw AtlasProblem.Conflict("The approved area moved outside this campaign. Review its scope before resuming.");
                        var target = activeNodes.Single(n => n.Id == queued.NodeId);
                        var reuse = retry is null ? await Knowledge.CampaignKnowledgeReuse.TryReuseAsync(db, campaign, area, queued, ct) : Knowledge.TaskReuseDecision.Run;
                        if (reuse != Knowledge.TaskReuseDecision.Run) { await db.SaveChangesAsync(ct); continue; }
                        if (campaign.ResearchCallsUsed >= campaign.MaxResearchCalls || campaign.ModelCallsUsed >= campaign.MaxModelCalls - 1)
                        {
                            queued.Status = "cancelled"; queued.CompletedAt = DateTime.UtcNow; queued.Error = "Remaining model allowance reserved for the campaign synthesis.";
                            Event(db, campaign, "budgetReserved", "The research-call allowance is exhausted. Remaining model allowance is reserved for a useful synthesis.");
                            // Check remaining queued tasks for free saved results before synthesizing.
                            await db.SaveChangesAsync(ct); continue;
                        }
                        else
                        {
                            var operationId = Guid.NewGuid().ToString();
                            await budgets.ReserveCallAsync(target, "campaignResearch", ct);
                            campaign.ModelCallsUsed++; campaign.ResearchCallsUsed++; campaign.Phase = "researching";
                            campaign.Status = "running"; campaign.UpdatedAt = DateTime.UtcNow; campaign.StartedAt ??= DateTime.UtcNow; campaign.ActiveSince ??= DateTime.UtcNow;
                            queued.Status = "running"; queued.StartedAt = DateTime.UtcNow;
                            if (retry is not null) { retry.Status = "researching"; retry.InvestigationOperationId = operationId; }
                            CampaignAccountingLedger.Reserve(db, campaign, operationId, "investigation", "investigation", queued.Id, operationId);
                            Event(db, campaign, "taskRunning", $"Investigating within the approved area: {queued.Question}", area.Id, queued.Id);
                            await db.SaveChangesAsync(ct);
                            return new(campaign.Id, campaign.Version, operationId, queued.Id, Remaining(campaign), operationId,
                                campaign.Provider, campaign.Model, RetryId: retry?.Id);
                        }
                    }
                    if (tasks.Any(t => t.Status == "running")) { await db.SaveChangesAsync(ct); continue; }
                    var pendingEvidence = await db.Set<CampaignEvidenceReceipt>().AnyAsync(r => r.CampaignId == campaign.Id && r.AcceptedAt != null && r.EvaluatedAt == null, ct);
                    var lastReviewAt = await db.Set<CampaignReviewReceipt>().Where(r => r.CampaignId == campaign.Id && r.ObjectiveVersion == campaign.Version && r.CompletedAt != null)
                        .Select(r => (DateTime?)r.CreatedAt).MaxAsync(ct);
                    var unsynthesizedTasks = tasks.Any(t => t.CompletedAt is not null && (lastReviewAt is null || t.CompletedAt > lastReviewAt));
                    var scopedIds = ContextBuilder.Descendants(activeNodes, campaign.ScopeNodeId).Select(n => n.Id).ToArray();
                    var newSavedEvidence = lastReviewAt is not null && (await db.Findings.AnyAsync(f => scopedIds.Contains(f.NodeId) && f.CreatedAt > lastReviewAt, ct)
                        || await db.Sources.AnyAsync(s => scopedIds.Contains(s.NodeId) && s.RetrievedAt > lastReviewAt, ct));
                    if (policy.StopOnNoProgress && campaign.NoProgressRounds >= policy.NoProgressRoundLimit && !pendingEvidence && !unsynthesizedTasks && !newSavedEvidence)
                    {
                        campaign.Status = "noProgress"; CampaignApplication.StopClock(campaign);
                        Event(db, campaign, "noProgress", "Repeated reviews produced no new evidence or decision. Add a result, revise the question, or change the no-progress policy before resuming.");
                        await db.SaveChangesAsync(ct); continue;
                    }
                    await budgets.ReserveCallAsync(node, campaign.Phase == "planning" ? "campaignPlanning" : "campaignSynthesis", ct);
                    campaign.ModelCallsUsed++; campaign.Status = "running"; campaign.UpdatedAt = DateTime.UtcNow;
                    campaign.StartedAt ??= DateTime.UtcNow; campaign.ActiveSince ??= DateTime.UtcNow;
                    campaign.LeaseId = Guid.NewGuid().ToString();
                    if (campaign.Phase != "planning") campaign.Phase = "synthesizing";
                    var operation = campaign.Phase == "planning" ? "planning" : "synthesis";
                    var invocation = CampaignAccountingLedger.Reserve(db, campaign, campaign.LeaseId, operation,
                        pendingEvidence && operation == "synthesis" ? "experimentEvaluation" : operation);
                    db.Add(new CampaignReviewReceipt { Id = campaign.LeaseId, CampaignId = campaign.Id, ObjectiveVersion = campaign.Version, Phase = operation });
                    if (retry is not null) { retry.Status = "reviewing"; retry.ReviewId = campaign.LeaseId; }
                    Event(db, campaign, campaign.Phase, campaign.Phase == "planning" ? "Reviewing existing knowledge before proposing research areas." : "Comparing completed work with the objective and deciding whether further research would help.");
                    await db.SaveChangesAsync(ct);
                    return new(campaign.Id, campaign.Version, campaign.LeaseId, null, Remaining(campaign), invocation.Id,
                        campaign.Provider, campaign.Model, newSavedEvidence, retry?.Id);
                }
                catch (AtlasProblem problem)
                {
                    if (campaign.Status == "running") campaign.UsageComplete = false;
                    campaignRuntime.Cancel(campaign.Id);
                    await CampaignAccountingLedger.StopOpenUnderGateAsync(db, campaign.Id, "cancelled", ct);
                    foreach (var task in await db.Set<CampaignTask>().Where(t => t.CampaignId == campaign.Id && t.Status == "running").ToListAsync(ct))
                    { task.Status = "cancelled"; task.CompletedAt = DateTime.UtcNow; task.Error = problem.Message; }
                    CampaignApplication.StopClock(campaign); campaign.Status = "paused"; campaign.LeaseId = null;
                    campaign.Error = problem.Message; campaign.UpdatedAt = DateTime.UtcNow;
                    Event(db, campaign, "paused", problem.Message); await db.SaveChangesAsync(ct);
                }
            }
            return null;
        }
        finally { runtime.Writes.Release(); }
    }

    private async Task ExecuteClaimAsync(CampaignClaim claim, CancellationToken stoppingToken)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        limits.ApplyTimeout(cancellation, claim.RemainingSeconds);
        campaignRuntime.Register(claim.LeaseId, claim.CampaignId, cancellation);
        var acquired = false;
        var stage = "claimPreparation";
        try
        {
            await runtime.Executions.WaitAsync(cancellation.Token); acquired = true;
            using var scope = scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            var campaign = await db.Set<ResearchCampaign>().AsNoTracking().SingleAsync(c => c.Id == claim.CampaignId, cancellation.Token);
            if (!await CurrentAsync(db, campaign, claim, cancellation.Token)) return;
            var engine = scope.ServiceProvider.GetRequiredService<IResearchEngine>();
            var selected = engine.Info;
            if (claim.Provider != selected.Mode || claim.Model != selected.Model || !selected.Configured)
                throw AtlasProblem.Conflict("The selected provider changed before this accepted call began. Review the current selection and resume explicitly; this attempt did not switch models.");
            var workspace = await db.Workspaces.AsNoTracking().SingleAsync(w => w.Id == campaign.WorkspaceId, cancellation.Token);
            var policy = scope.ServiceProvider.GetRequiredService<ContextPolicy>();
            var profile = policy.RequireProfile(campaign.ContextProfile);
            var knowledgeSessions = scope.ServiceProvider.GetRequiredService<KnowledgeSessionFactory>();
            int AvailableEvidenceTokens(string question, string instructions, object? additionalContext = null)
            {
                var fixedTokens = ContextPolicy.EstimateStructuredPromptTokens(new { Question = question, Instructions = instructions, AdditionalContext = additionalContext })
                    + ContextPolicy.SystemReserveTokens + ContextPolicy.ToolReserveTokens + 2048;
                if (fixedTokens > profile.InputTokenBudget) throw AtlasProblem.Invalid("This complete campaign objective no longer fits its context profile. Review the configured model window or redirect with a larger profile; no text was removed.");
                return profile.InputTokenBudget - fixedTokens;
            }
            int EvidenceBudget(string question, string instructions) => Math.Clamp(AvailableEvidenceTokens(question, instructions) * 3 / 2, 320, limits.ContextCharacters);
            if (claim.TaskId is null)
            {
                var lifecycle = await CampaignLifecycleLedger.ReadAsync(db, campaign, cancellation.Token);
                var milestone = lifecycle.Milestones.FirstOrDefault(m => m.Id == lifecycle.CurrentMilestoneId);
                var currentQuestion = campaign.Objective + (milestone is null ? "" : "\nCurrent milestone: " + milestone.Question);
                var lifecycleContext = CampaignLifecycleLedger.PromptView(lifecycle);
                var availableEvidenceTokens = AvailableEvidenceTokens(campaign.Objective, workspace.Instructions, lifecycleContext);
                var totalEvidenceBudget = Math.Clamp(availableEvidenceTokens * 3 / 2, 320, limits.ContextCharacters);
                // Prioritized complete reports may exceed the ordinary saved-context
                // preview. Fit them to the selected model allowance instead of a
                // fixed 18k packet that stranded otherwise valid long reports.
                var packet = await CampaignEvidenceLedger.PrepareAsync(db, campaign,
                    Math.Clamp(availableEvidenceTokens * 3, 320, 64000), cancellation.Token, availableEvidenceTokens);
                var packetCharacters = packet.Evidence.Sum(e => e.Text.Length + e.Title.Length + 500)
                    + packet.PriorAssessments.Sum(a => System.Text.Json.JsonSerializer.Serialize(a, ContextPolicy.PromptJson).Length);
                var context = await scope.ServiceProvider.GetRequiredService<ContextBuilder>().BuildForScopesAsync([campaign.ScopeNodeId], currentQuestion, cancellation.Token,
                    characterBudget: Math.Max(320, totalEvidenceBudget - packetCharacters));
                var areas = await db.Set<CampaignScope>().AsNoTracking().Where(s => s.CampaignId == campaign.Id && s.ObjectiveVersion == claim.Version).ToListAsync(cancellation.Token);
                var tasks = await db.Set<CampaignTask>().AsNoTracking().Where(t => t.CampaignId == campaign.Id && t.ObjectiveVersion == claim.Version).ToListAsync(cancellation.Token);
                var retry = claim.RetryId is null ? null : await db.Set<CampaignRetrySelection>().AsNoTracking().SingleAsync(r => r.Id == claim.RetryId, cancellation.Token);
                var reviewInstructions = workspace.Instructions;
                if (retry is not null)
                {
                    reviewInstructions += $"\n\nThis is the single review of an explicitly selected retry of task {retry.TaskId}. Assess that investigation against saved evidence and return a concise answer, its limitations and one useful next action. Other queued tasks are outside this retry. Additional searches, tasks or scopes are proposals only and will not run automatically. Do not infer that this one retry completes the entire campaign objective.";
                    tasks = tasks.Where(t => t.Status != "queued" || t.Id == retry.TaskId).ToList();
                }
                await PrepareReviewReceiptAsync(claim, campaign, tasks, packet, lifecycle.CurrentMilestoneId, cancellation.Token);
                var knowledge = await knowledgeSessions.ForCampaignAsync(campaign, null, context, cancellation.Token, claim.LeaseId, claim.InvocationId);
                stage = "leadReview";
                var review = await scope.ServiceProvider.GetRequiredService<ICampaignReasoner>().ReviewCampaignAsync(new(campaign, reviewInstructions, context, areas, tasks)
                { Knowledge = knowledge, AcceptedEvidence = packet, Lifecycle = lifecycle, InputTokenBudget = profile.InputTokenBudget, ModelContextTokens = policy.ModelContextTokens, OutputReserveTokens = policy.OutputReserveTokens }, cancellation.Token);
                cancellation.Token.ThrowIfCancellationRequested();
                context = context with { AllowedSourceIds = context.AllowedSourceIds.Concat(knowledge.AllowedSourceIds).Distinct().ToArray(), Truncated = context.Truncated || knowledge.Notices.Count > 0 };
                stage = "reviewPersistence";
                await CompleteReviewAsync(claim, review, context, packet, knowledge.FullyReadFindingIds, lifecycle.CurrentMilestoneId, cancellation.Token);
            }
            else
            {
                var task = await db.Set<CampaignTask>().AsNoTracking().SingleAsync(t => t.Id == claim.TaskId, cancellation.Token);
                if (task.Status != "running") return;
                var area = await db.Set<CampaignScope>().AsNoTracking().SingleAsync(s => s.Id == task.ScopeId, cancellation.Token);
                var instructions = workspace.Instructions + "\n\nThis task belongs to an approved research area. Stay within its boundaries. Do not explore new areas or start work. " +
                    "Research the one assigned question; use saved evidence first and distinguish observations, hypotheses, conflicting claims, and experiment results. " +
                    "Return no automatic follow-up proposals: the campaign lead will decide what uncertainty remains. " +
                    "A useful result narrows a decision or specifies a test; accumulating unrelated theory is not success.";
                var question = $"Campaign objective: {campaign.Objective}\nApproved area: {area.Title}\nPurpose: {area.Description}\nBoundaries: {area.Boundaries}\nExpected outcome: {area.ExpectedOutcome}\nAssigned uncertainty: {task.Question}";
                var context = await scope.ServiceProvider.GetRequiredService<ContextBuilder>().BuildForScopesAsync([task.NodeId], task.Question, cancellation.Token,
                    characterBudget: EvidenceBudget(question, instructions));
                var knowledge = await knowledgeSessions.ForCampaignAsync(campaign, task, context, cancellation.Token, claim.LeaseId, claim.InvocationId);
                stage = "investigator";
                var output = await engine.ResearchAsync(new(task.Title, question, instructions, context.Text)
                { Knowledge = knowledge, InputTokenBudget = profile.InputTokenBudget, ModelContextTokens = policy.ModelContextTokens, OutputReserveTokens = policy.OutputReserveTokens }, cancellation.Token);
                cancellation.Token.ThrowIfCancellationRequested();
                stage = "findingPersistence";
                await CompleteTaskAsync(claim, output, context, cancellation.Token);
            }
        }
        catch (OperationCanceledException)
        {
            await FailAsync(claim, "[cancelledOrTimeout] " + (stoppingToken.IsCancellationRequested ? "The application stopped during this attempt. Resume explicitly after reviewing saved work." : "This attempt was cancelled or exceeded its time allowance. No automatic retry was made."));
        }
        catch (Exception error)
        {
            logger.LogWarning("Campaign {CampaignId} attempt failed at {Stage} with {ExceptionType}; provider content omitted", claim.CampaignId, stage, error.GetType().Name);
            var message = error is AtlasProblem problem ? problem.Message : "This research attempt could not finish. Review the recorded stage before explicitly resuming.";
            await FailAsync(claim, message.StartsWith("[", StringComparison.Ordinal) ? message : $"[{stage}] {message}");
        }
        finally
        {
            campaignRuntime.Remove(claim.LeaseId);
            if (acquired) runtime.Executions.Release();
        }
    }

    private async Task PrepareReviewReceiptAsync(CampaignClaim claim, ResearchCampaign campaign, IReadOnlyList<CampaignTask> tasks,
        CampaignEvidencePacket packet, string? milestoneId, CancellationToken ct)
    {
        using var scope = scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var receipt = await db.Set<CampaignReviewReceipt>().SingleAsync(r => r.Id == claim.LeaseId, ct);
            receipt.Status = "running"; receipt.BasisHash = CampaignEvidenceLedger.Hash(CampaignEvidenceLedger.Basis(campaign, tasks, packet) + ":" + milestoneId);
            receipt.IncludedEvidenceIds = packet.Evidence.Where(e => e.Complete).Select(e => e.ReceiptId).ToArray();
            receipt.OmittedEvidenceIds = packet.OmittedReceiptIds.ToArray(); await db.SaveChangesAsync(ct);
        }
        finally { runtime.Writes.Release(); }
    }

    private async Task CompleteReviewAsync(CampaignClaim claim, CampaignReview output, ScopeContext context,
        CampaignEvidencePacket packet, IReadOnlySet<string> fullyReadFindingIds, string? milestoneId, CancellationToken ct)
    {
        if (output is null || output.Status is not ("continue" or "concluded" or "needsExperiment" or "noProgress")
            || string.IsNullOrWhiteSpace(output.Summary) || output.Summary.Length > 12000 || output.Conclusion is null || output.Conclusion.Length > 16000
            || output.PrototypeBrief is null || output.PrototypeBrief.Length > 16000 || output.CitedSourceIds is null || output.OpenQuestions is null || output.Scopes is null || output.Tasks is null
            || output.DecisionRationale is null || output.DecisionRationale.Length > 6000
            || output.Hypotheses is null || output.Experiments is null || output.IncludedTaskIds is null
            || output.CitedSourceIds.Any(id => !context.AllowedSourceIds.Contains(id)) || output.Scopes.Count > 3 || output.Tasks.Count > 3
            || output.OpenQuestions.Count > 12 || output.OpenQuestions.Any(q => string.IsNullOrWhiteSpace(q) || q.Length > 2000)
            || output.Status == "concluded" && string.IsNullOrWhiteSpace(output.Conclusion)
            || output.Status == "needsExperiment" && string.IsNullOrWhiteSpace(output.PrototypeBrief))
            throw new AtlasProblem(502, "Invalid campaign review", "The lead researcher returned an incomplete or out-of-scope review. No new work was scheduled.");
        using var scope = scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        var campaignLimits = scope.ServiceProvider.GetRequiredService<CampaignLimits>();
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var campaign = await db.Set<ResearchCampaign>().SingleAsync(c => c.Id == claim.CampaignId, ct);
            if (!await CurrentAsync(db, campaign, claim, ct)) return;
            var retry = claim.RetryId is null ? null : await CampaignRetryLedger.ActiveAsync(db, campaign.Id, ct);
            var executionPolicy = await CampaignExecutionPolicy.ApplyUnderGateAsync(db, campaign, scope.ServiceProvider.GetRequiredService<GlobalSettingsStore>(), ct);
            var currentMilestoneId = await db.Set<CampaignMilestone>().Where(m => m.CampaignId == campaign.Id && m.ObjectiveVersion == campaign.Version && (m.Status == "active" || m.Status == "blocked"))
                .Select(m => m.Id).SingleOrDefaultAsync(ct);
            if (milestoneId != currentMilestoneId)
            {
                var superseded = await db.Set<CampaignReviewReceipt>().SingleAsync(r => r.Id == claim.LeaseId, ct);
                superseded.Status = "superseded"; superseded.Summary = "The current milestone changed during this review. Its proposed next action was not applied.";
                superseded.CompletedAt = DateTime.UtcNow; ApplyUsage(campaign, output.Usage);
                await CampaignAccountingLedger.CompleteOperationUnderGateAsync(db, claim.LeaseId, output.Usage, ct);
                campaign.Status = retry is null ? "queued" : "paused"; campaign.Phase = "synthesizing"; campaign.LeaseId = null;
                if (retry is not null)
                {
                    retry.Status = "completed"; retry.CompletedAt = DateTime.UtcNow;
                    retry.FollowUpProposal = "Assess the saved investigation against the revised milestone. The selected retry's one review was superseded; no second assessment was authorized.";
                    CampaignApplication.StopClock(campaign); campaign.UpdatedAt = DateTime.UtcNow;
                    Event(db, campaign, "retryStopped", superseded.Summary + " " + retry.FollowUpProposal, retry.ScopeId, retry.TaskId);
                }
                else Event(db, campaign, "milestoneReassessmentQueued", superseded.Summary);
                await db.SaveChangesAsync(ct); return;
            }
            if (!HasTime(campaign)) { await StopBudgetAsync(db, campaign, ct); return; }
            var nodes = await db.Nodes.AsNoTracking().Where(n => n.WorkspaceId == campaign.WorkspaceId && n.ArchivedAt == null).ToListAsync(ct);
            var permitted = ContextBuilder.Descendants(nodes, campaign.ScopeNodeId).Select(n => n.Id).ToHashSet();
            var areas = await db.Set<CampaignScope>().Where(s => s.CampaignId == campaign.Id && s.ObjectiveVersion == campaign.Version).ToListAsync(ct);
            var tasks = await db.Set<CampaignTask>().Where(t => t.CampaignId == campaign.Id).ToListAsync(ct);
            if (retry is not null && output.MilestoneAssessment?.Status == "completed"
                && (tasks.Any(t => t.ObjectiveVersion == campaign.Version && t.Id != retry.TaskId && t.Status == "queued")
                    || areas.Any(a => a.Status == "pending")))
                output = output with { MilestoneAssessment = null,
                    Summary = output.Summary + "\nThis focused retry does not complete the broader milestone while other queued investigations or proposed areas remain. Review that work before assessing milestone completion." };
            var stagedTasks = 0; var stagedScopes = 0;
            // A user may approve another pending area while the lead is synthesizing.
            // That newly authorized work was absent from the review snapshot and takes precedence.
            var newlyApprovedWork = retry is null && tasks.Any(t => t.ObjectiveVersion == campaign.Version && t.Status == "queued");
            if (newlyApprovedWork)
                output = output with { Status = "continue", Conclusion = "", PrototypeBrief = "", Scopes = [], Tasks = [],
                    NextDecision = new("investigate", "An additional area was approved during this review. Complete that authorized work before selecting the next experiment or conclusion.", "", []),
                    MilestoneAssessment = null, Experiments = [],
                    Summary = output.Summary + "\nAn additional area was approved during this review. Atlas will complete that authorized work before its next synthesis." };
            var cannotContinue = output.Status == "continue" && (campaign.ResearchCallsUsed >= campaign.MaxResearchCalls
                || campaign.ModelCallsUsed >= campaign.MaxModelCalls - 1 || !newlyApprovedWork && tasks.Count >= campaign.MaxTasks);
            if (output.Status == "continue" && !newlyApprovedWork && !claim.NewSavedEvidence && executionPolicy.StopOnNoProgress && campaign.NoProgressRounds >= executionPolicy.NoProgressRoundLimit)
                output = output with { Status = "noProgress", Summary = output.Summary + $"\nPaused after {campaign.NoProgressRounds} rounds without new evidence or a meaningful decision, using the no-progress policy in Settings.", Scopes = [], Tasks = [] };
            var reviewReceipt = await db.Set<CampaignReviewReceipt>().SingleAsync(r => r.Id == claim.LeaseId, ct);
            var previouslyPending = (await db.Set<CampaignEvidenceReceipt>().Where(r => r.CampaignId == campaign.Id && r.AcceptedAt != null && r.EvaluatedAt == null)
                .Select(r => r.Id).ToListAsync(ct)).ToHashSet();
            await CampaignEvidenceLedger.CompleteReviewUnderGateAsync(db, campaign, reviewReceipt, output, packet, fullyReadFindingIds, ct);
            var snapshotReceipts = packet.Evidence.Select(e => e.ReceiptId).Concat(packet.OmittedReceiptIds).Distinct().ToArray();
            var lateEvidence = await db.Set<CampaignEvidenceReceipt>().AnyAsync(r => r.CampaignId == campaign.Id && r.AcceptedAt != null
                && !snapshotReceipts.Contains(r.Id), ct);
            var remainingEvidenceAfterProgress = reviewReceipt.OmittedEvidenceIds.Length > 0
                && reviewReceipt.EvaluatedEvidenceIds.Any(previouslyPending.Contains);
            var reassessEvidence = lateEvidence || remainingEvidenceAfterProgress;
            // The remaining reports may answer the proposed questions. Assess them before
            // persisting work derived from this partial review; independently approved tasks stay intact.
            if (retry is not null)
                retry.FollowUpProposal = Bound(string.Join("\n", output.Tasks.Select(t => $"Proposed investigation in {t.ScopeId}: {t.Question}")
                    .Concat(output.Scopes.Select(s => $"Proposed area: {s.Title}. {s.Question} Boundaries: {s.Boundaries}"))), 16000);
            if (retry is null && output.Status == "continue" && !cannotContinue && !reassessEvidence)
            {
                foreach (var proposed in output.Scopes)
                {
                    ValidateScope(proposed, permitted);
                    if (areas.Any(s => s.NodeId == proposed.NodeId && CampaignApplication.QuestionKey(s.Question) == CampaignApplication.QuestionKey(proposed.Question))) continue;
                    if (areas.Count >= 40) continue;
                    var area = new CampaignScope
                    {
                        CampaignId = campaign.Id, ObjectiveVersion = campaign.Version, NodeId = proposed.NodeId, CreateTopic = proposed.CreateTopic,
                        Title = proposed.Title.Trim(), Description = proposed.Description.Trim(), Question = proposed.Question.Trim(),
                        ExpectedOutcome = proposed.ExpectedOutcome.Trim(), Boundaries = proposed.Boundaries.Trim(),
                        TaskQuestions = proposed.TaskQuestions.Select(q => q.Trim()).GroupBy(CampaignApplication.QuestionKey).Select(g => g.First()).Take(campaignLimits.TasksPerScope).ToArray(), MaxTasks = campaignLimits.TasksPerScope
                    };
                    db.Add(area); areas.Add(area); stagedScopes++;
                    Event(db, campaign, "scopeProposed", $"Approval requested: {area.Title}. {area.Description}", area.Id);
                }
                foreach (var proposed in output.Tasks)
                {
                    var area = areas.FirstOrDefault(s => s.Id == proposed.ScopeId && s.Status == "approved" && s.ObjectiveVersion == campaign.Version)
                        ?? throw new AtlasProblem(502, "Scope approval required", "The lead researcher requested a task outside an approved area. No new tasks were saved.");
                    if (!permitted.Contains(area.NodeId)) throw AtlasProblem.Conflict("An approved area moved outside the campaign scope.");
                    var question = InputRules.Text(proposed.Question, "Investigation question", 4000);
                    var key = CampaignApplication.QuestionKey(question);
                    if (tasks.Any(t => t.ObjectiveVersion == campaign.Version && t.ScopeId == area.Id && t.QuestionKey == key)) continue;
                    if (area.TasksStarted >= area.MaxTasks || tasks.Count >= campaign.MaxTasks) continue;
                    var task = new CampaignTask { CampaignId = campaign.Id, ObjectiveVersion = campaign.Version, NodeId = area.NodeId,
                        ScopeId = area.Id, Title = area.Title, Question = question, QuestionKey = key };
                    db.Add(task); tasks.Add(task); area.TasksStarted++; stagedTasks++;
                    Event(db, campaign, "taskQueued", $"Within approved area: {question}", area.Id, task.Id);
                }
            }
            var previousReview = await db.Set<CampaignReviewReceipt>().Where(r => r.CampaignId == campaign.Id && r.Id != reviewReceipt.Id
                && r.ObjectiveVersion == campaign.Version && r.CompletedAt != null).OrderByDescending(r => r.CreatedAt).FirstOrDefaultAsync(ct);
            var repeated = !claim.NewSavedEvidence && previousReview is not null && previousReview.BasisHash == reviewReceipt.BasisHash
                && (previousReview.DecisionHash == reviewReceipt.DecisionHash || stagedTasks + stagedScopes == 0);
            if (repeated && stagedTasks + stagedScopes == 0) campaign.NoProgressRounds++;
            else if (reviewReceipt.EvaluatedEvidenceIds.Length > 0 || stagedTasks + stagedScopes > 0 || claim.NewSavedEvidence) campaign.NoProgressRounds = 0;
            if (reviewReceipt.OmittedEvidenceIds.Length > 0)
            {
                output = output with { Summary = output.Summary + $"\nEvidence coverage: {reviewReceipt.OmittedEvidenceIds.Length} accepted experiment report(s) still await explicit evaluation; acceptance alone does not mean they informed this result." };
                if (output.Status == "concluded") output = output with { Status = "noProgress", Conclusion = "" };
            }
            if (repeated && executionPolicy.StopOnNoProgress && campaign.NoProgressRounds >= executionPolicy.NoProgressRoundLimit)
                output = output with { Status = "noProgress", Summary = output.Summary + "\nPaused repeated synthesis: no new evidence or meaningful decision was produced." };
            if (reassessEvidence)
                output = output with { NextDecision = new("blocked", retry is null
                    ? "Accepted evidence remains for the queued follow-up assessment before selecting a next action."
                    : "Accepted evidence remains beyond this one-review retry. A further assessment is proposed and requires an explicit continuation.", "", []),
                    MilestoneAssessment = null, Hypotheses = [], Experiments = [], Scopes = [], Tasks = [] };
            else if (output.Status == "noProgress" && output.NextDecision?.Action is "conclude" or "investigate")
                output = output with { NextDecision = new("blocked", output.Summary, "", reviewReceipt.AppliedEvidenceIds), MilestoneAssessment = null };
            await CampaignLifecycleLedger.RecordLineageUnderGateAsync(db, campaign, reviewReceipt, output, milestoneId, tasks, ct);
            await CampaignLifecycleLedger.ApplyReviewUnderGateAsync(db, campaign, reviewReceipt, output, milestoneId, permitted,
                retry is null ? tasks : tasks.Where(t => t.Status != "queued").ToList(), ct);
            Event(db, campaign, "researchDecision", (output.NextDecision?.Action ?? output.Status) + ": " + reviewReceipt.DecisionRationale);
            reviewReceipt.Summary = output.Summary;
            campaign.Summary = output.Summary.Trim(); campaign.Conclusion = output.Conclusion.Trim(); campaign.PrototypeBrief = output.PrototypeBrief.Trim();
            campaign.CitedSourceIds = output.CitedSourceIds.Distinct().ToArray(); campaign.OpenQuestions = output.OpenQuestions.ToArray();
            campaign.ContextTruncated |= context.Truncated; campaign.UpdatedAt = DateTime.UtcNow; campaign.Error = null; campaign.LeaseId = null;
            ApplyUsage(campaign, output.Usage);
            await CampaignAccountingLedger.CompleteOperationUnderGateAsync(db, claim.LeaseId, output.Usage, ct);
            if (retry is not null)
            {
                retry.Status = "completed"; retry.CompletedAt = DateTime.UtcNow;
                campaign.Status = !reassessEvidence && (output.Status is "needsExperiment" or "noProgress") ? output.Status : "paused";
                campaign.CompletedAt = DateTime.UtcNow; campaign.Conclusion = ""; CampaignApplication.StopClock(campaign);
                // A useful scoped answer is retained in the review. It does not silently resolve
                // the parent objective, run siblings, or authorize a newly proposed direction.
                if (!string.IsNullOrWhiteSpace(output.Conclusion))
                    campaign.Summary += "\nRetry finding: " + output.Conclusion.Trim();
                Event(db, campaign, "retryCompleted", "The selected investigation and its review are complete. No other tasks were dispatched. "
                    + (retry.FollowUpProposal.Length > 0 ? "Further research is proposed: " + retry.FollowUpProposal : "Review the result and proposed next action before continuing."), retry.ScopeId, retry.TaskId);
            }
            else if (reassessEvidence)
            {
                campaign.Status = "queued"; campaign.Phase = "synthesizing"; campaign.Conclusion = ""; campaign.CompletedAt = null;
                Event(db, campaign, "evidenceReassessmentQueued", lateEvidence
                    ? "An experiment was accepted after this review's evidence snapshot. One follow-up assessment is queued to incorporate it; this partial review is not the final conclusion."
                    : "This review evaluated previously unread reports. One follow-up assessment is queued for the remaining accepted evidence. Reassessment continues only while it makes new evaluation progress.");
            }
            else if (output.Status != "continue")
            {
                campaign.Status = output.Status; campaign.CompletedAt = DateTime.UtcNow; CampaignApplication.StopClock(campaign);
                Event(db, campaign, output.Status, output.Status == "needsExperiment" ? output.PrototypeBrief : output.Conclusion.Length > 0 ? output.Conclusion : output.Summary);
            }
            else if (cannotContinue)
            {
                campaign.Status = "budgetExhausted"; campaign.Error = "The authorized task/research allowance is exhausted. Review this synthesis, then explicitly increase the budget and resume if more work is useful.";
                CampaignApplication.StopClock(campaign); Event(db, campaign, "budgetExhausted", campaign.Summary + "\n" + campaign.Error);
            }
            else if (stagedTasks > 0 || newlyApprovedWork)
            { campaign.Status = "queued"; campaign.Phase = "researching"; Event(db, campaign, "synthesized", output.Summary); }
            else if (areas.Any(s => s.Status == "pending"))
            { campaign.Status = "awaitingApproval"; CampaignApplication.StopClock(campaign); Event(db, campaign, "awaitingApproval", output.Summary); }
            else
            {
                campaign.Status = "noProgress"; campaign.CompletedAt = DateTime.UtcNow; CampaignApplication.StopClock(campaign);
                Event(db, campaign, "noProgress", output.Summary + "\nStopped: the review produced no new authorized investigation or meaningful scope proposal. Review saved work, change the objective, or design a prototype.");
            }
            if (context.Truncated) Event(db, campaign, "coverage", "This review used bounded saved context. It does not establish that omitted material was reviewed.");
            await db.SaveChangesAsync(ct);
        }
        finally { runtime.Writes.Release(); }
    }

    private async Task CompleteTaskAsync(CampaignClaim claim, ResearchOutput output, ScopeContext context, CancellationToken ct)
    {
        if (output is null || string.IsNullOrWhiteSpace(output.Summary) || output.Sources is null || output.Findings is null || output.Summary.Length > 20000)
            throw new AtlasProblem(502, "Invalid research result", "The research result was incomplete. No evidence was saved.");
        using var scope = scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var campaign = await db.Set<ResearchCampaign>().SingleAsync(c => c.Id == claim.CampaignId, ct);
            var task = await db.Set<CampaignTask>().SingleAsync(t => t.Id == claim.TaskId, ct);
            if (!await CurrentAsync(db, campaign, claim, ct) || task.Status != "running" || task.ObjectiveVersion != campaign.Version) return;
            if (!HasTime(campaign)) { await StopBudgetAsync(db, campaign, ct); return; }
            var area = await db.Set<CampaignScope>().SingleAsync(s => s.Id == task.ScopeId, ct);
            var node = await db.Nodes.Include(n => n.Findings).Include(n => n.Sources).SingleAsync(n => n.Id == task.NodeId, ct);
            if (area.Status != "approved" || node.ArchivedAt is not null) throw AtlasProblem.Conflict("The approved task scope is no longer active.");
            var sourceIds = new Dictionary<int, string>(); var newSources = new HashSet<string>(); var reusedSources = new HashSet<string>();
            var newFindings = new HashSet<string>(); var reusedFindings = new HashSet<string>();
            for (var index = 0; index < Math.Min(output.Sources.Count, 12); index++)
            {
                var source = output.Sources[index];
                if (source is null || !InputRules.IsSourceUrl(source.Url) || source.Url.Length > 2048) continue;
                var existing = node.Sources.FirstOrDefault(s => s.Url == source.Url.Trim() && s.Origin == "web" && s.ImportId is null);
                if (existing is null)
                {
                    existing = new Source { NodeId = node.Id, Title = Bound(source.Title, 300), Url = source.Url.Trim(), Excerpt = Bound(source.Excerpt, 4000) };
                    node.Sources.Add(existing); newSources.Add(existing.Id);
                }
                else if (!newSources.Contains(existing.Id)) reusedSources.Add(existing.Id);
                sourceIds[index] = existing.Id;
            }
            foreach (var finding in output.Findings.Take(12))
            {
                if (finding is null || string.IsNullOrWhiteSpace(finding.Text)) continue;
                var citations = (finding.SourceIndexes ?? []).Where(sourceIds.ContainsKey).Select(i => sourceIds[i]).Distinct().ToArray();
                var text = Bound(finding.Text, 6000);
                if (citations.Length == 0 && !text.StartsWith("Unverified", StringComparison.OrdinalIgnoreCase) && !text.StartsWith("Demo", StringComparison.OrdinalIgnoreCase)) text = "Unverified: " + text;
                var existing = node.Findings.FirstOrDefault(f => f.Text.Equals(text, StringComparison.OrdinalIgnoreCase));
                if (existing is not null) { if (!newFindings.Contains(existing.Id)) reusedFindings.Add(existing.Id); continue; }
                var saved = new Finding { NodeId = node.Id, Text = text, SourceIds = citations,
                    Confidence = citations.Length > 0 && finding.Confidence is "medium" or "high" ? finding.Confidence : "low" };
                node.Findings.Add(saved); newFindings.Add(saved.Id);
            }
            task.Summary = Bound(output.Summary, 12000); task.Status = "completed"; task.CompletedAt = DateTime.UtcNow; task.ContextTruncated = context.Truncated;
            task.FindingIds = newFindings.ToArray(); task.SourceIds = newSources.ToArray(); task.ReusedFindingIds = reusedFindings.ToArray(); task.ReusedSourceIds = reusedSources.ToArray();
            task.ResultKey = Knowledge.CampaignKnowledgeReuse.ResultFingerprint(
                node.Findings.Where(f => newFindings.Contains(f.Id) || reusedFindings.Contains(f.Id)),
                node.Sources.Where(s => newSources.Contains(s.Id) || reusedSources.Contains(s.Id)));
            task.InputTokens = output.Usage?.InputTokens; task.OutputTokens = output.Usage?.OutputTokens; task.ObservedSearchCalls = output.Usage?.SearchCalls;
            campaign.TasksCompleted++; campaign.ContextTruncated |= context.Truncated; campaign.UpdatedAt = DateTime.UtcNow;
            campaign.NoProgressRounds = newFindings.Count + newSources.Count == 0 ? campaign.NoProgressRounds + 1 : 0;
            ApplyUsage(campaign, output.Usage); node.UpdatedAt = DateTime.UtcNow;
            await CampaignAccountingLedger.CompleteOperationUnderGateAsync(db, claim.LeaseId, output.Usage, ct);
            if (claim.RetryId is not null && await CampaignRetryLedger.ActiveAsync(db, campaign.Id, ct) is { } retry)
                retry.Status = "awaitingReview";
            Event(db, campaign, "taskCompleted", $"{task.Title}: {task.Summary}\nSaved {newFindings.Count} findings and {newSources.Count} sources; reused {reusedFindings.Count} findings and {reusedSources.Count} sources.", area.Id, task.Id);
            // The scheduler waits for the whole active batch, then always calls the lead
            // researcher once to integrate the result. Worker output cannot self-approve work.
            await db.SaveChangesAsync(ct);
        }
        finally { runtime.Writes.Release(); }
    }

    private async Task FailAsync(CampaignClaim claim, string message)
    {
        using var scope = scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        await runtime.Writes.WaitAsync();
        try
        {
            var campaign = await db.Set<ResearchCampaign>().FirstOrDefaultAsync(c => c.Id == claim.CampaignId);
            if (campaign is null) return;
            if (!await CurrentAsync(db, campaign, claim, default))
            { await CampaignAccountingLedger.StopOperationUnderGateAsync(db, claim.LeaseId, "cancelled", default); await db.SaveChangesAsync(); return; }
            if (claim.TaskId is not null)
            {
                var task = await db.Set<CampaignTask>().SingleAsync(t => t.Id == claim.TaskId);
                if (task.Status != "running") return;
                task.Status = "failed"; task.CompletedAt = DateTime.UtcNow; task.Error = message;
                var usage = await db.Set<CampaignInvocation>().AsNoTracking().Where(i => i.OperationId == claim.LeaseId).ToListAsync();
                task.InputTokens = usage.Count > 0 && usage.All(i => i.InputTokens.HasValue) ? usage.Sum(i => i.InputTokens!.Value) : null;
                task.OutputTokens = usage.Count > 0 && usage.All(i => i.OutputTokens.HasValue) ? usage.Sum(i => i.OutputTokens!.Value) : null;
                task.ObservedSearchCalls = usage.Count > 0 && usage.All(i => i.ObservedSearchCalls.HasValue) ? usage.Sum(i => i.ObservedSearchCalls!.Value) : null;
            }
            // Fail the offending operation, not every concurrent reservation.
            // Other running tasks are cancelled by the campaign's fail-fast policy.
            await CampaignAccountingLedger.StopOperationUnderGateAsync(db, claim.LeaseId, "failed", default);
            await CampaignAccountingLedger.StopOpenUnderGateAsync(db, campaign.Id, "cancelled", default);
            campaignRuntime.Cancel(campaign.Id);
            // The failed task is still "running" in the database until SaveChanges.
            // EF identity resolution returns its tracked (already failed) instance.
            // Exclude it by identity and respect the current tracked state.
            foreach (var other in (await db.Set<CampaignTask>()
                .Where(t => t.CampaignId == campaign.Id && t.Id != claim.TaskId && t.Status == "running")
                .ToListAsync()).Where(t => t.Status == "running"))
            { other.Status = "cancelled"; other.CompletedAt = DateTime.UtcNow; other.Error = "The campaign stopped after another attempt failed."; }
            CampaignApplication.StopClock(campaign); campaign.Status = HasTime(campaign) ? "failed" : "budgetExhausted";
            campaign.Error = message; campaign.LeaseId = null; campaign.UpdatedAt = DateTime.UtcNow;
            campaign.UsageComplete = false; Event(db, campaign, campaign.Status, message, taskId: claim.TaskId);
            if (claim.RetryId is not null && await CampaignRetryLedger.ActiveAsync(db, campaign.Id, default) is { } retry)
                retry.Status = "failed";
            await db.SaveChangesAsync();
        }
        finally { runtime.Writes.Release(); }
    }

    private async Task StopBudgetAsync(AtlasDb db, ResearchCampaign campaign, CancellationToken ct)
    {
        if (campaign.Status == "running") campaign.UsageComplete = false;
        campaignRuntime.Cancel(campaign.Id); CampaignApplication.StopClock(campaign); campaign.Status = "budgetExhausted";
        await CampaignAccountingLedger.StopOpenUnderGateAsync(db, campaign.Id, "cancelled", ct);
        campaign.Error = "The authorized campaign budget is exhausted. Completed work is retained; explicitly increase the limits and resume to continue.";
        campaign.LeaseId = null; campaign.UpdatedAt = DateTime.UtcNow;
        foreach (var task in await db.Set<CampaignTask>().Where(t => t.CampaignId == campaign.Id && t.Status == "running").ToListAsync(ct))
        { task.Status = "cancelled"; task.CompletedAt = DateTime.UtcNow; task.Error = campaign.Error; }
        Event(db, campaign, "budgetExhausted", campaign.Error); await db.SaveChangesAsync(ct);
    }
    private static bool Current(ResearchCampaign campaign, CampaignClaim claim) => campaign.Version == claim.Version
        && campaign.Provider == claim.Provider && campaign.Model == claim.Model
        && campaign.Status is "running" or "queued" && (claim.TaskId is not null || campaign.LeaseId == claim.LeaseId);
    private static async Task<bool> CurrentAsync(AtlasDb db, ResearchCampaign campaign, CampaignClaim claim, CancellationToken ct)
    {
        if (!Current(campaign, claim)) return false;
        var retry = await CampaignRetryLedger.ActiveAsync(db, campaign.Id, ct);
        // Selecting a retry requires all earlier work to have stopped. A late callback from
        // any former reservation cannot become current again merely because the campaign resumes.
        if (claim.RetryId is null) return retry is null;
        return retry?.Id == claim.RetryId && (claim.TaskId is null ? retry.ReviewId == claim.LeaseId
            : retry.TaskId == claim.TaskId && retry.InvestigationOperationId == claim.LeaseId);
    }
    private static bool HasTime(ResearchCampaign campaign) => Remaining(campaign) > 0;
    private static double Remaining(ResearchCampaign campaign) => campaign.MaxDurationMinutes * 60d - CampaignApplication.ElapsedSeconds(campaign);
    private static string Bound(string? value, int max) => WorkflowService.Bound(value, max);
    private static void ApplyUsage(ResearchCampaign campaign, ResearchUsage? usage)
    {
        if (usage?.InputTokens is >= 0) campaign.InputTokens = (campaign.InputTokens ?? 0) + usage.InputTokens;
        if (usage?.OutputTokens is >= 0) campaign.OutputTokens = (campaign.OutputTokens ?? 0) + usage.OutputTokens;
        if (usage?.SearchCalls is >= 0) campaign.ObservedSearchCalls = (campaign.ObservedSearchCalls ?? 0) + usage.SearchCalls;
        if (usage?.InputTokens is null || usage.OutputTokens is null || usage.SearchCalls is null) campaign.UsageComplete = false;
    }
    private static void Event(AtlasDb db, ResearchCampaign campaign, string kind, string summary, string? scopeId = null, string? taskId = null) => db.Add(new CampaignEvent
    { CampaignId = campaign.Id, ObjectiveVersion = campaign.Version, Kind = kind, Summary = summary, ScopeId = scopeId, TaskId = taskId });
    private static void ValidateScope(ProposedCampaignScope proposed, HashSet<string> permitted)
    {
        if (!permitted.Contains(proposed.NodeId)) throw new AtlasProblem(502, "Invalid scope proposal", "The proposed area references a topic outside this campaign.");
        InputRules.Text(proposed.Title, "Area title", 160); InputRules.Text(proposed.Description, "Area explanation", 2000);
        InputRules.Text(proposed.Question, "Area question", 4000); InputRules.Text(proposed.ExpectedOutcome, "Expected outcome", 2000);
        InputRules.Text(proposed.Boundaries, "Area boundaries", 2000);
        if (proposed.TaskQuestions is null || proposed.TaskQuestions.Count is < 1 or > 3) throw new AtlasProblem(502, "Invalid research plan", "An area must propose one to three bounded investigations.");
        foreach (var question in proposed.TaskQuestions) InputRules.Text(question, "Investigation question", 4000);
    }
}
