using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Atlas.Api.Conversations;
using Atlas.Api.Data;
using Atlas.Api.Research;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Atlas.Api.Tests;

public sealed class ConversationTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static async Task<T> Success<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }
    private static Task<Conversation> New(HttpClient client, string root, string mode = "ask", string? proposal = null) =>
        Create(client, new(Mode: mode, ScopeNodeIds: [root], ProposalId: proposal));
    private static async Task<Conversation> Create(HttpClient client, CreateConversationRequest request) =>
        await Success<Conversation>(await client.PostAsJsonAsync("/api/conversations", request));
    private static async Task<JsonElement> Send(HttpClient client, Conversation chat, string content, string? requestId = null) =>
        await Success<JsonElement>(await client.PostAsJsonAsync($"/api/conversations/{chat.Id}/messages", new MessageRequest(content, RequestId: requestId)));

    [Fact]
    public async Task Independent_Ask_chats_isolate_history_and_request_ids_and_cannot_create_proposals_even_with_misbehaving_model()
    {
        using var factory = new AtlasFactory(); using var client = factory.CreateClient(); var root = await factory.SetupAsync(client);
        var first = await New(client, root); var second = await New(client, root);
        var calls = 0;
        factory.Engine.ChatHandler = (input, _) =>
        {
            calls++; Assert.Equal("ask", input.Mode);
            if (input.Question == "Research a different question") Assert.Empty(input.History);
            return Task.FromResult(new ChatOutput("A saved-knowledge explanation.", [], [new("Must not start", "Should not be proposed?", "Not authorized")]));
        };
        var firstReply = await Send(client, first, "Research the initial question", "same-client-request");
        var retry = await Send(client, first, "Research the initial question", "same-client-request");
        var secondReply = await Send(client, second, "Research a different question", "same-client-request");
        Assert.Equal(firstReply.GetProperty("assistant").GetProperty("id").GetString(), retry.GetProperty("assistant").GetProperty("id").GetString());
        Assert.NotEqual(firstReply.GetProperty("assistant").GetProperty("id").GetString(), secondReply.GetProperty("assistant").GetProperty("id").GetString());
        Assert.Equal(2, calls);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"/api/conversations/{first.Id}/messages", new MessageRequest("Changed", RequestId: "same-client-request"))).StatusCode);
        Assert.Equal(2, (await client.GetFromJsonAsync<ChatMessage[]>($"/api/conversations/{first.Id}/messages"))!.Length);
        Assert.Empty((await client.GetFromJsonAsync<ChatMessage[]>($"/api/nodes/{root}/messages"))!);
        using var scope = factory.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Empty(await db.Proposals.ToListAsync()); Assert.Empty(await db.Jobs.ToListAsync()); Assert.Empty(await db.ResearchGoals.ToListAsync());
        Assert.Single(await db.Nodes.ToListAsync()); Assert.Equal(2, await db.Calls.CountAsync());
        Assert.Equal("Research the initial question", (await db.Conversations.SingleAsync(c => c.Id == first.Id)).Title);
    }

    [Fact]
    public async Task Research_mode_records_real_proposals_and_delivers_work_to_its_originating_thread_without_polluting_another_chat()
    {
        using var factory = new AtlasFactory(); using var client = factory.CreateClient(); var root = await factory.SetupAsync(client);
        var research = await New(client, root, "research"); var unrelated = await New(client, root);
        factory.Engine.ChatHandler = (_, _) => Task.FromResult(new ChatOutput("Review this research direction.", [], [new("Source provenance", "What makes source provenance inspectable?", "Clarifies trust")]));
        var response = await Send(client, research, "Research source provenance");
        var proposalId = Assert.Single(response.GetProperty("assistant").GetProperty("proposalIds").EnumerateArray()).GetString()!;
        var goal = response.GetProperty("assistant").GetProperty("goalId").GetString()!;
        Assert.Equal(2, (await client.GetFromJsonAsync<ResearchActivity[]>($"/api/conversations/{research.Id}/activity"))!.Length);
        Assert.Empty((await client.GetFromJsonAsync<ResearchActivity[]>($"/api/conversations/{unrelated.Id}/activity"))!);
        var accepted = await Success<JsonElement>(await client.PostAsJsonAsync($"/api/proposals/{proposalId}/decision", new { decision = "approve" }));
        var jobId = accepted.GetProperty("job").GetProperty("id").GetString()!;
        using var worker = ActivatorUtilities.CreateInstance<ResearchWorker>(factory.Services);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            for (var i = 0; i < 200; i++)
            {
                var events = (await client.GetFromJsonAsync<ResearchActivity[]>($"/api/conversations/{research.Id}/activity"))!;
                if (events.Any(e => e.JobId == jobId && e.Kind == "completed")) break;
                await Task.Delay(25);
            }
            var complete = Assert.Single((await client.GetFromJsonAsync<ResearchActivity[]>($"/api/conversations/{research.Id}/activity"))!, e => e.JobId == jobId && e.Kind == "completed");
            Assert.NotEmpty(complete.FindingIds); Assert.Equal(research.Id, complete.ConversationId); Assert.Equal(research.Id, complete.OriginConversationId);
        }
        finally { await worker.StopAsync(CancellationToken.None); }
        Assert.Empty((await client.GetFromJsonAsync<ResearchActivity[]>($"/api/conversations/{unrelated.Id}/activity"))!);
        using var scope = factory.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Equal(research.Id, (await db.ResearchGoals.SingleAsync(g => g.Id == goal)).OriginConversationId);
        Assert.Single(await db.Jobs.ToListAsync());
    }

    [Fact]
    public async Task Multi_scope_discussion_excludes_unselected_evidence_and_restricts_history_after_scope_change()
    {
        using var factory = new AtlasFactory(); using var client = factory.CreateClient(); var root = await factory.SetupAsync(client);
        var a = await AtlasFactory.CreateAsync(client, root, "A"); var b = await AtlasFactory.CreateAsync(client, root, "B"); var c = await AtlasFactory.CreateAsync(client, root, "C");
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            db.Findings.AddRange(new Finding { NodeId = a, Text = "ALPHA_FACT" }, new Finding { NodeId = b, Text = "BETA_FACT" }, new Finding { NodeId = c, Text = "GAMMA_PRIVATE" });
            await db.SaveChangesAsync();
        }
        var conversation = await Create(client, new(ScopeNodeIds: [a, b]));
        await Send(client, conversation, "Compare the selected evidence");
        Assert.Contains("ALPHA_FACT", factory.Engine.LastChat!.Context); Assert.Contains("BETA_FACT", factory.Engine.LastChat.Context); Assert.DoesNotContain("GAMMA_PRIVATE", factory.Engine.LastChat.Context);
        await Success<Conversation>(await client.PatchAsJsonAsync($"/api/conversations/{conversation.Id}", new UpdateConversationRequest(ScopeNodeIds: [a])));
        await Send(client, conversation, "Now focus on the first topic");
        Assert.Empty(factory.Engine.LastChat!.History); Assert.DoesNotContain("BETA_FACT", factory.Engine.LastChat.Context);
        var other = await Success<Workspace>(await client.PostAsJsonAsync("/api/workspaces", new { name = "Other workspace", instructions = "", seedExample = false }));
        client.DefaultRequestHeaders.Add("X-Atlas-Workspace", conversation.WorkspaceId);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PatchAsJsonAsync($"/api/conversations/{conversation.Id}", new UpdateConversationRequest(ScopeNodeIds: [other.RootNodeId]))).StatusCode);
        client.DefaultRequestHeaders.Remove("X-Atlas-Workspace"); client.DefaultRequestHeaders.Add("X-Atlas-Workspace", other.Id);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/conversations/{conversation.Id}/messages")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/conversations/{conversation.Id}/export?format=json")).StatusCode);
    }

    [Fact]
    public async Task Proposal_discussion_is_reused_read_only_and_refs_only_actual_in_scope_records_with_review_age()
    {
        using var factory = new AtlasFactory(); using var client = factory.CreateClient(); var root = await factory.SetupAsync(client);
        var side = await AtlasFactory.CreateAsync(client, root, "Different scope");
        string ownId, otherId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            var own = new Proposal { ParentNodeId = root, Title = "Inspect provenance", Question = "How do citations support conclusions?", Rationale = "Needs a clear contract", CreatedAt = DateTime.UtcNow.AddHours(-8) };
            var other = new Proposal { ParentNodeId = side, Title = "Elsewhere", Question = "Other question", Rationale = "Other reason" };
            db.Proposals.AddRange(own, other); await db.SaveChangesAsync(); ownId = own.Id; otherId = other.Id;
        }
        var discussion = await New(client, root, proposal: ownId);
        var repeated = await New(client, root, proposal: ownId);
        Assert.Equal(discussion.Id, repeated.Id);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PatchAsJsonAsync($"/api/conversations/{discussion.Id}", new UpdateConversationRequest(Mode: "research"))).StatusCode);
        factory.Engine.ChatHandler = (input, _) =>
        {
            Assert.Contains("APPROVAL [" + ownId + "]", input.Context); Assert.Contains("Status: pending", input.Context);
            return Task.FromResult(new ChatOutput("The saved proposal explains the missing provenance contract.", [], [new("Do not create", "No new work", "Ask only")], [ownId, "invented-record"]));
        };
        var reply = await Send(client, discussion, "What needs approval and why?");
        Assert.Equal(ownId, Assert.Single(reply.GetProperty("assistant").GetProperty("proposalIds").EnumerateArray()).GetString());
        await Success<JsonElement>(await client.PostAsJsonAsync($"/api/proposals/{ownId}/decision", new { decision = "defer" }));
        await Success<JsonElement>(await client.PostAsJsonAsync($"/api/proposals/{ownId}/decision", new { decision = "pending" }));
        using var check = factory.Services.CreateScope(); var database = check.ServiceProvider.GetRequiredService<AtlasDb>();
        var proposal = await database.Proposals.SingleAsync(p => p.Id == ownId);
        Assert.True(proposal.ReviewRequestedAt > proposal.CreatedAt); Assert.Equal(proposal.ReviewRequestedAt, proposal.StatusChangedAt);
        Assert.Equal(2, await database.Proposals.CountAsync()); Assert.Empty(await database.Jobs.ToListAsync()); Assert.Empty(await database.ResearchGoals.ToListAsync());
    }

    [Fact]
    public async Task Conversation_export_and_format4_backup_preserve_and_remap_chat_citations_references_and_origin()
    {
        using var factory = new AtlasFactory(); using var client = factory.CreateClient(); var root = await factory.SetupAsync(client);
        string citationId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            var source = new Source { NodeId = root, Title = "Saved documentation", Url = "https://example.com/guide", Excerpt = "Stored supporting context." };
            db.Sources.Add(source); await db.SaveChangesAsync(); citationId = source.Id;
        }
        var research = await New(client, root, "research");
        factory.Engine.ChatHandler = (_, _) => Task.FromResult(new ChatOutput("An explanation supported by the saved reference.", [citationId], [new("A useful direction", "Which implementation tradeoff remains?", "Resolve the documented limitation")]));
        await Send(client, research, "Investigate the documented limitation", "request-stable");
        var md = await client.GetAsync($"/api/conversations/{research.Id}/export?format=md");
        Assert.Equal("text/markdown", md.Content.Headers.ContentType!.MediaType); Assert.Contains("attachment", md.Content.Headers.ContentDisposition!.ToString());
        var text = await md.Content.ReadAsStringAsync(); Assert.Contains("https://example.com/guide", text); Assert.Contains("A useful direction", text); Assert.Contains("Investigate the documented limitation", text);
        var json = await client.GetFromJsonAsync<JsonObject>($"/api/conversations/{research.Id}/export?format=json");
        Assert.Equal(research.Id, json!["conversation"]!["id"]!.GetValue<string>()); Assert.Equal(2, json["messages"]!.AsArray().Count);
        Assert.All(json["messages"]!.AsArray(), message => Assert.EndsWith("Z", message!["createdAt"]!.GetValue<string>()));
        Assert.EndsWith("Z", json["conversation"]!["createdAt"]!.GetValue<string>());
        Assert.All(text.Split('\n').Where(line => line.StartsWith("## You —") || line.StartsWith("## Atlas —")), line => Assert.EndsWith("Z", line.TrimEnd()));
        var backup = (await client.GetFromJsonAsync<JsonObject>("/api/export"))!;
        Assert.Equal(10, backup["formatVersion"]!.GetValue<int>()); Assert.NotEmpty(backup["conversations"]!.AsArray());
        var restored = await Success<JsonElement>(await client.PostAsJsonAsync("/api/workspaces/restore", new { backup }));
        using var copy = factory.CreateClient(); copy.DefaultRequestHeaders.Add("X-Atlas-Workspace", restored.GetProperty("workspace").GetProperty("id").GetString());
        var conversations = (await copy.GetFromJsonAsync<Conversation[]>("/api/conversations"))!;
        var cloned = Assert.Single(conversations, c => c.Title == "Investigate the documented limitation"); Assert.NotEqual(research.Id, cloned.Id);
        var messages = (await copy.GetFromJsonAsync<ChatMessage[]>($"/api/conversations/{cloned.Id}/messages"))!;
        Assert.All(messages, m => Assert.Equal(cloned.Id, m.ConversationId));
        var assistant = Assert.Single(messages, m => m.Role == "assistant"); Assert.NotEqual(citationId, Assert.Single(assistant.Citations)); Assert.Single(assistant.ProposalIds);
        var exportedCopy = (await copy.GetFromJsonAsync<JsonObject>("/api/export"))!;
        Assert.Contains(exportedCopy["goals"]!.AsArray(), g => g!["originConversationId"]!.GetValue<string>() == cloned.Id);
        var bad = backup.DeepClone().AsObject(); bad["messages"]![0]!["conversationId"] = "missing-conversation";
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/workspaces/restore", new { backup = bad })).StatusCode);
    }

    [Fact]
    public async Task Legacy_history_migrates_once_and_older_backups_create_scoped_conversations_without_jobs()
    {
        using var factory = new AtlasFactory(); using var client = factory.CreateClient(); var root = await factory.SetupAsync(client);
        string legacyId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            var message = new ChatMessage { NodeId = root, Content = "A saved historical observation", ScopeNodeIds = [root], CreatedAt = DateTime.UtcNow.AddDays(-3) };
            db.Messages.Add(message); await db.SaveChangesAsync(); legacyId = message.Id;
        }
        var first = Assert.Single((await client.GetFromJsonAsync<Conversation[]>("/api/conversations"))!);
        var second = Assert.Single((await client.GetFromJsonAsync<Conversation[]>("/api/conversations"))!);
        Assert.Equal(first.Id, second.Id); Assert.Equal(root, first.LegacyNodeId);
        Assert.Equal(legacyId, Assert.Single((await client.GetFromJsonAsync<ChatMessage[]>($"/api/conversations/{first.Id}/messages"))!).Id);
        var backup = (await client.GetFromJsonAsync<JsonObject>("/api/export"))!;
        backup["formatVersion"] = 3; backup.Remove("conversations");
        foreach (var message in backup["messages"]!.AsArray()) { message!.AsObject().Remove("conversationId"); message.AsObject().Remove("proposalIds"); }
        var restored = await Success<JsonElement>(await client.PostAsJsonAsync("/api/workspaces/restore", new { backup }));
        using var copy = factory.CreateClient(); copy.DefaultRequestHeaders.Add("X-Atlas-Workspace", restored.GetProperty("workspace").GetProperty("id").GetString());
        var converted = Assert.Single((await copy.GetFromJsonAsync<Conversation[]>("/api/conversations"))!);
        Assert.Equal("research", converted.Mode); Assert.NotEqual(first.Id, converted.Id);
        Assert.Equal("A saved historical observation", Assert.Single((await copy.GetFromJsonAsync<ChatMessage[]>($"/api/conversations/{converted.Id}/messages"))!).Content);
        using var check = factory.Services.CreateScope(); var database = check.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Empty(await database.Jobs.ToListAsync()); Assert.Empty(await database.ResearchGoals.ToListAsync()); Assert.Empty(await database.Calls.ToListAsync());
    }

    [Fact]
    public async Task An_origin_message_cannot_be_assigned_to_another_conversation_even_at_the_same_node()
    {
        using var factory = new AtlasFactory(); using var client = factory.CreateClient(); var root = await factory.SetupAsync(client);
        var first = await New(client, root); var second = await New(client, root);
        var sent = await Send(client, first, "A question in the first thread");
        var messageId = sent.GetProperty("user").GetProperty("id").GetString()!;
        using var scope = factory.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        var workflow = scope.ServiceProvider.GetRequiredService<WorkflowService>(); var node = await db.Nodes.SingleAsync(n => n.Id == root);
        var error = await Assert.ThrowsAsync<AtlasProblem>(() => workflow.StageRequestedAsync(node, "A wrong origin", "chat", default, messageId, originConversationId: second.Id));
        Assert.Equal(400, error.Status); Assert.Empty(db.ResearchGoals.Local);
    }
}
