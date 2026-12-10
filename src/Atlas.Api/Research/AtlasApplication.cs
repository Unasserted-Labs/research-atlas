using Atlas.Api.Data;
using Atlas.Api.Conversations;
using Atlas.Api.Context;
using System.Text.RegularExpressions;
using Atlas.Api.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Api.Research;

public record SetupRequest(string Name, string Instructions, bool SeedExample);
public record WorkspaceRequest(string Name, string Instructions);
public record CreateNodeRequest(string ParentId, string Title, string Question, bool RunResearch, string Category = "topic");
public record UpdateNodeRequest(string? Title = null, string? Question = null, string? Category = null, long? ExpectedVersion = null);
public record MessageRequest(string Content, bool IncludeRelated = false, string? RequestId = null, string? ContextProfile = null, IReadOnlyList<ChatAttachmentInput>? Attachments = null, bool Unified = false);
public record DecisionRequest(string Decision);

public sealed class AtlasApplication(AtlasDb db, WorkRuntime runtime, IResearchEngine engine,
    ContextBuilder contexts, BudgetService budgets, ResearchLimits limits, ProposalService proposals,
    WorkspaceScope selection, WorkspaceApplication workspaces, TreeEditor tree, WorkflowService workflow, ConversationApplication conversations, AdaptiveContextBuilder adaptiveContexts,
    Atlas.Api.Knowledge.KnowledgeSessionFactory knowledgeSessions, ChatResearchApplication chatResearch,
    ConversationMemoryService conversationMemory, ContextPolicy contextPolicy)
{
    public async Task<object> StateAsync(CancellationToken ct)
    {
        // The separate queries must share one writer boundary: a completed job must
        // never be paired with evidence read before its atomic completion commit.
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var workspace = await selection.OptionalAsync(ct, true);
            var workspaceId = workspace?.Id ?? "";
            var ids = db.Nodes.Where(n => n.WorkspaceId == workspaceId).Select(n => n.Id);
            return new
            {
                Workspace = workspace,
                Nodes = await db.Nodes.AsNoTracking().Where(n => n.WorkspaceId == workspaceId).Include(n => n.Findings).Include(n => n.Sources).OrderBy(n => n.CreatedAt).ToListAsync(ct),
                Proposals = await db.Proposals.AsNoTracking().Where(p => ids.Contains(p.ParentNodeId)).OrderBy(p => p.CreatedAt).ToListAsync(ct),
                Jobs = await db.Jobs.AsNoTracking().Where(j => ids.Contains(j.NodeId)).OrderByDescending(j => j.CreatedAt).Take(500).ToListAsync(ct),
                NodeRelations = await db.NodeRelations.AsNoTracking().Where(r => r.WorkspaceId == workspaceId).ToListAsync(ct),
                EvidenceLinks = await db.EvidenceLinks.AsNoTracking().Where(l => l.WorkspaceId == workspaceId).ToListAsync(ct),
                Provider = engine.Info
            };
        }
        finally { runtime.Writes.Release(); }
    }

    public async Task<object> SetupAsync(SetupRequest request, CancellationToken ct)
    {
        await runtime.Writes.WaitAsync(ct);
        try
        {
            if (await db.Workspaces.AnyAsync(ct)) throw AtlasProblem.Conflict("This workspace is already set up.");
            WorkspaceApplication.StageCreate(db, new(request.Name, request.Instructions, request.SeedExample));
            await db.SaveChangesAsync(ct);
        }
        finally { runtime.Writes.Release(); }
        return await StateAsync(ct);
    }

    public async Task<Workspace> UpdateWorkspaceAsync(WorkspaceRequest request, CancellationToken ct) =>
        await workspaces.RenameAsync((await selection.RequireAsync(ct)).Id, new(request.Name, request.Instructions), ct);

    public async Task<ResearchNode> CreateNodeAsync(CreateNodeRequest request, CancellationToken ct)
    {
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var parent = await RequireNodeAsync(request.ParentId, ct);
            await budgets.CheckNewNodeAsync(parent, ct);
            if (!TreeRules.Categories.Contains(request.Category)) throw AtlasProblem.Invalid("Unsupported topic category.");
            var node = NewNode(parent, request.Title, request.Question); node.Category = request.Category;
            (await selection.RequireAsync(ct)).StructureVersion++;
            if (request.RunResearch)
            {
                RequireProvider();
                await budgets.CheckJobAsync(node, ct);
                db.Nodes.Add(node);
                var goal = await workflow.StageRequestedAsync(parent, node.Question, "research", ct);
                var job = Queue(node, goal, newNode: true);
                await workflow.StageJobAsync(job, "queued", $"Research queued: {node.Title}.", ct);
            }
            db.Nodes.Add(node);
            await db.SaveChangesAsync(ct);
            return node;
        }
        finally { runtime.Writes.Release(); }
    }

    public async Task<ResearchNode> UpdateNodeAsync(string id, UpdateNodeRequest request, CancellationToken ct)
    {
        var workspace = await selection.RequireAsync(ct);
        await tree.ApplyAsync(workspace.Id, new(request.ExpectedVersion ?? workspace.StructureVersion,
            [new("update", NodeId: id, Title: request.Title, Question: request.Question, Category: request.Category)], "Edit topic"), ct);
        return await RequireNodeAsync(id, ct);
    }

    public async Task<List<ChatMessage>> MessagesAsync(string id, CancellationToken ct)
    {
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var node = await selection.RequireNodeAsync(id, ct, true);
            await ConversationStore.BackfillAsync(db, ct);
            var conversation = await ConversationStore.LegacyAsync(db, node, ct);
            await db.SaveChangesAsync(ct);
            return await db.Messages.AsNoTracking().Where(m => m.ConversationId == conversation.Id).OrderBy(m => m.CreatedAt).ToListAsync(ct);
        }
        finally { runtime.Writes.Release(); }
    }

    public async Task<object> ScopeAsync(string id, CancellationToken ct, bool includeRelated = false)
    {
        await RequireNodeAsync(id, ct);
        var scope = await contexts.BuildAsync(id, ct, includeRelated);
        return new { scope.NodeIds, scope.AncestorIds, scope.FindingCount, scope.SourceCount, scope.Truncated };
    }

    public async Task<object> ChatAsync(string id, MessageRequest request, CancellationToken ct)
    {
        string conversationId;
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var node = await RequireNodeAsync(id, ct);
            await ConversationStore.BackfillAsync(db, ct);
            conversationId = (await ConversationStore.LegacyAsync(db, node, ct)).Id;
            await db.SaveChangesAsync(ct);
        }
        finally { runtime.Writes.Release(); }
        return await ChatConversationAsync(conversationId, request, ct);
    }

    public async Task<object> ChatConversationAsync(string conversationId, MessageRequest request, CancellationToken ct)
    {
        if (request.Unified)
        {
            request = request with { ContextProfile = request.ContextProfile ?? contextPolicy.DefaultProfileId() };
            var command = await chatResearch.TryCommandAsync(conversationId, request, ct);
            if (command is not null) return command;
        }
        string? memoryNotice = null;
        if (request.Unified && (request.RequestId is null || !await db.Messages.AnyAsync(m => m.ConversationId == conversationId && m.ClientRequestId == request.RequestId, ct)))
            memoryNotice = (await conversationMemory.TryAutomaticAsync(conversationId, ct)).Notice;
        var conversation = await conversations.RequireAsync(conversationId, ct);
        var submittedMode = conversation.Mode;
        var submittedRoots = conversation.ScopeNodeIds.ToArray();
        var id = submittedRoots[0];
        var content = ContextPolicy.Message(request.Content);
        var submittedAttachments = ContextPolicy.ValidateAttachments(request.Attachments);
        var requestId = RequestId(request.RequestId);
        // Bind a waiting chat to the provider/model selected when it was submitted.
        // Once an execution slot is held, provider configuration cannot change.
        var submittedProvider = engine.Info;
        ChatMessage? storedUser = null;
        var reservation = Guid.NewGuid().ToString();
        await runtime.Writes.WaitAsync(ct);
        try { var selected = await RequireNodeAsync(id, ct); runtime.ActiveChats[reservation] = selected.WorkspaceId; }
        finally { runtime.Writes.Release(); }
        var chatGate = runtime.ChatGate(conversation.LegacyNodeId ?? "conversation:" + conversationId);
        var chatAcquired = false;
        try
        {
            await chatGate.WaitAsync(ct); chatAcquired = true;
            await runtime.Executions.WaitAsync(ct);
            try
            {
                ChatMessage user;
                ScopeContext scope;
                Workspace workspace;
                PreparedChatContext prepared;
                string effectiveMode;
                string? researchActionContext = null;
                await runtime.Writes.WaitAsync(ct);
                try
                {
                    var node = await RequireNodeAsync(id, ct);
                    await db.Entry(conversation).ReloadAsync(ct);
                    await conversations.RequireAsync(conversationId, ct);
                    if (conversation.Mode != submittedMode || !conversation.ScopeNodeIds.SequenceEqual(submittedRoots))
                        throw AtlasProblem.Conflict("The conversation mode or knowledge scope changed while this message was waiting. Review it and send again.");
                    if (requestId is not null)
                    {
                        var prior = await db.Messages.FirstOrDefaultAsync(m => m.ConversationId == conversationId && m.Role == "user" && m.ClientRequestId == requestId, ct);
                        if (prior is not null)
                        {
                            var priorAttachments = await db.Set<ChatAttachment>().AsNoTracking().Where(a => a.MessageId == prior.Id).OrderBy(a => a.Id).ToListAsync(ct);
                            var matchingDocuments = priorAttachments.Select(a => (a.FileName, a.MediaType, a.Sha256)).Order()
                                .SequenceEqual(submittedAttachments.Select(a => (a.FileName, a.MediaType, a.Sha256)).Order());
                            if (prior.Content != content || prior.IncludeRelated != request.IncludeRelated || !matchingDocuments
                                || (request.ContextProfile is not null && prior.ContextReport?.Profile != ContextPolicy.ProfileId(request.ContextProfile)))
                                throw AtlasProblem.Conflict("This message request ID was already used with different content, documents, scope, or context profile.");
                            prior.Attachments = priorAttachments.Select(a => a.Info()).ToArray();
                            var priorReply = await db.Messages.FirstOrDefaultAsync(m => m.ReplyToMessageId == prior.Id && m.ConversationId == conversationId, ct);
                            if (priorReply is not null) return new { User = prior, Assistant = priorReply };
                            throw AtlasProblem.Conflict("This message was already saved. Its response is pending or failed; send a new request ID to explicitly retry.");
                        }
                    }
                    var activeProvider = engine.Info;
                    if (activeProvider.Mode != submittedProvider.Mode || activeProvider.Model != submittedProvider.Model)
                        throw AtlasProblem.Conflict("The provider or model changed while this message was waiting. Review the selected provider and send the message again.");
                    RequireProvider(activeProvider);
                    workspace = await selection.RequireAsync(ct);
                    prepared = await adaptiveContexts.PrepareAsync(conversation, workspace, request with { Content = content }, submittedAttachments, ct);
                    if (!prepared.Report.Fits) throw AtlasProblem.Invalid(prepared.Report.Notices.Last());
                    scope = prepared.Scope;
                    effectiveMode = request.Unified || await ConversationCampaignContext.IsDiscussionAsync(db, conversation, ct) ? "ask" : conversation.Mode;
                    if (request.Unified) researchActionContext = await chatResearch.ActionContextAsync(conversation, ct);
                    conversation.ContextProfile = prepared.Report.Profile;
                    await budgets.ReserveCallAsync(node, "chat", ct);
                    user = new() { NodeId = id, ConversationId = conversationId, Content = content, ScopeNodeIds = scope.NodeIds,
                        ClientRequestId = requestId, IncludeRelated = request.IncludeRelated, ResponseStatus = "pending", ContextReport = prepared.Report,
                        Attachments = submittedAttachments.Select(a => a.Info()).ToArray() };
                    db.Messages.Add(user);
                    foreach (var attachment in submittedAttachments)
                    {
                        attachment.WorkspaceId = workspace.Id; attachment.ConversationId = conversationId; attachment.MessageId = user.Id;
                        db.Add(attachment);
                    }
                    await db.SaveChangesAsync(ct); storedUser = user;
                }
                finally { runtime.Writes.Release(); }
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(limits.TimeoutSeconds));
                ChatOutput response;
                var knowledge = await knowledgeSessions.ForConversationAsync(conversation, scope, timeout.Token);
                try
                {
                    response = await engine.ChatAsync(new(content, workspace.Instructions, scope.Text + "\n" + prepared.AdditionalContext, prepared.History, effectiveMode)
                    {
                        InputTokenBudget = prepared.Report.InputTokenBudget, ModelContextTokens = prepared.ModelContextTokens,
                        OutputReserveTokens = prepared.Report.OutputReserveTokens, ConversationId = conversationId,
                        AllowedNodeIds = scope.NodeIds, AllowedSourceIds = scope.AllowedSourceIds,
                        Report = prepared.Report, Knowledge = knowledge, Unified = request.Unified
                    }, timeout.Token);
                    timeout.Token.ThrowIfCancellationRequested();
                }
                catch (Exception ex)
                {
                    if (ex is OperationCanceledException && !ct.IsCancellationRequested)
                        throw new AtlasProblem(504, "Response timed out", "The model did not respond within the configured time budget. Your message was saved; no automatic retry was made.");
                    if (ex is AtlasProblem or OperationCanceledException) throw;
                    throw new AtlasProblem(502, "Model unavailable", "The provider could not finish this response. Your message was saved; no automatic retry was made.");
                }
                if (response is null || string.IsNullOrWhiteSpace(response.Content) || response.Content.Length > 64000)
                    throw new AtlasProblem(502, "Invalid model response", "The provider returned an empty or oversized answer. Your message was saved; no automatic retry was made.");
                var reply = response.Content.Trim();
                var allowed = scope.AllowedSourceIds.ToHashSet();
                allowed.UnionWith(knowledge.AllowedSourceIds);
                var assistant = new ChatMessage
                {
                    NodeId = id, ConversationId = conversationId, Role = "assistant", Content = reply, ScopeNodeIds = scope.NodeIds,
                    ReplyToMessageId = user.Id, IncludeRelated = request.IncludeRelated,
                    ContextReport = prepared.Report with { ActualInputTokens = response.Usage?.InputTokens, ActualOutputTokens = response.Usage?.OutputTokens,
                        RetrievalCount = response.RetrievalCount, ModelRequests = response.ModelRequests, Notices = prepared.Report.Notices.Concat(response.RetrievalNotices)
                            .Concat(string.IsNullOrWhiteSpace(memoryNotice) ? [] : new[] { memoryNotice }).Distinct().ToArray() },
                    Citations = (response.CitedSourceIds ?? []).Where(allowed.Contains).Distinct().ToArray()
                };
                assistant.Discovery = Discovery.DiscoveryPersistence.Bind(response.Discovery, conversationId, assistant.Id,
                    scope.NodeIds.ToHashSet(StringComparer.Ordinal), allowed);
                await runtime.Writes.WaitAsync(ct);
                try
                {
                    var selectedNode = await RequireNodeAsync(id, ct);
                    var suppliedProposalIds = Regex.Matches(scope.Text, @"(?:APPROVAL|PROPOSED WORK) \[([^\]]+)\]")
                        .Select(match => match.Groups[1].Value).ToHashSet();
                    var requestedReferences = (response.ProposalIds ?? []).Where(suppliedProposalIds.Contains).Distinct().Take(20).ToArray();
                    assistant.ProposalIds = await db.Proposals.Where(p => requestedReferences.Contains(p.Id) && scope.NodeIds.Contains(p.ParentNodeId))
                        .Select(p => p.Id).ToArrayAsync(ct);
                    assistant.CampaignScopeIds = await ConversationCampaignContext.ValidateReferencesAsync(db, conversation, scope, response.CampaignScopeIds, ct);
                    if (request.Unified)
                    {
                        await db.Entry(conversation).ReloadAsync(ct);
                        assistant.ResearchAction = await chatResearch.SuggestAsync(conversation, user, response.ResearchAction, researchActionContext, ct);
                    }
                    // The link may have been created while the provider was answering.
                    // Recheck under the write gate before creating any legacy work.
                    if (!request.Unified && effectiveMode == "research" && !await ConversationCampaignContext.IsDiscussionAsync(db, conversation, ct)
                        && response.Proposals is { Count: > 0 })
                    {
                        var goal = await workflow.StageRequestedAsync(selectedNode, content, "chat", ct, user.Id, requestId,
                            originConversationId: conversationId);
                        user.GoalId = goal.Id; assistant.GoalId = goal.Id;
                        var proposed = await proposals.AppendPendingAsync(selectedNode, response.Proposals, ct,
                            origin: new(goal.Id, user.Id, selectedNode.Id, RequestId: requestId, Origin: "chat", OriginConversationId: conversationId), scopeRootIds: conversation.ScopeNodeIds);
                        await workflow.StageProposalsAsync(selectedNode, goal, proposed, ct);
                        assistant.ProposalIds = assistant.ProposalIds.Concat(proposed.Select(p => p.Id)).Distinct().ToArray();
                    }
                    conversation.UpdatedAt = DateTime.UtcNow;
                    if (conversation.Title == "New chat") conversation.Title = WorkflowService.Bound(content.Split('\n').First(line => !string.IsNullOrWhiteSpace(line)).Trim(), 160);
                    user.ResponseStatus = "completed";
                    db.Messages.Add(assistant);
                    // The reply and its proposals are saved together. A chat can propose
                    // research, but only an explicit approval may create a node/job.
                    await db.SaveChangesAsync(ct);
                }
                finally { runtime.Writes.Release(); }
                return new { User = user, Assistant = assistant };
            }
            finally { runtime.Executions.Release(); }
        }
        catch
        {
            if (storedUser is not null) await MarkMessageFailedAsync(storedUser);
            throw;
        }
        finally { if (chatAcquired) chatGate.Release(); runtime.ActiveChats.TryRemove(reservation, out _); }
    }

    private async Task MarkMessageFailedAsync(ChatMessage message)
    {
        await runtime.Writes.WaitAsync();
        try
        {
            // Never save staged model output when the final response transaction failed.
            db.ChangeTracker.Clear();
            await db.Messages.Where(m => m.Id == message.Id && m.ResponseStatus == "pending")
                .ExecuteUpdateAsync(setters => setters.SetProperty(m => m.ResponseStatus, "failed"));
        }
        finally { runtime.Writes.Release(); }
    }

    public async Task<ResearchJob> StartResearchAsync(string id, CancellationToken ct, StartResearchRequest? request = null)
    {
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var node = await RequireNodeAsync(id, ct);
            var requestId = RequestId(request?.RequestId);
            var origin = await RequireNodeAsync(request?.OriginConversationNodeId ?? id, ct);
            if (request?.OriginMessageId is not null && !await db.Messages.AnyAsync(m => m.Id == request.OriginMessageId && m.NodeId == origin.Id && m.Role == "user", ct))
                throw AtlasProblem.Invalid("The originating message must belong to the originating conversation.");
            var ancestry = node;
            while (ancestry.Id != origin.Id && ancestry.ParentId is not null)
                ancestry = await db.Nodes.SingleAsync(n => n.Id == ancestry.ParentId && n.WorkspaceId == node.WorkspaceId, ct);
            if (ancestry.Id != origin.Id) throw AtlasProblem.Invalid("The originating conversation must contain the research topic in its scope.");
            var prior = requestId is null ? null : await db.Jobs.FirstOrDefaultAsync(j => j.NodeId == id && j.Kind == "research" && j.RequestId == requestId, ct);
            if (prior is not null)
            {
                if (prior.OriginConversationNodeId != origin.Id || prior.OriginMessageId != request?.OriginMessageId)
                    throw AtlasProblem.Conflict("This research request ID was already used with a different origin.");
                return prior;
            }
            RequireProvider();
            await budgets.CheckJobAsync(node, ct);
            var goal = await workflow.StageRequestedAsync(origin, node.Question, "research", ct, request?.OriginMessageId, requestId);
            var job = Queue(node, goal, requestId: requestId);
            await workflow.StageJobAsync(job, "queued", $"Research queued: {node.Title}.", ct);
            await db.SaveChangesAsync(ct);
            return job;
        }
        finally { runtime.Writes.Release(); }
    }

    public async Task<ResearchJob> AssessAsync(string id, AssessmentRequest request, CancellationToken ct)
    {
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var node = await RequireNodeAsync(id, ct);
            var objective = ContextPolicy.Message(request.Objective ?? node.Question);
            var requestId = RequestId(request.RequestId);
            var prior = requestId is null ? null : await db.Jobs.FirstOrDefaultAsync(j => j.NodeId == id && j.Kind == "assessment" && j.RequestId == requestId, ct);
            if (prior is not null)
            {
                var oldGoal = await db.ResearchGoals.SingleAsync(g => g.Id == prior.GoalId, ct);
                if (oldGoal.Objective != objective) throw AtlasProblem.Conflict("This assessment request ID was already used for another objective.");
                return prior;
            }
            RequireProvider();
            await budgets.CheckJobAsync(node, ct, allowWorkspace: true);
            var goal = await workflow.StageRequestedAsync(node, objective, "assessment", ct, requestId: requestId);
            var job = Queue(node, goal, "assessment", requestId: requestId);
            await workflow.StageJobAsync(job, "queued", $"Assessment queued for {node.Title}. It will review saved knowledge and propose optional next topics; it will not start follow-up research.", ct);
            await db.SaveChangesAsync(ct);
            return job;
        }
        finally { runtime.Writes.Release(); }
    }

    public async Task<object> DecideAsync(string id, DecisionRequest request, CancellationToken ct)
    {
        if (request.Decision is not ("approve" or "reject" or "defer" or "pending")) throw AtlasProblem.Invalid("Decision must be approve, reject, defer, or pending.");
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var proposal = await db.Proposals.FindAsync([id], ct) ?? throw AtlasProblem.NotFound("Research proposal");
            await RequireNodeAsync(proposal.ParentNodeId, ct);
            if (proposal.Status == "approved")
            {
                if (request.Decision != "approve") throw AtlasProblem.Conflict("Approved proposals cannot be reversed. Cancel their research job instead.");
                var previousNode = await db.Nodes.Include(n => n.Findings).Include(n => n.Sources).FirstOrDefaultAsync(n => n.Id == proposal.NodeId, ct);
                var previousJob = await db.Jobs.Where(j => j.NodeId == proposal.NodeId).OrderBy(j => j.CreatedAt).FirstOrDefaultAsync(ct);
                return new { Proposal = proposal, Node = previousNode, Job = previousJob };
            }
            if (proposal.Status == "rejected" && request.Decision is not ("reject" or "pending"))
                throw AtlasProblem.Conflict("Return this rejected proposal to review before approving it.");
            ResearchNode? node = null; ResearchJob? job = null;
            if (request.Decision == "approve")
            {
                RequireProvider();
                var parent = await RequireNodeAsync(proposal.ParentNodeId, ct);
                await budgets.CheckNewNodeAsync(parent, ct);
                node = NewNode(parent, proposal.Title, proposal.Question);
                await budgets.CheckJobAsync(node, ct);
                db.Nodes.Add(node);
                (await selection.RequireAsync(ct)).StructureVersion++;
                ResearchGoal goal;
                if (proposal.GoalId is not null)
                    goal = await db.ResearchGoals.FirstOrDefaultAsync(g => g.Id == proposal.GoalId && g.WorkspaceId == parent.WorkspaceId, ct)
                        ?? throw AtlasProblem.Invalid("This proposal has an invalid research objective.");
                else
                {
                    goal = await workflow.StageRequestedAsync(parent, proposal.Question, "proposal", ct);
                    proposal.GoalId = goal.Id; proposal.OriginConversationNodeId = parent.Id; proposal.OriginConversationId = goal.OriginConversationId;
                }
                job = Queue(node, goal, newNode: true); job.ProposalId = proposal.Id;
                proposal.NodeId = node.Id; proposal.Status = "approved"; proposal.StatusChangedAt = DateTime.UtcNow;
                await workflow.StageDecisionAsync(proposal, "approved", ct);
                await workflow.StageJobAsync(job, "queued", $"Research queued: {node.Title}.", ct);
            }
            else
            {
                var status = request.Decision switch { "reject" => "rejected", "pending" => "pending", _ => "deferred" };
                if (status != proposal.Status)
                {
                    proposal.Status = status; proposal.StatusChangedAt = DateTime.UtcNow;
                    if (status == "pending") proposal.ReviewRequestedAt = proposal.StatusChangedAt;
                    await workflow.StageDecisionAsync(proposal, status, ct);
                }
            }
            // One SaveChanges transaction commits the decision, node, and queued job atomically.
            await db.SaveChangesAsync(ct);
            return new { Proposal = proposal, Node = node, Job = job };
        }
        finally { runtime.Writes.Release(); }
    }

    public async Task<ResearchJob> CancelAsync(string id, CancellationToken ct)
    {
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var job = await db.Jobs.FindAsync([id], ct) ?? throw AtlasProblem.NotFound("Research job");
            await RequireNodeAsync(job.NodeId, ct);
            if (job.Status is "queued" or "running")
            {
                job.Status = "cancelled"; job.CompletedAt = DateTime.UtcNow;
                var node = await RequireNodeAsync(job.NodeId, ct);
                if (job.Kind == "research") { node.Status = string.IsNullOrWhiteSpace(node.Summary) ? "idle" : "complete"; node.UpdatedAt = DateTime.UtcNow; }
                await workflow.StageJobAsync(job, "cancelled", $"{(job.Kind == "assessment" ? "Assessment" : "Research")} cancelled: {node.Title}. No unfinished results were saved.", ct);
                await db.SaveChangesAsync(ct);
                if (runtime.Running.TryGetValue(id, out var running)) running.Cancel();
            }
            return job;
        }
        finally { runtime.Writes.Release(); }
    }

    private Task<ResearchNode> RequireNodeAsync(string id, CancellationToken ct) => selection.RequireNodeAsync(id, ct);
    private void RequireProvider(EngineInfo? selection = null)
    {
        if (!(selection ?? engine.Info).Configured) throw new AtlasProblem(503, "Provider not connected", "Configure the selected model provider before starting. Demo mode is available without credentials.");
    }
    internal static ResearchNode NewNode(ResearchNode parent, string title, string question)
    {
        var node = new ResearchNode { WorkspaceId = parent.WorkspaceId, ParentId = parent.Id, Depth = parent.Depth + 1,
            Title = InputRules.Text(title, "Title", 160), Question = InputRules.Text(question, "Research question", 8000) };
        node.BudgetRootId = parent.Kind == "workspace" ? node.Id : parent.BudgetRootId;
        return node;
    }
    private ResearchJob Queue(ResearchNode node, ResearchGoal goal, string kind = "research", bool newNode = false, string? requestId = null)
    {
        var job = new ResearchJob
        {
            NodeId = node.Id, Provider = engine.Info.Mode, Model = engine.Info.Model, Kind = kind,
            OriginConversationId = goal.OriginConversationId, GoalId = goal.Id, OriginConversationNodeId = goal.OriginConversationNodeId, OriginMessageId = goal.OriginMessageId,
            RequestId = requestId, NewNodeIds = newNode ? [node.Id] : [], ReusedNodeIds = newNode ? [] : [node.Id]
        };
        db.Jobs.Add(job);
        if (kind == "research") { node.Status = "queued"; node.UpdatedAt = DateTime.UtcNow; }
        return job;
    }
    internal static string? RequestId(string? value) => value is null ? null : InputRules.Text(value, "Request ID", 160);

    internal static void SeedExample(AtlasDb db, ResearchNode root)
    {
        var agents = NewNode(root, "Agentic Research Systems", "How can AI agents help researchers investigate complex questions while keeping evidence and decisions traceable?");
        agents.Status = "complete"; agents.Summary = "Example workspace: a research map for agent-assisted investigation. These are illustrative notes, not findings from a live research run.";
        var orchestration = NewNode(agents, "Research orchestration", "How can complex research questions be divided into focused, reviewable investigations?");
        orchestration.Status = "complete"; orchestration.Summary = "Example hypothesis: decompose a broad question into bounded tasks with explicit objectives and review checkpoints. Validate this through research and experiments.";
        var investigation = NewNode(orchestration, "Recursive investigation", "How should an agent identify gaps and propose follow-up questions without expanding scope unnecessarily?");
        investigation.Status = "complete"; investigation.Summary = "Example research direction: separate proposed follow-ups from approved investigations and preserve the reasoning behind each decision.";
        var context = NewNode(investigation, "Context management", "What information should an agent carry forward between related investigations?");
        context.Summary = "Example open question: compare scoped evidence summaries with retrieval of original sources.";
        var evidence = NewNode(agents, "Evidence quality", "How can a research system distinguish sourced claims, hypotheses, and unresolved contradictions?");
        var performance = NewNode(agents, "Research performance", "How should independent investigations share bounded time, context, and model-call budgets?");
        db.Nodes.AddRange(agents, orchestration, investigation, context, evidence, performance);
        var source = new Source
        {
            NodeId = orchestration.Id, Title = "ReAct: Synergizing Reasoning and Acting in Language Models — example source pointer",
            Origin = "example",
            Url = "https://arxiv.org/abs/2210.03629",
            Excerpt = "Illustrative source pointer supplied with the example workspace. Atlas has not retrieved or verified this paper. Start live research to gather evidence."
        };
        db.Sources.Add(source);
        db.Findings.Add(new Finding { NodeId = orchestration.Id, Text = "Example hypothesis, unverified: explicit task boundaries and review checkpoints may help maintain focus during iterative research.", Confidence = "low", SourceIds = [] });
        db.Proposals.AddRange(
            new Proposal { ParentNodeId = orchestration.Id, Title = "Human approval boundaries", Question = "Which research actions should require explicit human approval?", Rationale = "Example proposal: compare review checkpoints before automated exploration." },
            new Proposal { ParentNodeId = evidence.Id, Title = "Source provenance", Question = "How should retrieved evidence be distinguished from unverified source pointers?", Rationale = "Example proposal: investigate traceability and evidence quality." },
            new Proposal { ParentNodeId = context.Id, Title = "Scoped context retrieval", Question = "Which context-selection strategy preserves relevant evidence within a bounded prompt?", Rationale = "Example proposal: compare retrieval and summarization strategies." });
    }
}
