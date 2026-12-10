using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Atlas.Api.Context;
using Atlas.Api.Conversations;
using Atlas.Api.Data;
using Atlas.Api.Research;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Atlas.Api.Tests;

public sealed class AdaptiveContextTests
{
    [Fact]
    public async Task Long_messages_are_verbatim_and_storage_limit_does_not_silently_limit_model_context()
    {
        using var factory = new AtlasFactory(); using var client = factory.CreateClient(); var root = await factory.SetupAsync(client);
        var conversation = await Create(client, root, "extended");
        var text = "\n  Original research notes\n" + new string('x', 99_940) + "\n\tLAST_LINE\n  ";
        var preview = await Good<ContextReport>(await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/context-preview", new MessageRequest(text)));
        Assert.True(preview.Fits); Assert.True(preview.CurrentMessageTokens > 30_000); Assert.Null(factory.Engine.LastChat);
        using (var scope = factory.Services.CreateScope()) Assert.Empty(await scope.ServiceProvider.GetRequiredService<AtlasDb>().Calls.ToListAsync());
        var sent = await Good<JsonElement>(await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/messages", new MessageRequest(text, RequestId: "large-original")));
        Assert.Equal(ContextPolicy.Hash(text), ContextPolicy.Hash(sent.GetProperty("user").GetProperty("content").GetString()!));
        Assert.Equal(ContextPolicy.Hash(text), ContextPolicy.Hash(factory.Engine.LastChat!.Question));
        using (var scope = factory.Services.CreateScope())
            Assert.Equal("Original research notes", (await scope.ServiceProvider.GetRequiredService<AtlasDb>().Conversations.SingleAsync(c => c.Id == conversation.Id)).Title);
        Assert.Equal("extended", sent.GetProperty("assistant").GetProperty("contextReport").GetProperty("profile").GetString());
        var rejected = await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/messages", new MessageRequest(new string('y', 100_001)));
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Equal(ContextPolicy.Hash(text), ContextPolicy.Hash(factory.Engine.LastChat.Question));
        var messages = await client.GetFromJsonAsync<ChatMessage[]>($"/api/conversations/{conversation.Id}/messages"); Assert.Equal(2, messages!.Length);
    }

    [Fact]
    public async Task Too_large_current_message_produces_visible_preflight_without_a_call_or_partial_message()
    {
        using var factory = new AtlasFactory(); using var client = factory.CreateClient(); var root = await factory.SetupAsync(client);
        var conversation = await Create(client, root, "economy"); var text = new string('x', 60_000);
        var report = await Good<ContextReport>(await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/context-preview", new MessageRequest(text)));
        Assert.False(report.Fits); Assert.Contains(report.Notices, n => n.Contains("No part of the message"));
        var response = await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/messages", new MessageRequest(text));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode); Assert.Null(factory.Engine.LastChat);
        using var scope = factory.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Empty(await db.Calls.ToListAsync()); Assert.Empty(await db.Messages.ToListAsync()); Assert.Empty(await db.Set<ChatAttachment>().ToListAsync());
        var profiles = (await client.GetFromJsonAsync<ContextProfiles>("/api/context/profiles"))!;
        Assert.False(profiles.Profiles.Single(p => p.Id == "maximum").Available); Assert.Null(profiles.ModelContextTokens);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PatchAsJsonAsync($"/api/conversations/{conversation.Id}", new UpdateConversationRequest(ContextProfile: "maximum"))).StatusCode);
    }

    [Fact]
    public async Task Documents_are_preserved_exactly_without_becoming_research_and_survive_export_restore()
    {
        using var factory = new AtlasFactory(); using var client = factory.CreateClient(); var root = await factory.SetupAsync(client);
        var conversation = await Create(client, root); var other = await Create(client, root);
        var original = "\ufeff# Original unclassified notes\r\n\r\n" + new string('q', 180_000) + "\r\nLast detail: preserve Ω and 🧪.\r\n";
        var request = new MessageRequest("What are the useful questions in these notes?", RequestId: "with-original", Attachments: [new("notes.md", original, "text/markdown")]);
        var result = await Good<JsonElement>(await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/messages", request));
        var attachment = result.GetProperty("user").GetProperty("attachments")[0]; var id = attachment.GetProperty("id").GetString()!;
        var report = result.GetProperty("assistant").GetProperty("contextReport");
        Assert.True(report.GetProperty("attachments")[0].GetProperty("truncated").GetBoolean());
        Assert.Contains("not a full-document review", report.GetProperty("notices").ToString());
        Assert.Contains("CHAT DOCUMENT [" + id + "]", factory.Engine.LastChat!.Context);
        var download = await client.GetAsync($"/api/conversations/{conversation.Id}/attachments/{id}"); download.EnsureSuccessStatusCode();
        Assert.Equal(Encoding.UTF8.GetBytes(original), await download.Content.ReadAsByteArrayAsync());
        Assert.Contains("attachment", download.Content.Headers.ContentDisposition!.ToString());
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/conversations/{other.Id}/attachments/{id}")).StatusCode);
        var duplicate = await Good<JsonElement>(await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/messages", request));
        Assert.Equal(result.GetProperty("user").GetProperty("id").GetString(), duplicate.GetProperty("user").GetProperty("id").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/messages", request with { Attachments = [new("notes.md", original + "changed")] })).StatusCode);
        var transcript = (await client.GetFromJsonAsync<JsonObject>($"/api/conversations/{conversation.Id}/export?format=json"))!;
        Assert.Equal(ContextPolicy.Hash(original), ContextPolicy.Hash(transcript["attachments"]![0]!["content"]!.GetValue<string>()));
        var backup = (await client.GetFromJsonAsync<JsonObject>("/api/export"))!; Assert.Equal(10, backup["formatVersion"]!.GetValue<int>());
        var restore = await Good<JsonElement>(await client.PostAsJsonAsync("/api/workspaces/restore", new { backup }));
        using var restored = factory.CreateClient(); restored.DefaultRequestHeaders.Add("X-Atlas-Workspace", restore.GetProperty("workspace").GetProperty("id").GetString());
        var copy = (await restored.GetFromJsonAsync<JsonObject>("/api/export"))!;
        var restoredAttachment = copy["chatAttachments"]![0]!; var copyId = restoredAttachment["id"]!.GetValue<string>();
        Assert.NotEqual(id, copyId); Assert.Equal(ContextPolicy.Hash(original), restoredAttachment["sha256"]!.GetValue<string>());
        var copiedBytes = await restored.GetByteArrayAsync($"/api/conversations/{restoredAttachment["conversationId"]!.GetValue<string>()}/attachments/{copyId}");
        Assert.Equal(Encoding.UTF8.GetBytes(original), copiedBytes);
        using var check = factory.Services.CreateScope(); var db = check.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Empty(await db.Findings.ToListAsync()); Assert.Empty(await db.Sources.ToListAsync()); Assert.Empty(await db.Imports.ToListAsync());
        Assert.Equal(2, await db.Calls.CountAsync()); // Restore preserves the reservation in the separate workspace too.
    }

    [Fact]
    public async Task Document_validation_uses_utf8_bytes_and_limits_count_and_paths()
    {
        using var factory = new AtlasFactory(); using var client = factory.CreateClient(); var root = await factory.SetupAsync(client); var conversation = await Create(client, root);
        async Task<HttpStatusCode> Send(params ChatAttachmentInput[] documents) => (await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/messages", new MessageRequest("Review the document.", Attachments: documents))).StatusCode;
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, await Send(new ChatAttachmentInput("too-large.txt", new string('漢', 349_526))));
        Assert.Equal(HttpStatusCode.BadRequest, await Send(new ChatAttachmentInput("../../notes.md", "notes")));
        Assert.Equal(HttpStatusCode.BadRequest, await Send(Enumerable.Range(0, 5).Select(i => new ChatAttachmentInput($"{i}.txt", "notes")).ToArray()));
        Assert.Equal(HttpStatusCode.BadRequest, await Send(new ChatAttachmentInput("script.html", "notes")));
        Assert.Equal(HttpStatusCode.OK, await Send(new ChatAttachmentInput("boundary.txt", new string('x', ContextPolicy.MaxAttachmentBytes))));
        using var scope = factory.Services.CreateScope(); Assert.Single(await scope.ServiceProvider.GetRequiredService<AtlasDb>().Calls.ToListAsync());
    }

    [Fact]
    public async Task Relevant_older_exchange_is_retrieved_and_large_newer_turn_does_not_hide_all_history()
    {
        using var factory = new AtlasFactory(); using var client = factory.CreateClient(); var root = await factory.SetupAsync(client); var conversation = await Create(client, root, "extended");
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            AddExchange(db, conversation, root, "BLUEJAY_CONTEXT decision: retain the original references.", "Understood: references stay authoritative.", 0);
            for (var i = 1; i <= 75; i++) AddExchange(db, conversation, root, $"Unrelated archived discussion {i}. " + new string('a', 1200), "Acknowledged " + new string('b', 1200), i);
            AddExchange(db, conversation, root, new string('c', 80_000), "A large prior request.", 76);
            await db.SaveChangesAsync();
        }
        var sent = await Good<JsonElement>(await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/messages", new MessageRequest("BLUEJAY_CONTEXT: what was our decision?")));
        Assert.Contains(factory.Engine.LastChat!.History, h => h.Content.Contains("BLUEJAY_CONTEXT"));
        Assert.DoesNotContain(factory.Engine.LastChat.History, h => h.Content.Length == 80_000);
        Assert.True(sent.GetProperty("assistant").GetProperty("contextReport").GetProperty("historyMessagesOmitted").GetInt32() > 0);
        foreach (var user in factory.Engine.LastChat.History.Where(h => h.Role == "user")) Assert.True(user.Content.Length > 0);
    }

    [Fact]
    public async Task Explicit_compaction_keeps_originals_is_reused_incrementally_and_invalidates_on_scope_change()
    {
        using var factory = new AtlasFactory(); var engine = new MemoryEngine();
        using var host = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services => { services.RemoveAll<IResearchEngine>(); services.AddSingleton<IResearchEngine>(engine); }));
        using var client = host.CreateClient(); var root = await factory.SetupAsync(client); var child = await AtlasFactory.CreateAsync(client, root, "Selected area");
        var conversation = await Create(client, root);
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            for (var i = 0; i < 8; i++) AddExchange(db, conversation, root, $"Original requirement {i}: preserve all experiment observations.", "We have not verified the hypothesis.", i);
            await db.SaveChangesAsync();
        }
        var before = (await client.GetFromJsonAsync<ChatMessage[]>($"/api/conversations/{conversation.Id}/messages"))!;
        var missing = (await client.GetFromJsonAsync<ConversationMemoryView>($"/api/conversations/{conversation.Id}/memory"))!; Assert.Equal("missing", missing.Status); Assert.Equal(0, engine.Compactions);
        var compacted = await Good<JsonElement>(await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/compact", new { }));
        Assert.Equal(1, engine.Compactions); Assert.Equal(10, compacted.GetProperty("summary").GetProperty("coveredMessages").GetInt32());
        var after = (await client.GetFromJsonAsync<ChatMessage[]>($"/api/conversations/{conversation.Id}/messages"))!;
        Assert.Equal(before.Select(m => (m.Id, m.Content)), after.Select(m => (m.Id, m.Content)));
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/compact", new { })).StatusCode);
        Assert.Equal(1, engine.Compactions);
        await Good<JsonElement>(await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/messages", new MessageRequest("Continue studying our saved conclusions.")));
        Assert.Contains("MEMORY_WITH_CONSTRAINTS", engine.LastChat!.Context);
        var incremental = await Good<JsonElement>(await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/compact", new { }));
        Assert.Equal(2, engine.Compactions); Assert.Equal(12, incremental.GetProperty("summary").GetProperty("coveredMessages").GetInt32());
        await Good<Conversation>(await client.PatchAsJsonAsync($"/api/conversations/{conversation.Id}", new UpdateConversationRequest(ScopeNodeIds: [child])));
        var stale = (await client.GetFromJsonAsync<ConversationMemoryView>($"/api/conversations/{conversation.Id}/memory"))!;
        Assert.Equal("stale", stale.Status); Assert.Empty(stale.Content);
        await Good<JsonElement>(await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/messages", new MessageRequest("Focus on this selected area.")));
        Assert.DoesNotContain("MEMORY_WITH_CONSTRAINTS", engine.LastChat!.Context); Assert.Empty(engine.LastChat.History);
    }

    [Fact]
    public async Task Compaction_output_is_discarded_if_original_turns_change_during_call()
    {
        using var factory = new AtlasFactory(); var engine = new MemoryEngine();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.BeforeResult = async () => { started.SetResult(); await release.Task; };
        using var host = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services => { services.RemoveAll<IResearchEngine>(); services.AddSingleton<IResearchEngine>(engine); }));
        using var client = host.CreateClient(); var root = await factory.SetupAsync(client); var conversation = await Create(client, root);
        string edited;
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            for (var i = 0; i < 5; i++) AddExchange(db, conversation, root, $"Constraint {i}", "Still uncertain.", i);
            await db.SaveChangesAsync(); edited = (await db.Messages.OrderBy(m => m.CreatedAt).FirstAsync()).Id;
        }
        var pending = client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/compact", new { }); await started.Task.WaitAsync(TimeSpan.FromSeconds(15));
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>(); await db.Messages.Where(m => m.Id == edited).ExecuteUpdateAsync(s => s.SetProperty(m => m.Content, "Corrected original requirement"));
        }
        release.SetResult(); Assert.Equal(HttpStatusCode.Conflict, (await pending).StatusCode);
        using var check = host.Services.CreateScope(); var database = check.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Empty(await database.Set<ConversationMemory>().ToListAsync()); Assert.Single(await database.Calls.ToListAsync());
        Assert.Equal(1, engine.Compactions);
    }

    [Fact]
    public async Task Configured_model_capacity_controls_available_profiles_without_invented_metadata()
    {
        using var factory = new AtlasFactory(); factory.Configuration["Context:ModelContextTokens:test"] = "200000";
        using var client = factory.CreateClient(); await factory.SetupAsync(client);
        var profiles = (await client.GetFromJsonAsync<ContextProfiles>("/api/context/profiles"))!;
        Assert.Equal(200000, profiles.ModelContextTokens); var maximum = profiles.Profiles.Single(p => p.Id == "maximum");
        Assert.True(maximum.Available); Assert.Equal(200000 - profiles.OutputReserveTokens, maximum.InputTokenBudget);
    }

    [Fact]
    public async Task Restored_memory_is_retained_for_audit_but_not_used_and_documents_require_exact_hashes()
    {
        using var factory = new AtlasFactory(); using var client = factory.CreateClient(); var root = await factory.SetupAsync(client); var conversation = await Create(client, root);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            for (var i = 0; i < 5; i++) AddExchange(db, conversation, root, $"Constraint {i}", "No evidence yet.", i);
            await db.SaveChangesAsync();
        }
        await Good<JsonElement>(await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/compact", new { }));
        await Good<JsonElement>(await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/messages", new MessageRequest("Discuss these notes.", Attachments: [new("notes.txt", "Retain this exact original.\n")])));
        var backup = (await client.GetFromJsonAsync<JsonObject>("/api/export"))!;
        var broken = backup.DeepClone().AsObject(); broken["chatAttachments"]![0]!["content"] = "Tampered original";
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/workspaces/restore", new { backup = broken })).StatusCode);
        var restored = await Good<JsonElement>(await client.PostAsJsonAsync("/api/workspaces/restore", new { backup }));
        using var copy = factory.CreateClient(); copy.DefaultRequestHeaders.Add("X-Atlas-Workspace", restored.GetProperty("workspace").GetProperty("id").GetString());
        var restoredConversation = Assert.Single((await copy.GetFromJsonAsync<Conversation[]>("/api/conversations"))!);
        var memory = (await copy.GetFromJsonAsync<ConversationMemoryView>($"/api/conversations/{restoredConversation.Id}/memory"))!;
        Assert.Equal("stale", memory.Status); Assert.Empty(memory.Content);
        var exported = (await copy.GetFromJsonAsync<JsonObject>("/api/export"))!;
        Assert.Equal(backup["conversationMemories"]![0]!["content"]!.GetValue<string>(), exported["conversationMemories"]![0]!["content"]!.GetValue<string>());
        Assert.Empty(exported["conversationMemories"]![0]!["revision"]!.GetValue<string>());
        var reply = await Good<JsonElement>(await copy.PostAsJsonAsync($"/api/conversations/{restoredConversation.Id}/messages", new MessageRequest("What do we currently know?")));
        Assert.False(reply.GetProperty("assistant").GetProperty("contextReport").GetProperty("memoryUsed").GetBoolean());
    }

    [Fact]
    public async Task Additive_schema_upgrade_preserves_existing_messages_and_defaults_existing_conversations()
    {
        using var factory = new AtlasFactory(); using var client = factory.CreateClient(); var root = await factory.SetupAsync(client); var conversation = await Create(client, root);
        const string original = "  Original notes\n\nThe old data must survive.\n";
        await Good<JsonElement>(await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/messages", new MessageRequest(original)));
        using var scope = factory.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"Messages\" DROP COLUMN \"ContextReport\"");
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"Conversations\" DROP COLUMN \"ContextProfile\"");
        await ContextSchemaUpgrade.ApplyColumnsAsync(db);
        await ContextSchemaUpgrade.ApplyColumnsAsync(db); // Safe on subsequent startups.
        db.ChangeTracker.Clear();
        var messages = await db.Messages.Where(m => m.ConversationId == conversation.Id).ToListAsync();
        Assert.Equal(original, Assert.Single(messages, m => m.Role == "user").Content);
        Assert.All(messages, m => Assert.Null(m.ContextReport));
        Assert.Equal("balanced", (await db.Conversations.SingleAsync(c => c.Id == conversation.Id)).ContextProfile);
    }

    private static async Task<Conversation> Create(HttpClient client, string root, string profile = "balanced") =>
        await Good<Conversation>(await client.PostAsJsonAsync("/api/conversations", new CreateConversationRequest(ScopeNodeIds: [root], ContextProfile: profile)));
    private static async Task<T> Good<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }
    private static void AddExchange(AtlasDb db, Conversation conversation, string scope, string userContent, string assistantContent, int index)
    {
        var user = new ChatMessage { ConversationId = conversation.Id, NodeId = scope, ScopeNodeIds = [scope], Content = userContent, CreatedAt = DateTime.UtcNow.AddDays(-1).AddMinutes(index * 2) };
        db.Messages.Add(user); db.Messages.Add(new ChatMessage { ConversationId = conversation.Id, NodeId = scope, ScopeNodeIds = [scope], Role = "assistant", Content = assistantContent, ReplyToMessageId = user.Id, CreatedAt = user.CreatedAt.AddSeconds(1) });
    }
    private sealed class MemoryEngine : IResearchEngine, IConversationCompactor
    {
        public EngineInfo Info => new("demo", "Test memory", true, "Test only", "test");
        public int Compactions { get; private set; }
        public ChatInput? LastChat { get; private set; }
        public Func<Task>? BeforeResult { get; set; }
        public Task<ResearchOutput> ResearchAsync(ResearchInput input, CancellationToken ct) => Task.FromResult(new ResearchOutput("Unused", [], [], []));
        public Task<ChatOutput> ChatAsync(ChatInput input, CancellationToken ct) { LastChat = input; return Task.FromResult(new ChatOutput("Saved explanation.", [])); }
        public async Task<ConversationCompactionOutput> CompactAsync(ConversationCompactionInput input, CancellationToken ct)
        {
            Compactions++; if (BeforeResult is not null) await BeforeResult();
            return new("MEMORY_WITH_CONSTRAINTS: preserve every original experiment observation; feasibility remains unverified.", input.Turns.Select(t => t.Id).ToArray(), new(250, 40, 0));
        }
    }
}
