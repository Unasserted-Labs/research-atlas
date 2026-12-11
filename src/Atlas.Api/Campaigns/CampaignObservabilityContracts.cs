using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Atlas.Api.Campaigns;

/// <summary>A dispatch reservation is durable even if the process exits before the provider replies.
/// Research-enabled calls are a subset of model calls, not an additional total.</summary>
public sealed class CampaignInvocation
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string CampaignId { get; set; } = "";
    public int ObjectiveVersion { get; set; }
    public string OperationId { get; set; } = "";
    public string Operation { get; set; } = "";
    public string Purpose { get; set; } = "";
    public string? TaskId { get; set; }
    public string? ReviewId { get; set; }
    public bool ResearchEnabled { get; set; }
    // The configured selection for this dispatch, never inferred from the campaign's
    // latest selection. Null preserves unknown provenance in older installations.
    public string? Provider { get; set; }
    public string? Model { get; set; }
    public string Outcome { get; set; } = "reserved";
    public string? ProviderResponseId { get; set; }
    public long? InputTokens { get; set; }
    public long? OutputTokens { get; set; }
    public int? ObservedSearchCalls { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
}

/// <summary>Acceptance records provenance; evaluation and use are separate, attributable transitions.
/// These states never assert independent verification of an external experiment.</summary>
public sealed class CampaignEvidenceReceipt
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string CampaignId { get; set; } = "";
    public string RequestId { get; set; } = "";
    public string NodeId { get; set; } = "";
    public string Title { get; set; } = "";
    public string? FindingId { get; set; }
    public string Status { get; set; } = "received";
    public DateTime ReceivedAt { get; set; } = DateTime.UtcNow;
    public DateTime? AcceptedAt { get; set; }
    public DateTime? EvaluatedAt { get; set; }
    public DateTime? AppliedAt { get; set; }
    public DateTime? RejectedAt { get; set; }
    public string? LastReviewId { get; set; }
    public string Assessment { get; set; } = "";
}

public sealed class CampaignReviewReceipt
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string CampaignId { get; set; } = "";
    public int ObjectiveVersion { get; set; }
    public string Phase { get; set; } = "";
    public string Status { get; set; } = "preparing";
    public string Summary { get; set; } = "";
    public string DecisionRationale { get; set; } = "";
    public string BasisHash { get; set; } = "";
    public string DecisionHash { get; set; } = "";
    public string[] IncludedEvidenceIds { get; set; } = [];
    public string[] EvaluatedEvidenceIds { get; set; } = [];
    public string[] AppliedEvidenceIds { get; set; } = [];
    public string[] OmittedEvidenceIds { get; set; } = [];
    public CampaignPriorEvidenceAssessment[] ReusedEvidenceAssessments { get; set; } = [];
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? CompletedAt { get; set; }
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public string[] InvestigationTaskIds { get; set; } = [];
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public string[] NewInvestigationTaskIds { get; set; } = [];
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public bool? FreshResearchPerformed { get; set; }
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public string? MilestoneId { get; set; }
}

public record CampaignPurposeUsage(string Purpose, int Calls, int Completed, int Failed, int Incomplete, int ResearchEnabledCalls);
public record CampaignAccounting(int ModelCalls, int ResearchCalls, int InvestigatorCalls, int PlanningCalls,
    int SynthesisCalls, int EvidenceLookupCalls, int ExperimentEvaluationCalls, int UnknownLegacyCalls, int ReceivedExperiments,
    int AcceptedExperiments, int EvaluatedExperiments, int AppliedExperiments,
    long? InputTokens, long? OutputTokens, int? ObservedSearchCalls, bool UsageComplete,
    IReadOnlyList<CampaignPurposeUsage> ByPurpose, IReadOnlyList<CampaignInvocation> RecentInvocations,
    int TotalEvents, int ReturnedEvents);

public record CampaignEvidenceInput(string ReceiptId, string RequestId, string FindingId, string Title,
    string Text, bool Complete, DateTime AcceptedAt, string Provenance = "Externally reported; acceptance is not independent verification.");
public record CampaignEvidenceAssessment(string ReceiptId, string Disposition, string Assessment);
public record CampaignPriorEvidenceAssessment(string ReceiptId, string FindingId, string PriorReviewId, string Title,
    DateTime EvaluatedAt, string Assessment, string ReviewSummary, bool ReviewSummaryTruncated)
{
    public string Provenance => "Derived from an earlier Atlas assessment of externally reported evidence. This is not a new reading of the original report or independent verification.";
}
public record CampaignEvidencePacket(IReadOnlyList<CampaignEvidenceInput> Evidence, IReadOnlyList<string> OmittedReceiptIds)
{
    public IReadOnlyList<CampaignPriorEvidenceAssessment> PriorAssessments { get; init; } = [];
    public int OmittedPriorAssessments { get; init; }
    public static CampaignEvidencePacket Empty { get; } = new([], []);
}

public sealed class CampaignInvocationConfiguration : IEntityTypeConfiguration<CampaignInvocation>
{
    public void Configure(EntityTypeBuilder<CampaignInvocation> entity)
    {
        entity.ToTable("CampaignInvocations"); entity.HasKey(x => x.Id);
        entity.HasIndex(x => new { x.CampaignId, x.CreatedAt });
        entity.HasIndex(x => new { x.CampaignId, x.OperationId });
        entity.HasOne<ResearchCampaign>().WithMany().HasForeignKey(x => x.CampaignId).OnDelete(DeleteBehavior.Restrict);
    }
}
public sealed class CampaignEvidenceReceiptConfiguration : IEntityTypeConfiguration<CampaignEvidenceReceipt>
{
    public void Configure(EntityTypeBuilder<CampaignEvidenceReceipt> entity)
    {
        entity.ToTable("CampaignEvidenceReceipts"); entity.HasKey(x => x.Id);
        entity.HasIndex(x => new { x.CampaignId, x.RequestId }).IsUnique();
        entity.HasIndex(x => new { x.CampaignId, x.AcceptedAt });
        entity.HasOne<ResearchCampaign>().WithMany().HasForeignKey(x => x.CampaignId).OnDelete(DeleteBehavior.Restrict);
    }
}
public sealed class CampaignReviewReceiptConfiguration : IEntityTypeConfiguration<CampaignReviewReceipt>
{
    public void Configure(EntityTypeBuilder<CampaignReviewReceipt> entity)
    {
        entity.ToTable("CampaignReviewReceipts"); entity.HasKey(x => x.Id);
        entity.HasIndex(x => new { x.CampaignId, x.CreatedAt });
        entity.HasOne<ResearchCampaign>().WithMany().HasForeignKey(x => x.CampaignId).OnDelete(DeleteBehavior.Restrict);
        CampaignData.Array(entity.Property(x => x.IncludedEvidenceIds));
        CampaignData.Array(entity.Property(x => x.EvaluatedEvidenceIds));
        CampaignData.Array(entity.Property(x => x.AppliedEvidenceIds));
        CampaignData.Array(entity.Property(x => x.OmittedEvidenceIds));
        CampaignData.Array(entity.Property(x => x.ReusedEvidenceAssessments));
    }
}
