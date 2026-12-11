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

public sealed class ConversationExecutionBackupTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task Attempts_and_regenerated_answers_roundtrip_with_remapped_links_and_original_usage()
    {
        using var factory = new AtlasFactory(); using var owner = factory.CreateClient();
        var backup = await SeedAsync(factory, owner);
        Assert.Equal(11, backup["formatVersion"]!.GetValue<int>());
        var original = backup["conversationExecutions"]!.AsArray();
        var originalUser = backup["messages"]!.AsArray().Single(m => m!["role"]!.GetValue<string>() == "user")!;
        var result = await Good<JsonElement>(await owner.PostAsJsonAsync("/api/workspaces/restore", new { backup }));
        Assert.Equal(3, result.GetProperty("counts").GetProperty("conversationExecutions").GetInt32());
        using var copy = factory.CreateClient();
        copy.DefaultRequestHeaders.Add("X-Atlas-Workspace", result.GetProperty("workspace").GetProperty("id").GetString());
        var restored = (await copy.GetFromJsonAsync<JsonObject>("/api/export"))!;
        var user = restored["messages"]!.AsArray().Single(m => m!["role"]!.GetValue<string>() == "user")!;
        var answers = restored["messages"]!.AsArray().Where(m => m!["role"]!.GetValue<string>() == "assistant").ToArray();
        Assert.NotEqual(originalUser["id"]!.GetValue<string>(), user["id"]!.GetValue<string>());
        Assert.Equal(2, answers.Length);
        Assert.All(answers, answer => Assert.Equal(user["id"]!.GetValue<string>(), answer!["replyToMessageId"]!.GetValue<string>()));
        var restoredAttempts = restored["conversationExecutions"]!.Deserialize<ConversationExecution[]>(Json)!;
        Assert.Equal([1, 2, 3], restoredAttempts.Select(a => a.AttemptNumber).Order().ToArray());
        Assert.All(restoredAttempts, attempt =>
        {
            Assert.DoesNotContain(original, item => item!["id"]!.GetValue<string>() == attempt.Id);
            Assert.Equal(user["id"]!.GetValue<string>(), attempt.UserMessageId);
            Assert.Equal(user["conversationId"]!.GetValue<string>(), attempt.ConversationId);
            Assert.Equal(restored["state"]!["workspace"]!["id"]!.GetValue<string>(), attempt.WorkspaceId);
            Assert.Equal([restored["state"]!["workspace"]!["rootNodeId"]!.GetValue<string>()], attempt.ScopeNodeIds);
        });
        var failed = Assert.Single(restoredAttempts, a => a.Status == "failed");
        Assert.Equal("The stream disconnected.", failed.Error);
        Assert.Equal("providerStream", failed.FailureStage);
        Assert.Equal(502, failed.FailureStatus);
        Assert.Equal("Partial draft\nwith original whitespace. ", failed.PartialContent);
        Assert.Equal("response-original", failed.ProviderResponseId);
        Assert.Equal(new ResearchUsage(12, 3, 1), failed.Usage);
        Assert.Equal("first-attempt", failed.RequestId);
        Assert.Equal(new ConversationInvocation(1, "response-original", "failed", new(12, 3, 1)), Assert.Single(failed.Invocations));
        foreach (var attempt in restoredAttempts.Where(a => a.Status == "completed"))
            Assert.Contains(answers, answer => answer!["id"]!.GetValue<string>() == attempt.AssistantMessageId);
        await Good<JsonElement>(await copy.PostAsJsonAsync("/api/workspaces/restore/validate", new { backup = restored }));
        Assert.Null(factory.Engine.LastChat);
    }

    [Theory]
    [InlineData("queued")]
    [InlineData("running")]
    public async Task Unfinished_attempts_restore_as_interrupted_without_dispatch_or_losing_partial_data(string status)
    {
        using var factory = new AtlasFactory(); using var owner = factory.CreateClient();
        var backup = await SeedAsync(factory, owner);
        var executions = backup["conversationExecutions"]!.AsArray();
        while (executions.Count > 1) executions.RemoveAt(executions.Count - 1);
        var execution = executions[0]!;
        execution["status"] = status; execution["completedAt"] = null;
        execution["error"] = null; execution["failureStage"] = null; execution["failureStatus"] = null;
        execution["invocations"]![0]!["outcome"] = "running";
        if (status == "queued") execution["startedAt"] = null;
        var messages = backup["messages"]!.AsArray();
        foreach (var answer in messages.Where(m => m!["role"]!.GetValue<string>() == "assistant").ToArray()) messages.Remove(answer);
        messages[0]!["responseStatus"] = "pending";
        var result = await Good<JsonElement>(await owner.PostAsJsonAsync("/api/workspaces/restore", new { backup }));
        Assert.Contains(result.GetProperty("warnings").EnumerateArray(), w => w.GetString()!.Contains("interrupted"));
        using var copy = factory.CreateClient();
        copy.DefaultRequestHeaders.Add("X-Atlas-Workspace", result.GetProperty("workspace").GetProperty("id").GetString());
        var restored = (await copy.GetFromJsonAsync<JsonObject>("/api/export"))!;
        var attempt = Assert.Single(restored["conversationExecutions"]!.Deserialize<ConversationExecution[]>(Json)!);
        Assert.Equal("interrupted", attempt.Status); Assert.Equal("restore", attempt.FailureStage);
        Assert.Equal("Partial draft\nwith original whitespace. ", attempt.PartialContent);
        Assert.Equal("response-original", attempt.ProviderResponseId);
        Assert.Equal(new ResearchUsage(12, 3, 1), attempt.Usage);
        Assert.Equal("interrupted", Assert.Single(attempt.Invocations).Outcome);
        Assert.Equal(execution["version"]!.GetValue<long>() + 1, attempt.Version);
        Assert.NotNull(attempt.CompletedAt);
        Assert.Equal("failed", restored["messages"]![0]!["responseStatus"]!.GetValue<string>());
        Assert.Empty(restored["calls"]!.AsArray()); Assert.Null(factory.Engine.LastChat);
        await Good<JsonElement>(await copy.PostAsJsonAsync("/api/workspaces/restore/validate", new { backup = restored }));
    }

    [Theory]
    [InlineData("missingHistory")]
    [InlineData("missingField")]
    [InlineData("wrongQuestion")]
    [InlineData("wrongConversation")]
    [InlineData("nullConversation")]
    [InlineData("wrongWorkspace")]
    [InlineData("wrongScopeType")]
    [InlineData("wrongAnswer")]
    [InlineData("duplicateAnswer")]
    [InlineData("duplicateRequest")]
    [InlineData("duplicateAttempt")]
    [InlineData("duplicateActive")]
    [InlineData("unsupportedState")]
    [InlineData("negativeUsage")]
    [InlineData("duplicateInvocation")]
    [InlineData("missingCompletion")]
    [InlineData("invalidTimestamp")]
    [InlineData("untrackedVariant")]
    public async Task Invalid_attempt_history_is_rejected_before_any_workspace_is_written(string mutation)
    {
        using var factory = new AtlasFactory(); using var owner = factory.CreateClient();
        var backup = await SeedAsync(factory, owner);
        var attempts = backup["conversationExecutions"]!.AsArray();
        var first = attempts[0]!.AsObject(); var second = attempts[1]!.AsObject(); var third = attempts[2]!.AsObject();
        switch (mutation)
        {
            case "missingHistory": backup.Remove("conversationExecutions"); break;
            case "missingField": first.Remove("partialContent"); break;
            case "wrongQuestion": first["userMessageId"] = second["assistantMessageId"]!.GetValue<string>(); break;
            case "wrongConversation": first["conversationId"] = first["userMessageId"]!.GetValue<string>(); break;
            case "nullConversation": first["conversationId"] = null; break;
            case "wrongWorkspace": first["workspaceId"] = Guid.NewGuid().ToString(); break;
            case "wrongScopeType": first["scopeNodeIds"] = new JsonArray(first["userMessageId"]!.GetValue<string>()); break;
            case "wrongAnswer": second["assistantMessageId"] = second["userMessageId"]!.GetValue<string>(); break;
            case "duplicateAnswer": third["assistantMessageId"] = second["assistantMessageId"]!.GetValue<string>(); break;
            case "duplicateRequest": third["requestId"] = second["requestId"]!.GetValue<string>(); break;
            case "duplicateAttempt": third["attemptNumber"] = second["attemptNumber"]!.GetValue<int>(); break;
            case "duplicateActive":
                foreach (var item in new[] { first, second })
                { item["status"] = "running"; item["completedAt"] = null; item["assistantMessageId"] = null; }
                break;
            case "unsupportedState": first["status"] = "silentlyRetrying"; break;
            case "negativeUsage": first["usage"]!["inputTokens"] = -1; break;
            case "duplicateInvocation": first["invocations"]!.AsArray().Add(first["invocations"]![0]!.DeepClone()); break;
            case "missingCompletion": second["completedAt"] = null; break;
            case "invalidTimestamp": second["completedAt"] = DateTime.UnixEpoch; break;
            case "untrackedVariant": attempts.RemoveAt(2); break;
        }
        var response = await owner.PostAsJsonAsync("/api/workspaces/restore", new { backup });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var scope = factory.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Equal(1, await db.Workspaces.CountAsync());
        Assert.Equal(3, await db.Set<ConversationExecution>().CountAsync());
        Assert.Null(factory.Engine.LastChat);
    }

    [Fact]
    public async Task Interrupting_a_restored_regeneration_preserves_the_earlier_completed_answer()
    {
        using var factory = new AtlasFactory(); using var owner = factory.CreateClient();
        var backup = await SeedAsync(factory, owner);
        var regenerating = backup["conversationExecutions"]!.AsArray().Single(a => a!["kind"]!.GetValue<string>() == "regenerate")!;
        var discardedAnswerId = regenerating["assistantMessageId"]!.GetValue<string>();
        regenerating["assistantMessageId"] = null; regenerating["status"] = "running"; regenerating["completedAt"] = null;
        var messages = backup["messages"]!.AsArray();
        messages.Remove(messages.Single(m => m!["id"]!.GetValue<string>() == discardedAnswerId));
        messages.Single(m => m!["role"]!.GetValue<string>() == "user")!["responseStatus"] = "pending";
        var result = await Good<JsonElement>(await owner.PostAsJsonAsync("/api/workspaces/restore", new { backup }));
        using var copy = factory.CreateClient();
        copy.DefaultRequestHeaders.Add("X-Atlas-Workspace", result.GetProperty("workspace").GetProperty("id").GetString());
        var restored = (await copy.GetFromJsonAsync<JsonObject>("/api/export"))!;
        Assert.Equal("completed", restored["messages"]!.AsArray().Single(m => m!["role"]!.GetValue<string>() == "user")!["responseStatus"]!.GetValue<string>());
        Assert.Equal("First successful answer.", Assert.Single(restored["messages"]!.AsArray(), m => m!["role"]!.GetValue<string>() == "assistant")!["content"]!.GetValue<string>());
        Assert.Equal("interrupted", restored["conversationExecutions"]!.AsArray().Single(a => a!["kind"]!.GetValue<string>() == "regenerate")!["status"]!.GetValue<string>());
        await Good<JsonElement>(await copy.PostAsJsonAsync("/api/workspaces/restore/validate", new { backup = restored }));
        Assert.Null(factory.Engine.LastChat);
    }

    [Fact]
    public async Task Legacy_backups_without_attempt_history_remain_readable_without_inventing_it()
    {
        using var factory = new AtlasFactory(); using var owner = factory.CreateClient();
        var backup = await SeedAsync(factory, owner);
        backup["formatVersion"] = 10; backup.Remove("conversationExecutions");
        var messages = backup["messages"]!.AsArray();
        var alternate = messages.Last(m => m!["role"]!.GetValue<string>() == "assistant"); messages.Remove(alternate);
        var result = await Good<JsonElement>(await owner.PostAsJsonAsync("/api/workspaces/restore", new { backup }));
        using var copy = factory.CreateClient();
        copy.DefaultRequestHeaders.Add("X-Atlas-Workspace", result.GetProperty("workspace").GetProperty("id").GetString());
        var restored = (await copy.GetFromJsonAsync<JsonObject>("/api/export"))!;
        Assert.Empty(restored["conversationExecutions"]!.AsArray());
        Assert.Equal(2, restored["messages"]!.AsArray().Count);
        Assert.Null(factory.Engine.LastChat);
    }

    private static async Task<JsonObject> SeedAsync(AtlasFactory factory, HttpClient owner)
    {
        var root = await factory.SetupAsync(owner);
        var conversation = await Good<Conversation>(await owner.PostAsJsonAsync("/api/conversations", new CreateConversationRequest(ScopeNodeIds: [root])));
        var start = DateTime.UtcNow.AddMinutes(-2);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            var user = new ChatMessage { ConversationId = conversation.Id, NodeId = root, ScopeNodeIds = [root], Content = "Compare the alternatives.", CreatedAt = start, ClientRequestId = "first-attempt" };
            var firstAnswer = new ChatMessage { ConversationId = conversation.Id, NodeId = root, ScopeNodeIds = [root], Role = "assistant", Content = "First successful answer.", ReplyToMessageId = user.Id, CreatedAt = start.AddSeconds(30) };
            var alternateAnswer = new ChatMessage { ConversationId = conversation.Id, NodeId = root, ScopeNodeIds = [root], Role = "assistant", Content = "Regenerated alternative answer.", ReplyToMessageId = user.Id, CreatedAt = start.AddSeconds(50) };
            db.Messages.AddRange(user, firstAnswer, alternateAnswer);
            ConversationExecution Attempt(int ordinal, string status, string? answer, string key, string kind) => new()
            {
                WorkspaceId = conversation.WorkspaceId, ConversationId = conversation.Id, UserMessageId = user.Id, AssistantMessageId = answer,
                ScopeNodeIds = [root], RequestId = key, Kind = kind, AttemptNumber = ordinal, Status = status, ProviderMode = "demo", Model = "test",
                CreatedAt = start.AddSeconds((ordinal - 1) * 20), StartedAt = start.AddSeconds((ordinal - 1) * 20 + 1),
                CompletedAt = start.AddSeconds((ordinal - 1) * 20 + 10), UpdatedAt = start.AddSeconds((ordinal - 1) * 20 + 10),
                LastActivityAt = start.AddSeconds((ordinal - 1) * 20 + 9), Activity = status == "completed" ? "Completed" : "Stream disconnected", Version = 5
            };
            var failed = Attempt(1, "failed", null, "first-attempt", "message");
            failed.PartialContent = "Partial draft\nwith original whitespace. "; failed.Error = "The stream disconnected.";
            failed.FailureStage = "providerStream"; failed.FailureStatus = 502; failed.ProviderResponseId = "response-original";
            failed.Usage = new(12, 3, 1); failed.Invocations = [new(1, "response-original", "failed", failed.Usage)];
            var completed = Attempt(2, "completed", firstAnswer.Id, "retry-attempt", "retry"); completed.Usage = new(22, 12, 1);
            var regenerated = Attempt(3, "completed", alternateAnswer.Id, "regenerate-attempt", "regenerate"); regenerated.Usage = new(25, 13, 0);
            db.AddRange(failed, completed, regenerated); await db.SaveChangesAsync();
        }
        return (await owner.GetFromJsonAsync<JsonObject>("/api/export"))!;
    }

    private static async Task<T> Good<T>(HttpResponseMessage response)
    { Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync()); return (await response.Content.ReadFromJsonAsync<T>())!; }
}
