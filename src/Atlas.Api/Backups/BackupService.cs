using System.Text.Json;
using System.Text.Json.Nodes;
using Atlas.Api.Data;
using Atlas.Api.Conversations;
using Atlas.Api.Ingestion;
using Atlas.Api.Research;
using Atlas.Api.Workspaces;
using Atlas.Api.Campaigns;
using Atlas.Api.Context;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Api.Backups;

public sealed class BackupService(AtlasDb db, WorkRuntime runtime, ResearchLimits limits,
    WorkspaceScope workspaceScope, IResearchEngine engine)
{
    public BackupValidation Validate(RestoreBackupRequest request)
    {
        var snapshot = BackupReader.Read(request.Backup, request.Name, limits);
        return new(true, snapshot.FormatVersion, snapshot.Workspace.Name, snapshot.Counts, snapshot.Warnings);
    }

    public async Task<object> ExportAsync(CancellationToken ct)
    {
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var workspace = await workspaceScope.RequireAsync(ct, allowArchived: true);
            await ConversationStore.BackfillAsync(db, ct); await db.SaveChangesAsync(ct);
            var nodes = await db.Nodes.AsNoTracking().Where(n => n.WorkspaceId == workspace.Id)
                .Include(n => n.Findings).Include(n => n.Sources).OrderBy(n => n.CreatedAt).ToListAsync(ct);
            var ids = nodes.Select(n => n.Id).ToArray();
            var imports = await db.Imports.AsNoTracking().Where(i => ids.Contains(i.TargetNodeId)).OrderBy(i => i.CreatedAt).ToListAsync(ct);
            var campaigns = await db.Set<ResearchCampaign>().AsNoTracking().Where(c => c.WorkspaceId == workspace.Id).ToListAsync(ct);
            foreach (var campaign in campaigns) CampaignApplication.StopClock(campaign);
            var campaignIds = campaigns.Select(c => c.Id).ToArray();
            var reviews = await db.Set<CampaignReviewReceipt>().AsNoTracking().Where(r => campaignIds.Contains(r.CampaignId)).ToListAsync(ct);
            await CampaignLifecycleLedger.PopulateLineageAsync(db, reviews, ct);
            return new
            {
                FormatVersion = 11, ExportedAt = DateTime.UtcNow,
                State = new
                {
                    Workspace = workspace, Nodes = nodes,
                    Proposals = await db.Proposals.AsNoTracking().Where(p => ids.Contains(p.ParentNodeId)).OrderBy(p => p.CreatedAt).ToListAsync(ct),
                    Jobs = await db.Jobs.AsNoTracking().Where(j => ids.Contains(j.NodeId)).OrderBy(j => j.CreatedAt).ToListAsync(ct),
                    Provider = engine.Info
                },
                Conversations = await db.Conversations.AsNoTracking().Where(c => c.WorkspaceId == workspace.Id).OrderBy(c => c.CreatedAt).ToListAsync(ct),
                ConversationExecutions = await db.Set<ConversationExecution>().AsNoTracking().Where(e => e.WorkspaceId == workspace.Id).OrderBy(e => e.CreatedAt).ThenBy(e => e.Id).ToListAsync(ct),
                ConversationShares = await db.Set<ConversationShare>().AsNoTracking().Where(s => s.WorkspaceId == workspace.Id).OrderBy(s => s.CreatedAt).ToListAsync(ct),
                ChatAttachments = await db.Set<ChatAttachment>().AsNoTracking().Where(a => a.WorkspaceId == workspace.Id).OrderBy(a => a.CreatedAt).ToListAsync(ct),
                ConversationMemories = await db.Set<ConversationMemory>().AsNoTracking().Where(m => m.WorkspaceId == workspace.Id).ToListAsync(ct),
                Campaigns = campaigns,
                CampaignScopes = await db.Set<CampaignScope>().AsNoTracking().Where(s => campaignIds.Contains(s.CampaignId)).ToListAsync(ct),
                CampaignTasks = await db.Set<CampaignTask>().AsNoTracking().Where(t => campaignIds.Contains(t.CampaignId)).ToListAsync(ct),
                CampaignRetries = await db.Set<CampaignRetrySelection>().AsNoTracking().Where(r => campaignIds.Contains(r.CampaignId)).ToListAsync(ct),
                CampaignEvents = await db.Set<CampaignEvent>().AsNoTracking().Where(e => campaignIds.Contains(e.CampaignId)).ToListAsync(ct),
                CampaignConversations = await db.Set<CampaignConversationLink>().AsNoTracking().Where(l => campaignIds.Contains(l.CampaignId)).ToListAsync(ct),
                CampaignInvocations = await db.Set<CampaignInvocation>().AsNoTracking().Where(i => campaignIds.Contains(i.CampaignId)).ToListAsync(ct),
                CampaignEvidenceReceipts = await db.Set<CampaignEvidenceReceipt>().AsNoTracking().Where(r => campaignIds.Contains(r.CampaignId)).ToListAsync(ct),
                CampaignReviews = reviews,
                CampaignPolicies = await db.Set<CampaignPolicyState>().AsNoTracking().Where(p => campaignIds.Contains(p.CampaignId)).ToListAsync(ct),
                CampaignMilestones = await db.Set<CampaignMilestone>().AsNoTracking().Where(m => campaignIds.Contains(m.CampaignId)).ToListAsync(ct),
                CampaignHypotheses = await db.Set<CampaignHypothesis>().AsNoTracking().Where(h => campaignIds.Contains(h.CampaignId)).ToListAsync(ct),
                CampaignExperiments = await db.Set<CampaignExperimentSpecification>().AsNoTracking().Where(e => campaignIds.Contains(e.CampaignId)).ToListAsync(ct),
                CampaignExperimentResults = await db.Set<CampaignExperimentResult>().AsNoTracking().Where(r => campaignIds.Contains(r.CampaignId)).ToListAsync(ct),
                CampaignResearchDecisions = await db.Set<CampaignResearchDecision>().AsNoTracking().Where(d => campaignIds.Contains(d.CampaignId)).ToListAsync(ct),
                CampaignReviewLineage = await db.Set<CampaignReviewLineage>().AsNoTracking().Where(l => campaignIds.Contains(l.CampaignId)).ToListAsync(ct),
                Messages = await db.Messages.AsNoTracking().Where(m => ids.Contains(m.NodeId)).OrderBy(m => m.CreatedAt).ToListAsync(ct),
                Imports = imports.Select(i => new { Detail = ImportRules.Detail(i), i.Markdown, i.ContentHash, i.InstructionsHash, i.Attempt }).ToArray(),
                Goals = await db.ResearchGoals.AsNoTracking().Where(g => g.WorkspaceId == workspace.Id).OrderBy(g => g.CreatedAt).ToListAsync(ct),
                GoalLinks = await db.GoalProposalLinks.AsNoTracking().Where(l => l.WorkspaceId == workspace.Id).OrderBy(l => l.CreatedAt).ToListAsync(ct),
                Activities = await db.ResearchActivities.AsNoTracking().Where(a => a.WorkspaceId == workspace.Id).OrderBy(a => a.CreatedAt).ToListAsync(ct),
                Calls = await db.Calls.AsNoTracking().Where(c => ids.Contains(c.NodeId)).OrderBy(c => c.CreatedAt).ToListAsync(ct),
                Relations = await db.NodeRelations.AsNoTracking().Where(r => r.WorkspaceId == workspace.Id).OrderBy(r => r.CreatedAt).ToListAsync(ct),
                EvidenceLinks = await db.EvidenceLinks.AsNoTracking().Where(l => l.WorkspaceId == workspace.Id).OrderBy(l => l.CreatedAt).ToListAsync(ct),
                TreeChanges = await db.TreeChanges.AsNoTracking().Where(h => h.WorkspaceId == workspace.Id).OrderBy(h => h.CreatedAt).ToListAsync(ct),
                OrganizationPreviews = await db.OrganizationPreviews.AsNoTracking().Where(p => p.WorkspaceId == workspace.Id).OrderBy(p => p.CreatedAt).ToListAsync(ct)
            };
        }
        finally { runtime.Writes.Release(); }
    }

    public async Task<BackupRestoreResult> RestoreAsync(RestoreBackupRequest request, CancellationToken ct)
    {
        // Validate every reference before tracking any rows. A failed restore makes no writes.
        var snapshot = BackupReader.Read(request.Backup, request.Name, limits);
        var nodesByOldId = snapshot.Nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);
        var budgetRoots = snapshot.Nodes.ToDictionary(n => n.Id, n => OriginalBudgetRoot(n, nodesByOldId), StringComparer.Ordinal);
        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        void Register(string id) => ids.Add(id, Guid.NewGuid().ToString());
        Register(snapshot.Workspace.Id);
        foreach (var node in snapshot.Nodes)
        {
            Register(node.Id); foreach (var finding in node.Findings) Register(finding.Id); foreach (var source in node.Sources) Register(source.Id);
        }
        foreach (var id in snapshot.Proposals.Select(p => p.Id).Concat(snapshot.Jobs.Select(j => j.Id)).Concat(snapshot.Messages.Select(m => m.Id))
            .Concat(snapshot.Imports.Select(i => i.Id)).Concat(snapshot.Calls.Select(c => c.Id)).Concat(snapshot.Relations.Select(r => r.Id))
            .Concat(snapshot.EvidenceLinks.Select(l => l.Id)).Concat(snapshot.TreeChanges.Select(h => h.Id)).Concat(snapshot.OrganizationPreviews.Select(p => p.Id))
            .Concat(snapshot.Goals.Select(g => g.Id)).Concat(snapshot.Activities.Select(a => a.Id)).Concat(snapshot.GoalLinks.Select(l => l.Id)).Concat(snapshot.Conversations.Select(c => c.Id))
            .Concat(CampaignBackupValidation.Ids(snapshot)).Concat(ContextBackupValidation.Ids(snapshot)).Concat(snapshot.ConversationShares.Select(s => s.Id)).Concat(snapshot.ConversationExecutions.Select(e => e.Id))) Register(id);
        string Map(string id) => ids.TryGetValue(id, out var mapped) ? mapped : throw AtlasProblem.Invalid("The backup contains an unresolved internal reference.");
        string? Maybe(string? id) => id is null ? null : Map(id);

        DiscoveryBackup.Remap(snapshot, Map);

        var workspace = snapshot.Workspace;
        workspace.Id = Map(workspace.Id); workspace.RootNodeId = Map(workspace.RootNodeId); workspace.ArchivedAt = null;
        // Old audit entries remain readable, but cannot undo over the restore boundary.
        workspace.StructureVersion = checked(workspace.StructureVersion + 1);
        foreach (var node in snapshot.Nodes)
        {
            var oldId = node.Id;
            node.Id = Map(oldId); node.ParentId = Maybe(node.ParentId); node.WorkspaceId = workspace.Id;
            node.BudgetRootId = Map(budgetRoots[oldId]);
            if (node.Id == workspace.RootNodeId) { node.Title = workspace.Name; node.ArchivedAt = null; }
            if (node.Status is "queued" or "researching") node.Status = "failed";
            foreach (var finding in node.Findings)
            {
                finding.Id = Map(finding.Id); finding.NodeId = node.Id; finding.ImportId = Maybe(finding.ImportId);
                finding.SourceIds = finding.SourceIds.Select(Map).ToArray(); finding.ResearchJobId = Maybe(finding.ResearchJobId);
            }
            foreach (var source in node.Sources)
            {
                source.Id = Map(source.Id); source.NodeId = node.Id; source.ResearchJobId = Maybe(source.ResearchJobId);
                if (source.ImportId is not null)
                {
                    var oldImport = source.ImportId; source.ImportId = Map(oldImport);
                    var prefix = $"/api/imports/{oldImport}/source";
                    if (source.Url.StartsWith(prefix, StringComparison.Ordinal))
                        source.Url = $"/api/imports/{source.ImportId}/source" + source.Url[prefix.Length..];
                }
            }
        }
        foreach (var proposal in snapshot.Proposals)
        {
            proposal.Id = Map(proposal.Id); proposal.ParentNodeId = Map(proposal.ParentNodeId); proposal.NodeId = Maybe(proposal.NodeId);
            proposal.OriginConversationId = Maybe(proposal.OriginConversationId);
            proposal.GoalId = Maybe(proposal.GoalId); proposal.OriginMessageId = Maybe(proposal.OriginMessageId);
            proposal.OriginConversationNodeId = Maybe(proposal.OriginConversationNodeId); proposal.OriginJobId = Maybe(proposal.OriginJobId);
        }
        foreach (var job in snapshot.Jobs)
        {
            job.OriginConversationId = Maybe(job.OriginConversationId);
            job.Id = Map(job.Id); job.NodeId = Map(job.NodeId); job.GoalId = Maybe(job.GoalId);
            job.OriginMessageId = Maybe(job.OriginMessageId); job.OriginConversationNodeId = Maybe(job.OriginConversationNodeId); job.ProposalId = Maybe(job.ProposalId);
            job.NewFindingIds = job.NewFindingIds.Select(Map).ToArray(); job.ReusedFindingIds = job.ReusedFindingIds.Select(Map).ToArray();
            job.NewSourceIds = job.NewSourceIds.Select(Map).ToArray(); job.ReusedSourceIds = job.ReusedSourceIds.Select(Map).ToArray();
            job.NewNodeIds = job.NewNodeIds.Select(Map).ToArray(); job.ReusedNodeIds = job.ReusedNodeIds.Select(Map).ToArray();
            job.ProposalIds = job.ProposalIds.Select(Map).ToArray(); job.ReusedProposalIds = job.ReusedProposalIds.Select(Map).ToArray();
            if (job.Status is "queued" or "running")
            {
                job.Status = "failed"; job.CompletedAt = DateTime.UtcNow;
                job.Error = "Restored from a backup without resuming execution. Explicitly start research when you are ready.";
            }
        }
        foreach (var conversation in snapshot.Conversations)
        {
            conversation.Id = Map(conversation.Id); conversation.WorkspaceId = workspace.Id;
            conversation.ScopeNodeIds = conversation.ScopeNodeIds.Select(Map).ToArray();
            conversation.LegacyNodeId = Maybe(conversation.LegacyNodeId); conversation.ProposalId = Maybe(conversation.ProposalId);
            conversation.ParentConversationId = Maybe(conversation.ParentConversationId); conversation.OriginMessageId = Maybe(conversation.OriginMessageId);
        }
        var answeredQuestions = snapshot.Messages.Where(m => m.Role == "assistant" && m.ResponseStatus == "completed" && m.ReplyToMessageId is not null)
            .Select(m => m.ReplyToMessageId!).ToHashSet(StringComparer.Ordinal);
        foreach (var message in snapshot.Messages)
        {
            var hasSavedAnswer = answeredQuestions.Contains(message.Id);
            message.ConversationId = Maybe(message.ConversationId); message.ProposalIds = message.ProposalIds.Select(Map).ToArray();
            message.Id = Map(message.Id); message.NodeId = Map(message.NodeId); message.GoalId = Maybe(message.GoalId);
            message.ReplyToMessageId = Maybe(message.ReplyToMessageId);
            if (message.ResponseStatus == "pending") message.ResponseStatus = hasSavedAnswer ? "completed" : "failed";
            message.Citations = message.Citations.Select(Map).ToArray(); message.ScopeNodeIds = message.ScopeNodeIds.Select(Map).ToArray();
        }
        foreach (var goal in snapshot.Goals)
        {
            goal.OriginConversationId = Maybe(goal.OriginConversationId);
            goal.Id = Map(goal.Id); goal.WorkspaceId = workspace.Id; goal.OriginConversationNodeId = Map(goal.OriginConversationNodeId);
            goal.OriginMessageId = Maybe(goal.OriginMessageId); goal.OriginImportId = Maybe(goal.OriginImportId);
            // External request identifiers are opaque provenance, never integration credentials or grants.
        }
        foreach (var link in snapshot.GoalLinks)
        {
            link.Id = Map(link.Id); link.WorkspaceId = workspace.Id; link.GoalId = Map(link.GoalId); link.ProposalId = Map(link.ProposalId);
        }
        var eventGroups = snapshot.Activities.Select(a => a.EventGroupId).Distinct().ToDictionary(g => g, _ => Guid.NewGuid().ToString());
        foreach (var activity in snapshot.Activities)
        {
            activity.ConversationId = Maybe(activity.ConversationId); activity.OriginConversationId = Maybe(activity.OriginConversationId);
            activity.Id = Map(activity.Id); activity.WorkspaceId = workspace.Id; activity.ConversationNodeId = Map(activity.ConversationNodeId);
            activity.OriginConversationNodeId = Maybe(activity.OriginConversationNodeId); activity.OriginMessageId = Maybe(activity.OriginMessageId);
            activity.GoalId = Maybe(activity.GoalId); activity.ProposalId = Maybe(activity.ProposalId); activity.JobId = Maybe(activity.JobId);
            activity.ResearchNodeId = Maybe(activity.ResearchNodeId);
            activity.FindingIds = activity.FindingIds.Select(Map).ToArray(); activity.SourceIds = activity.SourceIds.Select(Map).ToArray();
            activity.NodeIds = activity.NodeIds.Select(Map).ToArray(); activity.ProposalIds = activity.ProposalIds.Select(Map).ToArray();
            activity.EventGroupId = eventGroups[activity.EventGroupId]; activity.EventKey = $"restored:{activity.EventGroupId}:{activity.ConversationId ?? activity.ConversationNodeId}";
        }
        foreach (var import in snapshot.Imports)
        {
            import.Id = Map(import.Id); import.TargetNodeId = Map(import.TargetNodeId);
            import.AppliedNodeIds = import.AppliedNodeIds.Select(Map).ToArray();
            import.PlanJson = RemapJson(import.PlanJson, ids);
            if (import.Status is "queued" or "analyzing")
            {
                import.Status = "failed"; import.UpdatedAt = DateTime.UtcNow;
                import.Error = "Restored from a backup. The original Markdown is preserved; explicitly retry analysis when ready.";
            }
        }
        foreach (var call in snapshot.Calls) { call.Id = Map(call.Id); call.NodeId = Map(call.NodeId); call.BudgetRootId = Map(call.BudgetRootId); }
        foreach (var relation in snapshot.Relations)
        {
            relation.Id = Map(relation.Id); relation.WorkspaceId = workspace.Id;
            relation.FromNodeId = Map(relation.FromNodeId); relation.ToNodeId = Map(relation.ToNodeId);
        }
        foreach (var link in snapshot.EvidenceLinks)
        {
            link.Id = Map(link.Id); link.WorkspaceId = workspace.Id; link.NodeId = Map(link.NodeId);
            link.FindingId = Maybe(link.FindingId); link.SourceId = Maybe(link.SourceId);
        }
        foreach (var history in snapshot.TreeChanges)
        {
            history.Id = Map(history.Id); history.WorkspaceId = workspace.Id;
            history.BeforeJson = RemapJson(history.BeforeJson, ids)!; history.AfterJson = RemapJson(history.AfterJson, ids)!;
        }
        foreach (var preview in snapshot.OrganizationPreviews)
        {
            preview.Id = Map(preview.Id); preview.WorkspaceId = workspace.Id; preview.TargetNodeId = Map(preview.TargetNodeId);
            preview.HistoryId = Maybe(preview.HistoryId); preview.PlanJson = RemapJson(preview.PlanJson, ids);
            if (preview.Status is "queued" or "analyzing" or "ready")
            {
                preview.Status = "failed"; preview.UpdatedAt = DateTime.UtcNow;
                preview.Error = "Restored for reference. Request a new organization preview against this workspace before applying changes.";
            }
        }
        CampaignBackupValidation.Remap(snapshot, Map);
        ContextBackupValidation.Remap(snapshot, Map);
        ConversationExecutionBackup.Remap(snapshot, Map);
        foreach (var share in snapshot.ConversationShares)
        {
            share.Id = Map(share.Id); share.WorkspaceId = workspace.Id;
            share.ChildConversationId = Map(share.ChildConversationId); share.ParentConversationId = Map(share.ParentConversationId);
            share.SourceMessageId = Map(share.SourceMessageId); share.ParentMessageId = Map(share.ParentMessageId);
        }
        NormalizeDates(snapshot);
        await runtime.Writes.WaitAsync(ct);
        try
        {
            db.Workspaces.Add(workspace); db.Nodes.AddRange(snapshot.Nodes); db.Conversations.AddRange(snapshot.Conversations);
            db.AddRange(snapshot.ConversationShares);
            db.AddRange(snapshot.ConversationExecutions);
            db.AddRange(CampaignBackupValidation.Records(snapshot));
            db.AddRange(ContextBackupValidation.Records(snapshot));
            db.Proposals.AddRange(snapshot.Proposals); db.Jobs.AddRange(snapshot.Jobs); db.Messages.AddRange(snapshot.Messages);
            db.Imports.AddRange(snapshot.Imports); db.Calls.AddRange(snapshot.Calls); db.NodeRelations.AddRange(snapshot.Relations);
            db.EvidenceLinks.AddRange(snapshot.EvidenceLinks); db.TreeChanges.AddRange(snapshot.TreeChanges);
            db.OrganizationPreviews.AddRange(snapshot.OrganizationPreviews);
            db.ResearchGoals.AddRange(snapshot.Goals); db.ResearchActivities.AddRange(snapshot.Activities); db.GoalProposalLinks.AddRange(snapshot.GoalLinks);
            await db.SaveChangesAsync(ct); // One relational transaction; never queues a restored job.
        }
        finally { runtime.Writes.Release(); }
        return new(workspace, snapshot.Counts, snapshot.Warnings, ids.Count);
    }

    private static string OriginalBudgetRoot(ResearchNode node, IReadOnlyDictionary<string, ResearchNode> nodes)
    {
        if (!string.IsNullOrEmpty(node.BudgetRootId)) return node.BudgetRootId;
        var cursor = node;
        while (cursor.ParentId is not null && nodes[cursor.ParentId].Kind != "workspace") cursor = nodes[cursor.ParentId];
        return cursor.Id;
    }

    private static string? RemapJson(string? text, IReadOnlyDictionary<string, string> ids)
    {
        if (text is null) return null;
        var json = JsonNode.Parse(text) ?? throw AtlasProblem.Invalid("A backup history document is empty.");
        JsonNode? Visit(JsonNode? node)
        {
            if (node is JsonValue value && value.TryGetValue<string>(out var textValue) && ids.TryGetValue(textValue, out var id)) return JsonValue.Create(id);
            if (node is JsonObject obj)
                foreach (var key in obj.Select(p => p.Key).ToArray()) { var original = obj[key]; var updated = Visit(original); if (!ReferenceEquals(original, updated)) obj[key] = updated; }
            else if (node is JsonArray array)
                for (var index = 0; index < array.Count; index++) { var original = array[index]; var updated = Visit(original); if (!ReferenceEquals(original, updated)) array[index] = updated; }
            return node;
        }
        return Visit(json)!.ToJsonString(BackupReader.Json);
    }

    private static void NormalizeDates(BackupSnapshot snapshot)
    {
        var records = new List<object> { snapshot.Workspace };
        records.AddRange(snapshot.Nodes); records.AddRange(snapshot.Nodes.SelectMany(n => n.Findings)); records.AddRange(snapshot.Nodes.SelectMany(n => n.Sources));
        records.AddRange(snapshot.Proposals); records.AddRange(snapshot.Jobs); records.AddRange(snapshot.Messages); records.AddRange(snapshot.Imports);
        records.AddRange(snapshot.Conversations); records.AddRange(snapshot.Goals); records.AddRange(snapshot.Activities); records.AddRange(snapshot.GoalLinks);
        records.AddRange(snapshot.ConversationShares);
        records.AddRange(snapshot.ConversationExecutions);
        records.AddRange(CampaignBackupValidation.Records(snapshot));
        records.AddRange(ContextBackupValidation.Records(snapshot));
        records.AddRange(snapshot.Calls); records.AddRange(snapshot.Relations); records.AddRange(snapshot.EvidenceLinks); records.AddRange(snapshot.TreeChanges); records.AddRange(snapshot.OrganizationPreviews);
        foreach (var record in records)
            foreach (var property in record.GetType().GetProperties().Where(p => p.CanWrite && (p.PropertyType == typeof(DateTime) || p.PropertyType == typeof(DateTime?))))
                if (property.GetValue(record) is DateTime stamp)
                    property.SetValue(record, stamp.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(stamp, DateTimeKind.Utc) : stamp.ToUniversalTime());
    }
}

public static class BackupExtensions
{
    public static IServiceCollection AddBackups(this IServiceCollection services) => services.AddScoped<BackupService>();
    public static IEndpointRouteBuilder MapBackupEndpoints(this IEndpointRouteBuilder routes)
    {
        routes.MapPost("/api/workspaces/restore/validate", (RestoreBackupRequest request, BackupService service) => Results.Ok(service.Validate(request)));
        routes.MapPost("/api/workspaces/restore", async (RestoreBackupRequest request, BackupService service, CancellationToken ct) => Results.Ok(await service.RestoreAsync(request, ct)));
        return routes;
    }
}
