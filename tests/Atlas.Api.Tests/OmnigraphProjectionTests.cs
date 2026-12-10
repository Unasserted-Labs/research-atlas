using System.Text.Json;
using Atlas.Api.Data;
using Atlas.Api.KnowledgeGraph;

namespace Atlas.Api.Tests;

public sealed class OmnigraphProjectionTests
{
    private static JsonElement[] Records(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
    private static JsonElement Node(JsonElement[] rows, string id) => Assert.Single(rows, row => row.TryGetProperty("type", out _) && row.GetProperty("id").GetString() == id);
    private static JsonElement Edge(JsonElement[] rows, string id) => Assert.Single(rows, row => row.TryGetProperty("edge", out _) && row.GetProperty("id").GetString() == id);
    private static Workspace Workspace(string id, bool archived = false) => new() { Id = id, RootNodeId = id + "-root", Name = id, Instructions = id + " instructions", ArchivedAt = archived ? DateTime.UtcNow : null };
    private static ResearchNode Root(Workspace workspace) => new() { Id = workspace.RootNodeId, WorkspaceId = workspace.Id, Kind = "workspace", Title = workspace.Name, Category = "domain" };
    private static ResearchNode Topic(Workspace workspace, string id, string? parent = null) => new() { Id = id, WorkspaceId = workspace.Id, ParentId = parent ?? workspace.RootNodeId, Title = id, Category = "method" };
    private static string Project(IReadOnlyList<Workspace> workspaces, IReadOnlyList<ResearchNode> nodes,
        IReadOnlyList<NodeRelation>? relations = null, IReadOnlyList<EvidenceLink>? links = null,
        IReadOnlyList<Proposal>? proposals = null, IReadOnlyList<GraphImport>? imports = null) =>
        OmnigraphProjection.BuildNdjson(workspaces, nodes, proposals ?? [], [], imports, relations ?? [], links ?? []);

    [Fact]
    public void Reparent_and_undo_update_one_stable_child_edge_without_changing_research_ids()
    {
        var workspace = Workspace("a"); var root = Root(workspace); var left = Topic(workspace, "left"); var right = Topic(workspace, "right"); var child = Topic(workspace, "child", left.Id);
        var original = Project([workspace], [root, left, right, child]); var before = Records(original);
        Assert.Equal("left", Edge(before, "ContainsChild:child").GetProperty("from").GetString());
        child.ParentId = right.Id;
        var moved = Records(Project([workspace], [root, left, right, child]));
        Assert.Equal("right", Edge(moved, "ContainsChild:child").GetProperty("from").GetString());
        Assert.Equal(3, moved.Count(row => row.TryGetProperty("edge", out var edge) && edge.GetString() == "Contains"));
        Assert.DoesNotContain(moved, row => row.GetProperty("id").GetString()!.StartsWith("Contains:", StringComparison.Ordinal));
        Assert.Equal(Node(before, "child").GetRawText(), Node(moved, "child").GetRawText());
        child.ParentId = left.Id; Assert.Equal(original, Project([workspace], [child, right, left, root]));
    }

    [Fact]
    public void All_workspaces_and_archived_records_remain_projected_with_inactive_relationships()
    {
        var a = Workspace("a"); var b = Workspace("b", archived: true); var ra = Root(a); var rb = Root(b);
        var na = Topic(a, "a-method"); var nb = Topic(b, "b-method");
        nb.Sources.Add(new() { Id = "source", NodeId = nb.Id, Url = "https://example.org/source" });
        nb.Findings.Add(new() { Id = "finding", NodeId = nb.Id, Text = "Preserved history", SourceIds = ["source"] });
        var rows = Records(Project([a, b], [ra, rb, na, nb]));
        Assert.Equal(2, rows.Count(row => row.TryGetProperty("type", out var type) && type.GetString() == "Workspace"));
        Assert.Equal("a instructions", Node(rows, ra.Id).GetProperty("data").GetProperty("instructions").GetString());
        Assert.Equal("b instructions", Node(rows, rb.Id).GetProperty("data").GetProperty("instructions").GetString());
        Assert.False(Node(rows, na.Id).GetProperty("data").GetProperty("archived").GetBoolean());
        Assert.True(Node(rows, nb.Id).GetProperty("data").GetProperty("archived").GetBoolean());
        Assert.Equal("b", Node(rows, "finding").GetProperty("data").GetProperty("workspaceId").GetString());
        Assert.False(Edge(rows, "ContainsChild:b-method").GetProperty("data").GetProperty("active").GetBoolean());
        Assert.False(Edge(rows, "HasFinding:b-method:finding").GetProperty("data").GetProperty("active").GetBoolean());
        Assert.False(Edge(rows, "HasSource:b-method:source").GetProperty("data").GetProperty("active").GetBoolean());
    }

    [Fact]
    public void Typed_relations_and_shared_evidence_keep_identity_when_tombstoned()
    {
        var workspace = Workspace("a"); var root = Root(workspace); var first = Topic(workspace, "first"); var second = Topic(workspace, "second");
        first.Sources.Add(new() { Id = "paper", NodeId = first.Id, Url = "https://example.org/paper" });
        first.Findings.Add(new() { Id = "measurement", NodeId = first.Id, Kind = "benchmark", Text = "One measurement", SourceIds = ["paper"] });
        var relation = new NodeRelation { Id = "method-use", WorkspaceId = workspace.Id, FromNodeId = second.Id, ToNodeId = first.Id, Kind = "usesMethod", Notes = "Shares this method" };
        var findingLink = new EvidenceLink { Id = "shared-measurement", WorkspaceId = workspace.Id, NodeId = second.Id, FindingId = "measurement" };
        var sourceLink = new EvidenceLink { Id = "shared-paper", WorkspaceId = workspace.Id, NodeId = second.Id, SourceId = "paper" };
        var before = Records(Project([workspace], [root, first, second], [relation], [findingLink, sourceLink]));
        Assert.Equal("usesMethod", Edge(before, "Relation:method-use").GetProperty("data").GetProperty("kind").GetString());
        Assert.Equal("measurement", Edge(before, "EvidenceLink:shared-measurement").GetProperty("to").GetString());
        Assert.Equal("HasSource", Edge(before, "EvidenceLink:shared-paper").GetProperty("edge").GetString());
        Assert.Single(before, row => row.TryGetProperty("type", out var type) && type.GetString() == "Finding");
        relation.ArchivedAt = DateTime.UtcNow; findingLink.ArchivedAt = DateTime.UtcNow; sourceLink.ArchivedAt = DateTime.UtcNow;
        var after = Records(Project([workspace], [root, first, second], [relation], [findingLink, sourceLink]));
        foreach (var id in new[] { "Relation:method-use", "EvidenceLink:shared-measurement", "EvidenceLink:shared-paper" })
        {
            Assert.True(Edge(before, id).GetProperty("data").GetProperty("active").GetBoolean());
            Assert.False(Edge(after, id).GetProperty("data").GetProperty("active").GetBoolean());
            Assert.Equal(Edge(before, id).GetProperty("from").GetString(), Edge(after, id).GetProperty("from").GetString());
        }
        Assert.Equal(Node(before, "measurement").GetRawText(), Node(after, "measurement").GetRawText());
        Assert.True(Edge(after, "HasFinding:first:measurement").GetProperty("data").GetProperty("active").GetBoolean());
    }

    [Theory]
    [InlineData("parent")]
    [InlineData("relation")]
    [InlineData("finding-link")]
    [InlineData("source-link")]
    [InlineData("support")]
    [InlineData("proposal")]
    [InlineData("import")]
    [InlineData("source-import")]
    [InlineData("root")]
    public void Projection_rejects_cross_workspace_references(string scenario)
    {
        var a = Workspace("a"); var b = Workspace("b"); var ra = Root(a); var rb = Root(b); var na = Topic(a, "first"); var nb = Topic(b, "second");
        nb.Sources.Add(new() { Id = "b-source", NodeId = nb.Id }); nb.Findings.Add(new() { Id = "b-finding", NodeId = nb.Id });
        var relations = new List<NodeRelation>(); var links = new List<EvidenceLink>(); var proposals = new List<Proposal>(); var imports = new List<GraphImport>();
        switch (scenario)
        {
            case "parent": na.ParentId = nb.Id; break;
            case "relation": relations.Add(new() { WorkspaceId = a.Id, FromNodeId = na.Id, ToNodeId = nb.Id, Kind = "supports" }); break;
            case "finding-link": links.Add(new() { WorkspaceId = a.Id, NodeId = na.Id, FindingId = "b-finding" }); break;
            case "source-link": links.Add(new() { WorkspaceId = a.Id, NodeId = na.Id, SourceId = "b-source" }); break;
            case "support": na.Findings.Add(new() { Id = "a-finding", NodeId = na.Id, SourceIds = ["b-source"] }); break;
            case "proposal": proposals.Add(new() { ParentNodeId = na.Id, NodeId = nb.Id }); break;
            case "import": imports.Add(new("import", ra.Id, "source.md", "hash", 1, DateTime.UtcNow, [nb.Id])); break;
            case "source-import": imports.Add(new("import", ra.Id, "source.md", "hash", 1, DateTime.UtcNow, [])); nb.Sources[0].ImportId = "import"; break;
            case "root": a.RootNodeId = rb.Id; break;
        }
        var error = Assert.ThrowsAny<Exception>(() => Project([a, b], [ra, rb, na, nb], relations, links, proposals, imports));
        Assert.Contains(scenario == "root" ? "ownership" : "workspace", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_single_workspace_does_not_hide_a_nonempty_invalid_owner()
    {
        var workspace = Workspace("a"); var root = Root(workspace); var invalid = Topic(workspace, "child"); invalid.WorkspaceId = "another-workspace";
        Assert.ThrowsAny<Exception>(() => Project([workspace], [root, invalid]));
    }
}
