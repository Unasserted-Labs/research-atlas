using System.Reflection;

namespace Atlas.Api.Hosting;

public static class AtlasBuild
{
    // The SDK includes the source revision in informational versions when the
    // executable is built from git, including standalone release artifacts.
    public static string Version { get; } = typeof(AtlasBuild).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(AtlasBuild).Assembly.GetName().Version?.ToString() ?? "unknown";
    public const string AgentProtocol = "instance-routing-v1";
}
