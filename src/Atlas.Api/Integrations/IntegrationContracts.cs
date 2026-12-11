using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Atlas.Api.Integrations;

public sealed class IntegrationGrant
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string WorkspaceId { get; set; } = "";
    public string ScopeNodeId { get; set; } = "";
    public string Name { get; set; } = "";
    public string TokenHash { get; set; } = "";
    public string[] Capabilities { get; set; } = [];
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? LastUsedAt { get; set; }
    public DateTime? RevokedAt { get; set; }
}
public sealed class AgentRequest
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string GrantId { get; set; } = "";
    public string WorkspaceId { get; set; } = "";
    public string ScopeNodeId { get; set; } = "";
    public string IdempotencyKey { get; set; } = "";
    public string PayloadHash { get; set; } = "";
    public string Kind { get; set; } = "";
    public string PayloadJson { get; set; } = "";
    public string Status { get; set; } = "pendingReview";
    public string? ProposalId { get; set; }
    public string? ImportId { get; set; }
    public string? FindingId { get; set; }
    public string? CampaignId { get; set; }
    public string? Error { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
public sealed class IntegrationGrantConfiguration : IEntityTypeConfiguration<IntegrationGrant>
{
    public void Configure(EntityTypeBuilder<IntegrationGrant> entity)
    {
        entity.ToTable("IntegrationGrants"); entity.HasKey(x => x.Id);
        entity.HasIndex(x => x.TokenHash).IsUnique(); entity.HasIndex(x => new { x.WorkspaceId, x.RevokedAt });
        entity.Property(x => x.Capabilities).HasConversion(value => JsonSerializer.Serialize(value, (JsonSerializerOptions?)null),
            value => JsonSerializer.Deserialize<string[]>(value, (JsonSerializerOptions?)null) ?? Array.Empty<string>())
            .Metadata.SetValueComparer(new ValueComparer<string[]>((a, b) => a != null && b != null && a.SequenceEqual(b),
                value => value.Aggregate(0, (hash, item) => HashCode.Combine(hash, item)), value => value.ToArray()));
    }
}
public sealed class AgentRequestConfiguration : IEntityTypeConfiguration<AgentRequest>
{
    public void Configure(EntityTypeBuilder<AgentRequest> entity)
    {
        entity.ToTable("AgentRequests"); entity.HasKey(x => x.Id);
        entity.HasIndex(x => new { x.GrantId, x.IdempotencyKey }).IsUnique(); entity.HasIndex(x => new { x.WorkspaceId, x.Status });
        entity.HasOne<IntegrationGrant>().WithMany().HasForeignKey(x => x.GrantId).OnDelete(DeleteBehavior.Restrict);
    }
}
public record CreateGrantRequest(string Name, string ScopeNodeId, IReadOnlyList<string> Capabilities, string? WorkspaceId = null);
public record UpdateGrantRequest(IReadOnlyList<string> Capabilities, string? WorkspaceId = null, string? ScopeNodeId = null);
public record GrantSummary(string Id, string WorkspaceId, string ScopeNodeId, string Name, string[] Capabilities,
    DateTime CreatedAt, DateTime? LastUsedAt, DateTime? RevokedAt)
{
    public string AuthorityScope => Capabilities.Contains(GrantTokens.ControlCapability, StringComparer.Ordinal) ? "installation" : "scoped";
    public string WorkspaceName { get; init; } = "";
    public string ScopeNodeTitle { get; init; } = "";
    public bool WorkspaceArchived { get; init; }
    public bool ScopeArchived { get; init; }
}
public record AgentInvestigationRequest(string IdempotencyKey, string? NodeId, string Title, string Question, string Rationale);
public record AgentEvidenceRequest(string IdempotencyKey, string? NodeId, string Title, string Text, string Kind = "finding", string? Url = null);
public record AgentImportRequest(string IdempotencyKey, string? NodeId, string FileName, string Markdown, string? Instructions = null);
public record ReviewAgentRequest(bool Approve);
public record AgentRequestDetail(string Id, string GrantId, string ScopeNodeId, string Kind, string Status,
    DateTime CreatedAt, DateTime UpdatedAt, string? ProposalId, string? ImportId, string? FindingId,
    string? Error, string Title, string Preview, string? ResultNodeId = null, object? Result = null, string? CampaignId = null,
    Campaigns.CampaignEvidenceReceipt? EvidenceReceipt = null);
