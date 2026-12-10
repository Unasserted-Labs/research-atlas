using System.Text.Json;
using Atlas.Api.Data;
using Atlas.Api.KnowledgeGraph;

namespace Atlas.Api.Tests;

public class ImportProjectionTests
{
    [Fact]
    public void Graph_keeps_imported_decisions_distinct_and_links_evidence_to_original_document()
    {
        var workspace = new Workspace { RootNodeId = "root", Name = "Research" };
        var root = new ResearchNode { Id = "root", Title = "Research", Kind = "workspace" };
        var topic = new ResearchNode
        {
            Id = "matter", ParentId = "root", Title = "Evidence retrieval", Depth = 1,
            Sources = [new Source
            {
                Id = "source", NodeId = "matter", Title = "handoff.md — imported, unverified",
                Url = "/api/imports/import/source?startLine=8&endLine=10", Origin = "importedMarkdown",
                ImportId = "import", StartLine = 8, EndLine = 10,
                ImportedAt = new DateTime(2026, 12, 9, 19, 0, 0, DateTimeKind.Utc)
            }],
            Findings = [new Finding
            {
                Id = "decision", NodeId = "matter", Text = "Keep the context budget configurable.",
                Kind = "decision", Confidence = "low", SourceIds = ["source"], ImportId = "import",
                StartLine = 8, EndLine = 10
            }]
        };
        var import = new GraphImport("import", "root", "handoff.md", "original-content-sha256", 25,
            new DateTime(2026, 12, 9, 19, 0, 0, DateTimeKind.Utc), ["matter", "root", "matter"]);

        var payload = OmnigraphProjection.BuildNdjson(workspace, [root, topic], [], [], [import]);
        var rows = payload.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
        var document = Assert.Single(rows, row => row.TryGetProperty("type", out var type) && type.GetString() == "ImportDocument");
        Assert.Equal("original-content-sha256", document.GetProperty("data").GetProperty("contentHash").GetString());
        Assert.Equal("/api/imports/import/source", document.GetProperty("data").GetProperty("sourceUrl").GetString());
        var source = Assert.Single(rows, row => row.TryGetProperty("type", out var type) && type.GetString() == "Source");
        Assert.Equal("importedMarkdown", source.GetProperty("data").GetProperty("origin").GetString());
        Assert.Equal(8, source.GetProperty("data").GetProperty("startLine").GetInt32());
        var finding = Assert.Single(rows, row => row.TryGetProperty("type", out var type) && type.GetString() == "Finding");
        Assert.Equal("decision", finding.GetProperty("data").GetProperty("kind").GetString());
        Assert.Equal("low", finding.GetProperty("data").GetProperty("confidence").GetString());
        var provenance = Assert.Single(rows, row => row.TryGetProperty("edge", out var edge) && edge.GetString() == "ImportedFrom");
        Assert.Equal("source", provenance.GetProperty("from").GetString());
        Assert.Equal("import", provenance.GetProperty("to").GetString());
        Assert.Equal(2, rows.Count(row => row.TryGetProperty("edge", out var edge) && edge.GetString() == "ImportedInto"));
        Assert.Equal(payload, OmnigraphProjection.BuildNdjson(workspace, [root, topic], [], [], [import]));
    }
}
