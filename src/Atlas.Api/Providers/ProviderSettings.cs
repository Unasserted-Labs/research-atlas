using System.Text.Json;

namespace Atlas.Api.Providers;

public sealed record ProviderSelection(string Mode, string Model, string? PauseReason = null);
public sealed record ProviderModel(string Id, string Label);
public sealed record ProviderConfigurationRequest(string Mode, string? Model);
public sealed record SignInRequest(bool NewAccount = false);

public sealed class ProviderException(string message, int statusCode = 502) : Atlas.Api.Research.AtlasProblem(statusCode, "Model provider", message)
{
    public int StatusCode { get; } = statusCode;
}

/// <summary>Non-secret preferences are independent of the research database and credential vault.</summary>
public sealed class ProviderSettings
{
    private readonly object _sync = new();
    private readonly string _path;
    private ProviderSelection _current;

    public ProviderSettings(IConfiguration configuration)
    {
        DataDirectory = Path.GetFullPath(configuration["Research:DataPath"]
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ResearchAtlas"));
        Directory.CreateDirectory(DataDirectory);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(DataDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        _path = Path.Combine(DataDirectory, "provider-settings.json");
        _current = new(configuration["Research:Provider"] ?? "demo", configuration["Research:Model"] ?? "gpt-6.1-sol");
        if (File.Exists(_path))
        {
            _current = JsonSerializer.Deserialize<ProviderSelection>(File.ReadAllText(_path))
                ?? throw new InvalidDataException("Provider preferences could not be read.");
        }
        Validate(_current);
    }

    public string DataDirectory { get; }
    public ProviderSelection Current { get { lock (_sync) return _current; } }

    public ProviderSelection Update(string mode, string? model)
    {
        lock (_sync)
        {
            if (string.IsNullOrWhiteSpace(mode)) throw new ProviderException("Choose a model provider.", 400);
            var next = new ProviderSelection(mode.Trim().ToLowerInvariant(), string.IsNullOrWhiteSpace(model) ? _current.Model : model.Trim());
            Validate(next);
            WritePrivate(_path, JsonSerializer.Serialize(next));
            _current = next;
            return next;
        }
    }

    public void ResumeChatGpt()
    {
        lock (_sync)
        {
            if (_current.Mode != "chatgpt") return;
            _current = _current with { PauseReason = null };
            WritePrivate(_path, JsonSerializer.Serialize(_current));
        }
    }

    public void Pause(ProviderSelection failedSelection, string reason)
    {
        lock (_sync)
        {
            if (_current.Mode != failedSelection.Mode || _current.Model != failedSelection.Model) return;
            _current = _current with { PauseReason = reason };
            WritePrivate(_path, JsonSerializer.Serialize(_current));
        }
    }

    private static void Validate(ProviderSelection selection)
    {
        if (selection.Mode is not ("demo" or "openai" or "chatgpt"))
            throw new ProviderException("Choose demo, openai, or chatgpt as the provider.", 400);
        if (string.IsNullOrWhiteSpace(selection.Model) || selection.Model.Length > 150 || selection.Model.Any(char.IsControl))
            throw new ProviderException("Enter a valid model identifier or choose one from the account's model list.", 400);
    }

    internal static void WritePrivate(string path, string content)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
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
