using System.Text;
using static Atlas.Api.Continuity.GitExpertiseStore;

namespace Atlas.Api.Continuity;

public sealed record KnowledgeQuery(string? Handle = null, string? Pin = null, int Offset = 0, int Limit = 12,
    string? Id = null, string? Query = null, string? Specialist = null, string? Kind = null,
    string? Source = null, bool IncludeHistory = false, string? From = null, string? To = null, int ParentDepth = 0);

internal sealed partial class KnowledgeRepository
{
    // One disposable projection per repository. A pin change rebuilds from that exact manifest.
    private sealed record View(string Head, Checkpoint Info, KnowledgeTopic[] Directory, KnowledgeRecord[] Records,
        Dictionary<string,string> Search, Dictionary<string,string> Topics);
    private View? cached;
    private View Index(string head)
    {
        if (cached?.Head == head) return cached;
        var snapshot = At(head);
        var topics = snapshot.Topics;
        var records = new List<KnowledgeRecord>();
        var directory = new List<KnowledgeTopic>();
        var search = new Dictionary<string,string>();
        var metadata = new Dictionary<string,string>(Names);
        foreach (var t in topics.Values.OrderBy(t => t.Name, Names))
        {
            var items = t.Records.Select(id => snapshot.Lessons[id] with { Id = id, Specialist = t.Name }).ToArray();
            var replaced = items.Select(x => x.Supersedes).OfType<string>().ToHashSet();
            directory.Add(new(t.Name, t.Description, t.Aliases, t.Paths, t.ParentId == null ? null : topics[t.ParentId].Name,
                snapshot.Files[$"specialists/{t.Id}.json"].Oid, items.Length - replaced.Count, t.Id));
            metadata[t.Name] = string.Join(' ', [t.Name, t.Description, ..t.Aliases, ..t.Paths]);
            foreach (var item in items)
            {
                search[item.Id] = string.Join(' ', [item.Text, item.Basis, item.Limitations, item.AppliesWhen, item.Check, ..item.Sources]);
                records.Add(item with { Active = !replaced.Contains(item.Id) });
            }
        }
        return cached = new(head, snapshot.Info, [..directory], records.AsEnumerable().Reverse().OrderByDescending(r => r.Created).ToArray(), search, metadata);
    }
    public string? Revision(string head) => At(head).Info.Git.Revision;

    public object Open(string head, Project p, GitState git, KnowledgeQuery q, object? health, bool owner)
    {
        var index = Index(head);
        var page = index.Directory.Skip(q.Offset).Take(q.Limit).ToArray();
        var writable = p.Writable && p.Pin == null && head == Head(p.Branch);
        var checkpoint = index.Info;
        if (!owner)
        {
            // A small directory and handoff, independent of prompt matching. Keep large arrays and
            // revision metadata behind explicit reads. Always include at least one topic per page.
            var topics = new List<object>();
            var bytes = 0;
            foreach (var topic in page)
            {
                var entry = new { topic.Name, topic.Parent, topic.Count, Description = LibraryText.Clip(topic.Description, 80) };
                bytes += Encoding.UTF8.GetByteCount(LibraryText.Encode(entry));
                if (bytes > 700 && topics.Count > 0) break;
                topics.Add(entry);
            }
            return new { Head = head, p.Branch, Writable = writable, Git = git, CheckpointRevision = checkpoint.Git.Revision,
                Summary = LibraryText.Clip(checkpoint.Summary, 140), Specialists = topics,
                Recent = index.Records.Where(r => r.Active).DistinctBy(r => r.Id).Take(q.Offset == 0 ? 3 : 0)
                    .Select(r => new { r.Id, r.Specialist, r.Kind, Text = LibraryText.Clip(r.Text, 160) }),
                NextOffset = Next(q.Offset, topics.Count, index.Directory.Length) };
        }
        // Keep the owner tree connected even when a parent and its child straddle an MCP page.
        // The agent directory above is still budgeted. Full records only travel on demand.
        var outline = index.Directory.Select(t => new { t.Id, t.Name, t.Parent, t.Count, t.Description });
        return new { Head = head, p.Branch, Writable = writable, Git = git, Health = health, RepositoryPath,
            Branches = Branches(), Specialists = outline };
    }

    private static int? Next(int offset, int count, int total) => (long)offset + count < total ? offset + count : null;

    public object Search(string head, KnowledgeQuery q, bool expand, string? root = null, string? sourceRevision = null)
    {
        var index = Index(head);
        if (q.ParentDepth != 0)
        {
            if (!expand || q.ParentDepth is < 1 or > 32 || q.Specialist == null)
                throw AtlasProblem.Invalid("Use atlas_read with a specialist and parentDepth from 1 to 32.");
            for (var depth = 0; depth < q.ParentDepth; depth++)
            {
                var parent = index.Directory.SingleOrDefault(t => Names.Equals(t.Name, q.Specialist))?.Parent
                    ?? throw AtlasProblem.NotFound("Parent specialist");
                q = q with { Specialist = parent };
            }
        }
        var words = (q.Query ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length > 32 || q.Query?.Length > 1000) throw AtlasProblem.Invalid("Use at most 32 search terms.");
        // Walk replacement links within this exact view. Historical terms can locate the
        // active correction even when none of the old terminology survived the rewrite.
        var predecessors = new Dictionary<string,string>();
        if (words.Length > 0)
            foreach (var record in index.Records)
                if (record.Supersedes != null) predecessors[record.Id] = record.Supersedes;

        int Matches(string id) => words.Count(w => index.Search[id].Contains(w, StringComparison.OrdinalIgnoreCase));
        var hits = new List<(KnowledgeRecord Record, int Score, string Reason)>();
        foreach (var r in index.Records)
        {
            if (q.Id != null && q.Id != r.Id || q.Specialist != null && !Names.Equals(q.Specialist, r.Specialist)
                || q.Kind != null && !Names.Equals(q.Kind, r.Kind) || q.Source != null && !r.Sources.Contains(q.Source, Names)
                || !r.Active && !q.IncludeHistory && q.Id == null) continue;
            var direct = Matches(r.Id);
            var body = direct;
            if (r.Active && direct < words.Length)
            {
                // Each superseded record belongs to one chain, so this is linear even
                // with history enabled. Inactive records match their own wording only.
                var id = r.Id;
                while (predecessors.TryGetValue(id, out var previous))
                {
                    body = Math.Max(body, Matches(previous));
                    id = previous;
                }
            }
            var topic = words.Count(w => index.Topics[r.Specialist].Contains(w, StringComparison.OrdinalIgnoreCase));
            if (words.Length != 0 && body + topic == 0) continue;
            var reason = body > direct ? "superseded wording" : body > 0 ? "record" : topic > 0 ? "specialist or path" : "scope";
            hits.Add((r, body * 2 + topic, reason));
        }
        if (q.Id != null && hits.Count == 0) throw AtlasProblem.NotFound("Record");
        var results = new List<object>();
        var size = 0;
        var ranked = hits.OrderByDescending(x => x.Score).ThenByDescending(x => x.Record.Active)
            .DistinctBy(x => x.Record.Id).ToArray();
        foreach (var hit in ranked.Skip(q.Offset).Take(q.Limit))
        {
            var r = hit.Record;
            object item = expand ? r with
            {
                MissingSources = root == null ? null : EvidenceFiles.Missing(root, r.Sources),
                SourceChanged = sourceRevision == null || r.Revision == null ? null : r.Revision != sourceRevision
            } : new { r.Id, r.Specialist, r.Kind, Text = LibraryText.Clip(r.Text, 240),
                r.Active, r.Supersedes, r.Created, hit.Reason };
            size += Encoding.UTF8.GetByteCount(LibraryText.Encode(item));
            if (size > 48000 && results.Count > 0) break;
            results.Add(item);
        }
        var topicDetails = expand && q.Specialist != null
            ? index.Directory.SingleOrDefault(t => Names.Equals(t.Name, q.Specialist)) : null;
        return new { Head = head, Specialist = topicDetails, Records = results, Omitted = Math.Max(0, ranked.Length - q.Offset - results.Count),
            NextOffset = Next(q.Offset, results.Count, ranked.Length) };
    }

    private IEnumerable<string> Diff(string from, string to)
    {
        var a = At(from);
        var b = At(to);
        if (a.Info.Git != b.Info.Git) yield return $"Git {a.Info.Git.Revision ?? "unknown"} → {b.Info.Git.Revision ?? "unknown"}";
        foreach (var id in a.Topics.Keys.Union(b.Topics.Keys))
        {
            var before = a.Topics.GetValueOrDefault(id);
            var after = b.Topics.GetValueOrDefault(id);
            var path = $"specialists/{id}.json";
            if (a.Files.GetValueOrDefault(path)?.Oid == b.Files.GetValueOrDefault(path)?.Oid) continue;
            var name = after?.Name ?? before!.Name;
            yield return before == null ? $"+ {name}" : after == null ? $"- {name}" : $"~ {before.Name} → {name}";
            foreach (var record in (after?.Records ?? []).Except(before?.Records ?? []))
            {
                var item = b.Lessons[record];
                yield return $"+ {name} / {item.Kind} {record} {LibraryText.Clip(item.Text, 200)}" + (item.Supersedes == null ? "" : $" supersedes {item.Supersedes}");
            }
            foreach (var record in (before?.Records ?? []).Except(after?.Records ?? []))
                yield return $"- {name} / {record}";
        }
    }

    public object History(string head, KnowledgeQuery q)
    {
        var commits = gitStore.History(head, q.Offset, q.Limit + 1).Select(line =>
        {
            var ids = line.Split(' ');
            var info = gitStore.Metadata<Checkpoint>(ids[0]);
            return new KnowledgeCommit(ids[0], ids[1..], info.Created, info.Author, info.Summary, info.Git);
        }).ToArray();
        string[] changes = q.From == null ? [] : Diff(Resolve(q.From, head), Resolve(q.To ?? head, head))
            .Skip(q.Offset).Take(q.Limit + 1).ToArray();
        return new { Head = head, Commits = commits.Take(q.Limit), Changes = changes.Take(q.Limit),
            NextOffset = Math.Max(changes.Length, commits.Length) > q.Limit ? q.Offset + q.Limit : (int?)null };
    }
}
