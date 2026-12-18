using System.Net;
using System.Text.Json;

namespace Atlas.Api.Continuity;

internal static class Headless
{
    internal const string Help = """

        Run from a trusted checkout root for direct stdio access without either HTTP listener.
        Atlas init [--write] [--from <clone>]  Register this checkout. Default access is read-only.
        Atlas rotate                           Replace a lost credential without changing access.
        Atlas --local-mcp                      Use the configured ATLAS_PROJECT_TOKEN over stdio.

        All three accept --data-dir <absolute directory>. Use absolute paths for clones.
        init and rotate print private MCP configuration including a token. Never commit or log it.
        """;

    // HttpClient uses an in-process handler only. No listening socket or external requests.
    private const string Origin = "http://127.0.0.1";

    public static async Task<int> RunAsync(string[] args)
    {
        try
        {
            var command = args[0];
            string? data = null, clone = null;
            var write = false;
            for (int i = 1; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--data-dir" when data == null && i + 1 < args.Length && Path.IsPathFullyQualified(args[i + 1]):
                        data = Path.GetFullPath(args[++i]);
                        break;
                    case "--from" when command == "init" && clone == null && i + 1 < args.Length && Path.IsPathFullyQualified(args[i + 1]):
                        clone = args[++i];
                        break;
                    case "--write" when command == "init" && !write:
                        write = true;
                        break;
                    default:
                        throw AtlasProblem.Invalid(Help);
                }
            }

            // Never read settings or secrets from the project directory.
            var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
            if (data != null) config["Atlas:DataPath"] = data;
            if (command == "--local-mcp")
            {
                var token = Environment.GetEnvironmentVariable("ATLAS_PROJECT_TOKEN") ?? "";
                return await ProjectMcpHost.RunAsync(new ProjectTransport(Origin, token, new LocalHandler(config)));
            }

            var root = GitBinding.ValidateRoot(Environment.CurrentDirectory);
            if (data != null && (data.Equals(root, StringComparison.OrdinalIgnoreCase)
                || data.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
                throw AtlasProblem.Invalid("Keep the data directory outside the checkout.");
            using var settings = new AtlasData(config);
            var projects = new ProjectRegistry(settings);
            var setup = command == "init"
                ? projects.Create(Path.GetFileName(root), root, Origin, new(Writable: write), clone)
                : projects.Rotate(projects.List().SingleOrDefault(p => string.Equals(p.Root, root,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))?.Id
                    ?? throw AtlasProblem.NotFound("Checkout binding"), Origin);
            var program = Environment.ProcessPath!;
            var arguments = new List<string>();
            if (Path.GetFileNameWithoutExtension(program).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                arguments.Add(Path.GetFullPath(Environment.GetCommandLineArgs()[0]));
            arguments.AddRange(["--local-mcp", "--data-dir", Path.GetDirectoryName(settings.DataDirectory)!]);
            Console.Error.WriteLine("Private MCP configuration follows on stdout. Keep this token outside the checkout and logs.");
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                command = program, args = arguments, cwd = root, env = new { ATLAS_PROJECT_TOKEN = setup.Token }
            }));
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error is AtlasProblem or ArgumentException ? error.Message :
                "Could not open ATLAS data. Check the directory, permissions and any other running host.");
            return 1;
        }
    }

    // Reuse the exact agent operations, including permission checks and checkout validation.
    // Only the binding directory and immutable Git projections survive between calls.
    private sealed class LocalHandler(IConfiguration config) : HttpMessageHandler
    {
        private ProjectRegistry? registry;

        private async Task<AtlasData> Acquire(CancellationToken ct)
        {
            for (var attempt = 0; ; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                try { return new AtlasData(config); }
                catch (IOException) when (attempt < 40) { await Task.Delay(50, ct); }
                catch (IOException)
                {
                    throw AtlasProblem.Conflict("ATLAS data is busy. Close the UI or service using this directory and retry with the same key.");
                }
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            try
            {
                if (request.Method != HttpMethod.Post || request.Content == null ||
                    request.RequestUri?.AbsolutePath.Split('/') is not ["", "agent", "v1", "project", var operation] ||
                    !request.Headers.TryGetValues("X-Atlas-Checkout", out var checkout))
                    throw AtlasProblem.Unauthorized();
                var body = await request.Content.ReadAsByteArrayAsync(ct);
                if (body.Length > 512 * 1024) throw AtlasProblem.Invalid("Agent request exceeds 512 KiB.");
                var context = new DefaultHttpContext();
                context.Request.Headers.Authorization = request.Headers.Authorization?.ToString();
                context.Request.Headers["X-Atlas-Checkout"] = checkout.Single();

                using var lease = await Acquire(ct);
                var projects = registry ??= new ProjectRegistry(lease);
                var grant = projects.Authenticate(context);
                object result;
                if (operation == "contribute")
                    result = await KnowledgeEndpoints.Write(projects, grant,
                        JsonSerializer.Deserialize<CheckpointRequest>(body, LibraryText.Json)!, false, ct);
                else if (KnowledgeEndpoints.AgentReads.Contains(operation))
                    result = await KnowledgeEndpoints.Read(projects, grant, operation,
                        JsonSerializer.Deserialize<KnowledgeQuery>(body, LibraryText.Json)!, false, ct);
                else throw AtlasProblem.NotFound("Agent operation");
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(result) };
            }
            catch (AtlasProblem error)
            {
                return new((HttpStatusCode)error.Status) { Content = JsonContent.Create(new { detail = error.Message }) };
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { return new(HttpStatusCode.InternalServerError); }
        }
    }
}
