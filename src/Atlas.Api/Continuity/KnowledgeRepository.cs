using System.Text.Json;
using static Atlas.Api.Continuity.GitExpertiseStore;

namespace Atlas.Api.Continuity;

public sealed record KnowledgeChange(string Specialist, string Kind, string Text, string? Basis = null,
    string? Limitations = null, string[]? Sources = null, string? Supersedes = null, string[]? Aliases = null,
    string[]? Paths = null, string? Description = null, string? Parent = null, string? RenameTo = null,
    string? AppliesWhen = null, string? Check = null, string? LinkId = null);
public sealed record CheckpointRequest(string ExpectedHead, string RetryKey, string? Summary = null,
    KnowledgeChange[]? Changes = null, bool NoChange = false, string? Handle = null);
public sealed record CheckpointResult(string Head, bool NoChange);
public sealed record KnowledgeRecord(string Id, string Specialist, string Kind, string Text,
    string? Basis, string? Limitations, string[] Sources, string? Supersedes, DateTime Created, bool Active,
    string Author, string? Revision, string? AppliesWhen, string? Check, bool? Dirty,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string[]? MissingSources = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] bool? SourceChanged = null);
public sealed record KnowledgeTopic(string Name, string Description, string[] Aliases, string[] Paths,
    string? Parent, string Revision, int Count, string Id);
public sealed record KnowledgeCommit(string Id, string[] Parents, DateTime Created, string Author, string Summary, GitState Git);

internal sealed partial class KnowledgeRepository
{
    private sealed record Receipt(string Fingerprint, CheckpointResult Result);
    private sealed record Checkpoint(int Format, DateTime Created, string Author, string Summary, GitState Git);
    private sealed record Topic(string Id, string Name, string Description, string[] Aliases,
        string[] Paths, string? ParentId, string[] Records);
    private sealed record Snapshot(Checkpoint Info, Dictionary<string,Topic> Topics,
        Dictionary<string,KnowledgeRecord> Lessons, Dictionary<string,Entry> Files);
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private readonly string directory;
    private readonly string project;
    private readonly GitExpertiseStore gitStore;
    public string RepositoryPath { get; }

    public KnowledgeRepository(string directory, string projectId)
    {
        this.directory = directory;
        project = projectId;
        RepositoryPath = Path.Combine(directory, "expertise.git");
        gitStore = new(RepositoryPath);
    }

    private FileStream Lease()
    {
        Directory.CreateDirectory(directory);
        try { return File.Open(Path.Combine(directory, "publish.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { throw AtlasProblem.Conflict("Publication in progress. Retry with the same key."); }
    }

    public void Initialize() => gitStore.Initialize();
    public Dictionary<string,string> Branches() => gitStore.Branches();
    public string Head(string branch) => Branches().GetValueOrDefault(branch) ?? throw AtlasProblem.NotFound("Branch");

    public void Import(string clonePath)
    {
        using var lease = Lease();
        if (Branches().Values.Any(b => b != Empty)) throw AtlasProblem.Conflict("Use a fresh project for import.");
        gitStore.Fetch(clonePath);
        if (Head("main") == Empty) throw AtlasProblem.Invalid("Choose an ATLAS repository with a main checkpoint.");
        foreach (var (name, id) in Branches())
        {
            BranchName(name);
            _ = At(id);
        }
    }

    private Snapshot At(string head)
    {
        if (head == Empty) return new(new(1, DateTime.UnixEpoch, "", "", new(null,null,null)), [], [], []);
        var files = gitStore.Read(head);
        try
        {
            var snapshot = new Snapshot(LibraryText.Decode<Checkpoint>(files["checkpoint.json"].Content), [], [], files);
            if (snapshot.Info.Format != 1 || snapshot.Info.Git == null || snapshot.Info.Summary == null)
                throw AtlasProblem.Invalid("Unsupported expertise checkpoint.");
            foreach (var (name, entry) in files)
            {
                if (name == "checkpoint.json") continue;
                if (name.StartsWith("specialists/", StringComparison.Ordinal))
                {
                    var t = LibraryText.Decode<Topic>(entry.Content);
                    if (!Guid.TryParseExact(t.Id, "N", out _) || name != $"specialists/{t.Id}.json"
                        || t.Records == null || t.Paths == null || t.Aliases == null || t.Description == null
                        || t.Records.Concat(t.Paths).Concat(t.Aliases).Any(string.IsNullOrWhiteSpace))
                        throw AtlasProblem.Invalid("Invalid specialist.");
                    Label(t.Name);
                    snapshot.Topics.Add(t.Id, t);
                }
                else
                {
                    var lesson = LibraryText.Decode<KnowledgeRecord>(entry.Content);
                    if (!Guid.TryParseExact(lesson.Id, "N", out _) || name != $"lessons/{lesson.Id}.json"
                        || lesson.Text == null || lesson.Kind == null || lesson.Sources == null || lesson.Sources.Any(string.IsNullOrWhiteSpace))
                        throw AtlasProblem.Invalid("Invalid lesson.");
                    snapshot.Lessons.Add(lesson.Id, lesson);
                }
            }
            Validate(snapshot);
            return snapshot;
        }
        catch (Exception e) when (e is JsonException or InvalidDataException or ArgumentException)
        {
            throw AtlasProblem.Invalid("Invalid expertise files. Choose a repository produced by ATLAS.");
        }
    }

    public string Resolve(string? pin, string? ceiling = null)
    {
        if (pin is null) return ceiling ?? throw AtlasProblem.Invalid("Specify a checkpoint.");
        if (pin == Empty || pin == ceiling) return pin;
        IEnumerable<string> roots = ceiling == null ? Branches().Values : [ceiling];
        return roots.Any(h => gitStore.Contains(h, pin)) ? pin : throw AtlasProblem.NotFound("Checkpoint");
    }

    private static string BranchName(string name)
    {
        name = Label(name);
        if (name.Length > 80 || !char.IsAsciiLetterOrDigit(name[0]) ||
            name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')) || Names.Equals(name, "HEAD"))
            throw AtlasProblem.Invalid("Use a short branch name starting with a letter or number, with hyphens or underscores.");
        return name;
    }

    public void Fork(string name, string pin)
    {
        using var lease = Lease();
        name = BranchName(name);
        if (Branches().Keys.Contains(name, Names)) throw AtlasProblem.Conflict("Branch name already exists.");
        if (string.IsNullOrEmpty(pin) || pin == Empty) throw AtlasProblem.Invalid("Save a checkpoint before forking.");
        gitStore.Publish(name, Empty, Resolve(pin));
    }

    private static string Label(string value)
    {
        value = LibraryText.Required(value, 100);
        if (value.Any(char.IsControl)) throw AtlasProblem.Invalid("Use a single line for names.");
        return value;
    }
    private static string? Optional(string? value) => string.IsNullOrWhiteSpace(value) ? null : LibraryText.Required(value, 1000);
    private static string[] Terms(string[]? terms, int max, int length)
    {
        if (terms == null) return [];
        if (terms.Length > max) throw AtlasProblem.Invalid($"Specify at most {max} values.");
        return terms.Select(x => LibraryText.Required(x, length)).Distinct(Names).ToArray();
    }
    private static void Validate(Snapshot snapshot)
    {
        var topics = snapshot.Topics;
        if (topics.Values.Select(t => t.Name).Distinct(Names).Count() != topics.Count)
            throw AtlasProblem.Conflict("Duplicate specialist name.");
        foreach (var t in topics.Values)
        {
            var visited = new HashSet<string> { t.Id };
            for (var id = t.ParentId; id != null; id = topics[id].ParentId)
                if (!topics.ContainsKey(id) || !visited.Add(id))
                    throw AtlasProblem.Invalid("A parent must be present and cannot create a cycle.");
            if (t.Records.Distinct().Count() != t.Records.Length || t.Records.Any(id => !snapshot.Lessons.ContainsKey(id)))
                throw AtlasProblem.Invalid("Invalid lesson reference.");
        }
        var visitedLessons = new HashSet<string>();
        var replacements = new Dictionary<string,string>();
        foreach (var lesson in snapshot.Lessons.Values)
        {
            if (lesson.Supersedes != null && !replacements.TryAdd(lesson.Supersedes, lesson.Id))
                throw AtlasProblem.Invalid("Conflicting corrections.");
            var path = new HashSet<string>();
            for (var current = lesson.Id; current != null && !visitedLessons.Contains(current); current = snapshot.Lessons[current].Supersedes)
                if (!path.Add(current) || !snapshot.Lessons.ContainsKey(current))
                    throw AtlasProblem.Invalid("Missing or cyclic correction.");
            visitedLessons.UnionWith(path);
        }

        // Reachability alone doesn't ensure every linked view follows the same correction.
        // Reject incomplete imports before a stale lesson can appear active in one domain.
        var linked = new HashSet<string>();
        foreach (var topic in topics.Values)
        {
            var ids = topic.Records.ToHashSet();
            if (ids.Any(id => replacements.TryGetValue(id, out var next) && !ids.Contains(next)))
                throw AtlasProblem.Invalid("A shared lesson is missing its correction.");
            linked.UnionWith(ids);
        }
        if (linked.Count != snapshot.Lessons.Count)
            throw AtlasProblem.Invalid("Every lesson must belong to a specialist.");
    }

    private static string[] References(string[]? terms, int max, int length)
    {
        var items = Terms(terms, max, length);
        if (items.Any(t => t.StartsWith('/') || t.StartsWith('\\') || (t.Length >= 2 && t[1] == ':')
            || t.StartsWith("file:", StringComparison.OrdinalIgnoreCase) || t.Replace('\\', '/').Split('/').Contains("..")))
            throw AtlasProblem.Invalid("Use relative project paths or public URLs for evidence.");
        return items;
    }

    private static void Apply(Snapshot snapshot, KnowledgeChange c, Checkpoint info)
    {
        var topics = snapshot.Topics;
        Topic? Find(string label) => topics.Values.SingleOrDefault(t => Names.Equals(label, t.Name));
        foreach (var value in new[] { c.Specialist, c.Text, c.Basis, c.Limitations, c.Description, c.RenameTo,
            c.AppliesWhen, c.Check }.Concat(c.Aliases ?? [])) LibraryText.CheckPortable(value);
        var name = Label(c.Specialist);
        var topic = Find(name) ?? new Topic(Guid.NewGuid().ToString("N"), name, "", [], [], null, []);
        if (c.Parent != null)
            topic = topic with { ParentId = c.Parent == "" ? null : Find(Label(c.Parent))?.Id
                ?? throw AtlasProblem.NotFound("Parent specialist") };
        if (c.RenameTo != null && Find(Label(c.RenameTo)) is { } existing && existing.Id != topic.Id)
            throw AtlasProblem.Conflict("Specialist already exists.");
        var replaced = snapshot.Lessons.Values.Select(r => r.Supersedes).OfType<string>().ToHashSet();
        string id;
        if (c.Kind == "link")
        {
            if (c.LinkId == null || !snapshot.Lessons.ContainsKey(c.LinkId) || replaced.Contains(c.LinkId)
                || topic.Records.Contains(c.LinkId) || c.Supersedes != null || !string.IsNullOrWhiteSpace(c.Text))
                throw AtlasProblem.Invalid("Link one active, unlinked lesson ID without adding text.");
            id = c.LinkId;
        }
        else
        {
            if (c.LinkId != null || c.Kind is not ("requirement" or "decision" or "hypothesis" or "failure"
                or "measurement" or "procedure" or "question" or "discovery" or "correction"))
                throw AtlasProblem.Invalid("Unknown lesson kind or unexpected link.");
            if (c.Kind == "correction" && c.Supersedes == null)
                throw AtlasProblem.Invalid("A correction must reference the lesson it supersedes.");
            if (c.Supersedes != null && (!topic.Records.Contains(c.Supersedes) || replaced.Contains(c.Supersedes)))
                throw AtlasProblem.Conflict("Only an active lesson in this specialist may be superseded.");
            id = Guid.NewGuid().ToString("N");
            snapshot.Lessons.Add(id, new(id, name, c.Kind, LibraryText.Required(c.Text, 32000), Optional(c.Basis),
                Optional(c.Limitations), References(c.Sources, 128, 512), c.Supersedes, info.Created, true,
                info.Author, info.Git.Revision, Optional(c.AppliesWhen), Optional(c.Check), info.Git.Dirty));
            // Every specialist that shares this lesson follows its correction at the new pin.
            if (c.Supersedes != null)
                foreach (var other in topics.Values.Where(t => t.Id != topic.Id && t.Records.Contains(c.Supersedes)).ToArray())
                    topics[other.Id] = other with { Records = [..other.Records, id] };
        }
        topics[topic.Id] = topic with
        {
            Name = c.RenameTo == null ? topic.Name : Label(c.RenameTo),
            Description = c.Description == null ? topic.Description : Optional(c.Description) ?? "",
            Aliases = c.Aliases == null ? topic.Aliases : Terms(c.Aliases, 20, 100),
            Paths = c.Paths == null ? topic.Paths : References(c.Paths, 32, 300),
            Records = [..topic.Records, id]
        };
    }

    private static IEnumerable<(string Path, object Value)> Files(Snapshot snapshot)
    {
        yield return ("checkpoint.json", snapshot.Info);
        foreach (var topic in snapshot.Topics.Values) yield return ($"specialists/{topic.Id}.json", topic);
        foreach (var lesson in snapshot.Lessons.Values) yield return ($"lessons/{lesson.Id}.json", lesson);
    }

    public CheckpointResult Commit(string branch, string author, GitState git, CheckpointRequest request)
    {
        var changes = request.Changes ?? [];
        if (changes.Length > 32 || request.NoChange != (changes.Length == 0) || changes.Any(c => c == null))
            throw AtlasProblem.Invalid("Supply changes or acknowledge noChange, exclusively.");
        using var lease = Lease();
        var head = Head(branch);
        var key = LibraryText.Hash(LibraryText.Encode(new { project, branch, author, key = LibraryText.Required(request.RetryKey, 160) }));
        Directory.CreateDirectory(Path.Join(directory, "receipts"));
        var receipt = Path.Join(directory, "receipts", key + ".json");
        var fingerprint = LibraryText.Hash(LibraryText.Encode(request));
        if (File.Exists(receipt))
        {
            var prior = LibraryText.Decode<Receipt>(File.ReadAllText(receipt));
            if (prior.Fingerprint != fingerprint) throw AtlasProblem.Conflict("Retry key already used with different content.");
            if (prior.Result.NoChange || gitStore.Contains(head, prior.Result.Head)) return prior.Result;
        }
        if (head != request.ExpectedHead)
            throw AtlasProblem.Conflict($"Stale checkpoint. Current head {head}. Inspect atlas_history before retrying.");
        if (request.NoChange)
        {
            var ack = new CheckpointResult(head, true);
            AtlasData.WritePrivate(receipt, LibraryText.Encode(new Receipt(fingerprint, ack)));
            return ack;
        }
        try { if (git.Branch != null) LibraryText.Check(git.Branch); }
        catch (AtlasProblem) { git = git with { Branch = null }; }
        LibraryText.CheckPortable(request.Summary);
        var summary = Optional(request.Summary) ?? $"Updated {Label(changes[0].Specialist)}";
        var info = new Checkpoint(1, DateTime.UtcNow, author.StartsWith("owner", StringComparison.Ordinal) ? "owner" : "agent", summary, git);
        var snapshot = At(head) with { Info = info };
        foreach (var change in changes) Apply(snapshot, change, info);
        Validate(snapshot);
        var result = new CheckpointResult(gitStore.Write(head, summary, snapshot.Files, Files(snapshot)), false);
        // Prepare locally first. After a crash only a receipt reachable from this branch is a successful write.
        AtlasData.WritePrivate(receipt, LibraryText.Encode(new Receipt(fingerprint, result)));
        gitStore.Publish(branch, head, result.Head);
        return result;
    }
}
