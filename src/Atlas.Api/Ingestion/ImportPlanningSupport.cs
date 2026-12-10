using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Atlas.Api.Providers;
using Atlas.Api.Research;

namespace Atlas.Api.Ingestion;

internal sealed class ImportDocument
{
    public string[] Lines { get; }
    public IReadOnlyList<ImportDocumentChunk> Chunks { get; }
    public string Text => string.Join('\n', Lines);

    private ImportDocument(string[] lines, IReadOnlyList<ImportDocumentChunk> chunks) { Lines = lines; Chunks = chunks; }

    public static ImportDocument Create(string markdown)
    {
        ImportRules.ValidateMarkdown(markdown);
        var lines = ImportRules.Lines(markdown);
        var chunks = new List<ImportDocumentChunk>();
        var start = 0; var size = 0;
        for (var i = 0; i < lines.Length; i++)
        {
            var cost = Numbered(i + 1, lines[i]).Length + 1;
            if (size + cost > ImportPlanner.MaxChunkCharacters && i > start)
            {
                Add(start, i - 1);
                start = i; size = 0;
            }
            size += cost;
        }
        Add(start, lines.Length - 1);
        return new(lines, chunks);

        void Add(int first, int last)
        {
            if (chunks.Count == ImportPlanner.MaxChunks)
                throw AtlasProblem.Invalid($"This document needs more than {ImportPlanner.MaxChunks} bounded analysis chunks. Split it into smaller imports. Every source line is retained; no partial analysis was started.");
            var raw = string.Join('\n', lines.Skip(first).Take(last - first + 1));
            var numbered = string.Join('\n', Enumerable.Range(first, last - first + 1).Select(i => Numbered(i + 1, lines[i])));
            chunks.Add(new(chunks.Count + 1, first + 1, last + 1, raw, numbered));
        }
    }

    private static string Numbered(int number, string line) => $"L{number:D6}: {line}";
    public string Slice(int first, int last) => string.Join('\n', Lines.Skip(first - 1).Take(last - first + 1));
}

internal static class ImportText
{
    public static readonly HashSet<string> Kinds = ConceptTaxonomy.NoteKinds;
    private static readonly Regex Url = new("https?://[^\\s<>\\\"']+", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    public static string Normalize(string value) => Regex.Replace(value.Normalize(NormalizationForm.FormKC).Trim(), @"\s+", " ").ToLowerInvariant();
    public static string Path(string parent, string title)
    {
        var segment = Normalize(title);
        return parent + "/" + segment.Length + ":" + segment; // Length-prefixes distinguish literal slashes from hierarchy separators.
    }
    public static string Key(string value, string prefix = "p-") => prefix + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..24].ToLowerInvariant();
    public static string Excerpt(string value, int length) => value.Length <= length ? value : value[..length] + " … [metadata excerpt]";
    public static ProviderException Invalid(string message) => new("Invalid import analysis: " + message);

    public static void Text(string? value, string label, int maximum, bool allowEmpty = false)
    {
        if (value is null || (!allowEmpty && string.IsNullOrWhiteSpace(value)) || value.Length > maximum)
            throw Invalid($"{label} must be {(allowEmpty ? "at most" : "nonempty and at most")} {maximum:N0} characters. Split a larger import instead of losing material.");
    }

    public static string[] Urls(string text)
    {
        var result = new List<string>();
        foreach (Match match in Url.Matches(text))
        {
            var url = match.Value.TrimEnd('.', ',', ';', ':', '!', '?');
            while (url.EndsWith(')') && url.Count(c => c == ')') > url.Count(c => c == '(')) url = url[..^1];
            while (url.EndsWith(']') && url.Count(c => c == ']') > url.Count(c => c == '[')) url = url[..^1];
            if (InputRules.IsSourceUrl(url)) result.Add(url);
        }
        return result.Distinct(StringComparer.Ordinal).ToArray();
    }

    public static void UrlsOccur(string text, string source, string label)
    {
        foreach (var url in Urls(text))
            if (!source.Contains(url, StringComparison.Ordinal))
                throw Invalid($"{label} introduced a URL not present in its supplied source lines. No unverified reference was accepted.");
    }

    public static void Range(int start, int end, ImportDocumentChunk chunk)
    {
        if (start < chunk.StartLine || end < start || end > chunk.EndLine)
            throw Invalid($"An evidence range ({start}–{end}) lies outside the supplied chunk ({chunk.StartLine}–{chunk.EndLine}).");
    }

    public static string MergeSummary(string current, string additional)
    {
        if (string.IsNullOrWhiteSpace(additional) || current == additional || current.Split("\n\n", StringSplitOptions.None).Contains(additional, StringComparer.Ordinal)) return current;
        var merged = string.IsNullOrWhiteSpace(current) ? additional : current + "\n\n" + additional;
        Text(merged, "The merged topic summary", 12_000, true);
        return merged;
    }
}

internal sealed class ImportAccumulator
{
    private readonly ImportAnalysisInput _input;
    private readonly ImportDocument _document;
    private readonly Dictionary<string, ImportExistingNode> _existing;
    private readonly Dictionary<string, string> _existingPaths = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _idByPath = new(StringComparer.Ordinal);
    private Dictionary<string, PlannedNode> _nodes = new(StringComparer.Ordinal);
    private readonly List<string> _warnings = [];

    public ImportAccumulator(ImportAnalysisInput input, ImportDocument document)
    {
        _input = input; _document = document;
        if (input.ExistingNodes is null || input.ExistingNodes.Count > 2000)
            throw AtlasProblem.Invalid("Select a target subtree containing at most 2,000 existing topics for import organization.");
        var supplied = new Dictionary<string, ImportExistingNode>(StringComparer.Ordinal);
        foreach (var node in input.ExistingNodes)
            if (node is null || string.IsNullOrWhiteSpace(node.Id) || !supplied.TryAdd(node.Id, node))
                throw AtlasProblem.Invalid("The existing-topic context contains an invalid or duplicate identifier.");
        if (!supplied.ContainsKey(input.TargetNodeId))
            throw AtlasProblem.Invalid("The selected import target is missing from its existing-topic context.");
        _existing = new(StringComparer.Ordinal);
        var pending = new Queue<string>(); pending.Enqueue(input.TargetNodeId);
        while (pending.TryDequeue(out var id))
        {
            if (!_existing.TryAdd(id, supplied[id])) throw AtlasProblem.Invalid("The selected research hierarchy contains a cycle.");
            foreach (var child in supplied.Values.Where(x => x.ParentId == id)) pending.Enqueue(child.Id);
        }
        foreach (var id in _existing.Keys)
        {
            var path = ExistingPath(id, new());
            if (!_idByPath.TryAdd(path, id)) _idByPath[path] = null; // Ambiguous identical paths require explicit review.
        }
        Warn("Imported claims and citation pointers are unverified. Source text is retained; no external page was fetched or research launched.");
        if (_existing.Values.Any(n => n.EvidenceTruncated))
            Warn("Existing-scope evidence was supplied as bounded navigation excerpts, prioritizing decisions and unresolved questions. Gap suggestions do not establish that all saved evidence was exhaustively checked.");
    }

    public object[] ExistingCatalog() => _existing.Values.Select(x => (object)new
    {
        id = x.Id, parentId = x.Id == _input.TargetNodeId ? null : x.ParentId, x.Title, x.Category,
        questionExcerpt = ImportText.Excerpt(x.Question, 240), summaryExcerpt = ImportText.Excerpt(x.Summary, 320),
        evidenceExcerpts = x.Evidence ?? [], evidenceExcerptedOrIncomplete = x.EvidenceTruncated,
        excerptsAreNavigationOnly = true
    }).ToArray();

    public object[] KnownCatalog() => _nodes.Values.Select(x => (object)new
    {
        x.Key, x.ParentKey, x.ExistingNodeId, x.Title, x.Category,
        questionExcerpt = ImportText.Excerpt(x.Question, 240), summaryExcerpt = ImportText.Excerpt(x.Summary, 600),
        noteCount = x.Notes.Count,
        representativeNotes = x.Notes.Where(n => n.Kind != "finding").Take(8).Select(n => new
        { n.Kind, textExcerpt = ImportText.Excerpt(n.Text, 240), n.StartLine, n.EndLine }),
        catalogIsNavigationOnly = true, allOriginalNotesRemainRetained = true
    }).ToArray();

    public object[] ReconciliationCatalog() => _nodes.Values.Select(x => (object)new
    {
        x.Key, x.ParentKey, x.ExistingNodeId, x.Title, x.Question, x.Category,
        summaryExcerpt = ImportText.Excerpt(x.Summary, 1200),
        kinds = x.Notes.GroupBy(n => n.Kind).ToDictionary(g => g.Key, g => g.Count()),
        noteCount = x.Notes.Count, followUpCount = x.FollowUps.Count,
        earliestSourceLine = x.Notes.Count > 0 ? x.Notes.Min(n => n.StartLine) : 1,
        latestSourceLine = x.Notes.Count > 0 ? x.Notes.Max(n => n.EndLine) : 1,
        metadataOnly = true, allEvidenceIsRetainedOutsideThisReconciliation = true
    }).ToArray();

    public void AddChunk(ImportPlan result, ImportDocumentChunk chunk, CancellationToken ct, bool local = false)
    {
        if (result is null || result.Nodes is null || result.Warnings is null) throw ImportText.Invalid("The chunk result is missing its node or warning arrays.");
        ImportText.Text(result.Summary, "Chunk summary", 1800, true);
        ImportText.Text(result.ResumeBrief, "Chunk resume brief", 1800, true);
        ImportText.UrlsOccur(result.Summary + "\n" + result.ResumeBrief, chunk.RawText, "Chunk metadata");
        if (result.Nodes.Count > ImportRules.MaxNodes) throw ImportText.Invalid("The chunk has more than 120 topics.");
        foreach (var warning in result.Warnings) Warn(warning);
        var raw = new Dictionary<string, ImportPlanNode>(StringComparer.Ordinal);
        foreach (var node in result.Nodes)
        {
            ct.ThrowIfCancellationRequested();
            if (node is null || string.IsNullOrWhiteSpace(node.Key) || node.Key.Length > 128 || node.Key != node.Key.Trim() || !raw.TryAdd(node.Key, node))
                throw ImportText.Invalid("Topic keys must be unique nonempty identifiers in each analysis chunk.");
            ValidateEntry(node, chunk);
        }
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        var visiting = new HashSet<string>(StringComparer.Ordinal);
        string Resolve(string key)
        {
            if (aliases.TryGetValue(key, out var alias)) return alias;
            if (!raw.TryGetValue(key, out var incoming))
                return _nodes.ContainsKey(key) ? key : throw ImportText.Invalid("A topic's parent key was neither a known topic nor a topic supplied in this chunk.");
            if (!visiting.Add(key)) throw ImportText.Invalid("The proposed topic hierarchy contains a cycle.");
            var parentKey = incoming.ParentKey is null ? null : Resolve(incoming.ParentKey);
            var parentPath = parentKey is null ? "" : _nodes[parentKey].Path;
            var path = ImportText.Path(parentPath, incoming.Title);
            var existingId = incoming.ExistingNodeId;
            if (existingId is null && _idByPath.TryGetValue(path, out var exact)) existingId = exact;
            if (existingId is null && parentKey is null && ImportText.Normalize(incoming.Title) == ImportText.Normalize(_existing[_input.TargetNodeId].Title))
                existingId = _input.TargetNodeId;
            if (existingId is not null) path = _existingPaths[existingId];
            var canonical = existingId is null ? ImportText.Key(path) : ImportText.Key(existingId, "e-");
            if (_nodes.TryGetValue(key, out var known) &&
                (known.Key != canonical || known.ParentKey != parentKey || ImportText.Normalize(known.Title) != ImportText.Normalize(incoming.Title)))
                throw ImportText.Invalid("A known topic key was reused for a different subject or parent. No existing evidence was overwritten.");
            var notes = incoming.Notes.Select(n => n with
            {
                Text = local ? n.Text : "Imported paraphrase (unverified): " + n.Text,
                SourceUrls = n.SourceUrls.Distinct(StringComparer.Ordinal).ToArray()
            }).ToList();
            var planned = new PlannedNode(canonical, parentKey, existingId, incoming.Title.Trim(), incoming.Question.Trim(),
                incoming.Summary.Trim(), notes, incoming.FollowUps.ToList(), path, incoming.Category);
            CheckExistingParent(planned, _nodes);
            if (_nodes.TryGetValue(canonical, out var prior)) Merge(prior, planned);
            else _nodes.Add(canonical, planned);
            aliases[key] = canonical;
            visiting.Remove(key);
            return canonical;
        }
        foreach (var key in raw.Keys) { ct.ThrowIfCancellationRequested(); Resolve(key); }
        if (!local) RetainUnclassified(chunk, ct);
        CheckLimits();
    }

    private void ValidateEntry(ImportPlanNode node, ImportDocumentChunk chunk)
    {
        ImportText.Text(node.Title, "Topic title", 160);
        ImportText.Text(node.Question, "Topic question", 8000);
        ImportText.Text(node.Summary, "Topic summary", 12_000, true);
        ConceptTaxonomy.Require(node.Category);
        ImportText.UrlsOccur(node.Title + "\n" + node.Question + "\n" + node.Summary, chunk.RawText, "Topic metadata");
        if (node.ExistingNodeId is not null && !_existing.ContainsKey(node.ExistingNodeId)) throw ImportText.Invalid("An existing topic ID lies outside the selected target subtree.");
        if (node.Notes is null || node.FollowUps is null) throw ImportText.Invalid("A topic is missing notes or follow-ups.");
        foreach (var note in node.Notes)
        {
            if (note is null || !ImportText.Kinds.Contains(note.Kind)) throw ImportText.Invalid("The source-note kind is not recognized.");
            ImportText.Text(note.Text, "Source note", 15_900);
            ImportText.Range(note.StartLine, note.EndLine, chunk);
            if (note.SourceUrls is null || note.SourceUrls.Count > 10) throw ImportText.Invalid("A source note has more than ten citation pointers or no URL array.");
            var source = _document.Slice(note.StartLine, note.EndLine);
            foreach (var url in note.SourceUrls)
                if (url is null || url.Length > 2048 || !InputRules.IsSourceUrl(url) || !source.Contains(url, StringComparison.Ordinal))
                    throw ImportText.Invalid("A citation pointer is invalid or absent from the note's actual source line range.");
            ImportText.UrlsOccur(note.Text, source, "A source note");
        }
        foreach (var followUp in node.FollowUps)
        {
            if (followUp is null) throw ImportText.Invalid("A pending follow-up is missing.");
            ImportText.Text(followUp.Title, "Follow-up title", 160);
            ImportText.Text(followUp.Question, "Follow-up question", 8000);
            ImportText.Text(followUp.Rationale, "Follow-up rationale", 1600, true);
            ImportText.Range(followUp.StartLine, followUp.EndLine, chunk);
            if (followUp.Origin is not ("source" or "inferred")) throw ImportText.Invalid("A pending follow-up has an unknown origin.");
            ImportText.UrlsOccur(followUp.Title + "\n" + followUp.Question + "\n" + followUp.Rationale,
                _document.Slice(followUp.StartLine, followUp.EndLine), "A pending follow-up");
        }
    }

    private void RetainUnclassified(ImportDocumentChunk chunk, CancellationToken ct)
    {
        var covered = new bool[chunk.EndLine - chunk.StartLine + 1];
        foreach (var note in _nodes.Values.SelectMany(x => x.Notes))
            for (var line = Math.Max(note.StartLine, chunk.StartLine); line <= Math.Min(note.EndLine, chunk.EndLine); line++) covered[line - chunk.StartLine] = true;
        var blocks = new List<(int Start, int End)>();
        var beginning = -1;
        for (var line = chunk.StartLine; line <= chunk.EndLine + 1; line++)
        {
            var missing = line <= chunk.EndLine && !covered[line - chunk.StartLine] && !string.IsNullOrWhiteSpace(_document.Lines[line - 1]);
            if (missing && beginning < 0) beginning = line;
            if (!missing && beginning >= 0) { blocks.Add((beginning, line - 1)); beginning = -1; }
        }
        if (blocks.Count == 0) return;
        const string title = "Unclassified source context";
        var path = ImportText.Path("", title);
        var existingId = _idByPath.TryGetValue(path, out var exact) ? exact : null;
        var key = existingId is null ? ImportText.Key(path) : ImportText.Key(existingId, "e-");
        if (!_nodes.TryGetValue(key, out var context))
        {
            context = new(key, null, existingId, title, "Which unclassified source passages need review?",
                "Original passages not classified into semantic notes are retained here for review. They are not verified findings.", [], [], path);
            _nodes.Add(key, context);
        }
        foreach (var block in blocks)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var note in LocalMarkdownOrganizer.SourceBlocks(_document, block.Start, block.End, _ => "finding")) AddNote(context, note);
        }
        Warn("Passages not classified by the model were retained as unclassified source excerpts, rather than silently discarded.");
    }

    public void Reconcile(ImportReconciliation result, CancellationToken ct)
    {
        if (result is null || result.Assignments is null || result.Warnings is null) throw ImportText.Invalid("The reconciliation result is incomplete.");
        ImportText.Text(result.Summary, "Reconciled summary", 12_000, true);
        ImportText.Text(result.ResumeBrief, "Reconciled resume brief", 16_000, true);
        ImportText.UrlsOccur(result.Summary + "\n" + result.ResumeBrief, _document.Text, "Reconciliation metadata");
        var originalKeys = _nodes.Keys.ToHashSet(StringComparer.Ordinal);
        foreach (var parent in result.NewParents ?? [])
        {
            if (parent is null || string.IsNullOrWhiteSpace(parent.Key) || parent.Key.Length > 128 || _nodes.ContainsKey(parent.Key))
                throw ImportText.Invalid("A new organizational parent has an invalid or duplicate key.");
            ImportText.Text(parent.Title, "Organizational parent title", 160);
            ImportText.Text(parent.Question, "Organizational parent question", 8000);
            ImportText.Text(parent.Rationale, "Organizational parent rationale", 1600, true);
            ConceptTaxonomy.Require(parent.Category);
            ImportText.UrlsOccur(parent.Title + "\n" + parent.Question + "\n" + parent.Rationale, _document.Text, "Organizational parent");
            _nodes.Add(parent.Key, new(parent.Key, parent.ParentKey, null, parent.Title, parent.Question,
                "Organizational concept synthesized from the imported subjects. " + parent.Rationale, [], [], "", parent.Category));
        }
        CheckLimits();
        var assignments = new Dictionary<string, ImportNodeAssignment>(StringComparer.Ordinal);
        foreach (var item in result.Assignments)
            if (item is null || !originalKeys.Contains(item.Key) || !assignments.TryAdd(item.Key, item) ||
                item.ParentKey is not null && !_nodes.ContainsKey(item.ParentKey) || item.MergeIntoKey is not null && !_nodes.ContainsKey(item.MergeIntoKey))
                throw ImportText.Invalid("Reconciliation referenced an unknown/duplicate topic. Evidence cannot be dropped or regenerated.");
        if (assignments.Count != originalKeys.Count) throw ImportText.Invalid("Reconciliation omitted topics. Every extracted topic and its evidence must be retained.");
        foreach (var parent in result.NewParents ?? [])
        {
            if (parent.ParentKey is not null && !_nodes.ContainsKey(parent.ParentKey)) throw ImportText.Invalid("An organizational parent references an unknown topic.");
            assignments.Add(parent.Key, new(parent.Key, parent.ParentKey, null, parent.Category));
        }
        foreach (var assignment in assignments.Values)
            if (assignment.Category is not null) _nodes[assignment.Key].Category = ConceptTaxonomy.Require(assignment.Category);
        var resolved = new Dictionary<string, string>(StringComparer.Ordinal);
        string Target(string key, HashSet<string> visiting)
        {
            if (resolved.TryGetValue(key, out var known)) return known;
            if (!visiting.Add(key)) throw ImportText.Invalid("Reconciliation contains a merge cycle.");
            var destination = assignments[key].MergeIntoKey;
            var target = destination is null ? key : Target(destination, visiting);
            visiting.Remove(key); resolved[key] = target;
            var oldId = _nodes[key].ExistingNodeId; var newId = _nodes[target].ExistingNodeId;
            if (oldId is not null && oldId != newId) throw ImportText.Invalid("Reconciliation attempted to merge different existing-topic identities.");
            return target;
        }
        foreach (var key in _nodes.Keys) { ct.ThrowIfCancellationRequested(); Target(key, new()); }
        var merged = new Dictionary<string, PlannedNode>(StringComparer.Ordinal);
        foreach (var pair in assignments.Where(x => resolved[x.Key] == x.Key))
        {
            var node = _nodes[pair.Key].Copy();
            node.ParentKey = pair.Value.ParentKey is null ? null : resolved[pair.Value.ParentKey];
            merged.Add(node.Key, node);
        }
        foreach (var pair in resolved.Where(x => x.Key != x.Value))
        {
            ct.ThrowIfCancellationRequested();
            Merge(merged[pair.Value], _nodes[pair.Key], requireSameParent: false);
        }
        foreach (var node in merged.Values) CheckExistingParent(node, merged);
        _nodes = merged;
        foreach (var warning in result.Warnings) Warn(warning);
        Canonicalize();
        CheckLimits();
    }

    public ImportPlan Build(string summary, string resume)
    {
        Canonicalize();
        CheckLimits();
        if (_nodes.Count == 0) throw ImportText.Invalid("No source material could be organized. The original document remains available.");
        var plan = new ImportPlan(string.IsNullOrWhiteSpace(summary) ? "Imported research material; all claims remain unverified." : summary,
            string.IsNullOrWhiteSpace(resume) ? "Review the imported topics, source passages, uncertainties, and pending follow-ups before resuming research." : resume,
            _nodes.Values.Select(n => n.ToRecord()).ToArray(), _warnings.ToArray());
        var ordered = ImportRules.ValidatePlan(plan, _document.Lines.Length, _existing.Keys.ToHashSet(StringComparer.Ordinal));
        return plan with { Nodes = ordered };
    }

    public void Warn(string value)
    {
        ImportText.Text(value, "Import warning", 2000, true);
        if (string.IsNullOrWhiteSpace(value) || _warnings.Contains(value, StringComparer.Ordinal)) return;
        _warnings.Add(value);
        if (_warnings.Count > 32) throw ImportText.Invalid("More than 32 distinct ambiguities were reported. Split the import so each can be reviewed; none were silently removed.");
    }

    private void Canonicalize()
    {
        var prior = _nodes; var canonical = new Dictionary<string, PlannedNode>(StringComparer.Ordinal);
        var resolved = new Dictionary<string, string>(StringComparer.Ordinal); var visiting = new HashSet<string>();
        string Resolve(string key)
        {
            if (resolved.TryGetValue(key, out var known)) return known;
            if (!prior.TryGetValue(key, out var node)) throw ImportText.Invalid("A topic has a missing parent.");
            if (!visiting.Add(key)) throw ImportText.Invalid("The final topic hierarchy contains a cycle.");
            var parent = node.ParentKey is null ? null : Resolve(node.ParentKey);
            var path = node.ExistingNodeId is not null ? _existingPaths[node.ExistingNodeId] :
                ImportText.Path(parent is null ? "" : canonical[parent].Path, node.Title);
            var newKey = node.ExistingNodeId is not null ? ImportText.Key(node.ExistingNodeId, "e-") : ImportText.Key(path);
            var copy = node.Copy(); copy.Key = newKey; copy.ParentKey = parent; copy.Path = path;
            if (canonical.TryGetValue(newKey, out var duplicate)) Merge(duplicate, copy);
            else canonical.Add(newKey, copy);
            visiting.Remove(key); resolved[key] = newKey; return newKey;
        }
        foreach (var key in prior.Keys) Resolve(key);
        foreach (var node in canonical.Values) CheckExistingParent(node, canonical);
        _nodes = canonical;
    }

    private void CheckExistingParent(PlannedNode node, IReadOnlyDictionary<string, PlannedNode> nodes)
    {
        // Association is not a move. Backend application preserves the existing topic's parent.
        if (node.ExistingNodeId is not null && !_existing.ContainsKey(node.ExistingNodeId))
            throw ImportText.Invalid("A reused topic is outside the selected subtree.");
    }

    private string ExistingPath(string id, HashSet<string> visiting)
    {
        if (_existingPaths.TryGetValue(id, out var result)) return result;
        if (id == _input.TargetNodeId) return _existingPaths[id] = "";
        if (!visiting.Add(id) || _existing[id].ParentId is not { } parent || !_existing.ContainsKey(parent))
            throw AtlasProblem.Invalid("The supplied existing research hierarchy is incomplete or cyclic.");
        var path = ImportText.Path(ExistingPath(parent, visiting), _existing[id].Title);
        visiting.Remove(id); return _existingPaths[id] = path;
    }

    private void Merge(PlannedNode target, PlannedNode additional, bool requireSameParent = true)
    {
        if (target.ExistingNodeId != additional.ExistingNodeId && additional.ExistingNodeId is not null)
            throw ImportText.Invalid("Different existing topic IDs cannot be merged implicitly.");
        if (requireSameParent && target.ParentKey != additional.ParentKey)
        {
            // Root-level reuse of an existing topic may later gain its actual existing parent in the outline.
            if (target.ExistingNodeId is not null)
                Warn("More than one imported outline position associated with the same existing topic. Its material was consolidated without moving the existing topic.");
            else
                throw ImportText.Invalid("The same topic path was assigned conflicting parents.");
        }
        target.Summary = ImportText.MergeSummary(target.Summary, additional.Summary);
        if (target.Category == "investigation" && additional.Category != "investigation") target.Category = additional.Category;
        foreach (var note in additional.Notes) AddNote(target, note);
        foreach (var followUp in additional.FollowUps)
            if (!target.FollowUps.Any(x => x == followUp)) target.FollowUps.Add(followUp);
    }

    private static void AddNote(PlannedNode node, ImportNote note)
    {
        var duplicate = node.Notes.FindIndex(x => x.Kind == note.Kind && x.Text == note.Text && x.StartLine == note.StartLine && x.EndLine == note.EndLine);
        if (duplicate < 0) { node.Notes.Add(note); return; }
        var existing = node.Notes[duplicate];
        var urls = existing.SourceUrls.Concat(note.SourceUrls).Distinct(StringComparer.Ordinal).ToArray();
        if (urls.Length > 10) throw ImportText.Invalid("The merged evidence note has more than ten citation pointers. Split the import to retain them safely.");
        node.Notes[duplicate] = existing with { SourceUrls = urls };
    }

    private void CheckLimits()
    {
        if (_nodes.Count > ImportRules.MaxNodes || _nodes.Values.Sum(x => x.Notes.Count) > ImportRules.MaxNotes ||
            _nodes.Values.Sum(x => x.FollowUps.Count) > ImportRules.MaxFollowUps)
            throw ImportText.Invalid("The complete import exceeds 120 topics, 2,500 notes, or 200 follow-ups. Split the source into smaller imports. No retained evidence was truncated.");
    }

    private sealed class PlannedNode(string key, string? parentKey, string? existingNodeId, string title,
        string question, string summary, List<ImportNote> notes, List<ImportFollowUp> followUps, string path, string category = "investigation")
    {
        public string Key { get; set; } = key;
        public string? ParentKey { get; set; } = parentKey;
        public string? ExistingNodeId { get; } = existingNodeId;
        public string Title { get; } = title;
        public string Question { get; } = question;
        public string Summary { get; set; } = summary;
        public List<ImportNote> Notes { get; } = notes;
        public List<ImportFollowUp> FollowUps { get; } = followUps;
        public string Path { get; set; } = path;
        public string Category { get; set; } = category;
        public PlannedNode Copy() => new(Key, ParentKey, ExistingNodeId, Title, Question, Summary, [.. Notes], [.. FollowUps], Path, Category);
        public ImportPlanNode ToRecord() => new(Key, ParentKey, ExistingNodeId, Title, Question, Summary, Notes.ToArray(), FollowUps.ToArray(), Category);
    }
}
