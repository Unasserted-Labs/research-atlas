namespace Atlas.Api.Continuity;

internal static class HostEvents
{
    public static void MapHostEvents(RouteGroupBuilder group, ProjectRegistry projects)
    {
        group.MapPost("/host", (HostEvent input, HttpContext context) =>
        {
            var project = (Project)context.Items[typeof(Project)]!;
            return projects.Access(project, (hooks, roots) =>
            {
                if (!GitBinding.Contains(project.Root, input.Cwd, roots)) throw AtlasProblem.Unauthorized();
                if (input.Kind == "edit" && !input.Replay)
                {
                    var paths = ChangePaths.Relative(project.Root, input.Cwd, input.Paths, roots);
                    if (paths.Length == 0) return new HostReply();
                    input = input with { Paths = paths };
                }
                return hooks.Apply(input, project);
            });
        });
    }
}
