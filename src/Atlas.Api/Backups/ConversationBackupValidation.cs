using Atlas.Api.Data;
using Atlas.Api.Research;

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
