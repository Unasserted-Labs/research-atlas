using Atlas.Api.Data;
using Atlas.Api.Conversations;
using Atlas.Api.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Api.Research;

/// <summary>Stages causal records in the caller's transaction. Call staging methods under Writes,
/// then save them with the state change. Activity is a receipt, never research evidence.</summary>
public sealed class WorkflowService(AtlasDb db, WorkspaceScope selection, WorkRuntime runtime)
{
    public async Task<ResearchGoal> StageRequestedAsync(ResearchNode scopeNode, string objective, string kind,
        CancellationToken ct, string? originMessageId = null, string? requestId = null, string? originImportId = null, string? originConversationId = null)
    {
        var text = InputRules.Text(objective, "Research objective", 8000);
        if (originMessageId is not null && !db.Messages.Local.Any(m => m.Id == originMessageId && m.NodeId == scopeNode.Id && m.Role == "user")
            && !await db.Messages.AnyAsync(m => m.Id == originMessageId && m.NodeId == scopeNode.Id && m.Role == "user", ct))
            throw AtlasProblem.Invalid("The originating message must belong to the originating conversation.");
        if (originImportId is not null && !await db.Imports.AnyAsync(i => i.Id == originImportId && i.TargetNodeId == scopeNode.Id, ct))
            throw AtlasProblem.Invalid("The originating import must belong to this scope.");
        if (originConversationId is null && originMessageId is not null)
            originConversationId = db.Messages.Local.FirstOrDefault(m => m.Id == originMessageId)?.ConversationId
                ?? await db.Messages.Where(m => m.Id == originMessageId).Select(m => m.ConversationId).FirstOrDefaultAsync(ct);
        originConversationId ??= (await ConversationStore.LegacyAsync(db, scopeNode, ct)).Id;
        var originConversation = db.Conversations.Local.FirstOrDefault(c => c.Id == originConversationId)
            ?? await db.Conversations.FirstOrDefaultAsync(c => c.Id == originConversationId, ct);
        if (originConversation is null || originConversation.WorkspaceId != scopeNode.WorkspaceId)
            throw AtlasProblem.Invalid("The originating conversation must belong to this workspace.");
        if (originMessageId is not null)
        {
            var message = db.Messages.Local.FirstOrDefault(m => m.Id == originMessageId)
                ?? await db.Messages.FirstAsync(m => m.Id == originMessageId, ct);
            if (message.ConversationId is not null && message.ConversationId != originConversationId)
                throw AtlasProblem.Invalid("The originating message belongs to a different conversation.");
        }
        var goal = new ResearchGoal
        {
            OriginConversationId = originConversationId,
            WorkspaceId = scopeNode.WorkspaceId, OriginConversationNodeId = scopeNode.Id,
            OriginMessageId = originMessageId, OriginRequestId = requestId, OriginImportId = originImportId,
            Kind = kind, Objective = text
        };
        db.ResearchGoals.Add(goal);
        await StageAsync(scopeNode.Id, scopeNode.Id, goal.Id, originMessageId, null, null,
            "requested", kind == "assessment" ? $"Assessment requested: {Bound(text, 1800)}"
                : $"Research requested: {Bound(text, 1800)}", $"goal:{goal.Id}:requested", [], [], [], [], ct);
        return goal;
    }

    public async Task StageProposalsAsync(ResearchNode parent, ResearchGoal goal, IReadOnlyList<Proposal> proposals, CancellationToken ct)
    {
        if (proposals.Count == 0) return;
        await LinkProposalsAsync(goal.WorkspaceId, [goal.Id], proposals.Select(p => p.Id).ToArray(), ct);
        var added = proposals.Count(p => db.Entry(p).State == EntityState.Added);
        var summary = $"{added} new research proposal{(added == 1 ? "" : "s")} ready for review";
        if (proposals.Count > added) summary += $"; {proposals.Count - added} existing proposal(s) also address this request";
        summary += ". Approval is required before any research starts.";
        await StageAsync(parent.Id, goal.OriginConversationNodeId, goal.Id, goal.OriginMessageId, null, null,
            "proposed", summary, $"goal:{goal.Id}:proposed:{Guid.NewGuid()}", [], [], [], proposals.Select(p => p.Id).ToArray(), ct);
    }

    public async Task StageDecisionAsync(Proposal proposal, string kind, CancellationToken ct)
    {
        var linked = await LinkedGoalsAsync(proposal.GoalId, proposal.Id, ct);
        await StageAsync(proposal.ParentNodeId, proposal.OriginConversationNodeId, proposal.GoalId,
            proposal.OriginMessageId, proposal.Id, null, kind,
            $"{proposal.Title}: {kind switch { "approved" => "approved for research", "pending" => "returned to review", "deferred" => "saved for later", _ => "declined" }}.",
            $"proposal:{proposal.Id}:{kind}:{Guid.NewGuid()}", [], [], proposal.NodeId is null ? [] : [proposal.NodeId], [proposal.Id], ct,
            linked);
    }

    public async Task StageJobAsync(ResearchJob job, string kind, string summary, CancellationToken ct)
    {
        var linked = await LinkedGoalsAsync(job.GoalId, job.ProposalId, ct);
        if (linked.Count > 0)
        {
            var proposalIds = kind == "completed" ? job.ProposalIds.Concat(job.ReusedProposalIds).ToList() : [];
            if (job.ProposalId is not null) proposalIds.Add(job.ProposalId);
            await LinkProposalsAsync(linked[0].WorkspaceId, linked.Select(g => g.Id).ToArray(), proposalIds.Distinct().ToArray(), ct);
        }
        await StageAsync(job.NodeId, job.OriginConversationNodeId, job.GoalId, job.OriginMessageId,
            job.ProposalId, job.Id, kind, summary, $"job:{job.Id}:{kind}",
            kind == "completed" ? job.NewFindingIds : [], kind == "completed" ? job.NewSourceIds : [],
            job.NewNodeIds, kind == "completed" ? job.ProposalIds.Concat(job.ReusedProposalIds).Distinct().ToArray() : [], ct,
            linked);
    }

    private async Task<List<ResearchGoal>> LinkedGoalsAsync(string? canonicalGoalId, string? proposalId, CancellationToken ct)
    {
        var ids = proposalId is null ? [] : await db.GoalProposalLinks.Where(l => l.ProposalId == proposalId).Select(l => l.GoalId).ToListAsync(ct);
        if (proposalId is not null) ids.AddRange(db.GoalProposalLinks.Local.Where(l => l.ProposalId == proposalId).Select(l => l.GoalId));
        if (canonicalGoalId is not null) ids.Add(canonicalGoalId);
        var saved = await db.ResearchGoals.Where(g => ids.Contains(g.Id)).ToListAsync(ct);
        return saved.Concat(db.ResearchGoals.Local.Where(g => ids.Contains(g.Id))).DistinctBy(g => g.Id).ToList();
    }

    private async Task LinkProposalsAsync(string workspaceId, IReadOnlyList<string> goals, IReadOnlyList<string> proposals, CancellationToken ct)
    {
        if (goals.Count == 0 || proposals.Count == 0) return;
        var saved = await db.GoalProposalLinks.Where(l => l.WorkspaceId == workspaceId && goals.Contains(l.GoalId) && proposals.Contains(l.ProposalId)).ToListAsync(ct);
        var known = saved.Concat(db.GoalProposalLinks.Local).Select(l => (l.GoalId, l.ProposalId)).ToHashSet();
        foreach (var goal in goals)
            foreach (var proposal in proposals)
                if (known.Add((goal, proposal))) db.GoalProposalLinks.Add(new() { WorkspaceId = workspaceId, GoalId = goal, ProposalId = proposal });
    }

    private async Task StageAsync(string researchNodeId, string? originNodeId, string? goalId, string? messageId,
        string? proposalId, string? jobId, string kind, string summary, string group,
        string[] findingIds, string[] sourceIds, string[] nodeIds, string[] proposalIds, CancellationToken ct, IReadOnlyList<ResearchGoal>? additionalGoals = null)
    {
        var research = db.Nodes.Local.FirstOrDefault(n => n.Id == researchNodeId)
            ?? await db.Nodes.FirstOrDefaultAsync(n => n.Id == researchNodeId, ct) ?? throw AtlasProblem.NotFound("Research topic");
        var nodes = await db.Nodes.Where(n => n.WorkspaceId == research.WorkspaceId).ToListAsync(ct);
        var all = nodes.Concat(db.Nodes.Local.Where(n => n.WorkspaceId == research.WorkspaceId)).DistinctBy(n => n.Id).ToDictionary(n => n.Id);
        if (originNodeId is not null && !all.ContainsKey(originNodeId)) throw AtlasProblem.Invalid("Research activity cannot cross workspace boundaries.");
        var recipients = new HashSet<string> { originNodeId ?? researchNodeId };
        foreach (var linkedGoal in additionalGoals ?? [])
        {
            if (!all.ContainsKey(linkedGoal.OriginConversationNodeId)) throw AtlasProblem.Invalid("A linked research objective belongs to another workspace.");
            recipients.Add(linkedGoal.OriginConversationNodeId);
        }
        var visited = new HashSet<string>();
        for (var cursor = research.Id; cursor is not null && visited.Add(cursor) && all.TryGetValue(cursor, out var current); cursor = current.ParentId)
            recipients.Add(cursor);
        var destinations = new Dictionary<string, string>();
        foreach (var recipient in recipients)
            destinations[(await ConversationStore.LegacyAsync(db, all[recipient], ct)).Id] = recipient;
        var goals = (additionalGoals ?? []).ToList();
        if (goalId is not null)
        {
            var canonical = db.ResearchGoals.Local.FirstOrDefault(g => g.Id == goalId)
                ?? await db.ResearchGoals.FirstOrDefaultAsync(g => g.Id == goalId, ct);
            if (canonical is not null) goals.Add(canonical);
        }
        foreach (var goal in goals.DistinctBy(g => g.Id))
        {
            if (goal.OriginConversationId is null) continue;
            var conversation = db.Conversations.Local.FirstOrDefault(c => c.Id == goal.OriginConversationId)
                ?? await db.Conversations.FirstOrDefaultAsync(c => c.Id == goal.OriginConversationId, ct);
            if (conversation is null || conversation.WorkspaceId != research.WorkspaceId)
                throw AtlasProblem.Invalid("A research activity destination belongs to another workspace.");
            destinations[conversation.Id] = goal.OriginConversationNodeId;
        }
        var keys = destinations.Keys.Select(r => $"{group}:conversation:{r}").ToArray();
        var existing = (await db.ResearchActivities.Where(a => keys.Contains(a.EventKey)).Select(a => a.EventKey).ToListAsync(ct))
            .Concat(db.ResearchActivities.Local.Select(a => a.EventKey)).ToHashSet();
        foreach (var (conversationId, recipient) in destinations)
        {
            var key = $"{group}:conversation:{conversationId}";
            if (existing.Contains(key)) continue;
            db.ResearchActivities.Add(new()
            {
                OriginConversationId = goals.FirstOrDefault(g => g.Id == goalId)?.OriginConversationId,
                ConversationId = conversationId, EventGroupId = group, EventKey = key, WorkspaceId = research.WorkspaceId, ConversationNodeId = recipient,
                OriginConversationNodeId = originNodeId, OriginMessageId = messageId, GoalId = goalId,
                ProposalId = proposalId, JobId = jobId, ResearchNodeId = researchNodeId,
                Kind = kind, Summary = Bound(summary, 16000), FindingIds = findingIds, SourceIds = sourceIds,
                NodeIds = nodeIds, ProposalIds = proposalIds
            });
        }
    }

    public async Task<IReadOnlyList<ResearchActivity>> ActivityAsync(string nodeId, CancellationToken ct)
    {
        var node = await selection.RequireNodeAsync(nodeId, ct, true);
        var legacyId = await db.Conversations.Where(c => c.LegacyNodeId == nodeId).Select(c => c.Id).FirstOrDefaultAsync(ct);
        var rows = await db.ResearchActivities.AsNoTracking().Where(a => a.WorkspaceId == node.WorkspaceId && a.ConversationNodeId == nodeId
            && (a.ConversationId == null || a.ConversationId == legacyId))
            .OrderByDescending(a => a.CreatedAt).ThenByDescending(a => a.Id).Take(200).ToListAsync(ct);
        rows.Reverse(); return rows;
    }

    public async Task<object> GoalAsync(string id, CancellationToken ct)
    {
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var workspace = await selection.RequireAsync(ct, true);
            var goal = await db.ResearchGoals.AsNoTracking().SingleOrDefaultAsync(g => g.Id == id && g.WorkspaceId == workspace.Id, ct)
                ?? throw AtlasProblem.NotFound("Research objective");
            var originalActivity = await db.ResearchActivities.AsNoTracking().Where(a => a.GoalId == id && a.WorkspaceId == workspace.Id
                && a.ConversationNodeId == goal.OriginConversationNodeId && (goal.OriginConversationId == null || a.ConversationId == goal.OriginConversationId)).OrderBy(a => a.CreatedAt).ToListAsync(ct);
            var linkedProposalIds = await db.GoalProposalLinks.Where(l => l.WorkspaceId == workspace.Id && l.GoalId == id).Select(l => l.ProposalId).ToListAsync(ct);
            var proposalIds = originalActivity.SelectMany(a => a.ProposalIds).Concat(linkedProposalIds).Distinct().ToArray();
            var scopedNodeIds = db.Nodes.Where(n => n.WorkspaceId == workspace.Id).Select(n => n.Id);
            var linkedJobs = await db.Jobs.AsNoTracking().Where(j => scopedNodeIds.Contains(j.NodeId)
                && (j.GoalId == id || j.ProposalId != null && proposalIds.Contains(j.ProposalId))).OrderBy(j => j.CreatedAt).ToListAsync(ct);
            var jobIds = linkedJobs.Select(j => j.Id).ToArray();
            return new
            {
                Goal = goal,
                Proposals = await db.Proposals.AsNoTracking().Where(p => scopedNodeIds.Contains(p.ParentNodeId) && (p.GoalId == id || proposalIds.Contains(p.Id))).ToListAsync(ct),
                Jobs = linkedJobs,
                Activity = await db.ResearchActivities.AsNoTracking().Where(a => a.WorkspaceId == workspace.Id && a.ConversationNodeId == goal.OriginConversationNodeId && (goal.OriginConversationId == null || a.ConversationId == goal.OriginConversationId)
                    && (a.GoalId == id || a.JobId != null && jobIds.Contains(a.JobId))).OrderBy(a => a.CreatedAt).ToListAsync(ct)
            };
        }
        finally { runtime.Writes.Release(); }
    }

    public static string Bound(string? value, int maximum)
    {
        var text = value?.Trim() ?? "";
        return text.Length <= maximum ? text : text[..maximum];
    }
}
