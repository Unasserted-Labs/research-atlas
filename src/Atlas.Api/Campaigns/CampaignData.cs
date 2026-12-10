using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Atlas.Api.Campaigns;

internal static class CampaignData
{
    public static void Array(PropertyBuilder<string[]> property) => property.HasConversion(
        value => JsonSerializer.Serialize(value, (JsonSerializerOptions?)null),
        value => JsonSerializer.Deserialize<string[]>(value, (JsonSerializerOptions?)null) ?? System.Array.Empty<string>())
        .Metadata.SetValueComparer(new ValueComparer<string[]>((a, b) => a != null && b != null && a.SequenceEqual(b),
            value => value.Aggregate(0, (hash, item) => HashCode.Combine(hash, item)), value => value.ToArray()));
}
public sealed class ResearchCampaignConfiguration : IEntityTypeConfiguration<ResearchCampaign>
{
    public void Configure(EntityTypeBuilder<ResearchCampaign> entity)
    {
        entity.ToTable("ResearchCampaigns"); entity.HasKey(x => x.Id);
        entity.HasIndex(x => new { x.WorkspaceId, x.ConversationId });
        entity.HasIndex(x => new { x.Status, x.UpdatedAt });
        entity.HasIndex(x => new { x.WorkspaceId, x.RequestId }).IsUnique().HasFilter("\"RequestId\" IS NOT NULL");
        CampaignData.Array(entity.Property(x => x.CitedSourceIds)); CampaignData.Array(entity.Property(x => x.OpenQuestions));
    }
}
public sealed class CampaignScopeConfiguration : IEntityTypeConfiguration<CampaignScope>
{
    public void Configure(EntityTypeBuilder<CampaignScope> entity)
    {
        entity.ToTable("CampaignScopes"); entity.HasKey(x => x.Id);
        entity.HasIndex(x => new { x.CampaignId, x.Status });
        entity.HasOne<ResearchCampaign>().WithMany().HasForeignKey(x => x.CampaignId).OnDelete(DeleteBehavior.Restrict);
        CampaignData.Array(entity.Property(x => x.TaskQuestions));
    }
}
public sealed class CampaignTaskConfiguration : IEntityTypeConfiguration<CampaignTask>
{
    public void Configure(EntityTypeBuilder<CampaignTask> entity)
    {
        entity.ToTable("CampaignTasks"); entity.HasKey(x => x.Id);
        entity.HasIndex(x => new { x.Status, x.CreatedAt });
        entity.HasIndex(x => new { x.CampaignId, x.ObjectiveVersion, x.ScopeId, x.QuestionKey }).IsUnique();
        entity.HasOne<ResearchCampaign>().WithMany().HasForeignKey(x => x.CampaignId).OnDelete(DeleteBehavior.Restrict);
        entity.HasOne<CampaignScope>().WithMany().HasForeignKey(x => x.ScopeId).OnDelete(DeleteBehavior.Restrict);
        CampaignData.Array(entity.Property(x => x.FindingIds)); CampaignData.Array(entity.Property(x => x.SourceIds));
        CampaignData.Array(entity.Property(x => x.ReusedFindingIds)); CampaignData.Array(entity.Property(x => x.ReusedSourceIds));
    }
}
public sealed class CampaignEventConfiguration : IEntityTypeConfiguration<CampaignEvent>
{
    public void Configure(EntityTypeBuilder<CampaignEvent> entity)
    {
        entity.ToTable("CampaignEvents"); entity.HasKey(x => x.Id);
        entity.HasIndex(x => new { x.CampaignId, x.CreatedAt });
        entity.HasOne<ResearchCampaign>().WithMany().HasForeignKey(x => x.CampaignId).OnDelete(DeleteBehavior.Restrict);
    }
}
public sealed class CampaignConversationLinkConfiguration : IEntityTypeConfiguration<CampaignConversationLink>
{
    public void Configure(EntityTypeBuilder<CampaignConversationLink> entity)
    {
        entity.ToTable("CampaignConversationLinks"); entity.HasKey(x => x.Id);
        entity.HasIndex(x => new { x.CampaignId, x.ConversationId }).IsUnique();
        entity.HasOne<ResearchCampaign>().WithMany().HasForeignKey(x => x.CampaignId).OnDelete(DeleteBehavior.Restrict);
    }
}
