using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Atlas.Api.Data;
using Atlas.Api.Integrations;
using Atlas.Api.Research;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Atlas.Api.Tests;

public sealed class AgentGrantControlTests
{
    private static async Task<T> Good<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }

    [Fact]
    public async Task Owner_can_upgrade_and_downgrade_an_existing_connection_without_rotating_its_token_or_scope()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient();
        var (_, root) = await host.SetupAsync(owner);
        var selected = await AtlasFactory.CreateAsync(owner, root, "Citation indexing");
        var grant = await host.GrantAsync(owner, selected, "read");
        using var agent = IntegrationTestHost.Agent(grant.Url, grant.Token);
        var elevated = await Good<GrantSummary>(await owner.PatchAsJsonAsync($"/api/integrations/grants/{grant.Id}", new UpdateGrantRequest(["controlAtlas"])));
        Assert.Equal(grant.Id, elevated.Id); Assert.Equal(selected, elevated.ScopeNodeId);
        Assert.Equal(GrantTokens.Capabilities.Order(StringComparer.Ordinal), elevated.Capabilities);
        var info = await agent.GetFromJsonAsync<JsonElement>("/agent/v1/info");
        Assert.Contains("controlAtlas", info.GetProperty("capabilities").EnumerateArray().Select(value => value.GetString()));
        using (var scope = host.Services.CreateScope())
        {
            var saved = await scope.ServiceProvider.GetRequiredService<AtlasDb>().Set<IntegrationGrant>().SingleAsync();
            Assert.Equal(GrantTokens.Hash(grant.Token), saved.TokenHash); Assert.Null(saved.RevokedAt);
        }
        var downgraded = await Good<GrantSummary>(await owner.PatchAsJsonAsync($"/api/integrations/grants/{grant.Id}", new UpdateGrantRequest(["read"])));
        Assert.Equal(["read"], downgraded.Capabilities); Assert.Equal(selected, downgraded.ScopeNodeId);
        info = await agent.GetFromJsonAsync<JsonElement>("/agent/v1/info");
        Assert.Equal(["read"], info.GetProperty("capabilities").EnumerateArray().Select(value => value.GetString()!).ToArray());
        var json = await owner.GetStringAsync("/api/integrations/grants");
        Assert.DoesNotContain(grant.Token, json); Assert.DoesNotContain("tokenHash", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Full_control_authenticates_after_its_default_workspace_is_archived_but_scoped_access_does_not()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient();
        var (workspace, root) = await host.SetupAsync(owner);
        var full = await host.GrantAsync(owner, root, "controlAtlas");
        var scoped = await host.GrantAsync(owner, root, "read");
        using var fullClient = IntegrationTestHost.Agent(full.Url, full.Token);
        using var scopedClient = IntegrationTestHost.Agent(scoped.Url, scoped.Token);
        (await owner.PostAsJsonAsync($"/api/workspaces/{workspace}/archive", new { })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.OK, (await fullClient.GetAsync("/agent/v1/info")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await scopedClient.GetAsync("/agent/v1/info")).StatusCode);
        // Permission management remains available from the archived owner's workspace.
        await Good<GrantSummary>(await owner.PatchAsJsonAsync($"/api/integrations/grants/{full.Id}", new UpdateGrantRequest(["read"])));
        Assert.Equal(HttpStatusCode.Conflict, (await fullClient.GetAsync("/agent/v1/info")).StatusCode);
        (await owner.PostAsJsonAsync($"/api/workspaces/{workspace}/restore", new { })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.OK, (await fullClient.GetAsync("/agent/v1/info")).StatusCode);
    }

    [Fact]
    public async Task Grant_changes_reject_invalid_permissions_revoked_connections_and_agent_credentials()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient();
        var (_, root) = await host.SetupAsync(owner); var grant = await host.GrantAsync(owner, root, "read");
        foreach (var values in new[] { Array.Empty<string>(), new[] { "controlAtlas", "controlAtlas" }, new[] { "unknown" } })
            Assert.Equal(HttpStatusCode.BadRequest, (await owner.PatchAsJsonAsync($"/api/integrations/grants/{grant.Id}", new UpdateGrantRequest(values))).StatusCode);
        using var credentialedOwner = host.CreateClient();
        credentialedOwner.DefaultRequestHeaders.Authorization = new("Bearer", grant.Token);
        Assert.Equal(HttpStatusCode.Forbidden, (await credentialedOwner.PatchAsJsonAsync($"/api/integrations/grants/{grant.Id}", new UpdateGrantRequest(["controlAtlas"]))).StatusCode);
        (await owner.PostAsJsonAsync($"/api/integrations/grants/{grant.Id}/revoke", new { })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await owner.PatchAsJsonAsync($"/api/integrations/grants/{grant.Id}", new UpdateGrantRequest(["controlAtlas"]))).StatusCode);
        using var agent = IntegrationTestHost.Agent(grant.Url, grant.Token);
        Assert.Equal(HttpStatusCode.Unauthorized, (await agent.GetAsync("/agent/v1/info")).StatusCode);
    }

    [Fact]
    public async Task Delegated_reservations_recheck_current_permissions_instead_of_a_previously_loaded_grant()
    {
        using var host = new IntegrationTestHost(); using var owner = host.CreateClient();
        var (_, root) = await host.SetupAsync(owner); var created = await host.GrantAsync(owner, root, "controlAtlas");
        using var requestScope = host.Services.CreateScope();
        var authorization = requestScope.ServiceProvider.GetRequiredService<GrantAuthorization>();
        var previouslyAuthorized = await authorization.AuthenticateAsync(created.Token, CancellationToken.None);
        await Good<GrantSummary>(await owner.PatchAsJsonAsync($"/api/integrations/grants/{created.Id}", new UpdateGrantRequest(["read"])));
        var denied = await Assert.ThrowsAsync<AtlasProblem>(() => authorization.RequireCurrentCapabilityAsync(previouslyAuthorized, "controlAtlas", CancellationToken.None));
        Assert.Equal(403, denied.Status);
        var narrowed = await Assert.ThrowsAsync<AtlasProblem>(() => authorization.ScopeAsync(previouslyAuthorized, CancellationToken.None));
        Assert.Equal(403, narrowed.Status);
        (await owner.PostAsJsonAsync($"/api/integrations/grants/{created.Id}/revoke", new { })).EnsureSuccessStatusCode();
        var revoked = await Assert.ThrowsAsync<AtlasProblem>(() => authorization.RequireCurrentCapabilityAsync(previouslyAuthorized, "read", CancellationToken.None));
        Assert.Equal(401, revoked.Status);
    }
}
