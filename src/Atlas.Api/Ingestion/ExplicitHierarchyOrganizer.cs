using System.Text.RegularExpressions;

namespace Atlas.Api.Ingestion;

/// <summary>Honors a supplied outline as data; it does not execute the source or claim semantic certainty.</summary>
internal static class ExplicitHierarchyOrganizer
{
    private static readonly Regex Intent = new(@"\b(?:research tree|decision map|taxonomy|proposed hierarchy|concept hierarchy|knowledge map|research outline|proposed research structure)\b", RegexOptions.IgnoreCase);
    private static readonly Regex Stopwords = new(@"^(?:the|and|for|with|from|into|this|that|original|current|research|proposed|source|test|tests|experiment|experiments|results|archive|history|approach|approaches|implementation|implemented|model|models|based|vs|use|using|one|two|new|next|dec)$", RegexOptions.IgnoreCase);

    public static ImportPlan? TryOrganize(ImportAnalysisInput input, ImportDocument document, ImportAccumulator accumulator,
        IReadOnlyList<LocalMarkdownOrganizer.Section> sections, bool[] codeLines, CancellationToken ct)
    {
        var outlines = Extract(document);
        if (outlines.Count == 0) return null;
        var nodes = new List<ImportPlanNode>(); var byOutline = new Dictionary<int, string>();
        var skippedArtifacts = new HashSet<int>(); var outlineLines = outlines.Select(x => x.Line).ToHashSet();
        var inferredClassification = 0;
        foreach (var entry in outlines)
        {
            ct.ThrowIfCancellationRequested();
            if (LocalMarkdownOrganizer.ArtifactKind(entry.Title) is not null || entry.Parent is not null && skippedArtifacts.Contains(entry.Parent.Value))
            { skippedArtifacts.Add(entry.Index); continue; }
            var parent = entry.Parent is not null ? byOutline.GetValueOrDefault(entry.Parent.Value) : null;
            var key = "outline-" + entry.Index; byOutline[entry.Index] = key;
            var title = LocalMarkdownOrganizer.Title(entry.Title, accumulator);
            var category = ConceptTaxonomy.LocalCategory(title, entry.Depth == 0 ? 0 : entry.Depth == 1 ? 0 : 1);
            nodes.Add(new(key, parent, null, title, $"What does the supplied research record about {title}?",
                "Concept and parent relationship copied from the supplied proposed research hierarchy; its status remains an organizational proposal.",
                [new("finding", "Imported organizational intent (unverified source excerpt):\n" + document.Lines[entry.Line - 1], entry.Line, entry.Line, ImportText.Urls(document.Lines[entry.Line - 1]))], [], category));
        }
        if (nodes.Count == 0) return null;
        var root = nodes[0].Key;
        var keywords = nodes.ToDictionary(n => n.Key, n => Terms(n.Title));
        var sectionArtifact = new Dictionary<string, string?>();
        foreach (var section in sections)
        {
            ct.ThrowIfCancellationRequested();
            var artifact = LocalMarkdownOrganizer.ArtifactKind(section.Title) ?? (section.ParentKey is null ? null : sectionArtifact.GetValueOrDefault(section.ParentKey));
            sectionArtifact[section.Key] = artifact;
            var titleTerms = Terms(section.Title);
            var sourceTerms = Terms(string.Join('\n', document.Lines.Skip(section.StartLine - 1).Take(Math.Min(section.EndLine - section.StartLine + 1, 12))));
            var scored = nodes.Select(n => (Node: n, Score: keywords[n.Key].Sum(term => titleTerms.Contains(term) ? 8 : sourceTerms.Contains(term) ? 1 : 0)))
                .OrderByDescending(x => x.Score).ThenByDescending(x => x.Node.ParentKey is not null).ToArray();
            var selected = scored[0].Score >= 2 ? scored[0].Node.Key : root;
            if (selected != root) inferredClassification++;
            // Assignment is deterministic lexical navigation, not a claim that measurements were verified.
            var index = nodes.FindIndex(n => n.Key == selected); var node = nodes[index];
            var notes = new List<ImportNote>(); var block = -1;
            for (var line = section.StartLine; line <= section.EndLine + 1; line++)
            {
                var keep = line <= section.EndLine && (!outlineLines.Contains(line) || skippedArtifacts.Any(i => outlines[i].Line == line));
                if (keep && block < 0) block = line;
                if (!keep && block >= 0)
                {
                    notes.AddRange(LocalMarkdownOrganizer.SourceBlocks(document, block, line - 1,
                        sourceLine => codeLines[sourceLine - 1] ? artifact ?? "finding" : LocalMarkdownOrganizer.WithArtifact(document.Lines[sourceLine - 1], artifact)));
                    block = -1;
                }
            }
            var followUps = LocalMarkdownOrganizer.FollowUps(document, section.StartLine, section.EndLine, node.Title, codeLines, accumulator, section.Title);
            nodes[index] = node with { Notes = node.Notes.Concat(notes).ToArray(), FollowUps = node.FollowUps.Concat(followUps).ToArray() };
        }
        var summary = $"Locally organized the complete {document.Lines.Length:N0}-line document using its explicit proposed research hierarchy. Concept categories and {inferredClassification} section associations use deterministic title/keyword rules. Claims, historical measurements and decisions remain unverified; no semantic model or web search was used.";
        var full = new ImportDocumentChunk(1, 1, document.Lines.Length, document.Text, "");
        accumulator.AddChunk(new(summary, "Review the supplied conceptual hierarchy, attached chronological experiments and decisions, and clearly labelled source/inferred pending research gaps. Original line ranges preserve provenance and conflicting historical claims.", nodes, []), full, ct, local: true);
        accumulator.Warn("Demo honored the supplied explicit hierarchy, including fenced or bulleted outlines. Section-to-concept associations and categories use local keyword rules and require review; ambiguous material stays attached to the outline root.");
        accumulator.Warn("Experiments, benchmarks, papers and decision registers are attached source notes, not extra chronological concept branches. Their original wording, dates, source references and contradictory claims are retained.");
        return accumulator.Build(summary, "Resume from the proposed conceptual outline. Review attached decisions, rejected approaches, historical experiments and benchmark limitations in their original source order; a later passage is not automatically authoritative. Explicit questions and locally inferred validation gaps remain pending approval. All imported claims are unverified.");
    }

    private static List<OutlineEntry> Extract(ImportDocument document)
    {
        var result = new List<OutlineEntry>(); var stack = new Stack<(int Depth, int Index)>();
        var intent = false; var inFence = false; var candidate = new List<(int Line, int Depth, string Title)>();
        var fenceCharacter = '\0'; var fenceLength = 0;
        void Flush()
        {
            if (candidate.Count >= 2 && candidate.Any(x => x.Depth > 0))
            {
                stack.Clear();
                foreach (var entry in candidate)
                {
                    while (stack.Count > 0 && stack.Peek().Depth >= entry.Depth) stack.Pop();
                    var index = result.Count; result.Add(new(index, entry.Line, entry.Depth, entry.Title, stack.Count == 0 ? null : stack.Peek().Index));
                    stack.Push((entry.Depth, index));
                }
            }
            candidate.Clear();
        }
        for (var i = 0; i < document.Lines.Length; i++)
        {
            var line = document.Lines[i];
            var fence = Regex.Match(line, @"^ {0,3}(`{3,}|~{3,})(.*)$");
            if (fence.Success)
            {
                if (!inFence) { inFence = true; fenceCharacter = fence.Groups[1].Value[0]; fenceLength = fence.Groups[1].Length; }
                else if (fence.Groups[1].Value[0] == fenceCharacter && fence.Groups[1].Length >= fenceLength && string.IsNullOrWhiteSpace(fence.Groups[2].Value))
                { inFence = false; Flush(); }
                continue;
            }
            if (!inFence && Regex.IsMatch(line, @"^ {0,3}#{1,6}\s")) { Flush(); intent = Intent.IsMatch(line); continue; }
            if (!intent) continue;
            var branch = line.IndexOfAny(['├', '└']);
            if (branch >= 0)
            {
                var title = Regex.Replace(line[(branch + 1)..], @"^[─━—\- ]+", "").Trim();
                if (title.Length > 0) candidate.Add((i + 1, branch / 4 + 1, Clean(title)));
                continue;
            }
            var bullet = Regex.Match(line, @"^(?<space>\s*)(?:[-*+]\s+|\d+[.)]\s+)(?<title>\S.*)$");
            if (bullet.Success)
            {
                candidate.Add((i + 1, bullet.Groups["space"].Value.Replace("\t", "    ").Length / 2, Clean(bullet.Groups["title"].Value))); continue;
            }
            if (inFence && candidate.Count == 0 && !string.IsNullOrWhiteSpace(line) && !line.Contains('│'))
                candidate.Add((i + 1, 0, Clean(line)));
        }
        Flush(); return result;
    }
    private static string Clean(string title) => Regex.Replace(title.Trim().Trim('*', '`'), @"^\d+(?:\.\d+)*\.?\s+", "").Trim();
    private static HashSet<string> Terms(string value) => Regex.Matches(value.ToLowerInvariant(), @"[\p{L}\p{N}]{3,}")
        .Select(m => m.Value).Where(term => !Stopwords.IsMatch(term)).Select(term => term.EndsWith('s') && term.Length > 4 ? term[..^1] : term).ToHashSet(StringComparer.Ordinal);
    private sealed record OutlineEntry(int Index, int Line, int Depth, string Title, int? Parent);
}
