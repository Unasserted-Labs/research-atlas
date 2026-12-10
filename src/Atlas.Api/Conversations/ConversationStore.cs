using Atlas.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Api.Conversations;

public static class ConversationStore
{
    // Call under the application's write gate (or startup transaction). Existing
    // node routes address this one preserved legacy thread, never all node chats.
    public static async Task<Conversation> LegacyAsync(AtlasDb db, ResearchNode node, CancellationToken ct)
    {
        var found = db.Conversations.Local.FirstOrDefault(c => c.LegacyNodeId == node.Id)
            ?? await db.Conversations.SingleOrDefaultAsync(c => c.LegacyNodeId == node.Id, ct);
        if (found is not null) return found;
        var conversation = new Conversation
        {
            WorkspaceId = node.WorkspaceId, Title = node.Title, Mode = "research",
            ScopeNodeIds = [node.Id], LegacyNodeId = node.Id, CreatedAt = node.CreatedAt,
            UpdatedAt = node.UpdatedAt
        };
        db.Conversations.Add(conversation);
        return conversation;
    }

    public static async Task BackfillAsync(AtlasDb db, CancellationToken ct)
    {
        var messages = await db.Messages.Where(m => m.ConversationId == null).ToListAsync(ct);
        var goals = await db.ResearchGoals.Where(g => g.OriginConversationId == null).ToListAsync(ct);
        var activity = await db.ResearchActivities.Where(a => a.ConversationId == null).ToListAsync(ct);
        var ids = messages.Select(m => m.NodeId).Concat(goals.Select(g => g.OriginConversationNodeId))
            .Concat(activity.Select(a => a.ConversationNodeId)).Distinct().ToArray();
        var nodes = await db.Nodes.Where(n => ids.Contains(n.Id)).ToDictionaryAsync(n => n.Id, ct);
        var threads = new Dictionary<string, Conversation>();
        foreach (var id in ids)
        {
            if (!nodes.TryGetValue(id, out var node)) throw new InvalidOperationException("A legacy conversation references a missing topic.");
            threads[id] = await LegacyAsync(db, node, ct);
        }
        foreach (var message in messages) message.ConversationId = threads[message.NodeId].Id;
        foreach (var goal in goals) goal.OriginConversationId = threads[goal.OriginConversationNodeId].Id;
        foreach (var receipt in activity) receipt.ConversationId = threads[receipt.ConversationNodeId].Id;
        var proposals = await db.Proposals.Where(p => p.OriginConversationId == null && p.GoalId != null).ToListAsync(ct);
        var jobs = await db.Jobs.Where(j => j.OriginConversationId == null && j.GoalId != null).ToListAsync(ct);
        var deliveries = await db.ResearchActivities.Where(a => a.OriginConversationId == null && a.GoalId != null).ToListAsync(ct);
        var goalIds = proposals.Select(p => p.GoalId).Concat(jobs.Select(j => j.GoalId)).Concat(deliveries.Select(a => a.GoalId)).Distinct().ToArray();
        var allGoals = await db.ResearchGoals.Where(g => goalIds.Contains(g.Id)).ToDictionaryAsync(g => g.Id, ct);
        foreach (var proposal in proposals)
            if (allGoals.TryGetValue(proposal.GoalId!, out var goal)) proposal.OriginConversationId = goal.OriginConversationId;
        foreach (var job in jobs)
            if (allGoals.TryGetValue(job.GoalId!, out var goal)) job.OriginConversationId = goal.OriginConversationId;
        foreach (var receipt in deliveries)
            if (allGoals.TryGetValue(receipt.GoalId!, out var goal)) receipt.OriginConversationId = goal.OriginConversationId;
        foreach (var thread in threads.Values)
        {
            var stamps = messages.Where(m => m.ConversationId == thread.Id).Select(m => m.CreatedAt).ToArray();
            if (stamps.Length > 0)
            {
                thread.CreatedAt = stamps.Min();
                thread.UpdatedAt = stamps.Max() > thread.UpdatedAt ? stamps.Max() : thread.UpdatedAt;
            }
        }
    }
}
