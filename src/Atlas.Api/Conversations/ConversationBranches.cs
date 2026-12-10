using Atlas.Api.Context;
using Atlas.Api.Data;
using Atlas.Api.Research;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Api.Conversations;

public sealed partial class ConversationApplication
{
    public async Task<Conversation> BranchAsync(string parentId, BranchConversationRequest request, CancellationToken ct)
    {
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var parent = await RequireAsync(parentId, ct);
            if (await db.Conversations.CountAsync(c => c.WorkspaceId == parent.WorkspaceId, ct) >= 10000)
                throw AtlasProblem.Conflict("This workspace has reached its 10,000-conversation storage limit.");
            var roots = await ValidateScopeAsync(request.ScopeNodeIds ?? parent.ScopeNodeIds, ct);
            var branch = new Conversation
            {
                WorkspaceId = parent.WorkspaceId, Mode = "ask", ScopeNodeIds = roots,
                ContextProfile = contextPolicy.RequireProfile(null).Id,
                Title = InputRules.Text(request.Title ?? "Discussion: " + WorkflowService.Bound(parent.Title, 180), "Conversation title", 200)
            };
            await ConversationBranchRules.AttachAsync(db, branch, parent.Id, request.MessageId, ct);
            var scope = await ConversationBranchRules.ScopeAsync(db, branch, ct);
            if (request.MessageId is not null)
            {
                var original = await db.Messages.AsNoTracking().SingleAsync(m => m.Id == request.MessageId && m.ConversationId == parent.Id, ct);
                if (original.ResponseStatus != "completed") throw AtlasProblem.Conflict("Wait for the original answer to finish before branching from it.");
                RequireMessageScope(original, scope);
                await RequireCitationsAsync(branch.WorkspaceId, original.Citations, scope, ct);
                var excerpt = WorkflowService.Bound(original.Content, 6000);
                db.Messages.Add(new ChatMessage
                {
                    NodeId = roots[0], ConversationId = branch.Id, Role = "assistant", ScopeNodeIds = original.ScopeNodeIds.ToArray(),
                    Content = $"Discussion opened from “{parent.Title}”\n\nThe following is a saved {(original.Role == "user" ? "user message" : "assistant answer")}, not new research or independent evidence. " +
                        (excerpt != original.Content ? "Only a bounded excerpt is copied here; the full original remains in the parent chat.\n\n" : "\n\n") + excerpt,
                    Citations = original.Citations.ToArray(), Discovery = original.Discovery, ResponseStatus = "completed"
                });
            }
            if (request.OpeningQuestion is not null)
                db.Messages.Add(new ChatMessage { NodeId = roots[0], ConversationId = branch.Id, Role = "user", ScopeNodeIds = scope.ToArray(),
                    Content = ContextPolicy.Message(request.OpeningQuestion), ResponseStatus = "completed" });
            db.Conversations.Add(branch); await db.SaveChangesAsync(ct); return branch;
        }
        finally { runtime.Writes.Release(); }
    }

    public async Task<SharedConversationMessage> ShareToParentAsync(string childId, ShareConversationMessageRequest request, CancellationToken ct)
    {
        var initial = await RequireAsync(childId, ct);
        if (initial.ParentConversationId is null) throw AtlasProblem.Invalid("This conversation has no parent chat.");
        var parentBeforeGate = await RequireAsync(initial.ParentConversationId, ct);
        var parentGate = runtime.ChatGate(parentBeforeGate.LegacyNodeId ?? "conversation:" + parentBeforeGate.Id);
        await parentGate.WaitAsync(ct);
        try
        {
            await runtime.Writes.WaitAsync(ct);
            try
            {
                var child = await RequireAsync(childId, ct); await db.Entry(child).ReloadAsync(ct);
                var parent = await RequireAsync(child.ParentConversationId!, ct); await db.Entry(parent).ReloadAsync(ct);
                if (child.ArchivedAt is not null || parent.ArchivedAt is not null)
                    throw AtlasProblem.Conflict("Restore both conversations before sharing an answer.");
                var requestId = request.RequestId is null ? null : InputRules.Text(request.RequestId, "Share request ID", 160);
                if (requestId is not null && await db.Set<ConversationShare>().FirstOrDefaultAsync(s => s.ChildConversationId == child.Id && s.RequestId == requestId, ct) is { } keyed
                    && keyed.SourceMessageId != request.MessageId)
                    throw AtlasProblem.Conflict("That share request ID belongs to a different answer.");
                var original = await db.Messages.AsNoTracking().SingleOrDefaultAsync(m => m.Id == request.MessageId && m.ConversationId == child.Id, ct)
                    ?? throw AtlasProblem.NotFound("Answer in this branch");
                if (original.Role != "assistant" || original.ResponseStatus != "completed") throw AtlasProblem.Invalid("Choose a completed assistant answer to send to the parent chat.");
                var parentScope = await ConversationBranchRules.ScopeAsync(db, parent, ct);
                var childScope = await ConversationBranchRules.ScopeAsync(db, child, ct);
                RequireMessageScope(original, parentScope); RequireMessageScope(original, childScope);
                // Sharing is a fresh read of the source answer, not a bypass for stale scope.
                await RequireCitationsAsync(child.WorkspaceId, original.Citations, childScope, ct);
                await RequireCitationsAsync(parent.WorkspaceId, original.Citations, parentScope, ct);
                var prior = await db.Set<ConversationShare>().SingleOrDefaultAsync(s => s.ChildConversationId == child.Id && s.SourceMessageId == original.Id, ct);
                if (prior is not null)
                {
                    var saved = await db.Messages.SingleAsync(m => m.Id == prior.ParentMessageId && m.ConversationId == parent.Id, ct);
                    return new(parent.Id, saved, child.Id, original.Id, true);
                }
                if (await db.Set<ConversationShare>().CountAsync(s => s.WorkspaceId == child.WorkspaceId, ct) >= 50000)
                    throw AtlasProblem.Conflict("This workspace has reached its 50,000 shared-answer storage limit.");
                var content = $"Shared from the discussion “{child.Title}” at your request.\n\nThis is a saved assistant answer, not a new investigation or independently verified finding.\n\n" + original.Content;
                if (content.Length > 128000) throw AtlasProblem.Invalid("This answer is too long to share as one message. Share a shorter conclusion; the full original remains in its branch.");
                var message = new ChatMessage { NodeId = parent.ScopeNodeIds[0], ConversationId = parent.Id, Role = "assistant", Content = content,
                    ScopeNodeIds = original.ScopeNodeIds.ToArray(), Citations = original.Citations.ToArray(), Discovery = original.Discovery, ResponseStatus = "completed" };
                db.Messages.Add(message);
                db.Set<ConversationShare>().Add(new() { WorkspaceId = child.WorkspaceId, ChildConversationId = child.Id, ParentConversationId = parent.Id,
                    SourceMessageId = original.Id, ParentMessageId = message.Id, RequestId = requestId });
                parent.UpdatedAt = DateTime.UtcNow; await db.SaveChangesAsync(ct);
                return new(parent.Id, message, child.Id, original.Id);
            }
            finally { runtime.Writes.Release(); }
        }
        finally { parentGate.Release(); }
    }

    private static void RequireMessageScope(ChatMessage message, HashSet<string> allowed)
    {
        if (message.ScopeNodeIds.Length == 0 || message.ScopeNodeIds.Any(id => !allowed.Contains(id)))
            throw AtlasProblem.Invalid("This answer used a broader or different knowledge scope. Keep its original scope when branching or sharing it.");
    }

    private async Task RequireCitationsAsync(string workspaceId, string[] citations, HashSet<string> scope, CancellationToken ct)
    {
        if (citations.Length == 0) return;
        var root = await db.Workspaces.Where(w => w.Id == workspaceId).Select(w => w.RootNodeId).SingleAsync(ct);
        var nodes = await db.Nodes.AsNoTracking().Where(n => n.WorkspaceId == workspaceId && n.ArchivedAt == null).ToListAsync(ct);
        var active = ContextBuilder.Descendants(nodes, root).Select(n => n.Id).ToArray();
        var links = await db.EvidenceLinks.AsNoTracking().Where(l => l.WorkspaceId == workspaceId && l.ArchivedAt == null && scope.Contains(l.NodeId)).ToListAsync(ct);
        var linkedFindings = links.Where(l => l.FindingId is not null).Select(l => l.FindingId!).ToArray();
        var linkedSources = links.Where(l => l.SourceId is not null).Select(l => l.SourceId!).ToHashSet();
        var findings = await db.Findings.AsNoTracking().Where(f => active.Contains(f.NodeId) && (scope.Contains(f.NodeId) || linkedFindings.Contains(f.Id))).ToListAsync(ct);
        linkedSources.UnionWith(findings.SelectMany(f => f.SourceIds));
        var accessible = await db.Sources.AsNoTracking().Where(s => citations.Contains(s.Id) && active.Contains(s.NodeId)
            && (scope.Contains(s.NodeId) || linkedSources.Contains(s.Id))).Select(s => s.Id).ToListAsync(ct);
        if (citations.Any(id => !accessible.Contains(id))) throw AtlasProblem.Conflict("An answer's cited source is no longer accessible in both chats. Review it in the original conversation before sharing.");
    }
}
