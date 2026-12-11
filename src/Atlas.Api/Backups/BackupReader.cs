using System.Text;
using System.Text.Json;
using Atlas.Api.Data;
using Atlas.Api.Ingestion;
using Atlas.Api.Organization;
using Atlas.Api.Research;
using Atlas.Api.Workspaces;
using Atlas.Api.Campaigns;
using Atlas.Api.Context;
using Atlas.Api.Conversations;

namespace Atlas.Api.Backups;

internal static class BackupReader
{
    public const int MaxBytes = 64 * 1024 * 1024;
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { MaxDepth = 64 };

    public static BackupSnapshot Read(JsonElement value, string? name, ResearchLimits limits)
    {
        if (value.ValueKind != JsonValueKind.Object) throw AtlasProblem.Invalid("Choose an Atlas workspace JSON export.");
        if (Encoding.UTF8.GetByteCount(value.GetRawText()) > MaxBytes)
            throw new AtlasProblem(413, "Backup too large", "Restore a workspace JSON file of at most 64 MiB.");
        try
        {
            var version = Required(value, "formatVersion").GetInt32();
            if (version is < 1 or > 11) throw AtlasProblem.Invalid("This backup format is unsupported. Atlas accepts workspace format versions 1 through 11.");
            var state = Required(value, "state");
            var workspaceJson = Required(state, "workspace");
            RequireId(workspaceJson);
            var workspace = workspaceJson.Deserialize<Workspace>(Json) ?? throw AtlasProblem.Invalid("The backup has no workspace.");
            if (version >= 3)
            {
                Required(value, "goals"); Required(value, "activities"); Required(value, "goalLinks");
                foreach (var job in Array(state, "jobs")) RequireFields(job, "kind", "goalId", "originMessageId", "originConversationNodeId", "proposalId", "newFindingIds", "newSourceIds", "newNodeIds", "proposalIds", "reusedFindingIds", "reusedSourceIds", "reusedNodeIds", "reusedProposalIds");
                foreach (var proposal in Array(state, "proposals")) RequireFields(proposal, "goalId", "originMessageId", "originConversationNodeId", "originJobId", "originRequestId");
                foreach (var message in Array(value, "messages")) RequireFields(message, "goalId", "replyToMessageId", "clientRequestId", "responseStatus");
                foreach (var import in Array(value, "imports"))
                {
                    Required(import, "instructionsHash");
                    RequireFields(Required(import, "detail"), "instructions", "instructionsVersion", "instructionsHistory");
                }
            }
            if (version >= 4)
            {
                Required(value, "conversations");
                foreach (var message in Array(value, "messages")) RequireFields(message, "conversationId", "proposalIds");
                foreach (var goal in Array(value, "goals")) RequireFields(goal, "originConversationId");
                foreach (var activity in Array(value, "activities")) RequireFields(activity, "conversationId");
            }
            var nodeValues = Required(state, "nodes").EnumerateArray().ToArray();
            if (version >= 5) RequireFields(value, "campaigns", "campaignScopes", "campaignTasks", "campaignEvents", "campaignConversations");
            if (version >= 6) RequireFields(value, "chatAttachments", "conversationMemories");
            if (version >= 7)
            {
                Required(value, "conversationShares");
                foreach (var conversation in Array(value, "conversations")) RequireFields(conversation, "parentConversationId", "originMessageId");
            }
            if (version >= 8) RequireFields(value, "campaignInvocations", "campaignEvidenceReceipts", "campaignReviews", "campaignPolicies");
            if (version >= 9) foreach (var message in Array(value, "messages")) RequireFields(message, "discovery");
            if (version >= 10)
            {
                RequireFields(value, "campaignMilestones", "campaignHypotheses", "campaignExperiments", "campaignExperimentResults", "campaignResearchDecisions", "campaignReviewLineage");
                foreach (var milestone in Array(value, "campaignMilestones")) RequireFields(milestone,
                    "campaignId", "objectiveVersion", "title", "question", "successCriteria", "status", "outcomeSummary", "createdAt", "updatedAt");
                foreach (var hypothesis in Array(value, "campaignHypotheses")) RequireFields(hypothesis,
                    "campaignId", "milestoneId", "title", "statement", "status", "evidenceReceiptIds", "limitations", "createdAt", "updatedAt");
                foreach (var experiment in Array(value, "campaignExperiments")) RequireFields(experiment,
                    "campaignId", "milestoneId", "hypothesisId", "nodeId", "title", "question", "setup", "procedure", "measurements", "successCriteria", "failureCriteria",
                    "limitations", "requiredArtifacts", "priorExperimentId", "repeatReason", "specificationKey", "status", "reviewId", "createdAt");
                foreach (var result in Array(value, "campaignExperimentResults")) RequireFields(result,
                    "campaignId", "experimentId", "receiptId", "claimedOutcome", "observedOutcome", "codeRevision", "limitations", "artifactUrls", "receivedAt");
                foreach (var decision in Array(value, "campaignResearchDecisions")) RequireFields(decision,
                    "campaignId", "milestoneId", "reviewId", "action", "rationale", "question", "evidenceReceiptIds", "investigationTaskIds", "experimentIds", "createdAt");
                foreach (var lineage in Array(value, "campaignReviewLineage")) RequireFields(lineage,
                    "campaignId", "reviewId", "milestoneId", "investigationTaskIds", "newInvestigationTaskIds", "freshResearchPerformed");
            }
            if (version >= 11)
            {
                Required(value, "conversationExecutions");
                foreach (var execution in Array(value, "conversationExecutions"))
                {
                    RequireFields(execution, "workspaceId", "conversationId", "userMessageId", "assistantMessageId", "requestId", "kind", "attemptNumber", "status",
                        "createdAt", "startedAt", "completedAt", "updatedAt", "lastActivityAt", "activity", "partialContent", "error", "failureStage", "failureStatus",
                        "providerMode", "model", "providerResponseId", "usage", "invocations", "mode", "scopeNodeIds", "includeRelated", "unified", "contextProfile", "version");
                    foreach (var invocation in Array(execution, "invocations")) RequireFields(invocation, "ordinal", "responseId", "outcome", "usage");
                }
            }
            var nodes = Records<ResearchNode>(nodeValues);
            for (var i = 0; i < nodes.Count; i++)
            {
                nodes[i].Findings = Records<Finding>(Array(nodeValues[i], "findings"));
                nodes[i].Sources = Records<Source>(Array(nodeValues[i], "sources"));
            }
            var snapshot = new BackupSnapshot
            {
                FormatVersion = version, Workspace = workspace, Nodes = nodes,
                Proposals = Records<Proposal>(Array(state, "proposals")), Jobs = Records<ResearchJob>(Array(state, "jobs")),
                Messages = Records<ChatMessage>(Array(value, "messages")),
                Conversations = Records<Conversation>(Array(value, "conversations")),
                ConversationExecutions = version >= 11 ? Records<ConversationExecution>(Array(value, "conversationExecutions")) : [],
                ConversationShares = Records<ConversationShare>(Array(value, "conversationShares")),
                ChatAttachments = Records<ChatAttachment>(Array(value, "chatAttachments")),
                ConversationMemories = Records<ConversationMemory>(Array(value, "conversationMemories")),
                Campaigns = Records<ResearchCampaign>(Array(value, "campaigns")), CampaignScopes = Records<CampaignScope>(Array(value, "campaignScopes")),
                CampaignTasks = Records<CampaignTask>(Array(value, "campaignTasks")), CampaignEvents = Records<CampaignEvent>(Array(value, "campaignEvents")),
                CampaignRetries = Records<CampaignRetrySelection>(Array(value, "campaignRetries")),
                CampaignConversations = Records<CampaignConversationLink>(Array(value, "campaignConversations")),
                CampaignInvocations = Records<CampaignInvocation>(Array(value, "campaignInvocations")),
                CampaignEvidenceReceipts = Records<CampaignEvidenceReceipt>(Array(value, "campaignEvidenceReceipts")),
                CampaignReviews = Records<CampaignReviewReceipt>(Array(value, "campaignReviews")),
                CampaignPolicies = Array(value, "campaignPolicies").Select(p => p.Deserialize<CampaignPolicyState>(Json)
                    ?? throw AtlasProblem.Invalid("A campaign policy is missing.")).ToList(),
                CampaignMilestones = Records<CampaignMilestone>(Array(value, "campaignMilestones")),
                CampaignHypotheses = Records<CampaignHypothesis>(Array(value, "campaignHypotheses")),
                CampaignExperiments = Records<CampaignExperimentSpecification>(Array(value, "campaignExperiments")),
                CampaignExperimentResults = Records<CampaignExperimentResult>(Array(value, "campaignExperimentResults")),
                CampaignResearchDecisions = Records<CampaignResearchDecision>(Array(value, "campaignResearchDecisions")),
                CampaignReviewLineage = Records<CampaignReviewLineage>(Array(value, "campaignReviewLineage")),
                Calls = Records<ModelCall>(Array(value, "calls")),
                Goals = Records<ResearchGoal>(Array(value, "goals")), Activities = Records<ResearchActivity>(Array(value, "activities")),
                GoalLinks = Records<GoalProposalLink>(Array(value, "goalLinks")),
                Relations = Records<NodeRelation>(Array(value, "relations")),
                EvidenceLinks = Records<EvidenceLink>(Array(value, "evidenceLinks")),
                TreeChanges = Records<TreeChange>(Array(value, "treeChanges")),
                OrganizationPreviews = Records<OrganizationPreview>(Array(value, "organizationPreviews")),
                Imports = Array(value, "imports").Select(ReadImport).ToList()
            };
            ConversationBackupValidation.UpgradeLegacy(snapshot);
            Validate(snapshot, limits);
            var originalName = workspace.Name.Trim();
            const string restoredSuffix = " (restored)";
            var defaultName = originalName[..Math.Min(originalName.Length, 120 - restoredSuffix.Length)].TrimEnd() + restoredSuffix;
            workspace.Name = InputRules.Text(name ?? defaultName, "Restored workspace name", 120);
            snapshot.Warnings.Add("Restoration creates a separate workspace and consistently assigns new IDs. Existing workspaces are unchanged.");
            snapshot.Warnings.Add("Saved evidence and source labels are preserved as supplied; restoration does not independently verify claims or retrieve URLs.");
            if (snapshot.Jobs.Any(j => j.GoalId is null)) snapshot.Warnings.Add("Some historical research runs have no detailed causal provenance. Their origins and new/reused result IDs are preserved as unknown, not reconstructed.");
            if (version == 1) snapshot.Warnings.Add("Format 1 did not export model-request reservations or structural history. Those records cannot be reconstructed from this file.");
            if (snapshot.Jobs.Any(j => j.Status is "queued" or "running") || snapshot.Imports.Any(i => i.Status is "queued" or "analyzing")
                || snapshot.OrganizationPreviews.Any(p => p.Status is "queued" or "analyzing" or "ready")
                || snapshot.ConversationExecutions.Any(e => e.IsActive))
                snapshot.Warnings.Add("Unfinished work is restored without execution. Start or retry it explicitly when ready; organization drafts must be regenerated against the restored tree.");
            if (snapshot.ConversationExecutions.Any(e => e.IsActive))
                snapshot.Warnings.Add("Unfinished conversation responses are restored as interrupted, with their saved partial text and observed usage. Retry explicitly; restoration never resumes a model call.");
            if (snapshot.TreeChanges.Count > 0) snapshot.Warnings.Add("Structural history is retained for reference. New changes in the restored workspace have their own undo history.");
            return snapshot;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException or OverflowException)
        {
            throw AtlasProblem.Invalid("The backup contains malformed JSON fields or incompatible record types. Export a complete Atlas workspace and try again.");
        }
    }

    private static MarkdownImport ReadImport(JsonElement item)
    {
        var detailJson = Required(item, "detail"); RequireId(detailJson);
        var detail = detailJson.Deserialize<ImportDetail>(Json) ?? throw AtlasProblem.Invalid("An import record is incomplete.");
        var markdown = Required(item, "markdown").GetString() ?? "";
        var hash = Required(item, "contentHash").GetString();
        var validated = ImportRules.ValidateMarkdown(markdown);
        if (!string.Equals(hash, validated.Hash, StringComparison.OrdinalIgnoreCase))
            throw AtlasProblem.Invalid("An embedded Markdown document does not match its saved content hash.");
        if (detail.LineCount != validated.Lines || detail.CharacterCount != markdown.Length)
            throw AtlasProblem.Invalid("An embedded Markdown document has inconsistent line or character counts.");
        var instructions = InputRules.Text(detail.Instructions, "Import instructions", 8000, false);
        var instructionHash = ImportApplication.HashInstructions(instructions);
        if (item.TryGetProperty("instructionsHash", out var suppliedHash) && suppliedHash.GetString() != instructionHash)
            throw AtlasProblem.Invalid("Import instructions do not match their saved instruction hash.");
        return new MarkdownImport
        {
            Id = detail.Id, TargetNodeId = detail.TargetNodeId, FileName = ImportRules.ValidateFileName(detail.FileName),
            Markdown = markdown, ContentHash = validated.Hash, Status = detail.Status, Provider = detail.Provider,
            Instructions = instructions, InstructionsHash = instructionHash, InstructionsVersion = detail.InstructionsVersion,
            InstructionsHistoryJson = JsonSerializer.Serialize(detail.InstructionsHistory ?? [], Json),
            Model = detail.Model, Attempt = item.TryGetProperty("attempt", out var attempt) ? attempt.GetInt32() : 1,
            CompletedSteps = detail.CompletedSteps, TotalSteps = detail.TotalSteps, CharacterCount = detail.CharacterCount,
            LineCount = detail.LineCount, CreatedAt = detail.CreatedAt, UpdatedAt = detail.UpdatedAt, Error = detail.Error,
            PlanJson = detail.Plan is null ? null : JsonSerializer.Serialize(detail.Plan, Json), AppliedNodeIds = detail.AppliedNodeIds?.ToArray() ?? []
        };
    }

    private static void Validate(BackupSnapshot data, ResearchLimits limits)
    {
        if (data.Nodes.Count is < 1 || data.Nodes.Count > limits.MaxNodes)
            throw AtlasProblem.Invalid($"The backup must contain between 1 and {limits.MaxNodes} research nodes under the configured workspace limit.");
        if (data.Counts.Findings > 50_000 || data.Counts.Sources > 50_000 || data.Messages.Count > 50_000
            || data.Imports.Count > 1_000 || data.TreeChanges.Count > 10_000 || data.OrganizationPreviews.Count > 10_000
            || data.Goals.Count > 50_000 || data.Activities.Count > 200_000 || data.GoalLinks.Count > 200_000)
            throw AtlasProblem.Invalid("The backup exceeds the supported record limits. Restore a smaller workspace.");
        InputRules.Text(data.Workspace.Name, "Workspace name", 120);
        if (data.Workspace.StructureVersion < 0 || data.Workspace.StructureVersion == long.MaxValue)
            throw AtlasProblem.Invalid("The workspace has an invalid structural revision.");
        data.Workspace.Instructions = InputRules.Text(data.Workspace.Instructions, "Workspace instructions", 8000, false);
        var allIds = new HashSet<string>(StringComparer.Ordinal);
        void Unique(string? id)
        {
            if (string.IsNullOrWhiteSpace(id) || id.Length > 160 || !allIds.Add(id))
                throw AtlasProblem.Invalid("Every record in a backup must have a distinct, nonempty ID.");
        }
        Unique(data.Workspace.Id);
        foreach (var node in data.Nodes) { Unique(node.Id); foreach (var finding in node.Findings) Unique(finding.Id); foreach (var source in node.Sources) Unique(source.Id); }
        foreach (var id in data.Proposals.Select(p => p.Id).Concat(data.Jobs.Select(j => j.Id)).Concat(data.Messages.Select(m => m.Id))
            .Concat(data.Imports.Select(i => i.Id)).Concat(data.Calls.Select(c => c.Id)).Concat(data.Relations.Select(r => r.Id))
            .Concat(data.EvidenceLinks.Select(l => l.Id)).Concat(data.TreeChanges.Select(h => h.Id)).Concat(data.OrganizationPreviews.Select(p => p.Id))
            .Concat(data.Goals.Select(g => g.Id)).Concat(data.Activities.Select(a => a.Id)).Concat(data.GoalLinks.Select(l => l.Id)).Concat(data.Conversations.Select(c => c.Id))
            .Concat(CampaignBackupValidation.Ids(data)).Concat(ContextBackupValidation.Ids(data)).Concat(data.ConversationShares.Select(s => s.Id)).Concat(data.ConversationExecutions.Select(e => e.Id))) Unique(id);
        var nodes = data.Nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(data.Workspace.RootNodeId) || !nodes.TryGetValue(data.Workspace.RootNodeId, out var root) || root.ParentId is not null || root.Kind != "workspace"
            || data.Nodes.Count(n => n.ParentId is null || n.Kind == "workspace") != 1)
            throw AtlasProblem.Invalid("A backup must have exactly one workspace root, and every other node must belong beneath it.");
        var findings = data.Nodes.SelectMany(n => n.Findings).ToDictionary(f => f.Id, StringComparer.Ordinal);
        var sources = data.Nodes.SelectMany(n => n.Sources).ToDictionary(s => s.Id, StringComparer.Ordinal);
        var imports = data.Imports.ToDictionary(i => i.Id, StringComparer.Ordinal);
        void NodeId(string? id) { if (id is null || !nodes.ContainsKey(id)) throw AtlasProblem.Invalid("The backup contains a reference to a research node that is missing from this workspace."); }
        void WorkspaceId(string? id) { if (!string.IsNullOrEmpty(id) && id != data.Workspace.Id) throw AtlasProblem.Invalid("The backup contains records owned by another workspace."); }
        void Provenance(string? id, int? start, int? end)
        {
            if (id is null) { if (start is not null || end is not null) throw AtlasProblem.Invalid("An evidence line range has no original import document."); return; }
            if (!imports.TryGetValue(id, out var import) || start is null || end is null) throw AtlasProblem.Invalid("Imported evidence references a missing document or line range.");
            ImportRules.Range(start.Value, end.Value, import.LineCount);
        }
        foreach (var node in data.Nodes)
        {
            WorkspaceId(node.WorkspaceId);
            if (node.Kind is not ("workspace" or "topic")) throw AtlasProblem.Invalid("A research node has an unsupported kind.");
            node.Question ??= ""; node.Summary ??= "";
            if (!TreeRules.Categories.Contains(node.Category)) throw AtlasProblem.Invalid("A research node has an unsupported conceptual category.");
            InputRules.Text(node.Title, "Topic title", 160); InputRules.Text(node.Question, "Topic question", 8000, false);
            InputRules.Text(node.Summary, "Topic summary", 16_000, false);
            if (node.BudgetRootId is not null && node.BudgetRootId.Length > 0) NodeId(node.BudgetRootId);
            var seen = new HashSet<string>(); var cursor = node; var depth = 0;
            while (cursor.ParentId is not null)
            {
                if (!seen.Add(cursor.Id) || !nodes.TryGetValue(cursor.ParentId, out cursor!)) throw AtlasProblem.Invalid("The research tree contains a cycle or a missing parent.");
                if (++depth > limits.MaxDepth) throw AtlasProblem.Invalid($"The restored tree exceeds the configured depth limit of {limits.MaxDepth}.");
            }
            if (cursor.Id != root.Id || node.Depth != depth) throw AtlasProblem.Invalid("Research parent relationships and saved depths are inconsistent.");
            if (node.ArchivedAt is null && node.ParentId is not null && nodes[node.ParentId].ArchivedAt is not null)
                throw AtlasProblem.Invalid("An active research topic cannot have an archived parent. Restore or archive the complete branch before exporting.");
            foreach (var finding in node.Findings)
            {
                if (finding.NodeId != node.Id || finding.SourceIds is null || finding.SourceIds.Any(id => !sources.ContainsKey(id)))
                    throw AtlasProblem.Invalid("A finding has a missing source or does not belong to its containing topic.");
                InputRules.Text(finding.Text, "Finding", 32_000);
                InputRules.Text(finding.Kind, "Finding kind", 120);
                InputRules.Text(finding.Confidence, "Finding confidence", 120);
                Provenance(finding.ImportId, finding.StartLine, finding.EndLine);
            }
            foreach (var source in node.Sources)
            {
                if (source.NodeId != node.Id) throw AtlasProblem.Invalid("A source does not belong to its containing research topic.");
                source.Title ??= ""; source.Excerpt ??= "";
                source.Origin ??= "web";
                InputRules.Text(source.Title, "Source title", 1000, false); InputRules.Text(source.Excerpt, "Source excerpt", 32_000, false);
                var original = source.ImportId is not null && source.Url?.StartsWith($"/api/imports/{source.ImportId}/source", StringComparison.Ordinal) == true;
                if (!original && !InputRules.IsSourceUrl(source.Url)) throw AtlasProblem.Invalid("A source URL must be HTTP(S) or refer to its embedded original Markdown.");
                Provenance(source.ImportId, source.StartLine, source.EndLine);
            }
        }
        foreach (var item in data.Proposals)
        {
            NodeId(item.ParentNodeId); if (item.NodeId is not null) NodeId(item.NodeId);
            InputRules.Text(item.Title, "Proposal title", 160); InputRules.Text(item.Question, "Proposal question", 8000);
            item.Rationale = InputRules.Text(item.Rationale, "Proposal rationale", 4000, false);
            item.Origin ??= "suggested";
            if (item.Status is not ("pending" or "deferred" or "approved" or "rejected")) throw AtlasProblem.Invalid("A proposal has an unsupported status.");
            if (item.Status == "approved" && item.NodeId is null) throw AtlasProblem.Invalid("An approved proposal has no resulting research topic.");
        }
        foreach (var item in data.Jobs)
        {
            NodeId(item.NodeId);
            item.Provider ??= "";
            if (item.Status is not ("queued" or "running" or "completed" or "failed" or "cancelled")) throw AtlasProblem.Invalid("A research job has an unsupported status.");
        }
        foreach (var item in data.Messages)
        {
            NodeId(item.NodeId);
            InputRules.Text(item.Content, "Conversation message", item.Role == "user" ? ContextPolicy.MaxMessageCharacters : 128000);
            if (item.Role is not ("user" or "assistant") || item.Citations is null || item.ScopeNodeIds is null
                || item.Citations.Any(id => !sources.ContainsKey(id))) throw AtlasProblem.Invalid("A conversation contains an invalid role or missing citation.");
            foreach (var id in item.ScopeNodeIds) NodeId(id);
        }
        foreach (var item in data.Imports)
        {
            NodeId(item.TargetNodeId); foreach (var id in item.AppliedNodeIds) NodeId(id);
            item.Provider ??= ""; item.Model ??= "";
            if (item.Attempt < 1 || item.Status is not ("queued" or "analyzing" or "ready" or "applied" or "failed" or "cancelled")) throw AtlasProblem.Invalid("An import has an invalid attempt or status.");
            if (item.PlanJson is not null)
            {
                var plan = JsonSerializer.Deserialize<ImportPlan>(item.PlanJson, Json);
                // Existing association IDs must be real even if a reviewed hierarchy was later moved.
                ImportRules.ValidatePlan(plan, item.LineCount, nodes.Keys.ToHashSet(StringComparer.Ordinal), item.Markdown);
            }
            else if (item.Status is "ready" or "applied") throw AtlasProblem.Invalid("A ready or applied import is missing its analysis plan.");
        }
        if (data.Imports.GroupBy(i => (i.TargetNodeId, i.ContentHash, i.InstructionsHash)).Any(g => g.Count() > 1)) throw AtlasProblem.Invalid("The backup repeats the same imported source under one target.");
        foreach (var item in data.Calls) { NodeId(item.NodeId); NodeId(item.BudgetRootId); InputRules.Text(item.Kind, "Model request kind", 120); }
        foreach (var item in data.Relations)
        {
            WorkspaceId(item.WorkspaceId); NodeId(item.FromNodeId); NodeId(item.ToNodeId);
            item.Notes = InputRules.Text(item.Notes, "Relation notes", 4000, false);
            if (item.FromNodeId == item.ToNodeId || !TreeRules.RelationKinds.Contains(item.Kind)) throw AtlasProblem.Invalid("A semantic relationship has an invalid kind or identical endpoints.");
        }
        foreach (var item in data.EvidenceLinks)
        {
            WorkspaceId(item.WorkspaceId); NodeId(item.NodeId);
            item.Notes = InputRules.Text(item.Notes, "Evidence association notes", 4000, false);
            if ((item.FindingId is null) == (item.SourceId is null)
                || item.FindingId is not null && !findings.ContainsKey(item.FindingId)
                || item.SourceId is not null && !sources.ContainsKey(item.SourceId)) throw AtlasProblem.Invalid("An evidence association must reference one existing finding or source.");
        }
        if (data.Relations.Where(r => r.ArchivedAt is null).GroupBy(r => (r.FromNodeId, r.ToNodeId, r.Kind)).Any(g => g.Count() > 1))
            throw AtlasProblem.Invalid("The backup repeats an active semantic relationship between the same topics.");
        if (data.EvidenceLinks.Where(l => l.ArchivedAt is null).GroupBy(l => (l.NodeId, l.FindingId, l.SourceId)).Any(g => g.Count() > 1))
            throw AtlasProblem.Invalid("The backup repeats an active association to the same evidence.");
        foreach (var item in data.TreeChanges)
        {
            WorkspaceId(item.WorkspaceId);
            InputRules.Text(item.Kind, "History kind", 120);
            item.Reason = InputRules.Text(item.Reason, "History reason", 2000, false);
            if (item.BeforeJson is null || item.AfterJson is null) throw AtlasProblem.Invalid("Structural history is missing its saved snapshots.");
            if (item.BeforeVersion < 0 || item.AfterVersion <= item.BeforeVersion || item.AfterVersion > data.Workspace.StructureVersion)
                throw AtlasProblem.Invalid("Structural history has an invalid revision sequence.");
            using var before = JsonDocument.Parse(item.BeforeJson); using var after = JsonDocument.Parse(item.AfterJson);
        }
        var historyIds = data.TreeChanges.Select(h => h.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var item in data.OrganizationPreviews)
        {
            WorkspaceId(item.WorkspaceId); NodeId(item.TargetNodeId);
            InputRules.Text(item.Status, "Organization preview status", 120);
            item.Provider ??= ""; item.Model ??= ""; item.Instructions ??= "";
            if (item.HistoryId is not null && !historyIds.Contains(item.HistoryId)) throw AtlasProblem.Invalid("An organization preview refers to missing structural history.");
            if (item.PlanJson is not null) using (JsonDocument.Parse(item.PlanJson)) { }
        }
        ConversationExecutionBackup.Validate(data);
        WorkflowBackupValidation.Validate(data);
        ConversationBackupValidation.Validate(data);
        ContextBackupValidation.Validate(data);
        CampaignBackupValidation.Validate(data);
        DiscoveryBackup.Validate(data);
    }

    private static void RequireFields(JsonElement item, params string[] fields)
    {
        foreach (var field in fields)
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty(field, out _))
                throw AtlasProblem.Invalid($"The backup is missing required workflow field '{field}'.");
    }

    private static JsonElement Required(JsonElement item, string property) => item.ValueKind == JsonValueKind.Object
        && item.TryGetProperty(property, out var value) && value.ValueKind != JsonValueKind.Null ? value
        : throw AtlasProblem.Invalid($"The backup is missing '{property}'.");
    private static IEnumerable<JsonElement> Array(JsonElement item, string property) => item.TryGetProperty(property, out var value)
        ? value.EnumerateArray().ToArray() : [];
    private static void RequireId(JsonElement item)
    {
        var id = Required(item, "id").GetString();
        if (string.IsNullOrWhiteSpace(id) || id.Length > 160) throw AtlasProblem.Invalid("Every backup record must contain its original ID.");
    }
    private static List<T> Records<T>(IEnumerable<JsonElement> values) => values.Select(item =>
    {
        RequireId(item); return item.Deserialize<T>(Json) ?? throw AtlasProblem.Invalid("A backup record is empty.");
    }).ToList();
}
