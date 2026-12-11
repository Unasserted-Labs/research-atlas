using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Atlas.Api.Campaigns;
using Atlas.Api.Context;
using Atlas.Api.Data;
using Atlas.Api.Providers;
using Atlas.Api.Research;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;

namespace Atlas.Api.Tests;

public sealed class ProviderTests
{
    private static JsonElement Schema => JsonDocument.Parse("""{"type":"object","properties":{},"additionalProperties":false}""").RootElement.Clone();

    [Fact]
    public async Task Responses_stream_requires_completion_and_sends_only_supported_plan_fields()
    {
        string? requestBody = null;
        var handler = new StubHandler(async request =>
        {
            requestBody = await request.Content!.ReadAsStringAsync();
            return Sse(
                new { type = "response.output_text.delta", delta = "{\"ok\":true}" },
                new { type = "response.output_item.done", item = new { type = "web_search_call", action = new { sources = new[] { new { type = "url", url = "https://example.org/paper", title = "A primary paper" } } } } },
                new { type = "response.completed", response = new { id = "response-test", output = Array.Empty<object>() } });
        });
        using var client = new ResponsesChatClient(new HttpClient(handler), _ => Task.FromResult("fake-access-token"), "test-model", Schema, true);
        var result = await client.GetResponseAsync([new(ChatRole.System, "Be precise"), new(ChatRole.User, "Research this")]);
        Assert.Equal("{\"ok\":true}", result.Text);
        Assert.Single(client.ObservedSources);
        using var body = JsonDocument.Parse(requestBody!);
        Assert.False(body.RootElement.GetProperty("store").GetBoolean());
        Assert.True(body.RootElement.GetProperty("stream").GetBoolean());
        Assert.Equal("Be precise", body.RootElement.GetProperty("instructions").GetString());
        Assert.Single(body.RootElement.GetProperty("input").EnumerateArray());
        Assert.Equal("web_search", body.RootElement.GetProperty("tools")[0].GetProperty("type").GetString());
        Assert.False(body.RootElement.TryGetProperty("max_output_tokens", out _));
        Assert.False(body.RootElement.TryGetProperty("previous_response_id", out _));
        Assert.DoesNotContain("fake-access-token", requestBody);
        Assert.Null(client.Usage.InputTokens); Assert.Null(client.Usage.OutputTokens); Assert.Null(client.Usage.SearchCalls);
    }

    [Fact]
    public async Task Terminal_usage_and_distinct_actual_search_calls_are_reported_without_estimating()
    {
        var search = new { type = "web_search_call", id = "search-1", action = new { type = "search", sources = Array.Empty<object>() } };
        var handler = new StubHandler(_ => Task.FromResult(Sse(
            new { type = "response.output_text.delta", delta = "{\"ok\":true}" },
            new { type = "response.output_item.done", item = search },
            new { type = "response.completed", response = new { id = "response-usage", output = new[] { search }, usage = new { input_tokens = 123L, output_tokens = 45L } } })));
        using var client = new ResponsesChatClient(new HttpClient(handler), _ => Task.FromResult("fake"), "test", Schema, true);
        await client.GetResponseAsync([new(ChatRole.User, "question")]);
        Assert.Equal(123, client.Usage.InputTokens); Assert.Equal(45, client.Usage.OutputTokens); Assert.Equal(1, client.Usage.SearchCalls);
    }

    [Theory]
    [InlineData("response.failed")]
    [InlineData("response.incomplete")]
    [InlineData("error")]
    public async Task Error_after_partial_text_does_not_return_a_successful_answer(string failure)
    {
        var handler = new StubHandler(_ => Task.FromResult(Sse(new { type = "response.output_text.delta", delta = "partial" },
            new { type = failure, response = new { error = new { code = "subscription_sharing_usage_limit_exceeded" } } })));
        using var client = new ResponsesChatClient(new HttpClient(handler), _ => Task.FromResult("fake"), "test", Schema, true);
        var error = await Assert.ThrowsAsync<ProviderException>(() => client.GetResponseAsync([new(ChatRole.User, "question")]));
        Assert.Equal(429, error.StatusCode);
        Assert.Contains("allowance", error.Message);
    }

    [Fact]
    public async Task Stream_without_terminal_event_is_rejected()
    {
        var handler = new StubHandler(_ => Task.FromResult(Sse(new { type = "response.output_text.delta", delta = "looks complete" })));
        using var client = new ResponsesChatClient(new HttpClient(handler), _ => Task.FromResult("fake"), "test", Schema, false);
        var error = await Assert.ThrowsAsync<ProviderException>(() => client.GetResponseAsync([new(ChatRole.User, "question")]));
        Assert.Contains("before completion", error.Message);
    }

    [Fact]
    public void Model_invented_source_is_removed_and_finding_source_indexes_are_remapped()
    {
        var output = new ResearchOutput("summary",
            [new("Invented", "https://invented.example/a", "fabricated"), new("Source", "https://example.org/paper#intro", "paraphrase")],
            [new("Backed finding", [1], "high"), new("Unbacked finding", [0], "high")], []);
        var actual = new Dictionary<string, ObservedWebSource> { ["https://example.org/paper"] = new("https://example.org/paper", "Actual paper title") };
        var validated = ResearchEngine.ValidateEvidence(output, actual);
        Assert.Single(validated.Sources);
        Assert.Equal("Actual paper title", validated.Sources[0].Title);
        Assert.Equal([0], validated.Findings[0].SourceIndexes);
        Assert.Empty(validated.Findings[1].SourceIndexes);
        Assert.Equal("low", validated.Findings[1].Confidence);
        Assert.StartsWith("Unverified inference:", validated.Findings[1].Text);
    }

    [Fact]
    public void Research_without_real_search_sources_cannot_be_committed()
    {
        var output = new ResearchOutput("plausible", [new("Fake", "https://example.org/fake", "made up")], [new("Fact", [0], "high")], []);
        Assert.Throws<ProviderException>(() => ResearchEngine.ValidateEvidence(output, new Dictionary<string, ObservedWebSource>()));
    }

    [Fact]
    public async Task OAuth_checks_browser_state_before_any_token_request()
    {
        using var fixture = new AuthFixture();
        var start = fixture.Auth.BeginSignIn(false);
        var query = QueryHelpers.ParseQuery(new Uri(start.AuthorizationUrl).Query);
        Assert.Equal("dynamic_agent_client", query["client_id"]);
        Assert.Equal("S256", query["code_challenge_method"]);
        Assert.Equal("http://127.0.0.1:5188/auth/callback", query["redirect_uri"]);
        Assert.Contains("chatgpt.tokens.use.direct", query["scope"].ToString());
        Assert.StartsWith("urn:uuid:", query["ext_agent_host_id"].ToString());
        await Assert.ThrowsAsync<ProviderException>(() => fixture.Auth.CompleteSignInAsync(start.State, "different-browser", "code", "oaiapp_test", null, default));
        Assert.Equal(0, fixture.Server.TokenCalls);
    }

    [Fact]
    public async Task Expired_authorization_state_is_rejected_without_token_exchange()
    {
        using var fixture = new AuthFixture();
        var start = fixture.Auth.BeginSignIn(false);
        fixture.Clock.Now = fixture.Clock.Now.AddMinutes(11);
        await Assert.ThrowsAsync<ProviderException>(() => fixture.Auth.CompleteSignInAsync(start.State, start.State, "code", "oaiapp_test", null, default));
        Assert.Equal(0, fixture.Server.TokenCalls);
    }

    [Fact]
    public async Task OAuth_validates_nonce_before_persisting_any_tokens()
    {
        using var fixture = new AuthFixture();
        var start = fixture.Auth.BeginSignIn(false);
        fixture.Server.Nonce = "a-different-nonce";
        await Assert.ThrowsAsync<ProviderException>(() => fixture.Auth.CompleteSignInAsync(start.State, start.State, "code", "oaiapp_test", null, default));
        Assert.False(fixture.Auth.Status.Connected);
        Assert.DoesNotContain("fake-access-secret", File.ReadAllText(Path.Combine(fixture.Directory, "chatgpt-credentials.protected")));
    }

    [Fact]
    public async Task OAuth_validated_session_is_encrypted_reusable_and_cannot_replay_callback()
    {
        using var fixture = new AuthFixture();
        var start = fixture.Auth.BeginSignIn(false);
        fixture.Server.Nonce = QueryHelpers.ParseQuery(new Uri(start.AuthorizationUrl).Query)["nonce"].ToString();
        await fixture.Auth.CompleteSignInAsync(start.State, start.State, "code", "oaiapp_test", null, default);
        Assert.True(fixture.Auth.Status.PlanEnabled);
        Assert.Equal("researcher@example.test", fixture.Auth.Status.Email);
        var stored = File.ReadAllText(Path.Combine(fixture.Directory, "chatgpt-credentials.protected"));
        Assert.DoesNotContain("fake-access-secret", stored);
        Assert.DoesNotContain("fake-refresh-secret", stored);
        Assert.DoesNotContain("researcher@example.test", stored);
        var recreated = fixture.RecreateAuth();
        Assert.Equal("fake-access-secret", await recreated.GetAccessTokenAsync(default));
        var next = recreated.BeginSignIn(false);
        Assert.Equal("oaiapp_test", QueryHelpers.ParseQuery(new Uri(next.AuthorizationUrl).Query)["client_id"]);
        await Assert.ThrowsAsync<ProviderException>(() => fixture.Auth.CompleteSignInAsync(start.State, start.State, "code", "oaiapp_test", null, default));
    }

    [Fact]
    public async Task Refreshes_are_serialized_and_revocation_clears_local_credentials()
    {
        using var fixture = new AuthFixture();
        fixture.Server.InitialExpiry = 1;
        var start = fixture.Auth.BeginSignIn(false);
        fixture.Server.Nonce = QueryHelpers.ParseQuery(new Uri(start.AuthorizationUrl).Query)["nonce"].ToString();
        await fixture.Auth.CompleteSignInAsync(start.State, start.State, "code", "oaiapp_test", null, default);
        var tokens = await Task.WhenAll(fixture.Auth.GetAccessTokenAsync(default), fixture.Auth.GetAccessTokenAsync(default));
        Assert.All(tokens, token => Assert.Equal("fake-renewed-access", token));
        Assert.Equal(1, fixture.Server.RefreshCalls);
        await fixture.Auth.SignOutAsync(default);
        Assert.False(fixture.Auth.Status.Connected);
        Assert.Equal(1, fixture.Server.RevocationCalls);
        Assert.False(fixture.RecreateAuth().Status.Connected);
    }

    [Fact]
    public void Quota_pause_persists_until_an_explicit_settings_save()
    {
        var path = Path.Combine(Path.GetTempPath(), "atlas-provider-test-" + Guid.NewGuid());
        try
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Research:DataPath"] = path }).Build();
            var settings = new ProviderSettings(config);
            var selected = settings.Update("chatgpt", "visible-model");
            settings.Pause(selected, "Allowance reached");
            var recreated = new ProviderSettings(config);
            Assert.Equal("Allowance reached", recreated.Current.PauseReason);
            Assert.Null(recreated.Update("chatgpt", "visible-model").PauseReason);
        }
        finally { if (System.IO.Directory.Exists(path)) System.IO.Directory.Delete(path, true); }
    }

    [Theory]
    [InlineData("itemDone")]
    [InlineData("textDone")]
    [InlineData("webOnly")]
    [InlineData("missingWebMetadata")]
    [InlineData("badJson")]
    [InlineData("unobservedSource")]
    [InlineData("uncitedFinding")]
    public async Task Approved_campaign_investigation_uses_real_transport_and_preserves_evidence_or_failure_stage(string scenario)
    {
        using var host = new CampaignHost(); using var owner = host.CreateClient(); var setup = await host.Setup(owner);
        using var fixture = new AuthFixture();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["Research:DataPath"] = fixture.Directory, ["OpenAI:ApiKey"] = "test-api-key" }).Build();
        var settings = new ProviderSettings(config); settings.Update("openai", "test-model");
        var dispatches = 0;
        var handler = new StubHandler(async request =>
        {
            Interlocked.Increment(ref dispatches);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            Assert.Equal("auto", body.RootElement.GetProperty("tool_choice").GetString());
            Assert.Contains(body.RootElement.GetProperty("tools").EnumerateArray(), t => t.GetProperty("type").GetString() == "web_search");
            var web = new { type = "web_search_call", id = "search-1", action = new { type = "search", sources = new[] { new { url = "https://example.org/primary", title = "Primary source fixture" } } } };
            var result = new ResearchOutput("A sourced result.",
                [new("Reference", scenario == "unobservedSource" ? "https://example.org/not-returned" : "https://example.org/primary", "Paraphrase.")],
                [new("Record identities survive renaming.", scenario == "uncitedFinding" ? [] : [0], "medium")], []);
            var answer = scenario == "badJson" ? "not-json" : JsonSerializer.Serialize(result);
            var events = new List<object> { new { type = "response.web_search_call.completed", item_id = "search-1" } };
            if (scenario != "missingWebMetadata")
                events.Add(new { type = "response.output_item.done", item = web });
            if (scenario == "itemDone")
                events.Add(new { type = "response.output_item.done", item = new { type = "message", id = "message-1",
                    content = new[] { new { type = "output_text", text = answer } } } });
            else if (scenario is not ("webOnly" or "missingWebMetadata"))
                events.Add(new { type = "response.output_text.done", output_index = 1, content_index = 0, text = answer });
            events.Add(new { type = "response.completed", response = new { id = "research-response", output = Array.Empty<object>(),
                usage = new { input_tokens = 100L, output_tokens = 20L } } });
            return Sse(events.ToArray());
        });
        var engine = new ResearchEngine(settings, fixture.Auth, config, new FixedClientFactory(new HttpClient(handler)));
        host.Engine.ResearchHandler = engine.ResearchAsync;
        host.Lead.Handler = (input, _) => Task.FromResult(input.Tasks.Any(t => t.Status == "completed")
            ? new CampaignReview("concluded", "Review the completed investigation.", "Use durable record identifiers.", "",
                input.Context.AllowedSourceIds, [], [], [], new ResearchUsage(30, 10, 0))
                { IncludedTaskIds = input.Tasks.Where(t => t.Status == "completed").Select(t => t.Id).ToArray(), TaskLineageRecorded = true }
            : new CampaignReview("continue", "Approve the focused source investigation.", "", "", [], [],
                [new(input.Campaign.ScopeNodeId, false, "Evidence identity", "Check identity preservation.", "Which rule preserves identity?", "A source-backed decision.", "Only source identity.", ["Which rule preserves identity?"])], [],
                new ResearchUsage(30, 10, 0)));
        using var worker = host.Worker(); await worker.StartAsync(default);
        try
        {
            var start = await owner.PostAsJsonAsync("/api/campaigns", new CreateCampaignRequest(setup.Conversation, setup.Root, "Research primary-source evidence about record identity."));
            Assert.True(start.IsSuccessStatusCode, await start.Content.ReadAsStringAsync());
            var id = (await start.Content.ReadFromJsonAsync<CampaignDetail>())!.Campaign.Id;
            async Task<CampaignDetail> WaitFor(params string[] states)
            {
                for (var attempt = 0; attempt < 400; attempt++)
                {
                    var detail = (await owner.GetFromJsonAsync<CampaignDetail>($"/api/campaigns/{id}"))!;
                    if (states.Contains(detail.Campaign.Status)) return detail;
                    if (detail.Campaign.Status == "failed") throw new Exception(detail.Campaign.Error);
                    await Task.Delay(25);
                }
                throw new TimeoutException("Expected campaign state: " + string.Join(", ", states));
            }
            var awaiting = await WaitFor("awaitingApproval");
            var approval = await owner.PostAsJsonAsync($"/api/campaigns/{id}/scopes/{Assert.Single(awaiting.Scopes).Id}/decision", new CampaignScopeDecision("approve", 1));
            Assert.True(approval.IsSuccessStatusCode, await approval.Content.ReadAsStringAsync());
            var success = scenario is "itemDone" or "textDone";
            var final = await WaitFor(success ? "concluded" : "failed");
            Assert.Equal(1, dispatches);
            Assert.Equal(1, final.Campaign.ResearchCallsUsed);
            var task = Assert.Single(final.Tasks);
            using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            var invocation = await db.Set<CampaignInvocation>().SingleAsync(i => i.TaskId == task.Id);
            Assert.Equal("research-response", invocation.ProviderResponseId);
            Assert.Equal(100L, invocation.InputTokens); Assert.Equal(20L, invocation.OutputTokens);
            Assert.Equal(scenario == "missingWebMetadata" ? (int?)null : 1, invocation.ObservedSearchCalls);
            if (success)
            {
                Assert.Equal("completed", task.Status); Assert.Equal("completed", invocation.Outcome);
                Assert.Single(await db.Sources.ToListAsync());
                var finding = Assert.Single(await db.Findings.ToListAsync());
                Assert.NotEmpty(finding.SourceIds);
                var review = final.Reviews.Single(r => r.FreshResearchPerformed == true);
                Assert.Contains(task.Id, review.NewInvestigationTaskIds);
                Assert.NotEmpty(final.Campaign.CitedSourceIds);
            }
            else
            {
                Assert.Equal("failed", task.Status);
                var stage = scenario switch { "badJson" => "[structuredParsing]", "unobservedSource" or "uncitedFinding" => "[evidenceValidation]", _ => "[answerAssembly]" };
                Assert.Contains(stage, task.Error!); Assert.Contains(stage, final.Campaign.Error!);
                Assert.Equal(scenario is "webOnly" or "missingWebMetadata" ? "failed" : "completed", invocation.Outcome);
                Assert.Equal(100L, task.InputTokens); Assert.Equal(20L, task.OutputTokens);
                Assert.Empty(await db.Sources.ToListAsync()); Assert.Empty(await db.Findings.ToListAsync());
                Assert.DoesNotContain(final.Reviews, r => r.FreshResearchPerformed == true);
            }
        }
        finally { await worker.StopAsync(default); }
    }

    [Fact]
    public async Task Real_Agent_Framework_path_uses_the_Responses_client_and_verified_evidence()
    {
        using var fixture = new AuthFixture();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["Research:DataPath"] = fixture.Directory, ["OpenAI:ApiKey"] = "test-api-key" }).Build();
        var settings = new ProviderSettings(config);
        settings.Update("openai", "test-model");
        var calls = 0;
        var handler = new StubHandler(async request =>
        {
            calls++;
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            Assert.Contains("Research Atlas researcher", body.RootElement.GetProperty("instructions").GetString());
            Assert.Equal("auto", body.RootElement.GetProperty("tool_choice").GetString());
            Assert.Contains("Scoped context", body.RootElement.GetProperty("input")[0].GetProperty("content").GetString());
            var result = new ResearchOutput("A sourced summary", [new("A paper", "https://example.org/paper", "A paraphrase")],
                [new("A supported observation", [0], "medium")], [new("A follow-up", "What remains unknown?", "A specific gap")]);
            return Sse(new { type = "response.output_text.delta", delta = JsonSerializer.Serialize(result) },
                new { type = "response.output_item.done", item = new { type = "web_search_call", action = new { sources = new[] { new { url = "https://example.org/paper", title = "A paper" } } } } },
                new { type = "response.completed", response = new { output = Array.Empty<object>() } });
        });
        var engine = new ResearchEngine(settings, fixture.Auth, config, new FixedClientFactory(new HttpClient(handler)));
        var output = await engine.ResearchAsync(new("Topic", "Question", "Instructions", "Scoped context"), default);
        Assert.Equal(1, calls);
        Assert.Equal("A sourced summary", output.Summary);
        Assert.Single(output.Sources);
        Assert.Single(output.Proposals);
    }

    [Fact]
    public async Task Agent_quota_error_pauses_further_requests_without_switching_billing_provider()
    {
        using var fixture = new AuthFixture();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["Research:DataPath"] = fixture.Directory, ["OpenAI:ApiKey"] = "test-api-key" }).Build();
        var settings = new ProviderSettings(config);
        settings.Update("openai", "test-model");
        var calls = 0;
        var handler = new StubHandler(_ =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            { Content = JsonContent.Create(new { error = new { code = "insufficient_quota" } }) });
        });
        var engine = new ResearchEngine(settings, fixture.Auth, config, new FixedClientFactory(new HttpClient(handler)));
        var error = await Assert.ThrowsAsync<AtlasProblem>(() => engine.ResearchAsync(new("Topic", "Question", "", ""), default));
        Assert.Equal(429, error.Status);
        Assert.False(engine.Info.Configured);
        Assert.Equal("openai", engine.Info.Mode);
        await Assert.ThrowsAsync<AtlasProblem>(() => engine.ResearchAsync(new("Topic", "Question", "", ""), default));
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData("research evidence retrieval", 1)]
    [InlineData("Please investigate: scoped retrieval", 1)]
    [InlineData("What do we know about evidence retrieval?", 0)]
    public async Task Demo_chat_only_proposes_for_explicit_research_requests(string question, int expected)
    {
        using var fixture = new AuthFixture();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["Research:DataPath"] = fixture.Directory }).Build();
        var engine = new ResearchEngine(new ProviderSettings(config), fixture.Auth, config,
            new FixedClientFactory(new HttpClient(new StubHandler(_ => throw new InvalidOperationException("Demo must not make a network call")))));
        var output = await engine.ChatAsync(new(question, "", "", []), default);
        Assert.Equal(expected, output.Proposals?.Count ?? 0);
        Assert.Contains("demo", output.Content);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Demo_campaign_retains_reported_experiments_without_repeating_or_verifying_them(bool sameMilestone)
    {
        using var fixture = new AuthFixture();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["Research:DataPath"] = fixture.Directory }).Build();
        var engine = new ResearchEngine(new ProviderSettings(config), fixture.Auth, config,
            new FixedClientFactory(new HttpClient(new StubHandler(_ => throw new InvalidOperationException("Demo must not make a network call")))));
        var milestone = new CampaignMilestone { Title = "Preserve moved references", Question = "Do citation identifiers survive a document move?", SuccessCriteria = "Every citation remains resolvable." };
        var experiment = new CampaignExperimentSpecification { MilestoneId = sameMilestone ? milestone.Id : Guid.NewGuid().ToString(), Status = "reported" };
        var receiptId = Guid.NewGuid().ToString();
        var input = new CampaignReviewInput(new() { ScopeNodeId = "root", Objective = "Retain source provenance throughout an evolving archive." }, "",
            new(["root"], [], 0, 0, false, "", []), [], [new() { Status = "completed", Question = "Which identity rules preserve references?" }])
        {
            Lifecycle = new([milestone], [], [experiment], [new() { ExperimentId = experiment.Id, ReceiptId = receiptId, ClaimedOutcome = "passed", ObservedOutcome = "One reference was lost." }], [], milestone.Id, null),
            AcceptedEvidence = new([new(receiptId, "request", "finding", "Archive move report", "An unverified agent report claims pass but records a lost reference.", true, DateTime.UtcNow)], [])
        };
        var output = await engine.ReviewCampaignAsync(input, default);
        Assert.Empty(output.Conclusion);
        Assert.Equal("Retain source provenance throughout an evolving archive.", input.Campaign.Objective);
        if (sameMilestone)
        {
            Assert.Equal("noProgress", output.Status); Assert.Equal("blocked", output.NextDecision?.Action);
            Assert.Empty(output.Experiments); Assert.Empty(output.Scopes); Assert.Empty(output.Tasks);
            var assessment = Assert.Single(output.EvidenceAssessments);
            Assert.Equal(receiptId, assessment.ReceiptId); Assert.Equal("evaluated", assessment.Disposition);
            Assert.Contains("unverified", assessment.Assessment); Assert.Equal("blocked", output.MilestoneAssessment?.Status);
            Assert.Equal(milestone.Id, output.MilestoneAssessment?.MilestoneId);
        }
        else
        {
            Assert.Equal("needsExperiment", output.Status); Assert.Equal("experiment", output.NextDecision?.Action);
            Assert.Equal(milestone.Question, Assert.Single(output.Experiments).Question);
            Assert.Null(output.MilestoneAssessment);
        }
    }

    [Theory]
    [InlineData('x', 47000, true)]
    [InlineData('\\', 30000, false)]
    public async Task Accepted_report_packet_and_work_ledger_fit_the_actual_nested_responses_envelope(char fill, int length, bool complete)
    {
        using var host = new CampaignHost(); using var owner = host.CreateClient(); var setup = await host.Setup(owner);
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        var campaign = new ResearchCampaign { WorkspaceId = setup.Workspace, ScopeNodeId = setup.Root, ConversationId = setup.Conversation,
            Objective = "Assess the archive durability measurements.", Provider = "openai", Model = "test-model", Phase = "synthesizing" };
        var finding = new Finding { NodeId = setup.Root, Kind = "experiment", Text = new string(fill, length) };
        var receipt = new CampaignEvidenceReceipt { CampaignId = campaign.Id, NodeId = setup.Root, FindingId = finding.Id, RequestId = "escaped-report",
            Title = "Recorded durability result", Status = "accepted", AcceptedAt = DateTime.UtcNow };
        db.AddRange(campaign, finding, receipt); await db.SaveChangesAsync();
        var packet = await CampaignEvidenceLedger.PrepareAsync(db, campaign, 64000, default, inputTokenBudget: 22000);
        Assert.Equal(complete, Assert.Single(packet.Evidence).Complete);
        using var fixture = new AuthFixture();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["Research:DataPath"] = fixture.Directory, ["OpenAI:ApiKey"] = "test-api-key" }).Build();
        var settings = new ProviderSettings(config); settings.Update("openai", "test-model");
        var dispatches = 0;
        var handler = new StubHandler(async request =>
        {
            dispatches++; var serialized = await request.Content!.ReadAsStringAsync();
            Assert.True(ContextPolicy.EstimateTokens(serialized) <= 32768);
            using var envelope = JsonDocument.Parse(serialized);
            using var prompt = JsonDocument.Parse(envelope.RootElement.GetProperty("input")[0].GetProperty("content").GetString()!);
            var supplied = prompt.RootElement.GetProperty("AcceptedExperimentReports")[0];
            Assert.Equal(packet.Evidence[0].Text, supplied.GetProperty("Text").GetString());
            Assert.Equal(complete, supplied.GetProperty("Complete").GetBoolean());
            var result = new CampaignReview("noProgress", "The packet coverage is explicit.", "", "", [], [], [], [])
            { NextDecision = new("blocked", "Keep unread evidence pending until a complete assessment is possible.", "", []) };
            return Sse(new { type = "response.output_text.delta", delta = JsonSerializer.Serialize(result) },
                new { type = "response.completed", response = new { id = "encoded-packet", output = Array.Empty<object>(), usage = new { input_tokens = 123, output_tokens = 20 } } });
        });
        var engine = new ResearchEngine(settings, fixture.Auth, config, new FixedClientFactory(new HttpClient(handler)));
        var areas = Enumerable.Range(0, 20).Select(_ => new CampaignScope { NodeId = setup.Root, Status = "approved",
            Question = new string('\\', 1000), Boundaries = new string('\\', 1000) }).ToArray();
        var tasks = Enumerable.Range(0, 60).Select(_ => new CampaignTask { NodeId = setup.Root, Status = "completed",
            Question = new string('\\', 800), Summary = new string('\\', 1600) }).ToArray();
        var input = new CampaignReviewInput(campaign, "Use controlled measurements and preserve limitations.", new([setup.Root], [], 1, 0, false, "", []), areas, tasks)
        {
            AcceptedEvidence = packet, InputTokenBudget = 32768, ModelContextTokens = 65536, OutputReserveTokens = 8192,
            Knowledge = new((_, _, _) => throw new InvalidOperationException("This response does not request a lookup."), _ => Task.CompletedTask)
        };
        var output = await engine.ReviewCampaignAsync(input, default);
        Assert.Equal(1, dispatches); Assert.True(output.IncludedTaskIds.Count < tasks.Length);
        Assert.Contains("some campaign history was omitted", output.Summary);
        Assert.Equal(length, (await db.Findings.AsNoTracking().SingleAsync()).Text.Length);
    }

    [Theory]
    [InlineData(40000, false)]
    [InlineData(32000, true)]
    public async Task Batched_campaign_carries_a_prior_failure_into_the_actual_next_request_without_claiming_a_raw_reread(int reportLength, bool verifyBackup)
    {
        using var host = new CampaignHost(); using var owner = host.CreateClient(); var setup = await host.Setup(owner);
        using var worker = host.Worker(); using var auth = new AuthFixture();
        const string criticalFailure = "The acknowledged final record was lost after restart; the buffered-write durability claim failed.";
        const string laterObservation = "The explicit-flush variant retained every acknowledged record in this controlled trial.";
        var firstText = new string('x', reportLength - criticalFailure.Length) + criticalFailure;
        var secondText = new string('y', reportLength - laterObservation.Length) + laterObservation;
        string campaignId, firstReceiptId, secondReceiptId, firstFindingId;
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            var campaign = new ResearchCampaign { WorkspaceId = setup.Workspace, ScopeNodeId = setup.Root, ConversationId = setup.Conversation,
                Objective = "Compare the controlled archive durability reports and retain the observed limitations.", Provider = host.Engine.Info.Mode,
                Model = host.Engine.Info.Model, Phase = "synthesizing" };
            var first = new Finding { NodeId = setup.Root, Kind = "experiment", Confidence = "low", Text = firstText };
            var second = new Finding { NodeId = setup.Root, Kind = "experiment", Confidence = "low", Text = secondText };
            var receipt1 = new CampaignEvidenceReceipt { CampaignId = campaign.Id, NodeId = setup.Root, FindingId = first.Id,
                RequestId = "buffered-write-result", Title = "Buffered write trial", Status = "accepted", AcceptedAt = DateTime.UtcNow.AddMinutes(-2) };
            var receipt2 = new CampaignEvidenceReceipt { CampaignId = campaign.Id, NodeId = setup.Root, FindingId = second.Id,
                RequestId = "explicit-flush-result", Title = "Explicit flush trial", Status = "accepted", AcceptedAt = DateTime.UtcNow.AddMinutes(-1) };
            db.AddRange(campaign, first, second, receipt1, receipt2); await db.SaveChangesAsync();
            campaignId = campaign.Id; firstReceiptId = receipt1.Id; secondReceiptId = receipt2.Id; firstFindingId = first.Id;
        }
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["Research:DataPath"] = auth.Directory, ["OpenAI:ApiKey"] = "test-api-key" }).Build();
        var selection = new ProviderSettings(config); selection.Update("openai", "test-model"); var dispatches = 0;
        var handler = new StubHandler(async request =>
        {
            var number = Interlocked.Increment(ref dispatches); var serialized = await request.Content!.ReadAsStringAsync();
            Assert.True(ContextPolicy.EstimateTokens(serialized) <= 32768);
            using var envelope = JsonDocument.Parse(serialized);
            using var prompt = JsonDocument.Parse(envelope.RootElement.GetProperty("input")[0].GetProperty("content").GetString()!);
            var reports = prompt.RootElement.GetProperty("AcceptedExperimentReports").EnumerateArray().ToArray();
            var complete = Assert.Single(reports, r => r.GetProperty("Complete").GetBoolean());
            CampaignReview output;
            if (number == 1)
            {
                Assert.Equal(firstReceiptId, complete.GetProperty("ReceiptId").GetString());
                Assert.EndsWith(criticalFailure, complete.GetProperty("Text").GetString());
                Assert.Empty(prompt.RootElement.GetProperty("PriorExperimentAssessments").EnumerateArray());
                output = new("continue", criticalFailure + " Compare the remaining report before choosing the next step.", "", "", [], [], [], [])
                { EvidenceAssessments = [new(firstReceiptId, "evaluated", criticalFailure + " This reported failure was not independently reproduced.")] };
            }
            else
            {
                Assert.Equal(2, number); Assert.Equal(secondReceiptId, complete.GetProperty("ReceiptId").GetString());
                var oldRaw = Assert.Single(reports, r => r.GetProperty("ReceiptId").GetString() == firstReceiptId);
                Assert.False(oldRaw.GetProperty("Complete").GetBoolean()); Assert.DoesNotContain(criticalFailure, oldRaw.GetProperty("Text").GetString());
                var carried = Assert.Single(prompt.RootElement.GetProperty("PriorExperimentAssessments").EnumerateArray());
                Assert.Equal(firstReceiptId, carried.GetProperty("ReceiptId").GetString()); Assert.Equal(firstFindingId, carried.GetProperty("FindingId").GetString());
                Assert.Contains(criticalFailure, carried.GetProperty("Assessment").GetString()); Assert.Contains(criticalFailure, carried.GetProperty("ReviewSummary").GetString());
                Assert.False(string.IsNullOrWhiteSpace(carried.GetProperty("PriorReviewId").GetString()));
                Assert.NotEqual(default, carried.GetProperty("EvaluatedAt").GetDateTime());
                Assert.Contains("not a new reading", carried.GetProperty("Provenance").GetString());
                output = new("concluded", "The earlier failure and current controlled result distinguish the two write paths.",
                    "Prefer explicit flush for the next bounded prototype; reuse the prior failure assessment without claiming an independent replay.", "", [], [], [], [])
                {
                    EvidenceAssessments = [new(secondReceiptId, "applied", laterObservation + " This remains an externally reported trial.")],
                    NextDecision = new("conclude", "The carried earlier assessment rejects the buffered claim; the newly read report supports the bounded correction.", "", [firstReceiptId, secondReceiptId]),
                    Hypotheses = [new(null, "Buffered-write durability", "Acknowledging buffered writes is sufficient for restart durability.", "contradicted",
                        [firstReceiptId, secondReceiptId], "The earlier report is reused through its derived assessment; neither trial was independently verified.")]
                };
            }
            return Sse(new { type = "response.output_text.delta", delta = JsonSerializer.Serialize(output) },
                new { type = "response.completed", response = new { id = "batch-" + number, output = Array.Empty<object>(), usage = new { input_tokens = 100, output_tokens = 20 } } });
        });
        var engine = new ResearchEngine(selection, auth.Auth, config, new FixedClientFactory(new HttpClient(handler)));
        host.Lead.Handler = engine.ReviewCampaignAsync;
        await worker.StartAsync(default);
        try
        {
            CampaignDetail? done = null;
            for (var attempt = 0; attempt < 400; attempt++)
            {
                var detail = (await owner.GetFromJsonAsync<CampaignDetail>($"/api/campaigns/{campaignId}"))!;
                Assert.True(detail.Campaign.Status != "failed", detail.Campaign.Error);
                if (detail.Campaign.Status == "concluded") { done = detail; break; }
                await Task.Delay(25);
            }
            Assert.NotNull(done); Assert.Equal(2, dispatches); Assert.Equal(0, done.Campaign.ResearchCallsUsed);
            var firstReview = Assert.Single(done.Reviews, r => r.EvaluatedEvidenceIds.Contains(firstReceiptId));
            var finalReview = Assert.Single(done.Reviews, r => r.EvaluatedEvidenceIds.Contains(secondReceiptId));
            var snapshot = Assert.Single(finalReview.ReusedEvidenceAssessments); Assert.Equal(firstReview.Id, snapshot.PriorReviewId);
            Assert.Equal(firstReceiptId, snapshot.ReceiptId); Assert.DoesNotContain(firstReceiptId, finalReview.IncludedEvidenceIds);
            Assert.DoesNotContain(firstReceiptId, finalReview.EvaluatedEvidenceIds); Assert.DoesNotContain(firstReceiptId, finalReview.AppliedEvidenceIds);
            Assert.Equal(firstReview.Id, done.EvidenceReceipts.Single(r => r.Id == firstReceiptId).LastReviewId);
            Assert.All(done.EvidenceReceipts, r => Assert.Equal("applied", r.Status));
            Assert.Equal(2, done.Lifecycle!.NextAction!.EvidenceReceiptIds.Length);
            Assert.Equal("contradicted", Assert.Single(done.Lifecycle.Hypotheses).Status);
            using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            Assert.Equal(firstText, (await db.Findings.AsNoTracking().SingleAsync(f => f.Id == firstFindingId)).Text);
            var campaign = await db.Set<ResearchCampaign>().SingleAsync(c => c.Id == campaignId);
            var unsupportedReview = new CampaignReviewReceipt { CampaignId = campaignId, ObjectiveVersion = 1 };
            var unsupported = new CampaignReview("concluded", "A historical receipt alone is not supplied evidence.", "Unsupported reuse.", "", [], [], [], [])
            { NextDecision = new("conclude", "This attempts to use an assessment that was not in the model packet.", "", [firstReceiptId]) };
            await CampaignEvidenceLedger.CompleteReviewUnderGateAsync(db, campaign, unsupportedReview, unsupported, CampaignEvidencePacket.Empty, new HashSet<string>(), default);
            Assert.Empty(unsupportedReview.ReusedEvidenceAssessments);
            var unsupportedError = await Assert.ThrowsAsync<AtlasProblem>(() => CampaignLifecycleLedger.ApplyReviewUnderGateAsync(db, campaign,
                unsupportedReview, unsupported, null, new HashSet<string> { setup.Root }, [], default));
            Assert.Contains("actually supplied", unsupportedError.Message);
            if (!verifyBackup) return; // The legacy backup contract caps each stored finding at 32k characters.
            var backup = (await owner.GetFromJsonAsync<JsonElement>("/api/export"))!;
            var validation = await owner.PostAsJsonAsync("/api/workspaces/restore/validate", new { backup });
            Assert.True(validation.IsSuccessStatusCode, await validation.Content.ReadAsStringAsync());
            foreach (var corruption in new[] { "foreignReview", "missingRawEvaluation", "wrongFindingType" })
            {
                var broken = JsonNode.Parse(backup.GetRawText())!.AsObject();
                var reviews = broken["campaignReviews"]!.AsArray();
                var later = reviews.Single(r => r!["reusedEvidenceAssessments"]!.AsArray().Count > 0)!;
                var prior = reviews.Single(r => r!["id"]!.GetValue<string>() == snapshot.PriorReviewId)!;
                var carried = later["reusedEvidenceAssessments"]![0]!;
                if (corruption == "foreignReview")
                {
                    var foreignCampaign = broken["campaigns"]![0]!.DeepClone(); var foreignCampaignId = Guid.NewGuid().ToString();
                    foreignCampaign["id"] = foreignCampaignId; broken["campaigns"]!.AsArray().Add(foreignCampaign);
                    var foreignReview = prior.DeepClone(); var foreignReviewId = Guid.NewGuid().ToString();
                    foreignReview["id"] = foreignReviewId; foreignReview["campaignId"] = foreignCampaignId;
                    foreignReview["includedEvidenceIds"] = new JsonArray(); foreignReview["evaluatedEvidenceIds"] = new JsonArray(); foreignReview["appliedEvidenceIds"] = new JsonArray();
                    foreignReview["omittedEvidenceIds"] = new JsonArray(); reviews.Add(foreignReview); carried["priorReviewId"] = foreignReviewId;
                }
                else if (corruption == "missingRawEvaluation") prior["evaluatedEvidenceIds"] = new JsonArray();
                else carried["findingId"] = setup.Conversation;
                var rejected = await owner.PostAsJsonAsync("/api/workspaces/restore", new { backup = broken });
                Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
                Assert.Equal(1, await db.Workspaces.CountAsync());
            }
            var restoredResponse = await owner.PostAsJsonAsync("/api/workspaces/restore", new { backup });
            Assert.True(restoredResponse.IsSuccessStatusCode, await restoredResponse.Content.ReadAsStringAsync());
            var restored = await restoredResponse.Content.ReadFromJsonAsync<JsonElement>(); var workspace = restored.GetProperty("workspace").GetProperty("id").GetString()!;
            using var copy = host.CreateClient(); copy.DefaultRequestHeaders.Add("X-Atlas-Workspace", workspace);
            var exported = (await copy.GetFromJsonAsync<JsonElement>("/api/export"))!;
            var restoredCampaignId = exported.GetProperty("campaigns")[0].GetProperty("id").GetString()!;
            var restoredDetail = (await copy.GetFromJsonAsync<CampaignDetail>($"/api/campaigns/{restoredCampaignId}"))!;
            var copiedSnapshot = Assert.Single(restoredDetail.Reviews.SelectMany(r => r.ReusedEvidenceAssessments));
            Assert.NotEqual(snapshot.ReceiptId, copiedSnapshot.ReceiptId); Assert.NotEqual(snapshot.FindingId, copiedSnapshot.FindingId);
            Assert.NotEqual(snapshot.PriorReviewId, copiedSnapshot.PriorReviewId); Assert.Equal(snapshot.Assessment, copiedSnapshot.Assessment);
            Assert.Contains(restoredDetail.Reviews, r => r.Id == copiedSnapshot.PriorReviewId && r.EvaluatedEvidenceIds.Contains(copiedSnapshot.ReceiptId));
            validation = await copy.PostAsJsonAsync("/api/workspaces/restore/validate", new { backup = exported });
            Assert.True(validation.IsSuccessStatusCode, await validation.Content.ReadAsStringAsync());
        }
        finally { await worker.StopAsync(default); }
    }

    [Fact]
    public async Task Live_scoped_chat_offers_optional_search_and_rejects_unrecognized_citations()
    {
        using var fixture = new AuthFixture();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["Research:DataPath"] = fixture.Directory, ["OpenAI:ApiKey"] = "test-api-key" }).Build();
        var settings = new ProviderSettings(config);
        settings.Update("openai", "test-model");
        var handler = new StubHandler(async request =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            Assert.Equal("web_search", body.RootElement.GetProperty("tools")[0].GetProperty("type").GetString());
            Assert.Equal("auto", body.RootElement.GetProperty("tool_choice").GetString());
            Assert.Contains("human approval", body.RootElement.GetProperty("instructions").GetString());
            var output = new ChatOutput("Proposed; approval is required.", ["allowed", "not-in-scope"],
                [new("Evidence retrieval", "How should evidence be represented?", "You requested a new investigation.")]);
            return Sse(new { type = "response.output_text.delta", delta = JsonSerializer.Serialize(output) },
                new { type = "response.completed", response = new { output = Array.Empty<object>() } });
        });
        var engine = new ResearchEngine(settings, fixture.Auth, config, new FixedClientFactory(new HttpClient(handler)));
        var result = await engine.ChatAsync(new("Research evidence retrieval", "", "SOURCE [allowed] An existing source", []), default);
        Assert.Equal(["allowed"], result.CitedSourceIds);
        Assert.Single(result.Proposals!);
    }

    [Fact]
    public async Task Assessment_uses_one_no_search_request_with_concept_explanations_and_valid_source_ids()
    {
        using var fixture = new AuthFixture();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["Research:DataPath"] = fixture.Directory, ["OpenAI:ApiKey"] = "test-api-key" }).Build();
        var settings = new ProviderSettings(config); settings.Update("openai", "test-model"); var calls = 0;
        var handler = new StubHandler(async request =>
        {
            calls++;
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            Assert.False(body.RootElement.TryGetProperty("tools", out _));
            var instructions = body.RootElement.GetProperty("instructions").GetString()!;
            Assert.Contains("zero to three", instructions); Assert.Contains("conceptual", instructions); Assert.Contains("parentNodeId", instructions);
            var properties = body.RootElement.GetProperty("text").GetProperty("format").GetProperty("schema")
                .GetProperty("properties").GetProperty("proposals").GetProperty("items").GetProperty("properties");
            foreach (var field in new[] { "topicExplanation", "parentRelevance", "expectedOutcome", "evidenceGap", "priority", "parentNodeId" })
                Assert.True(properties.TryGetProperty(field, out _));
            var output = new ChatOutput("The saved evidence supports a representation, but its boundary assumptions remain uncertain.", ["saved-source", "fabricated"],
                [new("Boundary conditions", "Which boundary assumptions apply?", "Clarify the model.", "Constraints at the edge of the domain.",
                    "Determines which simulated interactions are possible.", "An explained set of suitable boundary assumptions.", "The supplied notes leave this choice open.", 1, "existing-concept")]);
            return Sse(new { type = "response.output_text.delta", delta = JsonSerializer.Serialize(output) },
                new { type = "response.completed", response = new { output = Array.Empty<object>() } });
        });
        var engine = new ResearchEngine(settings, fixture.Auth, config, new FixedClientFactory(new HttpClient(handler)));
        var result = await engine.AssessAsync(new("Root", "Resume research", "Prefer primary evidence", "NODE [existing-concept] Methods\nSOURCE [saved-source] Saved paper"), default);
        Assert.Equal(1, calls); Assert.Equal(["saved-source"], result.CitedSourceIds);
        var proposal = Assert.Single(result.Proposals!); Assert.Equal("existing-concept", proposal.ParentNodeId);
        Assert.NotEmpty(proposal.TopicExplanation); Assert.NotEmpty(proposal.ParentRelevance); Assert.NotEmpty(proposal.ExpectedOutcome); Assert.NotEmpty(proposal.EvidenceGap);
    }

    [Fact]
    public async Task Ask_transport_offers_optional_search_but_filters_unapproved_work_and_invented_review_references()
    {
        using var fixture = new AuthFixture();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["Research:DataPath"] = fixture.Directory, ["OpenAI:ApiKey"] = "test-api-key" }).Build();
        var settings = new ProviderSettings(config); settings.Update("openai", "test-model");
        var handler = new StubHandler(async request =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            Assert.Equal("web_search", body.RootElement.GetProperty("tools")[0].GetProperty("type").GetString());
            Assert.Equal("auto", body.RootElement.GetProperty("tool_choice").GetString());
            Assert.Contains("ConversationMode=ask", body.RootElement.GetProperty("instructions").GetString());
            var output = new ChatOutput("The existing request needs review.", [], [new("Unauthorized", "New work?", "Model mistake")], ["saved-approval", "invented-approval"]);
            return Sse(new { type = "response.output_text.delta", delta = JsonSerializer.Serialize(output) },
                new { type = "response.completed", response = new { output = Array.Empty<object>() } });
        });
        var engine = new ResearchEngine(settings, fixture.Auth, config, new FixedClientFactory(new HttpClient(handler)));
        var result = await engine.ChatAsync(new("What needs approval?", "", "APPROVAL [saved-approval] Real pending work", [], "ask"), default);
        Assert.Empty(result.Proposals!); Assert.Equal(["saved-approval"], result.ProposalIds);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Conversation_search_follows_global_settings_and_only_observed_sources_enter_discovery(bool searchEnabled)
    {
        using var fixture = new AuthFixture();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["Research:DataPath"] = fixture.Directory, ["OpenAI:ApiKey"] = "test-api-key" }).Build();
        var selection = new ProviderSettings(config); selection.Update("openai", "test-model");
        var global = new Atlas.Api.Settings.GlobalSettingsStore(selection, config);
        global.Update(new(global.Current.Version, Conversation: new(searchEnabled)), "test-model");
        var handler = new StubHandler(async request =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            Assert.Equal(searchEnabled, body.RootElement.TryGetProperty("tools", out _));
            if (searchEnabled) Assert.Equal("auto", body.RootElement.GetProperty("tool_choice").GetString());
            var result = new ChatOutput("Here are approaches to discuss.", [])
            {
                Discovery = new()
                {
                    Sources = [new("observed", "Model title", "https://example.org/reference", "Short paraphrase"),
                        new("invented", "Made up", "https://invented.example/reference", "Unsupported")],
                    Concepts = [new("concept", "Identifiers", "A stable source reference.", "Which identifier rules fit?", "Retains citations.", "topic", ["observed", "invented"], [])]
                }
            };
            var search = new { type = "web_search_call", id = "search-1", action = new { type = "search", sources = new[] { new { type = "url", url = "https://example.org/reference", title = "Observed reference" } } } };
            return Sse(new { type = "response.output_text.delta", delta = JsonSerializer.Serialize(result) },
                new { type = "response.completed", response = new { output = searchEnabled ? new object[] { search } : [], usage = new { input_tokens = 100, output_tokens = 20 } } });
        });
        var engine = new ResearchEngine(selection, fixture.Auth, config, new FixedClientFactory(new HttpClient(handler)), global);
        var progress = new List<ChatProgress>();
        var answer = await engine.ChatAsync(new("What approaches can preserve citations?", "", "NODE [topic] Sources", [], "ask")
        { Unified = true, AllowedNodeIds = ["topic"], AllowedSourceIds = [], Progress = (update, _) => { progress.Add(update); return Task.CompletedTask; } }, default);
        Assert.NotNull(answer.Discovery); Assert.Equal(searchEnabled ? 1 : 0, answer.Discovery.Sources.Count);
        Assert.Equal(searchEnabled ? "webSupported" : "generalExplanation", answer.Discovery.Concepts[0].EvidenceKind);
        Assert.Equal(searchEnabled ? 1 : 0, answer.Usage!.SearchCalls); Assert.Empty(answer.Proposals!); Assert.Null(answer.ResearchAction);
        Assert.Equal(answer.Content, progress.Last(p => p.Kind == "content").Text);
        Assert.Single(progress, p => p.Kind == "invocation" && p.Outcome == "completed");
        Assert.Contains(progress, p => p.Kind == "activity" && p.Text == "Checking answer and sources");
    }

    private static HttpResponseMessage Sse(params object[] events) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(string.Join("", events.Select(x => "data: " + JsonSerializer.Serialize(x) + "\n\n")), Encoding.UTF8, "text/event-stream")
    };

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => respond(request);
    }

    private sealed class FixedClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FixedClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class AuthFixture : IDisposable
    {
        public string Directory { get; } = Path.Combine(Path.GetTempPath(), "atlas-auth-test-" + Guid.NewGuid());
        public FakeOpenAiServer Server { get; } = new();
        public FixedClock Clock { get; } = new();
        public ChatGptAuthService Auth { get; }
        private readonly IDataProtectionProvider _protection;
        private readonly ProviderSettings _settings;
        private readonly IConfiguration _configuration;
        private readonly IHttpClientFactory _factory;

        public AuthFixture()
        {
            _configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Research:DataPath"] = Directory }).Build();
            _settings = new(_configuration);
            _protection = DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(Directory, "keys")));
            _factory = new FixedClientFactory(new HttpClient(Server));
            Auth = RecreateAuth();
        }

        public ChatGptAuthService RecreateAuth() => new(_factory, _protection, _settings, _configuration, Clock);
        public void Dispose()
        {
            Server.Dispose();
            if (System.IO.Directory.Exists(Directory)) System.IO.Directory.Delete(Directory, true);
        }
    }

    private sealed class FakeOpenAiServer : HttpMessageHandler
    {
        private readonly RSA _rsa = RSA.Create(2048);
        public string Nonce { get; set; } = "";
        public int InitialExpiry { get; set; } = 3600;
        public int TokenCalls { get; private set; }
        public int RefreshCalls { get; private set; }
        public int RevocationCalls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/.well-known/openid-configuration")
                return Json(new { issuer = "https://auth.openai.com", jwks_uri = "https://auth.openai.com/.well-known/jwks.json", revocation_endpoint = "https://auth.openai.com/revoke" });
            if (path == "/.well-known/jwks.json")
            {
                var parameters = _rsa.ExportParameters(false);
                return Json(new { keys = new[] { new { kty = "RSA", kid = "test-key", use = "sig", alg = "RS256", n = Base64UrlEncoder.Encode(parameters.Modulus), e = Base64UrlEncoder.Encode(parameters.Exponent) } } });
            }
            if (path == "/revoke") { RevocationCalls++; return Json(new { }); }
            if (path != "/api/accounts/oauth/token") throw new InvalidOperationException("Unexpected test HTTP path " + path);
            TokenCalls++;
            var form = QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(cancellationToken));
            if (form["grant_type"] == "refresh_token")
            {
                RefreshCalls++;
                Assert.Equal("oaiapp_test", form["client_id"]);
                Assert.Equal("fake-refresh-secret", form["refresh_token"]);
                Assert.False(form.ContainsKey("scope"));
                return Json(new { access_token = "fake-renewed-access", refresh_token = "fake-rotated-refresh", token_type = "Bearer", expires_in = 3600 });
            }
            var key = new RsaSecurityKey(_rsa) { KeyId = "test-key" };
            var token = new JwtSecurityToken("https://auth.openai.com", "oaiapp_test",
                [new Claim("sub", "user-test"), new Claim("email", "researcher@example.test"), new Claim("nonce", Nonce)],
                DateTime.UtcNow.AddSeconds(-10), DateTime.UtcNow.AddMinutes(10), new SigningCredentials(key, SecurityAlgorithms.RsaSha256));
            return Json(new
            {
                access_token = "fake-access-secret", refresh_token = "fake-refresh-secret", token_type = "Bearer",
                id_token = new JwtSecurityTokenHandler().WriteToken(token),
                expires_in = InitialExpiry, scope = "openid email profile offline_access resource.invoke chatgpt.tokens.use.direct"
            });
        }
        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
        protected override void Dispose(bool disposing) { if (disposing) _rsa.Dispose(); base.Dispose(disposing); }
    }
}
