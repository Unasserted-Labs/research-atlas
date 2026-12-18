using Atlas.Api.Integrations;

namespace Atlas.Api.Continuity;

internal static class KnowledgeEndpoints
{
    public sealed record ForkRequest(string Name, string Pin);
    public sealed record WorktreeRequest(string Root, string Branch, string Pin, bool Existing = false);
    internal static readonly string[] AgentReads = ["context", "search", "inspect", "history"];
    private static readonly string[] OwnerReads = ["open", "find", "read", "history"];

    private static string OwnerPin(Project p, KnowledgeRepository repo, string? requested)
    {
        var pin = requested ?? p.Pin;
        return pin is null or "latest" ? repo.Head(p.Branch) : repo.Resolve(pin);
    }

    internal static async Task<object> Read(ProjectRegistry projects, Project p, string operation, KnowledgeQuery input,
        bool owner, CancellationToken ct)
    {
        if (input.Limit is < 1 or > 50 || input.Offset < 0)
            throw AtlasProblem.Invalid("Use a non-negative offset and a limit from 1 to 50.");
        var git = operation is "open" or "read" or "context" or "inspect" ? await GitBinding.ReadAsync(p.Root, ct) : null;
        return projects.WithKnowledge<object>(p.Id, owner ? null : p, (project, hooks, repo, roots) =>
        {
            if (!owner) hooks.Session(input.Handle, project);
            var head = owner ? OwnerPin(project, repo, input.Pin)
                : repo.Resolve(input.Pin, project.Pin ?? repo.Head(project.Branch));
            if (!owner)
            {
                var result = repo.AgentPage(head, project, git, operation, input, roots);
                if (operation == "context") hooks.Fetched(input.Handle, project);
                return result;
            }
            if (operation == "open") return repo.Open(head, project, git!, hooks.Health(project));
            return operation == "history" ? repo.History(head, input) : repo.Search(head, input, operation == "read", project.Root, git?.Revision, roots);
        });
    }

    internal static async Task<CheckpointResult> Write(ProjectRegistry projects, Project p, CheckpointRequest input,
        bool owner, CancellationToken ct)
    {
        if (input.Changes?.Length > 32) throw AtlasProblem.Invalid("Send at most 32 changes.");
        var git = await GitBinding.ReadAsync(p.Root, ct);
        return projects.WithKnowledge(p.Id, owner ? null : p, (project, hooks, repo, _) =>
        {
            if (p != project) throw AtlasProblem.Conflict("Project binding changed. Refresh before writing.");
            if (project.Pin != null || !owner && !project.Writable)
                throw new AtlasProblem(403, "Read only", "This connection is pinned or read only.");
            // Linked worktrees share expertise history, never the idempotency scope of a local credential.
            var scope = FormattableString.Invariant($"{project.Id}/{project.GrantVersion}");
            var author = owner ? $"owner/{scope}" : scope + "/" + (hooks.Session(input.Handle, project) ?? "mcp");
            var result = repo.Commit(project.Branch, author, git, input);
            if (!owner) hooks.Cover(input.Handle, project, input.RetryKey, result.NoChange);
            return result;
        });
    }

    internal static void MapAgent(RouteGroupBuilder group, ProjectRegistry projects)
    {
        static Project Grant(HttpContext http) => (Project)http.Items[typeof(Project)]!;
        foreach (var name in AgentReads)
            group.MapPost("/" + name, (KnowledgeQuery input, HttpContext http, CancellationToken ct) =>
                Read(projects, Grant(http), name, input, false, ct));
        group.MapPost("/contribute", (CheckpointRequest input, HttpContext http, CancellationToken ct) =>
            Write(projects, Grant(http), input, false, ct));
    }

    internal static void MapOwner(RouteGroupBuilder group)
    {
        static Project Binding(ProjectRegistry projects, string id) =>
            projects.List().SingleOrDefault(p => p.Id == id) ?? throw AtlasProblem.NotFound("Project");
        foreach (var name in OwnerReads)
            group.MapPost("/{id}/" + name, (string id, KnowledgeQuery input, ProjectRegistry projects, CancellationToken ct) =>
                Read(projects, Binding(projects, id), name, input, true, ct));
        group.MapPost("/{id}/checkpoint", (string id, CheckpointRequest input, ProjectRegistry projects, CancellationToken ct) =>
            Write(projects, Binding(projects, id), input, true, ct));
        group.MapPost("/{id}/options", (string id, ProjectOptions input, ProjectRegistry projects) => projects.Configure(id, input));
        group.MapPost("/{id}/fork", (string id, ForkRequest input, ProjectRegistry projects) =>
            projects.WithKnowledge(id, null, (_, _, repo, _) =>
            {
                repo.Fork(input.Name, input.Pin);
                return new { Head = input.Pin };
            }));
        group.MapPost("/{id}/worktree", async (string id, WorktreeRequest input, ProjectRegistry projects, AgentApiHost host, CancellationToken ct) =>
        {
            await host.EnsureStartedAsync(ct);
            return await projects.WorktreeAsync(id, input.Root, input.Branch, input.Pin, input.Existing, host.Url, ct);
        });
    }
}
