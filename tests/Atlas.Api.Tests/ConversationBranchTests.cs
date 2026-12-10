using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Atlas.Api.Backups;
using Atlas.Api.Context;
using Atlas.Api.Conversations;
using Atlas.Api.Data;
using Atlas.Api.Research;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Atlas.Api.Tests;

public sealed class ConversationBranchTests
{
    [Fact]
    public async Task Branching_keeps_originals_and_provenance_without_creating_knowledge_or_running_research()
    {
        using var host = new AtlasFactory(); using var client = host.CreateClient(); var root = await host.SetupAsync(client);
        var parent = await New(client, root, "Main investigation");
        var text = "A saved observation with limitations.\n" + new string('q', 9000) + "\nEXACT_ORIGINAL_END";
        var original = await Answer(host, parent, root, text, source: true);
        var child = await Good<Conversation>(await client.PostAsJsonAsync($"/api/conversations/{parent.Id}/branches", new BranchConversationRequest("Understand that observation", MessageId: original.Id)));
        Assert.Equal(parent.Id, child.ParentConversationId); Assert.Equal(original.Id, child.OriginMessageId);
        Assert.Equal("ask", child.Mode); Assert.Null(child.ProposalId); Assert.Null(child.LegacyNodeId); Assert.Equal(parent.ScopeNodeIds, child.ScopeNodeIds);
        var messages = (await client.GetFromJsonAsync<ChatMessage[]>($"/api/conversations/{child.Id}/messages"))!;
        var excerpt = Assert.Single(messages); Assert.Contains("bounded excerpt", excerpt.Content); Assert.Contains(parent.Title, excerpt.Content);
        Assert.DoesNotContain("EXACT_ORIGINAL_END", excerpt.Content); Assert.Equal(original.Citations, excerpt.Citations);
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Equal(text, (await db.Messages.SingleAsync(m => m.Id == original.Id)).Content);
        Assert.Equal(1, await db.Nodes.CountAsync()); Assert.Empty(await db.Calls.ToListAsync()); Assert.Empty(await db.Proposals.ToListAsync());
        Assert.Empty(await db.ResearchGoals.ToListAsync()); Assert.Empty(await db.Jobs.ToListAsync());
        Assert.Contains((await client.GetFromJsonAsync<Conversation[]>("/api/conversations"))!, c => c.Id == child.Id && c.ParentConversationId == parent.Id);
    }

    [Fact]
    public async Task Branches_can_narrow_scope_but_cannot_copy_broader_messages_or_widen_outside_the_parent()
    {
        using var host = new AtlasFactory(); using var client = host.CreateClient(); var root = await host.SetupAsync(client);
        var a = await AtlasFactory.CreateAsync(client, root, "Saved source provenance"); var b = await AtlasFactory.CreateAsync(client, root, "Queue ordering");
        var broad = await New(client, root); var narrow = await New(client, a);
        var broadMessage = await Answer(host, broad, root, "This earlier answer read the whole workspace.");
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync($"/api/conversations/{broad.Id}/branches", new BranchConversationRequest(ScopeNodeIds: [a], MessageId: broadMessage.Id))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync($"/api/conversations/{narrow.Id}/branches", new BranchConversationRequest(ScopeNodeIds: [root]))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync($"/api/conversations/{narrow.Id}/branches", new BranchConversationRequest(MessageId: broadMessage.Id))).StatusCode);
        var child = await Good<Conversation>(await client.PostAsJsonAsync($"/api/conversations/{narrow.Id}/branches", new BranchConversationRequest(OpeningQuestion: "  Explain the original source IDs.\n")));
        Assert.Equal(new[] { a }, child.ScopeNodeIds);
        Assert.Equal("  Explain the original source IDs.\n", Assert.Single((await client.GetFromJsonAsync<ChatMessage[]>($"/api/conversations/{child.Id}/messages"))!).Content);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PatchAsJsonAsync($"/api/conversations/{child.Id}", new UpdateConversationRequest(ScopeNodeIds: [b]))).StatusCode);
        var otherWorkspace = await Good<Workspace>(await client.PostAsJsonAsync("/api/workspaces", new { name = "Separate workspace", instructions = "Keep research separate.", seedExample = false }));
        client.DefaultRequestHeaders.Add("X-Atlas-Workspace", narrow.WorkspaceId);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync($"/api/conversations/{narrow.Id}/branches", new BranchConversationRequest(ScopeNodeIds: [otherWorkspace.RootNodeId]))).StatusCode);
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Empty(await db.Calls.ToListAsync()); Assert.Equal(3, await db.Conversations.CountAsync());
    }

    [Fact]
    public async Task Explicit_answer_sharing_is_idempotent_keeps_citations_and_starts_no_work()
    {
        using var host = new AtlasFactory(); using var client = host.CreateClient(); var root = await host.SetupAsync(client);
        var parent = await New(client, root);
        var child = await Good<Conversation>(await client.PostAsJsonAsync($"/api/conversations/{parent.Id}/branches", new BranchConversationRequest("Understand the constraints")));
        const string exact = "  A provisional conclusion.\nThe test still needs to run.\n";
        var original = await Answer(host, child, root, exact, source: true);
        var request = new ShareConversationMessageRequest(original.Id, "explicit-handoff");
        var first = await Good<SharedConversationMessage>(await client.PostAsJsonAsync($"/api/conversations/{child.Id}/share-to-parent", request));
        var repeated = await Good<SharedConversationMessage>(await client.PostAsJsonAsync($"/api/conversations/{child.Id}/share-to-parent", request));
        Assert.False(first.Reused); Assert.True(repeated.Reused); Assert.Equal(first.Message.Id, repeated.Message.Id);
        Assert.Equal(parent.Id, first.ConversationId); Assert.Equal(child.Id, first.SharedFromConversationId); Assert.Equal(original.Id, first.SharedFromMessageId);
        Assert.EndsWith(exact, first.Message.Content); Assert.Contains("not a new investigation", first.Message.Content);
        Assert.Equal(original.Citations, first.Message.Citations); Assert.Empty(first.Message.ProposalIds); Assert.Empty(first.Message.CampaignScopeIds);
        var other = await Answer(host, child, root, "A different answer.");
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"/api/conversations/{child.Id}/share-to-parent", new ShareConversationMessageRequest(other.Id, "explicit-handoff"))).StatusCode);
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Single(await db.Set<ConversationShare>().ToListAsync()); Assert.Single(await db.Messages.Where(m => m.ConversationId == parent.Id).ToListAsync());
        Assert.Empty(await db.Calls.ToListAsync()); Assert.Empty(await db.Proposals.ToListAsync()); Assert.Empty(await db.ResearchGoals.ToListAsync());
        var exported = (await client.GetFromJsonAsync<JsonObject>($"/api/conversations/{child.Id}/export?format=json"))!;
        Assert.Single(exported["shareReceipts"]!.AsArray());
    }

    [Fact]
    public async Task Sharing_revalidates_current_scope_and_archived_parents_do_not_delete_children()
    {
        using var host = new AtlasFactory(); using var client = host.CreateClient(); var root = await host.SetupAsync(client);
        var a = await AtlasFactory.CreateAsync(client, root, "Provenance"); var b = await AtlasFactory.CreateAsync(client, root, "Scheduling");
        var parent = await New(client, a);
        var child = await Good<Conversation>(await client.PostAsJsonAsync($"/api/conversations/{parent.Id}/branches", new BranchConversationRequest()));
        var original = await Answer(host, child, a, "Review the cited record before implementing this.", source: true);
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            (await db.Sources.SingleAsync(s => s.Id == original.Citations[0])).NodeId = b; await db.SaveChangesAsync();
        }
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"/api/conversations/{child.Id}/share-to-parent", new ShareConversationMessageRequest(original.Id))).StatusCode);
        await Good<Conversation>(await client.PatchAsJsonAsync($"/api/conversations/{parent.Id}", new UpdateConversationRequest(Archived: true)));
        var listed = (await client.GetFromJsonAsync<Conversation[]>("/api/conversations"))!;
        Assert.DoesNotContain(listed, c => c.Id == parent.Id); Assert.Contains(listed, c => c.Id == child.Id);
        Assert.Single((await client.GetFromJsonAsync<ChatMessage[]>($"/api/conversations/{child.Id}/messages"))!);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"/api/conversations/{parent.Id}/branches", new BranchConversationRequest())).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"/api/conversations/{child.Id}/share-to-parent", new ShareConversationMessageRequest(original.Id))).StatusCode);
        using var check = host.Services.CreateScope(); var database = check.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Empty(await database.Set<ConversationShare>().ToListAsync()); Assert.Empty(await database.Calls.ToListAsync());
    }

    [Fact]
    public async Task Format7_preserves_parent_original_and_shared_answer_references_and_rejects_cycles_atomically()
    {
        using var host = new AtlasFactory(); using var client = host.CreateClient(); var root = await host.SetupAsync(client);
        var parent = await New(client, root, "Main chat"); var original = await Answer(host, parent, root, "Original discussion context.");
        var child = await Good<Conversation>(await client.PostAsJsonAsync($"/api/conversations/{parent.Id}/branches", new BranchConversationRequest("Auxiliary chat", MessageId: original.Id)));
        var answer = await Answer(host, child, root, "A useful conclusion that remains provisional.", source: true);
        var shared = await Good<SharedConversationMessage>(await client.PostAsJsonAsync($"/api/conversations/{child.Id}/share-to-parent", new ShareConversationMessageRequest(answer.Id, "shared-once")));
        var backup = (await client.GetFromJsonAsync<JsonObject>("/api/export"))!; Assert.Equal(10, backup["formatVersion"]!.GetValue<int>());
        Assert.Single(backup["conversationShares"]!.AsArray());
        var invalid = backup.DeepClone().AsObject();
        invalid["conversations"]!.AsArray().Single(c => c!["id"]!.GetValue<string>() == parent.Id)!["parentConversationId"] = child.Id;
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/workspaces/restore", new { backup = invalid })).StatusCode);
        using (var scope = host.Services.CreateScope()) Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<AtlasDb>().Workspaces.CountAsync());
        var restored = await Good<BackupRestoreResult>(await client.PostAsJsonAsync("/api/workspaces/restore", new { backup }));
        using var copy = host.CreateClient(); copy.DefaultRequestHeaders.Add("X-Atlas-Workspace", restored.Workspace.Id);
        var conversations = (await copy.GetFromJsonAsync<Conversation[]>("/api/conversations"))!;
        var newParent = conversations.Single(c => c.Title == parent.Title); var newChild = conversations.Single(c => c.Title == child.Title);
        Assert.Equal(newParent.Id, newChild.ParentConversationId); Assert.NotEqual(parent.Id, newParent.Id); Assert.NotEqual(original.Id, newChild.OriginMessageId);
        using var check = host.Services.CreateScope(); var db = check.ServiceProvider.GetRequiredService<AtlasDb>();
        var receipt = await db.Set<ConversationShare>().SingleAsync(s => s.WorkspaceId == restored.Workspace.Id);
        Assert.Equal(newChild.Id, receipt.ChildConversationId); Assert.Equal(newParent.Id, receipt.ParentConversationId);
        Assert.NotEqual(answer.Id, receipt.SourceMessageId); Assert.NotEqual(shared.Message.Id, receipt.ParentMessageId);
        Assert.Equal(newChild.Id, (await db.Messages.SingleAsync(m => m.Id == receipt.SourceMessageId)).ConversationId);
        Assert.Equal(newParent.Id, (await db.Messages.SingleAsync(m => m.Id == receipt.ParentMessageId)).ConversationId);
        Assert.Empty(await db.Calls.ToListAsync());
    }

    [Fact]
    public async Task Additive_columns_keep_legacy_chats_and_messages_intact()
    {
        using var host = new AtlasFactory(); using var client = host.CreateClient(); var root = await host.SetupAsync(client);
        var parent = await New(client, root); var original = await Answer(host, parent, root, "Keep this original unchanged.");
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        await db.Database.ExecuteSqlRawAsync("DROP INDEX \"IX_Conversations_WorkspaceId_ParentConversationId\"");
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"Conversations\" DROP COLUMN \"ParentConversationId\"");
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"Conversations\" DROP COLUMN \"OriginMessageId\"");
        await ContextSchemaUpgrade.ApplyColumnsAsync(db); await ContextSchemaUpgrade.ApplyColumnsAsync(db); db.ChangeTracker.Clear();
        var preserved = await db.Conversations.SingleAsync(c => c.Id == parent.Id);
        Assert.Null(preserved.ParentConversationId); Assert.Null(preserved.OriginMessageId); Assert.Equal(parent.ScopeNodeIds, preserved.ScopeNodeIds);
        Assert.Equal(original.Content, (await db.Messages.SingleAsync(m => m.Id == original.Id)).Content);
    }

    private static async Task<Conversation> New(HttpClient client, string root, string title = "Parent discussion") =>
        await Good<Conversation>(await client.PostAsJsonAsync("/api/conversations", new CreateConversationRequest(Title: title, ScopeNodeIds: [root])));
    private static async Task<ChatMessage> Answer(AtlasFactory host, Conversation conversation, string node, string text, bool source = false)
    {
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        var message = new ChatMessage { ConversationId = conversation.Id, NodeId = node, ScopeNodeIds = [node], Role = "assistant", Content = text, ResponseStatus = "completed" };
        if (source)
        {
            var citation = new Source { NodeId = node, Title = "Stored unverified reference", Url = "https://example.org/provenance", Origin = "externalAgent", Excerpt = "An explicitly unverified source pointer." };
            db.Sources.Add(citation); message.Citations = [citation.Id];
        }
        db.Messages.Add(message); await db.SaveChangesAsync(); return message;
    }
    private static async Task<T> Good<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync()); return (await response.Content.ReadFromJsonAsync<T>())!;
    }
}
