using Atlas.Api.Data;
using Atlas.Api.Research;
using Atlas.Api.Workspaces;

namespace Atlas.Api.Knowledge;

public static class KnowledgeEndpoints
{
    public static void MapKnowledgeEndpoints(this WebApplication app)
    {
        app.MapGet("/api/knowledge/search", async (string query, string? nodeId, int? limit,
            WorkspaceScope scope, AtlasDb db, WorkRuntime runtime, CancellationToken ct) =>
        {
            query = InputRules.Text(query, "Search query", 200);
            await runtime.Writes.WaitAsync(ct);
            try
            {
                var workspace = await scope.RequireAsync(ct);
                var node = await scope.RequireNodeAsync(nodeId ?? workspace.RootNodeId, ct);
                return await KnowledgeRetrieval.SearchAsync(db, node.Id, query, limit ?? 12, ct);
            }
            finally { runtime.Writes.Release(); }
        });
        app.MapGet("/api/knowledge/topics/{id}", async (string id, string? question,
            WorkspaceScope scope, ContextBuilder context, WorkRuntime runtime, CancellationToken ct) =>
        {
            await runtime.Writes.WaitAsync(ct);
            try
            {
                var node = await scope.RequireNodeAsync(id, ct);
                var focus = InputRules.Text(question ?? node.Question, "Topic question", 8000, false);
                var evidence = await context.BuildForQuestionAsync(id, focus, ct);
                return new { node.Id, node.Title, node.Category, node.Question, node.Summary, Context = evidence,
                    Notice = "A saved topic brief with selected evidence. A summary is derived guidance, not an independently verified finding." };
            }
            finally { runtime.Writes.Release(); }
        });
    }
}
