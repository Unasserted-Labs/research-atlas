using Atlas.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Api.Research;

public record SetupRequest(string Name, string Instructions, bool SeedExample);
public record WorkspaceRequest(string Name, string Instructions);
public record CreateNodeRequest(string ParentId, string Title, string Question, bool RunResearch);
public record UpdateNodeRequest(string Title, string Question);
public record MessageRequest(string Content);
public record DecisionRequest(string Decision);

public sealed class AtlasApplication(AtlasDb db, WorkRuntime runtime, IResearchEngine engine,
    ContextBuilder contexts, BudgetService budgets, ResearchLimits limits, ProposalService proposals)
{
    public async Task<object> StateAsync(CancellationToken ct)
    {
        // The separate queries must share one writer boundary: a completed job must
        // never be paired with evidence read before its atomic completion commit.
        await runtime.Writes.WaitAsync(ct);
        try
        {
            return new
            {
                Workspace = await db.Workspaces.AsNoTracking().SingleOrDefaultAsync(ct),
                Nodes = await db.Nodes.AsNoTracking().Include(n => n.Findings).Include(n => n.Sources).OrderBy(n => n.CreatedAt).ToListAsync(ct),
                Proposals = await db.Proposals.AsNoTracking().OrderBy(p => p.CreatedAt).ToListAsync(ct),
                Jobs = await db.Jobs.AsNoTracking().OrderByDescending(j => j.CreatedAt).Take(500).ToListAsync(ct),
                Provider = engine.Info
            };
        }
        finally { runtime.Writes.Release(); }
    }

    public async Task<object> SetupAsync(SetupRequest request, CancellationToken ct)
    {
        await runtime.Writes.WaitAsync(ct);
        try
        {
            if (await db.Workspaces.AnyAsync(ct)) throw AtlasProblem.Conflict("This workspace is already set up.");
            var name = InputRules.Text(request.Name, "Workspace name", 120);
            var instructions = InputRules.Text(request.Instructions, "Instructions", 8000, false);
            var root = new ResearchNode { Title = name, Kind = "workspace", Question = "All research in this workspace", Summary = "Select any research topic to explore its findings and continue a scoped conversation." };
            db.Nodes.Add(root);
            db.Workspaces.Add(new() { RootNodeId = root.Id, Name = name, Instructions = instructions });
            if (request.SeedExample) SeedExample(root);
            await db.SaveChangesAsync(ct);
        }
        finally { runtime.Writes.Release(); }
        return await StateAsync(ct);
    }

    public async Task<Workspace> UpdateWorkspaceAsync(WorkspaceRequest request, CancellationToken ct)
    {
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var workspace = await db.Workspaces.SingleOrDefaultAsync(ct) ?? throw AtlasProblem.NotFound("Workspace");
            workspace.Name = InputRules.Text(request.Name, "Workspace name", 120);
            workspace.Instructions = InputRules.Text(request.Instructions, "Instructions", 8000, false);
            var root = await RequireNodeAsync(workspace.RootNodeId, ct);
            root.Title = workspace.Name; root.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            return workspace;
        }
        finally { runtime.Writes.Release(); }
    }

    public async Task<ResearchNode> CreateNodeAsync(CreateNodeRequest request, CancellationToken ct)
    {
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var parent = await RequireNodeAsync(request.ParentId, ct);
            await budgets.CheckNewNodeAsync(parent, ct);
            var node = NewNode(parent, request.Title, request.Question);
            if (request.RunResearch)
            {
                RequireProvider();
                await budgets.CheckJobAsync(node, ct);
                Queue(node);
            }
            db.Nodes.Add(node);
            await db.SaveChangesAsync(ct);
            return node;
        }
        finally { runtime.Writes.Release(); }
    }

    public async Task<ResearchNode> UpdateNodeAsync(string id, UpdateNodeRequest request, CancellationToken ct)
    {
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var node = await RequireNodeAsync(id, ct);
            if (node.Kind == "workspace") throw AtlasProblem.Invalid("Use workspace settings to edit the root.");
            if (node.Status is "queued" or "researching") throw AtlasProblem.Conflict("Wait for or cancel active research before changing its question.");
            node.Title = InputRules.Text(request.Title, "Title", 160);
            node.Question = InputRules.Text(request.Question, "Research question", 8000);
            node.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            return node;
        }
        finally { runtime.Writes.Release(); }
    }

    public async Task<List<ChatMessage>> MessagesAsync(string id, CancellationToken ct)
    {
        await RequireNodeAsync(id, ct);
        return await db.Messages.AsNoTracking().Where(m => m.NodeId == id).OrderBy(m => m.CreatedAt).ToListAsync(ct);
    }

    public async Task<object> ScopeAsync(string id, CancellationToken ct)
    {
        var scope = await contexts.BuildAsync(id, ct);
        return new { scope.NodeIds, scope.AncestorIds, scope.FindingCount, scope.SourceCount, scope.Truncated };
    }

    public async Task<object> ChatAsync(string id, MessageRequest request, CancellationToken ct)
    {
        var content = InputRules.Text(request.Content, "Message", 8000);
        // Bind a waiting chat to the provider/model selected when it was submitted.
        // Once an execution slot is held, provider configuration cannot change.
        var submittedProvider = engine.Info;
        RequireProvider(submittedProvider);
        var chatGate = runtime.ChatGate(id);
        await chatGate.WaitAsync(ct);
        try
        {
            await runtime.Executions.WaitAsync(ct);
            try
            {
                ChatMessage user;
                ScopeContext scope;
                Workspace workspace;
                List<ChatTurn> history;
                await runtime.Writes.WaitAsync(ct);
                try
                {
                    var activeProvider = engine.Info;
                    if (activeProvider.Mode != submittedProvider.Mode || activeProvider.Model != submittedProvider.Model)
                        throw AtlasProblem.Conflict("The provider or model changed while this message was waiting. Review the selected provider and send the message again.");
                    RequireProvider(activeProvider);
                    var node = await RequireNodeAsync(id, ct);
                    workspace = await db.Workspaces.SingleAsync(ct);
                    scope = await contexts.BuildAsync(id, ct);
                    var old = await db.Messages.AsNoTracking().Where(m => m.NodeId == id).OrderByDescending(m => m.CreatedAt).Take(16).ToListAsync(ct);
                    old.Reverse();
                    history = []; var remaining = 12000;
                    foreach (var message in old.AsEnumerable().Reverse())
                    {
                        if (message.Content.Length > remaining) break;
                        history.Insert(0, new(message.Role, message.Content)); remaining -= message.Content.Length;
                    }
                    await budgets.ReserveCallAsync(node, "chat", ct);
                    user = new() { NodeId = id, Content = content, ScopeNodeIds = scope.NodeIds };
                    db.Messages.Add(user);
                    await db.SaveChangesAsync(ct);
                }
                finally { runtime.Writes.Release(); }
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(limits.TimeoutSeconds));
                ChatOutput response;
                try
                {
                    response = await engine.ChatAsync(new(content, workspace.Instructions, scope.Text, history), timeout.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                { throw new AtlasProblem(504, "Response timed out", "The model did not respond within the configured time budget. Your message was saved; no automatic retry was made."); }
                catch (Exception ex) when (ex is not AtlasProblem && ex is not OperationCanceledException)
                { throw new AtlasProblem(502, "Model unavailable", "The provider could not finish this response. Check provider settings and server logs. Your message was saved; no automatic retry was made."); }
                var reply = InputRules.Text(response.Content, "Assistant response", 64000);
                var allowed = scope.AllowedSourceIds.ToHashSet();
                var assistant = new ChatMessage
                {
                    NodeId = id, Role = "assistant", Content = reply, ScopeNodeIds = scope.NodeIds,
                    Citations = (response.CitedSourceIds ?? []).Where(allowed.Contains).Distinct().ToArray()
                };
                await runtime.Writes.WaitAsync(ct);
                try
                {
                    var selectedNode = await RequireNodeAsync(id, ct);
                    await proposals.AppendPendingAsync(selectedNode, response.Proposals, ct);
                    db.Messages.Add(assistant);
                    // The reply and its proposals are saved together. A chat can propose
                    // research, but only an explicit approval may create a node/job.
                    await db.SaveChangesAsync(ct);
                }
                finally { runtime.Writes.Release(); }
                return new { User = user, Assistant = assistant };
            }
            finally { runtime.Executions.Release(); }
        }
        finally { chatGate.Release(); }
    }

    public async Task<ResearchJob> StartResearchAsync(string id, CancellationToken ct)
    {
        RequireProvider();
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var node = await RequireNodeAsync(id, ct);
            await budgets.CheckJobAsync(node, ct);
            var job = Queue(node);
            await db.SaveChangesAsync(ct);
            return job;
        }
        finally { runtime.Writes.Release(); }
    }

    public async Task<object> DecideAsync(string id, DecisionRequest request, CancellationToken ct)
    {
        if (request.Decision is not ("approve" or "reject" or "defer")) throw AtlasProblem.Invalid("Decision must be approve, reject, or defer.");
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var proposal = await db.Proposals.FindAsync([id], ct) ?? throw AtlasProblem.NotFound("Research proposal");
            if (proposal.Status == "approved")
            {
                if (request.Decision != "approve") throw AtlasProblem.Conflict("Approved proposals cannot be reversed. Cancel their research job instead.");
                var previousNode = await db.Nodes.Include(n => n.Findings).Include(n => n.Sources).FirstOrDefaultAsync(n => n.Id == proposal.NodeId, ct);
                var previousJob = await db.Jobs.Where(j => j.NodeId == proposal.NodeId).OrderBy(j => j.CreatedAt).FirstOrDefaultAsync(ct);
                return new { Proposal = proposal, Node = previousNode, Job = previousJob };
            }
            if (proposal.Status == "rejected")
            {
                if (request.Decision != "reject") throw AtlasProblem.Conflict("This proposal was rejected. Create a topic manually if you want to revisit it.");
                return new { Proposal = proposal, Node = (ResearchNode?)null, Job = (ResearchJob?)null };
            }
            ResearchNode? node = null; ResearchJob? job = null;
            if (request.Decision == "approve")
            {
                RequireProvider();
                var parent = await RequireNodeAsync(proposal.ParentNodeId, ct);
                await budgets.CheckNewNodeAsync(parent, ct);
                node = NewNode(parent, proposal.Title, proposal.Question);
                await budgets.CheckJobAsync(node, ct);
                db.Nodes.Add(node);
                job = Queue(node);
                proposal.NodeId = node.Id; proposal.Status = "approved";
            }
            else proposal.Status = request.Decision == "reject" ? "rejected" : "deferred";
            // One SaveChanges transaction commits the decision, node, and queued job atomically.
            await db.SaveChangesAsync(ct);
            return new { Proposal = proposal, Node = node, Job = job };
        }
        finally { runtime.Writes.Release(); }
    }

    public async Task<ResearchJob> CancelAsync(string id, CancellationToken ct)
    {
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var job = await db.Jobs.FindAsync([id], ct) ?? throw AtlasProblem.NotFound("Research job");
            if (job.Status is "queued" or "running")
            {
                job.Status = "cancelled"; job.CompletedAt = DateTime.UtcNow;
                var node = await RequireNodeAsync(job.NodeId, ct);
                node.Status = string.IsNullOrWhiteSpace(node.Summary) ? "idle" : "complete";
                node.UpdatedAt = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
                if (runtime.Running.TryGetValue(id, out var running)) running.Cancel();
            }
            return job;
        }
        finally { runtime.Writes.Release(); }
    }

    public async Task<object> ExportAsync(CancellationToken ct) => new
    {
        FormatVersion = 1, ExportedAt = DateTime.UtcNow, State = await StateAsync(ct),
        Messages = await db.Messages.AsNoTracking().OrderBy(m => m.CreatedAt).ToListAsync(ct),
        Imports = (await db.Imports.AsNoTracking().OrderBy(i => i.CreatedAt).ToListAsync(ct)).Select(i => new
        {
            Detail = Atlas.Api.Ingestion.ImportRules.Detail(i), i.Markdown, i.ContentHash, i.Attempt
        }).ToArray()
    };

    private Task<ResearchNode> RequireNodeAsync(string id, CancellationToken ct) => GetNodeAsync(id, ct);
    private async Task<ResearchNode> GetNodeAsync(string id, CancellationToken ct) =>
        await db.Nodes.FirstOrDefaultAsync(n => n.Id == id, ct) ?? throw AtlasProblem.NotFound("Research topic");
    private void RequireProvider(EngineInfo? selection = null)
    {
        if (!(selection ?? engine.Info).Configured) throw new AtlasProblem(503, "Provider not connected", "Configure the selected model provider before starting. Demo mode is available without credentials.");
    }
    private static ResearchNode NewNode(ResearchNode parent, string title, string question) => new()
    {
        ParentId = parent.Id, Depth = parent.Depth + 1,
        Title = InputRules.Text(title, "Title", 160), Question = InputRules.Text(question, "Research question", 8000)
    };
    private ResearchJob Queue(ResearchNode node)
    {
        var job = new ResearchJob { NodeId = node.Id, Provider = engine.Info.Mode };
        db.Jobs.Add(job); node.Status = "queued"; node.UpdatedAt = DateTime.UtcNow;
        return job;
    }

    private void SeedExample(ResearchNode root)
    {
        var agents = NewNode(root, "Agentic Research Systems", "How can AI agents help researchers investigate complex questions while keeping evidence and decisions traceable?");
        agents.Status = "complete"; agents.Summary = "Example workspace: a research map for agent-assisted investigation. These are illustrative notes, not findings from a live research run.";
        var orchestration = NewNode(agents, "Research orchestration", "How can complex research questions be divided into focused, reviewable investigations?");
        orchestration.Status = "complete"; orchestration.Summary = "Example hypothesis: decompose a broad question into bounded tasks with explicit objectives and review checkpoints. Validate this through research and experiments.";
        var investigation = NewNode(orchestration, "Recursive investigation", "How should an agent identify gaps and propose follow-up questions without expanding scope unnecessarily?");
        investigation.Status = "complete"; investigation.Summary = "Example research direction: separate proposed follow-ups from approved investigations and preserve the reasoning behind each decision.";
        var context = NewNode(investigation, "Context management", "What information should an agent carry forward between related investigations?");
        context.Summary = "Example open question: compare scoped evidence summaries with retrieval of original sources.";
        var evidence = NewNode(agents, "Evidence quality", "How can a research system distinguish sourced claims, hypotheses, and unresolved contradictions?");
        var performance = NewNode(agents, "Research performance", "How should independent investigations share bounded time, context, and model-call budgets?");
        db.Nodes.AddRange(agents, orchestration, investigation, context, evidence, performance);
        var source = new Source
        {
            NodeId = orchestration.Id, Title = "ReAct: Synergizing Reasoning and Acting in Language Models — example source pointer",
            Url = "https://arxiv.org/abs/2210.03629",
            Excerpt = "Illustrative source pointer supplied with the example workspace. Atlas has not retrieved or verified this paper. Start live research to gather evidence."
        };
        db.Sources.Add(source);
        db.Findings.Add(new Finding { NodeId = orchestration.Id, Text = "Example hypothesis, unverified: explicit task boundaries and review checkpoints may help maintain focus during iterative research.", Confidence = "low", SourceIds = [] });
        db.Proposals.AddRange(
            new Proposal { ParentNodeId = orchestration.Id, Title = "Human approval boundaries", Question = "Which research actions should require explicit human approval?", Rationale = "Example proposal: compare review checkpoints before automated exploration." },
            new Proposal { ParentNodeId = evidence.Id, Title = "Source provenance", Question = "How should retrieved evidence be distinguished from unverified source pointers?", Rationale = "Example proposal: investigate traceability and evidence quality." },
            new Proposal { ParentNodeId = context.Id, Title = "Scoped context retrieval", Question = "Which context-selection strategy preserves relevant evidence within a bounded prompt?", Rationale = "Example proposal: compare retrieval and summarization strategies." });
    }
}
