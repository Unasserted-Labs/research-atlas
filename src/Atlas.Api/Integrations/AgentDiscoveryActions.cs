using System.Text.Json;
using Atlas.Api.Discovery;

namespace Atlas.Api.Integrations;

public record AgentDiscoveryAction(string ConversationId, string MessageId, string ConceptId, string? NodeId = null);

public static class AgentDiscoveryActions
{
    public static IServiceCollection AddDiscoveryActions(this IServiceCollection services)
    {
        services.AddSingleton(new AtlasActionDefinition("discovery.save", "Save an explicitly selected conversational concept as a low-confidence note with its original source provenance. Does not start research.", typeof(AgentDiscoveryAction), true, false,
            async (provider, json, ct) => { var a = json.Deserialize<AgentDiscoveryAction>(AgentActionApplication.Json)!;
                return await provider.GetRequiredService<DiscoveryApplication>().SaveAsync(a.ConversationId, a.MessageId, a.ConceptId, new(a.NodeId), ct); }));
        services.AddSingleton(new AtlasActionDefinition("discovery.investigate", "Authorize one conceptual investigation selected from a conversation. Reuse an existing topic where appropriate and preserve source provenance; new unrelated areas still require decisions.", typeof(AgentDiscoveryAction), true, true,
            async (provider, json, ct) => { var a = json.Deserialize<AgentDiscoveryAction>(AgentActionApplication.Json)!;
                return await provider.GetRequiredService<DiscoveryApplication>().InvestigateAsync(a.ConversationId, a.MessageId, a.ConceptId, new(a.NodeId), ct); }));
        return services;
    }
}
