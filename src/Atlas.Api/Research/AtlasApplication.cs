using Atlas.Api.Data;
using Atlas.Api.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Atlas.Api.Research;

public record SetupRequest(string Name, string Instructions, bool SeedExample);
public record WorkspaceRequest(string Name, string Instructions);
public record CreateNodeRequest(string ParentId, string Title, string Question, bool RunResearch, string Category = "topic");
public record UpdateNodeRequest(string? Title = null, string? Question = null, string? Category = null, long? ExpectedVersion = null);
public record MessageRequest(string Content, bool IncludeRelated = false);
public record DecisionRequest(string Decision);

public sealed class AtlasApplication(AtlasDb db, WorkRuntime runtime, IResearchEngine engine,
    ContextBuilder contexts, BudgetService budgets, ResearchLimits limits, ProposalService proposals,
    WorkspaceScope selection, WorkspaceApplication workspaces, TreeEditor tree)
{
    public async Task<object> StateAsync(CancellationToken ct)
    {
        // The separate queries must share one writer boundary: a completed job must
        // never be paired with evidence read before its atomic completion commit.
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var workspace = await selection.OptionalAsync(ct, true);
            var workspaceId = workspace?.Id ?? "";
            var ids = db.Nodes.Where(n => n.WorkspaceId == workspaceId).Select(n => n.Id);
            return new
            {
                Workspace = workspace,
                Nodes = await db.Nodes.AsNoTracking().Where(n => n.WorkspaceId == workspaceId).Include(n => n.Findings).Include(n => n.Sources).OrderBy(n => n.CreatedAt).ToListAsync(ct),
                Proposals = await db.Proposals.AsNoTracking().Where(p => ids.Contains(p.ParentNodeId)).OrderBy(p => p.CreatedAt).ToListAsync(ct),
                Jobs = await db.Jobs.AsNoTracking().Where(j => ids.Contains(j.NodeId)).OrderByDescending(j => j.CreatedAt).Take(500).ToListAsync(ct),
                NodeRelations = await db.NodeRelations.AsNoTracking().Where(r => r.WorkspaceId == workspaceId).ToListAsync(ct),
                EvidenceLinks = await db.EvidenceLinks.AsNoTracking().Where(l => l.WorkspaceId == workspaceId).ToListAsync(ct),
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
            WorkspaceApplication.StageCreate(db, new(request.Name, request.Instructions, request.SeedExample));
            await db.SaveChangesAsync(ct);
        }
        finally { runtime.Writes.Release(); }
        return await StateAsync(ct);
    }

    public async Task<Workspace> UpdateWorkspaceAsync(WorkspaceRequest request, CancellationToken ct) =>
        await workspaces.RenameAsync((await selection.RequireAsync(ct)).Id, new(request.Name, request.Instructions), ct);

    public async Task<ResearchNode> CreateNodeAsync(CreateNodeRequest request, CancellationToken ct)
    {
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var parent = await RequireNodeAsync(request.ParentId, ct);
            await budgets.CheckNewNodeAsync(parent, ct);
            if (!TreeRules.Categories.Contains(request.Category)) throw AtlasProblem.Invalid("Unsupported topic category.");
            var node = NewNode(parent, request.Title, request.Question); node.Category = request.Category;
            (await selection.RequireAsync(ct)).StructureVersion++;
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
        var workspace = await selection.RequireAsync(ct);
        await tree.ApplyAsync(workspace.Id, new(request.ExpectedVersion ?? workspace.StructureVersion,
            [new("update", NodeId: id, Title: request.Title, Question: request.Question, Category: request.Category)], "Edit topic"), ct);
        return await RequireNodeAsync(id, ct);
    }

    public async Task<List<ChatMessage>> MessagesAsync(string id, CancellationToken ct)
    {
        await selection.RequireNodeAsync(id, ct, true);
        return await db.Messages.AsNoTracking().Where(m => m.NodeId == id).OrderBy(m => m.CreatedAt).ToListAsync(ct);
    }

    public async Task<object> ScopeAsync(string id, CancellationToken ct, bool includeRelated = false)
    {
        await RequireNodeAsync(id, ct);
        var scope = await contexts.BuildAsync(id, ct, includeRelated);
        return new { scope.NodeIds, scope.AncestorIds, scope.FindingCount, scope.SourceCount, scope.Truncated };
    }

    public async Task<object> ChatAsync(string id, MessageRequest request, CancellationToken ct)
    {
        var content = InputRules.Text(request.Content, "Message", 8000);
        // Bind a waiting chat to the provider/model selected when it was submitted.
        // Once an execution slot is held, provider configuration cannot change.
        var submittedProvider = engine.Info;
        RequireProvider(submittedProvider);
        var reservation = Guid.NewGuid().ToString();
        await runtime.Writes.WaitAsync(ct);
        try { var selected = await RequireNodeAsync(id, ct); runtime.ActiveChats[reservation] = selected.WorkspaceId; }
        finally { runtime.Writes.Release(); }
        var chatGate = runtime.ChatGate(id);
        var chatAcquired = false;
        try
        {
            await chatGate.WaitAsync(ct); chatAcquired = true;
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
                    workspace = await selection.RequireAsync(ct);
                    scope = await contexts.BuildAsync(id, ct, request.IncludeRelated);
                    var old = await db.Messages.AsNoTracking().Where(m => m.NodeId == id).OrderByDescending(m => m.CreatedAt).Take(16).ToListAsync(ct);
                    old.Reverse();
                    history = []; var remaining = 12000;
                    var allowedHistoryScopes = scope.NodeIds.ToHashSet();
                    foreach (var message in old.AsEnumerable().Reverse().Where(m => m.ScopeNodeIds.All(allowedHistoryScopes.Contains)))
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
        finally { if (chatAcquired) chatGate.Release(); runtime.ActiveChats.TryRemove(reservation, out _); }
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
        if (request.Decision is not ("approve" or "reject" or "defer" or "pending")) throw AtlasProblem.Invalid("Decision must be approve, reject, defer, or pending.");
        await runtime.Writes.WaitAsync(ct);
        try
        {
            var proposal = await db.Proposals.FindAsync([id], ct) ?? throw AtlasProblem.NotFound("Research proposal");
            await RequireNodeAsync(proposal.ParentNodeId, ct);
            if (proposal.Status == "approved")
            {
                if (request.Decision != "approve") throw AtlasProblem.Conflict("Approved proposals cannot be reversed. Cancel their research job instead.");
                var previousNode = await db.Nodes.Include(n => n.Findings).Include(n => n.Sources).FirstOrDefaultAsync(n => n.Id == proposal.NodeId, ct);
                var previousJob = await db.Jobs.Where(j => j.NodeId == proposal.NodeId).OrderBy(j => j.CreatedAt).FirstOrDefaultAsync(ct);
                return new { Proposal = proposal, Node = previousNode, Job = previousJob };
            }
            if (proposal.Status == "rejected" && request.Decision is not ("reject" or "pending"))
                throw AtlasProblem.Conflict("Return this rejected proposal to review before approving it.");
            ResearchNode? node = null; ResearchJob? job = null;
            if (request.Decision == "approve")
            {
                RequireProvider();
                var parent = await RequireNodeAsync(proposal.ParentNodeId, ct);
                await budgets.CheckNewNodeAsync(parent, ct);
                node = NewNode(parent, proposal.Title, proposal.Question);
                await budgets.CheckJobAsync(node, ct);
                db.Nodes.Add(node);
                (await selection.RequireAsync(ct)).StructureVersion++;
                job = Queue(node);
                proposal.NodeId = node.Id; proposal.Status = "approved";
            }
            else proposal.Status = request.Decision switch { "reject" => "rejected", "pending" => "pending", _ => "deferred" };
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
            await RequireNodeAsync(job.NodeId, ct);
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

    private Task<ResearchNode> RequireNodeAsync(string id, CancellationToken ct) => selection.RequireNodeAsync(id, ct);
    private void RequireProvider(EngineInfo? selection = null)
    {
        if (!(selection ?? engine.Info).Configured) throw new AtlasProblem(503, "Provider not connected", "Configure the selected model provider before starting. Demo mode is available without credentials.");
    }
    internal static ResearchNode NewNode(ResearchNode parent, string title, string question)
    {
        var node = new ResearchNode { WorkspaceId = parent.WorkspaceId, ParentId = parent.Id, Depth = parent.Depth + 1,
            Title = InputRules.Text(title, "Title", 160), Question = InputRules.Text(question, "Research question", 8000) };
        node.BudgetRootId = parent.Kind == "workspace" ? node.Id : parent.BudgetRootId;
        return node;
    }
    private ResearchJob Queue(ResearchNode node)
    {
        var job = new ResearchJob { NodeId = node.Id, Provider = engine.Info.Mode };
        db.Jobs.Add(job); node.Status = "queued"; node.UpdatedAt = DateTime.UtcNow;
        return job;
    }

    internal static void SeedExample(AtlasDb db, ResearchNode root)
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
