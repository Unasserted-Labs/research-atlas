using Atlas.Api.Campaigns;
using Atlas.Api.Data;
using Atlas.Api.Knowledge;
using Atlas.Api.Research;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Api.Integrations;

public record AgentCampaignRequest(string IdempotencyKey, string? NodeId, string Title, string Objective,
    CampaignBudgetRequest? Budget = null, string? ContextProfile = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AgentCampaignBudgetOverrides? BudgetOverrides = null);
public record AgentCampaignBudgetOverrides(int? MaxModelCalls = null, int? MaxResearchCalls = null,
    int? MaxTasks = null, int? MaxDurationMinutes = null);
public record AgentExperimentRequest(string IdempotencyKey, string? NodeId, string Title, string Question,
    string Setup, string Procedure, string ExpectedOutcome, string ObservedOutcome, string Outcome,
    string[]? ArtifactUrls = null, string? CodeRevision = null, string? Limitations = null, string? CampaignId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ExperimentId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? MilestoneId = null);

public sealed partial class AgentApplication
{
    public Task<AgentRequestDetail> RequestCampaignAsync(IntegrationGrant grant, AgentCampaignRequest request, CancellationToken ct)
    {
        if (request.Budget is not null && request.BudgetOverrides is not null)
            throw AtlasProblem.Invalid("Provide either a complete research allowance or individual overrides, not both.");
        var defaults = globalSettings.Current.Research;
        var overrides = request.BudgetOverrides;
        var modelCalls = overrides?.MaxModelCalls ?? defaults.MaxModelCalls;
        var budget = request.Budget ?? (overrides is null ? null : new CampaignBudgetRequest(modelCalls,
            overrides?.MaxResearchCalls ?? Math.Min(defaults.MaxResearchCalls, modelCalls - 2),
            overrides?.MaxTasks ?? defaults.MaxTasks, overrides?.MaxDurationMinutes ?? defaults.MaxDurationMinutes));
        var limits = new CampaignLimits(configuration, globalSettings);
        if (budget is not null && (budget.MaxModelCalls < 3 || budget.MaxModelCalls > limits.MaxModelCalls || budget.MaxResearchCalls < 1 ||
            budget.MaxResearchCalls > limits.MaxResearchCalls || budget.MaxResearchCalls > budget.MaxModelCalls - 2 ||
            budget.MaxTasks < 1 || budget.MaxTasks > limits.MaxTasks || budget.MaxDurationMinutes < 1 || budget.MaxDurationMinutes > limits.MaxDurationMinutes))
            throw AtlasProblem.Invalid("Choose bounded model-call, research-call, task, and active-time limits. Leave model calls available for planning and synthesis.");
        var normalized = request with
        {
            Title = InputRules.Text(request.Title, "Research title", 160),
            Objective = Atlas.Api.Context.ContextPolicy.Message(request.Objective), Budget = budget,
            ContextProfile = Atlas.Api.Context.ContextPolicy.ProfileId(request.ContextProfile ?? contextPolicy.DefaultProfileId()),
            BudgetOverrides = null
        };
        // A tool call only requests a campaign. Owner review authorizes its initial planning call.
        // Defaults are a reviewable snapshot. They are not part of the caller's
        // retry identity: saving global Settings must not duplicate a request.
        var identity = request with { Title = normalized.Title, Objective = normalized.Objective };
        return SubmitAsync(grant, request.IdempotencyKey, request.NodeId, "requestResearch", "campaign", normalized, ct, identity);
    }

    public Task<AgentRequestDetail> SubmitExperimentAsync(IntegrationGrant grant, AgentExperimentRequest request, CancellationToken ct,
        string? operatorWorkspaceId = null)
    {
        if (request.Outcome is not ("passed" or "failed" or "inconclusive"))
            throw AtlasProblem.Invalid("Report the observed experiment outcome as passed, failed, or inconclusive.");
        var artifacts = request.ArtifactUrls ?? [];
        if (artifacts.Length > 10 || artifacts.Any(url => url is null || url.Length > 2048 || !InputRules.IsSourceUrl(url)))
            throw AtlasProblem.Invalid("Provide at most 10 HTTP(S) artifact pointers without embedded credentials. Atlas does not fetch or execute them.");
        if (request.CampaignId is not null && !Guid.TryParse(request.CampaignId, out _)) throw AtlasProblem.Invalid("Use a saved campaign ID.");
        if (request.ExperimentId is not null && !Guid.TryParse(request.ExperimentId, out _)) throw AtlasProblem.Invalid("Use a saved experiment specification ID.");
        if (request.MilestoneId is not null && !Guid.TryParse(request.MilestoneId, out _)) throw AtlasProblem.Invalid("Use a saved milestone ID.");
        if ((request.ExperimentId is not null || request.MilestoneId is not null) && request.CampaignId is null)
            throw AtlasProblem.Invalid("A linked experiment or milestone requires its original campaign ID.");
        var normalized = request with
        {
            Title = InputRules.Text(request.Title, "Experiment title", 160), Question = InputRules.Text(request.Question, "Experiment question", 2000),
            Setup = InputRules.Text(request.Setup, "Experiment setup", 4000), Procedure = InputRules.Text(request.Procedure, "Experiment procedure", 4000),
            ExpectedOutcome = InputRules.Text(request.ExpectedOutcome, "Success and failure criteria", 4000),
            ObservedOutcome = InputRules.Text(request.ObservedOutcome, "Observed result", 8000),
            CodeRevision = InputRules.Text(request.CodeRevision, "Code revision", 200, false),
            Limitations = InputRules.Text(request.Limitations, "Experiment limitations", 4000, false), ArtifactUrls = artifacts.Distinct(StringComparer.Ordinal).ToArray()
        };
        return SubmitAsync(grant, request.IdempotencyKey, request.NodeId, "submitEvidence", "experiment", normalized, ct,
            operatorWorkspaceId: operatorWorkspaceId);
    }

    public async Task<object> GetTopicAsync(IntegrationGrant grant, string? nodeId, string? question, CancellationToken ct)
    {
        var selected = await authorization.RequireNodeAsync(grant, string.IsNullOrWhiteSpace(nodeId) ? null : nodeId, "read", ct);
        var query = InputRules.Text(string.IsNullOrWhiteSpace(question) ? selected.Question : question, "Topic question", 8000, false);
        var characterLimit = Math.Clamp(configuration.GetValue("Integrations:ContextCharacters", 32000), 8000, 64000);
        var bounded = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Research:ContextCharacters"] = characterLimit.ToString() }).Build();
        var context = await KnowledgeRetrieval.BuildAsync(db, new ResearchLimits(bounded), selected.Id, query, ct);
        var text = EncodedSnippet(context.Text, characterLimit - 2000);
        return new { selected.Id, selected.Title, selected.Category, Context = new { Text = text, context.FindingCount, context.SourceCount, Truncated = context.Truncated || text != context.Text },
            Notice = "Query-ranked saved knowledge only. Counts describe the total available scope, not complete coverage. Summaries are derived guidance. Truncated means some records were omitted or shortened; use get_citation for exact evidence. No model call or web search was performed." };
    }

    public async Task<object> GetCampaignStatusAsync(IntegrationGrant grant, string? campaignId, CancellationToken ct)
    {
        GrantAuthorization.RequireCapability(grant, "read");
        if (campaignId is null)
        {
            var ids = (await authorization.ScopeAsync(grant, ct)).Select(n => n.Id).ToArray();
            var campaigns = await db.Set<ResearchCampaign>().AsNoTracking().Where(c => c.WorkspaceId == grant.WorkspaceId && ids.Contains(c.ScopeNodeId))
                .OrderByDescending(c => c.UpdatedAt).Take(21).ToListAsync(ct);
            var items = WithinBudget(campaigns.Select(c => new
            {
                c.Id, c.ScopeNodeId, Objective = Snippet(c.Objective, 800), c.Status, c.Phase, c.Version,
                c.ModelCallsUsed, c.MaxModelCalls, c.ContextProfile, c.UpdatedAt, ObjectiveShortened = c.Objective.Length > 800
            }), 20, ContextBudget() - 1024);
            return new { Campaigns = items, Truncated = campaigns.Count > items.Length,
                Notice = "Saved research objectives in the current grant scope. Select an ID for status or an evidence-backed implementation brief. Creating a new coding chat does not restart these objectives." };
        }
        var campaign = await RequireAgentCampaignAsync(grant, campaignId, null, ct);
        var scopes = await db.Set<CampaignScope>().AsNoTracking().Where(s => s.CampaignId == campaign.Id && s.ObjectiveVersion == campaign.Version).ToListAsync(ct);
        var tasks = await db.Set<CampaignTask>().AsNoTracking().Where(t => t.CampaignId == campaign.Id && t.ObjectiveVersion == campaign.Version).ToListAsync(ct);
        var pending = scopes.Where(s => s.Status == "pending").ToArray();
        var contentBudget = ContextBudget() - 4500;
        var objective = EncodedSnippet(campaign.Objective, contentBudget / 5);
        var summary = EncodedSnippet(campaign.Summary, contentBudget / 5);
        var scopeViews = WithinBudget(scopes.Select(s => new { s.Id, s.NodeId, s.Title, s.Status,
            Boundaries = Snippet(s.Boundaries, 800), s.MaxTasks, s.TasksStarted, s.CreatedAt, s.DecidedAt }), 40, contentBudget * 3 / 10);
        var taskViews = WithinBudget(tasks.Select(t => new { t.Id, t.ScopeId, t.NodeId, t.Title, t.Status,
            Summary = Snippet(t.Summary, 800), t.CreatedAt, t.StartedAt, t.CompletedAt }), 50, contentBudget * 3 / 10);
        return new
        {
            campaign.Id, campaign.ScopeNodeId, Objective = objective, campaign.Version, campaign.Status, campaign.Phase, campaign.ContextProfile,
            Summary = summary,
            Budget = new { campaign.ModelCallsUsed, campaign.MaxModelCalls, campaign.ResearchCallsUsed, campaign.MaxResearchCalls,
                campaign.TasksCompleted, campaign.MaxTasks, campaign.ActiveSeconds, campaign.MaxDurationMinutes },
            Usage = new { campaign.InputTokens, campaign.OutputTokens, campaign.ObservedSearchCalls, campaign.UsageComplete },
            Scopes = scopeViews, Tasks = taskViews, PendingApprovals = pending.Length,
            Omitted = new { Scopes = scopes.Count - scopeViews.Length, Tasks = tasks.Count - taskViews.Length },
            Truncated = campaign.Objective != objective || campaign.Summary != summary || scopeViews.Length < scopes.Count || taskViews.Length < tasks.Count || scopes.Any(s => s.Boundaries.Length > 800) || tasks.Any(t => t.Summary.Length > 800),
            Notice = (GrantTokens.HasFullControl(grant)
                ? "Full Atlas control is enabled. Use list_atlas_actions and perform_atlas_action to decide pending areas, accept experiment reports, and explicitly resume this same campaign. "
                : "The owner reviews new areas and budget changes in Atlas. This scoped connection cannot approve work; awaitingApproval requires an owner or an authorized full-control delegate. ")
                + "Research-call counts are not exact search/token caps; missing usage is unknown, not zero. Poll status sparingly."
        };
    }

    public async Task<object> GetCampaignResultAsync(IntegrationGrant grant, string campaignId, CancellationToken ct)
    {
        GrantAuthorization.RequireCapability(grant, "read");
        var campaign = await RequireAgentCampaignAsync(grant, campaignId, null, ct);
        var accessible = (await authorization.ScopeAsync(grant, ct)).Select(n => n.Id).ToArray();
        var evidence = await EvidenceAsync(grant, accessible, ct);
        if (campaign.CitedSourceIds.Any(id => evidence.Sources.All(s => s.Id != id)))
            throw AtlasProblem.Conflict("Some cited evidence is no longer in this connection's current scope. Review the research in Atlas or update the grant deliberately.");
        var contentBudget = ContextBudget() - 4500;
        var sourceIds = campaign.CitedSourceIds.Take(32).ToArray();
        var sources = WithinBudget(evidence.Sources.Where(s => sourceIds.Contains(s.Id)).Select(s => SourceView(s, 1000)), 30, contentBudget / 10);
        var objective = EncodedSnippet(campaign.Objective, contentBudget / 10);
        var summary = EncodedSnippet(campaign.Summary, contentBudget / 5);
        var conclusion = EncodedSnippet(campaign.Conclusion, contentBudget / 4);
        var brief = EncodedSnippet(campaign.PrototypeBrief, contentBudget / 4);
        var questions = WithinBudget(campaign.OpenQuestions.Select(q => Snippet(q, 400)), 12, contentBudget / 10);
        var complete = campaign.Status is "concluded" or "needsExperiment" or "noProgress";
        return new
        {
            campaign.Id, campaign.ScopeNodeId, campaign.Version, campaign.Status, Ready = complete,
            Objective = objective, Summary = summary, Conclusion = conclusion, PrototypeBrief = brief,
            OpenQuestions = questions, CitedSourceIds = sourceIds, Sources = sources, campaign.ContextTruncated,
            Omitted = new { CitationIds = campaign.CitedSourceIds.Length - sourceIds.Length, SourceRecords = campaign.CitedSourceIds.Length - sources.Length, OpenQuestions = campaign.OpenQuestions.Length - questions.Length },
            Truncated = campaign.Objective != objective || campaign.Summary != summary || campaign.Conclusion != conclusion || campaign.PrototypeBrief != brief || campaign.OpenQuestions.Length > questions.Length || campaign.OpenQuestions.Any(q => q.Length > 400) || sources.Length < campaign.CitedSourceIds.Length,
            Notice = complete ? "Use this saved synthesis to plan a bounded prototype. Preserve limitations, alternatives and citations. A proposed experiment is not a demonstrated result. "
                + (GrantTokens.HasFullControl(grant)
                    ? "Submit actual results with submit_experiment, accept the unverified report through the action catalog, then explicitly resume this same campaign to reassess the measurements."
                    : "Submit actual results with submit_experiment for owner review; the owner or a full-control delegate can accept them and explicitly resume the same campaign.")
                : "This campaign has not reached a conclusion. Saved partial work is not an implementation recommendation. Inspect status for active work and pending decisions. "
                    + (GrantTokens.HasFullControl(grant) ? "Use the action catalog to decide pending areas or continue research when appropriate." : "A scoped connection waits for owner decisions or an authorized full-control delegate.")
        };
    }

    private int ContextBudget() => Math.Clamp(configuration.GetValue("Integrations:ContextCharacters", 32000), 8000, 64000);

    private static string EncodedSnippet(string value, int budget)
    {
        if (JsonSerializer.Serialize(value, Json).Length <= budget) return value;
        var low = 0; var high = Math.Min(value.Length, budget);
        while (low < high)
        {
            var middle = (low + high + 1) / 2;
            if (JsonSerializer.Serialize(value[..middle], Json).Length <= budget) low = middle;
            else high = middle - 1;
        }
        if (low > 0 && char.IsHighSurrogate(value[low - 1])) low--;
        return value[..low];
    }

    private async Task<ResearchCampaign> RequireAgentCampaignAsync(IntegrationGrant grant, string id, string? experimentNodeId, CancellationToken ct,
        string? operatorWorkspaceId = null)
    {
        var workspaceId = operatorWorkspaceId ?? grant.WorkspaceId;
        var scope = (operatorWorkspaceId is null ? await authorization.ScopeAsync(grant, ct)
            : (await authorization.OperatorScopeAsync(grant, operatorWorkspaceId, ct)).Nodes).Select(n => n.Id).ToHashSet();
        var campaign = await db.Set<ResearchCampaign>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == id && c.WorkspaceId == workspaceId, ct)
            ?? throw AtlasProblem.NotFound("Research objective in the granted scope");
        if (!scope.Contains(campaign.ScopeNodeId)) throw AtlasProblem.NotFound("Research objective in the granted scope");
        // Moving an old task out of the grant cannot expose its saved summary through an objective that stayed behind.
        var touched = await db.Set<CampaignScope>().Where(s => s.CampaignId == id).Select(s => s.NodeId).Distinct().ToListAsync(ct);
        if (touched.Any(n => !scope.Contains(n))) throw AtlasProblem.NotFound("Research objective in the current granted scope");
        if (experimentNodeId is not null)
        {
            var nodes = await db.Nodes.AsNoTracking().Where(n => n.WorkspaceId == workspaceId && n.ArchivedAt == null).ToListAsync(ct);
            if (!ContextBuilder.Descendants(nodes, campaign.ScopeNodeId).Any(n => n.Id == experimentNodeId))
                throw AtlasProblem.Invalid("Attach experiment results inside this research objective's scope.");
        }
        return campaign;
    }
}
