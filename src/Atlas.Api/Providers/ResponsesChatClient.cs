using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Atlas.Api.Research;

namespace Atlas.Api.Providers;

public sealed record ObservedWebSource(string Url, string Title);

/// <summary>
/// A small Responses-only IChatClient for Microsoft Agent Framework. The wire request deliberately
/// stays inside the official ChatGPT plan-usage contract: stateless, streamed, no API-only options.
/// Both billing paths use this client; the bearer credential is selected explicitly by the caller.
/// </summary>
public sealed class ResponsesChatClient : IChatClient
{
    private readonly HttpClient _http;
    private readonly Func<CancellationToken, Task<string>> _credential;
    private readonly string _model;
    private readonly JsonElement _schema;
    private readonly bool _webSearch;
    private readonly CancellationToken _sessionCancellation;
    private readonly Dictionary<string, ObservedWebSource> _observed = new(StringComparer.Ordinal);
    public IReadOnlyDictionary<string, ObservedWebSource> ObservedSources => _observed;
    private readonly HashSet<string> _searchCallIds = new(StringComparer.Ordinal);
    private long? _inputTokens;
    private long? _outputTokens;
    private bool searchUsageComplete = true;
    private ResearchUsage? responseUsage;
    private string? responseIdentity;
    public ResearchUsage Usage => new(inputUsageComplete ? _inputTokens : null, outputUsageComplete ? _outputTokens : null, !_webSearch ? 0 : searchUsageComplete ? _searchCallIds.Count : null);

    public ResponsesChatClient(HttpClient http, Func<CancellationToken, Task<string>> credential,
        string model, JsonElement schema, bool webSearch, CancellationToken sessionCancellation = default)
    {
        _http = http;
        _credential = credential;
        _model = model;
        _schema = schema.Clone();
        _webSearch = webSearch;
        _sessionCancellation = sessionCancellation;
    }

    public ReadOnlyKnowledgeSession? ReadTools { get; set; }
    public Func<ChatProgress, CancellationToken, Task>? Progress { get; set; }
    public int? InputTokenBudget { get; set; }
    public int? ModelContextTokens { get; set; }
    public int OutputReserveTokens { get; set; } = 8192;
    public int ModelRequests { get; private set; }
    public int EstimatedInputTokens { get; private set; }
    private bool inputUsageComplete = true;
    private bool outputUsageComplete = true;

    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _sessionCancellation);
        try { return await GetResponseCoreAsync(messages, options, linked.Token); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && _sessionCancellation.IsCancellationRequested)
        {
            throw new ProviderException("[providerSession] The provider session was disconnected while this answer was running. Reconnect the selected provider and retry when ready.", 401);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Authentication or the HTTP transport can cancel independently. A cancelled
            // operation is not evidence that the conversation reached a duration limit.
            throw new ProviderException("[providerConnection] A provider connection or authentication operation was interrupted. No automatic retry was made.", 502);
        }
    }

    private async Task<ChatResponse> GetResponseCoreAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var messageList = messages.ToList();
        var instructions = string.Join("\n\n", new[] { options?.Instructions }
            .Concat(messageList.Where(x => x.Role == ChatRole.System || x.Role.Value == "developer").Select(x => x.Text))
            .Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal));
        var input = messageList.Where(x => x.Role == ChatRole.User || x.Role == ChatRole.Assistant)
            .Select(x => (object)new { role = x.Role == ChatRole.Assistant ? "assistant" : "user", content = x.Text }).ToList();
        if (input.Count == 0) throw new ProviderException("The model request contains no user context.", 400);
        var maximum = ReadTools?.MaximumModelRequests ?? 1;
        for (var ordinal = 0; ordinal < maximum; ordinal++)
        {
            var body = new Dictionary<string, object>
            {
                ["model"] = _model, ["instructions"] = instructions, ["input"] = input,
                ["store"] = false, ["stream"] = true,
                ["text"] = new { format = new { type = "json_schema", name = _webSearch ? "research_result" : "scoped_answer", strict = true, schema = _schema } }
            };
            var tools = new List<object>();
            if (_webSearch) tools.Add(new { type = "web_search", search_context_size = "medium" });
            if (ReadTools is not null && ordinal < maximum - 1)
            {
                // Namespaced function tools are supported by both the API and the ChatGPT plan route.
                tools.Add(new { type = "namespace", name = "atlas_knowledge",
                    description = "Read saved knowledge inside the already selected scope. These tools never start research, refresh summaries, approve work, fetch URLs, or execute code.",
                    tools = ReadOnlyKnowledgeSession.Definitions.Select(d => new { type = "function", name = d.Name,
                        description = d.Description, parameters = d.Parameters, strict = true }).ToArray() });
            }
            if (tools.Count > 0) body["tools"] = tools;
            // Hosted web search must be allowed to finish with a structured answer.
            // A generic required tool choice can force another tool instead of that
            // answer (and can select a local read rather than web search).
            // ResearchEngine separately requires observed source-backed findings.
            if (_webSearch) body["tool_choice"] = "auto";
            else if (ReadTools is not null && ordinal == maximum - 1) body["tool_choice"] = "none";
            var include = new List<string>();
            if (_webSearch) include.Add("web_search_call.action.sources");
            if (ReadTools is not null) include.Add("reasoning.encrypted_content");
            if (include.Count > 0) body["include"] = include;
            var serialized = JsonSerializer.Serialize(body, Atlas.Api.Context.ContextPolicy.PromptJson);
            var estimate = checked((int)Math.Ceiling(Encoding.UTF8.GetByteCount(serialized) / 3d));
            var limit = InputTokenBudget ?? int.MaxValue;
            if (ModelContextTokens is { } capacity) limit = Math.Min(limit, Math.Max(0, capacity - OutputReserveTokens));
            if (estimate > limit)
                throw new ProviderException("This complete request exceeds the selected context allowance after including instructions, schemas, and retrieved detail. No text was silently removed. Choose a larger context profile, attach the document, or ask a narrower question.", 413);
            // A continuation is a new billable model call, not a free tool read or an automatic retry.
            if (ordinal > 0) await ReadTools!.ReserveContinuationAsync(cancellationToken);
            EstimatedInputTokens = Math.Max(EstimatedInputTokens, estimate);
            ModelRequests++;
            responseUsage = new(SearchCalls: _webSearch ? null : 0);
            responseIdentity = null;
            await ObserveInvocationAsync(new(ModelRequests, "running"), cancellationToken);
            StreamResult result;
            var outcome = "failed";
            try
            {
                result = await SendResponseAsync(serialized, cancellationToken);
                var functionCalls = result.Items.Count(i => i.TryGetProperty("type", out var type) && type.GetString() == "function_call");
                string? failure = result.Refused
                    ? "[answerAssembly] The provider returned a refusal instead of a usable answer."
                    : functionCalls == 0 && string.IsNullOrWhiteSpace(result.Text)
                        ? "[answerAssembly] The provider completed without a usable answer."
                        : functionCalls > 0 && (ReadTools is null || ordinal >= maximum - 1 || functionCalls > 12)
                            ? "[localLookup] The model exceeded the bounded local-lookup workflow."
                            : null;
                if (failure is not null)
                {
                    var searchCount = result.Usage.SearchCalls?.ToString() ?? "unknown";
                    throw new ProviderException($"{failure} Web enabled: {_webSearch}; output items: {result.Items.Length}; web lifecycle events: {result.WebEvents}; observed search calls: {searchCount}; observed sources across this request: {_observed.Count}. No partial findings were stored or automatic retry made.");
                }
                outcome = "completed";
            }
            catch (OperationCanceledException)
            {
                outcome = "cancelled";
                throw;
            }
            finally
            {
                // Account for dispatches even when the caller stops, the connection ends,
                // or the provider terminal event cannot be used as a complete answer.
                await ObserveInvocationAsync(new(ModelRequests, outcome, responseUsage, responseIdentity), CancellationToken.None);
            }
            var calls = result.Items.Where(i => i.TryGetProperty("type", out var type) && type.GetString() == "function_call").ToArray();
            if (calls.Length == 0)
                return new ChatResponse(new ChatMessage(ChatRole.Assistant, result.Text)) { ResponseId = result.Id, ModelId = _model };
            // Stateless continuation replays every completed item, including encrypted reasoning,
            // tool calls, and any message items. Never use previous_response_id with plan credentials.
            input.AddRange(result.Items.Select(i => (object)i));
            foreach (var call in calls)
            {
                if (!call.TryGetProperty("call_id", out var callId) || callId.ValueKind != JsonValueKind.String ||
                    !call.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String ||
                    !call.TryGetProperty("arguments", out var arguments) || arguments.ValueKind != JsonValueKind.String ||
                    arguments.GetString()!.Length > 16000)
                    throw new ProviderException("[localLookup] The model returned an invalid local read request.");
                var toolName = name.GetString()!;
                if (call.TryGetProperty("namespace", out var ns) && ns.ValueKind != JsonValueKind.Null && ns.GetString() != "atlas_knowledge")
                    throw new ProviderException("[localLookup] The model requested an unrecognized tool namespace.");
                if (toolName.StartsWith("atlas_knowledge.", StringComparison.Ordinal)) toolName = toolName["atlas_knowledge.".Length..];
                string output;
                try
                {
                    using var args = JsonDocument.Parse(arguments.GetString()!);
                    await ReportAsync(new("activity", ModelRequests, "Reading saved research", result.Id), cancellationToken);
                    output = await ReadTools!.ExecuteAsync(toolName, args.RootElement, cancellationToken);
                    await ReportAsync(new("activity", ModelRequests, "Saved research read", result.Id), cancellationToken);
                }
                catch (JsonException) { output = "{\"error\":\"Invalid local read arguments. No operation was executed.\"}"; }
                input.Add(new { type = "function_call_output", call_id = callId.GetString(), output });
            }
            if (ordinal == maximum - 2)
                input.Add(new { role = "developer", content = "The local lookup round allowance is now complete. Answer from the evidence already supplied. State any remaining uncertainty or coverage limitation; do not request more local tools." });
        }
        throw new ProviderException("The bounded model workflow ended without a usable answer.");
    }

    private Task ReportAsync(ChatProgress progress, CancellationToken ct) => Progress?.Invoke(progress, ct) ?? Task.CompletedTask;

    private async Task ObserveInvocationAsync(ResearchInvocationObservation observation, CancellationToken ct)
    {
        if (ReadTools is not null) await ReadTools.ObserveInvocationAsync(observation, ct);
        await ReportAsync(new("invocation", observation.Ordinal, ResponseId: observation.ResponseId,
            Usage: observation.Usage, Outcome: observation.Outcome), ct);
    }

    private sealed record StreamResult(string Text, string? Id, JsonElement[] Items, ResearchUsage Usage, bool Refused, int WebEvents);

    private static string ExtractMessageText(IEnumerable<JsonElement> items)
    {
        var answer = new StringBuilder();
        foreach (var item in items)
            if (item.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
                foreach (var part in content.EnumerateArray())
                    if (part.TryGetProperty("type", out var type) && type.GetString() == "output_text"
                        && part.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
                        answer.Append(text.GetString());
        return answer.ToString();
    }

    private static bool ContainsRefusal(IEnumerable<JsonElement> items) =>
        items.Any(item => item.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array
            && content.EnumerateArray().Any(part => part.TryGetProperty("type", out var type) && type.GetString() == "refusal"));

    private async Task<StreamResult> SendResponseAsync(string serialized, CancellationToken cancellationToken)
    {
        await ReportAsync(new("activity", ModelRequests, "Connecting to model"), cancellationToken);
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/responses");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await _credential(cancellationToken));
        request.Content = new StringContent(serialized, Encoding.UTF8, "application/json");
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var error = await ReadErrorAsync(response, cancellationToken);
            throw new ProviderException("[providerHttp] " + error.Message, error.StatusCode);
        }
        await ReportAsync(new("activity", ModelRequests, "Waiting for model response"), cancellationToken);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream);
        var text = new StringBuilder();
        var eventData = new StringBuilder();
        var completedItems = new List<JsonElement>();
        var completedText = new SortedDictionary<(int Output, int Content), string>();
        var refused = false;
        var webEvents = 0;
        var webEventIds = new HashSet<string>(StringComparer.Ordinal);
        var webMetadataIds = new HashSet<string>(StringComparer.Ordinal);
        var webEventIdentityMissing = false;
        JsonElement[]? finalItems = null;
        var completed = false; var eventCount = 0; var totalBytes = 0;
        string? responseId = null;
        long? responseInput = null; long? responseOutput = null;
        var responseSearches = new HashSet<string>(StringComparer.Ordinal);
        var responseSearchesKnown = !_webSearch;
        var searchMetadataComplete = true;
        var draftReaders = new Dictionary<(int Output, int Content), StructuredChatTextReader>();
        string? lastDraft = null;
        var generating = false;
        async Task PublishDraftAsync(string raw, (int Output, int Content) key, bool append)
        {
            if (Progress is null) return;
            if (!append || !draftReaders.TryGetValue(key, out var decoder))
                draftReaders[key] = decoder = new();
            decoder.Append(raw);
            if (decoder.Content is not { } draft || draft == lastDraft) return;
            if (!generating && draft.Length > 0)
            {
                generating = true;
                await ReportAsync(new("activity", ModelRequests, "Generating answer", responseIdentity), cancellationToken);
            }
            lastDraft = draft;
            await ReportAsync(new("content", ModelRequests, draft, responseIdentity), cancellationToken);
        }
        void CollectItem(JsonElement output)
        {
            searchMetadataComplete &= CollectSources(output, responseSearches);
            if (output.TryGetProperty("type", out var type) && type.GetString() == "web_search_call"
                && output.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
                && output.TryGetProperty("action", out var action) && action.ValueKind == JsonValueKind.Object
                && action.TryGetProperty("type", out var actionType) && actionType.ValueKind == JsonValueKind.String)
                webMetadataIds.Add(id.GetString()!);
        }
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            totalBytes += line.Length;
            if (totalBytes > 8_000_000 || eventData.Length > 2_000_000)
                throw new ProviderException("The model response exceeded V0's bounded response size. Narrow the topic and retry.");
            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                if (eventData.Length > 0) eventData.Append('\n');
                eventData.Append(line.AsSpan(5).TrimStart()); continue;
            }
            if (line.Length != 0 || eventData.Length == 0) continue;
            if (++eventCount > 30_000) throw new ProviderException("The model returned too many events. Narrow the topic and retry.");
            var payload = eventData.ToString(); eventData.Clear();
            if (payload == "[DONE]") continue;
            using var eventJson = JsonDocument.Parse(payload);
            var item = eventJson.RootElement;
            if (!item.TryGetProperty("type", out var type)) continue;
            var eventType = type.GetString();
            if (item.TryGetProperty("response", out var observedResponse) && observedResponse.ValueKind == JsonValueKind.Object
                && observedResponse.TryGetProperty("id", out var observedId) && observedId.ValueKind == JsonValueKind.String
                && observedId.GetString() is { Length: > 0 and <= 200 } identity)
                responseId = responseIdentity = identity;
            if (eventType?.StartsWith("response.web_search_call.", StringComparison.Ordinal) == true)
            {
                webEvents++;
                if (item.TryGetProperty("item_id", out var webId) && webId.ValueKind == JsonValueKind.String)
                    webEventIds.Add(webId.GetString()!);
                else webEventIdentityMissing = true;
                var activity = eventType switch
                {
                    "response.web_search_call.in_progress" => "Looking up web sources",
                    "response.web_search_call.searching" => "Searching the web",
                    "response.web_search_call.completed" => "Web lookup completed",
                    _ => null
                };
                if (activity is not null)
                    await ReportAsync(new("activity", ModelRequests, activity, responseIdentity), cancellationToken);
            }
            switch (eventType)
            {
                case "response.output_text.delta":
                    if (item.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.String)
                    {
                        var fragment = delta.GetString()!;
                        text.Append(fragment);
                        var outputIndex = item.TryGetProperty("output_index", out var oi) && oi.TryGetInt32(out var o) ? o : 0;
                        var contentIndex = item.TryGetProperty("content_index", out var ci) && ci.TryGetInt32(out var c) ? c : 0;
                        await PublishDraftAsync(fragment, (outputIndex, contentIndex), append: true);
                    }
                    if (text.Length > 200_000) throw new ProviderException("The model answer exceeded the V0 size limit.");
                    break;
                case "response.output_text.done":
                    if (item.TryGetProperty("text", out var doneText) && doneText.ValueKind == JsonValueKind.String)
                    {
                        var outputIndex = item.TryGetProperty("output_index", out var oi) && oi.TryGetInt32(out var o) ? o : 0;
                        var contentIndex = item.TryGetProperty("content_index", out var ci) && ci.TryGetInt32(out var c) ? c : 0;
                        completedText[(outputIndex, contentIndex)] = doneText.GetString()!;
                        await PublishDraftAsync(doneText.GetString()!, (outputIndex, contentIndex), append: false);
                    }
                    break;
                case "response.refusal.delta":
                case "response.refusal.done":
                    refused = true;
                    break;
                case "response.output_item.done":
                    if (item.TryGetProperty("item", out var completedItem))
                    {
                        CollectItem(completedItem); completedItems.Add(completedItem.Clone());
                        var fullText = ExtractMessageText([completedItem]);
                        if (fullText.Length > 0) await PublishDraftAsync(fullText, (-1, 0), append: false);
                    }
                    break;
                case "response.completed":
                    if (item.TryGetProperty("response", out var finalResponse))
                    {
                        if (finalResponse.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                        {
                            if (usage.TryGetProperty("input_tokens", out var it) && it.TryGetInt64(out var ic) && ic >= 0) responseInput = ic;
                            if (usage.TryGetProperty("output_tokens", out var ot) && ot.TryGetInt64(out var oc) && oc >= 0) responseOutput = oc;
                        }
                        inputUsageComplete &= responseInput.HasValue; outputUsageComplete &= responseOutput.HasValue;
                        if (responseInput.HasValue) _inputTokens = (_inputTokens ?? 0) + responseInput.Value;
                        if (responseOutput.HasValue) _outputTokens = (_outputTokens ?? 0) + responseOutput.Value;
                        if (finalResponse.TryGetProperty("output", out var output) && output.ValueKind == JsonValueKind.Array)
                        {
                            responseSearchesKnown = true;
                            finalItems = output.EnumerateArray().Select(i => i.Clone()).ToArray();
                            foreach (var outputItem in finalItems) CollectItem(outputItem);
                        }
                    }
                    else { inputUsageComplete = false; outputUsageComplete = false; }
                    // Lifecycle events alone do not identify a search vs. open/find operation.
                    // Do not turn omitted action metadata into a measured zero.
                    searchMetadataComplete &= !webEventIdentityMissing && webEventIds.IsSubsetOf(webMetadataIds);
                    responseUsage = new(responseInput, responseOutput, responseSearchesKnown && searchMetadataComplete ? responseSearches.Count : null);
                    completed = true; break;
                case "response.failed":
                case "response.incomplete":
                case "error":
                    if (item.TryGetProperty("response", out var failed) && failed.ValueKind == JsonValueKind.Object
                        && failed.TryGetProperty("usage", out var failedUsage) && failedUsage.ValueKind == JsonValueKind.Object)
                    {
                        long? inputCount = failedUsage.TryGetProperty("input_tokens", out var it) && it.TryGetInt64(out var ic) && ic >= 0 ? ic : null;
                        long? outputCount = failedUsage.TryGetProperty("output_tokens", out var ot) && ot.TryGetInt64(out var oc) && oc >= 0 ? oc : null;
                        responseUsage = new(inputCount, outputCount, _webSearch ? null : 0);
                    }
                    var failure = FromResponseError(item);
                    throw new ProviderException("[providerStream] " + failure.Message, failure.StatusCode);
            }
            // Capture terminal usage before a progress callback can observe cancellation.
            // An event proves transport activity even when it contains no readable text;
            // only identity is exposed, while reasoning and raw provider payloads stay private.
            await ReportAsync(new("provider", ModelRequests, ResponseId: responseIdentity), cancellationToken);
            if (completed) break;
        }
        if (!completed) throw new ProviderException("[providerStream] The model stream ended before completion. No partial research was committed. Retry the job when ready.");
        // Prefer the canonical complete output over possibly partial deltas. Some
        // responses deliver their message only through item.done or text.done.
        // These are alternative representations of the same text, never append them.
        var items = finalItems is { Length: > 0 } ? finalItems : completedItems.ToArray();
        var answer = ExtractMessageText(items);
        if (string.IsNullOrWhiteSpace(answer)) answer = ExtractMessageText(completedItems);
        if (string.IsNullOrWhiteSpace(answer)) answer = string.Concat(completedText.Values);
        if (string.IsNullOrWhiteSpace(answer)) answer = text.ToString();
        if (answer.Length > 200_000) throw new ProviderException("[answerAssembly] The model answer exceeded the V0 size limit.");
        await PublishDraftAsync(answer, (-1, 0), append: false);
        searchUsageComplete &= responseSearchesKnown && searchMetadataComplete;
        return new(answer, responseId, items, responseUsage ?? new(), refused || ContainsRefusal(items) || ContainsRefusal(completedItems), webEvents);
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // The Agent Framework consumes the complete structured payload atomically. Human-facing
        // provisional text and activity stream through Progress while this request is running;
        // callers must never treat those draft events as validated research or a second answer.
        var response = await GetResponseAsync(messages, options, cancellationToken);
        yield return new ChatResponseUpdate(ChatRole.Assistant, response.Text);
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;
    public void Dispose() { }

    private bool CollectSources(JsonElement output, HashSet<string>? responseSearches = null)
    {
        var countingComplete = true;
        if (output.TryGetProperty("type", out var observedType) && observedType.GetString() == "web_search_call")
            countingComplete = output.TryGetProperty("id", out var observedId) && observedId.ValueKind == JsonValueKind.String
                && output.TryGetProperty("action", out var observedAction) && observedAction.TryGetProperty("type", out var observedActionType)
                && observedActionType.ValueKind == JsonValueKind.String;
        if (output.TryGetProperty("type", out var itemType) && itemType.GetString() == "web_search_call"
            && output.TryGetProperty("id", out var callId) && callId.ValueKind == JsonValueKind.String
            && output.TryGetProperty("action", out var searchAction) && searchAction.TryGetProperty("type", out var actionType) && actionType.GetString() == "search")
        { _searchCallIds.Add(callId.GetString()!); responseSearches?.Add(callId.GetString()!); }
        if (output.TryGetProperty("type", out var type) && type.GetString() == "web_search_call" &&
            output.TryGetProperty("action", out var action) && action.TryGetProperty("sources", out var sources) &&
            sources.ValueKind == JsonValueKind.Array)
        {
            foreach (var source in sources.EnumerateArray()) AddObservedSource(source);
        }
        if (output.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        {
            foreach (var part in content.EnumerateArray())
                if (part.TryGetProperty("annotations", out var annotations) && annotations.ValueKind == JsonValueKind.Array)
                    foreach (var annotation in annotations.EnumerateArray())
                        if (annotation.TryGetProperty("type", out var annotationType) && annotationType.GetString() == "url_citation")
                            AddObservedSource(annotation);
        }
        return countingComplete;
    }

    private void AddObservedSource(JsonElement source)
    {
        if (!source.TryGetProperty("url", out var urlElement) || urlElement.ValueKind != JsonValueKind.String) return;
        var url = urlElement.GetString()!;
        var normalized = NormalizeUrl(url);
        if (normalized is null || _observed.Count >= 100) return;
        var title = source.TryGetProperty("title", out var titleElement) && titleElement.ValueKind == JsonValueKind.String ? titleElement.GetString()! : "";
        if (!_observed.TryGetValue(normalized, out var old) || string.IsNullOrWhiteSpace(old.Title))
            _observed[normalized] = new(url, title);
    }

    public static string? NormalizeUrl(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http") ||
            string.IsNullOrWhiteSpace(uri.Host) || !string.IsNullOrEmpty(uri.UserInfo)) return null;
        var builder = new UriBuilder(uri) { Fragment = "" };
        return builder.Uri.AbsoluteUri.TrimEnd('/');
    }

    internal static async Task<ProviderException> ReadErrorAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (body.Length <= 64_000)
            {
                using var json = JsonDocument.Parse(body);
                return FromResponseError(json.RootElement, (int)response.StatusCode);
            }
        }
        catch (JsonException) { }
        return new ProviderException($"OpenAI returned HTTP {(int)response.StatusCode}. Check the selected provider, model, and account availability.", (int)response.StatusCode);
    }

    private static ProviderException FromResponseError(JsonElement root, int status = 502)
    {
        if (root.TryGetProperty("response", out var response)) root = response;
        if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object) root = error;
        var code = root.TryGetProperty("code", out var codeElement) && codeElement.ValueKind == JsonValueKind.String ? codeElement.GetString() : null;
        return code switch
        {
            "subscription_sharing_user_not_eligible" => new("This ChatGPT account or workspace is not eligible for plan usage in this app. Choose another supported account or configure the API provider.", 403),
            "subscription_sharing_usage_limit_exceeded" => new("The ChatGPT allowance for this app was reached. Check ChatGPT Settings → Usage. Research is paused; no API billing fallback was used.", 429),
            "subscription_sharing_usage_unavailable" => new("ChatGPT could not check the usage allowance. Try again later; no automatic paid retry was made.", 503),
            "subscription_sharing_unsupported_capability" => new("This model or account does not support a requested capability, such as web search or structured output. Choose a supported model.", 400),
            "subscription_sharing_route_not_supported" => new("ChatGPT plan usage is unavailable for this request route or registration. Reconnect or select another provider.", 403),
            "model_not_found" => new("The selected model is unavailable to this account. Choose an available model in Settings.", 400),
            "invalid_api_key" => new("The OpenAI credential was rejected. Reconnect ChatGPT or correct the server-side API key for the selected provider.", 401),
            "insufficient_quota" => new("The selected OpenAI API account has insufficient quota. Check its API billing; your ChatGPT subscription is a separate provider option.", 429),
            "rate_limit_exceeded" => new("The selected model's rate limit was reached. Wait before retrying this job.", 429),
            _ => new($"OpenAI could not complete the request{(status is >= 400 and <= 599 ? $" (HTTP {status})" : "")}. Check the model's web search and structured-output support, credentials, and account limits.", status)
        };
    }
}
