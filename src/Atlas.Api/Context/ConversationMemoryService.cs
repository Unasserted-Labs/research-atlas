using System.Text.Json;
using Atlas.Api.Conversations;
using Atlas.Api.Data;
using Atlas.Api.Providers;
using Atlas.Api.Research;
using Atlas.Api.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Api.Context;

public sealed class ConversationMemoryService(AtlasDb db, WorkRuntime runtime, WorkspaceScope workspaces,
    ConversationApplication conversations, ContextPolicy policy, IResearchEngine engine,
    BudgetService budgets, ResearchLimits limits)
{
    public static string ScopeKey(Conversation conversation, IEnumerable<string> allowed) => ContextPolicy.Hash(
        JsonSerializer.Serialize(new { conversation.WorkspaceId, Roots = conversation.ScopeNodeIds.Order().ToArray(), Nodes = allowed.Order().ToArray() }));
    public static string Revision(IEnumerable<ChatMessage> messages) => ContextPolicy.Hash(JsonSerializer.Serialize(messages.OrderBy(m => m.Id)
        .Select(m => new { m.Id, m.Role, m.Content, m.ScopeNodeIds, m.ResponseStatus, m.ReplyToMessageId })));

    public async Task<ConversationMemory?> FindFreshAsync(Conversation conversation, IReadOnlySet<string> allowed, CancellationToken ct)
    {
        var memory = await db.Set<ConversationMemory>().AsNoTracking().SingleOrDefaultAsync(m => m.ConversationId == conversation.Id && m.WorkspaceId == conversation.WorkspaceId, ct);
        if (memory is null || memory.ScopeKey != ScopeKey(conversation, allowed) || memory.Revision.Length == 0) return null;
        var instructions = await db.Workspaces.Where(w => w.Id == conversation.WorkspaceId).Select(w => w.Instructions).SingleAsync(ct);
        if (memory.InstructionsHash != ContextPolicy.Hash(instructions)) return null;
        var ids = memory.CoveredIds();
        var originals = await db.Messages.AsNoTracking().Where(m => m.ConversationId == conversation.Id && ids.Contains(m.Id)).ToListAsync(ct);
        if (ids.Length != originals.Count || originals.Any(m => !m.ScopeNodeIds.All(allowed.Contains)) || Revision(originals) != memory.Revision) return null;
        return memory;
    }

    public async Task<ConversationMemoryView> ReadAsync(string conversationId, CancellationToken ct)
    {
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var conversation = await conversations.RequireAsync(conversationId, ct, true);
            var nodes = await db.Nodes.AsNoTracking().Where(n => n.WorkspaceId == conversation.WorkspaceId && n.ArchivedAt == null).ToListAsync(ct);
            var allowed = conversation.ScopeNodeIds.SelectMany(root => ContextBuilder.Descendants(nodes, root)).Select(n => n.Id).ToHashSet();
            var existing = await db.Set<ConversationMemory>().AsNoTracking().SingleOrDefaultAsync(m => m.ConversationId == conversation.Id, ct);
            if (existing is null) return new("missing", "", 0, Notice: "No conversation summary yet. Compact older turns explicitly when a long conversation needs it; the original transcript is always retained.");
            var fresh = await FindFreshAsync(conversation, allowed, ct);
            // A stale summary may contain now-excluded scopes. Do not disclose it through
            // a scope-constrained memory view; it remains preserved in a full owner export.
            return fresh is null ? new("stale", "", existing.CoveredIds().Length, existing.CreatedAt, existing.Provider, existing.Model,
                "The saved summary no longer matches this conversation's current scope or original turns. It is excluded from model context until explicitly refreshed.")
                : View(fresh);
        }
        finally { runtime.Writes.Release(); }
    }

    public async Task<object> CompactAsync(string conversationId, CancellationToken ct)
    {
        var initial = await conversations.RequireAsync(conversationId, ct);
        if (engine is not IConversationCompactor && engine.Info.Mode != "demo")
            throw AtlasProblem.Conflict("The selected provider does not implement conversation compaction. No model call was reserved.");
        var expectedScope = initial.ScopeNodeIds.ToArray();
        var expectedProvider = engine.Info;
        var gate = runtime.ChatGate(initial.LegacyNodeId ?? "conversation:" + conversationId);
        await gate.WaitAsync(ct);
        try
        {
            await runtime.Executions.WaitAsync(ct);
            try
            {
                Conversation conversation;
                ConversationCompactionInput input;
                ChatMessage[] originalMessages;
                string[] coveredIds;
                string scopeKey;
                string inputRevision;
                ConversationMemory? existing;
                await runtime.Writes.WaitAsync(ct);
                try
                {
                    conversation = await conversations.RequireAsync(conversationId, ct);
                    await db.Entry(conversation).ReloadAsync(ct);
                    if (!conversation.ScopeNodeIds.SequenceEqual(expectedScope)) throw AtlasProblem.Conflict("The conversation scope changed while compaction was waiting. Review it and retry explicitly.");
                    if (!engine.Info.Configured || engine.Info.Model != expectedProvider.Model || engine.Info.Mode != expectedProvider.Mode)
                        throw AtlasProblem.Conflict("The selected provider changed or is unavailable. Review the provider before compacting this conversation.");
                    var workspace = await workspaces.RequireAsync(ct);
                    var nodes = await db.Nodes.AsNoTracking().Where(n => n.WorkspaceId == workspace.Id && n.ArchivedAt == null).ToListAsync(ct);
                    var allowed = conversation.ScopeNodeIds.SelectMany(root => ContextBuilder.Descendants(nodes, root)).Select(n => n.Id).ToHashSet();
                    scopeKey = ScopeKey(conversation, allowed);
                    existing = await FindFreshAsync(conversation, allowed, ct);
                    var priorIds = existing?.CoveredIds() ?? [];
                    var candidates = (await db.Messages.AsNoTracking().Where(m => m.ConversationId == conversationId && !priorIds.Contains(m.Id))
                        .OrderBy(m => m.CreatedAt).ThenBy(m => m.Id).Take(4000).ToListAsync(ct))
                        .Where(m => m.ScopeNodeIds.All(allowed.Contains) && m.ResponseStatus != "pending").ToList();
                    var groups = AdaptiveContextBuilder.GroupTurns(candidates);
                    // Keep the most recent three exchanges verbatim; compact only older
                    // history. Incremental runs reuse the validated previous memory.
                    var older = groups.Take(Math.Max(0, groups.Count - 3)).SelectMany(g => g).Where(m => !priorIds.Contains(m.Id)).ToList();
                    var profile = policy.RequireProfile(conversation.ContextProfile);
                    var remaining = Math.Min(65_536, profile.InputTokenBudget) - ContextPolicy.SystemReserveTokens - ContextPolicy.EstimateTokens(workspace.Instructions) - ContextPolicy.EstimateTokens(existing?.Content) - 1024;
                    var chosen = new List<ChatMessage>();
                    foreach (var group in AdaptiveContextBuilder.GroupTurns(older))
                    {
                        var tokens = group.Sum(m => ContextPolicy.EstimateTokens(m.Content) + 32);
                        if (tokens > remaining) break;
                        chosen.AddRange(group); remaining -= tokens;
                    }
                    if (chosen.Count == 0) throw AtlasProblem.Conflict(older.Count == 0
                        ? "There are no additional older turns to compact. The latest three exchanges stay verbatim."
                        : "The next older exchange is too large for this compaction profile. Choose a larger profile or keep using transcript retrieval; no text was removed.");
                    coveredIds = priorIds.Concat(chosen.Select(m => m.Id)).Distinct().ToArray();
                    originalMessages = (await db.Messages.AsNoTracking().Where(m => m.ConversationId == conversationId && coveredIds.Contains(m.Id)).ToListAsync(ct)).ToArray();
                    inputRevision = Revision(originalMessages);
                    input = new(workspace.Instructions, existing?.Content ?? "", chosen.Select(m => new CompactionTurn(m.Id, m.Role, m.Content)).ToArray(),
                        [], Math.Min(65_536, profile.InputTokenBudget));
                    var node = await workspaces.RequireNodeAsync(conversation.ScopeNodeIds[0], ct);
                    await budgets.ReserveCallAsync(node, "conversationSummary", ct);
                    await db.SaveChangesAsync(ct);
                }
                finally { runtime.Writes.Release(); }
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(limits.TimeoutSeconds));
                ConversationCompactionOutput output;
                try
                {
                    if (engine is IConversationCompactor compactor) output = await compactor.CompactAsync(input, timeout.Token);
                    else if (engine.Info.Mode == "demo") output = ConversationCompactionDemo.Create(input);
                    else throw AtlasProblem.Conflict("The selected provider does not implement conversation compaction. No transcript was changed.");
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new AtlasProblem(504, "Conversation summary timed out", "The model did not finish within the configured time budget. The complete transcript was retained; no automatic retry was made.");
                }
                timeout.Token.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(output.Content) || output.Content.Length > 16_000
                    || output.CoveredMessageIds is null || !output.CoveredMessageIds.Order().SequenceEqual(input.Turns.Select(t => t.Id).Order()))
                    throw new AtlasProblem(502, "Invalid conversation summary", "The model did not return a complete bounded summary of the supplied turns. The original conversation was retained; no retry was made.");
                await runtime.Writes.WaitAsync(ct);
                try
                {
                    await db.Entry(conversation).ReloadAsync(ct);
                    await conversations.RequireAsync(conversationId, ct);
                    var workspace = await workspaces.RequireAsync(ct);
                    await db.Entry(workspace).ReloadAsync(ct);
                    if (workspace.ArchivedAt is not null) throw AtlasProblem.Conflict("The workspace was archived during compaction. The late result was discarded.");
                    var nodes = await db.Nodes.AsNoTracking().Where(n => n.WorkspaceId == workspace.Id && n.ArchivedAt == null).ToListAsync(ct);
                    var allowed = conversation.ScopeNodeIds.SelectMany(root => ContextBuilder.Descendants(nodes, root)).Select(n => n.Id).ToHashSet();
                    var current = await db.Messages.AsNoTracking().Where(m => m.ConversationId == conversationId && coveredIds.Contains(m.Id)).ToListAsync(ct);
                    if (ScopeKey(conversation, allowed) != scopeKey || current.Count != originalMessages.Length || Revision(current) != inputRevision
                        || workspace.Instructions != input.Instructions)
                        throw AtlasProblem.Conflict("The conversation or scope changed during compaction. The stale summary was discarded and no automatic retry was made.");
                    var saved = await db.Set<ConversationMemory>().SingleOrDefaultAsync(m => m.ConversationId == conversationId, ct);
                    if (saved is null) { saved = new() { ConversationId = conversationId, WorkspaceId = workspace.Id }; db.Add(saved); }
                    saved.Content = output.Content; saved.CoveredMessageIdsJson = JsonSerializer.Serialize(coveredIds);
                    saved.Revision = inputRevision; saved.ScopeKey = scopeKey; saved.InstructionsHash = ContextPolicy.Hash(input.Instructions); saved.CreatedAt = DateTime.UtcNow;
                    saved.Provider = expectedProvider.Mode; saved.Model = expectedProvider.Model;
                    saved.InputTokens = output.Usage?.InputTokens; saved.OutputTokens = output.Usage?.OutputTokens;
                    await db.SaveChangesAsync(ct);
                    return new { Status = "completed", Summary = View(saved), output.Usage };
                }
                finally { runtime.Writes.Release(); }
            }
            finally { runtime.Executions.Release(); }
        }
        finally { gate.Release(); }
    }
    private static ConversationMemoryView View(ConversationMemory memory) => new("fresh", memory.Content, memory.CoveredIds().Length,
        memory.CreatedAt, memory.Provider, memory.Model, "AI-derived conversation memory, not research evidence. Original turns remain available and are never deleted.");
}

internal static class ConversationCompactionDemo
{
    public static ConversationCompactionOutput Create(ConversationCompactionInput input)
    {
        var selected = input.Turns.Where(t => t.Role == "user").Select(t => $"- User [{t.Id}]: {WorkflowService.Bound(t.Content, 500)}");
        return new("Illustrative local conversation memory; no AI provider was called. This demo is an excerpt index, not an evidence-backed synthesis.\n"
            + WorkflowService.Bound(input.PreviousSummary, 2000) + "\n" + string.Join("\n", selected.Take(12)), input.Turns.Select(t => t.Id).ToArray(), new(0, 0, 0));
    }
}
