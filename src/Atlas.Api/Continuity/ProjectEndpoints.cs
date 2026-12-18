using Atlas.Api.Integrations;

namespace Atlas.Api.Continuity;

public static class ProjectEndpoints
{
    public sealed record Create(string Name, string Root, bool Writable = false, bool AutoContinue = false, string? ClonePath = null);
    public sealed record Pause(bool Paused);

    public static void MapProjects(this WebApplication app)
    {
        var group = app.MapGroup("/api/projects");
        KnowledgeEndpoints.MapOwner(group);
        group.MapGet("", (ProjectRegistry projects, AgentApiHost host) =>
            new { Projects = projects.List(), AgentUrl = host.Url, host.Enabled, host.Error });
        group.MapPost("", async (Create input, ProjectRegistry projects, AgentApiHost host, CancellationToken ct) =>
        {
            await host.EnsureStartedAsync(ct);
            return projects.Create(input.Name, input.Root, host.Url, new(input.Writable, input.AutoContinue), input.ClonePath);
        });
        group.MapGet("/{id}/codex", (string id, ProjectRegistry projects, AgentApiHost host) =>
            projects.Codex(id, host.Url));
        group.MapPost("/{id}/codex/install", async (string id, ProjectRegistry projects, AgentApiHost host, CancellationToken ct) =>
        {
            await host.EnsureStartedAsync(ct);
            return projects.InstallCodex(id, host.Url);
        });
        group.MapPost("/{id}/codex/remove", (string id, ProjectRegistry projects) => projects.RemoveCodex(id));
        group.MapPost("/{id}/rotate", async (string id, ProjectRegistry projects, AgentApiHost host, CancellationToken ct) =>
        {
            await host.EnsureStartedAsync(ct);
            return projects.Rotate(id, host.Url);
        });
        group.MapPost("/{id}/pause", (string id, Pause input, ProjectRegistry projects) => projects.Pause(id, input.Paused));
        group.MapPost("/{id}/delete", (string id, ProjectRegistry projects) =>
        {
            projects.Delete(id);
            return new { Deleted = true };
        });
    }

    public static void MapProjectAdapter(this WebApplication app, ProjectRegistry projects)
    {
        var group = app.MapGroup("/agent/v1/project");
        HostEvents.MapHostEvents(group, projects);
        KnowledgeEndpoints.MapAgent(group, projects);
    }
}
