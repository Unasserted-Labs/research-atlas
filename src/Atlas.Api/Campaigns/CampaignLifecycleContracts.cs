using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Atlas.Api.Campaigns;

public sealed class CampaignMilestone
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string CampaignId { get; set; } = "";
    public int ObjectiveVersion { get; set; }
    public string Title { get; set; } = "";
    public string Question { get; set; } = "";
    public string SuccessCriteria { get; set; } = "";
    public string Status { get; set; } = "active";
    public string OutcomeSummary { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

public sealed class CampaignHypothesis
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string CampaignId { get; set; } = "";
    public string? MilestoneId { get; set; }
    public string Title { get; set; } = "";
    public string Statement { get; set; } = "";
    public string Status { get; set; } = "proposed";
    public string[] EvidenceReceiptIds { get; set; } = [];
    public string Limitations { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

public sealed class CampaignExperimentSpecification
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string CampaignId { get; set; } = "";
    public string? MilestoneId { get; set; }
    public string? HypothesisId { get; set; }
    public string NodeId { get; set; } = "";
    public string Title { get; set; } = "";
    public string Question { get; set; } = "";
    public string Setup { get; set; } = "";
    public string Procedure { get; set; } = "";
    public string Measurements { get; set; } = "";
    public string SuccessCriteria { get; set; } = "";
    public string FailureCriteria { get; set; } = "";
    public string Limitations { get; set; } = "";
    public string[] RequiredArtifacts { get; set; } = [];
    public string? PriorExperimentId { get; set; }
    public string? RepeatReason { get; set; }
    public string SpecificationKey { get; set; } = "";
    public string Status { get; set; } = "awaitingResult";
    public string ReviewId { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public sealed class CampaignExperimentResult
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string CampaignId { get; set; } = "";
    public string ExperimentId { get; set; } = "";
    public string ReceiptId { get; set; } = "";
    public string ClaimedOutcome { get; set; } = "";
    public string ObservedOutcome { get; set; } = "";
    public string? CodeRevision { get; set; }
    public string Limitations { get; set; } = "";
    public string[] ArtifactUrls { get; set; } = [];
    public DateTime ReceivedAt { get; set; } = DateTime.UtcNow;
}

public sealed class CampaignResearchDecision
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string CampaignId { get; set; } = "";
    public string? MilestoneId { get; set; }
    public string ReviewId { get; set; } = "";
    public string Action { get; set; } = "";
    public string Rationale { get; set; } = "";
    public string Question { get; set; } = "";
    public string[] EvidenceReceiptIds { get; set; } = [];
    public string[] InvestigationTaskIds { get; set; } = [];
    public string[] ExperimentIds { get; set; } = [];
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public sealed class CampaignReviewLineage
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string CampaignId { get; set; } = "";
    public string ReviewId { get; set; } = "";
    public string? MilestoneId { get; set; }
    public string[] InvestigationTaskIds { get; set; } = [];
    public string[] NewInvestigationTaskIds { get; set; } = [];
    public bool? FreshResearchPerformed { get; set; }
}

public record SetCampaignMilestoneRequest(int ExpectedVersion, string Title, string Question, string SuccessCriteria);
public record ProposedCampaignHypothesis(string? Id, string Title, string Statement, string Status,
    IReadOnlyList<string> EvidenceReceiptIds, string Limitations);
public record ProposedCampaignExperiment(string NodeId, string? HypothesisId, string Title, string Question,
    string Setup, string Procedure, string Measurements, string SuccessCriteria, string FailureCriteria,
    string Limitations, IReadOnlyList<string> RequiredArtifacts, string? PriorExperimentId, string? RepeatReason);
public record ProposedCampaignDecision(string Action, string Rationale, string Question,
    IReadOnlyList<string> EvidenceReceiptIds);
public record CampaignMilestoneAssessment(string MilestoneId, string Status, string OutcomeSummary);
public record CampaignLifecycle(IReadOnlyList<CampaignMilestone> Milestones, IReadOnlyList<CampaignHypothesis> Hypotheses,
    IReadOnlyList<CampaignExperimentSpecification> Experiments, IReadOnlyList<CampaignExperimentResult> Results,
    IReadOnlyList<CampaignResearchDecision> Decisions, string? CurrentMilestoneId, CampaignResearchDecision? NextAction)
{
    public static CampaignLifecycle Empty { get; } = new([], [], [], [], [], null, null);
}

public sealed class CampaignMilestoneConfiguration : IEntityTypeConfiguration<CampaignMilestone>
{
    public void Configure(EntityTypeBuilder<CampaignMilestone> entity)
    {
        entity.ToTable("CampaignMilestones"); entity.HasKey(x => x.Id);
        entity.HasIndex(x => new { x.CampaignId, x.Status });
        entity.HasOne<ResearchCampaign>().WithMany().HasForeignKey(x => x.CampaignId).OnDelete(DeleteBehavior.Restrict);
    }
}
public sealed class CampaignHypothesisConfiguration : IEntityTypeConfiguration<CampaignHypothesis>
{
    public void Configure(EntityTypeBuilder<CampaignHypothesis> entity)
    {
        entity.ToTable("CampaignHypotheses"); entity.HasKey(x => x.Id);
        entity.HasIndex(x => new { x.CampaignId, x.MilestoneId });
        entity.HasOne<ResearchCampaign>().WithMany().HasForeignKey(x => x.CampaignId).OnDelete(DeleteBehavior.Restrict);
        CampaignData.Array(entity.Property(x => x.EvidenceReceiptIds));
    }
}
public sealed class CampaignExperimentSpecificationConfiguration : IEntityTypeConfiguration<CampaignExperimentSpecification>
{
    public void Configure(EntityTypeBuilder<CampaignExperimentSpecification> entity)
    {
        entity.ToTable("CampaignExperiments"); entity.HasKey(x => x.Id);
        entity.HasIndex(x => new { x.CampaignId, x.SpecificationKey });
        entity.HasOne<ResearchCampaign>().WithMany().HasForeignKey(x => x.CampaignId).OnDelete(DeleteBehavior.Restrict);
        CampaignData.Array(entity.Property(x => x.RequiredArtifacts));
    }
}
public sealed class CampaignExperimentResultConfiguration : IEntityTypeConfiguration<CampaignExperimentResult>
{
    public void Configure(EntityTypeBuilder<CampaignExperimentResult> entity)
    {
        entity.ToTable("CampaignExperimentResults"); entity.HasKey(x => x.Id);
        entity.HasIndex(x => new { x.CampaignId, x.ReceiptId }).IsUnique();
        entity.HasOne<ResearchCampaign>().WithMany().HasForeignKey(x => x.CampaignId).OnDelete(DeleteBehavior.Restrict);
        CampaignData.Array(entity.Property(x => x.ArtifactUrls));
    }
}
public sealed class CampaignResearchDecisionConfiguration : IEntityTypeConfiguration<CampaignResearchDecision>
{
    public void Configure(EntityTypeBuilder<CampaignResearchDecision> entity)
    {
        entity.ToTable("CampaignResearchDecisions"); entity.HasKey(x => x.Id);
        entity.HasIndex(x => new { x.CampaignId, x.CreatedAt });
        entity.HasOne<ResearchCampaign>().WithMany().HasForeignKey(x => x.CampaignId).OnDelete(DeleteBehavior.Restrict);
        CampaignData.Array(entity.Property(x => x.EvidenceReceiptIds)); CampaignData.Array(entity.Property(x => x.InvestigationTaskIds));
        CampaignData.Array(entity.Property(x => x.ExperimentIds));
    }
}

public sealed class CampaignReviewLineageConfiguration : IEntityTypeConfiguration<CampaignReviewLineage>
{
    public void Configure(EntityTypeBuilder<CampaignReviewLineage> entity)
    {
        entity.ToTable("CampaignReviewLineage"); entity.HasKey(x => x.Id);
        entity.HasIndex(x => new { x.CampaignId, x.ReviewId }).IsUnique();
        entity.HasOne<ResearchCampaign>().WithMany().HasForeignKey(x => x.CampaignId).OnDelete(DeleteBehavior.Restrict);
        CampaignData.Array(entity.Property(x => x.InvestigationTaskIds)); CampaignData.Array(entity.Property(x => x.NewInvestigationTaskIds));
    }
}
