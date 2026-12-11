using Atlas.Api.Research;

namespace Atlas.Api.Backups;

/// <summary>Attempt history is diagnostic state, never permission to replay a provider request.</summary>
internal static class ConversationExecutionBackup
{
    internal static void Validate(BackupSnapshot data)
    {
        if (data.ConversationExecutions.Count > 100000)
            throw AtlasProblem.Invalid("The backup exceeds the supported conversation attempt history limit.");
        var conversations = data.Conversations.ToDictionary(c => c.Id);
        var messages = data.Messages.ToDictionary(m => m.Id);
        var nodes = data.Nodes.Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var execution in data.ConversationExecutions)
        {
            InputRules.Text(execution.ConversationId, "Conversation attempt conversation ID", 160);
            InputRules.Text(execution.UserMessageId, "Conversation attempt question ID", 160);
            if (execution.WorkspaceId != data.Workspace.Id
                || !conversations.TryGetValue(execution.ConversationId, out var conversation) || conversation.WorkspaceId != execution.WorkspaceId
                || !messages.TryGetValue(execution.UserMessageId, out var user) || user.Role != "user" || user.ConversationId != execution.ConversationId)
                throw AtlasProblem.Invalid("A conversation attempt references a missing question or a different workspace or conversation.");
            if (execution.Kind is not ("message" or "retry" or "regenerate") || execution.AttemptNumber < 1 || execution.AttemptNumber == int.MaxValue
                || execution.Version < 1 || execution.Version == long.MaxValue
                || execution.Status is not ("queued" or "running" or "completed" or "failed" or "stopped" or "interrupted" or "expired"))
                throw AtlasProblem.Invalid("A conversation attempt has an unsupported kind, status, or revision.");
            if (execution.Mode is not ("ask" or "research") || execution.ScopeNodeIds is null || execution.ScopeNodeIds.Length is < 1 or > 8
                || execution.ScopeNodeIds.Distinct(StringComparer.Ordinal).Count() != execution.ScopeNodeIds.Length
                || execution.ScopeNodeIds.Any(id => !nodes.Contains(id)))
                throw AtlasProblem.Invalid("A conversation attempt has missing or invalid saved knowledge scopes.");
            if (execution.CreatedAt == default || execution.UpdatedAt < execution.CreatedAt
                || execution.StartedAt is { } started && (started < execution.CreatedAt || started > execution.UpdatedAt)
                || execution.CompletedAt is { } completed && (completed < (execution.StartedAt ?? execution.CreatedAt) || completed > execution.UpdatedAt)
                || execution.LastActivityAt is { } activity && (activity < execution.CreatedAt || activity > execution.UpdatedAt)
                || execution.IsActive && execution.CompletedAt is not null || !execution.IsActive && execution.CompletedAt is null
                || execution.Status == "running" && execution.StartedAt is null || execution.Status == "queued" && execution.StartedAt is not null)
                throw AtlasProblem.Invalid("A conversation attempt has inconsistent lifecycle timestamps.");
            if (execution.Status == "completed")
            {
                if (execution.AssistantMessageId is null || !messages.TryGetValue(execution.AssistantMessageId, out var assistant)
                    || assistant.Role != "assistant" || assistant.ResponseStatus != "completed"
                    || assistant.ConversationId != execution.ConversationId || assistant.ReplyToMessageId != execution.UserMessageId || assistant.NodeId != user.NodeId)
                    throw AtlasProblem.Invalid("A completed conversation attempt must reference its saved assistant reply to the same question.");
                if (execution.Error is not null || execution.FailureStage is not null || execution.FailureStatus is not null)
                    throw AtlasProblem.Invalid("A completed conversation attempt cannot claim a terminal failure.");
            }
            else if (execution.AssistantMessageId is not null)
                throw AtlasProblem.Invalid("An unfinished or unsuccessful conversation attempt cannot claim a committed assistant reply.");
            if (execution.FailureStatus is < 400 or > 599)
                throw AtlasProblem.Invalid("A conversation attempt contains an invalid failure status.");
            if (execution.RequestId is not null) InputRules.Text(execution.RequestId, "Conversation attempt request ID", 160);
            InputRules.Text(execution.ProviderMode, "Conversation attempt provider", 80);
            InputRules.Text(execution.Model, "Conversation attempt model", 300);
            InputRules.Text(execution.ContextProfile, "Conversation attempt context profile", 80);
            InputRules.Text(execution.Activity, "Conversation attempt activity", 500);
            if (execution.PartialContent is null || execution.PartialContent.Length > 128000)
                throw AtlasProblem.Invalid("A conversation attempt's partial answer must contain at most 128000 characters.");
            InputRules.Text(execution.Error, "Conversation attempt error", 4000, false);
            InputRules.Text(execution.FailureStage, "Conversation attempt failure stage", 120, false);
            InputRules.Text(execution.ProviderResponseId, "Provider response identity", 300, false);
            ValidateUsage(execution.Usage);
            if (execution.Invocations is null || execution.Invocations.Length > 16 || execution.Invocations.Any(i => i is null)
                || execution.Invocations.GroupBy(i => i.Ordinal).Any(g => g.Count() > 1))
                throw AtlasProblem.Invalid("A conversation attempt contains missing, repeated, or excessive provider invocation records.");
            foreach (var invocation in execution.Invocations)
            {
                if (invocation.Ordinal is < 1 or > 16
                    || invocation.Outcome is not ("reserved" or "running" or "completed" or "failed" or "cancelled" or "interrupted"))
                    throw AtlasProblem.Invalid("A conversation provider invocation has invalid state or ordering.");
                InputRules.Text(invocation.ResponseId, "Provider response identity", 300, false);
                ValidateUsage(invocation.Usage);
            }
        }
        if (data.ConversationExecutions.Where(e => e.IsActive).GroupBy(e => e.ConversationId).Any(g => g.Count() > 1)
            || data.ConversationExecutions.GroupBy(e => (e.UserMessageId, e.AttemptNumber)).Any(g => g.Count() > 1)
            || data.ConversationExecutions.Where(e => e.RequestId is not null).GroupBy(e => (e.ConversationId, e.RequestId)).Any(g => g.Count() > 1)
            || data.ConversationExecutions.Where(e => e.AssistantMessageId is not null).GroupBy(e => e.AssistantMessageId).Any(g => g.Count() > 1))
            throw AtlasProblem.Invalid("The backup repeats an active conversation, attempt number, idempotency key, or assistant result.");
    }

    internal static void Remap(BackupSnapshot data, Func<string, string> map)
    {
        foreach (var execution in data.ConversationExecutions)
        {
            execution.Id = map(execution.Id); execution.WorkspaceId = map(execution.WorkspaceId);
            execution.ConversationId = map(execution.ConversationId); execution.UserMessageId = map(execution.UserMessageId);
            execution.AssistantMessageId = execution.AssistantMessageId is null ? null : map(execution.AssistantMessageId);
            execution.ScopeNodeIds = execution.ScopeNodeIds.Select(map).ToArray();
            // Request and provider IDs describe original attempts; they are not internal
            // graph references, credentials, or authorization to contact the provider.
            if (!execution.IsActive) continue;
            execution.Status = "interrupted";
            // A backup may have been produced on a clock ahead of this machine.
            execution.CompletedAt = execution.UpdatedAt = DateTime.UtcNow > execution.UpdatedAt ? DateTime.UtcNow : execution.UpdatedAt;
            execution.Activity = "Interrupted during restore";
            execution.Error = "Restored from a backup without resuming this response. Review the saved partial answer and explicitly retry when ready.";
            execution.FailureStage = "restore"; execution.FailureStatus = null; execution.Version++;
            execution.Invocations = execution.Invocations.Select(i => i.Outcome is "reserved" or "running"
                ? i with { Outcome = "interrupted" } : i).ToArray();
        }
    }

    private static void ValidateUsage(ResearchUsage? usage)
    {
        if (usage is not null && (usage.InputTokens < 0 || usage.OutputTokens < 0 || usage.SearchCalls < 0))
            throw AtlasProblem.Invalid("A conversation attempt contains invalid observed provider usage.");
    }
}
