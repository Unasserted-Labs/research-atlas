using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Atlas.Api.Providers;
using Atlas.Api.Research;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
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
        var answer = await engine.ChatAsync(new("What approaches can preserve citations?", "", "NODE [topic] Sources", [], "ask")
        { Unified = true, AllowedNodeIds = ["topic"], AllowedSourceIds = [] }, default);
        Assert.NotNull(answer.Discovery); Assert.Equal(searchEnabled ? 1 : 0, answer.Discovery.Sources.Count);
        Assert.Equal(searchEnabled ? "webSupported" : "generalExplanation", answer.Discovery.Concepts[0].EvidenceKind);
        Assert.Equal(searchEnabled ? 1 : 0, answer.Usage!.SearchCalls); Assert.Empty(answer.Proposals!); Assert.Null(answer.ResearchAction);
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
