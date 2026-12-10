using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Atlas.Api.Backups;
using Atlas.Api.Data;
using Atlas.Api.Ingestion;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Atlas.Api.Tests;

public sealed class BackupTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static async Task<(JsonObject Backup, string WorkspaceId, string TopicId)> Fixture(AtlasFactory factory, HttpClient client)
    {
        var root = await factory.SetupAsync(client);
        var topic = await AtlasFactory.CreateAsync(client, root, "Methods");
        var child = await AtlasFactory.CreateAsync(client, topic, "Constraints");
        const string markdown = "# Methods\r\nDecision: keep boundaries configurable.\r\nOpen question: which constraints converge?\r\n";
        var sourceData = ImportRules.ValidateMarkdown(markdown);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            var workspace = await db.Workspaces.SingleAsync();
            var plan = new ImportPlan("Imported evidence", "Continue with convergence tests.",
                [new("methods", null, topic, "Methods", "How should constraints behave?", "Preserve decisions.",
                    [new("decision", "Keep boundaries configurable.", 2, 2, [])], [])], []);
            var import = new MarkdownImport { TargetNodeId = topic, FileName = "handoff.md", Markdown = markdown,
                ContentHash = sourceData.Hash, LineCount = sourceData.Lines, CharacterCount = markdown.Length,
                Status = "applied", Provider = "demo", Model = "test", PlanJson = JsonSerializer.Serialize(plan, Json), AppliedNodeIds = [topic] };
            db.Imports.Add(import);
            var source = new Source { NodeId = topic, Title = "Original handoff", Url = $"/api/imports/{import.Id}/source?startLine=2&endLine=2",
                Excerpt = "Decision: keep boundaries configurable.", Origin = "importedMarkdown", ImportId = import.Id, StartLine = 2, EndLine = 2, ImportedAt = DateTime.UtcNow };
            db.Sources.Add(source);
            var finding = new Finding { NodeId = topic, Text = "Keep boundaries configurable.", Kind = "decision", SourceIds = [source.Id], ImportId = import.Id, StartLine = 2, EndLine = 2 };
            db.Findings.Add(finding);
            db.Proposals.Add(new() { ParentNodeId = topic, Title = "Convergence", Question = "Which constraint converges?", Rationale = "An open question", Status = "deferred" });
            db.Messages.Add(new() { NodeId = topic, Role = "assistant", Content = "The saved decision is available.", Citations = [source.Id], ScopeNodeIds = [topic, child] });
            db.Calls.Add(new() { NodeId = child, BudgetRootId = topic, Kind = "chat" });
            db.NodeRelations.Add(new() { WorkspaceId = workspace.Id, FromNodeId = topic, ToNodeId = child, Kind = "relatedTo", Notes = "Shared method" });
            db.EvidenceLinks.Add(new() { WorkspaceId = workspace.Id, NodeId = child, FindingId = finding.Id });
            await db.SaveChangesAsync();
        }
        var exported = await client.GetFromJsonAsync<JsonObject>("/api/export");
        var id = exported!["state"]!["workspace"]!["id"]!.GetValue<string>();
        return (exported, id, topic);
    }

    private static HttpClient Selected(AtlasFactory factory, string id)
    {
        var client = factory.CreateClient(); client.DefaultRequestHeaders.Add("X-Atlas-Workspace", id); return client;
    }
    private static async Task<JsonElement> Success(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    [Fact]
    public async Task Restore_copies_an_isolated_workspace_and_preserves_original_source_and_all_references()
    {
        using var factory = new AtlasFactory(); using var client = factory.CreateClient();
        var fixture = await Fixture(factory, client);
        var preflight = await Success(await client.PostAsJsonAsync("/api/workspaces/restore/validate", new { backup = fixture.Backup, name = "Restored research" }));
        Assert.Equal(3, preflight.GetProperty("counts").GetProperty("nodes").GetInt32());
        Assert.Equal(1, (await client.GetFromJsonAsync<JsonElement>("/api/workspaces")).GetArrayLength());
        var restored = await Success(await client.PostAsJsonAsync("/api/workspaces/restore", new { backup = fixture.Backup, name = "Restored research" }));
        var newId = restored.GetProperty("workspace").GetProperty("id").GetString()!;
        Assert.NotEqual(fixture.WorkspaceId, newId);
        using var copy = Selected(factory, newId); using var original = Selected(factory, fixture.WorkspaceId);
        var oldState = await original.GetFromJsonAsync<JsonElement>("/api/state");
        Assert.Contains(oldState.GetProperty("nodes").EnumerateArray(), n => n.GetProperty("id").GetString() == fixture.TopicId);
        var state = await copy.GetFromJsonAsync<JsonElement>("/api/state");
        var nodes = state.GetProperty("nodes").EnumerateArray().ToArray();
        Assert.All(nodes, n => Assert.Equal(newId, n.GetProperty("workspaceId").GetString()));
        Assert.DoesNotContain(nodes, n => n.GetProperty("id").GetString() == fixture.TopicId);
        var methods = nodes.Single(n => n.GetProperty("title").GetString() == "Methods");
        var source = Assert.Single(methods.GetProperty("sources").EnumerateArray());
        var finding = Assert.Single(methods.GetProperty("findings").EnumerateArray());
        Assert.Equal(source.GetProperty("id").GetString(), finding.GetProperty("sourceIds")[0].GetString());
        var sourceId = source.GetProperty("importId").GetString();
        Assert.StartsWith($"/api/imports/{sourceId}/source", source.GetProperty("url").GetString());
        Assert.Equal(fixture.Backup["imports"]![0]!["markdown"]!.GetValue<string>(), await copy.GetStringAsync($"/api/imports/{sourceId}/source"));
        var messages = await copy.GetFromJsonAsync<JsonElement>($"/api/nodes/{methods.GetProperty("id").GetString()}/messages");
        Assert.Equal(source.GetProperty("id").GetString(), messages[0].GetProperty("citations")[0].GetString());
        var exported = await copy.GetFromJsonAsync<JsonElement>("/api/export");
        Assert.Equal(10, exported.GetProperty("formatVersion").GetInt32());
        Assert.Single(exported.GetProperty("calls").EnumerateArray());
        Assert.Single(exported.GetProperty("relations").EnumerateArray());
        Assert.Single(exported.GetProperty("evidenceLinks").EnumerateArray());
        Assert.Equal(finding.GetProperty("id").GetString(), exported.GetProperty("evidenceLinks")[0].GetProperty("findingId").GetString());
        var roundtrip = await Success(await copy.PostAsJsonAsync("/api/workspaces/restore/validate", new { backup = exported }));
        Assert.True(roundtrip.GetProperty("valid").GetBoolean());
        Assert.Equal(HttpStatusCode.NotFound, (await original.GetAsync($"/api/imports/{sourceId}/source")).StatusCode);
    }

    [Fact]
    public async Task Format_one_restores_without_executing_old_jobs_or_analyses()
    {
        using var factory = new AtlasFactory(); using var client = factory.CreateClient(); var fixture = await Fixture(factory, client);
        var backup = fixture.Backup; backup["formatVersion"] = 1;
        foreach (var field in new[] { "calls", "relations", "evidenceLinks", "treeChanges", "organizationPreviews" }) backup.Remove(field);
        foreach (var node in backup["state"]!["nodes"]!.AsArray())
            foreach (var field in new[] { "workspaceId", "category", "archivedAt", "budgetRootId" }) node!.AsObject().Remove(field);
        backup["state"]!["workspace"]!.AsObject().Remove("structureVersion");
        var job = new ResearchJob { NodeId = fixture.TopicId, Status = "queued", Provider = "openai" };
        backup["state"]!["jobs"]!.AsArray().Add(JsonSerializer.SerializeToNode(job, Json));
        backup["imports"]![0]!["detail"]!["status"] = "analyzing";
        var restored = await Success(await client.PostAsJsonAsync("/api/workspaces/restore", new { backup }));
        using var copy = Selected(factory, restored.GetProperty("workspace").GetProperty("id").GetString()!);
        var state = await copy.GetFromJsonAsync<JsonElement>("/api/state");
        Assert.Equal("failed", state.GetProperty("jobs")[0].GetProperty("status").GetString());
        var imports = await copy.GetFromJsonAsync<JsonElement>("/api/imports");
        Assert.Equal("failed", imports[0].GetProperty("status").GetString());
        Assert.Contains("Format 1", restored.GetProperty("warnings").ToString());
    }

    [Theory]
    [InlineData("cycle")]
    [InlineData("depth")]
    [InlineData("source")]
    [InlineData("hash")]
    [InlineData("owner")]
    [InlineData("duplicate")]
    [InlineData("version")]
    [InlineData("missing-id")]
    [InlineData("duplicate-relation")]
    [InlineData("duplicate-evidence-link")]
    [InlineData("archived-parent")]
    [InlineData("null-finding-kind")]
    [InlineData("null-proposal-question")]
    [InlineData("null-message-content")]
    [InlineData("null-history-kind")]
    [InlineData("null-root-id")]
    public async Task Invalid_backups_are_rejected_before_any_workspace_is_written(string fault)
    {
        using var factory = new AtlasFactory(); using var client = factory.CreateClient(); var fixture = await Fixture(factory, client);
        var backup = fixture.Backup; var nodes = backup["state"]!["nodes"]!.AsArray();
        var topic = nodes.Single(n => n!["id"]!.GetValue<string>() == fixture.TopicId)!;
        switch (fault)
        {
            case "cycle": topic["parentId"] = fixture.TopicId; break;
            case "depth": topic["depth"] = 99; break;
            case "source": topic["findings"]![0]!["sourceIds"] = new JsonArray("missing"); break;
            case "hash": backup["imports"]![0]!["markdown"] = "Changed source"; break;
            case "owner": topic["workspaceId"] = Guid.NewGuid().ToString(); break;
            case "duplicate": nodes.Add(topic.DeepClone()); break;
            case "version": backup["formatVersion"] = 999; break;
            case "missing-id": topic.AsObject().Remove("id"); break;
            case "duplicate-relation":
                var relation = backup["relations"]![0]!.DeepClone(); relation["id"] = Guid.NewGuid().ToString(); backup["relations"]!.AsArray().Add(relation); break;
            case "duplicate-evidence-link":
                var link = backup["evidenceLinks"]![0]!.DeepClone(); link["id"] = Guid.NewGuid().ToString(); backup["evidenceLinks"]!.AsArray().Add(link); break;
            case "archived-parent": topic["archivedAt"] = DateTime.UtcNow; break;
            case "null-finding-kind": topic["findings"]![0]!["kind"] = null; break;
            case "null-proposal-question": backup["state"]!["proposals"]![0]!["question"] = null; break;
            case "null-message-content": backup["messages"]![0]!["content"] = null; break;
            case "null-history-kind":
                var history = JsonSerializer.SerializeToNode(new TreeChange { WorkspaceId = fixture.WorkspaceId, BeforeVersion = 0, AfterVersion = 1, BeforeJson = "{}", AfterJson = "{}" }, Json)!;
                history["kind"] = null; backup["treeChanges"]!.AsArray().Add(history); break;
            case "null-root-id": backup["state"]!["workspace"]!["rootNodeId"] = null; break;
        }
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/workspaces/restore/validate", new { backup })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/workspaces/restore", new { backup })).StatusCode);
        Assert.Equal(1, (await client.GetFromJsonAsync<JsonElement>("/api/workspaces")).GetArrayLength());
        Assert.Equal(3, (await client.GetFromJsonAsync<JsonElement>("/api/state")).GetProperty("nodes").GetArrayLength());
    }

    [Fact]
    public async Task Maximum_length_workspace_name_gets_a_valid_default_without_changing_explicit_names()
    {
        using var factory = new AtlasFactory(); using var client = factory.CreateClient(); var fixture = await Fixture(factory, client);
        fixture.Backup["state"]!["workspace"]!["name"] = new string('A', 120);
        var preview = await Success(await client.PostAsJsonAsync("/api/workspaces/restore/validate", new { backup = fixture.Backup }));
        var suggested = preview.GetProperty("workspaceName").GetString()!;
        Assert.Equal(120, suggested.Length); Assert.EndsWith(" (restored)", suggested);
        var restored = await Success(await client.PostAsJsonAsync("/api/workspaces/restore", new { backup = fixture.Backup }));
        Assert.Equal(suggested, restored.GetProperty("workspace").GetProperty("name").GetString());
        var explicitName = new string('B', 120);
        preview = await Success(await client.PostAsJsonAsync("/api/workspaces/restore/validate", new { backup = fixture.Backup, name = explicitName }));
        Assert.Equal(explicitName, preview.GetProperty("workspaceName").GetString());
    }

    [Fact]
    public async Task Historical_blank_optional_fields_and_retired_duplicate_links_remain_restorable()
    {
        using var factory = new AtlasFactory(); using var client = factory.CreateClient(); var fixture = await Fixture(factory, client);
        var topic = fixture.Backup["state"]!["nodes"]!.AsArray().Single(n => n!["id"]!.GetValue<string>() == fixture.TopicId)!;
        topic["question"] = ""; topic["summary"] = ""; topic["sources"]![0]!["title"] = ""; topic["sources"]![0]!["excerpt"] = "";
        fixture.Backup["state"]!["proposals"]![0]!["rationale"] = "";
        foreach (var name in new[] { "relations", "evidenceLinks" })
        {
            var retired = fixture.Backup[name]![0]!.DeepClone(); retired["id"] = Guid.NewGuid().ToString(); retired["archivedAt"] = DateTime.UtcNow;
            fixture.Backup[name]!.AsArray().Add(retired);
        }
        await Success(await client.PostAsJsonAsync("/api/workspaces/restore/validate", new { backup = fixture.Backup }));
        var restored = await Success(await client.PostAsJsonAsync("/api/workspaces/restore", new { backup = fixture.Backup }));
        Assert.Equal(2, restored.GetProperty("counts").GetProperty("relations").GetInt32());
        Assert.Equal(2, restored.GetProperty("counts").GetProperty("evidenceLinks").GetInt32());
    }
}
