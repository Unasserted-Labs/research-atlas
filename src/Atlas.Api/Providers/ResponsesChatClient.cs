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
    public ResearchUsage Usage => new(_inputTokens, _outputTokens, !_webSearch ? 0 : _searchCallIds.Count > 0 ? _searchCallIds.Count : null);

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

    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _sessionCancellation);
        cancellationToken = linked.Token;
        cancellationToken.ThrowIfCancellationRequested();
        var messageList = messages.ToList();
        var instructions = string.Join("\n\n", new[] { options?.Instructions }
            .Concat(messageList.Where(x => x.Role == ChatRole.System || x.Role.Value == "developer").Select(x => x.Text))
            .Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal));
        var input = messageList.Where(x => x.Role == ChatRole.User || x.Role == ChatRole.Assistant)
            .Select(x => new { role = x.Role == ChatRole.Assistant ? "assistant" : "user", content = x.Text }).ToArray();
        if (input.Length == 0) throw new ProviderException("The model request contains no user context.", 400);
        var body = new Dictionary<string, object>
        {
            ["model"] = _model, ["instructions"] = instructions, ["input"] = input,
            ["store"] = false, ["stream"] = true,
            ["text"] = new { format = new { type = "json_schema", name = _webSearch ? "research_result" : "scoped_answer", strict = true, schema = _schema } }
        };
        if (_webSearch)
        {
            body["tools"] = new[] { new { type = "web_search", search_context_size = "medium" } };
            body["tool_choice"] = "required";
            body["include"] = new[] { "web_search_call.action.sources" };
        }
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/responses");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await _credential(cancellationToken));
        request.Content = JsonContent.Create(body);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode) throw await ReadErrorAsync(response, cancellationToken);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream);
        var text = new StringBuilder();
        var eventData = new StringBuilder();
        var completed = false;
        var eventCount = 0;
        var totalBytes = 0;
        string? responseId = null;
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            totalBytes += line.Length;
            if (totalBytes > 8_000_000 || eventData.Length > 2_000_000)
                throw new ProviderException("The model response exceeded V0's bounded response size. Narrow the topic and retry.");
            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                if (eventData.Length > 0) eventData.Append('\n');
                eventData.Append(line.AsSpan(5).TrimStart());
                continue;
            }
            if (line.Length != 0 || eventData.Length == 0) continue;
            if (++eventCount > 30_000) throw new ProviderException("The model returned too many events. Narrow the topic and retry.");
            var payload = eventData.ToString();
            eventData.Clear();
            if (payload == "[DONE]") continue;
            using var eventJson = JsonDocument.Parse(payload);
            var item = eventJson.RootElement;
            if (!item.TryGetProperty("type", out var type)) continue;
            switch (type.GetString())
            {
                case "response.output_text.delta":
                    if (item.TryGetProperty("delta", out var delta)) text.Append(delta.GetString());
                    if (text.Length > 200_000) throw new ProviderException("The model answer exceeded the V0 size limit.");
                    break;
                case "response.output_item.done":
                    if (item.TryGetProperty("item", out var completedItem)) CollectSources(completedItem);
                    break;
                case "response.completed":
                    if (item.TryGetProperty("response", out var finalResponse))
                    {
                        if (finalResponse.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                        {
                            if (usage.TryGetProperty("input_tokens", out var inputTokens) && inputTokens.TryGetInt64(out var inputCount) && inputCount >= 0) _inputTokens = inputCount;
                            if (usage.TryGetProperty("output_tokens", out var outputTokens) && outputTokens.TryGetInt64(out var outputCount) && outputCount >= 0) _outputTokens = outputCount;
                        }
                        if (finalResponse.TryGetProperty("id", out var id)) responseId = id.GetString();
                        if (finalResponse.TryGetProperty("output", out var output) && output.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var outputItem in output.EnumerateArray()) CollectSources(outputItem);
                            if (text.Length == 0)
                            {
                                foreach (var outputItem in output.EnumerateArray())
                                    if (outputItem.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
                                        foreach (var part in content.EnumerateArray())
                                            if (part.TryGetProperty("type", out var partType) && partType.GetString() == "output_text" && part.TryGetProperty("text", out var finalText))
                                                text.Append(finalText.GetString());
                            }
                        }
                    }
                    completed = true;
                    break;
                case "response.failed":
                case "response.incomplete":
                case "error":
                    throw FromResponseError(item);
            }
            if (completed) break;
        }
        if (!completed) throw new ProviderException("The model stream ended before completion. No partial research was committed. Retry the job when ready.");
        if (string.IsNullOrWhiteSpace(text.ToString()))
            throw new ProviderException("The model completed without a usable answer. No research findings were stored.");
        return new ChatResponse(new ChatMessage(ChatRole.Assistant, text.ToString()))
        { ResponseId = responseId, ModelId = _model };
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // Research commits are atomic: expose text only after the provider's terminal success event.
        var response = await GetResponseAsync(messages, options, cancellationToken);
        yield return new ChatResponseUpdate(ChatRole.Assistant, response.Text);
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;
    public void Dispose() { }

    private void CollectSources(JsonElement output)
    {
        if (output.TryGetProperty("type", out var itemType) && itemType.GetString() == "web_search_call"
            && output.TryGetProperty("id", out var callId) && callId.ValueKind == JsonValueKind.String
            && output.TryGetProperty("action", out var searchAction) && searchAction.TryGetProperty("type", out var actionType) && actionType.GetString() == "search")
            _searchCallIds.Add(callId.GetString()!);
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
