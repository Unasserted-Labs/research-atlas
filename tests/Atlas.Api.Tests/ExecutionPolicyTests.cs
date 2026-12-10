using System.Text.Json;
using Atlas.Api.Providers;
using Atlas.Api.Research;
using Atlas.Api.Settings;
using Microsoft.Extensions.Configuration;

namespace Atlas.Api.Tests;

public sealed class ExecutionPolicyTests
{
    [Fact]
    public void New_installations_opt_in_to_execution_ceilings_but_keep_progress_detection()
    {
        using var fixture = new Fixture();
        var preferences = fixture.Store.Current;
        Assert.False(preferences.Research.EnableModelCallLimit);
        Assert.False(preferences.Research.EnableRootCallLimit);
        Assert.True(preferences.Research.StopOnNoProgress);
        Assert.Equal(3, preferences.Research.NoProgressRoundLimit);
        Assert.True(preferences.Conversation.WebSearch);
        var limits = new ResearchLimits(fixture.Configuration, fixture.Store);
        Assert.Equal(int.MaxValue, limits.MaxModelCallsPerRootTopic);
        fixture.Store.Update(new(preferences.Version, Research: preferences.Research with { EnableRootCallLimit = true, RootModelCallLimit = 7 }), "test");
        Assert.Equal(7, limits.MaxModelCallsPerRootTopic);
    }

    [Fact]
    public void Upgrade_preserves_existing_owner_ceilings_and_optional_state_survives_restart()
    {
        using var fixture = new Fixture();
        var old = new { version = 12, research = new { concurrentAgents = 2, maxModelCalls = 96, maxResearchCalls = 64,
            maxTasks = 48, maxDurationMinutes = 180, rootModelCallLimit = 321 },
            memory = new MemoryPreferences(), context = new ContextPreferences() };
        File.WriteAllText(Path.Combine(fixture.Directory, "global-settings.json"), JsonSerializer.Serialize(old, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var upgraded = fixture.Reopen();
        Assert.True(upgraded.Current.Research.EnableModelCallLimit);
        Assert.True(upgraded.Current.Research.EnableResearchCallLimit);
        Assert.True(upgraded.Current.Research.EnableTaskLimit);
        Assert.True(upgraded.Current.Research.EnableDurationLimit);
        Assert.True(upgraded.Current.Research.EnableRootCallLimit);
        Assert.Equal(321, new ResearchLimits(fixture.Configuration, upgraded).MaxModelCallsPerRootTopic);
        var saved = upgraded.Update(new(upgraded.Current.Version, Research: upgraded.Current.Research with { EnableModelCallLimit = false },
            Conversation: new(false)), "test");
        Assert.Equal(saved, fixture.Reopen().Current);
    }

    [Theory]
    [InlineData("model")]
    [InlineData("research")]
    [InlineData("tasks")]
    [InlineData("duration")]
    [InlineData("root")]
    public void Delegated_agents_cannot_disable_or_raise_an_existing_owner_ceiling(string ceiling)
    {
        using var fixture = new Fixture(); var store = fixture.Store;
        var owner = store.Update(new(store.Current.Version, Research: store.Current.Research with {
            EnableModelCallLimit = true, EnableResearchCallLimit = true, EnableTaskLimit = true,
            EnableDurationLimit = true, EnableRootCallLimit = true }), "test");
        var disabled = ceiling switch {
            "model" => owner.Research with { EnableModelCallLimit = false },
            "research" => owner.Research with { EnableResearchCallLimit = false },
            "tasks" => owner.Research with { EnableTaskLimit = false },
            "duration" => owner.Research with { EnableDurationLimit = false },
            _ => owner.Research with { EnableRootCallLimit = false }
        };
        var raised = ceiling switch {
            "model" => owner.Research with { MaxModelCalls = 100 },
            "research" => owner.Research with { MaxResearchCalls = 65 },
            "tasks" => owner.Research with { MaxTasks = 49 },
            "duration" => owner.Research with { MaxDurationMinutes = 181 },
            _ => owner.Research with { RootModelCallLimit = 10001 }
        };
        Assert.Equal(403, Assert.Throws<AtlasProblem>(() => store.Update(new(owner.Version, Research: disabled), "test", delegated: true)).Status);
        Assert.Equal(403, Assert.Throws<AtlasProblem>(() => store.Update(new(owner.Version, Research: raised), "test", delegated: true)).Status);
        Assert.Equal(owner, store.Current);
        var tightened = owner.Research with { MaxModelCalls = 90, MaxResearchCalls = 60, MaxTasks = 40,
            MaxDurationMinutes = 120, RootModelCallLimit = 1000 };
        var delegated = store.Update(new(owner.Version, Research: tightened), "test", delegated: true);
        Assert.Equal(tightened, delegated.Research);
        // The owner can deliberately change the policy; authority does not depend
        // on which process last wrote the configuration.
        Assert.Equal(raised, store.Update(new(delegated.Version, Research: raised), "test").Research);
    }

    [Fact]
    public void Delegated_maintenance_cannot_raise_its_ceiling_and_progress_policy_is_independent()
    {
        using var fixture = new Fixture(); var store = fixture.Store;
        Assert.Equal(403, Assert.Throws<AtlasProblem>(() => store.Update(new(store.Current.Version,
            Memory: store.Current.Memory with { SummaryDailyCallLimit = 101 }), "test", delegated: true)).Status);
        var saved = store.Update(new(store.Current.Version, Research: store.Current.Research with {
            StopOnNoProgress = false, NoProgressRoundLimit = 5 }, Conversation: new(false)), "test", delegated: true);
        Assert.False(saved.Research.EnableModelCallLimit);
        Assert.False(saved.Research.StopOnNoProgress);
        Assert.False(saved.Conversation.WebSearch);
        Assert.Equal(400, Assert.Throws<AtlasProblem>(() => store.Update(new(saved.Version,
            Research: saved.Research with { NoProgressRoundLimit = 0 }), "test")).Status);
    }

    private sealed class Fixture : IDisposable
    {
        public string Directory { get; } = Path.Combine(Path.GetTempPath(), "atlas-execution-policy-" + Guid.NewGuid());
        public IConfiguration Configuration { get; }
        public GlobalSettingsStore Store { get; }
        public Fixture()
        {
            Configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Research:DataPath"] = Directory }).Build();
            Store = Reopen();
        }
        public GlobalSettingsStore Reopen() => new(new ProviderSettings(Configuration), Configuration);
        public void Dispose() { if (System.IO.Directory.Exists(Directory)) System.IO.Directory.Delete(Directory, true); }
    }
}
