using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Atlas.Api.Continuity;

/// <summary>Only the path to this short-lived, local credential appears in the project config.</summary>
internal sealed record CodexSession(string Url, string Token)
{
    internal const string FileName = "codex-session.json";

    internal static CodexSession Read(string path)
    {
        try
        {
            if (Path.IsPathFullyQualified(path) && Path.GetFileName(path) == FileName &&
                new FileInfo(path) is { LinkTarget: null, Length: > 0 and < 2048 } &&
                JsonSerializer.Deserialize<CodexSession>(File.ReadAllText(path)) is { Url: not null, Token: not null } session)
                return session;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException or NotSupportedException) { }
        throw new ArgumentException("Start ATLAS and check this project's Codex Desktop setup.");
    }

    // A thread can outlive the desktop service. Resolve the current port and credential for each call.
    internal sealed class Handler(string path) : HttpClientHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            try
            {
                var session = Read(path);
                var origin = ProjectTransport.Validate(session.Url, session.Token);
                request.RequestUri = new Uri(origin, request.RequestUri!.AbsolutePath);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.Token);
                return base.SendAsync(request, ct);
            }
            catch (ArgumentException e) { throw new HttpRequestException("ATLAS is unavailable.", e); }
        }
    }
}

/// <summary>Render only project-level MCP and hook declarations. Codex owns trust and approval.</summary>
internal static class CodexConnection
{
    private static string Toml(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    internal static string Render(string sessionPath)
    {
        var executable = Environment.ProcessPath ?? throw AtlasProblem.Invalid("Cannot find the ATLAS executable.");
        var prefix = Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            ? new[] { Path.GetFullPath(Environment.GetCommandLineArgs()[0]) } : Array.Empty<string>();
        return Render(executable, prefix, sessionPath, OperatingSystem.IsWindows());
    }

    internal static string Render(string executable, string[] prefix, string sessionPath, bool windows)
    {
        string[] hook = [executable, ..prefix, "--codex-hook", "--session", sessionPath];
        if (hook.Any(s => s.Any(char.IsControl) || windows && s.IndexOfAny(['"', '$', '`', '%', '!', '‘', '’', '‚', '‛', '“', '”', '„', '‟']) >= 0))
            throw AtlasProblem.Invalid("Choose a simpler ATLAS installation and data path for Codex commands.");
        // Quote each argument independently. Never interpolate project names, project paths or credentials into shell commands.
        var command = windows
            ? "powershell.exe -NoLogo -NoProfile -NonInteractive -Command \"& " +
                string.Join(" ", hook.Select(s => "'" + s.Replace("'", "''") + "'")) + "\""
            : string.Join(" ", hook.Select(s => "'" + s.Replace("'", "'\\''") + "'"));
        string[] args = [..prefix, "--project-mcp", "--session", sessionPath];
        var body = new StringBuilder("[mcp_servers.atlas_project]\ncommand = ").Append(Toml(executable))
            .Append("\nargs = [").AppendJoin(", ", args.Select(Toml)).Append(']');
        // No forced cwd. Let Codex launch in the active folder so nested projects retain separate grants.
        foreach (var name in new[] { "SessionStart", "UserPromptSubmit", "PostToolUse", "Stop", "Interrupt" })
        {
            body.Append("\n\n[[hooks.").Append(name).Append("]]");
            if (name == "PostToolUse") body.Append("\nmatcher = \"^apply_patch$\"");
            body.Append("\n[[hooks.").Append(name).Append(".hooks]]\ntype = \"command\"\ncommand = ")
                .Append(Toml(command)).Append("\ntimeout = ").Append(name == "Interrupt" ? 3 : 6);
        }
        return body.ToString();
    }
}
