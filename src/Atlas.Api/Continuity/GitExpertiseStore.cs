using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Atlas.Api.Continuity;

/// <summary>All Git writes target a managed bare repo. Never use a checkout, shared index or user's Git identity.</summary>
internal sealed class GitExpertiseStore(string path)
{
    private const string Zero = "0000000000000000000000000000000000000000";
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly JsonSerializerOptions Pretty = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private const int MaxBytes = 32 * 1024 * 1024;
    internal const string Empty = "empty";
    internal static bool IsOid(string s) => s is { Length: 40 } && s.All(char.IsAsciiHexDigitLower);

    private string Run(string? input, params string[] args)
    {
        var start = new ProcessStartInfo(GitRuntime.Executable)
        {
            WorkingDirectory = path, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = Utf8, StandardOutputEncoding = Utf8
        };
        foreach (var key in start.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)
            || k.StartsWith("ATLAS_", StringComparison.OrdinalIgnoreCase)).ToArray()) start.Environment.Remove(key);
        GitRuntime.Configure(start);
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        start.Environment["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.Environment["GIT_ALLOW_PROTOCOL"] = "file";
        start.Environment["GIT_NO_REPLACE_OBJECTS"] = "1";
        start.Environment["GIT_DIR"] = path;
        foreach (var arg in new[] { "-c", "user.name=ATLAS", "-c", "user.email=atlas@localhost",
            "-c", "core.hooksPath=" + Path.Join(path, "disabled-hooks"), "-c", "gc.auto=0" }.Concat(args))
            start.ArgumentList.Add(arg);
        try
        {
            using var process = Process.Start(start)!;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var stop = timeout.Token.Register(() =>
            {
                try { process.Kill(true); } catch (InvalidOperationException) { }
            });
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (input != null) process.StandardInput.Write(input);
            process.StandardInput.Close();
            process.WaitForExit();
            var output = stdout.GetAwaiter().GetResult();
            _ = stderr.GetAwaiter().GetResult();
            if (process.ExitCode != 0)
                throw AtlasProblem.Conflict($"Expertise Git {args[0]} failed. Check the local repository and refresh the checkpoint.");
            return output;
        }
        catch (Win32Exception) { throw AtlasProblem.Invalid(GitRuntime.Unavailable); }
    }

    public void Initialize()
    {
        Directory.CreateDirectory(path);
        if (!File.Exists(Path.Join(path, "HEAD")))
            Run(null, "init", "--bare", "--initial-branch=main", "--template=", "--object-format=sha1");
    }

    public Dictionary<string,string> Branches()
    {
        Initialize();
        var refs = Run(null, "for-each-ref", "--format=%(refname:strip=2) %(objectname)", "refs/heads/")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(x => x.TrimEnd().Split(' '))
            .ToDictionary(x => x[0], x => x[1]);
        refs.TryAdd("main", Empty);
        return refs;
    }

    // Copy committed objects, never the donor's configuration, hooks, working files or remotes.
    public void Fetch(string clonePath)
    {
        Initialize();
        Run(null, "fetch", "--no-tags", "--no-recurse-submodules", "--no-write-fetch-head", "--",
            clonePath, "refs/heads/*:refs/heads/*");
    }

    public string[] History(string head, int offset, int count) => head == Empty ? [] :
        Run(null, "rev-list", $"--skip={offset}", $"--max-count={count}", "--parents", head)
            .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    public bool Contains(string head, string id) => head == id || (head != Empty && IsOid(id)
        && Run(null, "rev-list", head).Split('\n', StringSplitOptions.TrimEntries).Contains(id));

    public void Publish(string branch, string head, string next) =>
        Run(null, "update-ref", "refs/heads/" + branch, next, head == Empty ? Zero : head);

    public T Metadata<T>(string head) => LibraryText.Decode<T>(Run(null, "cat-file", "blob", head + ":checkpoint.json"));

    internal sealed record Entry(string Oid, string Content);
    public Dictionary<string,Entry> Read(string head)
    {
        if (head == Empty) return [];
        var files = new Dictionary<string,string>();
        long size = 0;
        foreach (var line in Run(null, "ls-tree", "-rl", head).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts is not ["100644", "blob", var oid, var length, var name] || !IsOid(oid)
                || !long.TryParse(length, out var bytes) || bytes < 1 || (size += bytes) > MaxBytes
                || !files.TryAdd(name, oid)) throw AtlasProblem.Invalid("Invalid or oversized expertise tree.");
        }
        if (!files.ContainsKey("checkpoint.json")) throw AtlasProblem.Invalid("Missing expertise checkpoint.");
        var data = Utf8.GetBytes(Run(string.Join('\n', files.Values) + "\n", "cat-file", "--batch"));
        var result = new Dictionary<string,Entry>();
        var pos = 0;
        foreach (var (name, oid) in files)
        {
            int end = Array.IndexOf(data, (byte)'\n', pos);
            if (end < 0 || Utf8.GetString(data, pos, end - pos).Split(' ') is not [var actual, "blob", var len]
                || actual != oid || !int.TryParse(len, out var count) || count > data.Length - end - 2)
                throw AtlasProblem.Invalid("Incomplete expertise repository.");
            result[name] = new(oid, Utf8.GetString(data, end + 1, count));
            pos = end + count + 2;
        }
        return result;
    }

    public string Write(string head, string summary, Dictionary<string,Entry> previous,
        IEnumerable<(string Path, object Value)> files)
    {
        var groups = new Dictionary<string, StringBuilder>();
        var tree = new StringBuilder();
        int size = 0;
        foreach (var (name, value) in files)
        {
            var json = JsonSerializer.Serialize(value, Pretty) + "\n";
            if ((size += Utf8.GetByteCount(json)) > MaxBytes)
                throw AtlasProblem.Invalid("Expertise snapshot exceeds 32 MiB.");
            var id = previous.TryGetValue(name, out var entry) && entry.Content == json
                ? entry.Oid : Run(json, "hash-object", "-w", "--stdin").Trim();
            var pieces = name.Split('/');
            if (pieces.Length > 1) groups.TryAdd(pieces[0], new());
            (pieces.Length == 1 ? tree : groups[pieces[0]]).Append($"100644 blob {id}\t{pieces[^1]}\n");
        }
        foreach (var (folder, entries) in groups)
            tree.Append($"040000 tree {Run(entries.ToString(), "mktree").Trim()}\t{folder}\n");
        var root = Run(tree.ToString(), "mktree").Trim();
        return head == Empty ? Run(summary + "\n", "commit-tree", root).Trim()
            : Run(summary + "\n", "commit-tree", root, "-p", head).Trim();
    }
}
