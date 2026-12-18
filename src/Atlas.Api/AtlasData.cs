namespace Atlas.Api;

/// <summary>Private state shared by local checkouts. Only one host may write the binding registry.</summary>
public sealed class AtlasData : IDisposable
{
    private readonly FileStream lease;
    public string DataDirectory { get; }

    internal static string Location(IConfiguration configuration)
    {
        var parent = configuration["Atlas:DataPath"]
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ATLAS");
        return Path.GetFullPath(Path.Combine(parent, "expertise"));
    }

    public AtlasData(IConfiguration configuration)
    {
        DataDirectory = Location(configuration);
        Directory.CreateDirectory(DataDirectory);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(DataDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            lease = File.Open(Path.Combine(DataDirectory, "host.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException e)
        {
            throw new IOException("ATLAS could not lock its data directory. Close any other host using it or choose a different --data-dir.", e);
        }
    }

    public void Dispose() => lease.Dispose();

    internal static void WritePrivate(string path, string content)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var file = new FileStream(temporary, options))
            {
                using var writer = new StreamWriter(file);
                writer.Write(content);
                writer.Flush();
                file.Flush(true);
            }
            File.Move(temporary, path, true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
