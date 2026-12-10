using System.Security.Cryptography;
using System.Text;
using Atlas.Api.Data;
using Atlas.Api.Research;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Api.Integrations;

public static class GrantTokens
{
    public const string Prefix = "atlas_agent_";
    public static readonly HashSet<string> Capabilities = ["read", "requestResearch", "submitEvidence", "submitImport"];
    public static string Create() => Prefix + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    public static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    public static GrantSummary Summary(IntegrationGrant grant) => new(grant.Id, grant.WorkspaceId, grant.ScopeNodeId,
        grant.Name, grant.Capabilities, grant.CreatedAt, grant.LastUsedAt, grant.RevokedAt);
    public static string? Bearer(HttpContext context)
    {
        var values = context.Request.Headers.Authorization;
        if (values.Count != 1) return null;
        var value = values.ToString();
        return value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? value[7..].Trim() : null;
    }
    public static AtlasProblem Unauthorized() => new(401, "Agent grant required", "Supply a valid, active Research Atlas agent grant. Human sessions and workspace headers do not authorize this surface.");
}

public sealed class GrantAuthorization(AtlasDb db, WorkRuntime runtime)
{
    public async Task<IntegrationGrant> AuthenticateAsync(string? token, CancellationToken ct)
    {
        if (token is null || !token.StartsWith(GrantTokens.Prefix, StringComparison.Ordinal) || token.Length != 55) throw GrantTokens.Unauthorized();
        var hash = GrantTokens.Hash(token);
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var grant = await db.Set<IntegrationGrant>().SingleOrDefaultAsync(g => g.TokenHash == hash && g.RevokedAt == null, ct)
                ?? throw GrantTokens.Unauthorized();
            await ScopeAsync(grant, ct); grant.LastUsedAt = DateTime.UtcNow; await db.SaveChangesAsync(ct); return grant;
        }
        finally { runtime.Writes.Release(); }
    }
    public async Task<IReadOnlyList<ResearchNode>> ScopeAsync(IntegrationGrant grant, CancellationToken ct)
    {
        if (!await db.Set<IntegrationGrant>().AnyAsync(g => g.Id == grant.Id && g.TokenHash == grant.TokenHash && g.RevokedAt == null, ct)) throw GrantTokens.Unauthorized();
        if (!await db.Workspaces.AnyAsync(w => w.Id == grant.WorkspaceId && w.ArchivedAt == null, ct)) throw AtlasProblem.Conflict("Restore the granted workspace before using this connection.");
        var nodes = await db.Nodes.AsNoTracking().Where(n => n.WorkspaceId == grant.WorkspaceId && n.ArchivedAt == null).ToListAsync(ct);
        if (nodes.All(n => n.Id != grant.ScopeNodeId)) throw AtlasProblem.Conflict("The granted research scope is archived or unavailable.");
        return ContextBuilder.Descendants(nodes, grant.ScopeNodeId);
    }
    public async Task<ResearchNode> RequireNodeAsync(IntegrationGrant grant, string? id, string capability, CancellationToken ct)
    {
        RequireCapability(grant, capability);
        return (await ScopeAsync(grant, ct)).FirstOrDefault(n => n.Id == (id ?? grant.ScopeNodeId)) ?? throw AtlasProblem.NotFound("Research topic in the granted scope");
    }
    public static void RequireCapability(IntegrationGrant grant, string capability)
    {
        if (!grant.Capabilities.Contains(capability, StringComparer.Ordinal))
            throw new AtlasProblem(403, "Agent capability denied", "This connection does not grant " + capability + ". Change its grant in the human Settings interface.");
    }
}
