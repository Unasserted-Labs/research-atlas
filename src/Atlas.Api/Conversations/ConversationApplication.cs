using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Atlas.Api.Campaigns;
using Atlas.Api.Context;
using Atlas.Api.Data;
using Atlas.Api.Research;
using Atlas.Api.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Api.Conversations;

public sealed partial class ConversationApplication(AtlasDb db, WorkspaceScope selection, WorkRuntime runtime,
    ContextBuilder contexts, ResearchLimits limits, ContextPolicy contextPolicy)
{
    public async Task<Conversation> RequireAsync(string id, CancellationToken ct, bool allowArchived = false)
    {
        var workspace = await selection.RequireAsync(ct, allowArchived);
        var conversation = await db.Conversations.FirstOrDefaultAsync(c => c.Id == id && c.WorkspaceId == workspace.Id, ct)
            ?? throw AtlasProblem.NotFound("Conversation");
        if (!allowArchived && conversation.ArchivedAt is not null) throw AtlasProblem.Conflict("Restore this conversation before continuing it.");
        return conversation;
    }

    public async Task<IReadOnlyList<Conversation>> ListAsync(bool includeArchived, CancellationToken ct)
    {
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var workspace = await selection.RequireAsync(ct, true);
            await ConversationStore.BackfillAsync(db, ct); await db.SaveChangesAsync(ct);
            return await db.Conversations.AsNoTracking().Where(c => c.WorkspaceId == workspace.Id && (includeArchived || c.ArchivedAt == null))
                .OrderByDescending(c => c.UpdatedAt).ThenBy(c => c.Id).ToListAsync(ct);
        }
        finally { runtime.Writes.Release(); }
    }

    public async Task<Conversation> CreateAsync(CreateConversationRequest request, CancellationToken ct)
    {
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var workspace = await selection.RequireAsync(ct);
            if (await db.Conversations.CountAsync(c => c.WorkspaceId == workspace.Id, ct) >= 10000)
                throw AtlasProblem.Conflict("This workspace has reached its 10,000-conversation storage limit.");
            var mode = Mode(request.Mode);
            Proposal? proposal = null;
            if (request.ProposalId is not null)
            {
                proposal = await db.Proposals.FirstOrDefaultAsync(p => p.Id == request.ProposalId, ct) ?? throw AtlasProblem.NotFound("Research proposal");
                await selection.RequireNodeAsync(proposal.ParentNodeId, ct);
                if (mode != "ask") throw AtlasProblem.Invalid("Proposal discussions use Ask mode. Discussing a proposal cannot authorize work.");
            }
            var roots = await ValidateScopeAsync(request.ScopeNodeIds ?? [proposal?.ParentNodeId ?? workspace.RootNodeId], ct);
            if (proposal is not null && !await ContainsAsync(roots, proposal.ParentNodeId, ct))
                throw AtlasProblem.Invalid("The proposal must be inside this conversation's knowledge scope.");
            if (proposal is not null)
            {
                var prior = await db.Conversations.FirstOrDefaultAsync(c => c.WorkspaceId == workspace.Id && c.ProposalId == proposal.Id && c.ArchivedAt == null, ct);
                if (prior is not null) return prior;
            }
            var conversation = new Conversation
            {
                WorkspaceId = workspace.Id, Mode = mode, ScopeNodeIds = roots, ProposalId = proposal?.Id, ContextProfile = contextPolicy.RequireProfile(request.ContextProfile).Id,
                Title = InputRules.Text(request.Title ?? (proposal is null ? "New chat" : "Discuss: " + proposal.Title), "Conversation title", 200)
            };
            if (proposal?.OriginConversationId is { } origin)
            {
                var parent = await db.Conversations.AsNoTracking().FirstOrDefaultAsync(c => c.Id == origin && c.WorkspaceId == workspace.Id && c.ArchivedAt == null, ct);
                if (parent is not null && roots.All((await ConversationBranchRules.ScopeAsync(db, parent, ct)).Contains))
                    await ConversationBranchRules.AttachAsync(db, conversation, parent.Id, proposal.OriginMessageId, ct);
            }
            db.Conversations.Add(conversation); await db.SaveChangesAsync(ct); return conversation;
        }
        finally { runtime.Writes.Release(); }
    }

    public async Task<Conversation> UpdateAsync(string id, UpdateConversationRequest request, CancellationToken ct)
    {
        await runtime.Writes.WaitAsync(ct);
        try
        {
                var conversation = await RequireAsync(id, ct, true);
                await selection.RequireAsync(ct);
                if (request.ScopeNodeIds is not null || request.Mode is not null || request.Archived == true || request.ContextProfile is not null)
                    await ConversationExecutionApplication.EnsureIdleUnderGateAsync(db, id, ct);
                await ConversationCampaignContext.GuardChangesAsync(db, conversation, request.ScopeNodeIds, request.Archived == true, ct);
                if (request.ContextProfile is not null) conversation.ContextProfile = contextPolicy.RequireProfile(request.ContextProfile).Id;
                if (request.Title is not null) conversation.Title = InputRules.Text(request.Title, "Conversation title", 200);
                if (request.Mode is not null)
                {
                    var mode = Mode(request.Mode);
                    if (conversation.ProposalId is not null && mode != "ask") throw AtlasProblem.Invalid("Proposal discussions stay in Ask mode; start a separate research conversation to request work.");
                    conversation.Mode = mode;
                }
                if (request.ScopeNodeIds is not null)
                {
                    if (conversation.LegacyNodeId is not null && !request.ScopeNodeIds.SequenceEqual(new[] { conversation.LegacyNodeId }))
                        throw AtlasProblem.Invalid("The preserved topic conversation keeps its original scope. Start a new chat to choose another scope.");
                    var roots = await ValidateScopeAsync(request.ScopeNodeIds, ct);
                    if (conversation.ProposalId is not null)
                    {
                        var proposal = await db.Proposals.SingleAsync(p => p.Id == conversation.ProposalId, ct);
                        if (!await ContainsAsync(roots, proposal.ParentNodeId, ct)) throw AtlasProblem.Invalid("Keep this proposal inside the discussion's scope.");
                    }
                    conversation.ScopeNodeIds = roots;
                    if (conversation.ParentConversationId is not null)
                        await ConversationBranchRules.AttachAsync(db, conversation, conversation.ParentConversationId, conversation.OriginMessageId, ct);
                }
                if (request.Archived.HasValue) conversation.ArchivedAt = request.Archived.Value ? DateTime.UtcNow : null;
                conversation.UpdatedAt = DateTime.UtcNow; await db.SaveChangesAsync(ct); return conversation;
        }
        finally { runtime.Writes.Release(); }
    }

    public async Task<string[]> ValidateScopeAsync(string[]? requested, CancellationToken ct)
    {
        if (requested is null || requested.Length is < 1 or > 8 || requested.Any(string.IsNullOrWhiteSpace))
            throw AtlasProblem.Invalid("Choose one to eight knowledge scopes for this conversation.");
        var roots = requested.Distinct().ToArray();
        foreach (var root in roots) await selection.RequireNodeAsync(root, ct);
        return roots;
    }

    public async Task<bool> ContainsAsync(string[] roots, string nodeId, CancellationToken ct)
    {
        var workspace = await selection.RequireAsync(ct);
        var nodes = await db.Nodes.AsNoTracking().Where(n => n.WorkspaceId == workspace.Id && n.ArchivedAt == null).ToListAsync(ct);
        return roots.SelectMany(root => ContextBuilder.Descendants(nodes, root)).Any(n => n.Id == nodeId);
    }

    public async Task<ScopeContext> BuildContextAsync(Conversation conversation, bool includeRelated, CancellationToken ct, string question = "", int? characterBudget = null)
    {
        var contextBudget = Math.Clamp(characterBudget ?? limits.ContextCharacters, 256, 200000);
        await ValidateScopeAsync(conversation.ScopeNodeIds, ct);
        var portions = new List<ScopeContext> { await contexts.BuildForScopesAsync(conversation.ScopeNodeIds, question, ct, includeRelated, contextBudget) };
        var budget = Math.Max(256, contextBudget / portions.Count);
        var text = new StringBuilder(); var truncated = portions.Any(p => p.Truncated);
        foreach (var portion in portions)
        {
            if (portion.Text.Length > budget) truncated = true;
            text.AppendLine(portion.Text.Length <= budget ? portion.Text : portion.Text[..budget]);
        }
        // Approval references are authoritative local data. The model may quote only
        // IDs supplied here; choosing a reference never changes its status.
        var ids = portions.SelectMany(p => p.NodeIds).Distinct().ToArray();
        var campaign = await ConversationCampaignContext.BuildAsync(db, conversation, ids, Math.Min(16000, contextBudget / 2), ct);
        truncated |= campaign.Truncated;
        var proposed = await db.Proposals.AsNoTracking().Where(p => ids.Contains(p.ParentNodeId)
                && (p.Status == "pending" || p.Status == "deferred" || p.Id == conversation.ProposalId))
            .OrderBy(p => p.Id == conversation.ProposalId ? 0 : 1).ThenBy(p => p.Priority).ThenBy(p => p.CreatedAt).Take(21).ToListAsync(ct);
        if (proposed.Count > 20) truncated = true;
        var approvalText = new StringBuilder();
        foreach (var proposal in proposed.Take(20))
            approvalText.AppendLine($"APPROVAL [{proposal.Id}] {proposal.Title}\nStatus: {proposal.Status}; requested at {proposal.ReviewRequestedAt ?? proposal.CreatedAt:O}; priority {proposal.Priority}\nConcept: {WorkflowService.Bound(proposal.TopicExplanation, 400)}\nRelevance: {WorkflowService.Bound(proposal.ParentRelevance, 400)}\nQuestion: {WorkflowService.Bound(proposal.Question, 600)}\nWhy: {WorkflowService.Bound(proposal.Rationale, 600)}\nEvidence gap: {WorkflowService.Bound(proposal.EvidenceGap, 400)}\nExpected outcome: {WorkflowService.Bound(proposal.ExpectedOutcome, 400)}");
        // Give actionable approval metadata a bounded, dedicated slice of context.
        var approval = approvalText.ToString();
        var approvalBudget = contextBudget / (campaign.Text.Length == 0 ? 3 : 6);
        if (approval.Length > approvalBudget) { approval = approval[..approvalBudget]; truncated = true; }
        var evidenceBudget = Math.Max(0, contextBudget - approval.Length - campaign.Text.Length - 160);
        if (text.Length > evidenceBudget)
        {
            // Rebuild within the reserved allowance: cutting a rendered string could expose a
            // citation ID without its complete source record or sever a finding from its sources.
            var bounded = await contexts.BuildForScopesAsync(conversation.ScopeNodeIds, question, ct, includeRelated, evidenceBudget);
            portions = [bounded]; text.Clear().Append(bounded.Text); truncated = true;
        }
        text.AppendLine().Append(approval).AppendLine().Append(campaign.Text);
        if (truncated) text.AppendLine("[Context is bounded; omitted evidence or approvals may exist. Do not claim exhaustive coverage.]");
        var result = text.ToString();
        var allowedSources = portions.SelectMany(p => p.AllowedSourceIds).ToHashSet();
        var cited = Regex.Matches(result, @"SOURCE \[([^\]]+)\]").Select(m => m.Groups[1].Value).Where(allowedSources.Contains).Distinct().ToArray();
        return new(ids, portions.SelectMany(p => p.AncestorIds).Distinct().ToArray(),
            portions.Sum(p => p.FindingCount), portions.Sum(p => p.SourceCount), truncated, result, cited)
            { AllowedCampaignScopeIds = campaign.ScopeIds };
    }

    public async Task<object> ScopeAsync(string id, bool includeRelated, CancellationToken ct)
    {
        var scope = await BuildContextAsync(await RequireAsync(id, ct), includeRelated, ct);
        return new { scope.NodeIds, scope.AncestorIds, scope.FindingCount, scope.SourceCount, scope.Truncated };
    }

    public async Task<IReadOnlyList<ChatMessage>> MessagesAsync(string id, CancellationToken ct)
    {
        await RequireAsync(id, ct, true);
        var messages = await db.Messages.AsNoTracking().Where(m => m.ConversationId == id).OrderBy(m => m.CreatedAt).ThenBy(m => m.Id).ToListAsync(ct);
        var attachments = await db.Set<ChatAttachment>().AsNoTracking().Where(a => a.ConversationId == id).ToListAsync(ct);
        foreach (var message in messages) message.Attachments = attachments.Where(a => a.MessageId == message.Id).Select(a => a.Info()).ToArray();
        return messages;
    }

    public async Task<IReadOnlyList<ResearchActivity>> ActivityAsync(string id, CancellationToken ct)
    {
        await RequireAsync(id, ct, true);
        var rows = await db.ResearchActivities.AsNoTracking().Where(a => a.ConversationId == id)
            .OrderByDescending(a => a.CreatedAt).ThenByDescending(a => a.Id).Take(200).ToListAsync(ct);
        rows.Reverse(); return rows;
    }

    public async Task<IResult> ExportAsync(string id, string? format, CancellationToken ct)
    {
        if (format is not (null or "md" or "markdown" or "json")) throw AtlasProblem.Invalid("Choose Markdown or JSON chat export.");
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var conversation = await RequireAsync(id, ct, true);
            var messages = await db.Messages.AsNoTracking().Where(m => m.ConversationId == id).OrderBy(m => m.CreatedAt).ThenBy(m => m.Id).ToListAsync(ct);
            var activities = await db.ResearchActivities.AsNoTracking().Where(a => a.ConversationId == id).OrderBy(a => a.CreatedAt).ToListAsync(ct);
            var attachments = await db.Set<ChatAttachment>().AsNoTracking().Where(a => a.ConversationId == id).OrderBy(a => a.CreatedAt).ToListAsync(ct);
            var memory = await db.Set<ConversationMemory>().AsNoTracking().SingleOrDefaultAsync(m => m.ConversationId == id, ct);
            var shareReceipts = await db.Set<ConversationShare>().AsNoTracking().Where(s => s.WorkspaceId == conversation.WorkspaceId
                && (s.ChildConversationId == id || s.ParentConversationId == id)).OrderBy(s => s.CreatedAt).ToListAsync(ct);
            foreach (var message in messages) message.Attachments = attachments.Where(a => a.MessageId == message.Id).Select(a => a.Info()).ToArray();
            var nodes = db.Nodes.Where(n => n.WorkspaceId == conversation.WorkspaceId).Select(n => n.Id);
            var sourceIds = messages.SelectMany(m => m.Citations).Concat(activities.SelectMany(a => a.SourceIds)).Distinct().ToArray();
            var proposalIds = messages.SelectMany(m => m.ProposalIds).Concat(activities.SelectMany(a => a.ProposalIds)).Append(conversation.ProposalId ?? "").Distinct().ToArray();
            var sources = await db.Sources.AsNoTracking().Where(s => nodes.Contains(s.NodeId) && sourceIds.Contains(s.Id)).ToListAsync(ct);
            var proposals = await db.Proposals.AsNoTracking().Where(p => nodes.Contains(p.ParentNodeId) && proposalIds.Contains(p.Id)).ToListAsync(ct);
            var campaignScopeIds = messages.SelectMany(m => m.CampaignScopeIds).Distinct().ToArray();
            var campaignScopes = await db.Set<CampaignScope>().AsNoTracking().Where(s => campaignScopeIds.Contains(s.Id)
                && db.Set<ResearchCampaign>().Any(c => c.Id == s.CampaignId && c.WorkspaceId == conversation.WorkspaceId)).ToListAsync(ct);
            var executions = await db.Set<ConversationExecution>().AsNoTracking().Where(e => e.ConversationId == id)
                .OrderBy(e => e.CreatedAt).ThenBy(e => e.AttemptNumber).ToListAsync(ct);
            var exportedAt = DateTime.UtcNow;
            if (format == "json") return Results.File(JsonSerializer.SerializeToUtf8Bytes(new { FormatVersion = 4, ExportedAt = exportedAt, Conversation = conversation, Messages = messages, Executions = executions, Attachments = attachments, ConversationMemory = memory, ShareReceipts = shareReceipts, Activities = activities, Sources = sources, Proposals = proposals, CampaignScopes = campaignScopes }, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true, Converters = { new TranscriptUtcConverter() } }), "application/json", $"atlas-chat-{conversation.Id}.json");
            var markdown = new StringBuilder($"# {conversation.Title.Replace('\n', ' ')}\n\nMode: {conversation.Mode}\n\nExported: {exportedAt:O}\n\n");
            if (conversation.ParentConversationId is not null)
                markdown.AppendLine($"Parent conversation: {conversation.ParentConversationId}\n\nOriginal parent message: {conversation.OriginMessageId ?? "none"}\n");
            foreach (var message in messages)
            {
                markdown.AppendLine($"## {(message.Role == "user" ? "You" : "Atlas")} — {AsUtc(message.CreatedAt):O}\n").AppendLine(message.Content).AppendLine();
                if (message.Role == "user")
                {
                    markdown.AppendLine($"Response status: {message.ResponseStatus}\n");
                    foreach (var execution in executions.Where(e => e.UserMessageId == message.Id))
                    {
                        markdown.AppendLine($"### Response attempt {execution.AttemptNumber}: {execution.Status}\n")
                            .AppendLine($"Started: {(execution.StartedAt is { } started ? AsUtc(started).ToString("O") : "not started")}\n")
                            .AppendLine($"Last activity: {execution.Activity}\n");
                        if (execution.CompletedAt is { } finished) markdown.AppendLine($"Finished: {AsUtc(finished):O}\n");
                        if (execution.Error is not null) markdown.AppendLine($"Failure: {execution.Error}\n");
                        if (execution.FailureStage is not null) markdown.AppendLine($"Failure stage: {execution.FailureStage}\n");
                        if (execution.ProviderResponseId is not null) markdown.AppendLine($"Provider response ID: {execution.ProviderResponseId}\n");
                        if (execution.Usage is { } usage) markdown.AppendLine($"Reported usage: input={usage.InputTokens?.ToString() ?? "unknown"}, output={usage.OutputTokens?.ToString() ?? "unknown"}, searches={usage.SearchCalls?.ToString() ?? "unknown"}.\n");
                        if (execution.Status != "completed" && execution.PartialContent.Length > 0)
                            markdown.AppendLine("#### Saved draft — incomplete and unverified\n").AppendLine(execution.PartialContent).AppendLine();
                    }
                }
                foreach (var attachment in attachments.Where(a => a.MessageId == message.Id))
                    markdown.AppendLine($"### Attached document: {attachment.FileName}\n\nID: {attachment.Id}; SHA-256: {attachment.Sha256}\n\nOriginal text begins below.\n").AppendLine(attachment.Content).AppendLine("\nEnd of original attached document.\n");
                if (message.Citations.Length > 0) markdown.AppendLine("Source IDs: " + string.Join(", ", message.Citations)).AppendLine();
                if (message.ProposalIds.Length > 0) markdown.AppendLine("Proposal IDs: " + string.Join(", ", message.ProposalIds)).AppendLine();
                if (message.CampaignScopeIds.Length > 0) markdown.AppendLine("Campaign area IDs: " + string.Join(", ", message.CampaignScopeIds)).AppendLine();
                if (message.Discovery is { } discovery)
                {
                    markdown.AppendLine("### Conversation discoveries\n\nThese are AI explanations and possible directions, not independently verified findings.\n");
                    markdown.AppendLine($"Original conversation: {discovery.OriginConversationId}; original message: {discovery.OriginMessageId}.\n");
                    foreach (var concept in discovery.Concepts)
                        markdown.AppendLine($"#### {concept.Title}\n\n{concept.Explanation}\n\nWhy it matters: {concept.WhyItMatters}\n\nQuestion: {concept.Question}\n\nEvidence kind: {concept.EvidenceKind}; existing topic: {concept.RelatedNodeId ?? "none"}; conversation source IDs: {string.Join(", ", concept.SourceIds)}; saved source IDs: {string.Join(", ", concept.SavedSourceIds)}.\n");
                    foreach (var source in discovery.Sources)
                        markdown.AppendLine($"- {source.Title}: {source.Url}\n  Conversation source: {source.Id}; provider-observed web result at {AsUtc(source.RetrievedAt):O}. {source.Excerpt}\n");
                    foreach (var notice in discovery.Notices) markdown.AppendLine(notice).AppendLine();
                }
            }
            if (memory is not null) markdown.AppendLine("## Derived conversation memory\n\nThis is an AI-derived recall aid, not research evidence; the original turns above are authoritative. It may be stale after scope changes.\n").AppendLine(memory.Content).AppendLine();
            if (shareReceipts.Count > 0) markdown.AppendLine("## Explicit conversation shares\n");
            foreach (var share in shareReceipts)
                markdown.AppendLine($"- Shared at {AsUtc(share.CreatedAt):O}: original {share.SourceMessageId} in chat {share.ChildConversationId}; saved as {share.ParentMessageId} in parent {share.ParentConversationId}.\n");
            if (activities.Count > 0) markdown.AppendLine("## Research activity\n");
            foreach (var activity in activities) markdown.AppendLine($"### {activity.Kind} — {AsUtc(activity.CreatedAt):O}\n\n{activity.Summary}\n\nResearch run: {activity.JobId ?? "none"}; proposal IDs: {string.Join(", ", activity.ProposalIds)}\n");
            if (sources.Count > 0) markdown.AppendLine("## Sources\n");
            foreach (var source in sources) markdown.AppendLine($"### {source.Title}\n\nID: {source.Id}\n\nURL: {source.Url}\n\nOrigin: {source.Origin}\n\n{source.Excerpt}\n");
            if (proposals.Count > 0) markdown.AppendLine("## Referenced proposals\n");
            foreach (var proposal in proposals) markdown.AppendLine($"### {proposal.Title}\n\nID: {proposal.Id}\n\nStatus at export: {proposal.Status}\n\n{proposal.Question}\n\n{proposal.Rationale}\n");
            if (campaignScopes.Count > 0) markdown.AppendLine("## Referenced campaign areas\n");
            foreach (var area in campaignScopes) markdown.AppendLine($"### {area.Title}\n\nID: {area.Id}\n\nCampaign: {area.CampaignId}\n\nStatus at export: {area.Status}\n\nRequested: {AsUtc(area.CreatedAt):O}\n\n{area.Question}\n\n{area.Description}\n\nExpected outcome: {area.ExpectedOutcome}\n\nBoundaries: {area.Boundaries}\n");
            return Results.File(Encoding.UTF8.GetBytes(markdown.ToString()), "text/markdown; charset=utf-8", $"atlas-chat-{conversation.Id}.md");
        }
        finally { runtime.Writes.Release(); }
    }

    private static DateTime AsUtc(DateTime value) => value.Kind == DateTimeKind.Unspecified
        ? DateTime.SpecifyKind(value, DateTimeKind.Utc) : value.ToUniversalTime();

    private sealed class TranscriptUtcConverter : JsonConverter<DateTime>
    {
        public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => AsUtc(reader.GetDateTime());
        public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options) => writer.WriteStringValue(AsUtc(value));
    }

    public static string Mode(string? mode) => mode is "ask" or "research" ? mode : throw AtlasProblem.Invalid("Conversation mode must be ask or research.");
}

public static class ConversationEndpoints
{
    public static IServiceCollection AddConversations(this IServiceCollection services) => services.AddScoped<ConversationApplication>()
        .AddSingleton<ContextPolicy>().AddScoped<AdaptiveContextBuilder>().AddScoped<ConversationMemoryService>()
        .AddSingleton<ConversationExecutionSignals>().AddScoped<ConversationExecutionApplication>().AddHostedService<ConversationExecutionWorker>();
    public static void MapConversationEndpoints(this WebApplication app)
    {
        app.MapAdaptiveContextEndpoints();
        app.MapPost("/api/conversations/{id}/executions", async (string id, MessageRequest request, ConversationExecutionApplication service, CancellationToken ct) =>
            Results.Accepted($"/api/conversations/{id}/executions", await service.StartAsync(id, request, ct)));
        app.MapGet("/api/conversations/{id}/executions", (string id, ConversationExecutionApplication service, CancellationToken ct) => service.ListAsync(id, ct));
        app.MapGet("/api/conversations/{id}/executions/{executionId}", (string id, string executionId, ConversationExecutionApplication service, CancellationToken ct) => service.SnapshotAsync(id, executionId, ct));
        app.MapGet("/api/conversations/{id}/executions/{executionId}/events", (string id, string executionId, ConversationExecutionApplication service, HttpResponse response, CancellationToken ct) => service.EventsAsync(id, executionId, response, ct));
        app.MapPost("/api/conversations/{id}/executions/{executionId}/stop", (string id, string executionId, ConversationExecutionApplication service, CancellationToken ct) => service.StopAsync(id, executionId, ct));
        app.MapPost("/api/conversations/{id}/messages/{messageId}/retry", async (string id, string messageId, RetryConversationRequest request, ConversationExecutionApplication service, CancellationToken ct) =>
            Results.Accepted($"/api/conversations/{id}/executions", await service.RetryAsync(id, messageId, request, ct)));
        app.MapGet("/api/conversations", (bool? includeArchived, ConversationApplication service, CancellationToken ct) => service.ListAsync(includeArchived ?? false, ct));
        app.MapPost("/api/conversations", (CreateConversationRequest request, ConversationApplication service, CancellationToken ct) => service.CreateAsync(request, ct));
        app.MapPost("/api/conversations/{id}/branches", (string id, BranchConversationRequest request, ConversationApplication service, CancellationToken ct) => service.BranchAsync(id, request, ct));
        app.MapPost("/api/conversations/{id}/share-to-parent", (string id, ShareConversationMessageRequest request, ConversationApplication service, CancellationToken ct) => service.ShareToParentAsync(id, request, ct));
        app.MapGet("/api/conversations/{id}", (string id, ConversationApplication service, CancellationToken ct) => service.RequireAsync(id, ct, true));
        app.MapPatch("/api/conversations/{id}", (string id, UpdateConversationRequest request, ConversationApplication service, CancellationToken ct) => service.UpdateAsync(id, request, ct));
        app.MapGet("/api/conversations/{id}/messages", (string id, ConversationApplication service, CancellationToken ct) => service.MessagesAsync(id, ct));
        app.MapPost("/api/conversations/{id}/messages", (string id, MessageRequest request, AtlasApplication service, CancellationToken ct) => service.ChatConversationAsync(id, request, ct));
        app.MapGet("/api/conversations/{id}/scope", (string id, bool? includeRelated, ConversationApplication service, CancellationToken ct) => service.ScopeAsync(id, includeRelated ?? false, ct));
        app.MapGet("/api/conversations/{id}/activity", (string id, ConversationApplication service, CancellationToken ct) => service.ActivityAsync(id, ct));
        app.MapGet("/api/conversations/{id}/export", (string id, string? format, ConversationApplication service, CancellationToken ct) => service.ExportAsync(id, format, ct));
    }
}
