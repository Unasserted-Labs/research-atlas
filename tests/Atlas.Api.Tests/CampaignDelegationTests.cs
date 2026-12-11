using Atlas.Api.Campaigns;
using Atlas.Api.Data;
using Atlas.Api.Research;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Api.Tests;

public sealed class CampaignDelegationTests
{
    [Fact]
    public async Task Explicit_authorization_persists_boundaries_and_stopping_criteria_without_choosing_the_research_tasks()
    {
        using var fixture = new Fixture();
        var campaign = fixture.NewCampaign();
        const string boundaries = "Compare local archive formats. Exclude hosted services and account creation.";
        const string criteria = "Identify the most suitable format with primary evidence, or name the single experiment needed to distinguish the leading candidates.";

        var area = CampaignDelegation.Stage(fixture.Db, campaign, new(boundaries, criteria, 3), "Agent: archive-researcher");
        await fixture.Db.SaveChangesAsync();
        fixture.Db.ChangeTracker.Clear();

        var stored = await fixture.Db.Set<CampaignScope>().SingleAsync();
        var milestone = await fixture.Db.Set<CampaignMilestone>().SingleAsync();
        var receipt = await fixture.Db.Set<CampaignEvent>().SingleAsync();
        Assert.Equal(area.Id, stored.Id);
        Assert.Equal(campaign.ScopeNodeId, stored.NodeId);
        Assert.Equal(campaign.Version, stored.ObjectiveVersion);
        Assert.Equal(boundaries, stored.Boundaries);
        Assert.Equal("approved", stored.Status);
        Assert.NotNull(stored.DecidedAt);
        Assert.False(stored.CreateTopic);
        Assert.Empty(stored.TaskQuestions);
        Assert.Empty(await fixture.Db.Set<CampaignTask>().ToListAsync());
        Assert.Equal(0, stored.TasksStarted);
        Assert.Equal(criteria, milestone.SuccessCriteria);
        Assert.Equal(campaign.Objective, milestone.Question);
        Assert.Equal("active", milestone.Status);
        Assert.Equal("scopeAuthorized", receipt.Kind);
        Assert.Equal(stored.Id, receipt.ScopeId);
        Assert.Equal(campaign.Version, receipt.ObjectiveVersion);
        Assert.Contains("Agent: archive-researcher", receipt.Summary);
        Assert.Contains(boundaries, receipt.Summary);
    }

    [Theory]
    [InlineData(2, 3, 2)]
    [InlineData(8, 3, 3)]
    [InlineData(int.MaxValue, 1, 1)]
    public void Area_authorization_cannot_raise_the_campaign_task_allowance(int campaignLimit, int requested, int expected)
    {
        using var fixture = new Fixture();
        var campaign = fixture.NewCampaign(campaignLimit);

        var area = CampaignDelegation.Stage(fixture.Db, campaign, new("Local formats only.", "Explain the supported choice.", requested), "Agent");

        Assert.Equal(expected, area.MaxTasks);
        Assert.Equal(campaignLimit, campaign.MaxTasks);
        Assert.Equal(0, campaign.ModelCallsUsed);
        Assert.Equal(0, campaign.ResearchCallsUsed);
    }

    [Theory]
    [InlineData("", "Criteria", 3)]
    [InlineData("Boundaries", " ", 3)]
    [InlineData("Boundaries", "Criteria", 0)]
    [InlineData("Boundaries", "Criteria", -1)]
    [InlineData("Boundaries", "Criteria", 1001)]
    public void Invalid_authorization_cannot_leave_a_partially_approved_area(string boundaries, string criteria, int maxTasks)
    {
        using var fixture = new Fixture();
        var campaign = fixture.NewCampaign();

        Assert.Equal(400, Assert.Throws<AtlasProblem>(() => CampaignDelegation.Stage(fixture.Db, campaign,
            new(boundaries, criteria, maxTasks), "Agent")).Status);

        Assert.Empty(fixture.Db.Set<CampaignScope>().Local);
        Assert.Empty(fixture.Db.Set<CampaignMilestone>().Local);
        Assert.Empty(fixture.Db.Set<CampaignEvent>().Local);
        Assert.Equal("queued", campaign.Status);
    }

    [Fact]
    public async Task Repeated_or_existing_campaign_authorization_is_not_a_silent_scope_expansion()
    {
        using var fixture = new Fixture();
        var campaign = fixture.NewCampaign();
        var original = CampaignDelegation.Stage(fixture.Db, campaign, new("Local formats only.", "Name one supported choice."), "Agent");

        Assert.Equal(409, Assert.Throws<AtlasProblem>(() => CampaignDelegation.Stage(fixture.Db, campaign,
            new("Hosted services too.", "Evaluate cloud vendors."), "Agent")).Status);
        Assert.Single(fixture.Db.Set<CampaignScope>().Local);
        Assert.Equal("Local formats only.", original.Boundaries);

        await fixture.Db.SaveChangesAsync();
        fixture.Db.ChangeTracker.Clear();
        var persisted = await fixture.Db.Set<ResearchCampaign>().SingleAsync();
        Assert.Equal(409, Assert.Throws<AtlasProblem>(() => CampaignDelegation.Stage(fixture.Db, persisted,
            new("Hosted services too.", "Evaluate cloud vendors."), "Agent")).Status);
        Assert.Single(await fixture.Db.Set<CampaignScope>().ToListAsync());
    }

    [Fact]
    public void Long_objective_and_criteria_remain_complete_in_their_original_records()
    {
        using var fixture = new Fixture();
        var campaign = fixture.NewCampaign();
        campaign.Objective = new string('a', 9000);
        var criteria = new string('b', 3500);

        var area = CampaignDelegation.Stage(fixture.Db, campaign, new("Local formats only.", criteria), "Agent");

        Assert.Equal(9000, campaign.Objective.Length);
        var milestone = Assert.Single(fixture.Db.Set<CampaignMilestone>().Local);
        Assert.Equal(criteria, milestone.SuccessCriteria);
        Assert.Contains("complete objective", milestone.Question);
        Assert.True(milestone.Question.Length <= 8000);
        Assert.True(area.Question.Length <= 4000);
        Assert.True(area.ExpectedOutcome.Length <= 2000);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly SqliteConnection connection = new("Data Source=:memory:");
        public AtlasDb Db { get; }
        public Fixture()
        {
            connection.Open();
            Db = new(new DbContextOptionsBuilder<AtlasDb>().UseSqlite(connection).Options);
            Db.Database.EnsureCreated();
        }
        public ResearchCampaign NewCampaign(int maxTasks = 8)
        {
            var campaign = new ResearchCampaign { WorkspaceId = "workspace", ScopeNodeId = "root", ConversationId = "conversation",
                Objective = "Which local archive format preserves stable citation identity?", MaxTasks = maxTasks };
            Db.Add(campaign);
            return campaign;
        }
        public void Dispose() { Db.Dispose(); connection.Dispose(); }
    }
}
