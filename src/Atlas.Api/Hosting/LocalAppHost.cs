using System.Diagnostics;
using System.Net;
using System.Reflection;
using Microsoft.AspNetCore.StaticFiles;

namespace Atlas.Api.Hosting;

public sealed record LocalLaunchOptions(string[] FrameworkArguments, bool Standalone, bool Service, int Port, string? DataDirectory, bool ShowHelp, bool DesktopHost = false)
{
    public static LocalLaunchOptions Parse(string[] arguments)
    {
        var remaining = new List<string>(); var standalone = LocalAppHost.HasEmbeddedUi;
        var desktopHost = false; var service = false; var port = 5188; string? data = null; var help = false;
        for (var i = 0; i < arguments.Length; i++)
        {
            switch (arguments[i])
            {
                case "--service": case "--no-browser": service = true; standalone = true; break;
                case "--desktop-host": desktopHost = service = standalone = true; break;
                case "--standalone": standalone = true; break;
                case "--port":
                    if (++i >= arguments.Length || !int.TryParse(arguments[i], out port) || port is < 1 or > 65535)
                        throw new ArgumentException("--port requires a TCP port between 1 and 65535.");
                    standalone = true; break;
                case "--data-dir":
                    if (++i >= arguments.Length || string.IsNullOrWhiteSpace(arguments[i])) throw new ArgumentException("--data-dir requires a directory path.");
                    data = Path.GetFullPath(arguments[i]); standalone = true; break;
                case "--help": case "-h": help = true; break;
                default: remaining.Add(arguments[i]); break;
            }
        }
        return new(remaining.ToArray(), standalone, service, port, data, help, desktopHost);
    }
}

/// <summary>Packaged local hosting; Development uses the same API behind Vite.</summary>
public static class LocalAppHost
{
    private const string ResourcePrefix = "AtlasUi/";
    private static Assembly Assembly => typeof(LocalAppHost).Assembly;
    public static bool HasEmbeddedUi => Assembly.GetManifestResourceInfo(ResourcePrefix + "index.html") is not null;
    public const string Help = """
        ATLAS — Version control for project expertise

        Atlas                        Open the local UI in your browser.
        Atlas --service               Run without opening a browser.
        Atlas --port 5188             Choose the local UI port.
        Atlas --data-dir <directory>  Store private state under <directory>/expertise.
        Atlas --codex-hook            Process one supported Codex event from stdin.
        Atlas --project-mcp           Serve project expertise tools over stdio.

        Use Codex Desktop setup in ATLAS for project-scoped adapters.
        Manual adapters use ATLAS_AGENT_URL and ATLAS_PROJECT_TOKEN.
        The UI listens on 127.0.0.1. Connecting a project starts a separate local
        listener on port 5189 (override with Integrations__AgentPort).
        """;

    public static void ConfigureLocalHost(this WebApplicationBuilder builder, LocalLaunchOptions options)
    {
        if (!options.Standalone) return;
        if (options.DesktopHost)
        {
            if (!HasEmbeddedUi || !Console.IsInputRedirected || !Console.IsOutputRedirected)
                throw new ArgumentException("The desktop host requires the packaged UI and its launcher.");
            // The private stdout pipe carries one startup signal. Never forward backend logs to the UI.
            builder.Logging.ClearProviders();
        }
        if (options.DataDirectory is not null)
            builder.Configuration["Atlas:DataPath"] = options.DataDirectory;
        builder.Configuration["AllowedHosts"] = "localhost;127.0.0.1;[::1]";
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            // Configuration cannot add remote endpoints alongside the explicit loopback listener.
            kestrel.Configure(new ConfigurationBuilder().Build(), reloadOnChange: false);
            kestrel.Listen(IPAddress.Loopback, options.Port); kestrel.AddServerHeader = false;
        });
    }

    public static void BindDesktopLifetime(this WebApplication app)
    {
        // A response on a fixed HTTP port is not proof that our own server started.
        app.Lifetime.ApplicationStarted.Register(() => Console.WriteLine("ATLAS_DESKTOP_READY"));
        var lifetime = app.Lifetime;
        _ = Task.Run(() =>
        {
            // The OS closes the pipe even when the desktop process crashes.
            try { Console.ReadLine(); }
            catch (IOException) { }
            lifetime.StopApplication();
        });
    }

    public static void MapEmbeddedUi(this WebApplication app, LocalLaunchOptions options)
    {
        if (!HasEmbeddedUi) return;
        var resources = Assembly.GetManifestResourceNames().Where(n => n.StartsWith(ResourcePrefix, StringComparison.Ordinal))
            .ToDictionary(n => n[ResourcePrefix.Length..].Replace('\\', '/'), n => n, StringComparer.Ordinal);
        var contentTypes = new FileExtensionContentTypeProvider();
        app.MapFallback("/{**path}", async context =>
        {
            if (context.Request.Method is not ("GET" or "HEAD") || context.Request.Path.StartsWithSegments("/api") ||
                context.Request.Path.StartsWithSegments("/agent") || context.Request.Path.StartsWithSegments("/auth"))
            { context.Response.StatusCode = 404; return; }
            var path = (context.Request.Path.Value ?? "/").TrimStart('/');
            if (!resources.TryGetValue(path, out var resource))
            {
                if (path.Length != 0) { context.Response.StatusCode = 404; return; }
                resource = resources["index.html"]; path = "index.html";
            }
            context.Response.ContentType = contentTypes.TryGetContentType(path, out var type) ? type : "application/octet-stream";
            context.Response.Headers.CacheControl = path == "index.html" ? "no-store" : "public,max-age=31536000,immutable";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            await using var stream = Assembly.GetManifestResourceStream(resource)!;
            context.Response.ContentLength = stream.Length;
            if (context.Request.Method != "HEAD") await stream.CopyToAsync(context.Response.Body, context.RequestAborted);
        });
        if (options.Standalone && !options.Service)
            app.Lifetime.ApplicationStarted.Register(() =>
            {
                try { Process.Start(new ProcessStartInfo($"http://127.0.0.1:{options.Port}") { UseShellExecute = true }); }
                catch (Exception) { app.Logger.LogInformation("Open http://127.0.0.1:{Port} in your browser to use ATLAS.", options.Port); }
            });
    }
}
