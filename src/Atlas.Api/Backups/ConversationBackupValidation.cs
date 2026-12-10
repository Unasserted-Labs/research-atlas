using Atlas.Api.Data;
using Atlas.Api.Research;
using Atlas.Api.Conversations;

namespace Atlas.Api.Backups;

internal static class ConversationBackupValidation
{
    public static void UpgradeLegacy(BackupSnapshot data)
    {
        if (data.FormatVersion >= 4) return;
        // Old exporters know node conversations, so reconstruct that exact grouping.
        // This does not infer an objective or schedule research from historical text.
        var nodes = data.Nodes.ToDictionary(n => n.Id);
        var byNode = data.Conversations.Where(c => c.LegacyNodeId is not null).ToDictionary(c => c.LegacyNodeId!);
        var ids = data.Messages.Select(m => m.NodeId).Concat(data.Goals.Select(g => g.OriginConversationNodeId))
            .Concat(data.Activities.Select(a => a.ConversationNodeId)).Distinct();
        foreach (var id in ids)
        {
            if (!nodes.TryGetValue(id, out var node)) throw AtlasProblem.Invalid("A historical conversation refers to a missing topic.");
            if (!byNode.ContainsKey(id))
            {
                var conversation = new Conversation
                {
                    WorkspaceId = data.Workspace.Id, Title = node.Title, Mode = "research", ScopeNodeIds = [id],
                    LegacyNodeId = id, CreatedAt = node.CreatedAt, UpdatedAt = node.UpdatedAt
                };
                byNode.Add(id, conversation); data.Conversations.Add(conversation);
            }
        }
        foreach (var message in data.Messages) { message.ConversationId = byNode[message.NodeId].Id; message.ProposalIds ??= []; }
        foreach (var goal in data.Goals) goal.OriginConversationId = byNode[goal.OriginConversationNodeId].Id;
        foreach (var activity in data.Activities) activity.ConversationId = byNode[activity.ConversationNodeId].Id;
        var goals = data.Goals.ToDictionary(g => g.Id);
        foreach (var proposal in data.Proposals)
            if (proposal.GoalId is not null && goals.TryGetValue(proposal.GoalId, out var goal)) proposal.OriginConversationId = goal.OriginConversationId;
        foreach (var job in data.Jobs)
            if (job.GoalId is not null && goals.TryGetValue(job.GoalId, out var goal)) job.OriginConversationId = goal.OriginConversationId;
        foreach (var activity in data.Activities)
            if (activity.GoalId is not null && goals.TryGetValue(activity.GoalId, out var goal)) activity.OriginConversationId = goal.OriginConversationId;
        if (data.Conversations.Count > 0) data.Warnings.Add("Historical node chats are preserved as independent scoped conversations. No research campaign is started.");
    }

    public static void Validate(BackupSnapshot data)
    {
        var nodes = data.Nodes.ToDictionary(n => n.Id);
        var proposals = data.Proposals.ToDictionary(p => p.Id);
        var conversations = data.Conversations.ToDictionary(c => c.Id);
        var messages = data.Messages.ToDictionary(m => m.Id);
        if (conversations.Count > 10000) throw AtlasProblem.Invalid("The backup exceeds the 10,000-conversation limit.");
        foreach (var conversation in data.Conversations)
        {
            if (conversation.WorkspaceId != data.Workspace.Id) throw AtlasProblem.Invalid("A conversation belongs to another workspace.");
            InputRules.Text(conversation.Title, "Conversation title", 200);
            if (conversation.Mode is not ("ask" or "research")) throw AtlasProblem.Invalid("A conversation mode is unsupported.");
            if (conversation.ScopeNodeIds is null || conversation.ScopeNodeIds.Length is < 1 or > 8
                || conversation.ScopeNodeIds.Any(id => !nodes.ContainsKey(id)) || conversation.ScopeNodeIds.Distinct().Count() != conversation.ScopeNodeIds.Length)
                throw AtlasProblem.Invalid("A conversation has missing or invalid knowledge scopes.");
            if (conversation.LegacyNodeId is not null && (!nodes.ContainsKey(conversation.LegacyNodeId)
                || !conversation.ScopeNodeIds.SequenceEqual([conversation.LegacyNodeId])))
                throw AtlasProblem.Invalid("A preserved node conversation must retain its original scope.");
            if (conversation.ProposalId is not null && (!proposals.ContainsKey(conversation.ProposalId) || conversation.Mode != "ask"))
                throw AtlasProblem.Invalid("A proposal discussion must reference a saved proposal and stay in Ask mode.");
            if (conversation.ParentConversationId is not null && (!conversations.TryGetValue(conversation.ParentConversationId, out var parent)
                || parent.WorkspaceId != conversation.WorkspaceId || parent.Id == conversation.Id))
                throw AtlasProblem.Invalid("A conversation branch must reference another saved chat in the same workspace.");
            if (conversation.OriginMessageId is not null && (conversation.ParentConversationId is null
                || !messages.TryGetValue(conversation.OriginMessageId, out var original) || original.ConversationId != conversation.ParentConversationId))
                throw AtlasProblem.Invalid("A conversation branch's original message must belong to its parent chat.");
            var seen = new HashSet<string>(); var current = conversation; var depth = 0;
            while (true)
            {
                if (!seen.Add(current.Id) || depth++ > ConversationBranchRules.MaxDepth)
                    throw AtlasProblem.Invalid("Conversation branches must form an acyclic tree no more than 16 levels deep.");
                if (current.ParentConversationId is null) break;
                if (!conversations.TryGetValue(current.ParentConversationId, out current!)) throw AtlasProblem.Invalid("A conversation ancestor is missing.");
            }
        }
        if (data.Conversations.Where(c => c.LegacyNodeId is not null).GroupBy(c => c.LegacyNodeId).Any(g => g.Count() > 1))
            throw AtlasProblem.Invalid("The backup repeats a legacy topic conversation.");
        foreach (var message in data.Messages)
        {
            if (message.ConversationId is null || !conversations.ContainsKey(message.ConversationId))
                throw AtlasProblem.Invalid("A message references a missing independent conversation.");
            if (message.GoalId is not null && data.Goals.Single(g => g.Id == message.GoalId).OriginConversationId != message.ConversationId)
                throw AtlasProblem.Invalid("A message's research objective belongs to a different conversation.");
            if (message.ProposalIds is null || message.ProposalIds.Length > 200 || message.ProposalIds.Any(id => !proposals.ContainsKey(id))
                || message.ProposalIds.Distinct().Count() != message.ProposalIds.Length)
                throw AtlasProblem.Invalid("A chat references a missing or duplicate proposal.");
            if (message.ReplyToMessageId is not null && messages.TryGetValue(message.ReplyToMessageId, out var parent)
                && parent.ConversationId != message.ConversationId)
                throw AtlasProblem.Invalid("An assistant reply cannot refer to another conversation.");
        }
        if (data.ConversationShares.Count > 50000) throw AtlasProblem.Invalid("The backup exceeds the supported conversation-share record limit.");
        foreach (var share in data.ConversationShares)
        {
            if (share.WorkspaceId != data.Workspace.Id || !conversations.TryGetValue(share.ChildConversationId, out var child)
                || child.ParentConversationId != share.ParentConversationId || !conversations.ContainsKey(share.ParentConversationId)
                || !messages.TryGetValue(share.SourceMessageId, out var source) || source.ConversationId != child.Id || source.Role != "assistant" || source.ResponseStatus != "completed"
                || !messages.TryGetValue(share.ParentMessageId, out var target) || target.ConversationId != share.ParentConversationId || target.Role != "assistant" || target.ResponseStatus != "completed")
                throw AtlasProblem.Invalid("A shared answer must reference its original branch, parent and saved assistant messages.");
            if (share.RequestId is not null) InputRules.Text(share.RequestId, "Share request ID", 160);
        }
        if (data.ConversationShares.GroupBy(s => (s.ChildConversationId, s.SourceMessageId)).Any(g => g.Count() > 1)
            || data.ConversationShares.Where(s => s.RequestId is not null).GroupBy(s => (s.ChildConversationId, s.RequestId)).Any(g => g.Count() > 1)
            || data.ConversationShares.GroupBy(s => s.ParentMessageId).Any(g => g.Count() > 1))
            throw AtlasProblem.Invalid("The backup repeats an explicit conversation share.");
        foreach (var goal in data.Goals)
        {
            if (goal.OriginConversationId is null || !conversations.ContainsKey(goal.OriginConversationId))
                throw AtlasProblem.Invalid("A research objective references a missing independent conversation.");
            if (goal.OriginMessageId is not null && messages.TryGetValue(goal.OriginMessageId, out var message)
                && message.ConversationId != goal.OriginConversationId)
                throw AtlasProblem.Invalid("A research objective's message belongs to a different conversation.");
        }
        void Origin(string? originId, string? goalId)
        {
            if (originId is not null && !conversations.ContainsKey(originId)) throw AtlasProblem.Invalid("An originating conversation is missing.");
            if (originId is not null && goalId is not null && data.Goals.Single(g => g.Id == goalId).OriginConversationId != originId)
                throw AtlasProblem.Invalid("The originating conversation does not match its research objective.");
        }
        foreach (var proposal in data.Proposals) Origin(proposal.OriginConversationId, proposal.GoalId);
        foreach (var job in data.Jobs) Origin(job.OriginConversationId, job.GoalId);
        foreach (var activity in data.Activities)
        {
            if (activity.ConversationId is null || !conversations.ContainsKey(activity.ConversationId))
                throw AtlasProblem.Invalid("An activity delivery references a missing independent conversation.");
            Origin(activity.OriginConversationId, activity.GoalId);
        }
    }
}
