using System.Net;
using System.Text;
using System.Text.Json;
using Atlas.Api.Providers;
using Atlas.Api.Research;
using Microsoft.Extensions.AI;

namespace Atlas.Api.Tests;

public sealed class ProgressiveProviderTests
{
    private static JsonElement Schema => JsonSerializer.SerializeToElement(new { type = "object", properties = new { }, additionalProperties = false });
    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request);
    }
    private static HttpResponseMessage Stream(params object[] events) => new(HttpStatusCode.OK)
    { Content = new StringContent(string.Join("\n\n", events.Select(e => "data: " + JsonSerializer.Serialize(e))) + "\n\n", Encoding.UTF8, "text/event-stream") };

    [Fact]
    public async Task Local_reads_preserve_stateless_items_use_namespaces_and_reserve_each_new_model_call()
    {
        var requests = new List<JsonElement>(); var reserves = 0; var reads = 0;
        var observations = new List<ResearchInvocationObservation>();
        var reasoning = new { type = "reasoning", id = "reason-1", summary = Array.Empty<object>(), encrypted_content = "opaque-encrypted-state" };
        var call = new { type = "function_call", id = "item-1", call_id = "call-1", name = "get_source", @namespace = "atlas_knowledge", arguments = "{\"sourceId\":\"saved-source\",\"offset\":0,\"length\":1000}" };
        var handler = new Handler(async request =>
        {
            requests.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync()).RootElement.Clone());
            return requests.Count == 1
                ? Stream(new { type = "response.output_item.done", item = reasoning }, new { type = "response.output_item.done", item = call },
                    new { type = "response.completed", response = new { id = "first", output = new object[] { reasoning, call }, usage = new { input_tokens = 100, output_tokens = 20 } } })
                : Stream(new { type = "response.output_text.delta", delta = "{\"answer\":\"Saved evidence supports a bounded experiment.\"}" },
                    new { type = "response.completed", response = new { id = "second", output = Array.Empty<object>(), usage = new { input_tokens = 140, output_tokens = 30 } } });
        });
        var session = new ReadOnlyKnowledgeSession((name, arguments, _) =>
        {
            reads++; Assert.Equal("get_source", name); Assert.Equal("saved-source", arguments.GetProperty("sourceId").GetString());
            return Task.FromResult(new KnowledgeReadResult(new { id = "saved-source", origin = "importedCitation", excerpt = "Unverified recorded reference." }, ["saved-source"]));
        }, _ => { reserves++; return Task.CompletedTask; }, observeInvocation: (observation, _) => { observations.Add(observation); return Task.CompletedTask; });
        using var client = new ResponsesChatClient(new HttpClient(handler), _ => Task.FromResult("not-in-body"), "test", Schema, false)
        { ReadTools = session, InputTokenBudget = 32768 };
        var answer = await client.GetResponseAsync([new(ChatRole.System, "Read evidence only."), new(ChatRole.User, "Explain this research.")]);
        Assert.Contains("bounded experiment", answer.Text); Assert.Equal(2, client.ModelRequests); Assert.Equal(1, reserves); Assert.Equal(1, reads);
        Assert.Equal(240, client.Usage.InputTokens); Assert.Equal(50, client.Usage.OutputTokens); Assert.Equal(0, client.Usage.SearchCalls);
        Assert.Equal(["running", "completed", "running", "completed"], observations.Select(o => o.Outcome));
        Assert.Equal([1, 1, 2, 2], observations.Select(o => o.Ordinal));
        Assert.Equal([100L, 140L], observations.Where(o => o.Outcome == "completed").Select(o => o.Usage!.InputTokens));
        Assert.Equal([20L, 30L], observations.Where(o => o.Outcome == "completed").Select(o => o.Usage!.OutputTokens));
        Assert.Contains("saved-source", session.AllowedSourceIds);
        Assert.Equal("namespace", requests[0].GetProperty("tools")[0].GetProperty("type").GetString());
        var replay = requests[1].GetProperty("input").EnumerateArray().ToArray();
        Assert.Equal("opaque-encrypted-state", replay.Single(i => i.TryGetProperty("type", out var t) && t.GetString() == "reasoning").GetProperty("encrypted_content").GetString());
        var result = replay.Single(i => i.TryGetProperty("type", out var t) && t.GetString() == "function_call_output");
        Assert.Equal("call-1", result.GetProperty("call_id").GetString());
        Assert.All(requests, body => { Assert.False(body.GetProperty("store").GetBoolean()); Assert.True(body.GetProperty("stream").GetBoolean());
            Assert.False(body.TryGetProperty("previous_response_id", out _)); Assert.False(body.TryGetProperty("max_output_tokens", out _));
            Assert.DoesNotContain("not-in-body", body.GetRawText()); });
    }

    [Fact]
    public async Task Last_model_request_disables_more_local_tools_and_partial_usage_is_not_invented()
    {
        var count = 0; var reserved = 0; JsonElement last = default;
        var handler = new Handler(async request =>
        {
            count++; last = JsonDocument.Parse(await request.Content!.ReadAsStringAsync()).RootElement.Clone();
            if (count == 3) return Stream(new { type = "response.output_text.delta", delta = "{}" },
                new { type = "response.completed", response = new { output = Array.Empty<object>(), usage = new { input_tokens = 10, output_tokens = 10 } } });
            return Stream(new { type = "response.completed", response = new { output = new[] { new { type = "function_call", call_id = "call-" + count,
                name = "get_topic_summary", arguments = "{\"nodeId\":null}" } } } });
        });
        var session = new ReadOnlyKnowledgeSession((_, _, _) => Task.FromResult(new KnowledgeReadResult(new { status = "missing" }, [])),
            _ => { reserved++; return Task.CompletedTask; });
        using var client = new ResponsesChatClient(new HttpClient(handler), _ => Task.FromResult("fake"), "test", Schema, false) { ReadTools = session };
        await client.GetResponseAsync([new(ChatRole.User, "What do we know?")]);
        Assert.Equal(3, count); Assert.Equal(2, reserved); Assert.Equal(2, session.CallCount);
        Assert.Equal("none", last.GetProperty("tool_choice").GetString()); Assert.False(last.TryGetProperty("tools", out _));
        Assert.Null(client.Usage.InputTokens); Assert.Null(client.Usage.OutputTokens);
    }

    [Fact]
    public async Task Complete_serialized_request_is_checked_before_credentials_or_provider_calls()
    {
        var calls = 0; var credentials = 0;
        var handler = new Handler(_ => { calls++; throw new InvalidOperationException("Must not call a provider"); });
        using var client = new ResponsesChatClient(new HttpClient(handler), _ => { credentials++; return Task.FromResult("fake"); }, "test", Schema, false)
        { InputTokenBudget = 100, ModelContextTokens = 200, OutputReserveTokens = 100 };
        var error = await Assert.ThrowsAsync<ProviderException>(() => client.GetResponseAsync([new(ChatRole.User, new string('界', 400))]));
        Assert.Equal(413, error.StatusCode); Assert.Equal(0, calls); Assert.Equal(0, credentials); Assert.Equal(0, client.ModelRequests);
        Assert.Contains("No text was silently removed", error.Message);
    }

    [Fact]
    public async Task Incomplete_stream_does_not_execute_announced_reads_or_retry_the_provider()
    {
        var calls = 0; var reads = 0;
        var handler = new Handler(_ => { calls++; return Task.FromResult(Stream(new { type = "response.output_item.done", item = new {
            type = "function_call", name = "get_source", call_id = "never", arguments = "{}" } })); });
        using var client = new ResponsesChatClient(new HttpClient(handler), _ => Task.FromResult("fake"), "test", Schema, false)
        { ReadTools = new((_, _, _) => { reads++; return Task.FromResult(new KnowledgeReadResult(new { }, [])); }, _ => Task.CompletedTask) };
        await Assert.ThrowsAsync<ProviderException>(() => client.GetResponseAsync([new(ChatRole.User, "Read it.")]));
        Assert.Equal(1, calls); Assert.Equal(0, reads);
    }

    [Fact]
    public async Task Failed_dispatch_records_available_usage_without_leaking_provider_error_content_or_replaying()
    {
        var observations = new List<ResearchInvocationObservation>();
        var handler = new Handler(_ => Task.FromResult(Stream(new { type = "response.incomplete", response = new
        { error = new { message = "provider-private-detail" }, usage = new { input_tokens = 77, output_tokens = 9 } } })));
        using var client = new ResponsesChatClient(new HttpClient(handler), _ => Task.FromResult("credential"), "test", Schema, false)
        {
            ReadTools = new((_, _, _) => Task.FromResult(new KnowledgeReadResult(new { }, [])), _ => Task.CompletedTask,
                observeInvocation: (observation, _) => { observations.Add(observation); return Task.CompletedTask; })
        };
        await Assert.ThrowsAsync<ProviderException>(() => client.GetResponseAsync([new(ChatRole.User, "Explain the records.")]));
        Assert.Equal(1, client.ModelRequests); Assert.Equal(["running", "failed"], observations.Select(o => o.Outcome));
        Assert.Equal(77, observations[1].Usage!.InputTokens); Assert.Equal(9, observations[1].Usage!.OutputTokens);
        Assert.DoesNotContain("provider-private-detail", JsonSerializer.Serialize(observations));
    }

    [Fact]
    public async Task Oversized_read_and_unknown_tools_cannot_authorize_fabricated_citations()
    {
        var reads = 0;
        var session = new ReadOnlyKnowledgeSession((_, _, _) => { reads++; return Task.FromResult(new KnowledgeReadResult(new { text = new string('x', 2000) }, ["not-supplied"])); },
            _ => Task.CompletedTask, characterBudget: 1000);
        var args = JsonSerializer.SerializeToElement(new { sourceId = "test" });
        Assert.Contains("Unknown", await session.ExecuteAsync("approve_research", args, default)); Assert.Equal(0, reads);
        Assert.Contains("not supplied", await session.ExecuteAsync("get_source", args, default)); Assert.Empty(session.AllowedSourceIds); Assert.Equal(1, reads);
    }
}
