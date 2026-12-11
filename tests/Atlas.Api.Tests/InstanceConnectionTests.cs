using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Atlas.Api.Data;
using Atlas.Api.Integrations;
using Atlas.Api.Research;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Atlas.Api.Tests;

public sealed class InstanceConnectionTests
{
    [Fact]
    public async Task Owner_manages_all_connections_without_their_original_workspace_or_a_selected_workspace()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient();
        var (firstWorkspace, firstRoot) = await host.SetupAsync(owner);
        var full = await host.GrantAsync(owner, firstRoot, "controlAtlas");
        var scoped = await host.GrantAsync(owner, firstRoot, "read");
        var other = await Good<Workspace>(await owner.PostAsJsonAsync("/api/workspaces", new { name = "Second project" }));
        Select(owner, other.Id);
        var otherGrant = await host.GrantAsync(owner, other.RootNodeId, "read");

        var all = await owner.GetFromJsonAsync<GrantSummary[]>("/api/integrations/grants");
        Assert.Equal(3, all!.Length);
        var listed = Assert.Single(all, g => g.Id == full.Id);
        Assert.Equal(firstWorkspace, listed.WorkspaceId);
        Assert.Equal("Agent test workspace", listed.WorkspaceName);
        Assert.Equal("Agent test workspace", listed.ScopeNodeTitle);
        Assert.Equal("installation", listed.AuthorityScope);
        Assert.False(listed.WorkspaceArchived); Assert.False(listed.ScopeArchived);
        Assert.Equal("scoped", Assert.Single(all, g => g.Id == scoped.Id).AuthorityScope);
        Assert.Equal("Second project", Assert.Single(all, g => g.Id == otherGrant.Id).WorkspaceName);

        owner.DefaultRequestHeaders.Remove("X-Atlas-Workspace");
        Assert.Equal(3, (await owner.GetFromJsonAsync<GrantSummary[]>("/api/integrations/grants"))!.Length);
        await Good<GrantSummary>(await owner.PatchAsJsonAsync($"/api/integrations/grants/{scoped.Id}", new UpdateGrantRequest(["read", "submitEvidence"])));
        using var reader = IntegrationTestHost.Agent(scoped.Url, scoped.Token);
        Assert.Equal(HttpStatusCode.OK, (await reader.GetAsync("/agent/v1/info")).StatusCode);
        using (var scope = host.Services.CreateScope())
        {
            var stored = await scope.ServiceProvider.GetRequiredService<AtlasDb>().Set<IntegrationGrant>().SingleAsync(g => g.Id == scoped.Id);
            Assert.Equal(GrantTokens.Hash(scoped.Token), stored.TokenHash);
            Assert.Equal(firstWorkspace, stored.WorkspaceId); Assert.Equal(firstRoot, stored.ScopeNodeId);
        }
        await Good<GrantSummary>(await owner.PostAsJsonAsync($"/api/integrations/grants/{scoped.Id}/revoke", new { }));
        Assert.Equal(HttpStatusCode.Unauthorized, (await reader.GetAsync("/agent/v1/info")).StatusCode);

        using var credentialedOwner = host.CreateClient();
        credentialedOwner.DefaultRequestHeaders.Authorization = new("Bearer", full.Token);
        Assert.Equal(HttpStatusCode.Forbidden, (await credentialedOwner.GetAsync("/api/integrations/grants")).StatusCode);
        using var delegateClient = IntegrationTestHost.Agent(full.Url, full.Token);
        Assert.Equal(HttpStatusCode.NotFound, (await delegateClient.GetAsync("/api/integrations/grants")).StatusCode);
    }

    [Fact]
    public async Task Explicit_creation_selects_its_workspace_and_rejects_a_topic_from_another_workspace()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient();
        var (firstWorkspace, firstRoot) = await host.SetupAsync(owner);
        var other = await Good<Workspace>(await owner.PostAsJsonAsync("/api/workspaces", new { name = "Explicit destination" }));
        var result = await Good<JsonElement>(await owner.PostAsJsonAsync("/api/integrations/grants",
            new CreateGrantRequest("Explicit connection", other.RootNodeId, ["controlAtlas"], other.Id)));
        var grant = result.GetProperty("grant").Deserialize<GrantSummary>(AgentApplication.Json)!;
        Assert.Equal(other.Id, grant.WorkspaceId); Assert.Equal(other.RootNodeId, grant.ScopeNodeId);
        Assert.Equal("Explicit destination", grant.WorkspaceName);
        Assert.Equal(firstWorkspace, owner.DefaultRequestHeaders.GetValues("X-Atlas-Workspace").Single());
        Assert.Equal(HttpStatusCode.NotFound, (await owner.PostAsJsonAsync("/api/integrations/grants",
            new CreateGrantRequest("Mismatched connection", firstRoot, ["controlAtlas"], other.Id))).StatusCode);
        await Good<Workspace>(await owner.PostAsJsonAsync($"/api/workspaces/{other.Id}/archive", new { }));
        Assert.Equal(HttpStatusCode.Conflict, (await owner.PostAsJsonAsync("/api/integrations/grants",
            new CreateGrantRequest("Archived destination", other.RootNodeId, ["controlAtlas"], other.Id))).StatusCode);
        using var scope = host.Services.CreateScope();
        Assert.Single(await scope.ServiceProvider.GetRequiredService<AtlasDb>().Set<IntegrationGrant>().ToListAsync());
    }

    [Fact]
    public async Task Full_control_default_can_move_from_an_archived_workspace_without_replacing_the_token()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient();
        var (firstWorkspace, firstRoot) = await host.SetupAsync(owner);
        var full = await host.GrantAsync(owner, firstRoot, "controlAtlas");
        var scoped = await host.GrantAsync(owner, firstRoot, "read");
        var other = await Good<Workspace>(await owner.PostAsJsonAsync("/api/workspaces", new { name = "New default" }));
        Select(owner, other.Id);
        var target = await AtlasFactory.CreateAsync(owner, other.RootNodeId, "NEW_DEFAULT_VISIBLE");
        await Good<Workspace>(await owner.PostAsJsonAsync($"/api/workspaces/{firstWorkspace}/archive", new { }));
        var all = await owner.GetFromJsonAsync<GrantSummary[]>("/api/integrations/grants");
        Assert.True(Assert.Single(all!, g => g.Id == full.Id).WorkspaceArchived);

        var changed = await Good<GrantSummary>(await owner.PatchAsJsonAsync($"/api/integrations/grants/{full.Id}",
            new UpdateGrantRequest(["controlAtlas"], other.Id, target)));
        Assert.Equal(other.Id, changed.WorkspaceId); Assert.Equal(target, changed.ScopeNodeId);
        Assert.Equal("New default", changed.WorkspaceName); Assert.False(changed.WorkspaceArchived);
        using var agent = IntegrationTestHost.Agent(full.Url, full.Token);
        var content = await agent.GetStringAsync("/agent/v1/research");
        Assert.Contains("NEW_DEFAULT_VISIBLE", content); Assert.DoesNotContain("Agent test workspace", content);
        using var scopedAgent = IntegrationTestHost.Agent(scoped.Url, scoped.Token);
        Assert.Equal(HttpStatusCode.Conflict, (await scopedAgent.GetAsync("/agent/v1/info")).StatusCode);
        await Good<GrantSummary>(await owner.PostAsJsonAsync($"/api/integrations/grants/{scoped.Id}/revoke", new { }));
        Assert.Equal(HttpStatusCode.Unauthorized, (await scopedAgent.GetAsync("/agent/v1/info")).StatusCode);
        using var scope = host.Services.CreateScope();
        var stored = await scope.ServiceProvider.GetRequiredService<AtlasDb>().Set<IntegrationGrant>().SingleAsync(g => g.Id == full.Id);
        Assert.Equal(GrantTokens.Hash(full.Token), stored.TokenHash);
    }

    [Fact]
    public async Task Scoped_connections_and_capability_transitions_cannot_reanchor_their_restricted_scope()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient();
        var (workspace, root) = await host.SetupAsync(owner);
        var permitted = await AtlasFactory.CreateAsync(owner, root, "Allowed branch");
        var outside = await AtlasFactory.CreateAsync(owner, root, "Private branch");
        var scoped = await host.GrantAsync(owner, permitted, "read");
        var full = await host.GrantAsync(owner, permitted, "controlAtlas");
        var other = await Good<Workspace>(await owner.PostAsJsonAsync("/api/workspaces", new { name = "Another workspace" }));
        Select(owner, other.Id);
        foreach (var capabilities in new[] { new[] { "read" }, new[] { "controlAtlas" } })
            Assert.Equal(HttpStatusCode.Conflict, (await owner.PatchAsJsonAsync($"/api/integrations/grants/{scoped.Id}",
                new UpdateGrantRequest(capabilities, other.Id, other.RootNodeId))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await owner.PatchAsJsonAsync($"/api/integrations/grants/{full.Id}",
            new UpdateGrantRequest(["read"], other.Id, other.RootNodeId))).StatusCode);
        var downgraded = await Good<GrantSummary>(await owner.PatchAsJsonAsync($"/api/integrations/grants/{full.Id}", new UpdateGrantRequest(["read"])));
        Assert.Equal(workspace, downgraded.WorkspaceId); Assert.Equal(permitted, downgraded.ScopeNodeId);
        using var agent = IntegrationTestHost.Agent(full.Url, full.Token);
        Assert.Equal(HttpStatusCode.OK, (await agent.GetAsync("/agent/v1/research")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await agent.GetAsync("/agent/v1/research?nodeId=" + outside)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await agent.GetAsync("/agent/v1/research?nodeId=" + other.RootNodeId)).StatusCode);
    }

    [Fact]
    public async Task Pending_scoped_tool_request_rejects_a_changed_full_control_default()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient();
        var (_, root) = await host.SetupAsync(owner);
        var full = await host.GrantAsync(owner, root, "controlAtlas");
        var other = await Good<Workspace>(await owner.PostAsJsonAsync("/api/workspaces", new { name = "Changed default" }));
        using var requestScope = host.Services.CreateScope();
        var authorization = requestScope.ServiceProvider.GetRequiredService<GrantAuthorization>();
        var original = await authorization.AuthenticateAsync(full.Token, CancellationToken.None);
        await Good<GrantSummary>(await owner.PatchAsJsonAsync($"/api/integrations/grants/{full.Id}",
            new UpdateGrantRequest(["controlAtlas"], other.Id, other.RootNodeId)));
        var conflict = await Assert.ThrowsAsync<AtlasProblem>(() => authorization.ScopeAsync(original, CancellationToken.None));
        Assert.Equal(409, conflict.Status);
        Assert.Contains("default workspace or topic changed", conflict.Message);
        using var agent = IntegrationTestHost.Agent(full.Url, full.Token);
        Assert.Contains("Changed default", await agent.GetStringAsync("/agent/v1/research"));
    }

    private static void Select(HttpClient client, string workspaceId)
    {
        client.DefaultRequestHeaders.Remove("X-Atlas-Workspace");
        client.DefaultRequestHeaders.Add("X-Atlas-Workspace", workspaceId);
    }

    private static async Task<T> Good<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }
}
