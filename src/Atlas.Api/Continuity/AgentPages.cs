using System.Text.Json;

namespace Atlas.Api.Continuity;

internal sealed partial class KnowledgeRepository
{
    // Provider-independent estimate. Bound the entire serialized tool result, including page metadata.
    // MCP framing and the client's tokenizer are outside ATLAS.
    public object AgentPage(string head, Project project, GitState? git, string operation, KnowledgeQuery q,
        IReadOnlySet<string>? roots = null)
    {
        if (q.Budget is < 256 or > 16000 || q.Part < 0)
            throw AtlasProblem.Invalid("Use a budget of 256–16000 estimated tokens and a nonnegative part.");
        var page = new Dictionary<string, object?> { ["head"] = head };
        if (operation == "history")
        {
            if (q.From == null)
            {
                if (q.To != null) throw AtlasProblem.Invalid("Specify from to compare checkpoints.");
                return Pack(page, "commits", Commits(head, q), q);
            }
            var changes = Diff(Resolve(q.From, head), Resolve(q.To ?? head, head)).Skip(q.Offset);
            return Pack(page, "changes", changes, q);
        }

        var index = Index(head);
        var inspect = operation == "inspect";
        if (operation == "context")
        {
            page["branch"] = project.Branch;
            page["writable"] = project.Writable && project.Pin == null && head == Head(project.Branch);
            page["sourceRevision"] = git?.Revision;
            // No recent-record fallback on misses. A blank task explicitly requests orientation.
            q = new(Task: q.Task, Query: q.Task, Offset: q.Offset, Limit: q.Limit, Budget: q.Budget, Part: q.Part);
        }
        if (inspect && (string.IsNullOrWhiteSpace(q.Id) == string.IsNullOrWhiteSpace(q.Specialist)))
            throw AtlasProblem.Invalid("Inspect one record id or one specialist.");
        var hits = Rank(index, ref q, inspect);
        object Present(Hit hit)
        {
            var r = hit.Record;
            if (inspect) return Details(r, project.Root, git?.Revision, roots);
            if (operation == "search") return Preview(hit);
            return new
            {
                r.Id, r.Specialist, r.Kind, Text = LibraryText.Clip(r.Text, 320), hit.Reason,
                AppliesWhen = r.AppliesWhen == null ? null : LibraryText.Clip(r.AppliesWhen, 120),
                Limitations = r.Limitations == null ? null : LibraryText.Clip(r.Limitations, 120),
                SourceChanged = git?.Revision == null || r.Revision == null ? (bool?)null : git.Revision != r.Revision
            };
        }
        return Pack(page, "records", hits.Skip(q.Offset).Select(Present), q);
    }

    private static object Pack(Dictionary<string,object?> page, string key, IEnumerable<object> source, KnowledgeQuery q)
    {
        var maxBytes = q.Budget * 3;
        var items = new List<object>();
        page[key] = items;
        page["nextOffset"] = null;
        // Reserve the largest possible numeric cursor, even on the last page.
        var remaining = maxBytes - JsonSerializer.SerializeToUtf8Bytes(page, LibraryText.Json).Length - 6;
        using var iter = source.GetEnumerator();
        while (iter.MoveNext())
        {
            var row = iter.Current;
            var bytes = JsonSerializer.SerializeToUtf8Bytes(row, LibraryText.Json).Length + (items.Count > 0 ? 1 : 0);
            if (items.Count == 0 && (bytes > remaining || q.Part > 0))
            {
                // Keep an actionable id even when a preview contains heavily escaped text.
                if (key == "records" && row is not KnowledgeRecord)
                {
                    var preview = JsonSerializer.SerializeToElement(row, LibraryText.Json);
                    row = new { id = preview.GetProperty("id"), text = LibraryText.Clip(preview.GetProperty("text").GetString()!, 40),
                        truncated = true };
                    bytes = JsonSerializer.SerializeToUtf8Bytes(row, LibraryText.Json).Length;
                }
                else return Fragment(page, iter, q, maxBytes);
            }
            if (items.Count == q.Limit || bytes > remaining)
            {
                page["nextOffset"] = q.Offset + items.Count;
                break;
            }
            items.Add(row);
            remaining -= bytes;
        }
        return page;
    }

    // Oversized evidence or history must remain fully recoverable even at the minimum budget.
    // Web JSON escapes non-ASCII as ASCII sequences, so any fragment boundary is safe.
    private static object Fragment(Dictionary<string,object?> page, IEnumerator<object> iter, KnowledgeQuery q, int maxBytes)
    {
        var json = LibraryText.Encode(iter.Current);
        if (q.Part >= json.Length) throw AtlasProblem.Invalid("Part is outside this item. Restart at part 0.");
        page["nextPart"] = null;
        page["fragment"] = "";
        if (iter.MoveNext()) page["nextOffset"] = q.Offset + 1;
        var available = maxBytes - JsonSerializer.SerializeToUtf8Bytes(page, LibraryText.Json).Length - 6;
        var end = q.Part;
        // Cost of re-encoding an ASCII JSON string as a property value.
        while (end < json.Length)
        {
            available -= json[end] switch { '"' => 6, '\\' => 2, _ => 1 };
            if (available < 0) break;
            end++;
        }
        page["fragment"] = json[q.Part..end];
        if (end < json.Length) page["nextPart"] = end;
        return page;
    }
}
