using System.Diagnostics;

namespace Atlas.Api.Continuity;

/// <summary>Packaged builds only run the Git shipped alongside the service, never a project-local executable.</summary>
internal static class GitRuntime
{
#if ATLAS_PACKAGED
    private static readonly string Root = Path.Join(AppContext.BaseDirectory, "atlas-git");
    private static readonly bool Windows = OperatingSystem.IsWindows();
    private static readonly string Prefix = Windows ? Path.Join(Root, "ucrt64") : Root;
    internal static string Executable => Windows ? Path.Join(Root, "cmd", "git.exe") : Path.Join(Root, "bin", "git");
    internal const string Unavailable = "The bundled Git runtime could not start. Extract the full ATLAS package including atlas-git.";
#else
    internal static string Executable => "git";
    internal const string Unavailable = "Source builds require Git on PATH. The packaged app includes Git.";
#endif

    internal static void Configure(ProcessStartInfo info)
    {
#if ATLAS_PACKAGED
        var helpers = Path.Join(Prefix, "libexec", "git-core");
        var paths = new List<string> { Path.GetDirectoryName(Executable)!, helpers, Path.Join(Prefix, "bin") };
        if (Windows)
        {
            paths.Add(Path.Join(Root, "usr", "bin"));
            paths.Add(Path.Join(Prefix, "usr", "bin"));
            paths.Add(Environment.SystemDirectory);
        }
        else info.Environment["PREFIX"] = Root;
        // Child process only. No registry, persisted PATH, or Git configuration changes.
        info.Environment["PATH"] = string.Join(Path.PathSeparator, paths.Distinct());
        info.Environment["GIT_EXEC_PATH"] = helpers;
        info.Environment["GIT_TEMPLATE_DIR"] = Path.Join(Prefix, "share", "git-core", "templates");
#endif
    }
}
