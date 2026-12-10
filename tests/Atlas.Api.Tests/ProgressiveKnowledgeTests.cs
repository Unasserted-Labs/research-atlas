using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Atlas.Api.Conversations;
using Atlas.Api.Data;
using Atlas.Api.KnowledgeSummaries;
using Atlas.Api.Research;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Atlas.Api.Tests;

public sealed class ProgressiveKnowledgeTests
{
    private static Task<HttpResponseMessage> Read(HttpClient client, string tool, object arguments) =>
        client.PostAsJsonAsync("/agent/v1/knowledge/read", new { tool, arguments });

    [Fact]
    public async Task Agent_reads_require_read_capability_and_revalidate_grant_and_current_descendants()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient(); var (_, root) = await host.SetupAsync(owner);
        var allowed = await AtlasFactory.CreateAsync(owner, root, "Allowed branch"); var child = await AtlasFactory.CreateAsync(owner, allowed, "Movable child");
        var sibling = await AtlasFactory.CreateAsync(owner, root, "Different branch");
        var source = new Source { NodeId = child, Title = "Saved prototype", Url = "https://example.org/trial", Excerpt = "CURRENT_SCOPE_EVIDENCE" };
        using (var scope = host.Services.CreateScope()) { var db = scope.ServiceProvider.GetRequiredService<AtlasDb>(); db.Sources.Add(source); await db.SaveChangesAsync(); }
        var readable = await host.GrantAsync(owner, allowed, "read"); using var reader = IntegrationTestHost.Agent(readable.Url, readable.Token);
        var writable = await host.GrantAsync(owner, allowed, "submitEvidence"); using var writer = IntegrationTestHost.Agent(writable.Url, writable.Token);
        var request = new { sourceId = source.Id, offset = 0, length = 1000 };
        Assert.Equal(HttpStatusCode.Forbidden, (await Read(writer, "get_source", request)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Read(reader, "get_workspace_summary", new { })).StatusCode);
        var first = await Read(reader, "get_source", request); first.EnsureSuccessStatusCode(); Assert.Contains("CURRENT_SCOPE_EVIDENCE", await first.Content.ReadAsStringAsync());
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>(); var moved = await db.Nodes.SingleAsync(n => n.Id == child); moved.ParentId = sibling; await db.SaveChangesAsync();
        }
        Assert.Equal(HttpStatusCode.NotFound, (await Read(reader, "get_source", request)).StatusCode);
        (await owner.PostAsJsonAsync($"/api/integrations/grants/{readable.Id}/revoke", new { })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, (await Read(reader, "list_subtopics", new { nodeId = allowed, offset = 0, limit = 5 })).StatusCode);
        using var final = host.Services.CreateScope(); var finalDb = final.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Empty(await finalDb.Calls.ToListAsync()); Assert.Empty(await finalDb.Jobs.ToListAsync()); Assert.Empty(await finalDb.Set<KnowledgeSummaryRun>().ToListAsync());
    }

    [Fact]
    public async Task Original_import_read_is_limited_to_the_authorized_source_line_span_and_preserves_provenance()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient(); var (_, root) = await host.SetupAsync(owner);
        var branch = await AtlasFactory.CreateAsync(owner, root, "Imported topic");
        const string original = "# Workspace archive\nAUTHORIZED_ORIGINAL_DETAIL\nAn inconclusive prototype observation.\nPRIVATE_SIBLING_DOCUMENT_TEXT\n";
        var import = new MarkdownImport { TargetNodeId = root, FileName = "research.md", Markdown = original, ContentHash = "fixture-hash",
            Status = "applied", CharacterCount = original.Length, LineCount = 5 };
        var source = new Source { NodeId = branch, Title = "Imported observation", Excerpt = "Shortened imported excerpt.", Origin = "importedMarkdown",
            ImportId = import.Id, StartLine = 2, EndLine = 3, Url = $"/api/imports/{import.Id}/source?startLine=2&endLine=3" };
        using (var scope = host.Services.CreateScope()) { var db = scope.ServiceProvider.GetRequiredService<AtlasDb>(); db.Imports.Add(import); db.Sources.Add(source); await db.SaveChangesAsync(); }
        var grant = await host.GrantAsync(owner, branch, "read"); using var reader = IntegrationTestHost.Agent(grant.Url, grant.Token);
        var sourceResponse = await Read(reader, "get_source", new { sourceId = source.Id, offset = 0, length = 1000 }); sourceResponse.EnsureSuccessStatusCode();
        var sourceBody = await sourceResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("importedMarkdown", sourceBody.GetProperty("origin").GetString()); Assert.Equal(import.Id, sourceBody.GetProperty("importId").GetString());
        Assert.Equal(2, sourceBody.GetProperty("startLine").GetInt32()); Assert.Equal(3, sourceBody.GetProperty("endLine").GetInt32());
        var details = await Read(reader, "get_import_excerpt", new { sourceId = source.Id, offset = 0, length = 8000 }); details.EnsureSuccessStatusCode();
        var body = await details.Content.ReadAsStringAsync(); Assert.Contains("AUTHORIZED_ORIGINAL_DETAIL", body);
        Assert.Contains("inconclusive", body); Assert.DoesNotContain("PRIVATE_SIBLING_DOCUMENT_TEXT", body); Assert.DoesNotContain("Workspace archive", body);
        Assert.Equal(HttpStatusCode.BadRequest, (await Read(reader, "get_import_excerpt", new { sourceId = source.Id, offset = -1, length = 8000 })).StatusCode);
        using var final = host.Services.CreateScope(); var finalDb = final.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Equal(original, (await finalDb.Imports.SingleAsync()).Markdown); Assert.Empty(await finalDb.Calls.ToListAsync()); Assert.Empty(await finalDb.Set<KnowledgeSummaryRun>().ToListAsync());
    }

    [Fact]
    public async Task Malformed_numeric_tool_arguments_are_request_errors_and_reads_never_create_summary_work()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient(); var (_, root) = await host.SetupAsync(owner);
        var source = new Source { NodeId = root, Title = "A saved source", Url = "https://example.org/source", Excerpt = "A recorded observation." };
        using (var scope = host.Services.CreateScope()) { var db = scope.ServiceProvider.GetRequiredService<AtlasDb>(); db.Sources.Add(source); await db.SaveChangesAsync(); }
        var grant = await host.GrantAsync(owner, root, "read"); using var reader = IntegrationTestHost.Agent(grant.Url, grant.Token);
        foreach (var offset in new object[] { "wrong", true, new { nested = 1 }, 1.5, -1 })
            Assert.Equal(HttpStatusCode.BadRequest, (await Read(reader, "get_source", new { sourceId = source.Id, offset, length = 10 })).StatusCode);
        var missing = await Read(reader, "get_workspace_summary", new { }); missing.EnsureSuccessStatusCode();
        Assert.Contains("missing", await missing.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.BadRequest, (await Read(reader, "get_chat_attachment", new { attachmentId = "private", offset = 0, length = 10 })).StatusCode);
        using var final = host.Services.CreateScope(); var finalDb = final.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Empty(await finalDb.Calls.ToListAsync()); Assert.Empty(await finalDb.Set<KnowledgeSummaryRun>().ToListAsync()); Assert.Empty(await finalDb.Proposals.ToListAsync());
    }

    [Fact]
    public async Task Active_child_below_archived_ancestor_is_not_a_readable_agent_scope()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient(); var (_, root) = await host.SetupAsync(owner);
        var parent = await AtlasFactory.CreateAsync(owner, root, "Archived branch"); var child = await AtlasFactory.CreateAsync(owner, parent, "Child that still has an active row");
        var source = new Source { NodeId = child, Title = "Archived-tree evidence", Url = "https://example.org/archive", Excerpt = "ARCHIVED_ANCESTOR_SECRET" };
        using (var scope = host.Services.CreateScope()) { var db = scope.ServiceProvider.GetRequiredService<AtlasDb>(); db.Sources.Add(source); await db.SaveChangesAsync(); }
        var grant = await host.GrantAsync(owner, child, "read"); using var reader = IntegrationTestHost.Agent(grant.Url, grant.Token);
        (await Read(reader, "get_source", new { sourceId = source.Id, offset = 0, length = 1000 })).EnsureSuccessStatusCode();
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>(); (await db.Nodes.SingleAsync(n => n.Id == parent)).ArchivedAt = DateTime.UtcNow; await db.SaveChangesAsync();
            Assert.Null((await db.Nodes.SingleAsync(n => n.Id == child)).ArchivedAt);
        }
        var blocked = await Read(reader, "get_source", new { sourceId = source.Id, offset = 0, length = 1000 });
        Assert.Contains(blocked.StatusCode, new[] { HttpStatusCode.NotFound, HttpStatusCode.Conflict });
        Assert.DoesNotContain("ARCHIVED_ANCESTOR_SECRET", await blocked.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Explicit_evidence_sharing_allows_one_finding_and_its_source_without_sibling_topics_or_records()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient(); var (workspace, root) = await host.SetupAsync(owner);
        var selected = await AtlasFactory.CreateAsync(owner, root, "Selected concept"); var sibling = await AtlasFactory.CreateAsync(owner, root, "PRIVATE_SIBLING_TITLE");
        var shared = new Source { NodeId = sibling, Title = "Shared experimental record", Url = "https://example.org/shared", Excerpt = "SHARED_EXPERIMENT_DETAIL", Origin = "externalAgent" };
        var hidden = new Source { NodeId = sibling, Title = "Private original", Url = "https://example.org/private", Excerpt = "PRIVATE_OTHER_SOURCE" };
        var finding = new Finding { NodeId = sibling, Text = "SHARED_FINDING", Kind = "experiment", SourceIds = [shared.Id] };
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>(); db.Sources.AddRange(shared, hidden); db.Findings.AddRange(finding, new Finding { NodeId = sibling, Text = "PRIVATE_OTHER_FINDING" });
            db.EvidenceLinks.Add(new() { WorkspaceId = workspace, NodeId = selected, FindingId = finding.Id }); await db.SaveChangesAsync();
        }
        var grant = await host.GrantAsync(owner, selected, "read"); using var reader = IntegrationTestHost.Agent(grant.Url, grant.Token);
        var findings = await Read(reader, "get_experiments", new { nodeId = selected, offset = 0, limit = 10 }); findings.EnsureSuccessStatusCode();
        var text = await findings.Content.ReadAsStringAsync(); Assert.Contains("SHARED_FINDING", text); Assert.DoesNotContain("PRIVATE_", text);
        var source = await Read(reader, "get_source", new { sourceId = shared.Id, offset = 0, length = 1000 }); source.EnsureSuccessStatusCode();
        Assert.Contains("externalAgent", await source.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await Read(reader, "get_source", new { sourceId = hidden.Id, offset = 0, length = 1000 })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Read(reader, "get_topic_summary", new { nodeId = sibling })).StatusCode);
    }

    [Fact]
    public async Task Chat_citation_requires_supplied_source_and_each_model_continuation_has_a_durable_budget_reservation()
    {
        using var host = new AtlasFactory(); host.Configuration["Research:ContextCharacters"] = "2000";
        using var owner = host.CreateClient(); var root = await host.SetupAsync(owner);
        // This legitimate long URL makes the complete citation record exceed the
        // initial 2,000-character context, even after its excerpt is shortened.
        var source = new Source { NodeId = root, Title = "Long supporting record", Url = "https://example.org/details/" + new string('a', 1900),
            Excerpt = "DETAIL_RETRIEVED_ON_DEMAND " + new string('x', 12000), Origin = "externalAgent" };
        using (var scope = host.Services.CreateScope()) { var db = scope.ServiceProvider.GetRequiredService<AtlasDb>(); db.Sources.Add(source); await db.SaveChangesAsync(); }
        var created = await owner.PostAsJsonAsync("/api/conversations", new CreateConversationRequest("Study", "ask", [root])); created.EnsureSuccessStatusCode();
        var chat = (await created.Content.ReadFromJsonAsync<Conversation>())!;
        host.Engine.ChatHandler = (input, _) =>
        {
            Assert.DoesNotContain("DETAIL_RETRIEVED_ON_DEMAND", input.Context); Assert.NotNull(input.Knowledge);
            return Task.FromResult(new ChatOutput("This claim did not inspect the supporting record.", [source.Id]));
        };
        var uninspected = await owner.PostAsJsonAsync($"/api/conversations/{chat.Id}/messages", new MessageRequest("What does this record show?")); uninspected.EnsureSuccessStatusCode();
        Assert.Empty((await uninspected.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("assistant").GetProperty("citations").EnumerateArray());
        host.Engine.ChatHandler = async (input, ct) =>
        {
            Assert.DoesNotContain("DETAIL_RETRIEVED_ON_DEMAND", input.Context);
            var knowledge = Assert.IsType<ReadOnlyKnowledgeSession>(input.Knowledge);
            var result = await knowledge.ExecuteAsync("get_source", JsonSerializer.SerializeToElement(new { sourceId = source.Id, offset = 0, length = 1000 }), ct);
            Assert.Contains("DETAIL_RETRIEVED_ON_DEMAND", result); Assert.Contains(source.Id, knowledge.AllowedSourceIds);
            await knowledge.ReserveContinuationAsync(ct);
            return new ChatOutput("The recorded experiment is provisional and now inspectable.", [source.Id])
            { ModelRequests = 2, RetrievalCount = knowledge.CallCount, RetrievalNotices = knowledge.Notices.ToArray(), Usage = new(100, 20, 0) };
        };
        var inspected = await owner.PostAsJsonAsync($"/api/conversations/{chat.Id}/messages", new MessageRequest("Inspect the original supporting excerpt.")); inspected.EnsureSuccessStatusCode();
        var answer = (await inspected.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("assistant");
        Assert.Equal(source.Id, answer.GetProperty("citations")[0].GetString()); Assert.Equal(2, answer.GetProperty("contextReport").GetProperty("modelRequests").GetInt32());
        using var final = host.Services.CreateScope(); var finalDb = final.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Equal(3, await finalDb.Calls.CountAsync()); Assert.Single(await finalDb.Calls.Where(c => c.Kind == "chatContextLookup").ToListAsync());
        Assert.Empty(await finalDb.Jobs.ToListAsync()); Assert.Empty(await finalDb.Proposals.ToListAsync()); Assert.Empty(await finalDb.Set<KnowledgeSummaryRun>().ToListAsync());
    }
}
