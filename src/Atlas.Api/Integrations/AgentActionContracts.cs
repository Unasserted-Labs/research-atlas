using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Atlas.Api.Integrations;

public record AgentActionRequest(string Action, string ArgumentsJson = "{}", string? WorkspaceId = null, string? IdempotencyKey = null);
public record AgentActionDescriptor(string Name, string Description, JsonElement InputSchema, bool Mutates, bool SpendsModelCalls);
public record AgentActionView(string Id, string Action, string WorkspaceId, string Status, bool Reused,
    JsonElement? Result, int ResultCharacters, string? ResultText, int Offset, int? NextOffset, string? Error,
    DateTime CreatedAt, DateTime? CompletedAt, string GrantId, string ActorName);
public record OperatorEmptyArgs;

/// <summary>Only explicitly registered application operations can be delegated. The
/// current request services are supplied at invocation; no owner HTTP request is forged.</summary>
public sealed record AtlasActionDefinition(string Name, string Description, Type InputType, bool Mutates, bool SpendsModelCalls,
    Func<IServiceProvider, JsonElement, CancellationToken, Task<object?>> Execute);

public sealed class AgentActionReceipt
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string GrantId { get; set; } = "";
    public string GrantName { get; set; } = "";
    public string WorkspaceId { get; set; } = "";
    public string Action { get; set; } = "";
    public string? IdempotencyKey { get; set; }
    public string RequestHash { get; set; } = "";
    public string ArgumentsJson { get; set; } = "{}";
    public string Status { get; set; } = "running";
    public string? ResultJson { get; set; }
    public string? Error { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? CompletedAt { get; set; }
}

public sealed class AgentActionReceiptConfiguration : IEntityTypeConfiguration<AgentActionReceipt>
{
    public void Configure(EntityTypeBuilder<AgentActionReceipt> entity)
    {
        entity.ToTable("AgentActionReceipts"); entity.HasKey(x => x.Id);
        entity.HasIndex(x => new { x.GrantId, x.IdempotencyKey }).IsUnique().HasFilter("\"IdempotencyKey\" IS NOT NULL");
        entity.HasIndex(x => new { x.GrantId, x.CreatedAt });
        entity.HasOne<IntegrationGrant>().WithMany().HasForeignKey(x => x.GrantId).OnDelete(DeleteBehavior.Restrict);
    }
}
