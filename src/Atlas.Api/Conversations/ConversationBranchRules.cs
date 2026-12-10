using Atlas.Api.Data;
using Atlas.Api.Research;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Api.Conversations;

public static class ConversationBranchRules
{
    public const int MaxDepth = 16;

    // Call under the write gate. Parentage is immutable through the public API;
    // changing topic scope never silently moves a chat into another conversation.
    public static async Task AttachAsync(AtlasDb db, Conversation child, string parentId, string? originMessageId, CancellationToken ct)
    {
        var parent = await db.Conversations.AsNoTracking().SingleOrDefaultAsync(c => c.Id == parentId && c.WorkspaceId == child.WorkspaceId, ct)
            ?? throw AtlasProblem.NotFound("Parent conversation");
        if (parent.ArchivedAt is not null) throw AtlasProblem.Conflict("Restore the parent conversation before opening or changing a branch.");
        var seen = new HashSet<string> { child.Id }; var current = parent; var depth = 0;
        while (true)
        {
            if (!seen.Add(current.Id) || ++depth > MaxDepth) throw AtlasProblem.Invalid("Conversation branches must form an acyclic tree no more than 16 levels deep.");
            if (current.ParentConversationId is null) break;
            current = await db.Conversations.AsNoTracking().SingleOrDefaultAsync(c => c.Id == current.ParentConversationId && c.WorkspaceId == child.WorkspaceId, ct)
                ?? throw AtlasProblem.NotFound("Conversation ancestor");
        }
        var parentScope = await ScopeAsync(db, parent, ct); var childScope = await ScopeAsync(db, child, ct);
        if (!childScope.IsSubsetOf(parentScope)) throw AtlasProblem.Invalid("A branch can use its parent's knowledge scope or a narrower part of it. Start an independent chat to discuss another scope.");
        if (originMessageId is not null && !await db.Messages.AnyAsync(m => m.Id == originMessageId && m.ConversationId == parent.Id, ct))
            throw AtlasProblem.Invalid("The branch's originating message must belong to its parent conversation.");
        child.ParentConversationId = parent.Id; child.OriginMessageId = originMessageId;
    }

    public static async Task<HashSet<string>> ScopeAsync(AtlasDb db, Conversation conversation, CancellationToken ct)
    {
        var rootId = await db.Workspaces.Where(w => w.Id == conversation.WorkspaceId && w.ArchivedAt == null).Select(w => w.RootNodeId).SingleOrDefaultAsync(ct)
            ?? throw AtlasProblem.NotFound("Active workspace");
        var nodes = await db.Nodes.AsNoTracking().Where(n => n.WorkspaceId == conversation.WorkspaceId && n.ArchivedAt == null).ToListAsync(ct);
        var connected = ContextBuilder.Descendants(nodes, rootId).ToList();
        if (conversation.ScopeNodeIds.Length == 0 || conversation.ScopeNodeIds.Any(id => connected.All(n => n.Id != id)))
            throw AtlasProblem.Conflict("A selected knowledge scope was archived or moved outside the active research tree.");
        return conversation.ScopeNodeIds.SelectMany(id => ContextBuilder.Descendants(connected, id)).Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
    }
}
