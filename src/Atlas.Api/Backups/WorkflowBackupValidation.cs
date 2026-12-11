using System.Text.Json;
using Atlas.Api.Data;
using Atlas.Api.Ingestion;
using Atlas.Api.Research;

namespace Atlas.Api.Backups;

/// <summary>Checks every typed workflow reference before restoration tracks a row.
/// Missing provenance on older exports stays unknown; present provenance must be consistent.</summary>
internal static class WorkflowBackupValidation
{
    public static void Validate(BackupSnapshot data)
    {
        var nodes = data.Nodes.ToDictionary(n => n.Id);
        var findings = data.Nodes.SelectMany(n => n.Findings).ToDictionary(f => f.Id);
        var sources = data.Nodes.SelectMany(n => n.Sources).ToDictionary(s => s.Id);
        var proposals = data.Proposals.ToDictionary(p => p.Id);
        var jobs = data.Jobs.ToDictionary(j => j.Id);
        var messages = data.Messages.ToDictionary(m => m.Id);
        var goals = data.Goals.ToDictionary(g => g.Id);
        var imports = data.Imports.ToDictionary(i => i.Id);
        void Reference<T>(string? id, IReadOnlyDictionary<string, T> records, string name)
        {
            if (id is not null && !records.ContainsKey(id)) throw AtlasProblem.Invalid($"Workflow provenance references a missing {name}.");
        }
        void RequiredNode(string? id)
        {
            if (id is null || !nodes.ContainsKey(id)) throw AtlasProblem.Invalid("Workflow provenance references a missing conversation or research topic.");
        }
        void Workspace(string? id)
        {
            if (id != data.Workspace.Id) throw AtlasProblem.Invalid("Workflow records cannot belong to another workspace.");
        }
        void Origin(string? conversationId, string? messageId)
        {
            Reference(conversationId, nodes, "origin conversation"); Reference(messageId, messages, "origin message");
            if (messageId is not null && (conversationId is null || messages[messageId].NodeId != conversationId || messages[messageId].Role != "user"))
                throw AtlasProblem.Invalid("An originating user message must belong to its recorded conversation.");
        }
        void Array<T>(string[]? ids, IReadOnlyDictionary<string, T> records, string name)
        {
            if (ids is null || ids.Length > 2000 || ids.Any(id => id is null || !records.ContainsKey(id)) || ids.Distinct().Count() != ids.Length)
                throw AtlasProblem.Invalid($"Workflow result {name} must contain distinct existing references from this workspace.");
        }
        static void Disjoint(string[] first, string[] second)
        {
            if (first.Intersect(second).Any()) throw AtlasProblem.Invalid("A result cannot be both newly created and reused in the same run.");
        }

        foreach (var goal in data.Goals)
        {
            Workspace(goal.WorkspaceId); RequiredNode(goal.OriginConversationNodeId); Origin(goal.OriginConversationNodeId, goal.OriginMessageId);
            InputRules.Text(goal.Kind, "Research objective kind", 120); Context.ContextPolicy.Message(goal.Objective);
            if (goal.OriginRequestId is not null) InputRules.Text(goal.OriginRequestId, "Origin request ID", 160);
            Reference(goal.OriginImportId, imports, "origin import");
            if (goal.OriginImportId is not null && imports[goal.OriginImportId].TargetNodeId != goal.OriginConversationNodeId)
                throw AtlasProblem.Invalid("An import objective must refer to its original target conversation.");
        }
        foreach (var link in data.GoalLinks)
        {
            Workspace(link.WorkspaceId);
            if (string.IsNullOrEmpty(link.GoalId) || string.IsNullOrEmpty(link.ProposalId)) throw AtlasProblem.Invalid("A goal link is missing its objective or proposal.");
            Reference(link.GoalId, goals, "linked research objective"); Reference(link.ProposalId, proposals, "linked proposal");
        }
        if (data.GoalLinks.GroupBy(l => (l.GoalId, l.ProposalId)).Any(g => g.Count() > 1))
            throw AtlasProblem.Invalid("The backup repeats a goal-to-proposal association.");
        foreach (var proposal in data.Proposals)
        {
            proposal.TopicExplanation = InputRules.Text(proposal.TopicExplanation, "Topic explanation", 2000, false);
            proposal.ParentRelevance = InputRules.Text(proposal.ParentRelevance, "Parent relevance", 2000, false);
            proposal.ExpectedOutcome = InputRules.Text(proposal.ExpectedOutcome, "Expected outcome", 2000, false);
            proposal.EvidenceGap = InputRules.Text(proposal.EvidenceGap, "Evidence gap", 2000, false);
            if (proposal.Priority is < 1 or > 5) throw AtlasProblem.Invalid("Proposal priority must be between 1 and 5.");
            Reference(proposal.GoalId, goals, "research objective"); Origin(proposal.OriginConversationNodeId, proposal.OriginMessageId);
            Reference(proposal.OriginJobId, jobs, "origin run");
            if (proposal.OriginRequestId is not null) InputRules.Text(proposal.OriginRequestId, "Origin request ID", 160);
            if (proposal.GoalId is not null && (proposal.OriginConversationNodeId != goals[proposal.GoalId].OriginConversationNodeId
                || proposal.OriginMessageId != goals[proposal.GoalId].OriginMessageId))
                throw AtlasProblem.Invalid("A proposal's origin does not match its research objective.");
            if (proposal.OriginJobId is not null && jobs[proposal.OriginJobId].GoalId is not null && jobs[proposal.OriginJobId].GoalId != proposal.GoalId)
                throw AtlasProblem.Invalid("A follow-up proposal must refer to the run and objective that produced it.");
        }
        foreach (var job in data.Jobs)
        {
            job.Model ??= ""; job.Summary ??= "";
            if (job.Kind is not ("research" or "assessment")) throw AtlasProblem.Invalid("A run has an unsupported workflow kind.");
            InputRules.Text(job.Summary, "Run summary", 16000, false); InputRules.Text(job.Model, "Run model", 300, false);
            if (job.RequestId is not null) InputRules.Text(job.RequestId, "Run request ID", 160);
            Reference(job.GoalId, goals, "research objective"); Origin(job.OriginConversationNodeId, job.OriginMessageId);
            Reference(job.ProposalId, proposals, "approved proposal");
            if (job.GoalId is not null && (job.OriginConversationNodeId != goals[job.GoalId].OriginConversationNodeId
                || job.OriginMessageId != goals[job.GoalId].OriginMessageId))
                throw AtlasProblem.Invalid("A run's origin does not match its research objective.");
            if (job.ProposalId is not null && (proposals[job.ProposalId].NodeId != job.NodeId || proposals[job.ProposalId].Status != "approved"
                || proposals[job.ProposalId].GoalId != job.GoalId))
                throw AtlasProblem.Invalid("A run must refer to the approved proposal that created its topic and objective.");
            Array(job.NewFindingIds, findings, "findings"); Array(job.ReusedFindingIds, findings, "reused findings");
            Array(job.NewSourceIds, sources, "sources"); Array(job.ReusedSourceIds, sources, "reused sources");
            Array(job.NewNodeIds, nodes, "topics"); Array(job.ReusedNodeIds, nodes, "reused topics");
            Array(job.ProposalIds, proposals, "proposals"); Array(job.ReusedProposalIds, proposals, "reused proposals");
            Disjoint(job.NewFindingIds, job.ReusedFindingIds); Disjoint(job.NewSourceIds, job.ReusedSourceIds);
            Disjoint(job.NewNodeIds, job.ReusedNodeIds); Disjoint(job.ProposalIds, job.ReusedProposalIds);
            if (job.Kind == "research" && (job.NewFindingIds.Concat(job.ReusedFindingIds).Any(id => findings[id].NodeId != job.NodeId)
                || job.NewSourceIds.Concat(job.ReusedSourceIds).Any(id => sources[id].NodeId != job.NodeId)
                || job.NewNodeIds.Concat(job.ReusedNodeIds).Any(id => id != job.NodeId)))
                throw AtlasProblem.Invalid("A run's result references belong to another research topic.");
            if (job.NewFindingIds.Any(id => findings[id].ResearchJobId != job.Id) || job.NewSourceIds.Any(id => sources[id].ResearchJobId != job.Id)
                || job.ProposalIds.Any(id => proposals[id].OriginJobId != job.Id))
                throw AtlasProblem.Invalid("A result labeled new does not identify the run that created it.");
            if (job.Status != "completed" && (job.NewFindingIds.Length + job.NewSourceIds.Length + job.ReusedFindingIds.Length + job.ReusedSourceIds.Length + job.ProposalIds.Length + job.ReusedProposalIds.Length > 0))
                throw AtlasProblem.Invalid("An unfinished or failed run cannot claim committed evidence or follow-up results.");
            if (job.Kind == "assessment" && (job.NewFindingIds.Length + job.NewSourceIds.Length + job.NewNodeIds.Length > 0))
                throw AtlasProblem.Invalid("A saved-knowledge assessment cannot create evidence or new topics.");
        }
        if (data.Jobs.Where(j => j.RequestId is not null).GroupBy(j => (j.NodeId, j.Kind, j.RequestId)).Any(g => g.Count() > 1))
            throw AtlasProblem.Invalid("The backup repeats an idempotent research request.");
        foreach (var finding in findings.Values)
        {
            Reference(finding.ResearchJobId, jobs, "finding's research run");
            if (finding.ResearchJobId is not null && (jobs[finding.ResearchJobId].NodeId != finding.NodeId
                || jobs[finding.ResearchJobId].Status != "completed" || !jobs[finding.ResearchJobId].NewFindingIds.Contains(finding.Id)))
                throw AtlasProblem.Invalid("A finding's research provenance does not match its completed run.");
        }
        foreach (var source in sources.Values)
        {
            Reference(source.ResearchJobId, jobs, "source's research run");
            if (source.ResearchJobId is not null && (jobs[source.ResearchJobId].NodeId != source.NodeId
                || jobs[source.ResearchJobId].Status != "completed" || !jobs[source.ResearchJobId].NewSourceIds.Contains(source.Id)))
                throw AtlasProblem.Invalid("A source's research provenance does not match its completed run.");
        }
        foreach (var message in data.Messages)
        {
            Reference(message.GoalId, goals, "conversation objective"); Reference(message.ReplyToMessageId, messages, "replied-to message");
            if (message.ResponseStatus is not ("pending" or "completed" or "failed")) throw AtlasProblem.Invalid("A conversation message has an unsupported response status.");
            if (message.ClientRequestId is not null) InputRules.Text(message.ClientRequestId, "Message request ID", 160);
            if (message.ReplyToMessageId is not null && (message.Role != "assistant" || messages[message.ReplyToMessageId].Role != "user"
                || messages[message.ReplyToMessageId].NodeId != message.NodeId))
                throw AtlasProblem.Invalid("An assistant reply must refer to a user message in the same conversation.");
            if (message.GoalId is not null && goals[message.GoalId].OriginConversationNodeId != message.NodeId)
                throw AtlasProblem.Invalid("A message refers to an objective from another conversation.");
        }
        if (data.Messages.Where(m => m.Role == "user" && m.ClientRequestId is not null).GroupBy(m => (m.ConversationId ?? m.NodeId, m.ClientRequestId)).Any(g => g.Count() > 1))
            throw AtlasProblem.Invalid("The backup repeats an idempotent message request.");
        var completedAttempts = data.ConversationExecutions.Where(e => e.Status == "completed" && e.AssistantMessageId is not null)
            .Select(e => e.AssistantMessageId!).ToHashSet(StringComparer.Ordinal);
        foreach (var replies in data.Messages.Where(m => m.ReplyToMessageId is not null).GroupBy(m => m.ReplyToMessageId).Where(g => g.Count() > 1))
            if (replies.Any(m => !completedAttempts.Contains(m.Id)))
                throw AtlasProblem.Invalid("Multiple assistant replies require distinct validated conversation attempts for the same question.");
        foreach (var activity in data.Activities)
        {
            Workspace(activity.WorkspaceId); RequiredNode(activity.ConversationNodeId); Reference(activity.ResearchNodeId, nodes, "activity topic");
            Origin(activity.OriginConversationNodeId, activity.OriginMessageId); Reference(activity.GoalId, goals, "activity objective");
            Reference(activity.JobId, jobs, "activity run"); Reference(activity.ProposalId, proposals, "activity proposal");
            InputRules.Text(activity.EventGroupId, "Activity group", 500); InputRules.Text(activity.EventKey, "Activity key", 800);
            InputRules.Text(activity.Kind, "Activity kind", 120); InputRules.Text(activity.Summary, "Activity summary", 16000);
            Array(activity.FindingIds, findings, "activity findings"); Array(activity.SourceIds, sources, "activity sources");
            Array(activity.NodeIds, nodes, "activity topics"); Array(activity.ProposalIds, proposals, "activity proposals");
            if (activity.GoalId is not null && (activity.OriginConversationNodeId != goals[activity.GoalId].OriginConversationNodeId
                || activity.OriginMessageId != goals[activity.GoalId].OriginMessageId))
                throw AtlasProblem.Invalid("An activity receipt has an inconsistent objective origin.");
            if (activity.JobId is not null)
            {
                var job = jobs[activity.JobId];
                if (activity.ResearchNodeId != job.NodeId || activity.GoalId != job.GoalId || activity.ProposalId != job.ProposalId)
                    throw AtlasProblem.Invalid("An activity receipt refers to a different run or research objective.");
                if (activity.Kind == "completed" && (job.Status != "completed" || !activity.FindingIds.ToHashSet().SetEquals(job.NewFindingIds)
                    || !activity.SourceIds.ToHashSet().SetEquals(job.NewSourceIds) || !activity.NodeIds.ToHashSet().SetEquals(job.NewNodeIds)
                    || !activity.ProposalIds.ToHashSet().SetEquals(job.ProposalIds.Concat(job.ReusedProposalIds))))
                    throw AtlasProblem.Invalid("A completion receipt does not match its run's committed results.");
            }
            if (activity.Kind != "completed" && (activity.FindingIds.Length > 0 || activity.SourceIds.Length > 0))
                throw AtlasProblem.Invalid("Non-completion activity cannot present unfinished evidence as a result.");
        }
        if (data.Activities.GroupBy(a => a.EventKey).Any(g => g.Count() > 1)
            || data.Activities.GroupBy(a => (a.EventGroupId, a.ConversationId ?? a.ConversationNodeId)).Any(g => g.Count() > 1))
            throw AtlasProblem.Invalid("The backup repeats an activity delivery.");
        foreach (var import in data.Imports)
        {
            if (import.InstructionsVersion < 1) throw AtlasProblem.Invalid("An import has an invalid instruction version.");
            var history = JsonSerializer.Deserialize<ImportInstructionRevision[]>(import.InstructionsHistoryJson, ImportRules.Json) ?? [];
            if (history.Length > 2000) throw AtlasProblem.Invalid("Import instruction history exceeds the restore limit.");
            var previousAttempt = 0; var previousVersion = 0;
            foreach (var revision in history)
            {
                if (revision is null || revision.Instructions is null || revision.Instructions.Length > 8000
                    || ImportApplication.HashInstructions(revision.Instructions) != revision.InstructionsHash
                    || revision.Version < 1 || revision.Version < previousVersion || revision.Version > import.InstructionsVersion
                    || revision.Attempt <= previousAttempt || revision.Attempt > import.Attempt)
                    throw AtlasProblem.Invalid("An import's instruction history has an invalid version, attempt, or hash.");
                previousAttempt = revision.Attempt; previousVersion = revision.Version;
            }
            if (history.Length > 0 && (history[^1].Instructions != import.Instructions || history[^1].Version != import.InstructionsVersion
                || history[^1].InstructionsHash != import.InstructionsHash || history[^1].Attempt != import.Attempt))
                throw AtlasProblem.Invalid("An import's active instructions do not match its latest recorded analysis attempt.");
            if (history.Length == 0 && import.InstructionsVersion != 1) throw AtlasProblem.Invalid("Versioned import instructions are missing their history.");
        }
    }
}
