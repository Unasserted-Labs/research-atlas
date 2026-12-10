using Atlas.Api.Discovery;
using Atlas.Api.Research;

namespace Atlas.Api.Backups;

internal static class DiscoveryBackup
{
    public static void Validate(BackupSnapshot data)
    {
        var messages = data.Messages.ToDictionary(m => m.Id);
        var findings = data.Nodes.SelectMany(n => n.Findings).ToDictionary(f => f.Id);
        var tasks = data.CampaignTasks.ToDictionary(t => t.Id);
        var maps = Maps(data, id => id);
        foreach (var message in data.Messages.Where(m => m.Discovery is not null))
        {
            var discovery = message.Discovery!;
            _ = DiscoveryPersistence.RemapForRestore(discovery, maps.Nodes, maps.Sources, maps.Findings, maps.Conversations, maps.Messages, maps.Campaigns, maps.Tasks);
            var origin = messages[discovery.OriginMessageId];
            if (origin.Role != "assistant" || origin.ConversationId != discovery.OriginConversationId || origin.Discovery is null)
                throw AtlasProblem.Invalid("A conversational discovery has an inconsistent original message.");
            foreach (var concept in discovery.Concepts)
            {
                if (concept.Saved is { } saved && findings[saved.FindingId].NodeId != saved.NodeId)
                    throw AtlasProblem.Invalid("A saved conversational concept points to a note in another topic.");
                if (concept.Investigation is { } investigation && (tasks[investigation.TaskId].CampaignId != investigation.CampaignId || tasks[investigation.TaskId].NodeId != investigation.NodeId))
                    throw AtlasProblem.Invalid("A conversational investigation references a mismatched campaign or topic.");
            }
        }
    }

    // Call before remapping any entities: the typed key sets must describe the
    // original identities, so a message ID cannot masquerade as a topic ID.
    public static void Remap(BackupSnapshot data, Func<string, string> map)
    {
        var maps = Maps(data, map);
        foreach (var message in data.Messages)
            message.Discovery = DiscoveryPersistence.RemapForRestore(message.Discovery, maps.Nodes, maps.Sources, maps.Findings,
                maps.Conversations, maps.Messages, maps.Campaigns, maps.Tasks);
    }

    private sealed record ReferenceMaps(IReadOnlyDictionary<string, string> Nodes, IReadOnlyDictionary<string, string> Sources,
        IReadOnlyDictionary<string, string> Findings, IReadOnlyDictionary<string, string> Conversations, IReadOnlyDictionary<string, string> Messages,
        IReadOnlyDictionary<string, string> Campaigns, IReadOnlyDictionary<string, string> Tasks);
    private static ReferenceMaps Maps(BackupSnapshot data, Func<string, string> map)
    {
        Dictionary<string, string> Of(IEnumerable<string> ids) => ids.ToDictionary(id => id, map, StringComparer.Ordinal);
        return new(Of(data.Nodes.Select(n => n.Id)), Of(data.Nodes.SelectMany(n => n.Sources).Select(s => s.Id)),
            Of(data.Nodes.SelectMany(n => n.Findings).Select(f => f.Id)), Of(data.Conversations.Select(c => c.Id)),
            Of(data.Messages.Select(m => m.Id)), Of(data.Campaigns.Select(c => c.Id)), Of(data.CampaignTasks.Select(t => t.Id)));
    }
}
