using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Atlas.Api.Data;
using Atlas.Api.Research;
using Atlas.Api.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Api.Ingestion;

public sealed class ImportApplication(AtlasDb db, WorkRuntime runtime, ResearchLimits limits,
    IResearchEngine engine, ProposalService proposals, WorkspaceScope workspaceScope, WorkspaceActivity activity, WorkflowService workflow)
{
    public async Task<ImportDetail> CreateAsync(CreateImportRequest request, CancellationToken ct)
    {
        var submitted = engine.Info;
        await runtime.Writes.WaitAsync(ct);
        try
        {
            if (engine.Info.Mode != submitted.Mode || engine.Info.Model != submitted.Model)
                throw AtlasProblem.Conflict("The provider changed while the import was being submitted. Review it and upload again.");
            var item = await CreateUnderGateAsync(request, ct);
            await db.SaveChangesAsync(ct);
            return ImportRules.Detail(item);
        }
        finally { runtime.Writes.Release(); }
    }

    /// <summary>Stage an idempotent import for an already authorized human action. The caller
    /// must hold runtime.Writes and save this row together with its acceptance record.</summary>
    public async Task<MarkdownImport> CreateUnderGateAsync(CreateImportRequest request, CancellationToken ct)
    {
        var name = ImportRules.ValidateFileName(request.FileName);
        var (hash, lines) = ImportRules.ValidateMarkdown(request.Markdown);
        var instructions = InputRules.Text(request.Instructions, "Import instructions", 8000, required: false);
        var instructionsHash = HashInstructions(instructions);
        var target = await RequireNodeAsync(request.TargetNodeId, ct);
        if (await db.OrganizationPreviews.AnyAsync(p => p.WorkspaceId == target.WorkspaceId && (p.Status == "queued" || p.Status == "analyzing"), ct))
            throw AtlasProblem.Conflict("Finish or cancel the active organization preview before starting another import in this workspace.");
        var existing = db.Imports.Local.FirstOrDefault(i => i.TargetNodeId == target.Id && i.ContentHash == hash && i.InstructionsHash == instructionsHash)
            ?? await db.Imports.FirstOrDefaultAsync(i => i.TargetNodeId == target.Id && i.ContentHash == hash && i.InstructionsHash == instructionsHash, ct);
        if (existing is not null) return existing;
        var selected = engine.Info; RequireProvider(selected);
        var item = new MarkdownImport
        {
            TargetNodeId = target.Id, FileName = name, Markdown = request.Markdown, ContentHash = hash,
            CharacterCount = request.Markdown.Length, LineCount = lines, Provider = selected.Mode, Model = selected.Model,
            Instructions = instructions, InstructionsHash = instructionsHash
        };
        RecordInstructions(item);
        db.Imports.Add(item);
        return item;
    }

    public static string HashInstructions(string instructions) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(instructions))).ToLowerInvariant();
    private static void RecordInstructions(MarkdownImport item)
    {
        var revisions = JsonSerializer.Deserialize<List<ImportInstructionRevision>>(item.InstructionsHistoryJson, ImportRules.Json) ?? [];
        revisions.Add(new(item.InstructionsVersion, item.Attempt, item.Instructions, item.InstructionsHash, DateTime.UtcNow));
        item.InstructionsHistoryJson = JsonSerializer.Serialize(revisions, ImportRules.Json);
    }

    public async Task<IReadOnlyList<ImportSummary>> ListAsync(string? nodeId, CancellationToken ct)
    {
        var workspace = await workspaceScope.RequireAsync(ct, allowArchived: true);
        var workspaceNodes = db.Nodes.Where(n => n.WorkspaceId == workspace.Id).Select(n => n.Id);
        HashSet<string>? scopeIds = null;
        if (nodeId is not null)
        {
            await workspaceScope.RequireNodeAsync(nodeId, ct, allowArchived: true);
            var all = await db.Nodes.AsNoTracking().Where(n => n.WorkspaceId == workspace.Id).ToListAsync(ct);
            if (all.All(n => n.Id != nodeId)) throw AtlasProblem.NotFound("Research scope");
            scopeIds = ContextBuilder.Descendants(all, nodeId).Select(n => n.Id).ToHashSet();
        }
        // Avoid reading original Markdown and plans merely to draw the history list.
        var items = await db.Imports.AsNoTracking().Where(i => workspaceNodes.Contains(i.TargetNodeId)).OrderByDescending(i => i.CreatedAt).Select(i => new
        {
            Summary = new ImportSummary(i.Id, i.TargetNodeId, i.FileName, i.Status, i.Provider, i.Model,
                i.CompletedSteps, i.TotalSteps, i.CharacterCount, i.LineCount, i.CreatedAt, i.UpdatedAt, i.Error),
            i.AppliedNodeIds
        }).ToListAsync(ct);
        return items.Where(i => scopeIds is null || scopeIds.Contains(i.Summary.TargetNodeId)
            || i.AppliedNodeIds.Any(scopeIds.Contains)).Select(i => i.Summary).ToArray();
    }

    public async Task<ImportDetail> DetailAsync(string id, CancellationToken ct)
    {
        var workspace = await workspaceScope.RequireAsync(ct, allowArchived: true);
        var workspaceNodes = db.Nodes.Where(n => n.WorkspaceId == workspace.Id).Select(n => n.Id);
        var metadata = await db.Imports.AsNoTracking().Where(i => i.Id == id && workspaceNodes.Contains(i.TargetNodeId)).Select(i => new MarkdownImport
        {
            Id = i.Id, TargetNodeId = i.TargetNodeId, FileName = i.FileName, Status = i.Status,
            Provider = i.Provider, Model = i.Model, CompletedSteps = i.CompletedSteps, TotalSteps = i.TotalSteps,
            CharacterCount = i.CharacterCount, LineCount = i.LineCount, CreatedAt = i.CreatedAt, UpdatedAt = i.UpdatedAt,
            Error = i.Error, PlanJson = i.PlanJson, AppliedNodeIds = i.AppliedNodeIds,
            Instructions = i.Instructions, InstructionsHash = i.InstructionsHash, InstructionsVersion = i.InstructionsVersion,
            InstructionsHistoryJson = i.InstructionsHistoryJson
        }).SingleOrDefaultAsync(ct) ?? throw AtlasProblem.NotFound("Markdown import");
        return ImportRules.Detail(metadata);
    }

    public async Task<string> SourceAsync(string id, int? startLine, int? endLine, CancellationToken ct)
    {
        var item = await RequireAsync(id, ct, allowArchived: true);
        if (startLine is null && endLine is null) return item.Markdown;
        var start = startLine ?? 1; var end = endLine ?? item.LineCount;
        ImportRules.Range(start, end, item.LineCount);
        return ImportRules.Slice(item.Markdown, start, end);
    }

    public async Task<ImportDetail> CancelAsync(string id, CancellationToken ct)
    {
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var item = await RequireAsync(id, ct);
            if (item.Status == "applied") throw AtlasProblem.Conflict("This import was already applied. Cancelling cannot remove saved research.");
            if (item.Status is "queued" or "analyzing" or "ready")
            {
                item.Status = "cancelled"; item.UpdatedAt = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
                if (runtime.Running.TryGetValue(ImportWorker.ExecutionKey(item.Id, item.Attempt), out var running)) running.Cancel();
            }
            return ImportRules.Detail(item);
        }
        finally { runtime.Writes.Release(); }
    }

    public async Task<ImportDetail> RetryAsync(string id, CancellationToken ct, RetryImportRequest? request = null)
    {
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var item = await RequireAsync(id, ct);
            if (item.Status is not ("failed" or "cancelled")) throw AtlasProblem.Conflict("Only a failed or cancelled import can be retried.");
            var selected = engine.Info; RequireProvider(selected);
            var instructions = request?.Instructions is null ? item.Instructions : InputRules.Text(request.Instructions, "Import instructions", 8000, required: false);
            var instructionHash = HashInstructions(instructions);
            if (await db.Imports.AnyAsync(i => i.Id != item.Id && i.TargetNodeId == item.TargetNodeId && i.ContentHash == item.ContentHash && i.InstructionsHash == instructionHash, ct))
                throw AtlasProblem.Conflict("This document and these instructions already have an import in the selected scope. Open that import instead.");
            if (instructions != item.Instructions) item.InstructionsVersion++;
            item.Instructions = instructions; item.InstructionsHash = instructionHash;
            item.Attempt++; item.Status = "queued"; item.Provider = selected.Mode; item.Model = selected.Model;
            item.CompletedSteps = 0; item.TotalSteps = 0; item.Error = null; item.PlanJson = null; item.UpdatedAt = DateTime.UtcNow;
            RecordInstructions(item);
            await db.SaveChangesAsync(ct);
            return ImportRules.Detail(item);
        }
        finally { runtime.Writes.Release(); }
    }

    public async Task<ImportDetail> ApplyAsync(string id, ApplyImportRequest request, CancellationToken ct)
    {
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var item = await RequireAsync(id, ct);
            if (item.Status == "applied") return ImportRules.Detail(item);
            if (item.Status != "ready") throw AtlasProblem.Conflict("Wait for an import plan to be ready before applying it.");
            var workspace = await workspaceScope.RequireAsync(ct);
            await activity.EnsureIdleAsync(workspace.Id, ct);
            var allNodes = await db.Nodes.Where(n => n.WorkspaceId == workspace.Id && n.ArchivedAt == null).Include(n => n.Findings).Include(n => n.Sources).ToListAsync(ct);
            var target = allNodes.FirstOrDefault(n => n.Id == item.TargetNodeId) ?? throw AtlasProblem.NotFound("Import target");
            var allowed = ContextBuilder.Descendants(allNodes, target.Id).ToDictionary(n => n.Id);
            var plan = ImportRules.Plan(item) ?? throw AtlasProblem.Invalid("The saved import plan is missing.");
            var ordered = ImportRules.ValidatePlan(plan, item.LineCount, allowed.Keys.ToHashSet(), item.Markdown);
            if (request.Nodes is null || request.Nodes.Count != ordered.Count)
                throw AtlasProblem.Invalid("Supply exactly one review choice for every planned topic.");
            var choices = new Dictionary<string, ImportNodeChoice>();
            foreach (var choice in request.Nodes)
                if (choice is null || string.IsNullOrEmpty(choice.Key) || !choices.TryAdd(choice.Key, choice))
                    throw AtlasProblem.Invalid("Review choices must have unique, nonempty plan keys.");
            if (ordered.Any(n => !choices.ContainsKey(n.Key))) throw AtlasProblem.Invalid("The review choices do not match this stored plan.");

            // Resolve and validate the complete tree before adding a single entity or note.
            var resolved = new Dictionary<string, ResearchNode>(); var skipped = new HashSet<string>();
            var created = new List<ResearchNode>();
            foreach (var entry in ordered)
            {
                var choice = choices[entry.Key];
                if (!choice.Included || entry.ParentKey is not null && skipped.Contains(entry.ParentKey)) { skipped.Add(entry.Key); continue; }
                var title = InputRules.Text(choice.Title, "Reviewed topic title", 160);
                var category = ConceptTaxonomy.Require(choice.Category ?? entry.Category);
                var parent = entry.ParentKey is null ? target : resolved[entry.ParentKey];
                ResearchNode selected;
                if (choice.ExistingNodeId is not null)
                {
                    if (!allowed.TryGetValue(choice.ExistingNodeId, out selected!)) throw AtlasProblem.Invalid("An existing-topic choice is outside the selected import scope.");
                    // Existing titles, questions and summaries are intentionally not overwritten.
                }
                else
                {
                    if (parent.Depth >= limits.MaxDepth) throw AtlasProblem.Conflict($"Applying this plan would exceed the maximum research depth of {limits.MaxDepth}.");
                    selected = new() { WorkspaceId = target.WorkspaceId, ParentId = parent.Id, Depth = parent.Depth + 1, Title = title, Question = entry.Question,
                        Summary = "", Status = "idle", Category = category };
                    selected.BudgetRootId = parent.Kind == "workspace" ? selected.Id : parent.BudgetRootId;
                    created.Add(selected);
                }
                resolved.Add(entry.Key, selected);
            }
            if (resolved.Count == 0) throw AtlasProblem.Invalid("Include at least one topic to apply this import.");
            if (await db.Nodes.CountAsync(n => n.WorkspaceId == workspace.Id, ct) + created.Count > limits.MaxNodes)
                throw AtlasProblem.Conflict($"Applying this plan would exceed the workspace limit of {limits.MaxNodes} research nodes.");

            var partial = skipped.Count > 0;
            var excludedRanges = ordered.Where(n => skipped.Contains(n.Key))
                .SelectMany(n => n.Notes.Select(note => (note.StartLine, note.EndLine))
                    .Concat(n.FollowUps.Select(followUp => (followUp.StartLine, followUp.EndLine)))).ToArray();
            bool OverlapsExcluded(int start, int end) => partial && excludedRanges.Any(range => start <= range.EndLine && end >= range.StartLine);
            if (partial)
            {
                foreach (var node in created) node.Question = $"Resume the accepted imported notes for {node.Title}.";
            }
            else
            {
                foreach (var entry in ordered)
                    if (resolved.TryGetValue(entry.Key, out var node) && created.Contains(node) && !string.IsNullOrWhiteSpace(entry.Summary))
                        node.Summary = "Imported context (unverified): " + entry.Summary;
            }
            db.Nodes.AddRange(created);
            var now = DateTime.UtcNow; var omittedPassages = 0;
            var originalLines = ImportRules.Lines(item.Markdown);
            var touched = new HashSet<string>();
            var sharedFindings = allNodes.SelectMany(n => n.Findings).Where(f => f.ImportId == item.Id)
                .GroupBy(f => (f.Kind, f.Text, f.StartLine, f.EndLine)).ToDictionary(g => g.Key, g => g.First());
            var sharedSources = allNodes.SelectMany(n => n.Sources).Where(s => s.ImportId == item.Id)
                .GroupBy(s => (s.Origin, s.Url)).ToDictionary(g => g.Key, g => g.First());
            var existingLinks = await db.EvidenceLinks.Where(l => l.WorkspaceId == workspace.Id && l.ArchivedAt == null).ToListAsync(ct);
            var linkKeys = existingLinks.Select(l => (l.NodeId, l.FindingId, l.SourceId)).ToHashSet();
            var linksAdded = false;
            void Link(ResearchNode node, string? findingId, string? sourceId)
            {
                if (!linkKeys.Add((node.Id, findingId, sourceId))) return;
                db.EvidenceLinks.Add(new() { WorkspaceId = workspace.Id, NodeId = node.Id, FindingId = findingId, SourceId = sourceId,
                    Notes = $"Shared imported evidence from {item.FileName}; original record and provenance retained." });
                linksAdded = true;
            }
            void AddNote(ResearchNode node, string kind, string text, int start, int end, IReadOnlyList<string> urls, bool includeRawExcerpt = true)
            {
                if (string.IsNullOrWhiteSpace(text)) return;
                var tagged = $"Imported {kind} (unverified): {text.Trim()}";
                var sourceUrl = ImportRules.SourceUrl(item.Id, start, end);
                if (!sharedSources.TryGetValue(("importedMarkdown", sourceUrl), out var source))
                {
                    var excerpt = includeRawExcerpt ? ImportRules.Excerpt(originalLines, start, end)
                        : "Generated resume summary from the reviewed imported material. The original remains available at the source link; no unselected source text is included here.";
                    source = new() { NodeId = node.Id, Title = $"Imported: {item.FileName} · lines {start}–{end}", Url = sourceUrl,
                        Excerpt = "Original imported Markdown, unverified.\n" + excerpt, Origin = "importedMarkdown", ImportId = item.Id,
                        StartLine = start, EndLine = end, ImportedAt = now, RetrievedAt = now };
                    node.Sources.Add(source);
                    sharedSources.Add((source.Origin, source.Url), source);
                }
                else if (includeRawExcerpt && source.Excerpt.Contains("Generated resume summary", StringComparison.Ordinal))
                    source.Excerpt = "Original imported Markdown, unverified.\n" + ImportRules.Excerpt(originalLines, start, end);
                if (source.NodeId != node.Id) Link(node, null, source.Id);
                var sourceIds = new List<string> { source.Id };
                foreach (var url in urls.Distinct(StringComparer.Ordinal))
                {
                    if (!sharedSources.TryGetValue(("importedCitation", url), out var pointer))
                    {
                        pointer = new() { NodeId = node.Id, Title = $"Unverified citation imported from {item.FileName}", Url = url,
                            Excerpt = $"Citation pointer in the imported material, lines {start}–{end}. Atlas has not fetched or verified this page.",
                            Origin = "importedCitation", ImportId = item.Id, StartLine = start, EndLine = end, ImportedAt = now, RetrievedAt = now };
                        node.Sources.Add(pointer);
                        sharedSources.Add((pointer.Origin, pointer.Url), pointer);
                    }
                    if (pointer.NodeId != node.Id) Link(node, null, pointer.Id);
                    sourceIds.Add(pointer.Id);
                }
                var findingKey = (kind, tagged, (int?)start, (int?)end);
                if (sharedFindings.TryGetValue(findingKey, out var shared))
                {
                    shared.SourceIds = shared.SourceIds.Concat(sourceIds).Distinct().ToArray();
                    if (shared.NodeId != node.Id) Link(node, shared.Id, null);
                }
                else
                {
                    var finding = new Finding { NodeId = node.Id, Kind = kind, Text = tagged, Confidence = "low", SourceIds = sourceIds.ToArray(),
                        ImportId = item.Id, StartLine = start, EndLine = end, CreatedAt = now };
                    node.Findings.Add(finding); sharedFindings.Add(findingKey, finding);
                }
                node.UpdatedAt = now; touched.Add(node.Id);
            }
            // The document-level resume brief remains in its target scope, without replacing
            // an existing summary or promoting imported claims into verified research.
            if (!partial)
            {
                AddNote(target, "resumeBrief", plan.ResumeBrief, 1, item.LineCount, [], false);
                AddNote(target, "finding", plan.Summary, 1, item.LineCount, [], false);
            }
            // A partial import excludes the global plan brief: it may summarize rejected
            // branches. Only accepted per-topic summaries and source ranges enter context.
            ResearchGoal? importGoal = null;
            foreach (var entry in ordered)
            {
                if (!resolved.TryGetValue(entry.Key, out var node)) continue;
                var start = entry.Notes.Count > 0 ? entry.Notes.Min(n => n.StartLine) : 1;
                var end = entry.Notes.Count > 0 ? entry.Notes.Max(n => n.EndLine) : item.LineCount;
                if (!partial) AddNote(node, "resumeBrief", entry.Summary, start, end, [], false);
                foreach (var note in entry.Notes)
                {
                    if (OverlapsExcluded(note.StartLine, note.EndLine)) { omittedPassages++; continue; }
                    AddNote(node, note.Kind, note.Text, note.StartLine, note.EndLine, note.SourceUrls);
                }
                var acceptedFollowUps = entry.FollowUps.Where(f => !OverlapsExcluded(f.StartLine, f.EndLine)).ToArray();
                omittedPassages += entry.FollowUps.Count - acceptedFollowUps.Length;
                var followUps = acceptedFollowUps.Select(f => new SuggestedTopic(f.Title, f.Question,
                    $"{(f.Origin == "inferred" ? "Inferred research gap; source premises are imported and unverified" : "Explicit source follow-up; imported and unverified")}; {item.FileName}, lines {f.StartLine}–{f.EndLine}. Original: {ImportRules.SourceUrl(item.Id, f.StartLine, f.EndLine)}\n{f.Rationale}")).ToArray();
                if (followUps.Length > 0)
                {
                    importGoal ??= await workflow.StageRequestedAsync(target, $"Resume imported research from {item.FileName}.", "import", ct, originImportId: item.Id);
                    var proposed = await proposals.AppendPendingAsync(node, followUps, ct, ImportRules.MaxFollowUps, preserveAtDepthLimit: true,
                        origin: new(importGoal.Id, ConversationNodeId: target.Id, Origin: "source"));
                    foreach (var proposal in proposed.Where(p => db.Entry(p).State == EntityState.Added))
                        proposal.Origin = acceptedFollowUps.FirstOrDefault(f => f.Question.Trim() == proposal.Question)?.Origin ?? "source";
                    await workflow.StageProposalsAsync(node, importGoal, proposed, ct);
                }
                touched.Add(node.Id);
            }
            if (partial)
            {
                var warnings = plan.Warnings.ToList();
                warnings.Add("Partial import: generated global/topic summaries and new-topic questions were omitted from saved context because they may describe excluded branches. Reviewed titles and accepted notes are retained; the complete original and analysis plan remain available.");
                if (omittedPassages > 0) warnings.Add($"Partial import: {omittedPassages} accepted note/follow-up passages overlapped excluded-topic source ranges and were omitted from saved context. Review the preserved original to split shared passages into a separate import if needed.");
                item.PlanJson = JsonSerializer.Serialize(plan with { Warnings = warnings }, ImportRules.Json);
            }
            item.AppliedNodeIds = touched.ToArray(); item.Status = "applied"; item.UpdatedAt = now;
            if (created.Count > 0 || linksAdded) workspace.StructureVersion++;
            // EF commits every new node, source, note, proposal, and import status in one transaction.
            await db.SaveChangesAsync(ct);
            return ImportRules.Detail(item);
        }
        finally { runtime.Writes.Release(); }
    }

    private async Task<MarkdownImport> RequireAsync(string id, CancellationToken ct, bool allowArchived = false)
    {
        var workspace = await workspaceScope.RequireAsync(ct, allowArchived);
        var nodes = db.Nodes.Where(n => n.WorkspaceId == workspace.Id).Select(n => n.Id);
        var item = await db.Imports.FirstOrDefaultAsync(i => i.Id == id && nodes.Contains(i.TargetNodeId), ct)
            ?? throw AtlasProblem.NotFound("Markdown import");
        if (!allowArchived) await workspaceScope.RequireNodeAsync(item.TargetNodeId, ct);
        return item;
    }
    private Task<ResearchNode> RequireNodeAsync(string id, CancellationToken ct) => workspaceScope.RequireNodeAsync(id, ct);
    private static void RequireProvider(EngineInfo selected)
    {
        if (!selected.Configured) throw new AtlasProblem(503, "Provider not connected", "Connect the selected provider or use Demo before analyzing an import.");
    }
}

public static class ImportEndpoints
{
    public static WebApplication MapImportEndpoints(this WebApplication app)
    {
        app.MapPost("/api/imports", (CreateImportRequest request, ImportApplication application, CancellationToken ct) => application.CreateAsync(request, ct));
        app.MapGet("/api/imports", (string? nodeId, ImportApplication application, CancellationToken ct) => application.ListAsync(nodeId, ct));
        app.MapGet("/api/imports/{id}", (string id, ImportApplication application, CancellationToken ct) => application.DetailAsync(id, ct));
        app.MapGet("/api/imports/{id}/source", async (string id, int? startLine, int? endLine, ImportApplication application, HttpContext context, CancellationToken ct) =>
        {
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers.CacheControl = "no-store";
            return Results.Text(await application.SourceAsync(id, startLine, endLine, ct), "text/plain; charset=utf-8");
        });
        app.MapPost("/api/imports/{id}/apply", (string id, ApplyImportRequest request, ImportApplication application, CancellationToken ct) => application.ApplyAsync(id, request, ct));
        app.MapPost("/api/imports/{id}/cancel", (string id, ImportApplication application, CancellationToken ct) => application.CancelAsync(id, ct));
        app.MapPost("/api/imports/{id}/retry", (string id, RetryImportRequest? request, ImportApplication application, CancellationToken ct) => application.RetryAsync(id, ct, request));
        return app;
    }
}
