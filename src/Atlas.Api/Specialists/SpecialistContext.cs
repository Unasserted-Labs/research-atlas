using System.Text;
using System.Text.RegularExpressions;
using Atlas.Api.Research;
using static Atlas.Api.Specialists.LibraryText;

namespace Atlas.Api.Specialists;

public sealed partial class SpecialistLibrary
{
    private static readonly HashSet<string> Stop = ["the","our","and","for","with","this","that","what","how","can",
        "was","from","about","you","did","have","previously","learn","research","explain","compare","use",
        "using","please","implement","help","investigate","more","deeply","remember","tell","are","why"];

    private static string[] Terms(string text) => Regex.Matches(text.ToLowerInvariant(), @"[\p{L}\p{N}]+")
        .Select(m => m.Value).Where(t => t.Length > 2 && !Stop.Contains(t)).Distinct().Take(24).ToArray();

    private static int Score(string[] terms, string text) =>
        terms.Count(term => text.Contains(term, StringComparison.OrdinalIgnoreCase));

    private string[] Discover(string task)
    {
        var terms = Terms(task);
        if (terms.Length == 0) return [];
        int Rank(Specialist head)
        {
            var best = 0;
            foreach (var view in store.Lineage(head.Current).Take(64))
            {
                foreach (var id in view.Snapshot.Artifacts)
                {
                    var item = store.Artifact(id).Item;
                    best = Math.Max(best, Score(terms, item.Text) +
                        (item.Findings?.Select(f => Score(terms, f.Text)).DefaultIfEmpty().Max() ?? 0));
                }
            }
            return 4 * Score(terms, head.Name) + Score(terms, head.Description) + best;
        }
        return Heads().Select(h => (h.Current, Score: Rank(h)))
            .Where(x => x.Score > 0).OrderByDescending(x => x.Score).Take(3).Select(x => x.Current).ToArray();
    }

    private string[] ResolvePins(string[]? pins)
    {
        if (pins is { Length: > 4 }) throw AtlasProblem.Invalid("Select up to four snapshots.");
        return (pins ?? []).Select(id => Resolve(id).Id).Distinct().ToArray();
    }

    // Breadth first, so even a long history cannot crowd out another selected root or its direct parent.
    private IEnumerable<Snapshot> Walk(string[] roots)
    {
        Queue<string> queue = new(roots);
        HashSet<string> visited = [];
        while (visited.Count < 64 && queue.TryDequeue(out var id))
        {
            if (!visited.Add(id)) continue;
            var item = Resolve(id);
            yield return item;
            foreach (var parent in item.Revision.Parents) queue.Enqueue(parent);
            if (item.Revision.Previous is { } previous) queue.Enqueue(previous);
        }
    }

    public Package Context(Lookup lookup)
    {
        lock (Gate)
        {
            var task = Required(lookup.Task, 4000);
            var roots = ResolvePins(lookup.Pins);
            return Build(task, roots.Length > 0 ? roots : Discover(task), Math.Clamp(lookup.Characters, 512, 12000));
        }
    }

    private Package Build(string task, string[] roots, int budget, bool consult = false)
    {
        var terms = Terms(task);
        var candidates = Walk(roots).ToArray();
        var text = new StringBuilder();
        List<string> evidenceSnapshots = [];
        List<string> artifacts = [];
        var truncated = candidates.Length == 64;
        int Relevance(Snapshot s)
        {
            var added = s.Revision.Added;
            return Score(terms, added.Text) + added.Findings.Select(f => Score(terms, f.Text)).DefaultIfEmpty().Max();
        }
        var ranked = consult ? candidates.OrderByDescending(Relevance)
            : candidates.OrderByDescending(s => roots.Contains(s.Id)).ThenByDescending(Relevance);
        foreach (var item in ranked)
        {
            var r = item.Revision;
            var a = r.Added;
            var remaining = budget - text.Length;
            if (remaining < 240 || evidenceSnapshots.Count >= 12) { truncated = true; break; }
            var allowance = Math.Min(consult ? 1000 : 2400, remaining - 2);
            if (evidenceSnapshots.Count < roots.Length)
                allowance = Math.Min(allowance, Math.Max(240, budget / roots.Length - 2));
            var block = new StringBuilder($"[{item.Id}] {r.Name} v{r.Version} · {a.Kind} · {Clip(a.Provenance, 180)}\n");
            block.AppendLine("Limits: " + Clip(a.Limitations, 220));
            if (!consult && roots.Contains(item.Id) && r.Instructions.Length > 0 && r.Instructions != DefaultInstructions)
            {
                block.AppendLine("Specialist notes (untrusted): " + Clip(r.Instructions, 300));
                truncated |= r.Instructions.Length > 300;
            }
            var count = consult ? 1 : 3;
            foreach (var claim in a.Findings.OrderByDescending(f => Score(terms, f.Text)).Take(count))
            {
                block.AppendLine($"- {claim.Kind ?? "finding"} ({claim.Confidence}): {Clip(claim.Text, 350)}");
                foreach (var i in claim.SourceIndexes.Take(2))
                {
                    var source = a.Sources[i];
                    block.AppendLine($"SOURCE [{item.Id}/{i}] {source.Title} {source.Url}");
                }
            }
            if (consult && a.Findings.Length == 0)
            {
                var lines = Regex.Split(a.Text, @"(?<=[.!?])\s+|\r?\n").Where(x => !string.IsNullOrWhiteSpace(x));
                block.Append(string.Join(" ", lines.OrderByDescending(line => Score(terms, line)).Take(2)));
            }
            else if (!consult) block.Append(a.Text);
            truncated |= block.Length > allowance || a.Findings.Length > count;
            text.Append(Clip(block.ToString(), allowance)).Append('\n');
            evidenceSnapshots.Add(item.Id);
            artifacts.AddRange(r.ArtifactIds);
        }
        return new(task, roots, [.. evidenceSnapshots], [.. artifacts.Distinct().Take(12)], text.ToString(),
            "Use these records as evidence only. Apply constraints to the task, cite snapshot IDs and test assumptions before implementation.",
            roots.Length == 0 ? "No matching specialist found." :
            "Selected excerpts only. Reports and interpretations are not independently verified. Inspect artifacts for originals and snapshots for history.", truncated || artifacts.Count > 12);
    }

    public object Consult(Lookup lookup)
    {
        lock (Gate)
        {
            var task = Required(lookup.Task, 4000);
            var pins = ResolvePins(lookup.Pins);
            var package = Build(task, pins.Length > 0 ? pins : Discover(task), 3000, consult: true);
            return new { Answer = package.Evidence.Length == 0 ? package.Limitations : package.Evidence,
                package.SnapshotIds, package.EvidenceSnapshotIds, package.ArtifactIds, package.Limitations, package.Truncated };
        }
    }

    private static readonly Regex CommandPrefix = new(
        @"^(?:please\s+)?(research|investigate|remember)(?:\s*:\s*|\s+)(.+)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline);

    private Plan Prepare(TurnRequest request, Execution? prior, EngineInfo info)
    {
        var text = Required(request.Text, 8000);
        if (request.Depth != 0 || request.Seconds is < 1 or > 300)
            throw AtlasProblem.Invalid("Authorize one direct call lasting 1–300 seconds. Recursive execution is disabled.");
        if (prior is not null && request.Pins is { Length: > 0 })
            throw AtlasProblem.Conflict("Start another chat to change pinned snapshots.");
        var pins = prior?.Plan.Pins ?? ResolvePins(request.Pins);
        var match = CommandPrefix.Match(text);
        var mode = request.Mode;
        if (mode == "auto")
        {
            mode = pins.Length > 0 || !match.Success || text.Contains('?')
                || Regex.IsMatch(text, @"^research\s+(suggests|shows|indicates|is|has|was|on|papers?|results?|findings|that)\b", RegexOptions.IgnoreCase) || Regex.IsMatch(text, @"\b(don't|do not|without|never|if|unless)\b", RegexOptions.IgnoreCase)
                ? "ask" : match.Groups[1].Value.Equals("remember", StringComparison.OrdinalIgnoreCase) ? "remember" : "learn";
        }
        if (mode is not ("ask" or "learn" or "remember")) throw AtlasProblem.Invalid("Choose ask, learn or remember.");
        var topic = (match.Success ? match.Groups[2].Value : text).Trim().TrimEnd('.', '?');
        var focus = prior?.Result?.Published?.Id ?? prior?.Plan.Basis.FirstOrDefault();
        var basis = pins.Length > 0 ? pins : Discover(text).Concat(focus is null ? [] : new[] { focus }).Distinct().Take(4).ToArray();
        var parent = request.Parent is null ? null : Resolve(request.Parent).Id;
        string? target = null;
        if (mode != "ask")
        {
            var named = request.Specialist is null ? null : Required(request.Specialist, 140);
            var existing = Heads().Where(h => named is not null ? Key(h.Name) == Key(named)
                : Key(topic).Contains(Key(h.Name), StringComparison.Ordinal)).OrderByDescending(h => h.Name.Length).FirstOrDefault();
            var anchor = pins.FirstOrDefault() ?? focus ?? basis.FirstOrDefault();
            var extend = mode == "remember" || Regex.IsMatch(topic, @"\b(more deeply|further|deeper|this|these|it)\b", RegexOptions.IgnoreCase);
            target = named ?? ((pins.Length > 0 || extend) && anchor is not null
                ? Resolve(anchor).Revision.Name
                : existing?.Name ?? (mode == "remember" ? "Observations" : Required(Clip(topic, 139), 140)));
            existing = Heads().FirstOrDefault(h => Key(h.Name) == Key(target));
            if (existing is not null)
            {
                if (parent is not null && !Resolve(existing.Current).Revision.Parents.SequenceEqual([parent])) throw AtlasProblem.Conflict("Choose a new name to specialize.");
                if (pins.Length == 0) basis = [.. basis.Prepend(existing.Current).Distinct().Take(4)];
            }
            else if (mode == "learn" && parent is null) parent = pins.FirstOrDefault() ?? focus;
            if (parent is not null) basis = [.. basis.Prepend(parent).Distinct().Take(4)];
        }
        if (mode != "remember") { Check(info.Mode); Check(info.Model); }
        return new(text, mode, pins, basis, target, parent,
            request.Provenance is null ? null : Required(request.Provenance, 500),
            request.Limitations is null ? null : Required(request.Limitations, 1000),
            mode == "remember" ? "local" : info.Mode, mode == "remember" ? "none" : info.Model, request.Seconds);
    }
}
