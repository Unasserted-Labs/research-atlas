using Atlas.Api.Campaigns;
using Atlas.Api.Research;

namespace Atlas.Api.Backups;

internal static class CampaignBackupValidation
{
    internal static IEnumerable<string> Ids(BackupSnapshot data) => data.Campaigns.Select(c => c.Id)
        .Concat(data.CampaignScopes.Select(s => s.Id)).Concat(data.CampaignTasks.Select(t => t.Id))
        .Concat(data.CampaignEvents.Select(e => e.Id)).Concat(data.CampaignConversations.Select(l => l.Id))
        .Concat(CampaignObservabilityBackup.Ids(data)).Concat(CampaignLifecycleBackup.Ids(data)).Concat(data.CampaignRetries.Select(r => r.Id));
    internal static IEnumerable<object> Records(BackupSnapshot data) => data.Campaigns.Cast<object>()
        .Concat(data.CampaignScopes).Concat(data.CampaignTasks).Concat(data.CampaignEvents).Concat(data.CampaignConversations)
        .Concat(CampaignObservabilityBackup.Records(data)).Concat(CampaignLifecycleBackup.Records(data)).Concat(data.CampaignRetries);

    internal static void Validate(BackupSnapshot data)
    {
        if (data.Campaigns.Count > 10000 || data.CampaignScopes.Count > 50000 || data.CampaignTasks.Count > 100000
            || data.CampaignEvents.Count > 200000 || data.CampaignConversations.Count > 50000)
            throw AtlasProblem.Invalid("The backup exceeds the supported campaign record limits.");
        var campaigns = data.Campaigns.ToDictionary(c => c.Id);
        var scopes = data.CampaignScopes.ToDictionary(s => s.Id);
        var tasks = data.CampaignTasks.ToDictionary(t => t.Id);
        var conversations = data.Conversations.ToDictionary(c => c.Id);
        var nodes = data.Nodes.ToDictionary(n => n.Id);
        var findings = data.Nodes.SelectMany(n => n.Findings).Select(f => f.Id).ToHashSet();
        var sources = data.Nodes.SelectMany(n => n.Sources).Select(s => s.Id).ToHashSet();
        void Node(string id) { if (!nodes.ContainsKey(id)) throw AtlasProblem.Invalid("Campaign history references a missing research topic."); }
        void Conversation(string id) { if (!conversations.TryGetValue(id, out var conversation) || conversation.WorkspaceId != data.Workspace.Id) throw AtlasProblem.Invalid("Campaign history references a missing or foreign conversation."); }
        ResearchCampaign Campaign(string id, int version)
        {
            if (!campaigns.TryGetValue(id, out var campaign) || version < 1 || version > campaign.Version)
                throw AtlasProblem.Invalid("Campaign history has a missing objective or invalid version.");
            return campaign;
        }
        foreach (var campaign in data.Campaigns)
        {
            if (campaign.WorkspaceId != data.Workspace.Id || campaign.Version is < 1 or > 1000000) throw AtlasProblem.Invalid("A campaign has invalid workspace ownership or objective revision.");
            Conversation(campaign.ConversationId); Node(campaign.ScopeNodeId);
            Context.ContextPolicy.Message(campaign.Objective); InputRules.Text(campaign.Summary, "Campaign summary", 16000, false);
            Context.ContextPolicy.ProfileId(campaign.ContextProfile);
            InputRules.Text(campaign.Conclusion, "Campaign conclusion", 16000, false); InputRules.Text(campaign.PrototypeBrief, "Prototype brief", 16000, false);
            if (campaign.Status is not ("queued" or "running" or "awaitingApproval" or "paused" or "concluded" or "needsExperiment" or "budgetExhausted" or "noProgress" or "failed" or "cancelled")
                || campaign.Phase is not ("planning" or "researching" or "synthesizing")) throw AtlasProblem.Invalid("A campaign has an invalid execution state.");
            if (campaign.MaxModelCalls < 3 || campaign.MaxResearchCalls < 1 || campaign.MaxTasks < 1 || campaign.MaxDurationMinutes < 1
                || campaign.ModelCallsUsed < 0 || campaign.ResearchCallsUsed < 0
                || campaign.ResearchCallsUsed > campaign.ModelCallsUsed || campaign.TasksCompleted < 0
                || !double.IsFinite(campaign.ActiveSeconds) || campaign.ActiveSeconds < 0 || campaign.NoProgressRounds < 0)
                throw AtlasProblem.Invalid("A campaign has invalid budget or usage counters.");
            if (campaign.CitedSourceIds is null || campaign.CitedSourceIds.Any(id => !sources.Contains(id)) || campaign.OpenQuestions is null || campaign.OpenQuestions.Length > 12)
                throw AtlasProblem.Invalid("A campaign conclusion contains missing citations or invalid questions.");
            foreach (var question in campaign.OpenQuestions) InputRules.Text(question, "Open question", 2000);
            if (campaign.InputTokens < 0 || campaign.OutputTokens < 0 || campaign.ObservedSearchCalls < 0) throw AtlasProblem.Invalid("A campaign has invalid measured provider usage.");
            InputRules.Text(campaign.Provider, "Campaign provider", 120, false); InputRules.Text(campaign.Model, "Campaign model", 150, false);
            InputRules.Text(campaign.RequestId, "Campaign request ID", 160, false); InputRules.Text(campaign.Error, "Campaign error", 4000, false);
        }
        foreach (var area in data.CampaignScopes)
        {
            Campaign(area.CampaignId, area.ObjectiveVersion); Node(area.NodeId);
            if (area.DiscussionConversationId is not null) Conversation(area.DiscussionConversationId);
            InputRules.Text(area.Title, "Area title", 160); InputRules.Text(area.Description, "Area description", 2000);
            InputRules.Text(area.Question, "Area question", 4000); InputRules.Text(area.ExpectedOutcome, "Area outcome", 2000);
            InputRules.Text(area.Boundaries, "Area boundaries", 2000);
            if (area.Status is not ("pending" or "approved" or "rejected" or "deferred" or "superseded")
                || area.MaxTasks < 1 || area.TasksStarted < 0 || area.TasksStarted > area.MaxTasks
                || area.TaskQuestions is null || area.TaskQuestions.Length > 3
                || area.TaskQuestions.Length == 0 && !data.CampaignEvents.Any(e => e.Kind == "scopeAuthorized"
                    && e.ScopeId == area.Id && e.CampaignId == area.CampaignId && e.ObjectiveVersion == area.ObjectiveVersion)
                || area.Status == "approved" && area.CreateTopic)
                throw AtlasProblem.Invalid("An area has invalid authorization or task limits.");
            foreach (var question in area.TaskQuestions) InputRules.Text(question, "Area task", 4000);
        }
        foreach (var task in data.CampaignTasks)
        {
            Campaign(task.CampaignId, task.ObjectiveVersion); Node(task.NodeId);
            if (!scopes.TryGetValue(task.ScopeId, out var area) || area.CampaignId != task.CampaignId || area.ObjectiveVersion != task.ObjectiveVersion
                || area.NodeId != task.NodeId || area.Status is not ("approved" or "superseded"))
                throw AtlasProblem.Invalid("A task refers to an unapproved, missing, or mismatched research area.");
            InputRules.Text(task.Title, "Task title", 160); InputRules.Text(task.Question, "Task question", 4000);
            InputRules.Text(task.Summary, "Task summary", 12000, false); InputRules.Text(task.Error, "Task error", 4000, false);
            if (task.QuestionKey != CampaignApplication.QuestionKey(task.Question)) throw AtlasProblem.Invalid("A task's question fingerprint is inconsistent.");
            if (task.Status is not ("queued" or "running" or "completed" or "failed" or "cancelled") || task.InputTokens < 0 || task.OutputTokens < 0 || task.ObservedSearchCalls < 0)
                throw AtlasProblem.Invalid("A task has invalid execution or provider usage data.");
            if (task.FindingIds is null || task.ReusedFindingIds is null || task.SourceIds is null || task.ReusedSourceIds is null
                || task.FindingIds.Concat(task.ReusedFindingIds).Any(id => !findings.Contains(id)) || task.SourceIds.Concat(task.ReusedSourceIds).Any(id => !sources.Contains(id)))
                throw AtlasProblem.Invalid("A task result references evidence missing from the backup.");
        }
        if (data.CampaignTasks.GroupBy(t => (t.CampaignId, t.ObjectiveVersion, t.ScopeId, t.QuestionKey)).Any(g => g.Count() > 1))
            throw AtlasProblem.Invalid("The backup repeats the same campaign task.");
        foreach (var campaign in data.Campaigns)
        {
            var owned = data.CampaignTasks.Where(t => t.CampaignId == campaign.Id).ToArray();
            if (owned.Count(t => t.Status == "completed") != campaign.TasksCompleted)
                throw AtlasProblem.Invalid("Campaign task counters do not match their saved records.");
        }
        foreach (var area in data.CampaignScopes)
            if (data.CampaignTasks.Count(t => t.ScopeId == area.Id) != area.TasksStarted) throw AtlasProblem.Invalid("An area's task allowance does not match its saved tasks.");
        foreach (var item in data.CampaignEvents)
        {
            Campaign(item.CampaignId, item.ObjectiveVersion);
            InputRules.Text(item.Kind, "Campaign event kind", 120); InputRules.Text(item.Summary, "Campaign event summary", 20000);
            if (item.ScopeId is not null && (!scopes.TryGetValue(item.ScopeId, out var area) || area.CampaignId != item.CampaignId || area.ObjectiveVersion != item.ObjectiveVersion))
                throw AtlasProblem.Invalid("A campaign event references another objective's area.");
            if (item.TaskId is not null && (!tasks.TryGetValue(item.TaskId, out var task) || task.CampaignId != item.CampaignId || task.ObjectiveVersion != item.ObjectiveVersion
                || item.ScopeId is not null && item.ScopeId != task.ScopeId)) throw AtlasProblem.Invalid("A campaign event references another objective's task.");
        }
        foreach (var link in data.CampaignConversations)
        { if (!campaigns.ContainsKey(link.CampaignId)) throw AtlasProblem.Invalid("A campaign conversation link references a missing objective."); Conversation(link.ConversationId); }
        CampaignObservabilityBackup.Validate(data);
        CampaignLifecycleBackup.Validate(data);
        CampaignRetryBackup.Validate(data);
        if (data.CampaignConversations.GroupBy(l => (l.CampaignId, l.ConversationId)).Any(g => g.Count() > 1)) throw AtlasProblem.Invalid("The backup repeats a linked campaign conversation.");
        foreach (var message in data.Messages)
        {
            if (message.CampaignScopeIds is null || message.CampaignScopeIds.Length > 20
                || message.CampaignScopeIds.Distinct().Count() != message.CampaignScopeIds.Length
                || message.CampaignScopeIds.Any(id => !scopes.TryGetValue(id, out var area)
                    || !campaigns.TryGetValue(area.CampaignId, out var campaign) || campaign.WorkspaceId != data.Workspace.Id))
                throw AtlasProblem.Invalid("A chat message contains missing, repeated, or foreign research area references.");
            if (message.ResearchAction is not { } action) continue;
            Node(action.ScopeNodeId);
            if (message.Role != "assistant" || action.Kind is not ("startResearch" or "pauseResearch" or "resumeResearch" or "redirectResearch")
                || action.Status is not ("pending" or "applied" or "dismissed")) throw AtlasProblem.Invalid("A chat research action has invalid type or state.");
            if (action.Kind is "startResearch" or "redirectResearch") Context.ContextPolicy.Message(action.Objective);
            if (action.Kind != "startResearch" && (action.CampaignId is null || action.ExpectedVersion is null))
                throw AtlasProblem.Invalid("A research control action must retain its original objective reference.");
            if (action.CampaignId is not null) Campaign(action.CampaignId, action.ExpectedVersion ?? 1);
            if (action.ResultCampaignId is not null && !campaigns.ContainsKey(action.ResultCampaignId)
                || action.Status == "applied" && action.ResultCampaignId is null)
                throw AtlasProblem.Invalid("A completed research action references a missing result.");
        }
    }

    internal static void Remap(BackupSnapshot data, Func<string, string> map)
    {
        CampaignObservabilityBackup.Remap(data, map);
        CampaignLifecycleBackup.Remap(data, map);
        CampaignRetryBackup.Remap(data, map);
        string? Maybe(string? id) => id is null ? null : map(id);
        foreach (var campaign in data.Campaigns)
        {
            campaign.Id = map(campaign.Id); campaign.WorkspaceId = data.Workspace.Id;
            campaign.ConversationId = map(campaign.ConversationId); campaign.ScopeNodeId = map(campaign.ScopeNodeId);
            campaign.CitedSourceIds = campaign.CitedSourceIds.Select(map).ToArray(); campaign.LeaseId = null; campaign.ActiveSince = null;
            if (campaign.Status is "queued" or "running" or "awaitingApproval")
            {
                campaign.Status = "paused"; campaign.Error = "Restored without executing research. Review saved results and explicitly resume when ready.";
                campaign.UpdatedAt = DateTime.UtcNow;
            }
        }
        foreach (var area in data.CampaignScopes)
        { area.Id = map(area.Id); area.CampaignId = map(area.CampaignId); area.NodeId = map(area.NodeId); area.DiscussionConversationId = Maybe(area.DiscussionConversationId); }
        foreach (var task in data.CampaignTasks)
        {
            task.Id = map(task.Id); task.CampaignId = map(task.CampaignId); task.ScopeId = map(task.ScopeId); task.NodeId = map(task.NodeId);
            task.FindingIds = task.FindingIds.Select(map).ToArray(); task.SourceIds = task.SourceIds.Select(map).ToArray();
            task.ReusedFindingIds = task.ReusedFindingIds.Select(map).ToArray(); task.ReusedSourceIds = task.ReusedSourceIds.Select(map).ToArray();
            // These hashes describe the source database's identity and evidence revisions.
            // Keep portable receipts, but never carry an execution cache across a restore.
            task.ReuseKey = ""; task.ResultKey = "";
            if (task.Status == "running") { task.Status = "failed"; task.CompletedAt = DateTime.UtcNow; task.Error = "Restored interrupted work without retrying a paid call."; }
        }
        foreach (var item in data.CampaignEvents)
        { item.Id = map(item.Id); item.CampaignId = map(item.CampaignId); item.ScopeId = Maybe(item.ScopeId); item.TaskId = Maybe(item.TaskId); }
        foreach (var link in data.CampaignConversations)
        { link.Id = map(link.Id); link.CampaignId = map(link.CampaignId); link.ConversationId = map(link.ConversationId); }
        foreach (var message in data.Messages)
        {
            message.CampaignScopeIds = message.CampaignScopeIds.Select(map).ToArray();
            if (message.ResearchAction is { } action)
                message.ResearchAction = action with { ScopeNodeId = map(action.ScopeNodeId), CampaignId = Maybe(action.CampaignId),
                    ResultCampaignId = Maybe(action.ResultCampaignId), Status = action.Status == "pending" ? "dismissed" : action.Status };
        }
    }
}
