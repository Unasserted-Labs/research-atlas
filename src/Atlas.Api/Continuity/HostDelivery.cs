using System.Text.Json;

namespace Atlas.Api.Continuity;

/// <summary>Best effort, short-lived delivery of gap markers. Never spool text, file paths or credentials.</summary>
internal sealed class HostDelivery(string token, string? retryDirectory)
{
    private const string Route = "agent/v1/project/host";
    private readonly string root = retryDirectory ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ATLAS", "expertise-hooks");

    public async Task<HostReply?> SendAsync(HttpClient client, HostEvent evt, CancellationToken ct)
    {
        var directory = Path.Combine(root, HostEvent.Key(token, evt.Cwd));
        // Reserve time to spool before the adapter's outer deadline.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // The first local request pays cold-start costs while the host is also launching MCP.
        timeout.CancelAfter(TimeSpan.FromSeconds(evt.Kind is "start" or "prompt" ? 3 : 1));
        HostReply? reply;
        try
        {
            using var response = await client.PostAsJsonAsync(Route, evt, timeout.Token);
            if ((int)response.StatusCode >= 500) { Save(directory, evt); return null; }
            if (!response.IsSuccessStatusCode) return null;
            reply = await response.Content.ReadFromJsonAsync<HostReply>(timeout.Token);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException)
        {
            Save(directory, evt);
            return null;
        }
        try
        {
            if (Directory.Exists(directory))
            {
                // Prioritize the live reply. A replay cannot request a continuation, even after a lost acknowledgement.
                timeout.CancelAfter(TimeSpan.FromMilliseconds(125));
                foreach (var path in Directory.EnumerateFiles(directory, "*.json").Take(4))
                {
                    if (File.GetLastWriteTimeUtc(path) < DateTime.UtcNow.AddDays(-1)) { File.Delete(path); continue; }
                    if (JsonSerializer.Deserialize<HostEvent>(File.ReadAllText(path)) is not { Replay: true } pending) continue;
                    using var result = await client.PostAsJsonAsync(Route, pending with { Cwd = evt.Cwd }, timeout.Token);
                    if ((int)result.StatusCode >= 500) break;
                    File.Delete(path);
                }
            }
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException or
            JsonException or UnauthorizedAccessException) { }
        return reply;
    }

    private static void Save(string directory, HostEvent evt)
    {
        Directory.CreateDirectory(directory);
        var marker = evt with { Cwd = "", Replay = true, Paths = null };
        AtlasData.WritePrivate(Path.Combine(directory, evt.EventId + ".json"), JsonSerializer.Serialize(marker));
        foreach (var path in Directory.EnumerateFiles(directory, "*.json").OrderByDescending(File.GetLastWriteTimeUtc).Skip(64))
            File.Delete(path);
    }
}
