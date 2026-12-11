using Atlas.Api.Campaigns;
using Atlas.Api.Data;
using Atlas.Api.Research;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Api.Knowledge;

/// <summary>Revalidates every lookup against current owner/grant scope. Separate EF scopes keep
/// model callbacks outside the application request's tracked write transaction.</summary>
public sealed class KnowledgeSessionFactory(IServiceScopeFactory scopes, WorkRuntime runtime, ResearchLimits limits)
{
    public async Task<ReadOnlyKnowledgeSession> ForConversationAsync(Conversation conversation, ScopeContext context, CancellationToken ct,
        ChatMessage? currentQuestion = null)
    {
        var roots = conversation.ScopeNodeIds.ToArray(); var initialIds = context.NodeIds.ToHashSet();
        var workspaceId = conversation.WorkspaceId; var conversationId = conversation.Id;
        var maximum = await AvailableRequestsAsync(roots[0], 2, ct);
        return new(async (tool, args, token) =>
        {
            using var scope = scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            await runtime.Writes.WaitAsync(token);
            try
            {
                var current = await db.Conversations.AsNoTracking().FirstOrDefaultAsync(c => c.Id == conversationId && c.WorkspaceId == workspaceId && c.ArchivedAt == null, token)
                    ?? throw AtlasProblem.NotFound("Active conversation");
                if (!current.ScopeNodeIds.SequenceEqual(roots)) throw AtlasProblem.Conflict("Conversation scope changed; send the question again in the new scope.");
                var nodes = await db.Nodes.AsNoTracking().Where(n => n.WorkspaceId == workspaceId && n.ArchivedAt == null).ToListAsync(token);
                var allowed = roots.SelectMany(root => ContextBuilder.Descendants(nodes, root)).Select(n => n.Id).ToHashSet();
                // Related nodes were explicitly included in the initial context. Recheck their live links,
                // and do not implicitly grant their descendants or any newly discovered related scope.
                var main = allowed.ToArray();
                var links = await db.NodeRelations.AsNoTracking().Where(r => r.WorkspaceId == workspaceId && r.ArchivedAt == null
                    && (main.Contains(r.FromNodeId) || main.Contains(r.ToNodeId))).ToListAsync(token);
                allowed.UnionWith(links.SelectMany(r => new[] { r.FromNodeId, r.ToNodeId }).Where(initialIds.Contains));
                allowed.IntersectWith(initialIds);
                return await scope.ServiceProvider.GetRequiredService<KnowledgeReader>().ReadAsync(workspaceId, allowed, roots, tool, args, token, conversationId, currentQuestion);
            }
            finally { runtime.Writes.Release(); }
        }, async token =>
        {
            using var scope = scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            await runtime.Writes.WaitAsync(token);
            try
            {
                var current = await db.Conversations.AsNoTracking().FirstOrDefaultAsync(c => c.Id == conversationId && c.WorkspaceId == workspaceId && c.ArchivedAt == null, token);
                if (current is null || !current.ScopeNodeIds.SequenceEqual(roots)) throw AtlasProblem.Conflict("Conversation scope changed before the next model call.");
                var node = await db.Nodes.SingleOrDefaultAsync(n => n.Id == roots[0] && n.WorkspaceId == workspaceId && n.ArchivedAt == null, token)
                    ?? throw AtlasProblem.NotFound("Active research scope");
                await scope.ServiceProvider.GetRequiredService<BudgetService>().ReserveCallAsync(node, "chatContextLookup", token);
                await db.SaveChangesAsync(token);
            }
            finally { runtime.Writes.Release(); }
        }, maximum, characterBudget: 12000);
    }

    public async Task<ReadOnlyKnowledgeSession> ForCampaignAsync(ResearchCampaign campaign, CampaignTask? task,
        ScopeContext context, CancellationToken ct, string? operationId = null, string? initialInvocationId = null)
    {
        var operation = operationId ?? campaign.LeaseId ?? task?.Id ?? Guid.NewGuid().ToString();
        var invocationIds = new List<string> { initialInvocationId ?? operation };
        var root = task?.NodeId ?? campaign.ScopeNodeId; var initialIds = context.NodeIds.ToHashSet();
        var maximumExtra = Math.Max(0, campaign.MaxModelCalls - campaign.ModelCallsUsed - (task is null ? 0 : 1));
        if (task is not null) maximumExtra = Math.Min(maximumExtra, Math.Max(0, campaign.MaxResearchCalls - campaign.ResearchCallsUsed));
        var maximum = await AvailableRequestsAsync(root, Math.Min(2, maximumExtra), ct);
        return new(async (tool, args, token) =>
        {
            using var scope = scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            await runtime.Writes.WaitAsync(token);
            try
            {
                await RequireCampaignAsync(db, campaign, task, token);
                var nodes = await db.Nodes.AsNoTracking().Where(n => n.WorkspaceId == campaign.WorkspaceId && n.ArchivedAt == null).ToListAsync(token);
                var allowed = ContextBuilder.Descendants(nodes, root).Where(n => initialIds.Contains(n.Id)).Select(n => n.Id).ToArray();
                return await scope.ServiceProvider.GetRequiredService<KnowledgeReader>().ReadAsync(campaign.WorkspaceId, allowed, [root], tool, args, token);
            }
            finally { runtime.Writes.Release(); }
        }, async token =>
        {
            using var scope = scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            await runtime.Writes.WaitAsync(token);
            try
            {
                var current = await RequireCampaignAsync(db, campaign, task, token);
                await CampaignExecutionPolicy.ApplyUnderGateAsync(db, current, scope.ServiceProvider.GetRequiredService<Atlas.Api.Settings.GlobalSettingsStore>(), token);
                if (current.ModelCallsUsed >= current.MaxModelCalls - (task is null ? 0 : 1))
                    throw AtlasProblem.Conflict("The campaign model allowance cannot cover another context lookup. No further call was made.");
                if (task is not null && current.ResearchCallsUsed >= current.MaxResearchCalls)
                    throw AtlasProblem.Conflict("The campaign research-call allowance cannot cover another research-enabled request. No further call was made.");
                var node = await db.Nodes.SingleAsync(n => n.Id == root && n.WorkspaceId == campaign.WorkspaceId && n.ArchivedAt == null, token);
                await scope.ServiceProvider.GetRequiredService<BudgetService>().ReserveCallAsync(node, "campaignContextLookup", token);
                current.ModelCallsUsed++; current.UpdatedAt = DateTime.UtcNow;
                if (task is not null) current.ResearchCallsUsed++;
                var invocation = CampaignAccountingLedger.Reserve(db, current, operation,
                    task is not null ? "investigation" : campaign.Phase == "planning" ? "planning" : "synthesis", "evidenceLookup", task?.Id);
                invocationIds.Add(invocation.Id);
                db.Set<CampaignEvent>().Add(new() { CampaignId = current.Id, ObjectiveVersion = current.Version,
                    TaskId = task?.Id, Kind = "contextLookup", Summary = task is null
                        ? "One additional model call reserved to inspect scoped saved evidence. No new research area was authorized."
                        : "One additional model and research-enabled call reserved within the approved task. No new research area was authorized." });
                await db.SaveChangesAsync(token);
            }
            finally { runtime.Writes.Release(); }
        }, maximum, characterBudget: 12000, observeInvocation: async (observation, token) =>
        {
            // Provider observations number dispatches from one; reservations are stored in a zero-based list.
            if (observation.Ordinal <= 0 || observation.Ordinal > invocationIds.Count) throw new InvalidOperationException("An unreserved campaign model invocation was attempted.");
            var invocationIndex = observation.Ordinal - 1;
            using var scope = scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            await runtime.Writes.WaitAsync(token);
            try
            {
                // Even a cancelled campaign can receive a provider usage receipt. Record the cost
                // without applying its research output or reopening the campaign.
                await CampaignAccountingLedger.ObserveUnderGateAsync(db, invocationIds[invocationIndex], observation, token);
                await db.SaveChangesAsync(token);
            }
            finally { runtime.Writes.Release(); }
        });
    }

    private async Task<int> AvailableRequestsAsync(string nodeId, int maximumExtra, CancellationToken ct)
    {
        using var scope = scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        var node = await db.Nodes.AsNoTracking().SingleAsync(n => n.Id == nodeId, ct);
        var root = await scope.ServiceProvider.GetRequiredService<BudgetService>().RootAsync(node, ct);
        var used = await db.Calls.CountAsync(c => c.BudgetRootId == root, ct);
        return 1 + Math.Min(maximumExtra, Math.Max(0, limits.MaxModelCallsPerRootTopic - used));
    }

    private static async Task<ResearchCampaign> RequireCampaignAsync(AtlasDb db, ResearchCampaign original, CampaignTask? task, CancellationToken ct)
    {
        var current = await db.Set<ResearchCampaign>().SingleOrDefaultAsync(c => c.Id == original.Id && c.WorkspaceId == original.WorkspaceId
            && c.Version == original.Version && c.Provider == original.Provider && c.Model == original.Model
            && (c.Status == "running" || task != null && c.Status == "queued")
            && (task != null || c.LeaseId == original.LeaseId), ct)
            ?? throw AtlasProblem.Conflict("The campaign was paused, redirected or completed before this lookup.");
        if (task is not null && !await db.Set<CampaignTask>().AnyAsync(t => t.Id == task.Id && t.CampaignId == current.Id
            && t.ObjectiveVersion == current.Version && t.Status == "running" && t.StartedAt == task.StartedAt, ct))
            throw AtlasProblem.Conflict("The research task is no longer active.");
        return current;
    }
}
