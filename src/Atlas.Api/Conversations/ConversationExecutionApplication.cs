using System.Text.Json;
using Atlas.Api.Context;
using Atlas.Api.Data;
using Atlas.Api.Integrations;
using Atlas.Api.Research;
using Atlas.Api.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Api.Conversations;

/// <summary>Acceptance and observation are short requests; only the worker owns model execution.</summary>
public sealed class ConversationExecutionApplication(AtlasDb db, WorkRuntime runtime,
    ConversationExecutionSignals signals, ConversationApplication conversations, WorkspaceScope workspaces,
    IResearchEngine engine, AdaptiveContextBuilder contexts, ContextPolicy policy, ChatResearchApplication commands,
    AgentActionContext? actor = null)
{
    public async Task<ConversationExecutionSnapshot> StartAsync(string conversationId, MessageRequest request, CancellationToken ct)
    {
        var submittedProvider = engine.Info;
        request = request with { Content = ContextPolicy.Message(request.Content), RequestId = AtlasApplication.RequestId(request.RequestId),
            ContextProfile = request.ContextProfile ?? (request.Unified ? policy.DefaultProfileId() : null) };
        var documents = ContextPolicy.ValidateAttachments(request.Attachments);
        // Explicit research commands keep their existing authorization and immediate receipt.
        if (request.Unified && await commands.TryCommandAsync(conversationId, request, ct) is { } command)
        {
            // The command already committed. Finish its short durable receipt even
            // when the browser stops waiting immediately after that commit.
            var committedCt = CancellationToken.None;
            await runtime.Writes.WaitAsync(committedCt);
            try
            {
                var conversation = await conversations.RequireAsync(conversationId, committedCt, true);
                var existing = await db.Set<ConversationExecution>().AsNoTracking()
                    .FirstOrDefaultAsync(e => e.ConversationId == conversationId && e.UserMessageId == command.User.Id, committedCt);
                if (existing is not null)
                {
                    if (await AttachAgentReceiptUnderGateAsync(existing, committedCt)) await db.SaveChangesAsync(committedCt);
                    return new(existing, command.User, command.Assistant);
                }
                var attempt = New(conversation, command.User, request, "message", submittedProvider);
                attempt.Status = "completed"; attempt.Activity = "Research action saved";
                attempt.AssistantMessageId = command.Assistant.Id; attempt.CompletedAt = attempt.UpdatedAt = DateTime.UtcNow;
                db.Add(attempt); await AttachAgentReceiptUnderGateAsync(attempt, committedCt);
                await db.SaveChangesAsync(committedCt); signals.Notify();
                return new(attempt, command.User, command.Assistant);
            }
            finally { runtime.Writes.Release(); }
        }
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var conversation = await conversations.RequireAsync(conversationId, ct);
            if (request.RequestId is not null)
            {
                var prior = await db.Messages.AsNoTracking().FirstOrDefaultAsync(m => m.ConversationId == conversationId
                    && m.Role == "user" && m.ClientRequestId == request.RequestId, ct);
                if (prior is not null)
                {
                    await ValidateDuplicateAsync(prior, request, documents, ct);
                    var execution = await db.Set<ConversationExecution>().AsNoTracking().FirstOrDefaultAsync(e =>
                        e.ConversationId == conversationId && e.RequestId == request.RequestId, ct);
                    if (execution is null) execution = await AdoptLegacyAsync(conversation, prior, request, ct);
                    if (await AttachAgentReceiptUnderGateAsync(execution, ct)) await db.SaveChangesAsync(ct);
                    return await SnapshotUnderGateAsync(execution, ct);
                }
                if (await db.Set<ConversationExecution>().AnyAsync(e => e.ConversationId == conversationId && e.RequestId == request.RequestId, ct))
                    throw AtlasProblem.Conflict("This request ID already belongs to another response attempt.");
            }
            await EnsureIdleUnderGateAsync(db, conversationId, ct);
            RequireProvider();
            var workspace = await workspaces.RequireAsync(ct);
            var prepared = await contexts.PrepareAsync(conversation, workspace, request, documents, ct);
            if (!prepared.Report.Fits) throw AtlasProblem.Invalid(prepared.Report.Notices.Last());
            var user = new ChatMessage { NodeId = conversation.ScopeNodeIds[0], ConversationId = conversationId,
                Content = request.Content, ScopeNodeIds = prepared.Scope.NodeIds, ClientRequestId = request.RequestId,
                IncludeRelated = request.IncludeRelated, ResponseStatus = "pending", ContextReport = prepared.Report,
                Attachments = documents.Select(a => a.Info()).ToArray() };
            var attempt = New(conversation, user, request with { ContextProfile = prepared.Report.Profile }, "message", submittedProvider);
            db.Messages.Add(user); db.Add(attempt);
            foreach (var document in documents)
            {
                document.WorkspaceId = workspace.Id; document.ConversationId = conversationId; document.MessageId = user.Id;
                db.Add(document);
            }
            conversation.UpdatedAt = DateTime.UtcNow;
            if (conversation.Title == "New chat") conversation.Title = WorkflowService.Bound(request.Content.Split('\n').First(line => !string.IsNullOrWhiteSpace(line)).Trim(), 160);
            await AttachAgentReceiptUnderGateAsync(attempt, ct);
            await db.SaveChangesAsync(ct); signals.Notify();
            return new(attempt, user);
        }
        finally { runtime.Writes.Release(); }
    }

    public async Task<ConversationExecutionSnapshot> RetryAsync(string conversationId, string userMessageId,
        RetryConversationRequest request, CancellationToken ct)
    {
        var requestId = AtlasApplication.RequestId(request.RequestId);
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var conversation = await conversations.RequireAsync(conversationId, ct);
            var user = await db.Messages.SingleOrDefaultAsync(m => m.Id == userMessageId && m.ConversationId == conversationId && m.Role == "user", ct)
                ?? throw AtlasProblem.NotFound("Original question");
            if (requestId is not null && await db.Set<ConversationExecution>().AsNoTracking().FirstOrDefaultAsync(e =>
                e.ConversationId == conversationId && e.RequestId == requestId, ct) is { } repeated)
            {
                if (repeated.UserMessageId != userMessageId || repeated.Kind == "message")
                    throw AtlasProblem.Conflict("This request ID already belongs to a different response attempt.");
                if (await AttachAgentReceiptUnderGateAsync(repeated, ct)) await db.SaveChangesAsync(ct);
                return await SnapshotUnderGateAsync(repeated, ct);
            }
            if (requestId is not null && await db.Messages.AnyAsync(m => m.ConversationId == conversationId && m.ClientRequestId == requestId, ct))
                throw AtlasProblem.Conflict("Use a new request ID for an explicit retry.");
            await EnsureIdleUnderGateAsync(db, conversationId, ct);
            RequireProvider();
            var prior = await db.Set<ConversationExecution>().Where(e => e.ConversationId == conversationId && e.UserMessageId == userMessageId)
                .OrderByDescending(e => e.AttemptNumber).FirstOrDefaultAsync(ct);
            if (prior is null)
            {
                // Preserve an old failed/completed attempt before adding its retry.
                prior = await AdoptLegacyAsync(conversation, user,
                    new(user.Content, user.IncludeRelated, user.ClientRequestId, user.ContextReport?.Profile), ct);
            }
            if (!conversation.ScopeNodeIds.SequenceEqual(prior.ScopeNodeIds) || conversation.Mode != prior.Mode)
                throw AtlasProblem.Conflict("The conversation scope or mode changed. Restore the original scope to retry this question, or send a new question in the current scope.");
            if (prior.Activity == "Research action saved")
                throw AtlasProblem.Conflict("Research actions have their own controls. Send a new question to discuss the saved action.");
            var hasReply = await db.Messages.AnyAsync(m => m.ConversationId == conversationId && m.ReplyToMessageId == userMessageId && m.Role == "assistant", ct);
            var attempt = New(conversation, user, new(user.Content, prior.IncludeRelated, requestId, prior.ContextProfile, Unified: prior.Unified), hasReply ? "regenerate" : "retry");
            attempt.AttemptNumber = prior.AttemptNumber + 1;
            user.ResponseStatus = "pending"; conversation.UpdatedAt = DateTime.UtcNow;
            db.Add(attempt); await AttachAgentReceiptUnderGateAsync(attempt, ct);
            await db.SaveChangesAsync(ct); signals.Notify();
            return await SnapshotUnderGateAsync(attempt, ct);
        }
        finally { runtime.Writes.Release(); }
    }

    public async Task<IReadOnlyList<ConversationExecution>> ListAsync(string conversationId, CancellationToken ct)
    {
        await conversations.RequireAsync(conversationId, ct, true);
        return await db.Set<ConversationExecution>().AsNoTracking().Where(e => e.ConversationId == conversationId)
            .OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id).Take(100).ToListAsync(ct);
    }

    public async Task<ConversationExecutionSnapshot> SnapshotAsync(string conversationId, string executionId, CancellationToken ct)
    {
        await runtime.Writes.WaitAsync(ct);
        try
        {
            await conversations.RequireAsync(conversationId, ct, true);
            var execution = await db.Set<ConversationExecution>().AsNoTracking().SingleOrDefaultAsync(e => e.Id == executionId && e.ConversationId == conversationId, ct)
                ?? throw AtlasProblem.NotFound("Response attempt");
            return await SnapshotUnderGateAsync(execution, ct);
        }
        finally { runtime.Writes.Release(); }
    }

    public async Task<ConversationExecution> StopAsync(string conversationId, string executionId, CancellationToken ct)
    {
        ConversationExecution attempt;
        await runtime.Writes.WaitAsync(ct);
        try
        {
            await conversations.RequireAsync(conversationId, ct, true);
            attempt = await db.Set<ConversationExecution>().SingleOrDefaultAsync(e => e.Id == executionId && e.ConversationId == conversationId, ct)
                ?? throw AtlasProblem.NotFound("Response attempt");
            if (attempt.IsActive)
            {
                Complete(attempt, "stopped", "Stopped by you. You can retry this question.", "userStop", 409);
                await UpdateUserStatusUnderGateAsync(db, attempt, ct);
                await db.SaveChangesAsync(ct); signals.Notify();
            }
        }
        finally { runtime.Writes.Release(); }
        if (runtime.Running.TryGetValue(ExecutionKey(executionId), out var cancellation))
            try { await cancellation.CancelAsync(); } catch (ObjectDisposedException) { }
        return attempt;
    }

    // The compatibility endpoint waits for the same saved attempt. Disconnecting only
    // ends this wait, never the server-owned operation or its receipt.
    public async Task<object> WaitAsync(ConversationExecutionSnapshot accepted, CancellationToken ct)
    {
        var snapshot = accepted;
        while (snapshot.Execution.IsActive)
        {
            var changed = signals.NextChange;
            snapshot = await SnapshotAsync(accepted.Execution.ConversationId, accepted.Execution.Id, ct);
            if (!snapshot.Execution.IsActive) break;
            try { await changed.WaitAsync(TimeSpan.FromSeconds(2), ct); } catch (TimeoutException) { }
        }
        if (snapshot.Execution.Status != "completed" || snapshot.Assistant is null)
            throw new AtlasProblem(snapshot.Execution.FailureStatus ?? 502, "Response did not complete",
                snapshot.Execution.Error ?? "This response attempt did not complete. Retry the saved question explicitly.");
        return new { snapshot.User, snapshot.Assistant, snapshot.Execution };
    }

    public async Task EventsAsync(string conversationId, string executionId, HttpResponse response, CancellationToken ct)
    {
        // Validate before starting headers so normal workspace authorization errors remain JSON.
        var snapshot = await SnapshotAsync(conversationId, executionId, ct);
        response.ContentType = "text/event-stream";
        response.Headers.CacheControl = "no-cache, no-transform";
        response.Headers["X-Accel-Buffering"] = "no";
        long version = -1;
        while (!ct.IsCancellationRequested)
        {
            var changed = signals.NextChange;
            if (snapshot.Execution.Version != version)
            {
                version = snapshot.Execution.Version;
                await response.WriteAsync($"id: {version}\nevent: snapshot\ndata: {JsonSerializer.Serialize(snapshot, Json)}\n\n", ct);
                await response.Body.FlushAsync(ct);
            }
            if (!snapshot.Execution.IsActive) break;
            try { await changed.WaitAsync(TimeSpan.FromSeconds(15), ct); }
            catch (TimeoutException) { await response.WriteAsync(": connected\n\n", ct); await response.Body.FlushAsync(ct); }
            snapshot = await SnapshotAsync(conversationId, executionId, ct);
        }
    }

    private async Task<ConversationExecutionSnapshot> SnapshotUnderGateAsync(ConversationExecution execution, CancellationToken ct)
    {
        var user = await db.Messages.AsNoTracking().SingleAsync(m => m.Id == execution.UserMessageId && m.ConversationId == execution.ConversationId, ct);
        var attachments = await db.Set<ChatAttachment>().AsNoTracking().Where(a => a.MessageId == user.Id && a.ConversationId == execution.ConversationId).ToListAsync(ct);
        user.Attachments = attachments.Select(a => a.Info()).ToArray();
        var assistant = execution.AssistantMessageId is null ? null : await db.Messages.AsNoTracking().SingleOrDefaultAsync(m => m.Id == execution.AssistantMessageId && m.ConversationId == execution.ConversationId, ct);
        return new(execution, user, assistant);
    }

    private async Task ValidateDuplicateAsync(ChatMessage user, MessageRequest request, IReadOnlyList<ChatAttachment> documents, CancellationToken ct)
    {
        var saved = await db.Set<ChatAttachment>().AsNoTracking().Where(a => a.MessageId == user.Id).ToListAsync(ct);
        if (user.Content != request.Content || user.IncludeRelated != request.IncludeRelated
            || !saved.Select(a => (a.FileName, a.MediaType, a.Sha256)).Order().SequenceEqual(documents.Select(a => (a.FileName, a.MediaType, a.Sha256)).Order())
            || request.ContextProfile is not null && user.ContextReport is not null && user.ContextReport.Profile != ContextPolicy.ProfileId(request.ContextProfile))
            throw AtlasProblem.Conflict("This message request ID was already used with different content, documents, scope, or context profile.");
        var original = await db.Set<ConversationExecution>().AsNoTracking().FirstOrDefaultAsync(e => e.ConversationId == user.ConversationId && e.RequestId == request.RequestId, ct);
        if (original is not null && original.Unified != request.Unified)
            throw AtlasProblem.Conflict("This message request ID was already used with a different conversation mode.");
    }

    private async Task<bool> AttachAgentReceiptUnderGateAsync(ConversationExecution execution, CancellationToken ct)
    {
        if (actor?.Grant is null || string.IsNullOrWhiteSpace(actor.ActionId)) return false;
        var receipt = await db.Set<AgentActionReceipt>().SingleOrDefaultAsync(r => r.Id == actor.ActionId
            && r.GrantId == actor.GrantId && r.WorkspaceId == execution.WorkspaceId && r.Status == "running", ct)
            ?? throw AtlasProblem.Conflict("The delegated action receipt no longer accepts a response attempt.");
        // This is saved in the same transaction as acceptance. Losing the caller's
        // connection can never hide the run behind an empty interrupted action.
        receipt.ResultJson = AgentActionApplication.AcceptedConversationResult(execution);
        return true;
    }

    private async Task<ConversationExecution> AdoptLegacyAsync(Conversation conversation, ChatMessage user, MessageRequest request, CancellationToken ct)
    {
        var assistant = await db.Messages.AsNoTracking().Where(m => m.ConversationId == conversation.Id && m.ReplyToMessageId == user.Id && m.Role == "assistant")
            .OrderBy(m => m.CreatedAt).FirstOrDefaultAsync(ct);
        var attempt = New(conversation, user, request, "message");
        attempt.CreatedAt = user.CreatedAt; attempt.AssistantMessageId = assistant?.Id;
        // Older transcripts did not record their provider selection. Do not attribute
        // a historical attempt to whichever provider happens to be connected now.
        attempt.ProviderMode = "unknown"; attempt.Model = "unknown";
        Complete(attempt, assistant is null ? "interrupted" : "completed",
            assistant is null ? "This earlier response did not complete. Retry the saved question explicitly." : null,
            assistant is null ? "legacyInterruption" : null, assistant is null ? 409 : null);
        db.Add(attempt); await db.SaveChangesAsync(ct); return attempt;
    }

    private ConversationExecution New(Conversation conversation, ChatMessage user, MessageRequest request, string kind, EngineInfo? submittedProvider = null)
    {
        var provider = submittedProvider ?? engine.Info;
        return new()
        {
        WorkspaceId = conversation.WorkspaceId, ConversationId = conversation.Id, UserMessageId = user.Id,
        RequestId = request.RequestId, Kind = kind, ProviderMode = provider.Mode, Model = provider.Model,
        Mode = conversation.Mode, ScopeNodeIds = conversation.ScopeNodeIds.ToArray(), IncludeRelated = request.IncludeRelated,
        Unified = request.Unified, ContextProfile = request.ContextProfile ?? conversation.ContextProfile
        };
    }

    private void RequireProvider()
    {
        if (!engine.Info.Configured) throw AtlasProblem.Conflict(engine.Info.Detail);
    }

    internal static async Task EnsureIdleUnderGateAsync(AtlasDb db, string conversationId, CancellationToken ct)
    {
        if (await db.Set<ConversationExecution>().AnyAsync(e => e.ConversationId == conversationId && (e.Status == "queued" || e.Status == "running"), ct))
            throw AtlasProblem.Conflict("This conversation already has a response in progress. Wait for it or stop it before sending another question or changing its scope.");
    }

    internal static void Complete(ConversationExecution attempt, string status, string? error = null, string? stage = null, int? failureStatus = null)
    {
        attempt.Status = status; attempt.Error = error; attempt.FailureStage = stage; attempt.FailureStatus = failureStatus;
        attempt.CompletedAt = attempt.UpdatedAt = DateTime.UtcNow; attempt.Version++;
        attempt.Activity = status switch { "completed" => "Completed", "stopped" => "Stopped", "interrupted" => "Interrupted", "expired" => "Owner time limit reached", _ => "Response failed" };
    }

    internal static async Task UpdateUserStatusUnderGateAsync(AtlasDb db, ConversationExecution attempt, CancellationToken ct)
    {
        var user = await db.Messages.SingleOrDefaultAsync(m => m.Id == attempt.UserMessageId, ct);
        if (user is not null) user.ResponseStatus = await db.Messages.AnyAsync(m => m.ConversationId == attempt.ConversationId && m.ReplyToMessageId == user.Id && m.Role == "assistant", ct) ? "completed" : "failed";
    }

    public static string ExecutionKey(string id) => "conversation:" + id;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
}

public sealed class ConversationExecutionSignals
{
    private TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task NextChange => Volatile.Read(ref changed).Task;
    public void Notify() => Interlocked.Exchange(ref changed, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
}
