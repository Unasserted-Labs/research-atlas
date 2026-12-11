using System.Text.RegularExpressions;
using Atlas.Api.Campaigns;
using Atlas.Api.Context;
using Atlas.Api.Conversations;
using Atlas.Api.Data;
using Atlas.Api.Settings;
using Atlas.Api.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Api.Research;

public record ChatActionRequest(bool Dismiss = false);
public record ConversationChatResult(ChatMessage User, ChatMessage Assistant);
public record ChatActionResult(ChatMessage Message, CampaignDetail? Research, bool Reused);

/// <summary>Conversation commands and reviewable model suggestions share the existing
/// research state machine. Reading evidence can never invoke this owner-only path.</summary>
public sealed class ChatResearchApplication(AtlasDb db, WorkRuntime runtime, WorkspaceScope workspaces,
    ConversationApplication conversations, CampaignApplication campaigns, ContextPolicy contextPolicy)
{
    private static readonly HashSet<string> Kinds = ["startResearch", "pauseResearch", "resumeResearch", "redirectResearch"];

    public async Task<ConversationChatResult?> TryCommandAsync(string conversationId, MessageRequest request, CancellationToken ct)
    {
        var content = ContextPolicy.Message(request.Content);
        var documents = ContextPolicy.ValidateAttachments(request.Attachments);
        if (!string.IsNullOrWhiteSpace(request.RequestId)) InputRules.Text(request.RequestId, "Request ID", 160);
        var command = ParseCommand(content);
        if (command is null) return null;
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var conversation = await conversations.RequireAsync(conversationId, ct);
            // Auxiliary discussions explain research. A model can offer an explicit
            // action there, but merely quoting a research request never starts work.
            if (await AuxiliaryAsync(conversation, ct)) return null;
            if (documents.Count > 0) return null;
            var requestId = string.IsNullOrWhiteSpace(request.RequestId) ? null : InputRules.Text(request.RequestId, "Request ID", 160);
            var prior = requestId is null ? null : await db.Messages.FirstOrDefaultAsync(m => m.ConversationId == conversationId
                && m.Role == "user" && m.ClientRequestId == requestId, ct);
            var execution = requestId is null ? null : await db.Set<ConversationExecution>().AsNoTracking()
                .FirstOrDefaultAsync(e => e.ConversationId == conversationId && e.RequestId == requestId, ct);
            // Retry keys also belong to the conversation, although they do not create
            // another user message. Reject them before a research action is committed.
            if (execution is not null && (prior is null || execution.UserMessageId != prior.Id || execution.Kind != "message"))
                throw AtlasProblem.Conflict("This request ID already belongs to another response attempt.");
            if (prior is not null)
            {
                var previousProfile = execution?.ContextProfile ?? prior.ContextReport?.Profile;
                if (prior.Content != content || prior.IncludeRelated != request.IncludeRelated
                    || await db.Set<ChatAttachment>().AnyAsync(a => a.MessageId == prior.Id, ct)
                    || execution is not null && execution.Unified != request.Unified
                    || request.ContextProfile is not null && previousProfile is not null
                        && ContextPolicy.ProfileId(previousProfile) != ContextPolicy.ProfileId(request.ContextProfile))
                    throw AtlasProblem.Conflict("This message request ID already belongs to different content, documents, conversation mode, or context profile.");
                var previous = await db.Messages.FirstOrDefaultAsync(m => m.ConversationId == conversationId && m.ReplyToMessageId == prior.Id && m.Role == "assistant", ct);
                if (previous is null) throw AtlasProblem.Conflict("This request is already pending or failed. Send a new request to retry deliberately.");
                return new(prior, previous);
            }
            var user = new ChatMessage { ConversationId = conversationId, NodeId = conversation.ScopeNodeIds[0],
                ScopeNodeIds = conversation.ScopeNodeIds, Content = content, ClientRequestId = requestId, IncludeRelated = request.IncludeRelated };
            var action = await MakeActionAsync(conversation, command.Value.Kind, command.Value.Objective, ct);
            var assistant = new ChatMessage { ConversationId = conversationId, NodeId = user.NodeId, ScopeNodeIds = user.ScopeNodeIds,
                Role = "assistant", ReplyToMessageId = user.Id, Content = "", ResearchAction = action };
            db.Messages.AddRange(user, assistant);
            // A new objective in an already active chat is a consequential redirect.
            // Keep the existing investigation running until the user chooses that action.
            var needsReview = command.Value.Kind == "startResearch" && action.Kind == "redirectResearch"
                || conversation.ScopeNodeIds.Length > 1 && action.Kind == "startResearch";
            if (needsReview)
                assistant.Content = "This chat already has research to keep track of, or more than one selected area. Review this action before changing its direction. Your existing research is preserved.";
            else
            {
                var result = await ApplyUnderGateAsync(conversation, assistant, action, ct);
                assistant.ResearchAction = action with { Status = "applied", ResultCampaignId = result.Id };
                assistant.Content = ActionReceipt(action.Kind);
            }
            conversation.UpdatedAt = DateTime.UtcNow;
            if (conversation.Title == "New chat") conversation.Title = WorkflowService.Bound(content.Split('\n').First(line => !string.IsNullOrWhiteSpace(line)).Trim(), 160);
            await db.SaveChangesAsync(ct);
            return new(user, assistant);
        }
        finally { runtime.Writes.Release(); }
    }

    // Invoked while saving a normal answer, under the write gate. Model output only
    // becomes a pending card. The objective is the original user message, not a
    // compressed or source-injected instruction generated by the model.
    public async Task<MessageResearchAction?> SuggestAsync(Conversation conversation, ChatMessage user,
        SuggestedResearchAction? suggestion, string? expectedActionContext, CancellationToken ct)
    {
        if (suggestion is null || !Kinds.Contains(suggestion.Kind)) return null;
        if (expectedActionContext is null || expectedActionContext != await ActionContextAsync(conversation, ct)) return null;
        if (await db.Set<ChatAttachment>().AnyAsync(a => a.MessageId == user.Id, ct)) return null;
        try { return await MakeActionAsync(conversation, suggestion.Kind, user.Content, ct); }
        catch (AtlasProblem problem) when (problem.Status is 400 or 404 or 409) { return null; }
    }

    public async Task<string?> ActionContextAsync(Conversation conversation, CancellationToken ct)
    {
        try
        {
            var current = await CurrentAsync(conversation, ct);
            return string.Join(',', conversation.ScopeNodeIds) + ":" + (current is null ? "none" : $"{current.Id}:{current.Version}:{current.ScopeNodeId}");
        }
        catch (AtlasProblem problem) when (problem.Status == 409) { return null; }
    }

    public async Task<ChatActionResult> ExecuteAsync(string conversationId, string messageId, ChatActionRequest request, CancellationToken ct)
    {
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var conversation = await conversations.RequireAsync(conversationId, ct);
            var message = await db.Messages.SingleOrDefaultAsync(m => m.Id == messageId && m.ConversationId == conversationId && m.Role == "assistant", ct)
                ?? throw AtlasProblem.NotFound("Research action in this chat");
            var action = message.ResearchAction ?? throw AtlasProblem.Invalid("This message has no research action.");
            if (action.Status == "applied")
            {
                var saved = action.ResultCampaignId is null ? null : await db.Set<ResearchCampaign>().SingleOrDefaultAsync(c => c.Id == action.ResultCampaignId && c.WorkspaceId == conversation.WorkspaceId, ct);
                return new(message, saved is null ? null : await campaigns.DetailUnderGateAsync(saved, ct), true);
            }
            if (action.Status != "pending") throw AtlasProblem.Conflict("This action was dismissed or restored as a historical record.");
            if (request.Dismiss)
            {
                message.ResearchAction = action with { Status = "dismissed" };
                await db.SaveChangesAsync(ct); return new(message, null, false);
            }
            var result = await ApplyUnderGateAsync(conversation, message, action, ct);
            message.ResearchAction = action with { Status = "applied", ResultCampaignId = result.Id };
            conversation.UpdatedAt = DateTime.UtcNow;
            db.Messages.Add(new ChatMessage { ConversationId = conversationId, NodeId = action.ScopeNodeId, ScopeNodeIds = conversation.ScopeNodeIds,
                Role = "assistant", ReplyToMessageId = message.Id, Content = ActionReceipt(action.Kind) });
            await db.SaveChangesAsync(ct);
            return new(message, await campaigns.DetailUnderGateAsync(result, ct), false);
        }
        finally { runtime.Writes.Release(); }
    }

    private async Task<MessageResearchAction> MakeActionAsync(Conversation conversation, string kind, string? objective, CancellationToken ct)
    {
        var research = await CurrentAsync(conversation, ct);
        if (kind == "startResearch" && research is not null && Ongoing(research))
            kind = "redirectResearch";
        if (kind == "startResearch") return new(kind, conversation.ScopeNodeIds[0], ContextPolicy.Message(objective));
        if (research is null) throw AtlasProblem.Invalid("There is no research to control in this chat. Describe what you want to investigate first.");
        if (kind == "redirectResearch") objective = ContextPolicy.Message(objective);
        else objective = null;
        return new(kind, research.ScopeNodeId, objective, research.Id, research.Version);
    }

    private async Task<ResearchCampaign> ApplyUnderGateAsync(Conversation conversation, ChatMessage message,
        MessageResearchAction action, CancellationToken ct)
    {
        var workspace = await workspaces.RequireAsync(ct);
        if (workspace.Id != conversation.WorkspaceId || conversation.ArchivedAt is not null)
            throw AtlasProblem.Conflict("Open this chat in its active workspace before starting research.");
        var nodes = await db.Nodes.AsNoTracking().Where(n => n.WorkspaceId == workspace.Id && n.ArchivedAt == null).ToListAsync(ct);
        var allowed = conversation.ScopeNodeIds.SelectMany(id => ContextBuilder.Descendants(nodes, id)).Select(n => n.Id).ToHashSet();
        var live = ContextBuilder.Descendants(nodes, workspace.RootNodeId).Select(n => n.Id).ToHashSet();
        if (!allowed.Contains(action.ScopeNodeId) || !live.Contains(action.ScopeNodeId))
            throw AtlasProblem.Conflict("This action no longer belongs to the chat's current research scope. Ask again in the intended scope.");
        if (action.Kind == "startResearch")
        {
            var active = await CurrentAsync(conversation, ct);
            if (active is not null && Ongoing(active))
                throw AtlasProblem.Conflict("Research has already started in this chat. Discuss or redirect it before beginning another objective.");
            conversation.ContextProfile = contextPolicy.DefaultProfileId();
            return await campaigns.StageCreateUnderGateAsync(new(conversation.Id, action.ScopeNodeId, ContextPolicy.Message(action.Objective),
                Budget: null, "chat-action:" + message.Id), ct,
                fromChat: true, addObjectiveMessage: false);
        }
        if (action.CampaignId is null || action.ExpectedVersion is null) throw AtlasProblem.Invalid("This action is missing its original research reference.");
        var research = await CurrentAsync(conversation, ct);
        if (research is null || research.Id != action.CampaignId) throw AtlasProblem.Conflict("This chat now follows different research. Ask again before changing it.");
        var control = action.Kind switch { "pauseResearch" => "pause", "resumeResearch" => "resume", "redirectResearch" => "redirect", _ => throw AtlasProblem.Invalid("Unknown research action.") };
        return await campaigns.StageControlUnderGateAsync(research.Id,
            new(control, action.ExpectedVersion.Value, action.Objective, contextPolicy.DefaultProfileId(), UseGlobalSettings: true), ct);
    }

    private async Task<ResearchCampaign?> CurrentAsync(Conversation conversation, CancellationToken ct)
    {
        var linked = db.Set<CampaignConversationLink>().Where(l => l.ConversationId == conversation.Id).Select(l => l.CampaignId);
        var all = await db.Set<ResearchCampaign>().AsNoTracking()
            .Where(c => c.WorkspaceId == conversation.WorkspaceId && (c.ConversationId == conversation.Id || linked.Contains(c.Id)))
            .OrderByDescending(c => c.CreatedAt).ToListAsync(ct);
        var current = all.Where(c => c.Status is "queued" or "running" or "awaitingApproval").ToArray();
        if (current.Length == 0) current = all.Where(Ongoing).ToArray();
        if (current.Length > 1)
            throw AtlasProblem.Conflict("This chat follows several investigations. Use the controls on the relevant research card to choose which one to change.");
        return current.FirstOrDefault() ?? all.FirstOrDefault();
    }

    private static bool Ongoing(ResearchCampaign research) => research.Status is "queued" or "running" or "awaitingApproval"
        or "paused" or "failed" or "budgetExhausted" or "needsExperiment" or "noProgress";

    private Task<bool> AuxiliaryAsync(Conversation conversation, CancellationToken ct) => conversation.ParentConversationId is not null || conversation.ProposalId is not null
        ? Task.FromResult(true) : db.Set<CampaignScope>().AnyAsync(s => s.DiscussionConversationId == conversation.Id, ct);

    private static string ActionReceipt(string kind) => kind switch
    {
        "startResearch" => "I’m starting with the research already saved here. I’ll keep progress and findings in this chat, investigate within the areas you approve, and ask before exploring a substantially new direction.",
        "pauseResearch" => "Research is paused. Completed findings are saved, and you can keep discussing them here.",
        "resumeResearch" => "Research is continuing from the saved work using your global settings. Existing findings and approved areas are retained.",
        _ => "I’ve updated the research direction. Existing evidence is retained, and I’ll ask you to approve any areas needed for the revised request."
    };

    internal static (string Kind, string? Objective)? ParseCommand(string original)
    {
        var text = original.TrimStart();
        foreach (var (prefix, kind) in new[] { ("/research ", "startResearch"), ("/redirect ", "redirectResearch") })
            if (text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(text[prefix.Length..])) return (kind, text[prefix.Length..]);
        if (Regex.IsMatch(text, @"^(?:/(?:pause|stop)|(?:please\s+)?(?:pause|stop)\s+(?:the\s+)?research)[.!\s]*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return ("pauseResearch", null);
        if (Regex.IsMatch(text, @"^(?:/resume|(?:please\s+)?(?:resume|continue)\s+(?:the\s+)?research)[.!\s]*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return ("resumeResearch", null);
        if (Regex.IsMatch(text, @"^(?:(?:please\s+)?(?:research|investigate)\s+(?:how|why|whether|what|which|the|a|an|alternatives|options|ways|approaches|our)\b|(?:can|could|would|will)\s+you\s+(?:please\s+)?(?:research|investigate)\s+|(?:please\s+)?(?:start|begin)\s+(?:research|investigating)\s+(?:on|into|about)\s+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            return ("startResearch", original);
        return null;
    }
}
