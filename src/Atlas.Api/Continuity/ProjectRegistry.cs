using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Atlas.Api.Continuity;

public sealed record Project(string Id, string Name, string Root, bool Paused, DateTime Created, int GrantVersion = 1,
    bool Writable = false, bool AutoContinue = false, string Branch = "main",
    string? Pin = null, string? RepositoryId = null);
public sealed record ProjectOptions(bool Writable = false, bool AutoContinue = false,
    string Branch = "main", string? Pin = null);
public sealed record ProjectSetup(Project Project, string Token, string AgentUrl);

/// <summary>One credential and hook scope per approved project folder, including linked worktrees.</summary>
public sealed partial class ProjectRegistry(AtlasData settings)
{
    public const string Prefix = "atlas_project_";
    private sealed record Entry(Project Project, string Digest, string? CodexBlock = null);
    private readonly object gate = new();
    private readonly string directory = Path.Combine(settings.DataDirectory, "projects");
    private string Registry => Path.Combine(directory, "bindings.json");

    private Entry[] Load() => File.Exists(Registry)
        ? JsonSerializer.Deserialize<Entry[]>(File.ReadAllText(Registry)) ?? throw new InvalidDataException("Invalid project registry.")
        : [];
    private void Save(Entry[] entries)
    {
        Directory.CreateDirectory(directory);
        AtlasData.WritePrivate(Registry, JsonSerializer.Serialize(entries));
    }
    private static byte[] Hash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

    public Project[] List()
    {
        lock (gate) return Load().Select(e => e.Project).ToArray();
    }

    private static string Token() => Prefix + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public ProjectSetup Rotate(string id, string url)
    {
        lock (gate)
        {
            var entries = Load();
            var index = Array.FindIndex(entries, item => item.Project.Id == id);
            if (index < 0) throw AtlasProblem.NotFound("Project");
            var prior = entries[index].Project;
            var project = prior with { GrantVersion = prior.GrantVersion + 1 };
            var token = Token();
            entries[index] = entries[index] with { Project = project, Digest = Convert.ToHexString(Hash(token)) };
            Save(entries);
            return new(project, token, url);
        }
    }

    public ProjectSetup Create(string name, string root, string url, ProjectOptions? options = null, string? clonePath = null)
    {
        name = LibraryText.Required(name, 100);
        root = GitBinding.ValidateRoot(root);
        if (!string.IsNullOrWhiteSpace(clonePath)) clonePath = GitBinding.ValidateClonePath(clonePath);
        GitBinding.EnsureSeparateData(root, Path.GetDirectoryName(directory)!);
        lock (gate)
        {
            var entries = Load();
            if (entries.Any(e => string.Equals(e.Project.Root, root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)))
                throw AtlasProblem.Conflict("This folder is already connected.");
            var project = new Project(Guid.NewGuid().ToString("N"), name, root, false, DateTime.UtcNow,
                Writable: options?.Writable == true, AutoContinue: options is { AutoContinue: true, Writable: true });
            var token = Token();
            try
            {
                // A portable copy has its own checkout binding. Never load another project's local grants.
                var library = Knowledge(project);
                if (!string.IsNullOrWhiteSpace(clonePath)) library.Import(clonePath);
                else library.Initialize(); // Fail at registration if Git cannot create the repository.
                Save([..entries, new(project, Convert.ToHexString(Hash(token)))]);
                return new(project, token, url);
            }
            catch
            {
                RemoveLocalData(project.Id);
                throw;
            }
        }
    }

    public Project Pause(string id, bool paused)
    {
        lock (gate)
        {
            var entries = Load();
            var index = Array.FindIndex(entries, item => item.Project.Id == id);
            if (index < 0) throw AtlasProblem.NotFound("Project");
            var project = entries[index].Project with { Paused = paused };
            entries[index] = entries[index] with { Project = project };
            Save(entries);
            return project;
        }
    }

    public void Delete(string id)
    {
        lock (gate)
        {
            // Disable access first. If removal fails, the paused entry remains visible for retry.
            if (List().Any(p => p.RepositoryId == id)) throw AtlasProblem.Conflict("Remove the linked ATLAS bindings first. Git worktrees will be preserved.");
            var project = Pause(id, true);
            RemoveCodex(id);
            RemoveLocalData(project.Id);
            Save(Load().Where(e => e.Project.Id != id).ToArray());
        }
    }

    private void RemoveLocalData(string id)
    {
        repositories.Remove(id);
        var path = Path.Combine(directory, id);
        if (!Directory.Exists(path)) return;
        // Bare Git object files may be marked read-only on Windows. Never follow links during cleanup.
        if (OperatingSystem.IsWindows() && !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
        {
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false
            };
            foreach (var file in new DirectoryInfo(path).EnumerateFiles("*", options))
                if (file.IsReadOnly) file.IsReadOnly = false;
        }
        Directory.Delete(path, true);
    }

    public Project Authenticate(HttpContext context)
    {
        var header = context.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer " + Prefix, StringComparison.OrdinalIgnoreCase) || header.Length != 7 + Prefix.Length + 43)
            throw AtlasProblem.Unauthorized();
        var hash = Hash(header[7..]);
        Entry[] entries;
        Project project;
        lock (gate)
        {
            entries = Load();
            project = entries.SingleOrDefault(e => !e.Project.Paused &&
                (CryptographicOperations.FixedTimeEquals(Convert.FromHexString(e.Digest), hash) ||
                 e.CodexBlock != null && desktopGrants.TryGetValue(e.Project.Id, out var digest) &&
                 CryptographicOperations.FixedTimeEquals(digest, hash)))?.Project ?? throw AtlasProblem.Unauthorized();
        }
        // A local MCP process in a different checkout can accidentally inherit this grant.
        // The header prevents misrouting. The bearer capability remains the authentication boundary.
        if (context.Request.Headers.TryGetValue("X-Atlas-Checkout", out var encoded))
        {
            try
            {
                var cwd = Encoding.UTF8.GetString(Convert.FromBase64String(encoded.ToString()));
                if (!GitBinding.Contains(project.Root, cwd, RegisteredRoots(entries))) throw AtlasProblem.Unauthorized();
            }
            catch (FormatException) { throw AtlasProblem.Unauthorized(); }
        }
        return project;
    }

    private HostPolicy Hooks(string id) => new(Path.Combine(directory, id));

    // Paused child projects still fence off their folders from an inherited parent credential.
    private static HashSet<string> RegisteredRoots(Entry[] entries) => entries.Select(e => e.Project.Root)
        .ToHashSet(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    // Serialize the final authorization check and persistence with pause and deletion.
    internal T Access<T>(Project grant, Func<HostPolicy, IReadOnlySet<string>, T> action)
    {
        lock (gate)
        {
            var entries = Load();
            if (!entries.Any(e => e.Project == grant && !e.Project.Paused)) throw AtlasProblem.Unauthorized();
            return action(Hooks(grant.Id), RegisteredRoots(entries));
        }
    }

    private readonly Dictionary<string,KnowledgeRepository> repositories = [];
    private KnowledgeRepository Knowledge(Project project)
    {
        var id = project.RepositoryId ?? project.Id;
        if (!repositories.TryGetValue(id, out var repo))
            repositories[id] = repo = new KnowledgeRepository(Path.Combine(directory, id), id);
        return repo;
    }

    internal T WithKnowledge<T>(string id, Project? grant, Func<Project, HostPolicy, KnowledgeRepository, IReadOnlySet<string>, T> action)
    {
        lock (gate)
        {
            var entries = Load();
            var project = entries.SingleOrDefault(e => e.Project.Id == id)?.Project ?? throw AtlasProblem.NotFound("Project");
            if (grant != null && (project != grant || project.Paused)) throw AtlasProblem.Unauthorized();
            return action(project, Hooks(id), Knowledge(project), RegisteredRoots(entries));
        }
    }

    public Project Configure(string id, ProjectOptions options)
    {
        lock (gate)
        {
            var entries = Load();
            var index = Array.FindIndex(entries, item => item.Project.Id == id);
            if (index < 0) throw AtlasProblem.NotFound("Project");
            var prior = entries[index].Project;
            var repo = Knowledge(prior);
            _ = repo.Head(LibraryText.Required(options.Branch, 80));
            if (options.Pin != null) repo.Resolve(options.Pin);
            var next = prior with { Writable = options.Writable, AutoContinue = options.Writable && options.AutoContinue,
                Branch = options.Branch.Trim(), Pin = options.Pin };
            if (next == prior) return prior;
            next = next with { GrantVersion = prior.GrantVersion + 1 };
            entries[index] = entries[index] with { Project = next };
            Save(entries);
            return next;
        }
    }

    private void CheckTarget(string root)
    {
        if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root))
            throw AtlasProblem.Invalid("Use an absolute worktree path.");
        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        foreach (var existing in List().Select(p => p.Root).Append(Path.GetDirectoryName(directory)!))
        {
            var path = Path.TrimEndingDirectorySeparator(existing) + Path.DirectorySeparatorChar;
            if (path.StartsWith(target, StringComparison.OrdinalIgnoreCase) || target.StartsWith(path, StringComparison.OrdinalIgnoreCase))
                throw AtlasProblem.Invalid("Choose a separate checkout outside ATLAS data and existing bindings.");
        }
    }

    internal async Task<ProjectSetup> WorktreeAsync(string id, string root, string branch, string pin, bool existing,
        string url, CancellationToken ct)
    {
        branch = LibraryText.Required(branch, 80);
        var (source, revision) = WithKnowledge(id, null, (p, _, repo, _) =>
        {
            CheckTarget(root);
            if (pin == "empty" || repo.Head(branch) != pin)
                throw AtlasProblem.Conflict("The selected branch must point at the requested checkpoint. Fork it first.");
            return (p, repo.Revision(pin));
        });
        if ((await GitBinding.ReadAsync(source.Root, ct)) is { Branch: null, Revision: null })
            throw AtlasProblem.Invalid("Source worktrees require a Git checkout at the project root. You can still fork expertise.");
        if (!existing)
            await ProjectWorktree.CreateAsync(source.Root, root, revision ??
                throw AtlasProblem.Invalid("No Git revision is available. Use a knowledge-only pin."), ct);
        lock (gate)
        {
            root = GitBinding.ValidateRoot(root);
            CheckTarget(root);
            var entries = Load();
            if (!entries.Any(e => e.Project == source) || Knowledge(source).Head(branch) != pin)
                throw AtlasProblem.Conflict("Source changed. Any created checkout was preserved. Register it as an existing worktree.");
            if (!ProjectWorktree.SameRepository(source.Root, root)) throw AtlasProblem.Invalid("Select a worktree of this Git repository.");
            var project = new Project(Guid.NewGuid().ToString("N"), LibraryText.Clip(source.Name + " / " + branch, 100),
                root, false, DateTime.UtcNow, Branch: branch, RepositoryId: source.RepositoryId ?? source.Id);
            var token = Token();
            Save([..entries, new(project, Convert.ToHexString(Hash(token)))]);
            return new(project, token, url);
        }
    }
}
