using System.Security.Cryptography;
using System.Text.Json;

namespace Atlas.Api.Continuity;

/// <summary>Opaque IDs and a small lifecycle independent of a particular client or inference provider.</summary>
public sealed record HostEvent(string Client, string Kind, string Cwd, string SessionId, string? TurnId, string EventId,
    bool IsContinuation = false, bool Replay = false, string[]? Paths = null)
{
    internal static string Key(params string?[] fields) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(fields)))[..32];
}

public sealed record HostReply(string? Handle = null, bool Open = false, bool Writable = false, bool Continue = false);
public sealed record HookHealth(DateTime? LastEvent, DateTime? LastHint, DateTime? LastOpen, DateTime? LastCheckpoint,
    int Pending, int Replayed);

/// <summary>Serialized under ProjectRegistry.Access. Session state contains neither text nor paths.</summary>
internal sealed class HostPolicy(string directory)
{
    private sealed record SessionState(string? Turn = null, bool Pending = false, bool Ended = false, bool Continued = false,
        DateTime? Event = null, DateTime? Hint = null, DateTime? Open = null, DateTime? Checkpoint = null,
        int Gaps = 0, int Replayed = 0, string[]? Seen = null, string[]? Covered = null);

    private string Scope(Project project) => Path.Combine(directory, "hooks", HostEvent.Key(project.Id, project.Root,
        project.GrantVersion.ToString(System.Globalization.CultureInfo.InvariantCulture), project.Branch, project.Pin,
        project.Writable.ToString()));
    private static SessionState Read(string path) => JsonSerializer.Deserialize<SessionState>(File.ReadAllText(path))
        ?? throw new InvalidDataException("Missing ATLAS session state.");

    private static void Write(string path, SessionState state)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        AtlasData.WritePrivate(path, JsonSerializer.Serialize(state));
    }

    private string Resolve(string handle, Project project)
    {
        if (!ProjectTransport.ValidHandle(handle)) throw AtlasProblem.Invalid("Invalid session handle.");
        var path = Path.Combine(Scope(project), handle + ".json");
        if (!File.Exists(path)) throw AtlasProblem.Invalid("Expired session handle. Reopen the project.");
        return path;
    }

    public string? Session(string? handle, Project project)
    {
        if (handle is null) return null;
        _ = Resolve(handle, project);
        return handle;
    }

    public void Fetched(string? handle, Project project)
    {
        if (handle is null) return;
        var path = Resolve(handle, project);
        Write(path, Read(path) with { Open = DateTime.UtcNow });
    }

    public void Cover(string? handle, Project project, string retryKey, bool noChange)
    {
        if (handle is null) return;
        var path = Resolve(handle, project);
        var state = Read(path);
        var key = HostEvent.Key(retryKey);
        if (state.Covered?.Contains(key) == true) return;
        Write(path, state with { Pending = false, Checkpoint = noChange ? state.Checkpoint : DateTime.UtcNow, Covered = [..state.Covered ?? [], key] });
    }

    public HookHealth Health(Project project)
    {
        var path = Scope(project);
        SessionState[] states = Directory.Exists(path) ? Directory.GetFiles(path, "*.json").Select(Read).ToArray() : [];
        return new(states.Max(x => x.Event), states.Max(x => x.Hint), states.Max(x => x.Open),
            states.Max(x => x.Checkpoint), states.Count(x => x.Pending) + states.Sum(x => x.Gaps), states.Sum(x => x.Replayed));
    }

    public HostReply Apply(HostEvent input, Project project)
    {
        if (input.Kind is not ("start" or "prompt" or "edit" or "stop" or "interrupt") ||
            string.IsNullOrWhiteSpace(input.Client) || input.Client.Length > 80 ||
            string.IsNullOrWhiteSpace(input.EventId) || input.EventId.Length > 160 ||
            string.IsNullOrWhiteSpace(input.SessionId) || input.SessionId.Length > 160 ||
            (input.Kind != "start" && string.IsNullOrWhiteSpace(input.TurnId)) || input.TurnId?.Length > 160)
            throw AtlasProblem.Invalid("Invalid client event.");
        var handle = HostEvent.Key(Scope(project), input.Client, input.SessionId);
        var path = Path.Combine(Scope(project), handle + ".json");
        var state = File.Exists(path) ? Read(path) : new SessionState();
        var turn = HostEvent.Key(input.TurnId);
        var id = HostEvent.Key(input.Kind, turn, input.EventId);
        var writable = project.Writable && project.Pin is null;
        var now = DateTime.UtcNow;

        // Session resume and context compaction can repeat without a new turn ID.
        if (input.Kind != "start" && state.Seen?.Contains(id) == true) return new();
        state = state with { Event = now, Seen = [..(state.Seen ?? []).TakeLast(255), id] };
        if (input.Replay)
        {
            // Late metadata reports a gap. Never fabricate old content, disturb a newer turn or trigger host actions.
            Write(path, state with { Replayed = state.Replayed + 1, Gaps = state.Gaps + (input.Kind == "edit" ? 1 : 0) });
            return new();
        }

        var hint = input.Kind == "start" || input.Kind == "prompt" && !input.IsContinuation && state.Open is null;
        if (hint) state = state with { Hint = now };
        var resume = false;
        if (input.Kind == "prompt" && !input.IsContinuation && turn != state.Turn)
            state = state with { Turn = turn, Ended = false, Continued = false, Pending = false,
                Gaps = state.Gaps + (state.Pending ? 1 : 0) };
        if (turn == state.Turn && !state.Ended)
        {
            switch (input.Kind)
            {
                case "edit" when writable:
                    state = state with { Pending = true };
                    break;
                case "interrupt":
                    state = state with { Ended = true };
                    break;
                case "stop":
                    // Avoid paid continuations without evidence that MCP actually worked in this session.
                    resume = writable && project.AutoContinue && state.Open is not null && state.Pending &&
                        !state.Continued && !input.IsContinuation;
                    state = state with { Ended = true, Continued = resume };
                    break;
            }
        }
        // Persist first. A duplicate Stop, a lost response or a restart can never trigger a second continuation.
        Write(path, state);
        return hint || resume ? new(handle, hint, writable, resume) : new();
    }
}
