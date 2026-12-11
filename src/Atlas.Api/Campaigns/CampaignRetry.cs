using Atlas.Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Atlas.Api.Campaigns;

/// <summary>A retry is another paid attempt at one already authorized logical task.
/// Its immutable previous-attempt fields preserve the failure while the task holds its latest result.
/// An unfinished selection also durably limits the scheduler to this task and one review.</summary>
public sealed class CampaignRetrySelection
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string CampaignId { get; set; } = "";
    public string ScopeId { get; set; } = "";
    public string TaskId { get; set; } = "";
    public int ObjectiveVersion { get; set; }
    public string Status { get; set; } = "queued";
    public string PreviousStatus { get; set; } = "";
    public string PreviousSummary { get; set; } = "";
    public string? PreviousError { get; set; }
    public DateTime? PreviousStartedAt { get; set; }
    public DateTime? PreviousCompletedAt { get; set; }
    public long? PreviousInputTokens { get; set; }
    public long? PreviousOutputTokens { get; set; }
    public int? PreviousObservedSearchCalls { get; set; }
    public bool PreviousContextTruncated { get; set; }
    public string[] PreviousFindingIds { get; set; } = [];
    public string[] PreviousSourceIds { get; set; } = [];
    public string[] PreviousReusedFindingIds { get; set; } = [];
    public string[] PreviousReusedSourceIds { get; set; } = [];
    public string? InvestigationOperationId { get; set; }
    public string? ReviewId { get; set; }
    public string FollowUpProposal { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? CompletedAt { get; set; }
}

public sealed class CampaignRetrySelectionConfiguration : IEntityTypeConfiguration<CampaignRetrySelection>
{
    public void Configure(EntityTypeBuilder<CampaignRetrySelection> entity)
    {
        entity.ToTable("CampaignRetries"); entity.HasKey(x => x.Id);
        entity.HasIndex(x => new { x.CampaignId, x.CreatedAt });
        entity.HasIndex(x => x.CampaignId).IsUnique().HasFilter("\"CompletedAt\" IS NULL");
        entity.HasOne<ResearchCampaign>().WithMany().HasForeignKey(x => x.CampaignId).OnDelete(DeleteBehavior.Restrict);
        entity.HasOne<CampaignScope>().WithMany().HasForeignKey(x => x.ScopeId).OnDelete(DeleteBehavior.Restrict);
        entity.HasOne<CampaignTask>().WithMany().HasForeignKey(x => x.TaskId).OnDelete(DeleteBehavior.Restrict);
        CampaignData.Array(entity.Property(x => x.PreviousFindingIds)); CampaignData.Array(entity.Property(x => x.PreviousSourceIds));
        CampaignData.Array(entity.Property(x => x.PreviousReusedFindingIds)); CampaignData.Array(entity.Property(x => x.PreviousReusedSourceIds));
    }
}

internal static class CampaignRetryLedger
{
    internal static Task<CampaignRetrySelection?> ActiveAsync(AtlasDb db, string campaignId, CancellationToken ct) =>
        db.Set<CampaignRetrySelection>().SingleOrDefaultAsync(r => r.CampaignId == campaignId && r.CompletedAt == null, ct);

    internal static async Task StopAsync(AtlasDb db, string campaignId, string status, CancellationToken ct)
    {
        if (await ActiveAsync(db, campaignId, ct) is not { } retry) return;
        retry.Status = status; retry.CompletedAt = DateTime.UtcNow;
    }
}
