using System.Net;
using System.Net.Http.Json;
using Atlas.Api.Campaigns;
using Atlas.Api.Conversations;
using Atlas.Api.Data;
using Atlas.Api.Research;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Atlas.Api.Tests;

public sealed class CommandIdempotencyTests
{
    [Fact]
    public async Task A_retry_request_key_cannot_commit_a_new_research_command()
    {
        using var host = new CommandHost(); var conversation = await host.SetupAsync();
        var original = await Send(host.Client, conversation.Id, new("Explain progressive fracture.", RequestId: "original"));
        var retry = await Good<ConversationExecutionSnapshot>(await host.Client.PostAsJsonAsync(
            $"/api/conversations/{conversation.Id}/messages/{original.User.Id}/retry", new RetryConversationRequest("retry-key")));
        await Terminal(host.Client, retry);

        var response = await host.Client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/executions",
            new MessageRequest("/research Compare the fracture algorithms.", RequestId: "retry-key", Unified: true));
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Empty(await db.Set<ResearchCampaign>().ToListAsync());
        Assert.Equal(3, await db.Messages.CountAsync());
        Assert.Equal(2, await db.Set<ConversationExecution>().CountAsync());
        Assert.Equal(2, await db.Calls.CountAsync());
    }

    [Theory]
    [InlineData("mode")]
    [InlineData("attachments")]
    [InlineData("profile")]
    public async Task Command_replays_require_the_original_payload_and_preserve_exact_replays(string changed)
    {
        using var host = new CommandHost(); var conversation = await host.SetupAsync();
        var request = new MessageRequest("/research Compare fracture algorithms.", RequestId: "same-command",
            ContextProfile: "balanced", Unified: changed != "mode",
            Attachments: changed == "attachments" ? [new("notes.md", "Preserve this attached research context.", "text/markdown")] : null);
        var first = await Send(host.Client, conversation.Id, request);
        var same = await Send(host.Client, conversation.Id, request);
        Assert.Equal(first.Execution.Id, same.Execution.Id);
        Assert.Equal(first.User.Id, same.User.Id);
        Assert.Equal(first.Assistant!.Id, same.Assistant!.Id);

        var response = await host.Client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/executions",
            request with { Unified = true, Attachments = null, ContextProfile = changed == "profile" ? "extended" : "balanced" });
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Equal(2, await db.Messages.CountAsync());
        Assert.Single(await db.Set<ConversationExecution>().ToListAsync());
        Assert.Equal(changed == "profile" ? 1 : 0, await db.Set<ResearchCampaign>().CountAsync());
        Assert.Equal(changed == "profile" ? 0 : 1, await db.Calls.CountAsync());
    }

    [Fact]
    public async Task A_new_explicit_research_command_remains_available_during_an_answer()
    {
        using var host = new CommandHost(); var conversation = await host.SetupAsync();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Engine.ChatHandler = async (_, ct) =>
        {
            started.TrySetResult(); await release.Task.WaitAsync(ct);
            return new("The original answer finished.", []);
        };
        var answer = await Good<ConversationExecutionSnapshot>(await host.Client.PostAsJsonAsync(
            $"/api/conversations/{conversation.Id}/executions", new MessageRequest("Explain structural integrity.", RequestId: "answer")));
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var command = await Send(host.Client, conversation.Id,
                new("/research Compare the fracture algorithms.", RequestId: "new-research-command", Unified: true));
            Assert.Equal("completed", command.Execution.Status);
            Assert.Equal("applied", command.Assistant!.ResearchAction!.Status);
            var running = (await host.Client.GetFromJsonAsync<ConversationExecutionSnapshot>(
                $"/api/conversations/{conversation.Id}/executions/{answer.Execution.Id}"))!;
            Assert.Equal("running", running.Execution.Status);
            using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            Assert.Single(await db.Set<ResearchCampaign>().ToListAsync());
            Assert.Single(await db.Calls.ToListAsync());
        }
        finally { release.TrySetResult(); await Terminal(host.Client, answer); }
    }

    private static async Task<ConversationExecutionSnapshot> Send(HttpClient client, string conversationId, MessageRequest request) =>
        await Good<ConversationExecutionSnapshot>(await client.PostAsJsonAsync($"/api/conversations/{conversationId}/messages", request));

    private static async Task<ConversationExecutionSnapshot> Terminal(HttpClient client, ConversationExecutionSnapshot accepted)
    {
        var expires = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < expires)
        {
            var snapshot = (await client.GetFromJsonAsync<ConversationExecutionSnapshot>(
                $"/api/conversations/{accepted.Execution.ConversationId}/executions/{accepted.Execution.Id}"))!;
            if (!snapshot.Execution.IsActive) { Assert.Equal("completed", snapshot.Execution.Status); return snapshot; }
            await Task.Delay(20);
        }
        throw new TimeoutException("The deterministic test answer did not finish.");
    }

    private static async Task<T> Good<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }

    private sealed class CommandHost : IDisposable
    {
        private readonly AtlasFactory factory = new();
        private readonly WebApplicationFactory<Program> application;
        public HttpClient Client { get; }
        public IServiceProvider Services => application.Services;
        public RecordingEngine Engine => factory.Engine;
        public CommandHost()
        {
            factory.Configuration["Memory:AutomaticSummaries"] = "false";
            factory.Configuration["Memory:AutomaticCompaction"] = "false";
            application = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            {
                foreach (var worker in services.Where(s => s.ServiceType == typeof(IHostedService)
                    && s.ImplementationType?.Assembly == typeof(AtlasApplication).Assembly
                    && s.ImplementationType != typeof(ConversationExecutionWorker)).ToArray()) services.Remove(worker);
            }));
            Client = application.CreateClient();
        }
        public async Task<Conversation> SetupAsync()
        {
            var root = await factory.SetupAsync(Client);
            return await Good<Conversation>(await Client.PostAsJsonAsync("/api/conversations", new CreateConversationRequest(ScopeNodeIds: [root])));
        }
        public void Dispose() { Client.Dispose(); application.Dispose(); factory.Dispose(); }
    }
}
