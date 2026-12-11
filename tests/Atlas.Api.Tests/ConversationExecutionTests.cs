using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Atlas.Api.Context;
using Atlas.Api.Conversations;
using Atlas.Api.Data;
using Atlas.Api.Discovery;
using Atlas.Api.Providers;
using Atlas.Api.Research;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Atlas.Api.Tests;

public sealed class ConversationExecutionTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task Acceptance_and_idempotent_observation_do_not_wait_for_or_duplicate_the_answer()
    {
        using var factory = new AtlasFactory(); using var client = factory.CreateClient();
        var root = await factory.SetupAsync(client); var conversation = await Create(client, root);
        var started = Signal(); var release = Signal(); var calls = 0;
        factory.Engine.ChatHandler = async (input, ct) =>
        {
            Interlocked.Increment(ref calls); Assert.Empty(input.History); started.TrySetResult();
            await release.Task.WaitAsync(ct); return new("Completed once.", []);
        };
        var request = new MessageRequest("Explain structural integrity.", RequestId: "accepted-once", Unified: true);
        ConversationExecutionSnapshot? accepted = null;
        try
        {
            accepted = await Start(client, conversation, request);
            Assert.Equal("pending", accepted.User.ResponseStatus); Assert.Null(accepted.Assistant);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var duplicate = await Start(client, conversation, request);
            Assert.Equal(accepted.Execution.Id, duplicate.Execution.Id); Assert.Equal(accepted.User.Id, duplicate.User.Id);
            Assert.Equal("running", duplicate.Execution.Status); Assert.Equal(1, calls);
            Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(Executions(conversation), request with { Content = "Changed payload" })).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(Executions(conversation), request with { RequestId = "second-question" })).StatusCode);
            Assert.Single(await Messages(client, conversation));
            using (var scope = factory.Services.CreateScope()) Assert.Single(await scope.ServiceProvider.GetRequiredService<AtlasDb>().Calls.ToListAsync());

            release.TrySetResult();
            var completed = await Terminal(client, accepted);
            Assert.Equal("completed", completed.Execution.Status); Assert.Equal("Completed once.", completed.Assistant!.Content);
            var observedAgain = await Start(client, conversation, request);
            Assert.Equal(completed.Assistant.Id, observedAgain.Assistant!.Id); Assert.Equal(1, calls);
            Assert.Equal(2, (await Messages(client, conversation)).Length);
        }
        finally { release.TrySetResult(); if (accepted is not null) await Drain(factory, accepted.Execution.Id); }
    }

    [Fact]
    public async Task Stop_freezes_the_draft_and_rejects_late_answer_and_proposals_even_if_provider_ignores_cancellation()
    {
        using var factory = new AtlasFactory(); using var client = factory.CreateClient();
        var root = await factory.SetupAsync(client); var conversation = await Create(client, root, "research");
        var started = Signal(); var release = Signal(); CancellationToken providerToken = default;
        factory.Engine.ChatHandler = async (input, ct) =>
        {
            providerToken = ct;
            await input.Progress!(new("invocation", 1, Outcome: "running"), ct);
            await input.Progress(new("content", 1, "Draft received before stopping.", "stop-response"), ct);
            await input.Progress(new("provider", 1, ResponseId: "stop-response"), ct);
            started.TrySetResult(); await release.Task; // deliberately ignores cancellation
            await input.Progress(new("content", 1, "A late draft must stay hidden.", "stop-response"), CancellationToken.None);
            await input.Progress(new("invocation", 1, ResponseId: "stop-response", Usage: new(50, 9, 1), Outcome: "completed"), CancellationToken.None);
            return new("A late answer must not be committed.", [], [new("Late proposal", "Should work begin?", "Not authorized after stop.")]);
        };
        ConversationExecutionSnapshot? accepted = null;
        try
        {
            accepted = await Start(client, conversation, new("Research the fracture alternatives.", RequestId: "stop-race"));
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var stopped = await Stop(client, accepted);
            Assert.Equal("stopped", stopped.Status); Assert.True(providerToken.IsCancellationRequested);
            Assert.Equal("Draft received before stopping.", stopped.PartialContent);
            Assert.Equal("stopped", (await Stop(client, accepted)).Status);
            release.TrySetResult(); await Drain(factory, accepted.Execution.Id);
            var final = await Snapshot(client, accepted);
            Assert.Equal("stopped", final.Execution.Status); Assert.Null(final.Assistant);
            Assert.Equal("Draft received before stopping.", final.Execution.PartialContent);
            Assert.Equal(50, final.Execution.Usage!.InputTokens); Assert.Equal(9, final.Execution.Usage.OutputTokens);
            Assert.Equal("failed", final.User.ResponseStatus); Assert.Single(await Messages(client, conversation));
            using var scope = factory.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            Assert.Empty(await db.Proposals.ToListAsync()); Assert.Empty(await db.ResearchGoals.ToListAsync()); Assert.Empty(await db.Jobs.ToListAsync());
        }
        finally { release.TrySetResult(); if (accepted is not null) await Drain(factory, accepted.Execution.Id); }
    }

    [Fact]
    public async Task Retry_uses_the_original_question_and_document_and_preserves_the_failed_attempt()
    {
        using var factory = new AtlasFactory(); using var client = factory.CreateClient();
        var root = await factory.SetupAsync(client); var conversation = await Create(client, root);
        const string document = "\ufeff# Original notes\r\nPreserve Ω and 🧱 exactly.\r\n";
        var calls = 0; var inputs = new ConcurrentQueue<ChatInput>();
        factory.Engine.ChatHandler = async (input, ct) =>
        {
            inputs.Enqueue(input); var ordinal = Interlocked.Increment(ref calls);
            await input.Progress!(new("invocation", 1, Outcome: "running"), ct);
            if (ordinal == 1)
            {
                await input.Progress(new("content", 1, "Unfinished original draft.", "failed-first"), ct);
                await input.Progress(new("invocation", 1, ResponseId: "failed-first", Usage: new(45, 4, 1), Outcome: "failed"), CancellationToken.None);
                throw new AtlasProblem(502, "Provider stream failed", "[providerStream] The stream ended before completion.");
            }
            await input.Progress(new("invocation", 1, ResponseId: "successful-retry", Usage: new(55, 8, 0), Outcome: "completed"), CancellationToken.None);
            return new("The explicitly retried answer.", []);
        };
        var accepted = await Start(client, conversation, new("Discuss these notes.", RequestId: "original-question", Attachments: [new("notes.md", document, "text/markdown")]));
        var failed = await Terminal(client, accepted); Assert.Equal("failed", failed.Execution.Status);
        Assert.Equal("providerStream", failed.Execution.FailureStage); Assert.Equal("Unfinished original draft.", failed.Execution.PartialContent);
        Assert.Equal(1, calls);
        var retried = await Retry(client, conversation, accepted.User.Id, "explicit-retry");
        Assert.Equal(accepted.User.Id, retried.User.Id); Assert.Equal("retry", retried.Execution.Kind); Assert.Equal(2, retried.Execution.AttemptNumber);
        Assert.NotEqual(accepted.Execution.Id, retried.Execution.Id);
        var completed = await Terminal(client, retried);
        Assert.Equal("completed", completed.Execution.Status); Assert.Equal("completed", completed.User.ResponseStatus);
        Assert.Equal("The explicitly retried answer.", completed.Assistant!.Content);
        var exactRepeat = await Retry(client, conversation, accepted.User.Id, "explicit-retry");
        Assert.Equal(completed.Execution.Id, exactRepeat.Execution.Id); Assert.Equal(2, calls);
        var original = await Snapshot(client, accepted);
        Assert.Equal("failed", original.Execution.Status); Assert.Equal(failed.Execution.Error, original.Execution.Error);
        Assert.Equal("failed-first", original.Execution.ProviderResponseId); Assert.Equal(45, original.Execution.Usage!.InputTokens);
        Assert.Equal("Unfinished original draft.", original.Execution.PartialContent); Assert.Null(original.Assistant);
        Assert.All(inputs, input => { Assert.Equal("Discuss these notes.", input.Question); Assert.Empty(input.History); Assert.Contains("Preserve Ω and 🧱 exactly.", input.Context); });
        var attachment = Assert.Single(completed.User.Attachments);
        Assert.Equal(Assert.Single(accepted.User.Attachments).Id, attachment.Id);
        Assert.Equal(Encoding.UTF8.GetBytes(document), await client.GetByteArrayAsync($"/api/conversations/{conversation.Id}/attachments/{attachment.Id}"));
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/messages/{accepted.User.Id}/retry", new RetryConversationRequest("original-question"))).StatusCode);
        using var scope = factory.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Equal(2, await db.Messages.CountAsync()); Assert.Single(await db.Set<ChatAttachment>().ToListAsync()); Assert.Equal(2, await db.Calls.CountAsync());
        Assert.Equal(2, await db.Set<ConversationExecution>().CountAsync());
    }

    [Fact]
    public async Task Regenerate_retains_both_answers_and_uses_only_context_before_the_original_question()
    {
        using var factory = new AtlasFactory(); using var client = factory.CreateClient();
        var root = await factory.SetupAsync(client); var conversation = await Create(client, root);
        var mainAnswers = 0; ChatInput? regeneration = null; ChatInput? followup = null;
        factory.Engine.ChatHandler = (input, _) =>
        {
            var answer = input.Question switch
            {
                "PRIMER_QUESTION" => "PRIMER_ANSWER",
                "MAIN_QUESTION" => ++mainAnswers == 1 ? "ORIGINAL_ANSWER" : "REGENERATED_ANSWER",
                "LATER_QUESTION" => "LATER_ANSWER",
                _ => "FOLLOWUP_ANSWER"
            };
            if (input.Question == "MAIN_QUESTION" && mainAnswers == 2) regeneration = input;
            if (input.Question == "FOLLOWUP_QUESTION") followup = input;
            return Task.FromResult(new ChatOutput(answer, []));
        };
        await Terminal(client, await Start(client, conversation, new("PRIMER_QUESTION", RequestId: "primer")));
        var original = await Terminal(client, await Start(client, conversation, new("MAIN_QUESTION", RequestId: "main")));
        await Terminal(client, await Start(client, conversation, new("LATER_QUESTION", RequestId: "later")));
        var regenerated = await Terminal(client, await Retry(client, conversation, original.User.Id, "regenerate-main"));
        Assert.Equal("regenerate", regenerated.Execution.Kind); Assert.Equal(original.User.Id, regenerated.User.Id);
        Assert.Equal("REGENERATED_ANSWER", regenerated.Assistant!.Content);
        Assert.Equal(["PRIMER_QUESTION", "PRIMER_ANSWER"], regeneration!.History.Select(m => m.Content));
        Assert.DoesNotContain(regeneration.History, m => m.Content is "MAIN_QUESTION" or "ORIGINAL_ANSWER" or "LATER_QUESTION" or "LATER_ANSWER");
        Assert.Equal(original.Assistant!.Id, (await Snapshot(client, original)).Assistant!.Id);
        var alternatives = (await Messages(client, conversation)).Where(m => m.ReplyToMessageId == original.User.Id).ToArray();
        Assert.Equal(2, alternatives.Length); Assert.Contains(alternatives, m => m.Content == "ORIGINAL_ANSWER"); Assert.Contains(alternatives, m => m.Content == "REGENERATED_ANSWER");
        await Terminal(client, await Start(client, conversation, new("FOLLOWUP_QUESTION", RequestId: "followup")));
        Assert.Contains(followup!.History, m => m.Content == "REGENERATED_ANSWER");
        Assert.DoesNotContain(followup.History, m => m.Content is "ORIGINAL_ANSWER" or "FOLLOWUP_QUESTION");
        Assert.Equal(1, followup.History.Count(m => m.Content == "MAIN_QUESTION"));
    }

    [Fact]
    public async Task Regeneration_lookups_preserve_the_original_boundary_even_with_130_later_turns()
    {
        using var factory = new AtlasFactory(); using var client = factory.CreateClient();
        var root = await factory.SetupAsync(client); var conversation = await Create(client, root);
        var time = DateTime.UtcNow.AddHours(-2);
        ChatMessage Message(string content, int seconds, string role = "user", string? reply = null) => new()
        { ConversationId = conversation.Id, NodeId = root, Content = content, Role = role, ReplyToMessageId = reply,
            ScopeNodeIds = [root], ResponseStatus = "completed", CreatedAt = time.AddSeconds(seconds) };
        ConversationDiscovery Discovery(ChatMessage message, string suffix) => new()
        {
            OriginConversationId = conversation.Id, OriginMessageId = message.Id,
            Sources = [new("source-" + suffix, "Reference " + suffix, "https://example.org/" + suffix, "Discovery " + suffix, time)]
        };
        var earlier = Message("ARCHIVE_EARLIER_QUESTION", 0);
        var earlierAnswer = Message("ARCHIVE_EARLIER_ANSWER", 1, "assistant", earlier.Id);
        var current = Message("ARCHIVE_CURRENT_QUESTION", 2);
        var originalAnswer = Message("ARCHIVE_OLD_ANSWER", 3, "assistant", current.Id);
        originalAnswer.Discovery = Discovery(originalAnswer, "old-answer");
        var later = new List<ChatMessage>();
        for (var i = 0; i < 65; i++)
        {
            var question = Message("ARCHIVE_FUTURE_QUESTION_" + i, 4 + i * 2);
            later.Add(question); later.Add(Message("ARCHIVE_FUTURE_ANSWER_" + i, 5 + i * 2, "assistant", question.Id));
        }
        var futureQuestion = later[^2]; var futureAnswer = later[^1];
        futureAnswer.Discovery = Discovery(futureAnswer, "future-answer");
        var documents = ContextPolicy.ValidateAttachments([new("current.txt", "CURRENT_QUESTION_DOCUMENT"), new("future.txt", "FUTURE_QUESTION_DOCUMENT")]);
        foreach (var document in documents) { document.WorkspaceId = conversation.WorkspaceId; document.ConversationId = conversation.Id; }
        documents[0].MessageId = current.Id; documents[1].MessageId = futureQuestion.Id;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            db.AddRange(earlier, earlierAnswer, current, originalAnswer); db.Messages.AddRange(later); db.AddRange(documents); await db.SaveChangesAsync();
        }
        ChatInput? supplied = null; var reads = new Dictionary<string, string>();
        factory.Engine.ChatHandler = async (input, ct) =>
        {
            supplied = input;
            Task<string> Read(string name, object arguments) => input.Knowledge!.ExecuteAsync(name, JsonSerializer.SerializeToElement(arguments), ct);
            reads["search"] = await Read("search_conversation", new { query = "archive", limit = 10 });
            reads["question"] = await Read("get_chat_message", new { messageId = current.Id, offset = 0, length = 1000 });
            reads["originalAnswer"] = await Read("get_chat_message", new { messageId = originalAnswer.Id, offset = 0, length = 1000 });
            reads["futureAnswer"] = await Read("get_chat_message", new { messageId = futureAnswer.Id, offset = 0, length = 1000 });
            reads["originalDiscovery"] = await Read("get_chat_discovery", new { messageId = originalAnswer.Id, section = "sources", offset = 0, limit = 1 });
            reads["futureDiscovery"] = await Read("get_chat_discovery", new { messageId = futureAnswer.Id, section = "sources", offset = 0, limit = 1 });
            reads["currentDocument"] = await Read("get_chat_attachment", new { attachmentId = documents[0].Id, offset = 0, length = 1000 });
            reads["futureDocument"] = await Read("get_chat_attachment", new { attachmentId = documents[1].Id, offset = 0, length = 1000 });
            return new("A regenerated answer from the original conversational boundary.", []);
        };
        var completed = await Terminal(client, await Retry(client, conversation, current.Id, "old-question-retry"));
        Assert.Equal("completed", completed.Execution.Status);
        Assert.Equal(["ARCHIVE_EARLIER_QUESTION", "ARCHIVE_EARLIER_ANSWER"], supplied!.History.Select(m => m.Content));
        Assert.Contains("ARCHIVE_EARLIER_ANSWER", reads["search"]); Assert.Contains("ARCHIVE_CURRENT_QUESTION", reads["search"]);
        Assert.DoesNotContain("ARCHIVE_FUTURE", reads["search"]); Assert.DoesNotContain("ARCHIVE_OLD_ANSWER", reads["search"]);
        Assert.Contains("ARCHIVE_CURRENT_QUESTION", reads["question"]); Assert.Contains("CURRENT_QUESTION_DOCUMENT", reads["currentDocument"]);
        foreach (var key in new[] { "originalAnswer", "futureAnswer", "originalDiscovery", "futureDiscovery", "futureDocument" })
        {
            using var result = JsonDocument.Parse(reads[key]); Assert.True(result.RootElement.TryGetProperty("error", out _), key + ": " + reads[key]);
            Assert.Contains("not found", reads[key], StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("ARCHIVE_OLD_ANSWER", reads[key]); Assert.DoesNotContain("ARCHIVE_FUTURE", reads[key]); Assert.DoesNotContain("FUTURE_QUESTION_DOCUMENT", reads[key]);
        }
        // The transcript remains complete; only the model-facing view has a historical boundary.
        Assert.Equal(135, (await Messages(client, conversation)).Length);
        Assert.Equal(Encoding.UTF8.GetBytes("FUTURE_QUESTION_DOCUMENT"), await client.GetByteArrayAsync($"/api/conversations/{conversation.Id}/attachments/{documents[1].Id}"));
    }

    [Fact]
    public async Task Independent_conversations_use_available_slots_and_queued_stop_does_not_charge_a_model_call()
    {
        using var factory = new AtlasFactory(); factory.Configuration["Research:Concurrency"] = "2";
        using var client = factory.CreateClient(); var root = await factory.SetupAsync(client);
        var first = await Create(client, root); var second = await Create(client, root); var queued = await Create(client, root);
        var bothStarted = Signal(); var release = Signal(); var calls = 0;
        var tokens = new ConcurrentDictionary<string, CancellationToken>();
        factory.Engine.ChatHandler = async (input, ct) =>
        {
            Assert.Empty(input.History); tokens[input.Question] = ct;
            if (Interlocked.Increment(ref calls) == 2) bothStarted.TrySetResult();
            await release.Task.WaitAsync(ct); return new("Answer to " + input.Question, []);
        };
        ConversationExecutionSnapshot? one = null, two = null, waiting = null;
        try
        {
            one = await Start(client, first, new("First independent question", RequestId: "first"));
            two = await Start(client, second, new("Second independent question", RequestId: "second"));
            await bothStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            waiting = await Start(client, queued, new("Queued question", RequestId: "queued"));
            Assert.Equal("queued", (await Snapshot(client, waiting)).Execution.Status); Assert.Equal(2, calls);
            using (var scope = factory.Services.CreateScope()) Assert.Equal(2, await scope.ServiceProvider.GetRequiredService<AtlasDb>().Calls.CountAsync());
            Assert.Equal("stopped", (await Stop(client, waiting)).Status);
            Assert.Equal("stopped", (await Stop(client, one)).Status); await Drain(factory, one.Execution.Id);
            Assert.False(tokens["Second independent question"].IsCancellationRequested);
            Assert.Equal("running", (await Snapshot(client, two)).Execution.Status);
            release.TrySetResult();
            Assert.Equal("completed", (await Terminal(client, two)).Execution.Status);
            Assert.Equal(2, calls); Assert.False(tokens.ContainsKey("Queued question"));
            Assert.Single(await Messages(client, first)); Assert.Single(await Messages(client, queued)); Assert.Equal(2, (await Messages(client, second)).Length);
        }
        finally
        {
            release.TrySetResult();
            foreach (var attempt in new[] { one, two, waiting }.OfType<ConversationExecutionSnapshot>()) await Drain(factory, attempt.Execution.Id);
        }
    }

    [Theory]
    [InlineData("session", 401, "providerSession")]
    [InlineData("gateway", 504, "providerHttp")]
    [InlineData("internalCancellation", 502, "providerConnection")]
    public async Task Provider_failures_are_not_reported_as_an_owner_duration_limit(string cause, int status, string stage)
    {
        using var factory = new AtlasFactory(); using var client = factory.CreateClient();
        var root = await factory.SetupAsync(client); var conversation = await Create(client, root);
        var calls = 0;
        factory.Engine.ChatHandler = (_, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromException<ChatOutput>(cause == "internalCancellation" ? new OperationCanceledException()
                : new ProviderException($"[{stage}] The provider could not finish this response.", status));
        };
        var terminal = await Terminal(client, await Start(client, conversation, new("Explain the alternatives.", RequestId: cause)));
        Assert.Equal("failed", terminal.Execution.Status); Assert.Equal(stage, terminal.Execution.FailureStage);
        Assert.Equal(status, terminal.Execution.FailureStatus); Assert.Equal(1, calls);
        Assert.DoesNotContain("time limit", terminal.Execution.Error!, StringComparison.OrdinalIgnoreCase);
        Assert.Single(await Messages(client, conversation));
    }

    [Fact]
    public async Task Default_configuration_keeps_a_silent_request_running_until_it_finishes()
    {
        using var factory = new AtlasFactory(); using var client = factory.CreateClient();
        var root = await factory.SetupAsync(client); var conversation = await Create(client, root);
        Assert.Null(factory.Services.GetRequiredService<ResearchLimits>().TimeoutSeconds);
        var started = Signal(); var release = Signal(); CancellationToken providerToken = default;
        factory.Engine.ChatHandler = async (_, ct) => { providerToken = ct; started.TrySetResult(); await release.Task.WaitAsync(ct); return new("The delayed response completed.", []); };
        ConversationExecutionSnapshot? accepted = null;
        try
        {
            accepted = await Start(client, conversation, new("A question that needs a long quiet calculation.", RequestId: "silent"));
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            // Silence does not invent progress or turn a live request into an error. The
            // null configured ceiling is asserted above without adding a three-minute CI sleep.
            await Task.Delay(150);
            Assert.False(providerToken.IsCancellationRequested); Assert.Equal("running", (await Snapshot(client, accepted)).Execution.Status);
            release.TrySetResult(); Assert.Equal("completed", (await Terminal(client, accepted)).Execution.Status);
        }
        finally { release.TrySetResult(); if (accepted is not null) await Drain(factory, accepted.Execution.Id); }
    }

    [Fact]
    public async Task An_explicit_owner_deadline_is_optional_and_has_its_own_terminal_reason()
    {
        using var factory = new AtlasFactory(); factory.Configuration["Research:TimeoutSeconds"] = "1";
        using var client = factory.CreateClient(); var root = await factory.SetupAsync(client); var conversation = await Create(client, root);
        var release = Signal(); var calls = 0;
        factory.Engine.ChatHandler = async (_, ct) => { Interlocked.Increment(ref calls); await release.Task.WaitAsync(ct); return new("Should not finish", []); };
        ConversationExecutionSnapshot? accepted = null;
        try
        {
            accepted = await Start(client, conversation, new("Respect the chosen owner ceiling.", RequestId: "explicit-ceiling"));
            var terminal = await Terminal(client, accepted);
            Assert.Equal("expired", terminal.Execution.Status); Assert.Equal("ownerTimeLimit", terminal.Execution.FailureStage);
            Assert.Equal(504, terminal.Execution.FailureStatus); Assert.Equal(1, calls);
            Assert.Contains("optional time limit", terminal.Execution.Error); Assert.Null(terminal.Assistant);
        }
        finally { release.TrySetResult(); if (accepted is not null) await Drain(factory, accepted.Execution.Id); }
        var longLimit = new ResearchLimits(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Research:TimeoutSeconds"] = "3600" }).Build());
        Assert.Equal(3600, longLimit.TimeoutSeconds); // The former 900-second clamp is gone.
    }

    [Fact]
    public async Task Sse_reconnect_returns_current_snapshot_without_replaying_or_cancelling_execution()
    {
        using var factory = new AtlasFactory(); using var client = factory.CreateClient();
        var root = await factory.SetupAsync(client); var conversation = await Create(client, root);
        var started = Signal(); var release = Signal(); var calls = 0; CancellationToken providerToken = default;
        factory.Engine.ChatHandler = async (input, ct) =>
        {
            providerToken = ct; Interlocked.Increment(ref calls);
            await input.Progress!(new("content", 1, "A readable draft before completion.", "sse-response"), ct);
            await input.Progress(new("provider", 1, ResponseId: "sse-response"), ct);
            started.TrySetResult(); await release.Task.WaitAsync(ct); return new("The final answer.", []);
        };
        ConversationExecutionSnapshot? accepted = null;
        try
        {
            accepted = await Start(client, conversation, new("Keep this answer running across tabs.", RequestId: "sse"));
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var first = await FirstEvent(client, accepted);
            Assert.Equal(accepted.Execution.Id, first.Execution.Id); Assert.Equal("A readable draft before completion.", first.Execution.PartialContent);
            Assert.Equal("running", first.Execution.Status); Assert.False(providerToken.IsCancellationRequested);
            var resumed = await FirstEvent(client, accepted, first.Execution.Version);
            Assert.Equal(first.Execution.Id, resumed.Execution.Id); Assert.True(resumed.Execution.Version >= first.Execution.Version);
            Assert.Equal("sse-response", resumed.Execution.ProviderResponseId); Assert.Equal(1, calls);
            Assert.False(providerToken.IsCancellationRequested);
            release.TrySetResult(); var finished = await Terminal(client, accepted);
            var completedReplay = await FirstEvent(client, accepted, first.Execution.Version);
            Assert.Equal("completed", completedReplay.Execution.Status); Assert.Equal(finished.Assistant!.Id, completedReplay.Assistant!.Id); Assert.Equal(1, calls);
        }
        finally { release.TrySetResult(); if (accepted is not null) await Drain(factory, accepted.Execution.Id); }
    }

    [Fact]
    public async Task Restart_recovers_queued_and_running_attempts_as_interrupted_without_replay_or_lost_draft_usage()
    {
        using var factory = new AtlasFactory(); using var client = factory.CreateClient();
        var root = await factory.SetupAsync(client); var running = await Create(client, root); var queued = await Create(client, root);
        var hosted = factory.Services.GetServices<IHostedService>().OfType<ConversationExecutionWorker>().Single();
        await hosted.StopAsync(CancellationToken.None);
        var calls = 0; factory.Engine.ChatHandler = (_, _) => { Interlocked.Increment(ref calls); return Task.FromResult(new ChatOutput("Unexpected replay", [])); };
        string runningId, queuedId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            var runningUser = new ChatMessage { ConversationId = running.Id, NodeId = root, Content = "Running at crash", ScopeNodeIds = [root], ResponseStatus = "pending" };
            var queuedUser = new ChatMessage { ConversationId = queued.Id, NodeId = root, Content = "Queued at crash", ScopeNodeIds = [root], ResponseStatus = "pending" };
            var active = new ConversationExecution { WorkspaceId = running.WorkspaceId, ConversationId = running.Id, UserMessageId = runningUser.Id,
                ScopeNodeIds = [root], Status = "running", StartedAt = DateTime.UtcNow.AddMinutes(-5), PartialContent = "Draft saved before restart.",
                ProviderResponseId = "crashed-response", Usage = new(45, 9, 1), Invocations = [new(1, "first-response", "completed", new(20, 5, 1)), new(2, "crashed-response", "running", new(25, 4, 0))] };
            var pending = new ConversationExecution { WorkspaceId = queued.WorkspaceId, ConversationId = queued.Id, UserMessageId = queuedUser.Id, ScopeNodeIds = [root] };
            db.AddRange(runningUser, queuedUser, active, pending); await db.SaveChangesAsync();
            runningId = active.Id; queuedId = pending.Id;
            await ConversationExecutionWorker.RecoverAsync(db);
        }
        var interrupted = (await client.GetFromJsonAsync<ConversationExecutionSnapshot>($"{Executions(running)}/{runningId}"))!;
        Assert.Equal("interrupted", interrupted.Execution.Status); Assert.Equal("applicationRestart", interrupted.Execution.FailureStage);
        Assert.Equal("Draft saved before restart.", interrupted.Execution.PartialContent); Assert.Equal("crashed-response", interrupted.Execution.ProviderResponseId);
        Assert.Equal(new ResearchUsage(45, 9, 1), interrupted.Execution.Usage); Assert.Equal(["completed", "interrupted"], interrupted.Execution.Invocations.Select(i => i.Outcome));
        Assert.Equal("failed", interrupted.User.ResponseStatus);
        var formerlyQueued = (await client.GetFromJsonAsync<ConversationExecutionSnapshot>($"{Executions(queued)}/{queuedId}"))!;
        Assert.Equal("interrupted", formerlyQueued.Execution.Status); Assert.Null(formerlyQueued.Execution.Usage);
        using var restarted = ActivatorUtilities.CreateInstance<ConversationExecutionWorker>(factory.Services);
        await restarted.StartAsync(CancellationToken.None);
        try
        {
            await Task.Delay(250);
            Assert.Equal(0, calls);
            using var scope = factory.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            Assert.Empty(await db.Calls.ToListAsync()); Assert.Equal(2, await db.Messages.CountAsync());
            Assert.All(await db.Set<ConversationExecution>().ToListAsync(), attempt => Assert.Equal("interrupted", attempt.Status));
        }
        finally { await restarted.StopAsync(CancellationToken.None); }
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static string Executions(Conversation conversation) => $"/api/conversations/{conversation.Id}/executions";
    private static async Task<Conversation> Create(HttpClient client, string root, string mode = "ask") =>
        await Good<Conversation>(await client.PostAsJsonAsync("/api/conversations", new CreateConversationRequest(Mode: mode, ScopeNodeIds: [root])));
    private static async Task<T> Good<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }
    private static async Task<ConversationExecutionSnapshot> Start(HttpClient client, Conversation conversation, MessageRequest request)
    {
        var response = await client.PostAsJsonAsync(Executions(conversation), request);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return await Good<ConversationExecutionSnapshot>(response);
    }
    private static async Task<ConversationExecutionSnapshot> Retry(HttpClient client, Conversation conversation, string userMessageId, string requestId)
    {
        var response = await client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/messages/{userMessageId}/retry", new RetryConversationRequest(requestId));
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode); return await Good<ConversationExecutionSnapshot>(response);
    }
    private static async Task<ConversationExecution> Stop(HttpClient client, ConversationExecutionSnapshot accepted) =>
        await Good<ConversationExecution>(await client.PostAsJsonAsync($"/api/conversations/{accepted.Execution.ConversationId}/executions/{accepted.Execution.Id}/stop", new { }));
    private static async Task<ConversationExecutionSnapshot> Snapshot(HttpClient client, ConversationExecutionSnapshot accepted) =>
        (await client.GetFromJsonAsync<ConversationExecutionSnapshot>($"/api/conversations/{accepted.Execution.ConversationId}/executions/{accepted.Execution.Id}"))!;
    private static async Task<ChatMessage[]> Messages(HttpClient client, Conversation conversation) =>
        (await client.GetFromJsonAsync<ChatMessage[]>($"/api/conversations/{conversation.Id}/messages"))!;
    private static async Task<ConversationExecutionSnapshot> Terminal(HttpClient client, ConversationExecutionSnapshot accepted)
    {
        ConversationExecutionSnapshot latest = accepted;
        await Until(async () => { latest = await Snapshot(client, accepted); return !latest.Execution.IsActive; });
        return latest;
    }
    private static Task Drain(AtlasFactory factory, string executionId) => Until(() => Task.FromResult(
        !factory.Services.GetRequiredService<WorkRuntime>().ActiveChats.ContainsKey(ConversationExecutionApplication.ExecutionKey(executionId))));
    private static async Task Until(Func<Task<bool>> condition)
    {
        var expires = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < expires) { if (await condition()) return; await Task.Delay(20); }
        Assert.Fail("The expected conversation execution state did not arrive within 10 seconds.");
    }
    private static async Task<ConversationExecutionSnapshot> FirstEvent(HttpClient client, ConversationExecutionSnapshot accepted, long? lastEventId = null)
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/conversations/{accepted.Execution.ConversationId}/executions/{accepted.Execution.Id}/events");
        if (lastEventId.HasValue) request.Headers.TryAddWithoutValidation("Last-Event-ID", lastEventId.Value.ToString());
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation.Token);
        response.EnsureSuccessStatusCode(); Assert.Equal("text/event-stream", response.Content.Headers.ContentType!.MediaType);
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellation.Token); using var reader = new StreamReader(stream);
            while (await reader.ReadLineAsync(cancellation.Token) is { } line)
                if (line.StartsWith("data: ", StringComparison.Ordinal)) return JsonSerializer.Deserialize<ConversationExecutionSnapshot>(line[6..], Json)!;
            throw new Xunit.Sdk.XunitException("The event stream closed without its current snapshot.");
        }
        finally { cancellation.Cancel(); }
    }
}
