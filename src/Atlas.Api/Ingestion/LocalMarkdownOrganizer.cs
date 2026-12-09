using System.Text;
using System.Text.RegularExpressions;

namespace Atlas.Api.Ingestion;

/// <summary>A local syntax/explicit-marker organizer, deliberately not presented as semantic AI analysis.</summary>
internal static class LocalMarkdownOrganizer
{
    private static readonly Regex Atx = new(@"^ {0,3}(#{1,6})(?:[ \t]+|$)(.*)$", RegexOptions.CultureInvariant);
    private static readonly Regex Fence = new(@"^ {0,3}(`{3,}|~{3,})(.*)$", RegexOptions.CultureInvariant);
    private static readonly Regex Marker = new(@"^\s*(?:[-*+]\s+|\d+[.)]\s+)?(?:\*\*)?(?<kind>working hypothesis|hypothesis|explicit decision|decision|rejected approach|rejected|ruled out|open question|unresolved question|contradiction|conflicting evidence|next steps?|action item|todo|finding|observation)(?:\*\*)?\s*:\s*(?:\*\*)?(?<text>.+)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static ImportPlan Organize(ImportAnalysisInput input, ImportDocument document,
        ImportAccumulator accumulator, CancellationToken ct)
    {
        var (sections, codeLines) = Sections(input.FileName, document, accumulator);
        var nodes = new List<ImportPlanNode>();
        foreach (var section in sections)
        {
            ct.ThrowIfCancellationRequested();
            var notes = SourceBlocks(document, section.StartLine, section.EndLine,
                line => codeLines[line - 1] ? "finding" : Classify(document.Lines[line - 1])).ToArray();
            var followUps = new List<ImportFollowUp>();
            for (var line = section.StartLine; line <= section.EndLine; line++)
            {
                if (codeLines[line - 1]) continue;
                var match = Marker.Match(document.Lines[line - 1]);
                if (!match.Success) continue;
                var kind = Classify(document.Lines[line - 1]);
                var text = match.Groups["text"].Value.Trim();
                var explicitInvestigation = kind == "openQuestion" || kind == "nextStep" &&
                    Regex.IsMatch(text, @"^(?:research|investigate|test|compare|evaluate|measure)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                if (!explicitInvestigation) continue;
                if (text.Length > 8000) throw ImportText.Invalid("An explicit follow-up exceeds 8,000 characters. Split it into smaller questions.");
                var title = text.Length <= 150 ? text : text[..147] + "…";
                if (text.Length > 150) accumulator.Warn("Some display titles were shortened to fit the topic interface. Their original wording remains in retained source excerpts.");
                followUps.Add(new(title, text, "The imported text explicitly identifies this as an unresolved question or next investigation. This is a pending proposal, not authorization to start research.", line, line));
            }
            nodes.Add(new(section.Key, section.ParentKey, null, section.Title,
                $"What does the imported material record about {section.Title}?",
                "Local Markdown organization of this section's own source passages. No semantic analysis or factual verification was performed.",
                notes, followUps));
        }
        var sourceChunk = new ImportDocumentChunk(1, 1, document.Lines.Length, document.Text, "");
        var description = $"Locally organized all {document.Lines.Length:N0} source lines using Markdown headings and explicit textual markers. The source is unverified; this demo does not perform semantic AI analysis, search, or verification.";
        accumulator.AddChunk(new(description, "Review the imported topics and explicit decisions, rejected approaches, open questions, and next steps. Unmarked prose remains unclassified source text.", nodes, []), sourceChunk, ct, local: true);
        accumulator.Warn("Demo organization uses headings and explicit markers only. It cannot infer topic meaning, reconcile competing statements, or determine whether a suggestion became a decision.");
        var explicitNotes = nodes.SelectMany(n => n.Notes).Where(n => n.Kind != "finding").OrderBy(n => n.StartLine).ToArray();
        var brief = new StringBuilder(description);
        brief.Append("\n\nResume by reviewing the source-backed notes. Their order is the source order, not a conclusion that later text superseded earlier decisions.");
        if (explicitNotes.Length > 0)
        {
            brief.Append($"\n\nExplicitly labelled items ({Math.Min(12, explicitNotes.Length)} of {explicitNotes.Length}; all are retained in their topics):\n");
            foreach (var note in explicitNotes.Take(12))
                brief.Append($"\n- {note.Kind}, lines {note.StartLine}–{note.EndLine}: {ImportText.Excerpt(note.Text, 550)}");
        }
        brief.Append($"\n\nPending follow-ups: {nodes.Sum(n => n.FollowUps.Count)}. Review and approve individually before any research runs.");
        return accumulator.Build(description, brief.ToString());
    }

    public static IEnumerable<ImportNote> SourceBlocks(ImportDocument document, int start, int end, Func<int, string> classify)
    {
        var buffer = new StringBuilder();
        var first = start; var last = start; var kind = "finding";
        var urls = new HashSet<string>(StringComparer.Ordinal);
        ImportNote Flush()
        {
            var label = kind == "finding" ? "Imported source excerpt (unclassified, unverified):\n" : $"Imported source excerpt (explicit {kind} marker; unverified):\n";
            var note = new ImportNote(kind, label + buffer, first, last, urls.ToArray());
            buffer.Clear(); urls.Clear(); return note;
        }
        for (var line = start; line <= end; line++)
        {
            var text = document.Lines[line - 1];
            var lineKind = classify(line);
            // Long source lines are preserved in consecutive exact text fragments, with the same line reference.
            var pieces = SplitExact(text, 7400);
            foreach (var piece in pieces)
            {
                var pieceUrls = ImportText.Urls(piece);
                if (pieceUrls.Length > 10 || pieceUrls.Any(u => u.Length > 2048))
                    throw ImportText.Invalid("A source passage exceeds the ten citation pointers per note or 2,048-character URL limit. Split the passage into smaller source lines.");
                if (buffer.Length > 0 && (lineKind != kind || buffer.Length + piece.Length + 1 > 7500 ||
                    urls.Concat(pieceUrls).Distinct(StringComparer.Ordinal).Count() > 10 || string.IsNullOrWhiteSpace(piece)))
                    yield return Flush();
                if (string.IsNullOrWhiteSpace(piece)) continue;
                if (buffer.Length == 0) { first = line; kind = lineKind; }
                else buffer.Append('\n');
                buffer.Append(piece); last = line;
                foreach (var url in pieceUrls) urls.Add(url);
                if (pieces.Count > 1) yield return Flush();
            }
        }
        if (buffer.Length > 0) yield return Flush();
    }

    private static List<string> SplitExact(string text, int maximum)
    {
        if (text.Length <= maximum) return [text];
        var parts = new List<string>(); var offset = 0;
        while (offset < text.Length)
        {
            var count = Math.Min(maximum, text.Length - offset);
            if (offset + count < text.Length)
            {
                var boundary = text.LastIndexOfAny([' ', '\t'], offset + count - 1, count);
                if (boundary > offset + count / 2) count = boundary - offset + 1;
            }
            parts.Add(text.Substring(offset, count)); offset += count;
        }
        return parts;
    }

    private static string Classify(string line)
    {
        var match = Marker.Match(line);
        if (!match.Success) return "finding";
        return match.Groups["kind"].Value.ToLowerInvariant() switch
        {
            "working hypothesis" or "hypothesis" => "hypothesis",
            "decision" or "explicit decision" => "decision",
            "rejected approach" or "rejected" or "ruled out" => "rejectedApproach",
            "open question" or "unresolved question" => "openQuestion",
            "contradiction" or "conflicting evidence" => "contradiction",
            "next step" or "next steps" or "action item" or "todo" => "nextStep",
            _ => "finding"
        };
    }

    private static (List<Section> Sections, bool[] CodeLines) Sections(string fileName, ImportDocument document, ImportAccumulator accumulator)
    {
        var headings = new List<(int Line, int HeaderEnd, int Level, string Title)>();
        var codeLines = new bool[document.Lines.Length];
        char? fenceCharacter = null; var fenceLength = 0;
        for (var i = 0; i < document.Lines.Length; i++)
        {
            var text = document.Lines[i];
            var fence = Fence.Match(text);
            if (fenceCharacter is not null)
            {
                codeLines[i] = true;
                if (fence.Success && fence.Groups[1].Value[0] == fenceCharacter && fence.Groups[1].Length >= fenceLength && string.IsNullOrWhiteSpace(fence.Groups[2].Value))
                    fenceCharacter = null;
                continue;
            }
            if (fence.Success && !(fence.Groups[1].Value[0] == '`' && fence.Groups[2].Value.Contains('`')))
            {
                fenceCharacter = fence.Groups[1].Value[0]; fenceLength = fence.Groups[1].Length; codeLines[i] = true; continue;
            }
            if (text.StartsWith("    ", StringComparison.Ordinal) || text.StartsWith('\t')) { codeLines[i] = true; continue; }
            var atx = Atx.Match(text);
            if (atx.Success)
            {
                var title = Regex.Replace(atx.Groups[2].Value, @"[ \t]+#+[ \t]*$", "").Trim();
                if (!string.IsNullOrWhiteSpace(title)) headings.Add((i + 1, i + 1, atx.Groups[1].Length, Title(title, accumulator)));
                continue;
            }
            if (i + 1 < document.Lines.Length && !string.IsNullOrWhiteSpace(text) &&
                Regex.IsMatch(document.Lines[i + 1], @"^ {0,3}(?:=+|-+)[ \t]*$", RegexOptions.CultureInvariant))
            {
                var level = document.Lines[i + 1].TrimStart()[0] == '=' ? 1 : 2;
                headings.Add((i + 1, i + 2, level, Title(text.Trim(), accumulator))); i++;
            }
        }
        if (fenceCharacter is not null) accumulator.Warn("An unclosed fenced code block was retained as source text; heading-like text inside it was not used to create topics.");
        var sections = new List<Section>();
        if (headings.Count == 0)
        {
            sections.Add(new("local-body", null, Title("Imported context · " + Path.GetFileNameWithoutExtension(fileName), accumulator), 1, document.Lines.Length));
            return (sections, codeLines);
        }
        if (headings[0].Line > 1 && document.Lines.Take(headings[0].Line - 1).Any(x => !string.IsNullOrWhiteSpace(x)))
            sections.Add(new("local-preamble", null, "Imported introduction", 1, headings[0].Line - 1));
        var stack = new Stack<(int Level, string Key)>();
        for (var i = 0; i < headings.Count; i++)
        {
            var heading = headings[i];
            while (stack.Count > 0 && stack.Peek().Level >= heading.Level) stack.Pop();
            var key = "local-section-" + i;
            sections.Add(new(key, stack.Count > 0 ? stack.Peek().Key : null, heading.Title, heading.Line,
                i + 1 < headings.Count ? headings[i + 1].Line - 1 : document.Lines.Length));
            stack.Push((heading.Level, key));
        }
        return (sections, codeLines);
    }

    private static string Title(string title, ImportAccumulator accumulator)
    {
        if (title.Length <= 160) return title;
        accumulator.Warn("Some display titles were shortened to fit the topic interface. Their original wording remains in retained source excerpts.");
        return title[..146] + "… [" + ImportText.Key(ImportText.Normalize(title))[2..10] + "]";
    }

    private sealed record Section(string Key, string? ParentKey, string Title, int StartLine, int EndLine);
}
