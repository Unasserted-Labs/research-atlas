using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Atlas.Api.Conversations;
using Atlas.Api.Data;
using Atlas.Api.Discovery;
using Atlas.Api.Research;

namespace Atlas.Api.Tests;

public sealed class DiscoveryBackupTests
{
    private static async Task<T> Good<T>(HttpResponseMessage response)
    { Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync()); return (await response.Content.ReadFromJsonAsync<T>())!; }

    [Fact]
    public async Task Discoveries_roundtrip_with_typed_references_and_reject_a_topic_that_is_actually_a_message()
    {
        using var factory = new AtlasFactory(); using var owner = factory.CreateClient(); var root = await factory.SetupAsync(owner);
        var conversation = await Good<Conversation>(await owner.PostAsJsonAsync("/api/conversations", new CreateConversationRequest(ScopeNodeIds: [root])));
        factory.Engine.ChatHandler = (_, _) => Task.FromResult(new ChatOutput("Compare identifier strategies before choosing one.", [])
        {
            Discovery = new() { AnswerKind = "webSupported", Sources = [new("source", "Synthetic identity reference", "https://example.org/identity", "A controlled provider fixture.", DateTime.UtcNow)],
                Concepts = [new("concept", "Stable identifiers", "Identifiers can preserve the link to original evidence.", "Which identifier policy survives restore?", "This determines whether saved citations remain useful.", root, ["source"], [], "webSupported")] }
        });
        var reply = await Good<JsonElement>(await owner.PostAsJsonAsync($"/api/conversations/{conversation.Id}/messages", new MessageRequest("Explain identifier approaches.", Unified: true)));
        var message = reply.GetProperty("assistant").Deserialize<ChatMessage>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var concept = message.Discovery!.Concepts[0];
        var path = $"/api/conversations/{conversation.Id}/messages/{message.Id}/discoveries/{concept.Id}";
        var saved = await Good<DiscoveryActionResult>(await owner.PostAsJsonAsync(path + "/save", new DiscoveryActionRequest()));
        var investigated = await Good<DiscoveryActionResult>(await owner.PostAsJsonAsync(path + "/investigate", new DiscoveryActionRequest()));
        Assert.NotNull(saved.FindingId); Assert.NotNull(investigated.CampaignId);
        var backup = (await owner.GetFromJsonAsync<JsonObject>("/api/export"))!;
        var result = await Good<JsonElement>(await owner.PostAsJsonAsync("/api/workspaces/restore", new { backup }));
        using var copy = factory.CreateClient(); copy.DefaultRequestHeaders.Add("X-Atlas-Workspace", result.GetProperty("workspace").GetProperty("id").GetString());
        var copied = (await copy.GetFromJsonAsync<JsonObject>("/api/export"))!;
        var original = copied["messages"]!.AsArray().Single(m => m!["discovery"] is not null)!;
        var discovery = original["discovery"]!;
        Assert.Equal(original["id"]!.GetValue<string>(), discovery["originMessageId"]!.GetValue<string>());
        Assert.NotEqual(message.Id, discovery["originMessageId"]!.GetValue<string>());
        Assert.Equal(original["conversationId"]!.GetValue<string>(), discovery["originConversationId"]!.GetValue<string>());
        Assert.Equal("https://example.org/identity", discovery["sources"]![0]!["url"]!.GetValue<string>());
        var restoredConcept = discovery["concepts"]![0]!;
        Assert.NotEqual(saved.FindingId, restoredConcept["saved"]!["findingId"]!.GetValue<string>());
        Assert.Equal(copied["campaigns"]![0]!["id"]!.GetValue<string>(), restoredConcept["investigation"]!["campaignId"]!.GetValue<string>());
        await Good<JsonElement>(await copy.PostAsJsonAsync("/api/workspaces/restore/validate", new { backup = copied }));
        restoredConcept["relatedNodeId"] = original["id"]!.GetValue<string>();
        Assert.Equal(HttpStatusCode.BadRequest, (await copy.PostAsJsonAsync("/api/workspaces/restore", new { backup = copied })).StatusCode);
    }
}
