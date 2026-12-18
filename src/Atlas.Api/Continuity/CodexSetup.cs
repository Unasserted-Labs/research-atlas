using System.Security.Cryptography;
using System.Text.Json;

namespace Atlas.Api.Continuity;

internal sealed record CodexStatus(bool Configured, bool Managed, string? Message = null, bool Tracked = false);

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
            try
            {
                var git = CodexExclusion.Find(entry.Project.Root, id, Path.Join(directory, id));
                if (git?.Tracked() == true)
                    return new(false, entry.CodexBlock != null, CodexExclusion.TrackedMessage, Tracked: true);
                if (entry.CodexBlock != null && git?.Ignored() == false)
                    return new(false, true, "Git can stage the local Codex settings. Reapply setup before committing.");
            }
            catch (AtlasProblem e) { return new(false, entry.CodexBlock != null, e.Message); }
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
            var git = CodexExclusion.Find(entry.Project.Root, id, Path.Join(directory, id));
            if (git?.Tracked() == true)
                return new(false, prior != null, CodexExclusion.TrackedMessage, Tracked: true);
            var added = git?.Protect() == true;
            string? block = null;
            try
            {
                block = CodexConfigFile.Install(entry.Project.Root, id, body, prior);
                if (!HasSession(id, url)) StartSession(id, url);
                if (block != prior)
                {
                    entries[index] = entry with { CodexBlock = block };
                    Save(entries);
                }
                return new(true, true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or AtlasProblem)
            {
                if (prior == null) EndSession(id);
                if (block != null && prior != block) CodexConfigFile.Remove(entry.Project.Root, block);
                if (added) git!.Remove();
                if (e is AtlasProblem) throw;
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
                var git = Directory.Exists(entry.Project.Root)
                    ? CodexExclusion.Find(entry.Project.Root, id, Path.Join(directory, id)) : null;
                if (git?.Tracked() != true) CodexConfigFile.Remove(entry.Project.Root, block);
                git?.Remove();
                entries[index] = entry with { CodexBlock = null };
                Save(entries);
            }
            EndSession(id);
            return new(false, false);
        }
    }
}
