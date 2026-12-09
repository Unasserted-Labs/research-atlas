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
        var matter = NewNode(root, "SorcerySandbox", "How can a 3D matter simulation support bonded structures, fracture, liquids, and heat at game-ready performance?");
        matter.Status = "complete"; matter.Summary = "Example workspace: a research map for a magic and matter simulation. These are illustrative notes, not findings from a live research run.";
        var structure = NewNode(matter, "Bonded voxel structures", "How could connected cells form rigid chunks and fracture along weakened bonds?");
        structure.Status = "complete"; structure.Summary = "Example hypothesis: represent a solid as cells joined by bonds; detached connected components become independent bodies. Validate this through research and experiments.";
        var fracture = NewNode(structure, "Fracture propagation", "How can stress concentrate at joints without causing the entire structure to crumble?");
        fracture.Status = "complete"; fracture.Summary = "Example research direction: distinguish loads that move a whole object from stresses that break its internal connections.";
        var lattice = NewNode(fracture, "Matter lattice", "What local neighborhood and bond representation supports stable, sparse simulation?");
        lattice.Summary = "Example open question: compare lattice adjacency with free-moving bonded clusters.";
        var fluids = NewNode(matter, "Fluids & pressure", "Which approximate fluid model can fill a volume and exert pressure on structures?");
        var performance = NewNode(matter, "Simulation performance", "How should inactive cells sleep and active neighborhoods be scheduled?");
        db.Nodes.AddRange(matter, structure, fracture, lattice, fluids, performance);
        var source = new Source
        {
            NodeId = structure.Id, Title = "Position Based Dynamics — example source pointer",
            Url = "https://matthias-research.github.io/pages/publications/posBasedDyn.pdf",
            Excerpt = "Illustrative source pointer supplied with the example workspace. Atlas has not retrieved or verified this paper. Start live research to gather evidence."
        };
        db.Sources.Add(source);
        db.Findings.Add(new Finding { NodeId = structure.Id, Text = "Example hypothesis, unverified: a connected component may be treated as one moving chunk until its bonds break.", Confidence = "low", SourceIds = [] });
        db.Proposals.AddRange(
            new Proposal { ParentNodeId = structure.Id, Title = "Thermal weakening", Question = "How should heat affect bond strength and melting without unstable material transitions?", Rationale = "Example proposal: connects structural integrity with magic-driven heating." },
            new Proposal { ParentNodeId = fluids.Id, Title = "Pressure neighborhoods", Question = "Which local pressure approximation is sufficient for pools, sealed chambers, and fluid-structure interaction?", Rationale = "Example proposal: compare a few bounded approximations before choosing a solver." },
            new Proposal { ParentNodeId = lattice.Id, Title = "Sparse neighborhood storage", Question = "Which sparse data layout avoids updating empty or sleeping cells?", Rationale = "Example proposal: investigate memory and scheduling beneath the lattice representation." });
    }
}
