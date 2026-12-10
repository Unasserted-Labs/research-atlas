using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Atlas.Api.Data;
using Atlas.Api.Research;

namespace Atlas.Api.Ingestion;

public static class ImportRules
{
    public const int MaxBytes = 1_048_576;
    public const int MaxLineCharacters = 16_000;
    public const int MaxNodes = 120;
    public const int MaxNotes = 2_500;
    public const int MaxFollowUps = 200;
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly HashSet<string> Kinds = ConceptTaxonomy.NoteKinds;

    public static string ValidateFileName(string? name)
    {
        var result = InputRules.Text(name, "Markdown filename", 240);
        if (result.Any(char.IsControl) || result.IndexOfAny(['/', '\\']) >= 0 || result is "." or ".."
            || !(result.EndsWith(".md", StringComparison.OrdinalIgnoreCase) || result.EndsWith(".markdown", StringComparison.OrdinalIgnoreCase) || result.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)))
            throw AtlasProblem.Invalid("Use a plain .md, .markdown, or .txt filename without directory separators.");
        return result;
    }

    public static (string Hash, int Lines) ValidateMarkdown(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) throw AtlasProblem.Invalid("The Markdown file is empty.");
        if (Encoding.UTF8.GetByteCount(markdown) > MaxBytes)
            throw new AtlasProblem(413, "Markdown file too large", "Import a Markdown file of at most 1 MiB in UTF-8. Split a larger research export into separate files.");
        if (markdown.Contains('\0')) throw AtlasProblem.Invalid("The Markdown contains binary/null characters.");
        var lines = Lines(markdown);
        if (lines.Any(line => line.Length > MaxLineCharacters))
            throw AtlasProblem.Invalid("A Markdown line exceeds 16,000 characters. Wrap or split that line before importing.");
        return (Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(markdown))), lines.Length);
    }

    public static string[] Lines(string markdown) => markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
    public static string Slice(string markdown, int start, int end) => string.Join('\n', Lines(markdown).Skip(start - 1).Take(end - start + 1));
    public static string Excerpt(IReadOnlyList<string> lines, int start, int end, int maxCharacters = 1200)
    {
        var text = new StringBuilder(); var shortened = false;
        for (var index = start - 1; index < end; index++)
        {
            if (text.Length >= maxCharacters) { shortened = true; break; }
            var line = lines[index]; var remaining = maxCharacters - text.Length;
            if (line.Length > remaining) { text.Append(line.AsSpan(0, remaining)); shortened = true; break; }
            text.Append(line);
            if (index + 1 < end) text.Append('\n');
        }
        return text.ToString() + (shortened ? "\n[Excerpt shortened; open the original source for the full range.]" : "");
    }

    public static void Range(int start, int end, int lineCount)
    {
        if (start < 1 || end < start || end > lineCount)
            throw AtlasProblem.Invalid($"Evidence line ranges must be inclusive, start at 1, and remain within the {lineCount}-line source.");
    }

    public static IReadOnlyList<ImportPlanNode> ValidatePlan(ImportPlan? plan, int lineCount, HashSet<string> allowedExisting, string? markdown = null)
    {
        if (plan is null || plan.Nodes is null || plan.Warnings is null)
            throw AtlasProblem.Invalid("The import plan is incomplete.");
        InputRules.Text(plan.Summary, "Import summary", 12000, false);
        InputRules.Text(plan.ResumeBrief, "Resume brief", 16000, false);
        if (plan.Warnings.Count > 32 || plan.Warnings.Any(w => w is null || w.Length > 2000))
            throw AtlasProblem.Invalid("The plan has too many or oversized warnings.");
        if (plan.Nodes.Count is < 1 or > MaxNodes) throw AtlasProblem.Invalid($"The import plan must have 1 to {MaxNodes} topic entries.");
        var sourceLines = markdown is null ? null : Lines(markdown);
        var normalized = sourceLines is null ? null : string.Join('\n', sourceLines);
        var lineOffsets = sourceLines is null ? null : new int[sourceLines.Length + 1];
        if (sourceLines is not null)
            for (var index = 0; index < sourceLines.Length; index++) lineOffsets![index + 1] = lineOffsets[index] + sourceLines[index].Length + 1;
        var byKey = new Dictionary<string, ImportPlanNode>(StringComparer.Ordinal);
        var noteCount = 0; var followUpCount = 0;
        foreach (var node in plan.Nodes)
        {
            if (node is null || string.IsNullOrWhiteSpace(node.Key) || node.Key.Length > 128 || node.Key != node.Key.Trim() || !byKey.TryAdd(node.Key, node))
                throw AtlasProblem.Invalid("Import plan keys must be nonempty, unique identifiers of at most 128 characters.");
            InputRules.Text(node.Title, "Planned topic title", 160);
            InputRules.Text(node.Question, "Planned topic question", 8000);
            InputRules.Text(node.Summary, "Planned topic summary", 12000, false);
            ConceptTaxonomy.Require(node.Category);
            if (node.ExistingNodeId is not null && !allowedExisting.Contains(node.ExistingNodeId))
                throw AtlasProblem.Invalid("The plan references a topic outside the selected research scope.");
            if (node.Notes is null || node.FollowUps is null) throw AtlasProblem.Invalid("Every planned topic must include note and follow-up arrays.");
            noteCount += node.Notes.Count; followUpCount += node.FollowUps.Count;
            if (noteCount > MaxNotes || followUpCount > MaxFollowUps) throw AtlasProblem.Invalid("The import plan exceeds its note or follow-up limit. Split the source and retry.");
            foreach (var note in node.Notes)
            {
                if (note is null || !Kinds.Contains(note.Kind)) throw AtlasProblem.Invalid("The plan contains an unknown imported-note kind.");
                InputRules.Text(note.Text, "Imported note", 16000);
                Range(note.StartLine, note.EndLine, lineCount);
                if (note.SourceUrls is null || note.SourceUrls.Count > 10 || note.SourceUrls.Any(url => url is null || url.Length > 2048 || !InputRules.IsSourceUrl(url)))
                    throw AtlasProblem.Invalid("Imported citation pointers must be valid HTTP(S) URLs without embedded credentials, at most ten per note.");
                if (normalized is not null)
                {
                    var startOffset = lineOffsets![note.StartLine - 1];
                    var endOffset = Math.Min(lineOffsets[note.EndLine] - 1, normalized.Length);
                    foreach (var url in note.SourceUrls)
                        if (normalized.AsSpan(startOffset, endOffset - startOffset).IndexOf(url.AsSpan(), StringComparison.Ordinal) < 0)
                            throw AtlasProblem.Invalid("An imported citation URL does not appear in its cited original source lines.");
                }
            }
            foreach (var followUp in node.FollowUps)
            {
                if (followUp is null) throw AtlasProblem.Invalid("A planned follow-up is missing.");
                InputRules.Text(followUp.Title, "Follow-up title", 160);
                InputRules.Text(followUp.Question, "Follow-up question", 8000);
                InputRules.Text(followUp.Rationale, "Follow-up rationale", 1600, false);
                Range(followUp.StartLine, followUp.EndLine, lineCount);
                if (followUp.Origin is not ("source" or "inferred")) throw AtlasProblem.Invalid("Follow-up origin must be source or inferred.");
            }
        }
        var ordered = new List<ImportPlanNode>(); var visiting = new HashSet<string>(); var visited = new HashSet<string>();
        void Visit(ImportPlanNode node)
        {
            if (visited.Contains(node.Key)) return;
            if (!visiting.Add(node.Key)) throw AtlasProblem.Invalid("The import plan contains a parent cycle.");
            if (node.ParentKey is not null)
            {
                if (!byKey.TryGetValue(node.ParentKey, out var parent)) throw AtlasProblem.Invalid("A planned topic references a missing parent key.");
                Visit(parent);
            }
            visiting.Remove(node.Key); visited.Add(node.Key); ordered.Add(node);
        }
        foreach (var node in plan.Nodes) Visit(node);
        return ordered;
    }

    public static ImportPlan? Plan(MarkdownImport item) => item.PlanJson is null ? null : JsonSerializer.Deserialize<ImportPlan>(item.PlanJson, Json);
    public static ImportSummary Summary(MarkdownImport item) => new(item.Id, item.TargetNodeId, item.FileName, item.Status, item.Provider, item.Model,
        item.CompletedSteps, item.TotalSteps, item.CharacterCount, item.LineCount, item.CreatedAt, item.UpdatedAt, item.Error);
    public static ImportDetail Detail(MarkdownImport item) => new(item.Id, item.TargetNodeId, item.FileName, item.Status, item.Provider, item.Model,
        item.CompletedSteps, item.TotalSteps, item.CharacterCount, item.LineCount, item.CreatedAt, item.UpdatedAt, item.Error, Plan(item), item.AppliedNodeIds, item.Instructions, item.InstructionsVersion,
        JsonSerializer.Deserialize<ImportInstructionRevision[]>(item.InstructionsHistoryJson, Json) ?? []);
    public static string SourceUrl(string id, int start, int end) => $"/api/imports/{id}/source?startLine={start}&endLine={end}";
}
