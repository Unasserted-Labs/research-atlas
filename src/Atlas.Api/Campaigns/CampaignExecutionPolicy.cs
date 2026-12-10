using Atlas.Api.Data;
using Atlas.Api.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Atlas.Api.Campaigns;

public sealed class CampaignPolicyState
{
    public string CampaignId { get; set; } = "";
    public string Source { get; set; } = "global";
    public int MaxModelCalls { get; set; }
    public int MaxResearchCalls { get; set; }
    public int MaxTasks { get; set; }
    public int MaxDurationMinutes { get; set; }
}
public record CampaignPolicyDetail(string Source, bool EnableModelCallLimit, bool EnableResearchCallLimit,
    bool EnableTaskLimit, bool EnableDurationLimit, int? MaxModelCalls, int? MaxResearchCalls, int? MaxTasks,
    int? MaxDurationMinutes, bool StopOnNoProgress, int NoProgressRoundLimit);

public static class CampaignExecutionPolicy
{
    public static CampaignPolicyState Create(AtlasDb db, ResearchCampaign campaign, CampaignBudgetRequest? explicitBudget)
    {
        var state = new CampaignPolicyState { CampaignId = campaign.Id, Source = explicitBudget is null ? "global" : "explicit",
            MaxModelCalls = explicitBudget?.MaxModelCalls ?? campaign.MaxModelCalls, MaxResearchCalls = explicitBudget?.MaxResearchCalls ?? campaign.MaxResearchCalls,
            MaxTasks = explicitBudget?.MaxTasks ?? campaign.MaxTasks, MaxDurationMinutes = explicitBudget?.MaxDurationMinutes ?? campaign.MaxDurationMinutes };
        db.Add(state); return state;
    }

    public static async Task<CampaignPolicyState> StateAsync(AtlasDb db, ResearchCampaign campaign, CancellationToken ct)
    {
        var state = db.Set<CampaignPolicyState>().Local.FirstOrDefault(p => p.CampaignId == campaign.Id)
            ?? await db.Set<CampaignPolicyState>().SingleOrDefaultAsync(p => p.CampaignId == campaign.Id, ct);
        if (state is not null) return state;
        // Preserve previously authorized caps when upgrading a running installation.
        state = Create(db, campaign, new(campaign.MaxModelCalls, campaign.MaxResearchCalls, campaign.MaxTasks, campaign.MaxDurationMinutes));
        state.Source = "legacy"; return state;
    }

    public static async Task<CampaignPolicyDetail> ApplyUnderGateAsync(AtlasDb db, ResearchCampaign campaign,
        GlobalSettingsStore settings, CancellationToken ct)
    {
        var state = await StateAsync(db, campaign, ct); var configured = settings.Current.Research;
        var explicitCaps = state.Source != "global";
        static int Effective(bool ownerEnabled, int ownerCap, bool explicitCaps, int cap) =>
            Math.Min(ownerEnabled ? ownerCap : int.MaxValue, explicitCaps ? cap : int.MaxValue);
        campaign.MaxModelCalls = Effective(configured.EnableModelCallLimit, configured.MaxModelCalls, explicitCaps, state.MaxModelCalls);
        campaign.MaxResearchCalls = Effective(configured.EnableResearchCallLimit, configured.MaxResearchCalls, explicitCaps, state.MaxResearchCalls);
        campaign.MaxTasks = Effective(configured.EnableTaskLimit, configured.MaxTasks, explicitCaps, state.MaxTasks);
        campaign.MaxDurationMinutes = Effective(configured.EnableDurationLimit, configured.MaxDurationMinutes, explicitCaps, state.MaxDurationMinutes);
        return new(state.Source, campaign.MaxModelCalls != int.MaxValue, campaign.MaxResearchCalls != int.MaxValue,
            campaign.MaxTasks != int.MaxValue, campaign.MaxDurationMinutes != int.MaxValue,
            campaign.MaxModelCalls == int.MaxValue ? null : campaign.MaxModelCalls,
            campaign.MaxResearchCalls == int.MaxValue ? null : campaign.MaxResearchCalls,
            campaign.MaxTasks == int.MaxValue ? null : campaign.MaxTasks,
            campaign.MaxDurationMinutes == int.MaxValue ? null : campaign.MaxDurationMinutes,
            configured.StopOnNoProgress, configured.NoProgressRoundLimit);
    }
}

public sealed class CampaignPolicyStateConfiguration : IEntityTypeConfiguration<CampaignPolicyState>
{
    public void Configure(EntityTypeBuilder<CampaignPolicyState> entity)
    {
        entity.ToTable("CampaignPolicies"); entity.HasKey(x => x.CampaignId);
        entity.HasOne<ResearchCampaign>().WithMany().HasForeignKey(x => x.CampaignId).OnDelete(DeleteBehavior.Restrict);
    }
}
