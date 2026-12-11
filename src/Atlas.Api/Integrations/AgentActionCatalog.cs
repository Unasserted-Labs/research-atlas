using System.Text.Json;
using Atlas.Api.Backups;
using Atlas.Api.Campaigns;
using Atlas.Api.Context;
using Atlas.Api.Conversations;
using Atlas.Api.Data;
using Atlas.Api.Ingestion;
using Atlas.Api.KnowledgeGraph;
using Atlas.Api.KnowledgeSummaries;
using Atlas.Api.Organization;
using Atlas.Api.Research;
using Atlas.Api.Settings;
using Atlas.Api.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Api.Integrations;

public sealed class AgentActionContext
{
    internal IntegrationGrant? Grant { get; set; }
    public string GrantId { get; internal set; } = "";
    public string GrantName { get; internal set; } = "";
    public string ActionId { get; internal set; } = "";
    public string Actor => "Delegated agent '" + GrantName + "'";
}

public record OperatorIdArgs(string Id);
public record OperatorOptionalNodeArgs(string? NodeId = null);
public record OperatorIdRequest<T>(string Id, T Request);
public record OperatorCampaignListArgs(string? ConversationId = null);
public record OperatorCampaignControlArgs(string Id, string Action, int ExpectedVersion, string? Objective = null,
    string? ContextProfile = null, bool UseGlobalSettings = true);
public record OperatorCampaignVersionArgs(string Id, int ExpectedVersion);
public record OperatorCampaignAreaArgs(string CampaignId, string ScopeId, string Decision, int? MaxTasks = null);
public record OperatorCampaignDiscussionArgs(string CampaignId, string ScopeId);
public record OperatorCampaignLinkArgs(string CampaignId, string ConversationId);
public record OperatorRequestDecisionArgs(string Id, bool Approve);
public record OperatorProposalDecisionArgs(string Id, string Decision);
public record OperatorConversationListArgs(bool IncludeArchived = false);
public record OperatorConversationScopeArgs(string Id, bool IncludeRelated = false);
public record OperatorConversationExportArgs(string Id, string? Format = null);
public record OperatorConversationChatArgs(string Id, string Content, bool IncludeRelated = false,
    string? RequestId = null, IReadOnlyList<ChatAttachmentInput>? Attachments = null);
public record OperatorConversationStartArgs(string ConversationId, string Content, bool IncludeRelated = false,
    string? RequestId = null, string? ContextProfile = null, IReadOnlyList<ChatAttachmentInput>? Attachments = null);
public record OperatorConversationExecutionsArgs(string ConversationId);
public record OperatorConversationExecutionArgs(string ConversationId, string ExecutionId);
public record OperatorConversationRetryArgs(string ConversationId, string MessageId, string? RequestId = null);
public record OperatorConversationActionArgs(string ConversationId, string MessageId, bool Dismiss = false);
public record OperatorImportSourceArgs(string Id, int? StartLine = null, int? EndLine = null);
public record OperatorTreeUndoArgs(string Id, long ExpectedVersion);

public static partial class AgentActionCatalog
{
    public static IReadOnlyList<AtlasActionDefinition> BuiltIns { get; } = Build().Concat(ReadActions()).ToArray();
    private static T App<T>(IServiceProvider services) where T : notnull => services.GetRequiredService<T>();
    private static AtlasActionDefinition Action<T>(string name, string description, bool mutates, bool model,
        Func<IServiceProvider, T, CancellationToken, Task<object?>> run) =>
        new(name, description, typeof(T), mutates, model,
            (services, arguments, ct) => run(services, arguments.Deserialize<T>(AgentActionApplication.Json)!, ct));

    private static IReadOnlyList<AtlasActionDefinition> Build() =>
    [
        Action<OperatorEmptyArgs>("workspace.list", "List every Atlas workspace, including archived workspaces.", false, false,
            async (s, _, ct) => await App<WorkspaceApplication>(s).ListAsync(ct)),
        Action<OperatorEmptyArgs>("workspace.state", "Read the selected workspace's topics, evidence, proposals, jobs and provider state.", false, false,
            async (s, _, ct) => await App<AtlasApplication>(s).StateAsync(ct)),
        Action<CreateWorkspaceRequest>("workspace.create", "Create an independent research workspace with optional instructions.", true, false,
            async (s, a, ct) => await App<WorkspaceApplication>(s).CreateAsync(a, ct)),
        Action<OperatorIdRequest<RenameWorkspaceRequest>>("workspace.update", "Rename a workspace or update its research instructions.", true, false,
            async (s, a, ct) => await App<WorkspaceApplication>(s).RenameAsync(a.Id, a.Request, ct)),
        Action<OperatorIdArgs>("workspace.archive", "Archive a workspace after its active work has stopped. Data is retained.", true, false,
            async (s, a, ct) => await App<WorkspaceApplication>(s).ArchiveAsync(a.Id, true, ct)),
        Action<OperatorIdArgs>("workspace.restore", "Restore an archived workspace.", true, false,
            async (s, a, ct) => await App<WorkspaceApplication>(s).ArchiveAsync(a.Id, false, ct)),
        Action<OperatorEmptyArgs>("workspace.export", "Export the selected workspace, preserving originals. Large results are paged through the action receipt.", false, false,
            async (s, _, ct) => await App<BackupService>(s).ExportAsync(ct)),
        Action<RestoreBackupRequest>("backup.validate", "Validate a complete Atlas backup without restoring it.", false, false,
            (s, a, _) => Task.FromResult<object?>(App<BackupService>(s).Validate(a))),
        Action<RestoreBackupRequest>("backup.restore", "Restore a backup into a new workspace; investigations remain paused.", true, false,
            async (s, a, ct) => await App<BackupService>(s).RestoreAsync(a, ct)),

        Action<CreateNodeRequest>("topic.create", "Create a conceptual topic; runResearch explicitly queues research when requested.", true, true,
            async (s, a, ct) => await App<AtlasApplication>(s).CreateNodeAsync(a, ct)),
        Action<OperatorIdRequest<UpdateNodeRequest>>("topic.update", "Edit a topic's title, question or category while respecting structure versions.", true, false,
            async (s, a, ct) => await App<AtlasApplication>(s).UpdateNodeAsync(a.Id, a.Request, ct)),
        Action<OperatorIdRequest<StartResearchRequest>>("topic.research", "Queue a topic investigation in the selected workspace.", true, true,
            async (s, a, ct) => await App<AtlasApplication>(s).StartResearchAsync(a.Id, ct, a.Request)),
        Action<OperatorIdRequest<AssessmentRequest>>("topic.assess", "Reassess a topic against an objective using the selected provider.", true, true,
            async (s, a, ct) => await App<AtlasApplication>(s).AssessAsync(a.Id, a.Request, ct)),
        Action<OperatorConversationScopeArgs>("topic.scope", "Read the selected topic's current knowledge scope.", false, false,
            async (s, a, ct) => await App<AtlasApplication>(s).ScopeAsync(a.Id, ct, a.IncludeRelated)),
        Action<OperatorIdArgs>("topic.activity", "Read saved research activity for a topic.", false, false,
            async (s, a, ct) => await App<WorkflowService>(s).ActivityAsync(a.Id, ct)),
        Action<OperatorIdRequest<AddNoteRequest>>("note.add", "Save an evidence note, decision, failed approach, experiment or open question with source references.", true, false,
            async (s, a, ct) => await App<WorkspaceApplication>(s).AddNoteAsync(a.Id, a.Request, ct)),
        Action<TreeEditBatch>("tree.edit", "Apply versioned topic moves, archive/restore, relationships and evidence links as one audited batch.", true, false,
            async (s, a, ct) => await App<TreeEditor>(s).ApplyAsync((await App<WorkspaceScope>(s).RequireAsync(ct)).Id,
                a with { Reason = App<AgentActionContext>(s).Actor + ": " + (a.Reason ?? "Edit research tree") }, ct)),
        Action<OperatorEmptyArgs>("tree.history", "Read reversible structural changes in the selected workspace.", false, false,
            async (s, _, ct) => await App<TreeEditor>(s).HistoryAsync((await App<WorkspaceScope>(s).RequireAsync(ct, true)).Id, ct)),
        Action<OperatorTreeUndoArgs>("tree.undo", "Undo a structural change using the current structure version.", true, false,
            async (s, a, ct) => await App<TreeEditor>(s).UndoAsync((await App<WorkspaceScope>(s).RequireAsync(ct)).Id, a.Id, a.ExpectedVersion, ct)),
        Action<OperatorProposalDecisionArgs>("proposal.decide", "Approve, reject or defer a legacy research proposal. Approval can launch research.", true, true,
            async (s, a, ct) => await App<AtlasApplication>(s).DecideAsync(a.Id, new(a.Decision), ct)),
        Action<OperatorIdArgs>("job.cancel", "Cancel a queued or running topic research job.", true, false,
            async (s, a, ct) => await App<AtlasApplication>(s).CancelAsync(a.Id, ct)),
        Action<OperatorIdArgs>("goal.get", "Read a saved legacy research goal and its activity.", false, false,
            async (s, a, ct) => await App<WorkflowService>(s).GoalAsync(a.Id, ct)),

        Action<OperatorCampaignListArgs>("campaign.list", "List durable investigations in the selected workspace, optionally for one conversation.", false, false,
            async (s, a, ct) => await App<CampaignApplication>(s).ListAsync(a.ConversationId, ct)),
        Action<OperatorIdArgs>("campaign.get", "Read an investigation's objective, version, approved areas, tasks, findings and events.", false, false,
            async (s, a, ct) => await App<CampaignApplication>(s).DetailAsync(a.Id, ct)),
        Action<CreateCampaignRequest>("campaign.create", "Start a durable investigation in an existing chat using global defaults for omitted allowances.", true, true,
            CreateCampaignAsync),
        Action<OperatorCampaignControlArgs>("campaign.control", "Pause, resume, cancel or redirect an investigation. Resume can reassess accepted measurements in the same objective.", true, true,
            async (s, a, ct) => await App<CampaignApplication>(s).ControlAsync(a.Id,
                new(a.Action, a.ExpectedVersion, a.Objective, a.ContextProfile, a.UseGlobalSettings), ct)),
        Action<OperatorCampaignVersionArgs>("campaign.resume", "Continue the same investigation after accepting experiment results, preserving evidence and approved boundaries.", true, true,
            async (s, a, ct) => await App<CampaignApplication>(s).ControlAsync(a.Id, new("resume", a.ExpectedVersion, UseGlobalSettings: true), ct)),
        Action<OperatorIdRequest<CampaignRetryRequest>>("campaign.retry", "Explicitly retry one failed investigation inside a current approved area, then assess that result once. Retains the original failure, cumulative usage and completed work; unrelated queued tasks and follow-ups do not execute.", true, true,
            async (s, a, ct) => await App<CampaignApplication>(s).RetryAsync(a.Id, a.Request, ct)),
        Action<OperatorIdRequest<CampaignRetryStopRequest>>("campaign.retry.stop", "End an inactive focused retry without starting other work. Keeps its failure and usage history and leaves the campaign paused so the caller can deliberately continue with existing evidence.", true, false,
            async (s, a, ct) => await App<CampaignApplication>(s).StopRetryAsync(a.Id, a.Request, ct)),
        Action<OperatorCampaignVersionArgs>("campaign.pause", "Pause an investigation and retain completed research.", true, false,
            async (s, a, ct) => await App<CampaignApplication>(s).ControlAsync(a.Id, new("pause", a.ExpectedVersion), ct)),
        Action<OperatorCampaignVersionArgs>("campaign.cancel", "Stop an investigation while retaining its evidence and history.", true, false,
            async (s, a, ct) => await App<CampaignApplication>(s).ControlAsync(a.Id, new("cancel", a.ExpectedVersion), ct)),
        Action<OperatorIdRequest<CampaignBudgetChange>>("campaign.budget", "Deliberately revise an investigation's allowance. Saving it does not resume work.", true, false,
            async (s, a, ct) => await App<CampaignApplication>(s).BudgetAsync(a.Id, a.Request, ct)),
        Action<OperatorIdRequest<SetCampaignMilestoneRequest>>("campaign.milestone", "Set the next testable milestone within the same objective and approved research areas. Reassesses the current evidence without replacing the overall goal.", true, true,
            async (s, a, ct) => await App<CampaignApplication>(s).SetMilestoneAsync(a.Id, a.Request, ct)),
        Action<OperatorCampaignAreaArgs>("campaign.decide", "Approve, reject or defer a proposed research area using owner-delegated authority. Approval authorizes its routine work. For an already approved area, an explicit increased maxTasks revises its allowance without dispatching work; ordinary approve or resume does not expand it.", true, true,
            async (s, a, ct) => await App<CampaignApplication>(s).DecideAsync(a.CampaignId, a.ScopeId, new(a.Decision, a.MaxTasks), ct)),
        Action<OperatorCampaignDiscussionArgs>("campaign.discuss", "Open an independent explanation chat about a proposed area.", true, false,
            async (s, a, ct) => await App<CampaignApplication>(s).DiscussAsync(a.CampaignId, a.ScopeId, ct)),
        Action<OperatorCampaignLinkArgs>("campaign.link", "Follow existing research from another compatible conversation without duplicating it.", true, false,
            async (s, a, ct) => await App<CampaignApplication>(s).LinkConversationAsync(a.CampaignId, new(a.ConversationId), ct)),

        Action<OperatorEmptyArgs>("request.list", "Read agent submissions awaiting review or already accepted in the selected workspace.", false, false,
            async (s, _, ct) => await App<IntegrationApplication>(s).ListRequestsAsync(ct)),
        Action<OperatorIdArgs>("request.get", "Inspect an agent submission's complete payload, measurements and provenance before deciding.", false, false,
            async (s, a, ct) => await App<IntegrationApplication>(s).DetailAsync(a.Id, ct)),
        Action<OperatorRequestDecisionArgs>("request.decide", "Accept or reject agent evidence, experiment results, imports or research requests. Acceptance saves agent-reported evidence without verifying it.", true, true,
            DecideRequestAsync),
        Action<AgentExperimentRequest>("experiment.submit", "Submit a structured experiment in the selected workspace with measurements, criteria, artifacts and campaign provenance. Retains the actual agent identity and unverified status; accept it with request.decide, then campaign.resume.", true, false,
            async (s, a, ct) => await App<AgentApplication>(s).SubmitExperimentAsync(
                App<AgentActionContext>(s).Grant ?? throw GrantTokens.Unauthorized(), a, ct,
                (await App<WorkspaceScope>(s).RequireAsync(ct)).Id)),

        Action<OperatorConversationListArgs>("conversation.list", "List conversations in the selected workspace, including private chats when authorized by full control.", false, false,
            async (s, a, ct) => await App<ConversationApplication>(s).ListAsync(a.IncludeArchived, ct)),
        Action<OperatorIdArgs>("conversation.get", "Read a conversation's scope, parent and metadata.", false, false,
            async (s, a, ct) => await App<ConversationApplication>(s).RequireAsync(a.Id, ct, true)),
        Action<CreateConversationRequest>("conversation.create", "Create an independent chat with a chosen knowledge scope.", true, false,
            async (s, a, ct) => await App<ConversationApplication>(s).CreateAsync(a, ct)),
        Action<OperatorIdRequest<UpdateConversationRequest>>("conversation.update", "Rename, rescope, archive or restore a conversation.", true, false,
            async (s, a, ct) => await App<ConversationApplication>(s).UpdateAsync(a.Id, a.Request, ct)),
        Action<OperatorIdArgs>("conversation.messages", "Read the conversation's preserved messages and attachments metadata.", false, false,
            async (s, a, ct) => await App<ConversationApplication>(s).MessagesAsync(a.Id, ct)),
        Action<OperatorConversationChatArgs>("conversation.chat", "Ask about saved research or send an explicit unified research command and wait for its answer. The response runs independently of the connection; an interrupted action receipt links its accepted attempt. This may use the selected model or start research.", true, true,
            async (s, a, ct) => await App<AtlasApplication>(s).ChatConversationAsync(a.Id,
                new(a.Content, a.IncludeRelated, ConversationRequestId(s, a.RequestId), "auto", a.Attachments, true), ct)),
        Action<OperatorConversationStartArgs>("conversation.start", "Accept a conversation response and return its durable attempt immediately. It continues if the caller disconnects. Use conversation.execution to read progress and the eventual answer; explicit unified research commands retain their existing behavior.", true, true,
            async (s, a, ct) => await App<ConversationExecutionApplication>(s).StartAsync(a.ConversationId,
                new(a.Content, a.IncludeRelated, ConversationRequestId(s, a.RequestId), a.ContextProfile ?? "auto", a.Attachments, true), ct)),
        Action<OperatorConversationExecutionsArgs>("conversation.executions", "Read the latest saved response attempts in one conversation, including failures and previous regenerations. Does not run or retry a model call.", false, false,
            async (s, a, ct) => await App<ConversationExecutionApplication>(s).ListAsync(a.ConversationId, ct)),
        Action<OperatorConversationExecutionArgs>("conversation.execution", "Read a response attempt's current status, observed progress, partial draft, usage and saved answer. Repeated reads never replay the model request.", false, false,
            async (s, a, ct) => await App<ConversationExecutionApplication>(s).SnapshotAsync(a.ConversationId, a.ExecutionId, ct)),
        Action<OperatorConversationExecutionArgs>("conversation.stop", "Stop one accepted response attempt, preserving its original question, partial draft and attempt history. A completed answer stays completed.", true, false,
            async (s, a, ct) => await App<ConversationExecutionApplication>(s).StopAsync(a.ConversationId, a.ExecutionId, ct)),
        Action<OperatorConversationRetryArgs>("conversation.retry", "Explicitly retry or regenerate the answer to one original user message without duplicating its question. This starts a new paid attempt; use a new action idempotency key only when deliberately requesting it.", true, true,
            async (s, a, ct) => await App<ConversationExecutionApplication>(s).RetryAsync(a.ConversationId, a.MessageId,
                new(ConversationRequestId(s, a.RequestId)), ct)),
        Action<OperatorIdArgs>("conversation.activity", "Read a conversation's research activity and evidence changes.", false, false,
            async (s, a, ct) => await App<ConversationApplication>(s).ActivityAsync(a.Id, ct)),
        Action<OperatorConversationScopeArgs>("conversation.scope", "Inspect the saved knowledge used by a conversation.", false, false,
            async (s, a, ct) => await App<ConversationApplication>(s).ScopeAsync(a.Id, a.IncludeRelated, ct)),
        Action<OperatorIdRequest<BranchConversationRequest>>("conversation.branch", "Create a side discussion from a parent chat or message.", true, false,
            async (s, a, ct) => await App<ConversationApplication>(s).BranchAsync(a.Id, a.Request, ct)),
        Action<OperatorIdRequest<ShareConversationMessageRequest>>("conversation.share", "Send a selected completed answer back to its parent with provenance.", true, false,
            async (s, a, ct) => await App<ConversationApplication>(s).ShareToParentAsync(a.Id, a.Request, ct)),
        Action<OperatorConversationActionArgs>("conversation.action", "Execute or dismiss a saved research action card after reviewing its objective and version.", true, true,
            async (s, a, ct) => await App<ChatResearchApplication>(s).ExecuteAsync(a.ConversationId, a.MessageId, new(a.Dismiss), ct)),
        Action<OperatorConversationExportArgs>("conversation.export", "Export the full conversation as Markdown or JSON; large text remains available through its receipt.", false, false,
            async (s, a, ct) => await App<ConversationApplication>(s).ExportAsync(a.Id, a.Format, ct)),

        Action<OperatorOptionalNodeArgs>("import.list", "List imported documents in the selected workspace or one topic.", false, false,
            async (s, a, ct) => await App<ImportApplication>(s).ListAsync(a.NodeId, ct)),
        Action<CreateImportRequest>("import.create", "Import Markdown with optional organization instructions and start the normal analysis preview.", true, true,
            async (s, a, ct) => await App<ImportApplication>(s).CreateAsync(a, ct)),
        Action<OperatorIdArgs>("import.get", "Read an import's analysis, proposed hierarchy and evidence associations.", false, false,
            async (s, a, ct) => await App<ImportApplication>(s).DetailAsync(a.Id, ct)),
        Action<OperatorImportSourceArgs>("import.source", "Read the preserved original Markdown, optionally restricted to line ranges.", false, false,
            async (s, a, ct) => await App<ImportApplication>(s).SourceAsync(a.Id, a.StartLine, a.EndLine, ct)),
        Action<OperatorIdRequest<ApplyImportRequest>>("import.apply", "Apply selected import nodes and evidence associations after inspecting the proposed hierarchy.", true, false,
            async (s, a, ct) => await App<ImportApplication>(s).ApplyAsync(a.Id, a.Request, ct)),
        Action<OperatorIdArgs>("import.cancel", "Cancel import analysis without discarding its original document.", true, false,
            async (s, a, ct) => await App<ImportApplication>(s).CancelAsync(a.Id, ct)),
        Action<OperatorIdRequest<RetryImportRequest>>("import.retry", "Deliberately reanalyze an import, optionally revising its instructions.", true, true,
            async (s, a, ct) => await App<ImportApplication>(s).RetryAsync(a.Id, ct, a.Request)),
        Action<OperatorOptionalNodeArgs>("organization.list", "List organization previews for the workspace or a selected topic.", false, false,
            async (s, a, ct) => await App<OrganizationApplication>(s).ListAsync(a.NodeId, ct)),
        Action<CreateOrganizationRequest>("organization.create", "Analyze conceptual relationships and propose a revised research hierarchy.", true, true,
            async (s, a, ct) => await App<OrganizationApplication>(s).CreateAsync(a, ct)),
        Action<OperatorIdArgs>("organization.get", "Read the proposed hierarchy and its rationale before applying it.", false, false,
            async (s, a, ct) => await App<OrganizationApplication>(s).DetailAsync(a.Id, ct)),
        Action<OperatorIdRequest<ApplyOrganizationRequest>>("organization.apply", "Apply selected conceptual hierarchy changes using the preview's version guards.", true, false,
            async (s, a, ct) => await App<OrganizationApplication>(s).ApplyAsync(a.Id, a.Request, ct)),
        Action<OperatorIdArgs>("organization.cancel", "Cancel an organization analysis.", true, false,
            async (s, a, ct) => await App<OrganizationApplication>(s).CancelAsync(a.Id, ct)),
        Action<OperatorIdArgs>("organization.undo", "Undo an applied organization change when its history is still reversible.", true, false,
            async (s, a, ct) => await App<OrganizationApplication>(s).UndoAsync(a.Id, ct)),
        Action<OperatorIdArgs>("summary.get", "Read a maintained research summary and its freshness and evidence coverage.", false, false,
            async (s, a, ct) => await App<KnowledgeSummaryService>(s).GetAsync((await App<WorkspaceScope>(s).RequireAsync(ct)).Id, a.Id, ct)),
        Action<OperatorIdArgs>("summary.refresh", "Request a deliberate summary refresh using the selected provider and global allowance.", true, true,
            async (s, a, ct) => await App<SummaryMaintenance>(s).RefreshAsync((await App<WorkspaceScope>(s).RequireAsync(ct)).Id, a.Id, ct)),
        Action<OperatorIdArgs>("memory.get", "Read one conversation's maintained memory and coverage.", false, false,
            async (s, a, ct) => await App<ConversationMemoryService>(s).ReadAsync(a.Id, ct)),
        Action<OperatorIdArgs>("memory.compact", "Deliberately refresh conversation memory while preserving the original transcript.", true, true,
            async (s, a, ct) => await App<ConversationMemoryService>(s).CompactAsync(a.Id, ct)),
        Action<OperatorEmptyArgs>("graph.get", "Read the optional graph projection connection state.", false, false,
            (s, _, _) => Task.FromResult<object?>(App<OmnigraphProjection>(s).Status)),
        Action<OperatorEmptyArgs>("graph.sync", "Request synchronization of the saved research graph projection.", true, false,
            (s, _, _) => { var graph = App<OmnigraphProjection>(s); graph.RequestSync(); return Task.FromResult<object?>(graph.Status); })
    ];

    private static string ConversationRequestId(IServiceProvider services, string? requested)
    {
        if (!string.IsNullOrWhiteSpace(requested)) return requested;
        var actionId = App<AgentActionContext>(services).ActionId;
        if (string.IsNullOrWhiteSpace(actionId)) throw new InvalidOperationException("A delegated conversation requires an action receipt.");
        return "action:" + actionId;
    }

    private static async Task<object?> CreateCampaignAsync(IServiceProvider services, CreateCampaignRequest request, CancellationToken ct)
    {
        var runtime = App<WorkRuntime>(services); await runtime.Writes.WaitAsync(ct);
        try
        {
            var conversation = await App<ConversationApplication>(services).RequireAsync(request.ConversationId, ct);
            conversation.ContextProfile = App<ContextPolicy>(services).DefaultProfileId();
            var application = App<CampaignApplication>(services);
            var campaign = await application.StageCreateUnderGateAsync(request, ct, fromChat: true);
            await App<AtlasDb>(services).SaveChangesAsync(ct);
            return await application.DetailUnderGateAsync(campaign, ct);
        }
        finally { runtime.Writes.Release(); }
    }

    private static async Task<object?> DecideRequestAsync(IServiceProvider services, OperatorRequestDecisionArgs request, CancellationToken ct)
    {
        var workspace = await App<WorkspaceScope>(services).RequireAsync(ct);
        var item = await App<AtlasDb>(services).Set<AgentRequest>().AsNoTracking().SingleOrDefaultAsync(r => r.Id == request.Id && r.WorkspaceId == workspace.Id, ct)
            ?? throw AtlasProblem.NotFound("Agent request in the selected workspace");
        if (item.Kind == "investigation")
        {
            if (item.ProposalId is null) throw AtlasProblem.Conflict("This investigation has no saved proposal to review.");
            return await App<AtlasApplication>(services).DecideAsync(item.ProposalId, new(request.Approve ? "approve" : "reject"), ct);
        }
        return await App<IntegrationApplication>(services).DecideAsync(request.Id, new(request.Approve), ct, App<AgentActionContext>(services).Actor);
    }
}
