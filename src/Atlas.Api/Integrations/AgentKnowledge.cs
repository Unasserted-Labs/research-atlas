using System.Text.Json;
using Atlas.Api.Knowledge;
using Atlas.Api.Research;

namespace Atlas.Api.Integrations;

public record AgentKnowledgeRequest(string Tool, JsonElement Arguments);

public sealed partial class AgentApplication
{
    public async Task<object> ReadKnowledgeAsync(IntegrationGrant grant, AgentKnowledgeRequest request,
        KnowledgeReader reader, CancellationToken ct)
    {
        GrantAuthorization.RequireCapability(grant, "read");
        if (!ReadOnlyKnowledgeSession.Definitions.Any(d => d.Name == request.Tool) || request.Tool.StartsWith("get_chat", StringComparison.Ordinal) || request.Tool == "search_conversation")
            throw AtlasProblem.Invalid("Choose a supported saved-knowledge read tool. Agent grants do not expose private chat attachments.");
        await runtime.Writes.WaitAsync(ct);
        try
        {
            // Recheck grant revocation and current descendants immediately before every read.
            var scope = await authorization.ScopeAsync(grant, ct);
            var result = await reader.ReadAsync(grant.WorkspaceId, scope.Select(n => n.Id).ToArray(),
                [grant.ScopeNodeId], request.Tool, request.Arguments, ct);
            var maximum = Math.Clamp(configuration.GetValue("Integrations:ContextCharacters", 32000), 8000, 64000);
            if (JsonSerializer.Serialize(result.Data, Json).Length > maximum)
                throw AtlasProblem.Invalid("This response exceeds the configured context size. Request fewer records or a shorter excerpt range.");
            return result.Data;
        }
        finally { runtime.Writes.Release(); }
    }
}
