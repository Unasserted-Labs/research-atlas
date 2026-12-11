using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Atlas.Api.Data;
using Atlas.Api.Ingestion;
using Atlas.Api.Research;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Atlas.Api.Tests;

public sealed class ResearchWorkflowTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static async Task<T> Success<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }
    private static async Task<ResearchActivity[]> Activity(HttpClient client, string node) =>
        (await client.GetFromJsonAsync<ResearchActivity[]>($"/api/nodes/{node}/activity"))!;
    private static async Task<ResearchJob> WaitJob(HttpClient client, string id, string status = "completed")
    {
        for (var attempt = 0; attempt < 250; attempt++)
        {
            var state = await client.GetFromJsonAsync<JsonElement>("/api/state");
            var job = state.GetProperty("jobs").EnumerateArray().Select(x => x.Deserialize<ResearchJob>(Json)!).Single(j => j.Id == id);
            if (job.Status == status) return job;
            if (job.Status == "failed" && status != "failed") throw new Exception(job.Error);
            await Task.Delay(25);
        }
        throw new TimeoutException("Research did not reach " + status);
    }
    private static async Task<ResearchJob> Run(AtlasFactory factory, HttpClient client, string id)
    {
        using var worker = ActivatorUtilities.CreateInstance<ResearchWorker>(factory.Services);
        await worker.StartAsync(CancellationToken.None);
        try { return await WaitJob(client, id); }
        finally { await worker.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task Chat_to_approval_to_completion_keeps_exact_results_at_origin_and_reuses_evidence_without_extra_runs()
    {
        using var factory = new AtlasFactory(); using var client = factory.CreateClient();
        var root = await factory.SetupAsync(client);
        var sibling = await AtlasFactory.CreateAsync(client, root, "Unrelated branch");
        var chats = 0; var researchCalls = 0;
        factory.Engine.ChatHandler = (_, _) =>
        {
            chats++;
            return Task.FromResult(new ChatOutput("Review this conceptual topic before research starts.", [],
                [new("Matter lattices", "What is a matter lattice and why is it relevant?", "Clarify the model before experiments.",
                    "A representation of matter using connected sites.", "Makes the simulation objective understandable.",
                    "A sourced overview of lattice representations and their limitations.", "The supplied objective has no definition of the representation yet.", 1)]));
        };
        factory.Engine.ResearchHandler = (_, _) =>
        {
            researchCalls++;
            return Task.FromResult(new ResearchOutput("A matter lattice represents sites and their interactions.",
                [new("Lattice reference", "https://example.com/lattices", "Sites represent discrete locations.")],
                [new("Sites and their relationships define the lattice model.", [0], "medium")],
                [new("Boundary conditions", "What boundary conditions are appropriate?", "Boundaries affect the parent model.")]));
        };
        var request = new MessageRequest("Research matter lattices", RequestId: "chat-request-1");
        var first = await Success<JsonElement>(await client.PostAsJsonAsync($"/api/nodes/{root}/messages", request));
        var repeated = await Success<JsonElement>(await client.PostAsJsonAsync($"/api/nodes/{root}/messages", request));
        Assert.Equal(first.GetProperty("assistant").GetProperty("id").GetString(), repeated.GetProperty("assistant").GetProperty("id").GetString());
        Assert.Equal(1, chats);
        var goalId = first.GetProperty("user").GetProperty("goalId").GetString()!;
        var messageId = first.GetProperty("user").GetProperty("id").GetString()!;
        var before = await client.GetFromJsonAsync<JsonElement>("/api/state");
        Assert.Empty(before.GetProperty("jobs").EnumerateArray());
        Assert.Equal(2, before.GetProperty("nodes").GetArrayLength());
        var proposal = Assert.Single(before.GetProperty("proposals").EnumerateArray()).Deserialize<Proposal>(Json)!;
        Assert.Equal(goalId, proposal.GoalId); Assert.Equal(messageId, proposal.OriginMessageId);
        Assert.Equal(root, proposal.OriginConversationNodeId); Assert.NotEmpty(proposal.TopicExplanation);
        Assert.Equal(["requested", "proposed"], (await Activity(client, root)).Select(a => a.Kind));
        var decision = await Success<JsonElement>(await client.PostAsJsonAsync($"/api/proposals/{proposal.Id}/decision", new { decision = "approve" }));
        var child = decision.GetProperty("node").GetProperty("id").GetString()!;
        var job = decision.GetProperty("job").Deserialize<ResearchJob>(Json)!;
        Assert.Equal(goalId, job.GoalId); Assert.Equal(proposal.Id, job.ProposalId);
        await Success<JsonElement>(await client.PostAsJsonAsync($"/api/proposals/{proposal.Id}/decision", new { decision = "approve" }));
        Assert.Single(await Activity(client, root), a => a.Kind == "queued");
        var completed = await Run(factory, client, job.Id);
        Assert.Equal([child], completed.NewNodeIds); Assert.Empty(completed.ReusedNodeIds);
        Assert.Single(completed.NewFindingIds); Assert.Single(completed.NewSourceIds); Assert.Single(completed.ProposalIds);
        Assert.Equal(1, researchCalls);
        var rootReceipt = Assert.Single(await Activity(client, root), a => a.Kind == "completed");
        var childReceipt = Assert.Single(await Activity(client, child), a => a.Kind == "completed");
        Assert.Equal(rootReceipt.EventGroupId, childReceipt.EventGroupId);
        Assert.Equal(completed.NewFindingIds, rootReceipt.FindingIds); Assert.Equal(completed.ProposalIds, rootReceipt.ProposalIds);
        Assert.Contains("1 new findings", rootReceipt.Summary); Assert.Contains("No follow-up research", rootReceipt.Summary);
        Assert.Empty(await Activity(client, sibling));
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            Assert.Equal(job.Id, (await db.Findings.SingleAsync()).ResearchJobId);
            Assert.Equal(2, await db.Calls.CountAsync()); Assert.Single(await db.Jobs.ToListAsync());
            var contexts = scope.ServiceProvider.GetRequiredService<ContextBuilder>();
            Assert.Contains("Sites and their relationships", (await contexts.BuildAsync(root, default)).Text);
            Assert.DoesNotContain("Sites and their relationships", (await contexts.BuildAsync(sibling, default)).Text);
        }
        var rerun = await Success<ResearchJob>(await client.PostAsJsonAsync($"/api/nodes/{child}/research", new StartResearchRequest(RequestId: "explicit-rerun")));
        var again = await Run(factory, client, rerun.Id);
        Assert.Empty(again.NewFindingIds); Assert.Empty(again.NewSourceIds); Assert.Empty(again.NewNodeIds); Assert.Empty(again.ProposalIds);
        Assert.Equal(completed.NewFindingIds, again.ReusedFindingIds); Assert.Equal(completed.NewSourceIds, again.ReusedSourceIds);
        Assert.Equal(completed.ProposalIds, again.ReusedProposalIds); Assert.Equal([child], again.ReusedNodeIds);
        Assert.Equal(2, researchCalls);
        var causal = await client.GetFromJsonAsync<JsonElement>($"/api/goals/{goalId}");
        Assert.Single(causal.GetProperty("jobs").EnumerateArray());
    }

    [Fact]
    public async Task Root_assessment_uses_saved_knowledge_places_proposals_under_existing_concepts_and_never_researches_them()
    {
        using var factory = new AtlasFactory(); factory.Configuration["Research:ContextCharacters"] = "2000";
        using var client = factory.CreateClient(); var root = await factory.SetupAsync(client);
        var concept = await AtlasFactory.CreateAsync(client, root, "Lattice methods");
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            db.Findings.Add(new() { NodeId = concept, Kind = "decision", Text = "SAVED_DECISION: use scoped representations." });
            db.Findings.Add(new() { NodeId = concept, Text = new string('x', 5000) });
            await db.SaveChangesAsync();
        }
        var originalWorkspace = (await client.GetFromJsonAsync<JsonElement>("/api/state")).GetProperty("workspace").GetProperty("id").GetString()!;
        var other = await Success<JsonElement>(await client.PostAsJsonAsync("/api/workspaces", new { name = "Private workspace", instructions = "", seedExample = false }));
        var foreign = other.GetProperty("rootNodeId").GetString()!;
        client.DefaultRequestHeaders.Add("X-Atlas-Workspace", originalWorkspace);
        var calls = 0;
        factory.Engine.ChatHandler = (input, _) =>
        {
            calls++; Assert.Contains("SAVED_DECISION", input.Context); Assert.Contains(concept, input.Context); Assert.DoesNotContain(foreign, input.Context);
            return Task.FromResult(new ChatOutput("Resume from the saved representation decision. The coverage is incomplete.", [],
                [new("Interpretation of lattice methods", "What does the selected method assume?", "Explains the chosen representation.", Priority: 1, ParentNodeId: concept),
                 new("Should not escape", "Foreign workspace work?", "Invalid parent", ParentNodeId: foreign)]));
        };
        factory.Engine.ResearchHandler = (_, _) => throw new InvalidOperationException("Assessment must not use the research path.");
        var request = new AssessmentRequest("Resume the simulation research", "assessment-1");
        var queued = await Success<ResearchJob>(await client.PostAsJsonAsync($"/api/nodes/{root}/assess", request));
        var duplicate = await Success<ResearchJob>(await client.PostAsJsonAsync($"/api/nodes/{root}/assess", request));
        Assert.Equal(queued.Id, duplicate.Id); Assert.Equal("assessment", queued.Kind);
        var completed = await Run(factory, client, queued.Id);
        Assert.True(completed.ContextTruncated); Assert.Contains("bounded portion", completed.Summary); Assert.Equal(1, calls);
        Assert.Empty(completed.NewFindingIds); Assert.Empty(completed.NewSourceIds); Assert.Empty(completed.NewNodeIds);
        using var check = factory.Services.CreateScope(); var database = check.ServiceProvider.GetRequiredService<AtlasDb>();
        var proposed = await database.Proposals.SingleAsync(); Assert.Equal(concept, proposed.ParentNodeId);
        Assert.Equal("assessment", proposed.Origin); Assert.Equal(root, proposed.OriginConversationNodeId);
        Assert.Equal(3, await database.Nodes.CountAsync()); Assert.Equal(2, await database.Findings.CountAsync());
        Assert.Single(await database.Jobs.ToListAsync()); Assert.Single(await database.Calls.ToListAsync());
        Assert.Equal("Select a research topic to explore its findings and continue a scoped conversation.", (await database.Nodes.SingleAsync(n => n.Id == root)).Summary);
        Assert.Equal("idle", (await database.Nodes.SingleAsync(n => n.Id == root)).Status);
    }

    [Fact]
    public async Task Invalid_chat_result_is_failed_durably_and_duplicate_request_does_not_spend_again()
    {
        using var factory = new AtlasFactory(); using var client = factory.CreateClient(); var root = await factory.SetupAsync(client);
        var calls = 0;
        factory.Engine.ChatHandler = (_, _) => { calls++; return Task.FromResult(new ChatOutput("", [])); };
        var request = new MessageRequest("Research this", RequestId: "invalid-answer");
        Assert.Equal(HttpStatusCode.BadGateway, (await client.PostAsJsonAsync($"/api/nodes/{root}/messages", request)).StatusCode);
        Assert.Equal(HttpStatusCode.BadGateway, (await client.PostAsJsonAsync($"/api/nodes/{root}/messages", request)).StatusCode);
        using var scope = factory.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Equal("failed", (await db.Messages.SingleAsync()).ResponseStatus); Assert.Equal(1, calls);
        Assert.Empty(await db.Proposals.ToListAsync()); Assert.Empty(await db.ResearchGoals.ToListAsync()); Assert.Empty(await db.Findings.ToListAsync());
    }

    [Fact]
    public async Task Cancelled_run_never_commits_late_results_and_origin_receipt_is_idempotent()
    {
        using var factory = new AtlasFactory(); using var client = factory.CreateClient(); var root = await factory.SetupAsync(client);
        var child = await AtlasFactory.CreateAsync(client, root, "Delayed topic");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Engine.ResearchHandler = async (_, _) =>
        {
            started.SetResult(); await release.Task;
            return new("LATE_RESULT", [], [new("LATE_FINDING", [], "low")], [new("Late topic", "Late question?", "Late")]);
        };
        var job = await Success<ResearchJob>(await client.PostAsJsonAsync($"/api/nodes/{child}/research", new StartResearchRequest(root, RequestId: "cancel-me")));
        using var worker = ActivatorUtilities.CreateInstance<ResearchWorker>(factory.Services); await worker.StartAsync(default);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Contains(await Activity(client, root), a => a.Kind == "running" && a.JobId == job.Id);
            await Success<ResearchJob>(await client.PostAsJsonAsync($"/api/jobs/{job.Id}/cancel", new { }));
            await Success<ResearchJob>(await client.PostAsJsonAsync($"/api/jobs/{job.Id}/cancel", new { }));
            release.SetResult();
        }
        finally { release.TrySetResult(); await worker.StopAsync(default); }
        using var scope = factory.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Empty(await db.Findings.ToListAsync()); Assert.Empty(await db.Sources.ToListAsync()); Assert.Empty(await db.Proposals.ToListAsync());
        Assert.Equal("cancelled", (await db.Jobs.SingleAsync()).Status);
        Assert.Single(await Activity(client, root), a => a.Kind == "cancelled");
        Assert.DoesNotContain(await Activity(client, root), a => a.Kind == "completed");
    }

    [Fact]
    public async Task Import_instructions_are_separate_immutable_in_analysis_identity_and_retry_history()
    {
        using var factory = new ImportTestHost(); using var client = factory.CreateClient(); var root = await factory.SetupAsync(client);
        var request = new CreateImportRequest(root, "notes.md", ImportTests.Markdown, "Organize by underlying concepts; retain discarded approaches.");
        var first = await Success<ImportDetail>(await client.PostAsJsonAsync("/api/imports", request));
        var same = await Success<ImportDetail>(await client.PostAsJsonAsync("/api/imports", request)); Assert.Equal(first.Id, same.Id);
        await factory.AnalyzeAsync(client, first.Id);
        Assert.Equal(request.Instructions, factory.Planner.LastInput!.ImportInstructions);
        Assert.Equal("Continue from saved decisions.", factory.Planner.LastInput.Instructions);
        Assert.Equal(ImportTests.Markdown, factory.Planner.LastInput.Markdown);
        await Success<ImportDetail>(await client.PostAsJsonAsync($"/api/imports/{first.Id}/cancel", new { }));
        var revised = await Success<ImportDetail>(await client.PostAsJsonAsync($"/api/imports/{first.Id}/retry", new RetryImportRequest("Keep methods under the relevant problem.")));
        Assert.Equal(2, revised.InstructionsVersion); Assert.Equal(2, revised.InstructionsHistory!.Count);
        Assert.Equal(ImportTests.Markdown, await client.GetStringAsync($"/api/imports/{first.Id}/source"));
        await Success<ImportDetail>(await client.PostAsJsonAsync($"/api/imports/{first.Id}/cancel", new { }));
        var preserved = await Success<ImportDetail>(await client.PostAsJsonAsync($"/api/imports/{first.Id}/retry", new { }));
        Assert.Equal(2, preserved.InstructionsVersion); Assert.Equal(3, preserved.InstructionsHistory!.Count);
        Assert.Equal(revised.Instructions, preserved.Instructions);
        var different = await Success<ImportDetail>(await client.PostAsJsonAsync("/api/imports", request)); Assert.NotEqual(first.Id, different.Id);
        using var scope = factory.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        var items = await db.Imports.ToListAsync(); Assert.Equal(2, items.Count);
        Assert.Single(items.Select(i => i.ContentHash).Distinct()); Assert.Equal(2, items.Select(i => i.InstructionsHash).Distinct().Count());
        Assert.Empty(await db.Jobs.ToListAsync());
        var backup = await client.GetFromJsonAsync<JsonObject>("/api/export");
        await Success<JsonElement>(await client.PostAsJsonAsync("/api/workspaces/restore/validate", new { backup }));
    }
    [Fact]
    public async Task Workflow_backup_remaps_complete_chains_and_reused_results_and_rejects_dangling_origins_before_writes()
    {
        using var factory = new AtlasFactory(); using var client = factory.CreateClient(); var root = await factory.SetupAsync(client);
        factory.Engine.ChatHandler = (_, _) => Task.FromResult(new ChatOutput("Review the conceptual foundation.", [],
            [new("Research model", "What is the model?", "Understand the model first.")]));
        factory.Engine.ResearchHandler = (_, _) => Task.FromResult(new ResearchOutput("Sourced model summary.",
            [new("Primary source", "https://example.org/model", "A model reference")],
            [new("A model finding.", [0], "medium")], [new("Related concept", "What assumption does it use?", "An unresolved assumption.")]));
        await Success<JsonElement>(await client.PostAsJsonAsync($"/api/nodes/{root}/messages", new MessageRequest("Research a model", RequestId: "backup-origin")));
        var state = await client.GetFromJsonAsync<JsonElement>("/api/state");
        var originalWorkspace = state.GetProperty("workspace").GetProperty("id").GetString()!;
        var proposalId = Assert.Single(state.GetProperty("proposals").EnumerateArray()).GetProperty("id").GetString()!;
        var approved = await Success<JsonElement>(await client.PostAsJsonAsync($"/api/proposals/{proposalId}/decision", new { decision = "approve" }));
        var first = await Run(factory, client, approved.GetProperty("job").GetProperty("id").GetString()!);
        var rerun = await Success<ResearchJob>(await client.PostAsJsonAsync($"/api/nodes/{first.NodeId}/research", new StartResearchRequest(root, RequestId: "repeat")));
        var second = await Run(factory, client, rerun.Id);
        var backup = (await client.GetFromJsonAsync<JsonObject>("/api/export"))!;
        await Success<JsonElement>(await client.PostAsJsonAsync("/api/workspaces/restore/validate", new { backup }));
        Assert.DoesNotContain("tokenHash", backup.ToJsonString()); Assert.DoesNotContain("integrationGrants", backup.ToJsonString());
        var invalid = backup.DeepClone().AsObject(); invalid["goals"]![0]!["originMessageId"] = "outside-message";
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/workspaces/restore", new { backup = invalid })).StatusCode);
        invalid = backup.DeepClone().AsObject(); invalid["state"]!["jobs"]![0]!["newFindingIds"] = new JsonArray("outside-finding");
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/workspaces/restore/validate", new { backup = invalid })).StatusCode);
        invalid = backup.DeepClone().AsObject(); invalid["activities"]![0]!["workspaceId"] = "outside-workspace";
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/workspaces/restore", new { backup = invalid })).StatusCode);
        Assert.Single((await client.GetFromJsonAsync<JsonElement>("/api/workspaces")).EnumerateArray());
        var restored = await Success<JsonElement>(await client.PostAsJsonAsync("/api/workspaces/restore", new { backup }));
        var copyWorkspace = restored.GetProperty("workspace").GetProperty("id").GetString()!;
        var copyRoot = restored.GetProperty("workspace").GetProperty("rootNodeId").GetString()!;
        using var copyClient = factory.CreateClient(); copyClient.DefaultRequestHeaders.Add("X-Atlas-Workspace", copyWorkspace);
        var copy = (await copyClient.GetFromJsonAsync<JsonObject>("/api/export"))!;
        await Success<JsonElement>(await copyClient.PostAsJsonAsync("/api/workspaces/restore/validate", new { backup = copy }));
        var copiedJobs = copy["state"]!["jobs"]!.Deserialize<ResearchJob[]>(Json)!;
        var createdRun = Assert.Single(copiedJobs, j => j.NewFindingIds.Length == 1);
        var reusedRun = Assert.Single(copiedJobs, j => j.ReusedFindingIds.Length == 1);
        Assert.NotEqual(first.Id, createdRun.Id); Assert.NotEqual(second.Id, reusedRun.Id);
        Assert.Equal(createdRun.NewFindingIds, reusedRun.ReusedFindingIds); Assert.Equal(createdRun.NewSourceIds, reusedRun.ReusedSourceIds);
        Assert.Equal(createdRun.ProposalIds, reusedRun.ReusedProposalIds);
        Assert.Equal(copyRoot, createdRun.OriginConversationNodeId);
        var copiedUser = Assert.Single(copy["messages"]!.Deserialize<ChatMessage[]>(Json)!, m => m.Role == "user");
        Assert.Equal(copiedUser.Id, createdRun.OriginMessageId); Assert.Equal(copiedUser.GoalId, createdRun.GoalId);
        Assert.All(copy["activities"]!.Deserialize<ResearchActivity[]>(Json)!, a => Assert.Equal(copyWorkspace, a.WorkspaceId));
        Assert.Equal(HttpStatusCode.NotFound, (await copyClient.GetAsync($"/api/goals/{first.GoalId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await copyClient.GetAsync($"/api/nodes/{root}/activity")).StatusCode);
        client.DefaultRequestHeaders.Add("X-Atlas-Workspace", originalWorkspace);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/goals/{createdRun.GoalId}")).StatusCode);
        using var scope = factory.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Equal(6, await db.Calls.CountAsync()); // Three original reservations plus the preserved copy; restore calls no model.
    }

    [Fact]
    public async Task Legacy_workflow_upgrade_is_additive_and_does_not_invent_result_provenance()
    {
        var folder = Path.Combine(Path.GetTempPath(), "atlas-workflow-upgrade-" + Guid.NewGuid()); Directory.CreateDirectory(folder);
        try
        {
            var options = new DbContextOptionsBuilder<AtlasDb>().UseSqlite($"Data Source={Path.Combine(folder, "legacy.db")}").Options;
            await using var db = new AtlasDb(options); await db.Database.EnsureCreatedAsync();
            var workspace = Atlas.Api.Workspaces.WorkspaceApplication.StageCreate(db, new("Legacy research", "", false));
            var root = db.Nodes.Local.Single();
            var topic = new ResearchNode { WorkspaceId = workspace.Id, ParentId = root.Id, Depth = 1, Title = "Legacy topic", Question = "A prior question", Summary = "PRESERVE SUMMARY" };
            topic.BudgetRootId = topic.Id; db.Nodes.Add(topic);
            var job = new ResearchJob { NodeId = topic.Id, Status = "completed", Provider = "demo" }; db.Jobs.Add(job);
            db.Findings.Add(new() { NodeId = topic.Id, Text = "PRESERVE FINDING" });
            db.Sources.Add(new() { NodeId = topic.Id, Title = "Prior source", Url = "https://example.com", Excerpt = "PRESERVE EXCERPT" });
            db.Messages.Add(new() { NodeId = root.Id, Content = "PRESERVE CHAT" });
            var source = ImportRules.ValidateMarkdown("# Prior research\nA prior note.");
            db.Imports.Add(new() { TargetNodeId = topic.Id, FileName = "prior.md", Markdown = "# Prior research\nA prior note.", ContentHash = source.Hash, LineCount = source.Lines, CharacterCount = 29 });
            await db.SaveChangesAsync(); db.ChangeTracker.Clear();
            foreach (var statement in new[]
            {
                "DROP TABLE \"ResearchActivities\"", "DROP TABLE \"GoalProposalLinks\"", "DROP TABLE \"ResearchGoals\"",
                "DROP INDEX IF EXISTS \"IX_Messages_NodeId_ClientRequestId\"", "DROP INDEX IF EXISTS \"IX_Messages_ConversationId_ClientRequestId\"", "DROP INDEX \"IX_Jobs_NodeId_Kind_RequestId\"", "DROP INDEX \"IX_Jobs_ProposalId\"",
                "DROP INDEX \"IX_MarkdownImports_TargetNodeId_ContentHash_InstructionsHash\"",
                "ALTER TABLE \"Findings\" DROP COLUMN \"ResearchJobId\"", "ALTER TABLE \"Sources\" DROP COLUMN \"ResearchJobId\""
            }) await db.Database.ExecuteSqlRawAsync(statement);
            var columns = new Dictionary<string, string[]>
            {
                ["Jobs"] = ["Model", "Kind", "GoalId", "OriginMessageId", "OriginConversationNodeId", "ProposalId", "RequestId", "Summary", "ContextTruncated", "NewFindingIds", "NewSourceIds", "NewNodeIds", "ProposalIds", "ReusedFindingIds", "ReusedSourceIds", "ReusedNodeIds", "ReusedProposalIds"],
                ["Messages"] = ["ClientRequestId", "ReplyToMessageId", "GoalId", "ResponseStatus", "IncludeRelated"],
                ["MarkdownImports"] = ["Instructions", "InstructionsHash", "InstructionsVersion", "InstructionsHistoryJson"],
                ["Proposals"] = ["TopicExplanation", "ParentRelevance", "ExpectedOutcome", "EvidenceGap", "Priority", "GoalId", "OriginMessageId", "OriginConversationNodeId", "OriginJobId", "OriginRequestId"]
            };
            foreach (var (table, names) in columns)
                foreach (var column in names)
                {
                    var sql = $"ALTER TABLE \"{table}\" DROP COLUMN \"{column}\""; // identifiers are fixed fixture constants.
                    await db.Database.ExecuteSqlRawAsync(sql);
                }
            await db.Database.ExecuteSqlRawAsync("CREATE UNIQUE INDEX \"IX_MarkdownImports_TargetNodeId_ContentHash\" ON \"MarkdownImports\" (\"TargetNodeId\", \"ContentHash\")");
            await ImportSchemaUpgrade.ApplyAsync(db); await WorkspaceSchemaUpgrade.ApplyAsync(db);
            await ImportSchemaUpgrade.ApplyAsync(db); await WorkspaceSchemaUpgrade.ApplyAsync(db);
            Assert.Equal("PRESERVE SUMMARY", (await db.Nodes.SingleAsync(n => n.Id == topic.Id)).Summary);
            Assert.Equal("PRESERVE FINDING", (await db.Findings.SingleAsync()).Text); Assert.Null((await db.Findings.SingleAsync()).ResearchJobId);
            var preserved = await db.Jobs.SingleAsync(); Assert.Equal(job.Id, preserved.Id); Assert.Null(preserved.GoalId); Assert.Empty(preserved.NewFindingIds);
            Assert.Empty(await db.ResearchGoals.ToListAsync()); Assert.Empty(await db.ResearchActivities.ToListAsync());
            var import = await db.Imports.SingleAsync(); Assert.Equal(ImportApplication.HashInstructions(""), import.InstructionsHash);
            Assert.Equal("PRESERVE CHAT", (await db.Messages.SingleAsync()).Content);
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public async Task Assistant_message_or_unrelated_conversation_cannot_be_recorded_as_a_research_origin()
    {
        using var factory = new AtlasFactory(); using var client = factory.CreateClient(); var root = await factory.SetupAsync(client);
        var topic = await AtlasFactory.CreateAsync(client, root, "Research target");
        var sibling = await AtlasFactory.CreateAsync(client, root, "Separate scope");
        var chat = await Success<JsonElement>(await client.PostAsJsonAsync($"/api/nodes/{root}/messages", new MessageRequest("Explain the interface")));
        var assistantId = chat.GetProperty("assistant").GetProperty("id").GetString()!;
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync($"/api/nodes/{topic}/research", new StartResearchRequest(root, assistantId))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync($"/api/nodes/{topic}/research", new StartResearchRequest(sibling))).StatusCode);
        using var scope = factory.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Empty(await db.Jobs.ToListAsync()); Assert.Empty(await db.ResearchGoals.ToListAsync());
        Assert.Single(await db.Calls.ToListAsync()); // Only the completed explanatory chat.
        var rootNode = await db.Nodes.SingleAsync(n => n.Id == root);
        var workflow = scope.ServiceProvider.GetRequiredService<WorkflowService>();
        var problem = await Assert.ThrowsAsync<AtlasProblem>(() => workflow.StageRequestedAsync(rootNode, "Invalid origin", "research", default, assistantId));
        Assert.Equal(400, problem.Status); Assert.Empty(db.ResearchGoals.Local);
    }

    [Fact]
    public async Task Disconnected_chat_wait_does_not_cancel_the_saved_attempt_or_its_valid_final_result()
    {
        using var factory = new AtlasFactory(); using var client = factory.CreateClient(); var root = await factory.SetupAsync(client);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Engine.ChatHandler = async (_, _) =>
        {
            started.SetResult(); await release.Task;
            return new("Late response", [], [new("Late proposed topic", "Late question?", "Late reason")]);
        };
        using var cancellation = new CancellationTokenSource();
        var request = client.PostAsJsonAsync($"/api/nodes/{root}/messages", new MessageRequest("Research a topic", RequestId: "cancelled-chat"), cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5)); cancellation.Cancel(); release.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        for (var attempt = 0; attempt < 200; attempt++)
        {
            using var check = factory.Services.CreateScope(); var database = check.ServiceProvider.GetRequiredService<AtlasDb>();
            if (await database.Messages.AnyAsync(m => m.Role == "assistant") && factory.Services.GetRequiredService<WorkRuntime>().ActiveChats.IsEmpty) break;
            await Task.Delay(20);
        }
        using var scope = factory.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Equal("completed", (await db.Messages.SingleAsync(m => m.Role == "user")).ResponseStatus);
        Assert.Equal("Late response", (await db.Messages.SingleAsync(m => m.Role == "assistant")).Content);
        Assert.Single(await db.ResearchGoals.ToListAsync()); Assert.Single(await db.Proposals.ToListAsync());
        Assert.Equal("completed", (await db.Set<Atlas.Api.Conversations.ConversationExecution>().SingleAsync()).Status);
        Assert.Single(await db.Calls.ToListAsync());
        Assert.Empty(factory.Services.GetRequiredService<WorkRuntime>().ActiveChats);
    }

    [Fact]
    public async Task Reused_goal_tracks_later_followups_and_receipts_even_after_the_investigation_moves()
    {
        using var factory = new AtlasFactory(); using var client = factory.CreateClient(); var root = await factory.SetupAsync(client);
        var project = await AtlasFactory.CreateAsync(client, root, "Original project");
        var elsewhere = await AtlasFactory.CreateAsync(client, root, "New organization");
        factory.Engine.ChatHandler = (_, _) => Task.FromResult(new ChatOutput("Review the proposed concept.", [],
            [new("Underlying concept", "Which representation explains the problem?", "A shared need", ParentNodeId: project)]));
        var a = await Success<JsonElement>(await client.PostAsJsonAsync($"/api/nodes/{root}/messages", new MessageRequest("Research the conceptual representation", RequestId: "goal-a")));
        var b = await Success<JsonElement>(await client.PostAsJsonAsync($"/api/nodes/{project}/messages", new MessageRequest("Research the same representation", RequestId: "goal-b")));
        var goalA = a.GetProperty("user").GetProperty("goalId").GetString()!;
        var goalB = b.GetProperty("user").GetProperty("goalId").GetString()!;
        var state = await client.GetFromJsonAsync<JsonElement>("/api/state");
        var initial = Assert.Single(state.GetProperty("proposals").EnumerateArray()).Deserialize<Proposal>(Json)!;
        Assert.Equal(goalA, initial.GoalId); Assert.NotEqual(goalA, goalB);
        factory.Engine.ResearchHandler = (_, _) => Task.FromResult(new ResearchOutput("A saved conceptual overview.", [],
            [new("Demo conceptual result", [], "low")], [new("Method assumptions", "Which assumptions support this method?", "Needed for the next step")]));
        var accepted = await Success<JsonElement>(await client.PostAsJsonAsync($"/api/proposals/{initial.Id}/decision", new { decision = "approve" }));
        var firstJob = await Run(factory, client, accepted.GetProperty("job").GetProperty("id").GetString()!);
        var topicId = firstJob.NodeId; var nextProposal = Assert.Single(firstJob.ProposalIds);
        var version = (await client.GetFromJsonAsync<JsonElement>("/api/state")).GetProperty("workspace").GetProperty("structureVersion").GetInt64();
        await Success<JsonElement>(await client.PostAsJsonAsync($"/api/nodes/{topicId}/move", new { parentId = elsewhere, expectedVersion = version }));
        var next = await Success<JsonElement>(await client.PostAsJsonAsync($"/api/proposals/{nextProposal}/decision", new { decision = "approve" }));
        var secondJob = await Run(factory, client, next.GetProperty("job").GetProperty("id").GetString()!);
        var chain = await client.GetFromJsonAsync<JsonElement>($"/api/goals/{goalB}");
        Assert.Equal(2, chain.GetProperty("jobs").GetArrayLength());
        Assert.Contains(chain.GetProperty("proposals").EnumerateArray(), p => p.GetProperty("id").GetString() == nextProposal);
        Assert.Contains(await Activity(client, project), item => item.Kind == "completed" && item.JobId == secondJob.Id);
        Assert.Equal(goalA, secondJob.GoalId); // Reuse never rewrites original provenance.
        var backup = (await client.GetFromJsonAsync<JsonObject>("/api/export"))!;
        var links = backup["goalLinks"]!.Deserialize<GoalProposalLink[]>(Json)!;
        Assert.Contains(links, l => l.GoalId == goalB && l.ProposalId == nextProposal);
        var copy = await Success<JsonElement>(await client.PostAsJsonAsync("/api/workspaces/restore", new { backup }));
        using var restored = factory.CreateClient(); restored.DefaultRequestHeaders.Add("X-Atlas-Workspace", copy.GetProperty("workspace").GetProperty("id").GetString()!);
        var exportedCopy = (await restored.GetFromJsonAsync<JsonObject>("/api/export"))!;
        var restoredGoalB = exportedCopy["goals"]!.Deserialize<ResearchGoal[]>(Json)!.Single(g => g.OriginRequestId == "goal-b");
        Assert.Equal(2, (await restored.GetFromJsonAsync<JsonElement>($"/api/goals/{restoredGoalB.Id}")).GetProperty("jobs").GetArrayLength());
    }

    [Fact]
    public async Task Explicit_owner_time_limit_rejects_a_provider_that_returns_after_ignoring_cancellation()
    {
        using var factory = new AtlasFactory(); factory.Configuration["Research:TimeoutSeconds"] = "10";
        using var client = factory.CreateClient(); var root = await factory.SetupAsync(client);
        factory.Engine.ChatHandler = async (_, ct) =>
        {
            try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { }
            return new("Expired model output", [], [new("Expired proposal", "Too late?", "Expired")]);
        };
        Assert.Equal(HttpStatusCode.GatewayTimeout, (await client.PostAsJsonAsync($"/api/nodes/{root}/messages", new MessageRequest("Research the topic"))).StatusCode);
        using var scope = factory.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Equal("failed", (await db.Messages.SingleAsync()).ResponseStatus);
        Assert.Empty(await db.Proposals.ToListAsync()); Assert.Empty(await db.ResearchGoals.ToListAsync());
        Assert.Single(await db.Calls.ToListAsync());
    }

    [Fact]
    public async Task Observed_web_evidence_does_not_reuse_an_unverified_agent_pointer_with_the_same_url()
    {
        using var factory = new AtlasFactory(); using var client = factory.CreateClient(); var root = await factory.SetupAsync(client);
        var topic = await AtlasFactory.CreateAsync(client, root, "Source provenance");
        string original;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            var pointer = new Source { NodeId = topic, Title = "Unverified pointer", Url = "https://example.org/paper", Origin = "externalAgent", Excerpt = "Not independently retrieved." };
            original = pointer.Id; db.Sources.Add(pointer); await db.SaveChangesAsync();
        }
        factory.Engine.ResearchHandler = (_, _) => Task.FromResult(new ResearchOutput("A retrieved result", [new("Observed paper", "https://example.org/paper", "An observed paraphrase")],
            [new("The observed source supports this finding.", [0], "medium")], []));
        var queued = await Success<ResearchJob>(await client.PostAsJsonAsync($"/api/nodes/{topic}/research", new { }));
        var done = await Run(factory, client, queued.Id);
        Assert.Empty(done.ReusedSourceIds); var savedId = Assert.Single(done.NewSourceIds); Assert.NotEqual(original, savedId);
        using var check = factory.Services.CreateScope(); var database = check.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Equal("externalAgent", (await database.Sources.SingleAsync(s => s.Id == original)).Origin);
        Assert.Equal("web", (await database.Sources.SingleAsync(s => s.Id == savedId)).Origin);
        Assert.Equal([savedId], (await database.Findings.SingleAsync()).SourceIds);
    }

}
