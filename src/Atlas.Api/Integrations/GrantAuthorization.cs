using System.Security.Cryptography;
using System.Text;
using Atlas.Api.Data;
using Atlas.Api.Research;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Api.Integrations;

public static class GrantTokens
{
    public const string Prefix = "atlas_agent_";
    public const string ControlCapability = "controlAtlas";
    public static readonly HashSet<string> Capabilities = ["read", "readSpecialists", "requestResearch", "submitEvidence", "submitImport", ControlCapability];
    public static bool HasFullControl(IntegrationGrant grant) => grant.Capabilities.Contains(ControlCapability, StringComparer.Ordinal);
    public static string[] NormalizeCapabilities(IReadOnlyList<string>? capabilities)
    {
        if (capabilities is null || capabilities.Count == 0 || capabilities.Count > Capabilities.Count
            || capabilities.Any(c => !Capabilities.Contains(c)) || capabilities.Distinct(StringComparer.Ordinal).Count() != capabilities.Count)
            throw AtlasProblem.Invalid("Choose at least one recognized capability without duplicates.");
        IEnumerable<string> normalized = capabilities.Contains(ControlCapability, StringComparer.Ordinal) ? Capabilities : capabilities;
        return normalized.Order(StringComparer.Ordinal).ToArray();
    }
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
            // Full control is installation-wide. Its original scope is a default
            // location, and archiving it must not prevent restoring it through a tool.
            if (!GrantTokens.HasFullControl(grant)) await ScopeAsync(grant, ct);
            grant.LastUsedAt = DateTime.UtcNow; await db.SaveChangesAsync(ct); return grant;
        }
        finally { runtime.Writes.Release(); }
    }
    public async Task<IReadOnlyList<ResearchNode>> ScopeAsync(IntegrationGrant grant, CancellationToken ct)
    {
        var current = await CurrentAsync(grant, ct);
        if (grant.Capabilities.Except(current.Capabilities, StringComparer.Ordinal).Any())
            throw new AtlasProblem(403, "Agent permissions changed", "This connection's permissions were reduced while the request was pending. Start a new request with its current permissions.");
        if (grant.WorkspaceId != current.WorkspaceId || grant.ScopeNodeId != current.ScopeNodeId)
            throw new AtlasProblem(409, "Agent default location changed", "This connection's default workspace or topic changed while the request was pending. Start a new request using its current location.");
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
    public async Task<IntegrationGrant> RequireCurrentCapabilityAsync(IntegrationGrant grant, string capability, CancellationToken ct)
    {
        // Use a fresh row even when this request already tracks a grant. Operator
        // reservations call this under the shared write gate before delegating work.
        var current = await CurrentAsync(grant, ct);
        RequireCapability(current, capability);
        return current;
    }
    internal async Task<(Workspace Workspace, IReadOnlyList<ResearchNode> Nodes)> OperatorScopeAsync(
        IntegrationGrant grant, string workspaceId, CancellationToken ct)
    {
        // The submission caller holds Writes. Full control selects a workspace
        // explicitly without changing the stored grant's default anchor.
        await RequireCurrentCapabilityAsync(grant, GrantTokens.ControlCapability, ct);
        var workspace = await db.Workspaces.AsNoTracking().SingleOrDefaultAsync(w => w.Id == workspaceId && w.ArchivedAt == null, ct)
            ?? throw AtlasProblem.NotFound("Active research workspace");
        var nodes = await db.Nodes.AsNoTracking().Where(n => n.WorkspaceId == workspaceId && n.ArchivedAt == null).ToListAsync(ct);
        if (nodes.All(n => n.Id != workspace.RootNodeId)) throw AtlasProblem.Conflict("The selected workspace root is unavailable.");
        return (workspace, ContextBuilder.Descendants(nodes, workspace.RootNodeId));
    }
    internal async Task RequireActiveControlAsync(string id, CancellationToken ct)
    {
        var current = await db.Set<IntegrationGrant>().AsNoTracking()
            .SingleOrDefaultAsync(g => g.Id == id && g.RevokedAt == null, ct) ?? throw GrantTokens.Unauthorized();
        RequireCapability(current, GrantTokens.ControlCapability);
    }

    private async Task<IntegrationGrant> CurrentAsync(IntegrationGrant grant, CancellationToken ct) =>
        await db.Set<IntegrationGrant>().AsNoTracking().SingleOrDefaultAsync(g => g.Id == grant.Id && g.TokenHash == grant.TokenHash && g.RevokedAt == null, ct)
            ?? throw GrantTokens.Unauthorized();
    public static void RequireCapability(IntegrationGrant grant, string capability)
    {
        if (!grant.Capabilities.Contains(capability, StringComparer.Ordinal)
            && !(GrantTokens.HasFullControl(grant) && GrantTokens.Capabilities.Contains(capability)))
            throw new AtlasProblem(403, "Agent capability denied", "This connection does not grant " + capability + ". Change its grant in the human Settings interface.");
    }
}
