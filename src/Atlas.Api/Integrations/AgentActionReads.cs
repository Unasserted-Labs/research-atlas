using System.Text.Json;
using Atlas.Api.Campaigns;
using Atlas.Api.Context;
using Atlas.Api.Conversations;
using Atlas.Api.Data;
using Atlas.Api.Knowledge;
using Atlas.Api.KnowledgeSummaries;
using Atlas.Api.Research;
using Atlas.Api.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Api.Integrations;

public record OperatorSearchArgs(string Query, string? NodeId = null, int? Limit = null);
public record OperatorTopicBriefArgs(string Id, string? Question = null);
public record OperatorKnowledgeArgs(string Tool, JsonElement Arguments, string? NodeId = null, string? ConversationId = null);
public record OperatorAttachmentArgs(string ConversationId, string AttachmentId);

public static partial class AgentActionCatalog
{
    private static IReadOnlyList<AtlasActionDefinition> ReadActions() =>
    [
        Action<OperatorSearchArgs>("knowledge.search", "Search saved research in the selected workspace or a topic subtree, without starting research.", false, false,
            async (s, a, ct) => await UnderReadGate(s, ct, async () =>
            {
                var query = InputRules.Text(a.Query, "Search query", 200);
                var scope = App<WorkspaceScope>(s); var workspace = await scope.RequireAsync(ct);
                var node = await scope.RequireNodeAsync(a.NodeId ?? workspace.RootNodeId, ct);
                return await KnowledgeRetrieval.SearchAsync(App<AtlasDb>(s), node.Id, query, a.Limit ?? 12, ct);
            })),
        Action<OperatorTopicBriefArgs>("knowledge.topic", "Read a question-focused topic brief with selected saved evidence and provenance.", false, false,
            async (s, a, ct) => await UnderReadGate(s, ct, async () =>
            {
                var node = await App<WorkspaceScope>(s).RequireNodeAsync(a.Id, ct);
                var focus = InputRules.Text(a.Question ?? node.Question, "Topic question", 8000, false);
                var evidence = await App<ContextBuilder>(s).BuildForQuestionAsync(a.Id, focus, ct);
                return new { node.Id, node.Title, node.Category, node.Question, node.Summary, Context = evidence,
                    Notice = "A saved topic brief with selected evidence. A summary is derived guidance, not an independently verified finding." };
            })),
        Action<OperatorKnowledgeArgs>("knowledge.read", "Read original saved knowledge through the existing reader: get_workspace_summary, get_topic_summary, list_subtopics, search_knowledge, get_findings, get_finding, get_experiments, get_decisions, get_source or get_import_excerpt. With conversationId, also search_conversation, get_chat_message or get_chat_attachment. Arguments use the selected reader's IDs, query and optional offset/length/limit.", false, false,
            async (s, a, ct) => await UnderReadGate(s, ct, async () =>
            {
                var workspace = await App<WorkspaceScope>(s).RequireAsync(ct);
                var root = await App<WorkspaceScope>(s).RequireNodeAsync(a.NodeId ?? workspace.RootNodeId, ct);
                if (a.ConversationId is not null) await App<ConversationApplication>(s).RequireAsync(a.ConversationId, ct, true);
                var nodes = await App<AtlasDb>(s).Nodes.AsNoTracking().Where(n => n.WorkspaceId == workspace.Id && n.ArchivedAt == null).ToListAsync(ct);
                var ids = ContextBuilder.Descendants(nodes, root.Id).Select(n => n.Id).ToArray();
                return (await App<KnowledgeReader>(s).ReadAsync(workspace.Id, ids, [root.Id], a.Tool, a.Arguments, ct, a.ConversationId)).Data;
            })),
        Action<OperatorEmptyArgs>("context.profiles", "Read available context profiles and the resolved global default.", false, false,
            (s, _, _) => Task.FromResult<object?>(App<ContextPolicy>(s).Profiles())),
        Action<OperatorIdRequest<MessageRequest>>("context.preview", "Preview context coverage for a proposed chat message and attachments without sending it or calling the model.", false, false,
            async (s, a, ct) =>
            {
                var content = ContextPolicy.Message(a.Request.Content);
                var attachments = ContextPolicy.ValidateAttachments(a.Request.Attachments);
                return await UnderReadGate(s, ct, async () =>
                {
                    var conversation = await App<ConversationApplication>(s).RequireAsync(a.Id, ct);
                    var workspace = await App<WorkspaceScope>(s).RequireAsync(ct);
                    return (await App<AdaptiveContextBuilder>(s).PrepareAsync(conversation, workspace,
                        a.Request with { Content = content }, attachments, ct)).Report;
                });
            }),
        Action<OperatorAttachmentArgs>("conversation.attachment", "Read a preserved original chat attachment, including its filename and content. Large originals are paged through the action receipt.", false, false,
            async (s, a, ct) =>
            {
                var conversation = await App<ConversationApplication>(s).RequireAsync(a.ConversationId, ct, true);
                var attachment = await App<AtlasDb>(s).Set<ChatAttachment>().AsNoTracking().SingleOrDefaultAsync(
                    f => f.Id == a.AttachmentId && f.ConversationId == a.ConversationId && f.WorkspaceId == conversation.WorkspaceId, ct)
                    ?? throw AtlasProblem.NotFound("Chat attachment");
                return new { attachment.Id, attachment.FileName, attachment.MediaType, attachment.Sha256,
                    attachment.ByteCount, attachment.CharacterCount, attachment.Content,
                    Notice = "Original conversation material; not imported research or independently verified evidence." };
            }),
        Action<OperatorIdArgs>("campaign.scope", "Resolve a saved proposed-area ID to its investigation and approval details.", false, false,
            async (s, a, ct) => await App<CampaignApplication>(s).DetailForScopeAsync(a.Id, ct)),
        Action<OperatorEmptyArgs>("summary.status", "Read the selected workspace's summary-maintenance runs, usage and effective global preferences.", false, false,
            async (s, _, ct) => await App<SummaryMaintenance>(s).SettingsAsync((await App<WorkspaceScope>(s).RequireAsync(ct)).Id, ct))
    ];

    private static async Task<object?> UnderReadGate(IServiceProvider services, CancellationToken ct, Func<Task<object?>> read)
    {
        var runtime = App<WorkRuntime>(services); await runtime.Writes.WaitAsync(ct);
        try { return await read(); }
        finally { runtime.Writes.Release(); }
    }
}
