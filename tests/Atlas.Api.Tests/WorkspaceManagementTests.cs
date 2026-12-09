using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Atlas.Api.Data;
using Atlas.Api.Research;
using Atlas.Api.Workspaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Atlas.Api.Tests;

public sealed class WorkspaceManagementTests
{
    private static async Task<Workspace> CreateWorkspace(HttpClient client, string name)
    {
        var response = await client.PostAsJsonAsync("/api/workspaces", new { name, instructions = $"Instructions for {name}" });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<Workspace>())!;
    }
    private static HttpClient Selected(AtlasFactory factory, string id)
    { var client = factory.CreateClient(); client.DefaultRequestHeaders.Add("X-Atlas-Workspace", id); return client; }
    private static async Task<JsonElement> State(HttpClient client) => await client.GetFromJsonAsync<JsonElement>("/api/state");
    private static long Version(JsonElement state) => state.GetProperty("workspace").GetProperty("structureVersion").GetInt64();
    private static JsonElement Node(JsonElement state, string id) => state.GetProperty("nodes").EnumerateArray().Single(n => n.GetProperty("id").GetString() == id);
    private static async Task<JsonElement> Success(HttpResponseMessage response)
    { Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync()); return await response.Content.ReadFromJsonAsync<JsonElement>(); }

    [Fact]
    public async Task Workspaces_isolate_state_history_context_and_id_based_mutations()
    {
        using var factory = new AtlasFactory(); using var global = factory.CreateClient();
        var a = await CreateWorkspace(global, "ALPHA_SECRET"); var b = await CreateWorkspace(global, "BETA");
        using var ca = Selected(factory, a.Id); using var cb = Selected(factory, b.Id);
        var na = await AtlasFactory.CreateAsync(ca, a.RootNodeId, "ALPHA_SECRET_TOPIC"); var nb = await AtlasFactory.CreateAsync(cb, b.RootNodeId, "BETA_TOPIC");
        await Success(await ca.PostAsJsonAsync($"/api/nodes/{na}/notes", new { text = "ALPHA_SECRET_EVIDENCE", kind = "decision" }));
        await Success(await cb.PostAsJsonAsync($"/api/nodes/{nb}/messages", new { content = "Summarize this workspace" }));
        Assert.DoesNotContain("ALPHA_SECRET", factory.Engine.LastChat!.Context);
        Assert.Equal("Instructions for BETA", factory.Engine.LastChat.Instructions);
        var state = await State(cb); Assert.Equal(2, state.GetProperty("nodes").GetArrayLength());
        Assert.DoesNotContain("ALPHA_SECRET", state.GetRawText());
        Assert.Equal(HttpStatusCode.Conflict, (await global.GetAsync("/api/state")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await cb.GetAsync($"/api/nodes/{na}/messages")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await cb.GetAsync($"/api/nodes/{na}/scope")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await cb.PostAsJsonAsync($"/api/nodes/{na}/messages", new { content = "Cross workspace" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await cb.PostAsJsonAsync($"/api/nodes/{na}/research", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await cb.PostAsJsonAsync("/api/nodes", new { parentId = na, title = "Cross", question = "Cross?", runResearch = false })).StatusCode);
        var job = await Success(await ca.PostAsJsonAsync($"/api/nodes/{na}/research", new { }));
        Assert.Equal(HttpStatusCode.NotFound, (await cb.PostAsJsonAsync($"/api/jobs/{job.GetProperty("id").GetString()}/cancel", new { })).StatusCode);
        Assert.Empty((await cb.GetFromJsonAsync<JsonElement>("/api/history")).EnumerateArray());
    }

    [Fact]
    public async Task Background_research_uses_its_own_workspace_when_another_workspace_is_selected()
    {
        using var factory = new AtlasFactory(); using var global = factory.CreateClient();
        var a = await CreateWorkspace(global, "Alpha"); var b = await CreateWorkspace(global, "Beta");
        using var ca = Selected(factory, a.Id); using var cb = Selected(factory, b.Id);
        var seen = new System.Collections.Concurrent.ConcurrentBag<ResearchInput>();
        factory.Engine.ResearchHandler = (input, _) => { seen.Add(input); return Task.FromResult(new ResearchOutput("Completed " + input.Title, [], [], [])); };
        var na = await AtlasFactory.CreateAsync(ca, a.RootNodeId, "Alpha topic", true);
        var nb = await AtlasFactory.CreateAsync(cb, b.RootNodeId, "Beta topic", true);
        using var worker = ActivatorUtilities.CreateInstance<ResearchWorker>(factory.Services); await worker.StartAsync(CancellationToken.None);
        try
        {
            for (var i = 0; i < 200; i++)
            {
                if ((await State(ca)).GetProperty("jobs")[0].GetProperty("status").GetString() == "completed"
                    && (await State(cb)).GetProperty("jobs")[0].GetProperty("status").GetString() == "completed") break;
                await Task.Delay(25);
            }
        }
        finally { await worker.StopAsync(CancellationToken.None); }
        Assert.Equal(2, seen.Count);
        Assert.All(seen, input => Assert.Equal(input.Title.StartsWith("Alpha") ? "Instructions for Alpha" : "Instructions for Beta", input.Instructions));
        Assert.All(seen, input => Assert.DoesNotContain(input.Title.StartsWith("Alpha") ? "Beta topic" : "Alpha topic", input.Context));
        Assert.Equal("complete", Node(await State(ca), na).GetProperty("status").GetString());
        Assert.Equal("complete", Node(await State(cb), nb).GetProperty("status").GetString());
    }

    [Fact]
    public async Task Reparent_preserves_evidence_and_budget_and_rejects_cycles_and_other_workspaces()
    {
        using var factory = new AtlasFactory(); using var global = factory.CreateClient();
        var a = await CreateWorkspace(global, "Move"); var b = await CreateWorkspace(global, "Other"); using var client = Selected(factory, a.Id);
        var first = await AtlasFactory.CreateAsync(client, a.RootNodeId, "First"); var second = await AtlasFactory.CreateAsync(client, a.RootNodeId, "Second");
        var child = await AtlasFactory.CreateAsync(client, first, "Child"); var grandchild = await AtlasFactory.CreateAsync(client, child, "Grandchild");
        var note = await Success(await client.PostAsJsonAsync($"/api/nodes/{child}/notes", new { text = "Keep this decision", kind = "decision" }));
        var initial = await State(client);
        var moved = await Success(await client.PostAsJsonAsync($"/api/nodes/{child}/move", new { parentId = second, expectedVersion = Version(initial) }));
        var state = await State(client);
        Assert.Equal(second, Node(state, child).GetProperty("parentId").GetString());
        Assert.Equal(first, Node(state, child).GetProperty("budgetRootId").GetString());
        Assert.Equal(3, Node(state, grandchild).GetProperty("depth").GetInt32());
        Assert.Equal(note.GetProperty("id").GetString(), Node(state, child).GetProperty("findings")[0].GetProperty("id").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync($"/api/nodes/{second}/move", new { parentId = grandchild, expectedVersion = Version(state) })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync($"/api/nodes/{child}/move", new { parentId = b.RootNodeId, expectedVersion = Version(state) })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync($"/api/nodes/{a.RootNodeId}/move", new { parentId = first, expectedVersion = Version(state) })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"/api/nodes/{child}/move", new { parentId = first, expectedVersion = Version(initial) })).StatusCode);
        await Success(await client.PostAsJsonAsync($"/api/history/{moved.GetProperty("auditId").GetString()}/undo", new { expectedVersion = Version(state) }));
        var undone = await State(client); Assert.Equal(first, Node(undone, child).GetProperty("parentId").GetString());
        Assert.Equal(note.GetProperty("id").GetString(), Node(undone, child).GetProperty("findings")[0].GetProperty("id").GetString());
    }

    [Fact]
    public async Task Moving_cannot_reset_model_call_budgets_and_node_limits_are_per_workspace()
    {
        using var factory = new AtlasFactory(); factory.Configuration["Research:MaxModelCallsPerRootTopic"] = "1"; factory.Configuration["Research:MaxNodes"] = "4";
        using var global = factory.CreateClient(); var a = await CreateWorkspace(global, "Budget A"); var b = await CreateWorkspace(global, "Budget B");
        using var ca = Selected(factory, a.Id); using var cb = Selected(factory, b.Id);
        var first = await AtlasFactory.CreateAsync(ca, a.RootNodeId, "First"); var second = await AtlasFactory.CreateAsync(ca, a.RootNodeId, "Second"); var child = await AtlasFactory.CreateAsync(ca, first, "Child");
        await Success(await ca.PostAsJsonAsync($"/api/nodes/{child}/messages", new { content = "Consume original budget" }));
        await Success(await ca.PostAsJsonAsync($"/api/nodes/{child}/move", new { parentId = second, expectedVersion = Version(await State(ca)) }));
        Assert.Equal(HttpStatusCode.Conflict, (await ca.PostAsJsonAsync($"/api/nodes/{child}/messages", new { content = "Do not reset my budget" })).StatusCode);
        await Success(await ca.PostAsJsonAsync($"/api/nodes/{second}/messages", new { content = "Own budget is available" }));
        Assert.Equal(HttpStatusCode.Conflict, (await ca.PostAsJsonAsync("/api/nodes", new { parentId = a.RootNodeId, title = "Overflow", question = "Too many?", runResearch = false })).StatusCode);
        await AtlasFactory.CreateAsync(cb, b.RootNodeId, "Independent allowance");
    }

    [Fact]
    public async Task Archive_restore_preserves_notes_and_active_work_blocks_structure_changes()
    {
        using var factory = new AtlasFactory(); using var global = factory.CreateClient(); var workspace = await CreateWorkspace(global, "Archive"); using var client = Selected(factory, workspace.Id);
        var branch = await AtlasFactory.CreateAsync(client, workspace.RootNodeId, "Branch"); var child = await AtlasFactory.CreateAsync(client, branch, "Child");
        await Success(await client.PostAsJsonAsync($"/api/nodes/{child}/notes", new { text = "ARCHIVED_SECRET", kind = "hypothesis" }));
        var job = await Success(await client.PostAsJsonAsync($"/api/nodes/{branch}/research", new { }));
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"/api/nodes/{branch}/archive", new { expectedVersion = Version(await State(client)) })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"/api/workspaces/{workspace.Id}/archive", new { })).StatusCode);
        await Success(await client.PostAsJsonAsync($"/api/jobs/{job.GetProperty("id").GetString()}/cancel", new { }));
        await Success(await client.PostAsJsonAsync($"/api/nodes/{branch}/archive", new { expectedVersion = Version(await State(client)) }));
        Assert.NotEqual(JsonValueKind.Null, Node(await State(client), child).GetProperty("archivedAt").ValueKind);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"/api/nodes/{child}/messages", new { content = "Archived" })).StatusCode);
        await Success(await client.PostAsJsonAsync($"/api/nodes/{workspace.RootNodeId}/messages", new { content = "Visible research only" }));
        Assert.DoesNotContain("ARCHIVED_SECRET", factory.Engine.LastChat!.Context);
        await Success(await client.PostAsJsonAsync($"/api/nodes/{branch}/restore", new { expectedVersion = Version(await State(client)) }));
        Assert.Single(Node(await State(client), child).GetProperty("findings").EnumerateArray());
        await Success(await client.PostAsJsonAsync($"/api/workspaces/{workspace.Id}/archive", new { }));
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"/api/nodes/{child}/notes", new { text = "Cannot mutate archive" })).StatusCode);
        await Success(await client.PostAsJsonAsync($"/api/workspaces/{workspace.Id}/restore", new { }));
        Assert.Single(Node(await State(client), child).GetProperty("findings").EnumerateArray());
    }

    [Fact]
    public async Task Active_chat_blocks_tree_edits_only_in_its_own_workspace()
    {
        using var factory = new AtlasFactory(); using var global = factory.CreateClient(); var a = await CreateWorkspace(global, "Chat A"); var b = await CreateWorkspace(global, "Chat B");
        using var ca = Selected(factory, a.Id); using var cb = Selected(factory, b.Id); var na = await AtlasFactory.CreateAsync(ca, a.RootNodeId, "Waiting"); var nb = await AtlasFactory.CreateAsync(cb, b.RootNodeId, "Independent");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var release = new TaskCompletionSource<ChatOutput>(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Engine.ChatHandler = (_, _) => { entered.SetResult(); return release.Task; };
        var chat = ca.PostAsJsonAsync($"/api/nodes/{na}/messages", new { content = "In flight" });
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(HttpStatusCode.Conflict, (await ca.PatchAsJsonAsync($"/api/nodes/{na}", new { title = "Blocked", expectedVersion = Version(await State(ca)) })).StatusCode);
            await Success(await cb.PatchAsJsonAsync($"/api/nodes/{nb}", new { title = "Independent edit", expectedVersion = Version(await State(cb)) }));
        }
        finally { release.TrySetResult(new("Done", [])); }
        await Success(await chat);
        await Success(await ca.PatchAsJsonAsync($"/api/nodes/{na}", new { title = "Now allowed", expectedVersion = Version(await State(ca)) }));
    }

    [Fact]
    public async Task Semantic_context_is_opt_in_and_explicit_evidence_links_keep_original_ids()
    {
        using var factory = new AtlasFactory(); using var global = factory.CreateClient(); var workspace = await CreateWorkspace(global, "Associations"); using var client = Selected(factory, workspace.Id);
        var a = await AtlasFactory.CreateAsync(client, workspace.RootNodeId, "Selected"); var b = await AtlasFactory.CreateAsync(client, workspace.RootNodeId, "Related");
        var evidence = await Success(await client.PostAsJsonAsync($"/api/nodes/{b}/notes", new { text = "LINKED_SECRET", kind = "experiment" }));
        await Success(await client.PostAsJsonAsync($"/api/nodes/{b}/notes", new { text = "UNLINKED_SECRET", kind = "finding" }));
        await Success(await client.PostAsJsonAsync("/api/relations", new { fromNodeId = a, toNodeId = b, kind = "derivedFrom", expectedVersion = Version(await State(client)) }));
        factory.Engine.ChatHandler = (input, _) => Task.FromResult(new ChatOutput(input.Context.Contains("LINKED_SECRET") ? "RELATED_RESPONSE_SECRET" : "Selected response", []));
        await Success(await client.PostAsJsonAsync($"/api/nodes/{a}/messages", new { content = "Selected only" })); Assert.DoesNotContain("LINKED_SECRET", factory.Engine.LastChat!.Context);
        await Success(await client.PostAsJsonAsync($"/api/nodes/{a}/messages", new { content = "Include related", includeRelated = true })); Assert.Contains("LINKED_SECRET", factory.Engine.LastChat!.Context);
        await Success(await client.PostAsJsonAsync($"/api/nodes/{a}/messages", new { content = "Disable related again" }));
        Assert.DoesNotContain(factory.Engine.LastChat!.History, m => m.Content.Contains("RELATED_RESPONSE_SECRET"));
        await Success(await client.PostAsJsonAsync("/api/evidence-links", new { nodeId = a, findingId = evidence.GetProperty("id").GetString(), expectedVersion = Version(await State(client)) }));
        await Success(await client.PostAsJsonAsync($"/api/nodes/{a}/messages", new { content = "Explicitly linked evidence" }));
        Assert.Contains("LINKED_SECRET", factory.Engine.LastChat!.Context); Assert.DoesNotContain("UNLINKED_SECRET", factory.Engine.LastChat.Context);
        var state = await State(client); Assert.Empty(Node(state, a).GetProperty("findings").EnumerateArray()); Assert.Equal(2, Node(state, b).GetProperty("findings").GetArrayLength());
        var linkId = state.GetProperty("evidenceLinks")[0].GetProperty("id").GetString();
        using var remove = new HttpRequestMessage(HttpMethod.Delete, $"/api/evidence-links/{linkId}?expectedVersion={Version(state)}") { Content = JsonContent.Create(new { }) };
        await Success(await client.SendAsync(remove));
        Assert.NotEqual(JsonValueKind.Null, (await State(client)).GetProperty("evidenceLinks")[0].GetProperty("archivedAt").ValueKind);
    }

    [Fact]
    public async Task Tree_batch_is_atomic_and_undo_archives_new_containers_without_destroying_evidence()
    {
        using var factory = new AtlasFactory(); using var global = factory.CreateClient(); var workspace = await CreateWorkspace(global, "Batch"); using var client = Selected(factory, workspace.Id);
        var method = await AtlasFactory.CreateAsync(client, workspace.RootNodeId, "Method");
        using var scope = factory.Services.CreateScope(); var editor = scope.ServiceProvider.GetRequiredService<TreeEditor>();
        var version = Version(await State(client));
        var invalid = await Assert.ThrowsAsync<AtlasProblem>(() => editor.ApplyAsync(workspace.Id, new(version,
            [new("create", Key: "invalid", ParentId: method, Title: "Invalid container"), new("move", NodeId: method, ParentKey: "invalid")]), CancellationToken.None));
        Assert.Equal(400, invalid.Status);
        Assert.Equal(2, (await State(client)).GetProperty("nodes").GetArrayLength());
        Assert.Empty((await client.GetFromJsonAsync<JsonElement>("/api/history")).EnumerateArray());
        var result = await editor.ApplyAsync(workspace.Id, new(version,
            [new("create", Key: "domain", ParentId: workspace.RootNodeId, Title: "Domain", Category: "domain"), new("move", NodeId: method, ParentKey: "domain"), new("update", NodeId: method, Category: "method")], "Organize methods"), CancellationToken.None);
        var state = await State(client); Assert.Equal("method", Node(state, method).GetProperty("category").GetString());
        Assert.Equal(result.CreatedNodeIds["domain"], Node(state, method).GetProperty("parentId").GetString());
        await Success(await client.PostAsJsonAsync($"/api/nodes/{method}/notes", new { text = "Preserve observations", kind = "benchmark" }));
        await Success(await client.PostAsJsonAsync($"/api/history/{result.AuditId}/undo", new { expectedVersion = result.StructureVersion }));
        state = await State(client); Assert.Equal(workspace.RootNodeId, Node(state, method).GetProperty("parentId").GetString()); Assert.Equal("topic", Node(state, method).GetProperty("category").GetString());
        Assert.Single(Node(state, method).GetProperty("findings").EnumerateArray()); Assert.NotEqual(JsonValueKind.Null, Node(state, result.CreatedNodeIds["domain"]).GetProperty("archivedAt").ValueKind);
    }

    [Fact]
    public async Task Moving_a_subtree_checks_descendant_depth_before_changing_any_parent()
    {
        using var factory = new AtlasFactory(); factory.Configuration["Research:MaxDepth"] = "2";
        using var global = factory.CreateClient(); var workspace = await CreateWorkspace(global, "Depth"); using var client = Selected(factory, workspace.Id);
        var first = await AtlasFactory.CreateAsync(client, workspace.RootNodeId, "First"); var child = await AtlasFactory.CreateAsync(client, first, "Deep child"); var second = await AtlasFactory.CreateAsync(client, workspace.RootNodeId, "Second");
        var before = await State(client);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"/api/nodes/{first}/move", new { parentId = second, expectedVersion = Version(before) })).StatusCode);
        var after = await State(client);
        Assert.Equal(Version(before), Version(after)); Assert.Equal(workspace.RootNodeId, Node(after, first).GetProperty("parentId").GetString());
        Assert.Equal(2, Node(after, child).GetProperty("depth").GetInt32());
    }

    [Fact]
    public async Task Additive_upgrade_assigns_legacy_workspace_and_immutable_budget_without_losing_data()
    {
        var path = Path.Combine(Path.GetTempPath(), "atlas-v02-legacy-" + Guid.NewGuid() + ".db");
        try
        {
            var options = new DbContextOptionsBuilder<AtlasDb>().UseSqlite($"Data Source={path}").Options;
            await using var db = new AtlasDb(options); await db.Database.EnsureCreatedAsync();
            var root = new ResearchNode { Kind = "workspace", Title = "Legacy root" }; var topic = new ResearchNode { ParentId = root.Id, Depth = 1, Title = "Original topic" }; var child = new ResearchNode { ParentId = topic.Id, Depth = 2, Title = "Original child" };
            var workspace = new Workspace { RootNodeId = root.Id, Name = "Legacy" }; db.Workspaces.Add(workspace); db.Nodes.AddRange(root, topic, child);
            db.Findings.Add(new() { NodeId = child.Id, Text = "Keep evidence" }); db.Messages.Add(new() { NodeId = child.Id, Content = "Keep conversation" }); await db.SaveChangesAsync(); db.ChangeTracker.Clear();
            await db.Database.ExecuteSqlRawAsync("""
                DROP TABLE "OrganizationPreviews";
                DROP TABLE "EvidenceLinks";
                DROP TABLE "NodeRelations";
                DROP TABLE "TreeChanges";
                DROP INDEX "IX_Nodes_WorkspaceId_ArchivedAt";
                DROP INDEX "IX_Nodes_BudgetRootId";
                ALTER TABLE "Nodes" DROP COLUMN "WorkspaceId";
                ALTER TABLE "Nodes" DROP COLUMN "BudgetRootId";
                ALTER TABLE "Nodes" DROP COLUMN "Category";
                ALTER TABLE "Nodes" DROP COLUMN "ArchivedAt";
                ALTER TABLE "Workspaces" DROP COLUMN "ArchivedAt";
                ALTER TABLE "Workspaces" DROP COLUMN "StructureVersion";
                ALTER TABLE "Proposals" DROP COLUMN "Origin";
                """);
            await WorkspaceSchemaUpgrade.ApplyAsync(db); await WorkspaceSchemaUpgrade.ApplyAsync(db);
            Assert.Equal(workspace.Id, (await db.Nodes.SingleAsync(n => n.Id == child.Id)).WorkspaceId);
            Assert.Equal(topic.Id, (await db.Nodes.SingleAsync(n => n.Id == child.Id)).BudgetRootId);
            Assert.Equal("Keep evidence", (await db.Findings.SingleAsync()).Text); Assert.Equal("Keep conversation", (await db.Messages.SingleAsync()).Content);
            Assert.Empty(await db.TreeChanges.ToListAsync()); Assert.Empty(await db.OrganizationPreviews.ToListAsync());
        }
        finally { File.Delete(path); }
    }
}
