using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Atlas.Api.Conversations;
using Atlas.Api.Data;
using Atlas.Api.Integrations;
using Atlas.Api.Research;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Atlas.Api.Tests;

public sealed class AgentConversationExecutionTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Theory]
    [InlineData("conversation.chat")]
    [InlineData("workflow.ask")]
    public async Task Disconnected_synchronous_action_retains_its_attempt_pointer_and_never_replays_it(string action)
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient();
        var (workspace, root) = await host.SetupAsync(owner);
        var grant = await host.GrantAsync(owner, root, "controlAtlas");
        using var agent = IntegrationTestHost.Agent(grant.Url, grant.Token);
        var engine = Assert.IsType<RecordingEngine>(host.Services.GetRequiredService<IResearchEngine>());
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        engine.ChatHandler = async (input, ct) =>
        {
            Interlocked.Increment(ref calls);
            if (input.Progress is not null) await input.Progress(new("content", 1, "Partial answer still running."), ct);
            started.TrySetResult(ct);
            await release.Task.WaitAsync(ct);
            return new("Completed after the agent disconnected.", []);
        };
        object arguments;
        if (action == "workflow.ask") arguments = new AskAtlasRequest("Compare recoverable conversation attempts.", root);
        else
        {
            var conversation = await Good<Conversation>(await owner.PostAsJsonAsync("/api/conversations", new CreateConversationRequest(ScopeNodeIds: [root])));
            arguments = new OperatorConversationChatArgs(conversation.Id, "Compare recoverable conversation attempts.");
        }
        using var cancellation = new CancellationTokenSource();
        var pending = Send(agent, action, arguments, workspace, "disconnect-once", cancellation.Token);
        try
        {
            var modelCancellation = await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            // While the original call is waiting, an exact action replay already
            // exposes its atomically saved acceptance instead of starting again.
            var runningReceipt = await Good<AgentActionView>(await Send(agent, action, arguments, workspace, "disconnect-once"));
            Assert.True(runningReceipt.Reused); Assert.Equal("running", runningReceipt.Status);
            var pointer = runningReceipt.Result!.Value;
            Assert.True(pointer.GetProperty("accepted").GetBoolean());
            Assert.Equal("conversation.execution", pointer.GetProperty("nextAction").GetProperty("action").GetString());
            var conversationId = pointer.GetProperty("conversationId").GetString()!;
            var executionId = pointer.GetProperty("executionId").GetString()!;
            Assert.Equal(workspace, pointer.GetProperty("workspaceId").GetString());
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            var interrupted = await WaitForReceipt(agent, runningReceipt.Id, "interrupted");
            Assert.Equal(executionId, interrupted.Result!.Value.GetProperty("executionId").GetString());
            Assert.Contains("may still be running", interrupted.Error);
            Assert.False(modelCancellation.IsCancellationRequested);
            var repeated = await Good<AgentActionView>(await Send(agent, action, arguments, workspace, "disconnect-once"));
            Assert.True(repeated.Reused); Assert.Equal(interrupted.Id, repeated.Id);
            Assert.Equal(executionId, repeated.Result!.Value.GetProperty("executionId").GetString());
            Assert.Equal(1, Volatile.Read(ref calls));
            var live = await Run<ConversationExecutionSnapshot>(agent, "conversation.execution", new OperatorConversationExecutionArgs(conversationId, executionId), workspace);
            Assert.Equal("running", live.Execution.Status);
            release.TrySetResult();
            var completed = await WaitForExecution(agent, workspace, conversationId, executionId, "completed");
            Assert.Equal("Completed after the agent disconnected.", completed.Assistant!.Content);
            using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            Assert.Single(await db.Conversations.ToListAsync()); Assert.Equal(2, await db.Messages.CountAsync());
            Assert.Single(await db.Set<ConversationExecution>().ToListAsync()); Assert.Single(await db.Calls.ToListAsync());
            Assert.Equal(1, Volatile.Read(ref calls));
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task Lifecycle_actions_use_existing_authority_and_retry_the_same_question_with_stable_attempt_keys()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient();
        var (workspace, root) = await host.SetupAsync(owner);
        var conversation = await Good<Conversation>(await owner.PostAsJsonAsync("/api/conversations", new CreateConversationRequest(ScopeNodeIds: [root])));
        var grant = await host.GrantAsync(owner, root, "controlAtlas");
        var limited = await host.GrantAsync(owner, root, "read");
        using var agent = IntegrationTestHost.Agent(grant.Url, grant.Token);
        using var scoped = IntegrationTestHost.Agent(limited.Url, limited.Token);
        var arguments = new OperatorConversationStartArgs(conversation.Id, "Preserve this original question.");
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(scoped, "conversation.start", arguments, workspace, "denied-start")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(scoped, "conversation.executions", new OperatorConversationExecutionsArgs(conversation.Id), workspace)).StatusCode);
        var engine = Assert.IsType<RecordingEngine>(host.Services.GetRequiredService<IResearchEngine>());
        var began = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        engine.ChatHandler = async (_, ct) =>
        {
            var call = Interlocked.Increment(ref calls);
            if (call == 1)
            {
                began.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, ct); }
                finally { stopped.TrySetResult(); }
            }
            return new("Answer from attempt " + call + ".", []);
        };
        var accepted = await Good<AgentActionView>(await Send(agent, "conversation.start", arguments, workspace, "start-once"));
        var first = accepted.Result!.Value.Deserialize<ConversationExecutionSnapshot>(Json)!;
        Assert.Equal("action:" + accepted.Id, first.Execution.RequestId);
        await began.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var same = await Good<AgentActionView>(await Send(agent, "conversation.start", arguments, workspace, "start-once"));
        Assert.True(same.Reused); Assert.Equal(first.Execution.Id, same.Result!.Value.GetProperty("execution").GetProperty("id").GetString());
        var list = await Run<ConversationExecution[]>(agent, "conversation.executions", new OperatorConversationExecutionsArgs(conversation.Id), workspace);
        Assert.Equal(first.Execution.Id, Assert.Single(list).Id);
        var stopArgs = new OperatorConversationExecutionArgs(conversation.Id, first.Execution.Id);
        var stop = await Run<ConversationExecution>(agent, "conversation.stop", stopArgs, workspace, "stop-once");
        Assert.Equal("stopped", stop.Status); await stopped.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var retryArgs = new OperatorConversationRetryArgs(conversation.Id, first.User.Id);
        var retry = await Good<AgentActionView>(await Send(agent, "conversation.retry", retryArgs, workspace, "retry-once"));
        var second = retry.Result!.Value.Deserialize<ConversationExecutionSnapshot>(Json)!;
        Assert.Equal(first.User.Id, second.User.Id); Assert.Equal("retry", second.Execution.Kind);
        Assert.Equal("action:" + retry.Id, second.Execution.RequestId); Assert.Equal(2, second.Execution.AttemptNumber);
        var repeated = await Good<AgentActionView>(await Send(agent, "conversation.retry", retryArgs, workspace, "retry-once"));
        Assert.True(repeated.Reused); Assert.Equal(second.Execution.Id, repeated.Result!.Value.GetProperty("execution").GetProperty("id").GetString());
        await WaitForExecution(agent, workspace, conversation.Id, second.Execution.Id, "completed");
        var regeneration = await Run<ConversationExecutionSnapshot>(agent, "conversation.retry", retryArgs, workspace, "regenerate-deliberately");
        Assert.Equal("regenerate", regeneration.Execution.Kind); Assert.Equal(first.User.Id, regeneration.User.Id);
        Assert.Equal(3, regeneration.Execution.AttemptNumber);
        var final = await WaitForExecution(agent, workspace, conversation.Id, regeneration.Execution.Id, "completed");
        Assert.Equal("Answer from attempt 3.", final.Assistant!.Content);
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            Assert.Single(await db.Messages.Where(m => m.Role == "user").ToListAsync());
            Assert.Equal(2, await db.Messages.CountAsync(m => m.Role == "assistant"));
            Assert.Equal(3, await db.Set<ConversationExecution>().CountAsync()); Assert.Equal(3, await db.Calls.CountAsync());
        }
        await Good<GrantSummary>(await owner.PatchAsJsonAsync($"/api/integrations/grants/{grant.Id}", new UpdateGrantRequest(["read"])));
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(agent, "conversation.execution", stopArgs, workspace)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await agent.GetAsync("/agent/v1/actions/" + accepted.Id)).StatusCode);
    }

    [Fact]
    public async Task Interrupted_action_recovery_retains_the_accepted_execution_link()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient();
        var (workspace, root) = await host.SetupAsync(owner);
        var conversation = await Good<Conversation>(await owner.PostAsJsonAsync("/api/conversations", new CreateConversationRequest(ScopeNodeIds: [root])));
        var grant = await host.GrantAsync(owner, root, "controlAtlas");
        using var agent = IntegrationTestHost.Agent(grant.Url, grant.Token);
        var accepted = await Good<AgentActionView>(await Send(agent, "conversation.start",
            new OperatorConversationStartArgs(conversation.Id, "Recover the saved receipt."), workspace, "recover-receipt"));
        var snapshot = accepted.Result!.Value.Deserialize<ConversationExecutionSnapshot>(Json)!;
        await WaitForExecution(agent, workspace, conversation.Id, snapshot.Execution.Id, "completed");
        using (var scope = host.Services.CreateScope())
        {
            // Model the crash boundary after acceptance but before the waiting
            // operator action records its final return value.
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            var receipt = await db.Set<AgentActionReceipt>().SingleAsync(r => r.Id == accepted.Id);
            receipt.Status = "running"; receipt.CompletedAt = null;
            receipt.ResultJson = JsonSerializer.Serialize(new { Kind = "conversationExecution", Accepted = true,
                WorkspaceId = workspace, ConversationId = conversation.Id, ExecutionId = snapshot.Execution.Id, UserMessageId = snapshot.User.Id }, Json);
            await db.SaveChangesAsync();
        }
        var recovered = await Good<AgentActionView>(await agent.GetAsync("/agent/v1/actions/" + accepted.Id));
        Assert.Equal("interrupted", recovered.Status);
        Assert.Equal(snapshot.Execution.Id, recovered.Result!.Value.GetProperty("executionId").GetString());
        Assert.Contains("conversation.execution", recovered.Error);
        var status = await Run<ConversationExecutionSnapshot>(agent, "conversation.execution",
            new OperatorConversationExecutionArgs(conversation.Id, snapshot.Execution.Id), workspace);
        Assert.Equal("completed", status.Execution.Status); Assert.NotNull(status.Assistant);
        using var check = host.Services.CreateScope(); Assert.Single(await check.ServiceProvider.GetRequiredService<AtlasDb>().Calls.ToListAsync());
    }

    private static Task<HttpResponseMessage> Send(HttpClient client, string action, object arguments, string workspace, string? key = null, CancellationToken ct = default) =>
        client.PostAsJsonAsync("/agent/v1/actions", new AgentActionRequest(action, JsonSerializer.Serialize(arguments, Json), workspace, key), ct);

    private static async Task<T> Run<T>(HttpClient client, string action, object arguments, string workspace, string? key = null)
    {
        var receipt = await Good<AgentActionView>(await Send(client, action, arguments, workspace, key));
        return receipt.Result!.Value.Deserialize<T>(Json)!;
    }

    private static async Task<AgentActionView> WaitForReceipt(HttpClient client, string id, string state)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            var receipt = await Good<AgentActionView>(await client.GetAsync("/agent/v1/actions/" + id, timeout.Token));
            if (receipt.Status == state) return receipt;
            await Task.Delay(20, timeout.Token);
        }
    }

    private static async Task<ConversationExecutionSnapshot> WaitForExecution(HttpClient client, string workspace, string conversation, string execution, string state)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            var receipt = await Good<AgentActionView>(await Send(client, "conversation.execution", new OperatorConversationExecutionArgs(conversation, execution), workspace, ct: timeout.Token));
            var snapshot = receipt.Result!.Value.Deserialize<ConversationExecutionSnapshot>(Json)!;
            if (snapshot.Execution.Status == state) return snapshot;
            Assert.True(snapshot.Execution.IsActive, snapshot.Execution.Error);
            await Task.Delay(20, timeout.Token);
        }
    }

    private static async Task<T> Good<T>(HttpResponseMessage response)
    { Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync()); return (await response.Content.ReadFromJsonAsync<T>())!; }
}
