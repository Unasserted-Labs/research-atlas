using Atlas.Api;
using Atlas.Api.Continuity;
using Atlas.Api.Hosting;
using Atlas.Api.Integrations;

if (args is ["init" or "rotate" or "--local-mcp", ..])
{
    Environment.ExitCode = await Headless.RunAsync(args);
    return;
}
if (args is ["--codex-hook"] or ["--codex-hook", "--session", _])
{
    Environment.ExitCode = await CodexAdapter.RunAsync(args.Length == 3 ? args[2] : null);
    return;
}
if (args is ["--project-mcp"] or ["--project-mcp", "--session", _])
{
    Environment.ExitCode = await ProjectMcpHost.RunAsync(args.Length == 3 ? new ProjectTransport(args[2]) : null);
    return;
}
var launch = LocalLaunchOptions.Parse(args);
if (launch.ShowHelp) { Console.WriteLine(LocalAppHost.Help); Console.WriteLine(Headless.Help); return; }
var builder = WebApplication.CreateBuilder(launch.FrameworkArguments);
builder.ConfigureLocalHost(launch);
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 512 * 1024);
builder.Services.AddSingleton<AtlasData>();
builder.Services.AddSingleton<ProjectRegistry>();
builder.Services.AddSingleton<AgentApiHost>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<AgentApiHost>());

var app = builder.Build();
if (launch.DesktopHost) app.BindDesktopLifetime();
app.Use(async (context, next) =>
{
    try
    {
        if (context.Connection.RemoteIpAddress is { } ip && !System.Net.IPAddress.IsLoopback(ip))
            throw new AtlasProblem(403, "Local access required", "ATLAS only accepts local requests.");
        if (context.Request.Path.StartsWithSegments("/api")) context.Response.Headers.CacheControl = "no-store";
        if (context.Request.Headers.ContainsKey("Authorization"))
            throw new AtlasProblem(403, "Agent authorization denied", "Use the separate agent listener.");
        if (context.Request.Path.StartsWithSegments("/api") && context.Request.Method is not ("GET" or "HEAD" or "OPTIONS"))
        {
            var contentType = context.Request.ContentType?.Split(';')[0].Trim();
            if (!string.Equals(contentType, "application/json", StringComparison.OrdinalIgnoreCase))
                throw new AtlasProblem(415, "JSON required", "Send mutations with Content-Type: application/json.");
            var origin = context.Request.Headers.Origin.ToString();
            var self = $"{context.Request.Scheme}://{context.Request.Host}";
            var allowed = app.Configuration.GetSection("Security:AllowedOrigins").Get<string[]>() ?? [];
            if ((!string.IsNullOrEmpty(origin) && origin != self && !allowed.Contains(origin, StringComparer.OrdinalIgnoreCase)) || context.Request.Headers["Sec-Fetch-Site"] == "cross-site")
                throw new AtlasProblem(403, "Origin rejected", "ATLAS only accepts changes from its configured UI origin.");
        }
        await next();
    }
    catch (AtlasProblem error)
    {
        if (!context.Response.HasStarted)
            await Results.Problem(statusCode: error.Status, title: error.Title, detail: error.Message).ExecuteAsync(context);
    }
    catch (BadHttpRequestException error)
    {
        if (!context.Response.HasStarted)
            await Results.Problem(statusCode: error.StatusCode, title: "Invalid request", detail: "The request body or parameters are invalid.").ExecuteAsync(context);
    }
    catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
    catch (Exception error)
    {
        app.Logger.LogError("Request failed with {ExceptionType}. Details suppressed to keep project data out of logs.", error.GetType().Name);
        if (!context.Response.HasStarted)
            await Results.Problem(statusCode: 500, title: "Request failed", detail: "The application could not complete this request. Check the server configuration and try again.").ExecuteAsync(context);
    }
});

app.MapGet("/health", () => Results.Ok());
app.MapProjects();
app.MapEmbeddedUi(launch);
await app.RunAsync();

public partial class Program { }
