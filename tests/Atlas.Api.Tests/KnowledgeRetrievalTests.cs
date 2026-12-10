using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Atlas.Api.Data;
using Atlas.Api.Knowledge;
using Atlas.Api.Research;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Atlas.Api.Tests;

public sealed class KnowledgeRetrievalTests
{
    [Fact]
    public async Task Question_retrieval_finds_old_relevant_evidence_after_large_unrelated_records_with_citations_inside_budget()
    {
        using var host = new AtlasFactory(); host.Configuration["Research:ContextCharacters"] = "2400";
        using var client = host.CreateClient(); var root = await host.SetupAsync(client);
        var topic = await AtlasFactory.CreateAsync(client, root, "Event delivery");
        using var serviceScope = host.Services.CreateScope(); var db = serviceScope.ServiceProvider.GetRequiredService<AtlasDb>();
        for (var i = 0; i < 20; i++) db.Findings.Add(new Finding { NodeId = topic, Text = new string('x', 3500) + " unrelated detail " + i });
        var source = new Source { NodeId = topic, Title = "Idempotency observations", Url = "https://example.org/idempotency", Excerpt = "A replay uses the original request key.", Origin = "externalAgent" };
        var relevant = new Finding { NodeId = topic, Kind = "experiment", Text = string.Join(' ', Enumerable.Repeat("neutral", 40)) + " Idempotency preserves the original request identity.", SourceIds = [source.Id], CreatedAt = DateTime.UtcNow.AddYears(-1) };
        db.Sources.Add(source); db.Findings.Add(relevant); await db.SaveChangesAsync();
        var result = await serviceScope.ServiceProvider.GetRequiredService<ContextBuilder>().BuildForQuestionAsync(root, "How does idempotency preserve request identity?", default);
        Assert.Contains(relevant.Id, result.Text); Assert.Contains(source.Id, result.AllowedSourceIds);
        Assert.Contains("Agent-supplied, unverified", result.Text); Assert.True(result.Truncated);
        Assert.True(result.Text.Length <= 2400, $"Context exceeded character budget: {result.Text.Length}");
        Assert.Contains("RETRIEVAL COVERAGE", result.Text); Assert.Empty(await db.Calls.ToListAsync());
    }

    [Fact]
    public async Task Search_preserves_conflicting_and_rejected_evidence_instead_of_treating_relevance_as_truth()
    {
        using var host = new AtlasFactory(); using var client = host.CreateClient(); var root = await host.SetupAsync(client);
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        db.Findings.AddRange(new Finding { NodeId = root, Kind = "hypothesis", Text = "Parallel delivery might reduce scheduler latency." },
            new Finding { NodeId = root, Kind = "rejectedApproach", Text = "Parallel delivery increased scheduler latency in the recorded trial." },
            new Finding { NodeId = root, Kind = "contradiction", Text = "Scheduler latency evidence conflicts between trials." });
        await db.SaveChangesAsync();
        var result = await client.GetFromJsonAsync<KnowledgeSearchResult>("/api/knowledge/search?query=scheduler%20latency");
        Assert.NotNull(result); Assert.Contains(result.Matches, x => x.Kind == "hypothesis");
        Assert.Contains(result.Matches, x => x.Kind == "rejectedApproach"); Assert.Contains(result.Matches, x => x.Kind == "contradiction");
        Assert.Contains("not evidence quality", result.Notice); Assert.Empty(await db.Calls.ToListAsync());
    }

    [Fact]
    public async Task Shared_evidence_does_not_expand_to_sibling_topics_or_other_workspace_records()
    {
        using var host = new AtlasFactory(); using var client = host.CreateClient(); var root = await host.SetupAsync(client);
        var selected = await AtlasFactory.CreateAsync(client, root, "Selected");
        var sibling = await AtlasFactory.CreateAsync(client, root, "PRIVATE_SIBLING_TITLE");
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        var workspace = await db.Workspaces.SingleAsync();
        var shared = new Finding { NodeId = sibling, Text = "Shared receipt evidence." };
        db.Findings.AddRange(shared, new Finding { NodeId = sibling, Text = "PRIVATE_SIBLING_NOTE" });
        db.EvidenceLinks.Add(new EvidenceLink { WorkspaceId = workspace.Id, NodeId = selected, FindingId = shared.Id });
        await db.SaveChangesAsync();
        var context = await scope.ServiceProvider.GetRequiredService<ContextBuilder>().BuildForQuestionAsync(selected, "Shared receipt evidence", default);
        Assert.Contains("Shared receipt evidence", context.Text); Assert.DoesNotContain("PRIVATE_SIBLING_NOTE", context.Text);
        Assert.DoesNotContain("PRIVATE_SIBLING_TITLE", context.Text); Assert.DoesNotContain(sibling, context.NodeIds);
        var other = await (await client.PostAsJsonAsync("/api/workspaces", new { name = "Unrelated workspace" })).Content.ReadFromJsonAsync<Workspace>();
        client.DefaultRequestHeaders.Add("X-Atlas-Workspace", other!.Id);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/knowledge/search?query=Shared&nodeId=" + selected)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/knowledge/topics/" + selected)).StatusCode);
    }

    [Fact]
    public async Task Archived_evidence_is_removed_and_live_knowledge_updates_are_visible_without_summary_cache_staleness()
    {
        using var host = new AtlasFactory(); using var client = host.CreateClient(); var root = await host.SetupAsync(client);
        var topic = await AtlasFactory.CreateAsync(client, root, "Receipt lifecycle");
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        var finding = new Finding { NodeId = topic, Text = "Snapshot supports the initial hypothesis." }; db.Findings.Add(finding); await db.SaveChangesAsync();
        var first = await KnowledgeRetrieval.SearchAsync(db, root, "snapshot", 10, default); Assert.Contains(first.Matches, m => m.Id == finding.Id);
        finding.Text = "Snapshot now contradicts the initial hypothesis."; finding.Kind = "contradiction"; await db.SaveChangesAsync();
        var second = await KnowledgeRetrieval.SearchAsync(db, root, "snapshot", 10, default); Assert.Contains(second.Matches, m => m.Text.Contains("contradicts") && m.Kind == "contradiction");
        (await db.Nodes.SingleAsync(n => n.Id == topic)).ArchivedAt = DateTime.UtcNow; await db.SaveChangesAsync();
        var third = await KnowledgeRetrieval.SearchAsync(db, root, "snapshot", 10, default); Assert.DoesNotContain(third.Matches, m => m.Id == finding.Id);
        Assert.Equal(HttpStatusCode.Conflict, (await client.GetAsync("/api/knowledge/topics/" + topic)).StatusCode);
    }

    [Fact]
    public async Task Topic_brief_keeps_real_sources_and_reports_omitted_material_without_starting_work()
    {
        using var host = new AtlasFactory(); using var client = host.CreateClient(); var root = await host.SetupAsync(client);
        var response = await client.GetFromJsonAsync<JsonElement>("/api/knowledge/topics/" + root + "?question=What%20is%20known");
        Assert.Equal(root, response.GetProperty("id").GetString());
        Assert.Contains("derived guidance", response.GetProperty("notice").GetString());
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Empty(await db.Calls.ToListAsync()); Assert.Empty(await db.Jobs.ToListAsync()); Assert.Empty(await db.Proposals.ToListAsync());
    }

    [Fact]
    public void Reuse_fingerprint_preserves_negation_punctuation_scope_instructions_and_evidence_revision()
    {
        var first = KnowledgeRetrieval.Fingerprint("scope", "Does C++ work?", "Retain failed experiments", ["b", "a"]);
        Assert.Equal(first, KnowledgeRetrieval.Fingerprint("scope", "  does C++  work? ", "Retain failed experiments", ["a", "b"]));
        Assert.NotEqual(first, KnowledgeRetrieval.Fingerprint("scope", "Does C work?", "Retain failed experiments", ["a", "b"]));
        Assert.NotEqual(first, KnowledgeRetrieval.Fingerprint("scope", "Does C++ not work?", "Retain failed experiments", ["a", "b"]));
        Assert.NotEqual(first, KnowledgeRetrieval.Fingerprint("other", "Does C++ work?", "Retain failed experiments", ["a", "b"]));
        Assert.NotEqual(first, KnowledgeRetrieval.Fingerprint("scope", "Does C++ work?", "Changed requirement", ["a", "b"]));
        Assert.NotEqual(first, KnowledgeRetrieval.Fingerprint("scope", "Does C++ work?", "Retain failed experiments", ["a", "b", "c"]));
    }
}
