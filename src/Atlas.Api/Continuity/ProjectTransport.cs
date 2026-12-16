using System.Net;
using System.Net.Http.Headers;

namespace Atlas.Api.Continuity;

/// <summary>Loopback-only transport scoped to one approved project.</summary>
public class ProjectTransport : IDisposable
{
    internal HttpClient Client { get; }

    public ProjectTransport(string url, string token, HttpMessageHandler? handler = null)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var address) || address.Scheme != "http" ||
            !IPAddress.TryParse(address.Host.Trim('[', ']'), out var ip) || !IPAddress.IsLoopback(ip) ||
            address.AbsolutePath != "/" || address.Query.Length != 0 || address.Fragment.Length != 0 || address.UserInfo.Length != 0)
            throw new ArgumentException("ATLAS_AGENT_URL must be an HTTP loopback IP origin.");
        const string prefix = ProjectRegistry.Prefix;
        if (!token.StartsWith(prefix, StringComparison.Ordinal) || token.Length != prefix.Length + 43 ||
            token.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
            throw new ArgumentException("Set ATLAS_PROJECT_TOKEN to the project token from ATLAS.");
        Client = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false })
        {
            BaseAddress = address, Timeout = TimeSpan.FromSeconds(20), MaxResponseContentBufferSize = 1024 * 1024
        };
        Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    internal static ProjectTransport FromEnvironment() => new(Environment.GetEnvironmentVariable("ATLAS_AGENT_URL") ?? "",
        Environment.GetEnvironmentVariable("ATLAS_PROJECT_TOKEN") ?? "");

    internal static bool ValidHandle(string? value) => value is { Length: 32 } && value.All(char.IsAsciiHexDigitLower);

    public void Dispose() => Client.Dispose();
}
