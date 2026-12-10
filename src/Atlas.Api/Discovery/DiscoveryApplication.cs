using Atlas.Api.Campaigns;
using Atlas.Api.Conversations;
using Atlas.Api.Data;
using Atlas.Api.Providers;
using Atlas.Api.Research;
using Atlas.Api.Settings;
using Atlas.Api.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Api.Discovery;

/// <summary>Explicit conversation actions promote orientation to a labeled note or
/// authorize one research area. The provider and read-only tools cannot call this path.</summary>
public sealed class DiscoveryApplication(AtlasDb db, WorkRuntime runtime, ConversationApplication conversations,
    WorkspaceScope workspaces, BudgetService budgets, CampaignApplication campaigns, GlobalSettingsStore settings, IResearchEngine engine)
{
    public async Task<DiscoveryActionResult> SaveAsync(string conversationId, string messageId, string conceptId,
        DiscoveryActionRequest request, CancellationToken ct)
    {
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var selected = await SelectAsync(conversationId, messageId, conceptId, request, ct);
            if (selected.Concept.Saved is { } prior)
            {
                RequireSameTarget(request, prior.NodeId);
                if (!selected.Allowed.Contains(prior.NodeId) || !await db.Findings.AnyAsync(f => f.Id == prior.FindingId && f.NodeId == prior.NodeId, ct))
                    throw AtlasProblem.Conflict("The previously saved note is no longer available in this scope. Review its original destination before saving again.");
                Apply(selected, selected.Concept);
                await db.SaveChangesAsync(ct);
                return new(selected.Message, selected.Concept, true, prior.NodeId, prior.FindingId);
            }
            var sourceIds = new List<string>(selected.Concept.SavedSourceIds);
            var existing = await db.Sources.Where(s => s.NodeId == selected.Target.Id && s.Origin == "conversation-web").ToListAsync(ct);
            foreach (var source in selected.Origin.Discovery!.Sources.Where(s => selected.Concept.SourceIds.Contains(s.Id)))
            {
                var normalized = ResponsesChatClient.NormalizeUrl(source.Url);
                var saved = existing.FirstOrDefault(s => ResponsesChatClient.NormalizeUrl(s.Url) == normalized && s.Excerpt == source.Excerpt);
                if (saved is null)
                {
                    saved = new Source { NodeId = selected.Target.Id, Title = source.Title, Url = source.Url, Excerpt = source.Excerpt,
                        Origin = "conversation-web", RetrievedAt = source.RetrievedAt };
                    db.Sources.Add(saved); existing.Add(saved);
                }
                sourceIds.Add(saved.Id);
            }
            var note = new Finding
            {
                NodeId = selected.Target.Id, Kind = "note", Confidence = "low", SourceIds = sourceIds.Distinct().ToArray(),
                Text = $"Conversation orientation — not an independently verified finding.\n\n{selected.Concept.Title}\n\n{selected.Concept.Explanation}\n\n"
                    + $"Relevance: {selected.Concept.WhyItMatters}\nOpen question: {selected.Concept.Question}\n\n"
                    + $"Provenance: conversation {selected.Origin.ConversationId}, message {selected.Origin.Id}, concept {selected.Concept.Id}. "
                    + (sourceIds.Count == 0 ? "General AI explanation; no supporting source was supplied." : "Sources are preserved for checking the assistant's synthesis; saving does not independently verify the claims.")
            };
            db.Findings.Add(note); selected.Target.UpdatedAt = DateTime.UtcNow;
            var concept = selected.Concept with { Saved = new(selected.Target.Id, note.Id, note.SourceIds, DateTime.UtcNow) };
            Apply(selected, concept);
            Receipt(selected, $"Saved “{concept.Title}” under “{selected.Target.Title}” as a low-confidence conversation note with its original provenance. It remains separate from verified research findings.");
            await db.SaveChangesAsync(ct);
            return new(selected.Message, concept, false, selected.Target.Id, note.Id);
        }
        finally { runtime.Writes.Release(); }
    }

    public async Task<DiscoveryActionResult> InvestigateAsync(string conversationId, string messageId, string conceptId,
        DiscoveryActionRequest request, CancellationToken ct)
    {
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var selected = await SelectAsync(conversationId, messageId, conceptId, request, ct);
            if (selected.Concept.Investigation is { } prior)
            {
                // A default invocation always refers to this exact saved action, even
                // when its first execution created a new conceptual child topic.
                RequireSameTarget(request, prior.NodeId);
                if (!selected.Allowed.Contains(prior.NodeId) || !await db.Set<ResearchCampaign>().AnyAsync(c => c.Id == prior.CampaignId && c.WorkspaceId == selected.Conversation.WorkspaceId, ct))
                    throw AtlasProblem.Conflict("The original investigation is no longer available in this conversation's scope.");
                Apply(selected, selected.Concept); await db.SaveChangesAsync(ct);
                return new(selected.Message, selected.Concept, true, prior.NodeId, CampaignId: prior.CampaignId, TaskId: prior.TaskId);
            }
            var target = selected.Target;
            var needsTopic = request.NodeId is null && selected.Concept.RelatedNodeId is null;
            if (needsTopic)
            {
                var matches = selected.Nodes.Where(n => selected.Allowed.Contains(n.Id) && n.Kind != "workspace"
                    && string.Equals(n.Title.Trim(), selected.Concept.Title.Trim(), StringComparison.OrdinalIgnoreCase)).ToArray();
                if (matches.Length == 1) { target = matches[0]; needsTopic = false; }
            }
            var existing = await ExistingCampaignAsync(selected, target, needsTopic && request.NodeId is null, ct);
            var campaign = existing.Campaign; target = existing.Target;
            if (needsTopic) await budgets.CheckNewNodeAsync(target, ct);
            var existingCampaign = campaign is not null;
            campaign ??= await campaigns.StageCreateUnderGateAsync(new(selected.Conversation.Id, target.Id,
                selected.Concept.Question, RequestId: "discovery:" + selected.Origin.Id + ":" + selected.Concept.Id), ct, fromChat: true, addObjectiveMessage: false);
            if (!existingCampaign)
            {
                var requested = db.Set<CampaignEvent>().Local.FirstOrDefault(e => e.CampaignId == campaign.Id && e.Kind == "requested");
                if (requested is not null)
                    requested.Summary = "The owner selected one conceptual investigation in chat. Atlas will reuse relevant saved evidence and investigate within this approved area.";
            }
            if (needsTopic)
            {
                target = AtlasApplication.NewNode(target, selected.Concept.Title, selected.Concept.Question);
                db.Nodes.Add(target);
                var workspace = await workspaces.RequireAsync(ct); workspace.StructureVersion++;
            }
            var area = new CampaignScope
            {
                CampaignId = campaign.Id, ObjectiveVersion = campaign.Version, NodeId = target.Id,
                Title = selected.Concept.Title, Description = selected.Concept.Explanation, Question = selected.Concept.Question,
                Boundaries = $"The owner selected this concept from chat: {selected.Concept.Title}. Investigate this question and necessary supporting details; ask before entering a substantially different area.",
                ExpectedOutcome = selected.Concept.WhyItMatters, TaskQuestions = [selected.Concept.Question],
                Status = "approved", DecidedAt = DateTime.UtcNow, MaxTasks = campaign.MaxTasks
            };
            db.Add(area);
            var task = campaigns.StageTask(campaign, area, selected.Concept.Question);
            // A running synthesis keeps its lease; its existing newly-approved-work
            // check will prioritize this task before drawing a conclusion. A paused
            // campaign stays paused until its separate explicit Resume action.
            if (campaign.LeaseId is null) campaign.Phase = "researching";
            if (campaign.Status is not ("paused" or "running")) campaign.Status = "queued";
            campaign.CompletedAt = null;
            if (campaign.Status != "paused") campaign.Error = null;
            campaign.UpdatedAt = DateTime.UtcNow;
            campaigns.Event(campaign, "discoveryAuthorized", $"The owner selected one investigation from conversation {selected.Origin.ConversationId}, message {selected.Origin.Id}: {selected.Concept.Title}. Its area is approved; no other area was authorized.", area.Id, task.Id);
            var concept = selected.Concept with { RelatedNodeId = target.Id,
                Investigation = new(campaign.Id, target.Id, task.Id, DateTime.UtcNow) };
            Apply(selected, concept);
            Receipt(selected, $"Queued the selected investigation “{concept.Title}” under “{target.Title}”. This one area is approved. "
                + (existingCampaign ? "It remains part of the existing research objective; its direction, milestone and earlier approvals are preserved. " : "")
                + (campaign.Status == "paused" ? "The campaign remains paused. Resume it when you want the queued work to run." : "Findings and the next useful decision will return here; a substantially different area still needs approval."), area.Id);
            await db.SaveChangesAsync(ct);
            return new(selected.Message, concept, false, target.Id, CampaignId: campaign.Id, TaskId: task.Id);
        }
        finally { runtime.Writes.Release(); }
    }

    private sealed record Selection(Conversation Conversation, ChatMessage Message, ChatMessage Origin,
        DiscoveredConcept Concept, ResearchNode Target, List<ResearchNode> Nodes, HashSet<string> Allowed);

    private async Task<(ResearchCampaign? Campaign, ResearchNode Target)> ExistingCampaignAsync(Selection selected, ResearchNode target,
        bool defaultParent, CancellationToken ct)
    {
        var links = db.Set<CampaignConversationLink>().Where(l => l.ConversationId == selected.Conversation.Id).Select(l => l.CampaignId);
        var discussions = db.Set<CampaignScope>().Where(a => a.DiscussionConversationId == selected.Conversation.Id).Select(a => a.CampaignId);
        var relevant = await db.Set<ResearchCampaign>().Where(c => c.WorkspaceId == selected.Conversation.WorkspaceId
            && (c.ConversationId == selected.Conversation.Id || links.Contains(c.Id) || discussions.Contains(c.Id))
            && c.Status != "concluded" && c.Status != "cancelled").ToListAsync(ct);
        if (relevant.Count > 1)
            throw AtlasProblem.Conflict("This chat follows more than one unfinished research objective. Open an explicit side discussion for the intended question before investigating this concept.");
        var campaign = relevant.SingleOrDefault();
        if (campaign is null) return (null, target);
        if (!ContextBuilder.Descendants(selected.Nodes, campaign.ScopeNodeId).Any(n => n.Id == target.Id))
        {
            // A workspace-wide chat may follow a narrower campaign. An unmatched
            // concept defaults beneath that goal, rather than creating a new root.
            if (defaultParent && selected.Allowed.Contains(campaign.ScopeNodeId))
                target = selected.Nodes.Single(n => n.Id == campaign.ScopeNodeId);
            else throw AtlasProblem.Conflict("This concept is outside the existing research objective's scope. Open a side discussion with the intended scope to start a separate investigation, or explicitly redirect the current research.");
        }
        await CampaignExecutionPolicy.ApplyUnderGateAsync(db, campaign, settings, ct);
        if (!CampaignApplication.HasBudget(campaign) || campaign.ModelCallsUsed >= campaign.MaxModelCalls - 1
            || campaign.ResearchCallsUsed >= campaign.MaxResearchCalls
            || await db.Set<CampaignTask>().CountAsync(t => t.CampaignId == campaign.Id, ct) >= campaign.MaxTasks)
            throw AtlasProblem.Conflict("The existing research has reached an authorized limit. Review global Settings and resume that campaign before adding another investigation.");
        if (!engine.Info.Configured || campaign.Provider != engine.Info.Mode || campaign.Model != engine.Info.Model)
            throw AtlasProblem.Conflict("Reconnect the existing research campaign's original provider and model before adding this investigation.");
        return (campaign, target);
    }

    private async Task<Selection> SelectAsync(string conversationId, string messageId, string conceptId,
        DiscoveryActionRequest request, CancellationToken ct)
    {
        var conversation = await conversations.RequireAsync(conversationId, ct);
        var message = await db.Messages.SingleOrDefaultAsync(m => m.Id == messageId && m.ConversationId == conversationId && m.Role == "assistant" && m.ResponseStatus == "completed", ct)
            ?? throw AtlasProblem.NotFound("Completed discovery answer in this conversation");
        var discovery = message.Discovery ?? throw AtlasProblem.Invalid("This answer has no suggested concepts.");
        if (!discovery.Concepts.Any(c => c.Id == conceptId)) throw AtlasProblem.NotFound("Concept in this answer");
        var originConversation = await db.Conversations.SingleOrDefaultAsync(c => c.Id == discovery.OriginConversationId && c.WorkspaceId == conversation.WorkspaceId && c.ArchivedAt == null, ct)
            ?? throw AtlasProblem.Conflict("The original discovery conversation is unavailable. Restore it before promoting its content.");
        var origin = await db.Messages.SingleOrDefaultAsync(m => m.Id == discovery.OriginMessageId && m.ConversationId == originConversation.Id, ct)
            ?? throw AtlasProblem.NotFound("Original discovery answer");
        var concept = origin.Discovery?.Concepts.SingleOrDefault(c => c.Id == conceptId)
            ?? throw AtlasProblem.NotFound("Original suggested concept");
        var nodes = await db.Nodes.Where(n => n.WorkspaceId == conversation.WorkspaceId && n.ArchivedAt == null).ToListAsync(ct);
        var workspace = await workspaces.RequireAsync(ct);
        var active = ContextBuilder.Descendants(nodes, workspace.RootNodeId).Select(n => n.Id).ToHashSet();
        var allowed = conversation.ScopeNodeIds.SelectMany(id => ContextBuilder.Descendants(nodes, id)).Select(n => n.Id).Where(active.Contains).ToHashSet();
        if (message.ScopeNodeIds.Length == 0 || message.ScopeNodeIds.Any(id => !allowed.Contains(id)))
            throw AtlasProblem.Conflict("This answer used a broader or different research scope. Open it in its original scope before promoting it.");
        var targetId = request.NodeId ?? concept.RelatedNodeId ?? conversation.ScopeNodeIds[0];
        var target = nodes.SingleOrDefault(n => n.Id == targetId && allowed.Contains(n.Id))
            ?? throw AtlasProblem.Invalid("Choose an active destination within this conversation's knowledge scope.");
        var links = await db.EvidenceLinks.Where(l => l.WorkspaceId == workspace.Id && l.ArchivedAt == null && allowed.Contains(l.NodeId)).ToListAsync(ct);
        var linkedFindingIds = links.Where(l => l.FindingId is not null).Select(l => l.FindingId!).ToArray();
        var linkedSourceIds = links.Where(l => l.SourceId is not null).Select(l => l.SourceId!).ToHashSet();
        var linkedFindings = await db.Findings.Where(f => active.Contains(f.NodeId) && (allowed.Contains(f.NodeId) || linkedFindingIds.Contains(f.Id))).ToListAsync(ct);
        linkedSourceIds.UnionWith(linkedFindings.SelectMany(f => f.SourceIds));
        var available = await db.Sources.Where(s => active.Contains(s.NodeId) && (allowed.Contains(s.NodeId) || linkedSourceIds.Contains(s.Id))).Select(s => s.Id).ToListAsync(ct);
        if (concept.SavedSourceIds.Any(id => !available.Contains(id)))
            throw AtlasProblem.Conflict("Some original supporting evidence is no longer available in this scope. Review the original answer before promoting it.");
        return new(conversation, message, origin, concept, target, nodes, allowed);
    }

    private static void RequireSameTarget(DiscoveryActionRequest request, string nodeId)
    {
        if (request.NodeId is not null && request.NodeId != nodeId)
            throw AtlasProblem.Conflict("This concept has already been saved at a different destination. Move or associate the existing note instead of duplicating it.");
    }

    private static void Apply(Selection selected, DiscoveredConcept concept)
    {
        selected.Origin.Discovery = selected.Origin.Discovery! with
        { Concepts = selected.Origin.Discovery!.Concepts.Select(c => c.Id == concept.Id ? concept : c).ToArray() };
        if (selected.Message.Id != selected.Origin.Id)
            selected.Message.Discovery = selected.Message.Discovery! with
            { Concepts = selected.Message.Discovery!.Concepts.Select(c => c.Id == concept.Id ? concept : c).ToArray() };
        selected.Conversation.UpdatedAt = DateTime.UtcNow;
    }

    private void Receipt(Selection selected, string text, string? areaId = null) => db.Messages.Add(new ChatMessage
    {
        ConversationId = selected.Conversation.Id, NodeId = selected.Conversation.ScopeNodeIds[0], ScopeNodeIds = selected.Message.ScopeNodeIds,
        Role = "assistant", Content = text,
        CampaignScopeIds = areaId is null ? [] : [areaId]
    });
}
