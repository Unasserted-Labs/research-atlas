using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Net;
using System.Text;
using System.Text.Json;
using Atlas.Api.Providers;
using Atlas.Api.Research;
using Microsoft.Extensions.AI;

namespace Atlas.Api.Tests;

public sealed class ConversationProviderProgressTests
{
    private static JsonElement Schema => JsonSerializer.SerializeToElement(new
    { type = "object", properties = new { content = new { type = "string" } }, required = new[] { "content" }, additionalProperties = false });

    [Fact]
    public async Task Readable_escaped_content_and_response_identity_arrive_before_terminal_completion()
    {
        var pipe = new Pipe();
        var observations = new ConcurrentQueue<ChatProgress>();
        var draftReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = 0;
        using var handler = new Handler((_, _) =>
        {
            requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(pipe.Reader.AsStream()) });
        });
        using var client = Client(handler, observations, progress =>
        { if (progress.Kind == "content" && progress.Text == "Wall 🧱\n\"quote\"") draftReady.TrySetResult(); });
        var response = client.GetResponseAsync([new(ChatRole.User, "Explain destructible walls.")]);
        await Write(pipe,
            new { type = "response.created", response = new { id = "response-early" } },
            new { type = "response.output_item.done", item = new { type = "reasoning", encrypted_content = "private-reasoning-value" } },
            new { type = "response.web_search_call.in_progress", item_id = "web-1" });
        foreach (var fragment in new[] { "{\"metadata\":{\"content\":\"not-readable-content\"},\"content\":\"Wall ", "\\uD83", "E\\uDDF", "1\\n\\\"quote\\\"" })
            await Write(pipe, new { type = "response.output_text.delta", delta = fragment });
        await draftReady.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(response.IsCompleted);
        Assert.Contains(observations, o => o.Kind == "provider" && o.ResponseId == "response-early");
        Assert.Contains(observations, o => o.Kind == "activity" && o.Text == "Looking up web sources");
        Assert.DoesNotContain(observations, o => o.Text?.Contains("private-reasoning-value") == true || o.Text?.Contains("not-readable-content") == true);
        Assert.DoesNotContain(observations.Where(o => o.Kind == "content"), o => o.Text!.Contains('�'));

        // The terminal representation can supply a correction; it replaces a draft instead of
        // appending the same text again. Rendering it is still separate from schema validation.
        var finalText = JsonSerializer.Serialize(new { content = "Wall 🧱\n\"quote\"." });
        await Write(pipe, new { type = "response.completed", response = new
        {
            id = "response-early", output = new[] { new { type = "message", content = new[] { new { type = "output_text", text = finalText } } } },
            usage = new { input_tokens = 21, output_tokens = 8 }
        } });
        await pipe.Writer.CompleteAsync();
        var answer = await response.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(finalText, answer.Text); Assert.Equal(1, requests);
        Assert.Equal("Wall 🧱\n\"quote\".", observations.Last(o => o.Kind == "content").Text);
        var completed = Assert.Single(observations, o => o.Kind == "invocation" && o.Outcome == "completed");
        Assert.Equal("response-early", completed.ResponseId); Assert.Equal(21, completed.Usage!.InputTokens); Assert.Equal(8, completed.Usage.OutputTokens);
    }

    [Fact]
    public async Task Chunk_boundaries_cannot_turn_nested_fields_or_json_syntax_into_a_readable_answer()
    {
        const string raw = "{\"discovery\":{\"content\":\"hidden\",\"nested\":[{\"x\":\"}\\\"{\"}]},\"unused\":false,\"content\":\"A \\u0062ond\\twith \\\\ and \\/ marks.\",\"citedSourceIds\":[]}";
        var events = raw.Select(c => (object)new { type = "response.output_text.delta", delta = c.ToString() }).ToList();
        events.Add(new { type = "response.completed", response = new { id = "characters", output = Array.Empty<object>() } });
        var observations = new ConcurrentQueue<ChatProgress>();
        using var handler = new Handler((_, _) => Task.FromResult(Sse(events.ToArray())));
        using var client = Client(handler, observations);
        await client.GetResponseAsync([new(ChatRole.User, "Explain.")]);
        Assert.Equal("A bond\twith \\ and / marks.", observations.Last(o => o.Kind == "content").Text);
        Assert.DoesNotContain(observations, o => o.Text?.Contains("hidden") == true || o.Text?.Contains("citedSourceIds") == true);
    }

    [Theory]
    [InlineData("response.failed")]
    [InlineData("response.incomplete")]
    [InlineData("disconnected")]
    public async Task Failure_keeps_partial_text_response_identity_and_available_usage_without_retrying(string terminal)
    {
        var observations = new ConcurrentQueue<ChatProgress>(); var requests = 0;
        var events = new List<object>
        {
            new { type = "response.created", response = new { id = "failed-response" } },
            new { type = "response.output_text.delta", delta = "{\"content\":\"Partial answer" }
        };
        if (terminal != "disconnected") events.Add(new { type = terminal, response = new
        { id = "failed-response", usage = new { input_tokens = 33, output_tokens = 7 }, error = new { message = "private-provider-detail" } } });
        using var handler = new Handler((_, _) => { requests++; return Task.FromResult(Sse(events.ToArray())); });
        using var client = Client(handler, observations);
        await Assert.ThrowsAsync<ProviderException>(() => client.GetResponseAsync([new(ChatRole.User, "Explain.")]));
        Assert.Equal(1, requests); Assert.Equal("Partial answer", observations.Last(o => o.Kind == "content").Text);
        var failed = Assert.Single(observations, o => o.Kind == "invocation" && o.Outcome == "failed");
        Assert.Equal("failed-response", failed.ResponseId);
        Assert.Equal(terminal == "disconnected" ? null : 33L, failed.Usage!.InputTokens);
        Assert.Equal(terminal == "disconnected" ? null : 7L, failed.Usage.OutputTokens);
        Assert.DoesNotContain("private-provider-detail", JsonSerializer.Serialize(observations));
        Assert.DoesNotContain(observations, o => o.Outcome == "completed");
    }

    [Theory]
    [InlineData("caller")]
    [InlineData("session")]
    [InlineData("transport")]
    public async Task Caller_stop_session_disconnect_and_internal_cancellation_have_distinct_meanings(string cause)
    {
        using var caller = new CancellationTokenSource(); using var session = new CancellationTokenSource();
        var dispatched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observations = new ConcurrentQueue<ChatProgress>();
        using var handler = new Handler(async (_, ct) =>
        {
            dispatched.SetResult();
            if (cause == "transport") throw new TaskCanceledException("private-auth-details");
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("Unreachable");
        });
        using var client = Client(handler, observations, session: session.Token);
        var request = client.GetResponseAsync([new(ChatRole.User, "Explain.")], cancellationToken: caller.Token);
        await dispatched.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (cause == "caller")
        {
            caller.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        }
        else
        {
            if (cause == "session") session.Cancel();
            var error = await Assert.ThrowsAsync<ProviderException>(() => request);
            Assert.Contains(cause == "session" ? "[providerSession]" : "[providerConnection]", error.Message);
            Assert.DoesNotContain("time budget", error.Message);
            Assert.DoesNotContain("private-auth-details", error.Message);
        }
        Assert.Single(observations, o => o.Kind == "invocation" && o.Outcome == "cancelled");
    }

    [Fact]
    public async Task Local_continuations_report_real_reads_and_each_invocation_without_concatenating_answers()
    {
        var observations = new ConcurrentQueue<ChatProgress>(); var requests = 0; var reads = 0;
        var call = new { type = "function_call", id = "local-1", call_id = "read-1", name = "get_source", arguments = "{}" };
        using var handler = new Handler((_, _) => Task.FromResult(++requests == 1
            ? Sse(new { type = "response.output_text.delta", delta = "{\"content\":\"Temporary pre-read draft\"}" },
                new { type = "response.completed", response = new { id = "first", output = new[] { call }, usage = new { input_tokens = 10, output_tokens = 2 } } })
            : Sse(new { type = "response.output_text.delta", delta = "{\"content\":\"Source-backed answer\"}" },
                new { type = "response.completed", response = new { id = "second", output = Array.Empty<object>(), usage = new { input_tokens = 14, output_tokens = 3 } } })));
        using var client = Client(handler, observations);
        client.ReadTools = new((_, _, _) => { reads++; return Task.FromResult(new KnowledgeReadResult(new { excerpt = "saved" }, [])); }, _ => Task.CompletedTask);
        await client.GetResponseAsync([new(ChatRole.User, "Check saved evidence.")]);
        Assert.Equal(2, requests); Assert.Equal(1, reads);
        Assert.Contains(observations, o => o.Kind == "activity" && o.Text == "Reading saved research");
        Assert.Equal("Source-backed answer", observations.Last(o => o.Kind == "content").Text);
        Assert.Equal([1, 2], observations.Where(o => o.Kind == "invocation" && o.Outcome == "completed").Select(o => o.Ordinal));
        Assert.Equal(24, client.Usage.InputTokens); Assert.Equal(5, client.Usage.OutputTokens);
        Assert.DoesNotContain(observations, o => o.Text?.Contains("get_source") == true || o.Text?.Contains("excerpt") == true);
    }

    [Fact]
    public async Task Stop_racing_with_a_terminal_event_still_accounts_for_observed_usage()
    {
        using var cancellation = new CancellationTokenSource();
        var observations = new ConcurrentQueue<ChatProgress>();
        using var handler = new Handler((_, _) => Task.FromResult(Sse(
            new { type = "response.output_text.delta", delta = "{\"content\":\"Answer\"}" },
            new { type = "response.completed", response = new
            { id = "stop-at-terminal", output = Array.Empty<object>(), usage = new { input_tokens = 12, output_tokens = 4 } } })));
        using var client = Client(handler, observations);
        client.Progress = (update, ct) =>
        {
            observations.Enqueue(update);
            if (update.Kind == "provider" && update.ResponseId == "stop-at-terminal") cancellation.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.GetResponseAsync([new(ChatRole.User, "Explain.")], cancellationToken: cancellation.Token));
        var final = Assert.Single(observations, o => o.Kind == "invocation" && o.Outcome == "cancelled");
        Assert.Equal("stop-at-terminal", final.ResponseId); Assert.Equal(12, final.Usage!.InputTokens); Assert.Equal(4, final.Usage.OutputTokens);
    }

    private static ResponsesChatClient Client(HttpMessageHandler handler, ConcurrentQueue<ChatProgress> observations,
        Action<ChatProgress>? observe = null, CancellationToken session = default) =>
        new(new HttpClient(handler), _ => Task.FromResult("fixture-credential"), "fixture-model", Schema, false, session)
        { Progress = (progress, _) => { observations.Enqueue(progress); observe?.Invoke(progress); return Task.CompletedTask; } };

    private static async Task Write(Pipe pipe, params object[] events)
    {
        foreach (var item in events) await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes("data: " + JsonSerializer.Serialize(item) + "\n\n"));
    }

    private static HttpResponseMessage Sse(params object[] events) => new(HttpStatusCode.OK)
    { Content = new StringContent(string.Concat(events.Select(e => "data: " + JsonSerializer.Serialize(e) + "\n\n")), Encoding.UTF8, "text/event-stream") };

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }
}
