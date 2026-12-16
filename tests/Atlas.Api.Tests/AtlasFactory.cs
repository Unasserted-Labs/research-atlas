using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Atlas.Api.Tests;

public sealed class AtlasFactory(string? directory = null) : WebApplicationFactory<Program>
{
    public string Root { get; } = directory ?? Path.Combine(Path.GetTempPath(), "atlas-" + Guid.NewGuid());

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.UseSetting("Atlas:DataPath", Root);
        builder.UseSetting("Integrations:AgentPort", "0");
    }

    internal static void RemoveFixture(string path)
    {
        if (!Directory.Exists(path)) return;
        // Git creates read-only loose objects. Windows refuses to delete them otherwise.
        if (OperatingSystem.IsWindows())
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(path, true);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (directory is null) RemoveFixture(Root);
    }
}
