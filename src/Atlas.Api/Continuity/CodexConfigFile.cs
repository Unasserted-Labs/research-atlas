using System.Text;
using System.Text.Json;
using Tomlyn;
using Tomlyn.Model;
using Tomlyn.Parsing;

namespace Atlas.Api.Continuity;

/// <summary>The saved block is the ownership receipt. Never reserialize the user's configuration.</summary>
internal static class CodexConfigFile
{
    private const string Begin = "# >>> ATLAS ";
    private const string End = "# <<< ATLAS ";
    private const string CreatedFile = " (created file)";
    private const string CreatedFolder = " (created folder)";
    private const int MaxBytes = 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static AtlasProblem Edited() => AtlasProblem.Conflict(
        "The ATLAS section in .codex/config.toml has changed. Review and remove that section manually before retrying.");

    private static AtlasProblem Inaccessible() => AtlasProblem.Conflict(
        "Could not update .codex/config.toml. Check folder permissions, close any editor locking the file and retry.");

    internal static string Install(string root, string id, string body, string? priorBlock)
    {
        try { return Apply(root, id, body, priorBlock); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw Inaccessible(); }
    }

    private static string Apply(string root, string id, string body, string? priorBlock)
    {
        var folder = Folder(root);
        var file = Path.Join(folder, "config.toml");
        var before = Read(file);
        var text = before ?? "";
        var (outside, offset) = WithoutBlock(text, priorBlock);
        CheckConflicts(folder, outside);

        var newline = text.Contains("\r\n") ? "\r\n" : "\n";
        string prefix;
        if (offset >= 0)
        {
            // Keep the original separator and file ownership through a repair or application move.
            var old = priorBlock!;
            var bodyStart = old.IndexOf('\n', old.IndexOf(Begin, StringComparison.Ordinal));
            prefix = old[..(bodyStart + 1)];
        }
        else
        {
            var marker = before != null ? "" : Directory.Exists(folder) ? CreatedFile : CreatedFolder;
            var separator = text.Length == 0 || text.EndsWith('\n') || text == "\uFEFF" ? "" : newline;
            prefix = separator + Begin + id + marker + newline;
        }
        var block = prefix + body.Replace("\n", newline) + newline + End + id + newline;
        var after = offset < 0 ? text + block : text[..offset] + block + text[(offset + priorBlock!.Length)..];
        ValidateCombined(after);
        if (before != after) Write(root, file, before, after);
        return block;
    }

    internal static bool Matches(string root, string block)
    {
        try
        {
            var folder = Folder(root);
            var text = Read(Path.Join(folder, "config.toml"));
            if (text == null) return false;
            var (outside, offset) = WithoutBlock(text, block);
            if (offset < 0) return false;
            ValidateCombined(text);
            CheckConflicts(folder, outside);
            return true;
        }
        catch (Exception e) when (e is AtlasProblem or IOException or UnauthorizedAccessException) { return false; }
    }

    internal static void Remove(string root, string block)
    {
        try
        {
            // A user can remove a project binding after deleting or moving the local folder.
            try { _ = File.GetAttributes(root); }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return; }
            RemoveBlock(root, block);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw Inaccessible(); }
    }

    private static void RemoveBlock(string root, string block)
    {
        var folder = Folder(root);
        var file = Path.Join(folder, "config.toml");
        var before = Read(file);
        if (before == null) return;
        var (after, offset) = WithoutBlock(before, block);
        if (offset < 0) return;
        Parse(after);
        var header = block.TrimStart().Split('\n', 2)[0].TrimEnd();
        var createdFolder = header.EndsWith(CreatedFolder, StringComparison.Ordinal);
        var delete = after.Length == 0 && (createdFolder || header.EndsWith(CreatedFile, StringComparison.Ordinal));
        Write(root, file, before, delete ? null : after);
        if (delete && createdFolder)
        {
            // Nonrecursive. Never remove a user's other files, even if created during cleanup.
            try { Directory.Delete(folder); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    private static (string Outside, int Offset) WithoutBlock(string text, string? block)
    {
        var index = string.IsNullOrEmpty(block) ? -1 : text.IndexOf(block, StringComparison.Ordinal);
        var outside = text;
        if (index >= 0)
        {
            var following = text[(index + block!.Length)..];
            // A new key in the final ATLAS table cannot be detached safely.
            foreach (var line in following.AsSpan().EnumerateLines())
            {
                var value = line.TrimStart();
                if (value.IsEmpty || value[0] == '#') continue;
                if (value[0] != '[') throw Edited();
                break;
            }
            var separator = following.Length == 0 ? "" : block[..block.IndexOf(Begin, StringComparison.Ordinal)];
            outside = text[..index] + separator + following;
        }
        if (outside.Contains(Begin) || outside.Contains(End)) throw Edited();
        return (outside, index);
    }

    private static TomlTable Parse(string config)
    {
        try
        {
            var text = config.TrimStart('\uFEFF');
            // Deserializing directly into a dynamic table silently replaces duplicate keys.
            SyntaxParser.ParseStrict(text, validate: true);
            return TomlSerializer.Deserialize<TomlTable>(text) ?? new();
        }
        catch (TomlException) { throw AtlasProblem.Conflict("Check the TOML syntax and duplicate entries in .codex/config.toml."); }
    }

    private static bool HasServer(TomlTable config) =>
        config.TryGetValue("mcp_servers", out var servers) && servers is TomlTable table && table.ContainsKey("atlas_project");

    private static void ValidateCombined(string text)
    {
        if (Utf8.GetByteCount(text) > MaxBytes || !HasServer(Parse(text)))
            throw AtlasProblem.Conflict("Cannot safely merge ATLAS into .codex/config.toml.");
    }

    private static void CheckConflicts(string folder, string outside)
    {
        var config = Parse(outside);
        if (HasServer(config) || config.TryGetValue("hooks", out var hooks) && HasAtlas(hooks) ||
            config.TryGetValue("mcp_servers", out var servers) && HasAtlas(servers))
            throw AtlasProblem.Conflict("Remove the existing ATLAS server or hooks from .codex/config.toml before setup.");
        if (Read(Path.Join(folder, "hooks.json")) is not { } json) return;
        try
        {
            using var doc = JsonDocument.Parse(json.TrimStart('\uFEFF'));
            if (HasAtlas(doc.RootElement))
                throw AtlasProblem.Conflict("Remove duplicate ATLAS hooks from .codex/hooks.json before setup.");
        }
        catch (JsonException) { throw AtlasProblem.Conflict("Check the JSON syntax in .codex/hooks.json before setup."); }
    }

    private static bool HasAtlas(object? value) => value switch
    {
        string s => s.Contains("--codex-hook") || s.Contains("--project-mcp") || s == "atlas_project",
        TomlTable table => table.Values.Any(HasAtlas),
        System.Collections.IEnumerable items => items.Cast<object>().Any(HasAtlas),
        JsonElement { ValueKind: JsonValueKind.String } v => HasAtlas(v.GetString()),
        JsonElement { ValueKind: JsonValueKind.Array } a => a.EnumerateArray().Any(element => HasAtlas(element)),
        JsonElement { ValueKind: JsonValueKind.Object } o => o.EnumerateObject().Any(property => HasAtlas(property.Value)),
        _ => false
    };

    private static string Folder(string root)
    {
        root = GitBinding.ValidateRoot(root);
        var folder = Path.Join(root, ".codex");
        bool IsGlobal(string? location)
        {
            if (string.IsNullOrWhiteSpace(location)) return false;
            var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(location));
            return folder.Equals(path, StringComparison.OrdinalIgnoreCase) ||
                Directory.Exists(path) && folder.Equals(Directory.ResolveLinkTarget(path, true)?.FullName, StringComparison.OrdinalIgnoreCase);
        }
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (IsGlobal(Path.Join(home, ".codex")) || IsGlobal(Environment.GetEnvironmentVariable("CODEX_HOME")))
            throw AtlasProblem.Conflict("Choose a separate project folder. ATLAS cannot change global Codex settings.");
        try
        {
            if ((File.GetAttributes(folder) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw AtlasProblem.Conflict("The project’s .codex must be a local folder without links or junctions.");
        }
        catch (FileNotFoundException) { }
        return folder;
    }

    private static string? Read(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0 ||
                new FileInfo(path).Length > MaxBytes)
                throw AtlasProblem.Conflict("Codex configuration files must be regular local files up to 1 MiB without links.");
            return Utf8.GetString(File.ReadAllBytes(path));
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
        catch (DecoderFallbackException) { throw AtlasProblem.Conflict("Use UTF-8 for the project’s Codex configuration."); }
    }

    private static void Write(string root, string file, string? before, string? after)
    {
        var folder = Folder(root);
        var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            if (after != null)
            {
                Directory.CreateDirectory(folder);
                var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
                if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                using var stream = new FileStream(temp, options);
                stream.Write(Utf8.GetBytes(after));
                stream.Flush(true);
            }
            Folder(root);
            if (Read(file) != before) throw Edited();
            if (after == null) File.Delete(file);
            else if (before == null) File.Move(temp, file);
            else
            {
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temp, File.GetUnixFileMode(file));
                File.Replace(temp, file, null);
            }
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }
}
