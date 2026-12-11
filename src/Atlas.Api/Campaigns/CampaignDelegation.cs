using Atlas.Api.Data;
using Atlas.Api.Research;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Api.Campaigns;

public record AuthorizedResearchScopeRequest(string Boundaries, string SuccessCriteria, int MaxTasks = 3);

/// <summary>
/// Stages the caller's explicit research authorization for a new campaign.
/// The caller must hold the write gate and verify the current full-control grant.
/// Model-proposed areas continue through the ordinary approval flow.
/// </summary>
public static class CampaignDelegation
{
    public static AuthorizedResearchScopeRequest Validate(AuthorizedResearchScopeRequest request)
    {
        var boundaries = InputRules.Text(request.Boundaries, "Authorized research boundaries", 2000);
        var criteria = InputRules.Text(request.SuccessCriteria, "Research stopping criteria", 4000);
        if (request.MaxTasks is < 1 or > 1000)
            throw AtlasProblem.Invalid("The authorized area must allow between 1 and 1000 research tasks, subject to the campaign's remaining allowance.");
        return request with { Boundaries = boundaries, SuccessCriteria = criteria };
    }

    public static CampaignScope Stage(AtlasDb db, ResearchCampaign campaign,
        AuthorizedResearchScopeRequest request, string actor)
    {
        var authorized = Validate(request);
        var authorizedBy = InputRules.Text(actor, "Research authorizer", 300);
        if (db.Entry(campaign).State != EntityState.Added || campaign.Status != "queued"
            || campaign.Version != 1 || campaign.ModelCallsUsed != 0 || campaign.ResearchCallsUsed != 0
            || db.Set<CampaignScope>().Local.Any(s => s.CampaignId == campaign.Id)
            || db.Set<CampaignMilestone>().Local.Any(m => m.CampaignId == campaign.Id))
            throw AtlasProblem.Conflict("Upfront authorization belongs to a new research campaign. Review the existing campaign's areas and approve any expanded scope explicitly.");
        if (campaign.MaxTasks < 1)
            throw AtlasProblem.Conflict("The campaign has no research-task allowance for this authorization.");

        // The complete objective remains on the campaign. A short pointer avoids
        // silently trimming long objectives to the area's smaller field limit.
        var milestone = new CampaignMilestone
        {
            CampaignId = campaign.Id, ObjectiveVersion = campaign.Version,
            Title = "Answer the delegated research question",
            Question = campaign.Objective.Length <= 8000 ? campaign.Objective
                : "Answer the complete objective saved on this campaign, within its explicitly authorized research boundaries.",
            SuccessCriteria = authorized.SuccessCriteria
        };
        var area = new CampaignScope
        {
            CampaignId = campaign.Id, ObjectiveVersion = campaign.Version,
            NodeId = campaign.ScopeNodeId, CreateTopic = false,
            Title = "Authorized research",
            Description = "The caller delegated research methodology within these boundaries. Atlas selects useful investigations and follow-ups; materially expanded areas still require approval.",
            Question = "Investigate the complete campaign objective within the caller's authorized boundaries.",
            ExpectedOutcome = "An evidence-backed answer, uncertainty and the next useful action, assessed against the current milestone's stopping criteria.",
            Boundaries = authorized.Boundaries,
            Status = "approved", MaxTasks = Math.Min(authorized.MaxTasks, campaign.MaxTasks),
            TaskQuestions = [], DecidedAt = DateTime.UtcNow
        };
        var authorization = new CampaignEvent
        {
            CampaignId = campaign.Id, ObjectiveVersion = campaign.Version,
            Kind = "scopeAuthorized", ScopeId = area.Id,
            Summary = $"{authorizedBy} explicitly authorized research within these boundaries: {authorized.Boundaries}\n"
                + $"Area task allowance: {area.MaxTasks}. The campaign and owner ceilings still apply. "
                + $"Stopping criteria are saved in milestone {milestone.Id}. Atlas may choose searches and routine follow-ups within this area; new areas remain proposals."
        };

        db.AddRange(area, milestone, authorization);
        return area;
    }
}
