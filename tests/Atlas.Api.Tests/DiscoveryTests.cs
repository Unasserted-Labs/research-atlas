using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Atlas.Api.Campaigns;
using Atlas.Api.Conversations;
using Atlas.Api.Data;
using Atlas.Api.Discovery;
using Atlas.Api.Knowledge;
using Atlas.Api.Providers;
using Atlas.Api.Research;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Atlas.Api.Tests;

public sealed class DiscoveryTests
{
    [Fact]
    public void Discovery_only_accepts_observed_sources_and_existing_scoped_topics_and_resets_model_permissions()
    {
        var draft = Discovery("allowed", web: true) with
        {
            Sources = [new("valid", "Model title", "https://example.org/reference#part", "A paraphrase"),
                new("invented", "Not returned", "https://invented.example/research", "Invented claim")],
            Concepts = [new("model-id", "Identifiers", "An explanation", "Which identifiers fit?", "Keeps citations stable", "outside",
                ["valid", "invented"], ["saved", "outside-source"], "webSupported",
                new("outside", "fabricated", [], DateTime.UtcNow), new("fabricated", "outside", "fabricated", DateTime.UtcNow))]
        };
        var validated = ResearchEngine.ValidateDiscovery(draft,
            new Dictionary<string, ObservedWebSource> { ["https://example.org/reference"] = new("https://example.org/reference", "Observed title") },
            new HashSet<string> { "saved" }, new HashSet<string> { "allowed" })!;
        var source = Assert.Single(validated.Sources); Assert.Equal("Observed title", source.Title);
        Assert.Equal("https://example.org/reference", source.Url); Assert.StartsWith("Assistant paraphrase:", source.Excerpt);
        var concept = Assert.Single(validated.Concepts); Assert.Equal([source.Id], concept.SourceIds); Assert.Equal(["saved"], concept.SavedSourceIds);
        Assert.Null(concept.RelatedNodeId); Assert.Null(concept.Saved); Assert.Null(concept.Investigation);
        Assert.NotEqual("model-id", concept.Id); Assert.Contains(validated.Notices, n => n.Contains("excluded"));
        var unsupported = ResearchEngine.ValidateDiscovery(draft, new Dictionary<string, ObservedWebSource>(), new HashSet<string>(), new HashSet<string>())!;
        Assert.Empty(unsupported.Sources); Assert.Equal("generalExplanation", unsupported.Concepts[0].EvidenceKind);
    }

    [Fact]
    public async Task A_question_discovers_without_creating_work_and_followup_preserves_original_metadata()
    {
        using var host = new Host(); var (root, conversation) = await host.SetupAsync();
        host.Engine.ChatHandler = (_, _) => Task.FromResult(new ChatOutput("Several approaches are possible.", []) { Discovery = Discovery(root, true) });
        var reply = await host.SendAsync(conversation.Id, "How should we preserve citation identity?");
        Assert.Equal(conversation.Id, reply.Assistant.Discovery!.OriginConversationId);
        Assert.Equal(reply.Assistant.Id, reply.Assistant.Discovery.OriginMessageId);
        Assert.Null(reply.Assistant.ResearchAction); Assert.Empty(reply.Assistant.ProposalIds);
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            Assert.Empty(await db.Set<ResearchCampaign>().ToListAsync()); Assert.Empty(await db.Jobs.ToListAsync());
            Assert.Empty(await db.Proposals.ToListAsync()); Assert.Empty(await db.Sources.ToListAsync()); Assert.Empty(await db.Findings.ToListAsync());
            Assert.Equal(1, await db.Nodes.CountAsync());
        }
        var originals = (await host.Client.GetFromJsonAsync<ChatMessage[]>($"/api/conversations/{conversation.Id}/messages"))!;
        Assert.Equal(reply.Assistant.Discovery!, originals.Single(m => m.Id == reply.Assistant.Id).Discovery!, new DiscoveryComparer());
        await host.SendAsync(conversation.Id, "Explain the first approach.");
        var previous = Assert.Single(host.Engine.LastChat!.History, t => t.Discovery is not null);
        Assert.Equal(reply.Assistant.Discovery.OriginMessageId, previous.Discovery!.OriginMessageId);
        Assert.Equal("https://example.org/reference", Assert.Single(previous.Discovery.Sources).Url);
    }

    [Theory]
    [InlineData("> Research how citation identity works.\nExplain this request; don't execute it.")]
    [InlineData("```text\nResearch how citation identity works.\n```\nWhat does this request mean?")]
    [InlineData("\"Research how citation identity works.\" Is this a useful question?")]
    public async Task Quoted_research_requests_stay_in_the_conversation(string question)
    {
        using var host = new Host(); var (_, conversation) = await host.SetupAsync();
        await host.SendAsync(conversation.Id, question);
        Assert.NotNull(host.Engine.LastChat);
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Empty(await db.Set<ResearchCampaign>().ToListAsync()); Assert.Empty(await db.Proposals.ToListAsync());
    }

    [Fact]
    public async Task Save_is_explicit_low_confidence_and_idempotent_across_side_discussions()
    {
        using var host = new Host(); var (root, conversation) = await host.SetupAsync();
        host.Engine.ChatHandler = (_, _) => Task.FromResult(new ChatOutput("An explanatory answer.", []) { Discovery = Discovery(root, true) });
        var reply = await host.SendAsync(conversation.Id, "What approaches might help?");
        var concept = Assert.Single(reply.Assistant.Discovery!.Concepts);
        var branch = await Good<Conversation>(await host.Client.PostAsJsonAsync($"/api/conversations/{conversation.Id}/branches",
            new BranchConversationRequest("Understand identifiers", MessageId: reply.Assistant.Id)));
        var branchMessage = Assert.Single((await host.Client.GetFromJsonAsync<ChatMessage[]>($"/api/conversations/{branch.Id}/messages"))!);
        Assert.Equal(reply.Assistant.Id, branchMessage.Discovery!.OriginMessageId);
        var first = await host.ActionAsync(branch.Id, branchMessage.Id, concept.Id, false);
        var repeat = await host.ActionAsync(conversation.Id, reply.Assistant.Id, concept.Id, false);
        Assert.False(first.Reused); Assert.True(repeat.Reused); Assert.Equal(first.FindingId, repeat.FindingId);
        Assert.Equal(branchMessage.Id, first.Message.Id); Assert.Equal(reply.Assistant.Id, repeat.Message.Id);
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        var note = Assert.Single(await db.Findings.ToListAsync()); Assert.Equal("note", note.Kind); Assert.Equal("low", note.Confidence);
        Assert.Contains("not an independently verified finding", note.Text); Assert.Contains(reply.Assistant.Id, note.Text);
        var source = Assert.Single(await db.Sources.ToListAsync()); Assert.Equal("conversation-web", source.Origin); Assert.Equal([source.Id], note.SourceIds);
        Assert.Empty(await db.Set<ResearchCampaign>().ToListAsync()); Assert.Empty(await db.Proposals.ToListAsync());
        Assert.Equal(1, await db.Nodes.CountAsync());
        var canonical = await db.Messages.SingleAsync(m => m.Id == reply.Assistant.Id);
        Assert.Equal(note.Id, canonical.Discovery!.Concepts[0].Saved!.FindingId);
        var receipt = await db.Messages.SingleAsync(m => m.ConversationId == branch.Id && m.Id != branchMessage.Id);
        Assert.Null(receipt.ReplyToMessageId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Investigate_queues_only_the_selected_concept_reusing_matching_topics_and_retries(bool hasExistingTopic)
    {
        using var host = new Host(); var (root, conversation) = await host.SetupAsync();
        var existing = hasExistingTopic ? await AtlasFactory.CreateAsync(host.Client, root, "Stable identifiers") : null;
        host.Engine.ChatHandler = (_, _) => Task.FromResult(new ChatOutput("An exploratory answer.", []) { Discovery = Discovery(null) });
        var reply = await host.SendAsync(conversation.Id, "What approaches might help?");
        var concept = Assert.Single(reply.Assistant.Discovery!.Concepts);
        var first = await host.ActionAsync(conversation.Id, reply.Assistant.Id, concept.Id, true);
        var repeated = await host.ActionAsync(conversation.Id, reply.Assistant.Id, concept.Id, true);
        Assert.False(first.Reused); Assert.True(repeated.Reused); Assert.Equal(first.TaskId, repeated.TaskId);
        Assert.Equal(first.CampaignId, repeated.CampaignId); Assert.NotEqual(root, first.NodeId);
        if (hasExistingTopic) Assert.Equal(existing, first.NodeId);
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Equal(2, await db.Nodes.CountAsync()); var campaign = Assert.Single(await db.Set<ResearchCampaign>().ToListAsync());
        Assert.Equal("researching", campaign.Phase); Assert.Equal(concept.Question, campaign.Objective);
        var area = Assert.Single(await db.Set<CampaignScope>().ToListAsync()); Assert.Equal("approved", area.Status);
        Assert.Equal(campaign.MaxTasks, area.MaxTasks); Assert.Equal(int.MaxValue, area.MaxTasks);
        var task = Assert.Single(await db.Set<CampaignTask>().ToListAsync()); Assert.Equal("queued", task.Status); Assert.Equal(concept.Question, task.Question);
        Assert.Empty(await db.Proposals.ToListAsync()); Assert.Empty(await db.Sources.ToListAsync()); Assert.Empty(await db.Findings.ToListAsync());
    }

    [Theory]
    [InlineData("needsExperiment", "queued")]
    [InlineData("running", "running")]
    [InlineData("paused", "paused")]
    public async Task Investigate_joins_the_existing_goal_without_changing_its_version_milestone_or_prior_approvals(string state, string expectedState)
    {
        using var host = new Host(); var (root, conversation) = await host.SetupAsync();
        var goalScope = await AtlasFactory.CreateAsync(host.Client, root, "Archive architecture");
        var started = await host.SendAsync(conversation.Id, "Research how a source archive can preserve identity and enforce scoped exports.");
        var campaignId = started.Assistant.ResearchAction!.ResultCampaignId!;
        string priorAreaId;
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
            var campaign = await db.Set<ResearchCampaign>().SingleAsync();
            campaign.Version = 3; campaign.Status = state; campaign.Phase = "synthesizing"; campaign.ScopeNodeId = goalScope;
            campaign.PrototypeBrief = "Current milestone: prove the export boundary after the identity trial.";
            campaign.Summary = "Identity passes; export isolation remains unresolved.";
            if (state == "running") campaign.LeaseId = "active-review";
            var prior = new CampaignScope { CampaignId = campaignId, ObjectiveVersion = 3, NodeId = goalScope,
                Title = "Identity trials", Question = "Do identifiers survive reorganization?", Status = "approved", MaxTasks = 3 };
            db.Add(prior); priorAreaId = prior.Id; await db.SaveChangesAsync();
        }
        host.Engine.ChatHandler = (_, _) => Task.FromResult(new ChatOutput("An approach worth investigating.", []) { Discovery = Discovery(null) });
        var reply = await host.SendAsync(conversation.Id, "Which mechanism could help next?");
        var concept = Assert.Single(reply.Assistant.Discovery!.Concepts);
        var first = await host.ActionAsync(conversation.Id, reply.Assistant.Id, concept.Id, true);
        var repeat = await host.ActionAsync(conversation.Id, reply.Assistant.Id, concept.Id, true);
        Assert.Equal(campaignId, first.CampaignId); Assert.True(repeat.Reused); Assert.Equal(first.TaskId, repeat.TaskId);
        using var verify = host.Services.CreateScope(); var saved = verify.ServiceProvider.GetRequiredService<AtlasDb>();
        var active = Assert.Single(await saved.Set<ResearchCampaign>().ToListAsync());
        Assert.Equal("Research how a source archive can preserve identity and enforce scoped exports.", active.Objective);
        Assert.Equal(3, active.Version); Assert.Equal(expectedState, active.Status);
        Assert.Equal("Current milestone: prove the export boundary after the identity trial.", active.PrototypeBrief);
        Assert.Equal("Identity passes; export isolation remains unresolved.", active.Summary);
        Assert.Equal("approved", (await saved.Set<CampaignScope>().SingleAsync(a => a.Id == priorAreaId)).Status);
        Assert.Equal(2, await saved.Set<CampaignScope>().CountAsync());
        var task = Assert.Single(await saved.Set<CampaignTask>().ToListAsync()); Assert.Equal(3, task.ObjectiveVersion);
        Assert.Equal(campaignId, task.CampaignId); Assert.Equal("queued", task.Status);
        Assert.Equal(goalScope, (await saved.Nodes.SingleAsync(n => n.Id == task.NodeId)).ParentId);
        if (state == "running") { Assert.Equal("active-review", active.LeaseId); Assert.Equal("synthesizing", active.Phase); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Investigate_rejects_ambiguous_or_outside_goal_work_without_creating_another_main_campaign(bool multipleGoals)
    {
        using var host = new Host(); var (root, conversation) = await host.SetupAsync();
        var goalScope = await AtlasFactory.CreateAsync(host.Client, root, "Identity research");
        var otherScope = await AtlasFactory.CreateAsync(host.Client, root, "Unrelated research");
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AtlasDb>(); var workspace = await db.Workspaces.SingleAsync();
            db.Add(new ResearchCampaign { WorkspaceId = workspace.Id, ConversationId = conversation.Id, ScopeNodeId = goalScope,
                Objective = "Preserve citation identity.", Provider = "demo", Model = "test" });
            if (multipleGoals) db.Add(new ResearchCampaign { WorkspaceId = workspace.Id, ConversationId = conversation.Id, ScopeNodeId = root,
                Objective = "Review independent evidence.", Provider = "demo", Model = "test" });
            await db.SaveChangesAsync();
        }
        host.Engine.ChatHandler = (_, _) => Task.FromResult(new ChatOutput("A separate direction.", []) { Discovery = Discovery(multipleGoals ? goalScope : otherScope) });
        var reply = await host.SendAsync(conversation.Id, "Explain this direction.");
        var error = await Assert.ThrowsAsync<AtlasProblem>(() => host.ActionAsync(conversation.Id, reply.Assistant.Id, reply.Assistant.Discovery!.Concepts[0].Id, true));
        Assert.Equal(409, error.Status); Assert.Contains(multipleGoals ? "more than one" : "outside", error.Message);
        using var verify = host.Services.CreateScope(); var dbVerify = verify.ServiceProvider.GetRequiredService<AtlasDb>();
        Assert.Equal(multipleGoals ? 2 : 1, await dbVerify.Set<ResearchCampaign>().CountAsync());
        Assert.Empty(await dbVerify.Set<CampaignTask>().ToListAsync()); Assert.Empty(await dbVerify.Set<CampaignScope>().ToListAsync());
        Assert.Equal(3, await dbVerify.Nodes.CountAsync());
    }

    [Fact]
    public async Task Discovery_retrieval_is_paged_and_scope_checked_and_does_not_become_saved_research()
    {
        using var host = new Host(); var (root, conversation) = await host.SetupAsync();
        host.Engine.ChatHandler = (_, _) => Task.FromResult(new ChatOutput("An exploratory answer.", []) { Discovery = Discovery(root, true) });
        var reply = await host.SendAsync(conversation.Id, "What approaches might help?");
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AtlasDb>();
        var workspace = await db.Workspaces.SingleAsync(); var reader = scope.ServiceProvider.GetRequiredService<KnowledgeReader>();
        var args = JsonSerializer.SerializeToElement(new { messageId = reply.Assistant.Id, section = "sources", offset = 0, limit = 1 });
        var session = new ReadOnlyKnowledgeSession((name, arguments, ct) => reader.ReadAsync(workspace.Id, [root], [root], name, arguments, ct, conversation.Id), _ => Task.CompletedTask);
        var text = await session.ExecuteAsync("get_chat_discovery", args, default);
        Assert.Contains("https://example.org/reference", text); Assert.Single(session.ConversationSources); Assert.Empty(session.AllowedSourceIds);
        Assert.Empty(await db.Sources.ToListAsync());
        await Assert.ThrowsAsync<AtlasProblem>(() => reader.ReadAsync(workspace.Id, [], [], "get_chat_discovery", args, default, conversation.Id));
        await Assert.ThrowsAsync<AtlasProblem>(() => reader.ReadAsync(workspace.Id, [root], [root], "get_chat_discovery", args, default, "another-conversation"));
    }

    [Fact]
    public void Restore_remaps_every_persisted_reference_and_rejects_unknown_entities()
    {
        var discovery = Discovery("topic", true) with
        {
            OriginConversationId = "conversation", OriginMessageId = "message",
            Concepts = [Discovery("topic", true).Concepts[0] with { SavedSourceIds = ["source"],
                Saved = new("topic", "finding", ["source"], DateTime.UtcNow),
                Investigation = new("campaign", "topic", "task", DateTime.UtcNow) }]
        };
        static Dictionary<string, string> Map(string key) => new() { [key] = "restored-" + key };
        var restored = DiscoveryPersistence.RemapForRestore(discovery, Map("topic"), Map("source"), Map("finding"), Map("conversation"), Map("message"), Map("campaign"), Map("task"))!;
        Assert.Equal("restored-conversation", restored.OriginConversationId); Assert.Equal("restored-message", restored.OriginMessageId);
        Assert.Equal("restored-topic", restored.Concepts[0].RelatedNodeId); Assert.Equal("restored-finding", restored.Concepts[0].Saved!.FindingId);
        Assert.Equal(["restored-source"], restored.Concepts[0].SavedSourceIds); Assert.Equal("restored-task", restored.Concepts[0].Investigation!.TaskId);
        Assert.Equal(discovery.Sources[0].Url, restored.Sources[0].Url); Assert.Equal(discovery.Concepts[0].Id, restored.Concepts[0].Id);
        Assert.Throws<AtlasProblem>(() => DiscoveryPersistence.RemapForRestore(discovery, Map("wrong"), Map("source"), Map("finding"), Map("conversation"), Map("message"), Map("campaign"), Map("task")));
    }

    private static ConversationDiscovery Discovery(string? node, bool web = false) => new()
    {
        Sources = web ? [new("web-source", "Public reference", "https://example.org/reference", "Assistant paraphrase: identifiers remain stable", DateTime.UtcNow)] : [],
        Concepts = [new("concept", "Stable identifiers", "Identifiers give a source a persistent reference.", "Which identifier rules preserve citations across reorganization?",
            "Preserves references when the research tree changes.", node, web ? ["web-source"] : [], [], web ? "webSupported" : "generalExplanation")],
        AnswerKind = web ? "webSupported" : "generalExplanation", Notices = ["Conversation orientation only."]
    };

    private sealed record Reply(ChatMessage User, ChatMessage Assistant);
    private sealed class DiscoveryComparer : IEqualityComparer<ConversationDiscovery>
    {
        public bool Equals(ConversationDiscovery? x, ConversationDiscovery? y) => JsonSerializer.Serialize(x) == JsonSerializer.Serialize(y);
        public int GetHashCode(ConversationDiscovery obj) => JsonSerializer.Serialize(obj).GetHashCode();
    }
    private static async Task<T> Good<T>(HttpResponseMessage response)
    { Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync()); return (await response.Content.ReadFromJsonAsync<T>())!; }

    private sealed class Host : IDisposable
    {
        private readonly AtlasFactory factory = new();
        private readonly WebApplicationFactory<Program> application;
        public HttpClient Client { get; }
        public IServiceProvider Services => application.Services;
        public RecordingEngine Engine => factory.Engine;
        public Host()
        {
            factory.Configuration["Memory:AutomaticSummaries"] = "false"; factory.Configuration["Memory:AutomaticCompaction"] = "false";
            application = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            {
                services.AddScoped<DiscoveryApplication>();
                foreach (var service in services.Where(s => s.ServiceType == typeof(IHostedService) && s.ImplementationType?.Assembly == typeof(AtlasApplication).Assembly && s.ImplementationType != typeof(Atlas.Api.Conversations.ConversationExecutionWorker)).ToArray()) services.Remove(service);
            }));
            Client = application.CreateClient();
        }
        public async Task<(string, Conversation)> SetupAsync()
        {
            var root = await factory.SetupAsync(Client);
            return (root, await Good<Conversation>(await Client.PostAsJsonAsync("/api/conversations", new CreateConversationRequest("Discovery", "ask", [root]))));
        }
        public Task<Reply> SendAsync(string id, string question) => SendCore(id, question);
        private async Task<Reply> SendCore(string id, string question) => await Good<Reply>(await Client.PostAsJsonAsync($"/api/conversations/{id}/messages", new MessageRequest(question, Unified: true)));
        public async Task<DiscoveryActionResult> ActionAsync(string conversation, string message, string concept, bool investigate)
        {
            using var scope = Services.CreateScope(); var service = scope.ServiceProvider.GetRequiredService<DiscoveryApplication>();
            return investigate ? await service.InvestigateAsync(conversation, message, concept, new(), default)
                : await service.SaveAsync(conversation, message, concept, new(), default);
        }
        public void Dispose() { Client.Dispose(); application.Dispose(); factory.Dispose(); }
    }
}
