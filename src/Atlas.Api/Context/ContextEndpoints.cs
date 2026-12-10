using System.Text;
using Atlas.Api.Conversations;
using Atlas.Api.Data;
using Atlas.Api.Research;
using Atlas.Api.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Api.Context;

public static class ContextEndpoints
{
    public static void MapAdaptiveContextEndpoints(this WebApplication app)
    {
        app.MapGet("/api/context/profiles", (ContextPolicy policy) => policy.Profiles());
        app.MapPost("/api/conversations/{id}/context-preview", async (string id, MessageRequest request,
            ConversationApplication conversations, WorkspaceScope workspaces, AdaptiveContextBuilder contexts, WorkRuntime runtime, CancellationToken ct) =>
        {
            var content = ContextPolicy.Message(request.Content);
            var attachments = ContextPolicy.ValidateAttachments(request.Attachments);
            await runtime.Writes.WaitAsync(ct);
            try
            {
                var conversation = await conversations.RequireAsync(id, ct);
                var workspace = await workspaces.RequireAsync(ct);
                return (await contexts.PrepareAsync(conversation, workspace, request with { Content = content }, attachments, ct)).Report;
            }
            finally { runtime.Writes.Release(); }
        });
        app.MapGet("/api/conversations/{id}/attachments/{attachmentId}", async (string id, string attachmentId,
            ConversationApplication conversations, AtlasDb db, CancellationToken ct) =>
        {
            var conversation = await conversations.RequireAsync(id, ct, true);
            var attachment = await db.Set<ChatAttachment>().AsNoTracking().SingleOrDefaultAsync(a => a.Id == attachmentId
                && a.ConversationId == id && a.WorkspaceId == conversation.WorkspaceId, ct) ?? throw AtlasProblem.NotFound("Chat attachment");
            // A download disposition prevents Markdown or JSON being interpreted as UI.
            return Results.File(Encoding.UTF8.GetBytes(attachment.Content), attachment.MediaType + "; charset=utf-8", attachment.FileName);
        });
        app.MapGet("/api/conversations/{id}/memory", (string id, ConversationMemoryService service, CancellationToken ct) => service.ReadAsync(id, ct));
        app.MapPost("/api/conversations/{id}/compact", (string id, ConversationMemoryService service, CancellationToken ct) => service.CompactAsync(id, ct));
    }
}
