using System.Security.Cryptography;
using System.Text.Json;

namespace Atlas.Api.Continuity;

internal sealed record CodexStatus(bool Configured, bool Managed, string? Message = null);

public sealed partial class ProjectRegistry
{
    // Separate from manual tokens. Only this running listener accepts these credentials.
    private readonly Dictionary<string, byte[]> desktopGrants = [];
    private string SessionPath(string id) => Path.Combine(directory, id, CodexSession.FileName);

    private void StartSession(string id, string url)
    {
        var session = new CodexSession(url, Token());
        Directory.CreateDirectory(Path.Combine(directory, id));
        AtlasData.WritePrivate(SessionPath(id), JsonSerializer.Serialize(session));
        desktopGrants[id] = Hash(session.Token);
    }

    private bool HasSession(string id, string url)
    {
        if (!desktopGrants.TryGetValue(id, out var digest)) return false;
        try
        {
            var active = CodexSession.Read(SessionPath(id));
            return active.Url == url && CryptographicOperations.FixedTimeEquals(digest, Hash(active.Token));
        }
        catch (ArgumentException) { return false; }
    }

    private void EndSession(string id)
    {
        desktopGrants.Remove(id);
        try { File.Delete(SessionPath(id)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // Already revoked.
    }

    internal void StartCodexSessions(string url)
    {
        lock (gate)
        {
            foreach (var entry in Load().Where(e => e.CodexBlock != null))
            {
                try { StartSession(entry.Project.Id, url); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // Offer repair per project.
            }
        }
    }

    internal void EndCodexSessions()
    {
        lock (gate)
            foreach (var id in desktopGrants.Keys.ToArray()) EndSession(id);
    }

    private static int Find(Entry[] entries, string id)
    {
        var index = Array.FindIndex(entries, entry => entry.Project.Id == id);
        return index < 0 ? throw AtlasProblem.NotFound("Project") : index;
    }

    internal CodexStatus Codex(string id, string url)
    {
        lock (gate)
        {
            var entries = Load();
            var entry = entries[Find(entries, id)];
            if (entry.CodexBlock is not { } block) return new(false, false);
            if (!CodexConfigFile.Matches(entry.Project.Root, block))
                return new(false, true, "The project configuration is missing or has changed. Check .codex/config.toml and retry setup.");
            if (!block.ReplaceLineEndings("\n").Contains(CodexConnection.Render(SessionPath(id)), StringComparison.Ordinal))
                return new(false, true, "ATLAS has moved. Update the commands, then review the changed hooks in Codex.");
            if (!HasSession(id, url)) return new(false, true, "The local connection is unavailable. Try setup again.");
            return new(true, true);
        }
    }

    internal CodexStatus InstallCodex(string id, string url)
    {
        lock (gate)
        {
            var entries = Load();
            var index = Find(entries, id);
            var entry = entries[index];
            var body = CodexConnection.Render(SessionPath(id));
            var prior = entry.CodexBlock;
            var block = CodexConfigFile.Install(entry.Project.Root, id, body, prior);
            try
            {
                if (!HasSession(id, url)) StartSession(id, url);
                if (block != prior)
                {
                    entries[index] = entry with { CodexBlock = block };
                    Save(entries);
                }
                return new(true, true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (prior == null) EndSession(id);
                if (prior != block) CodexConfigFile.Remove(entry.Project.Root, block);
                throw AtlasProblem.Conflict("Could not save the local Codex connection. Check ATLAS data folder permissions.");
            }
        }
    }

    internal CodexStatus RemoveCodex(string id)
    {
        lock (gate)
        {
            var entries = Load();
            var index = Find(entries, id);
            var entry = entries[index];
            if (entry.CodexBlock is { } block)
            {
                CodexConfigFile.Remove(entry.Project.Root, block);
                entries[index] = entry with { CodexBlock = null };
                Save(entries);
            }
            EndSession(id);
            return new(false, false);
        }
    }
}
