using WorkflowDesigner.Core;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Execution;
using WorkflowDesigner.Core.Packages;
using WorkflowDesigner.Core.Workspace;
using WorkflowDesignerWeb.Api;

namespace WorkflowDesignerWeb.Hosting;

/// <summary>A workspace of the recent list.</summary>
public sealed record RecentWorkspace(string Path, string Name, bool Exists, bool Current);

/// <summary>
/// The open workspace as <c>GET /api/workspace</c> reports it. <see cref="GitRepository"/> is the folder of the repository the
/// workspace is inside (a <c>.git</c> at or above it), or null: encrypted keys there could be pushed by mistake.
/// <see cref="IsSample"/> is true while the workspace holds only the packages the designer seeds. <see cref="Source"/> is
/// <c>explicit</c>, <c>last</c>, <c>default</c> or <c>opened</c>.
/// </summary>
public sealed record WorkspaceInfo(
    string Path,
    string Name,
    bool IsDefault,
    bool IsSample,
    string Source,
    string? GitRepository,
    string DataDirectory,
    string DefaultPath,
    IReadOnlyList<RecentWorkspace> Recent);

/// <summary>Body of <c>POST /api/workspace/open</c>.</summary>
public sealed record OpenWorkspaceRequest(string? Path, bool? Create, bool? Discard);

/// <summary>
/// Opens workspaces while the backend runs (architecture §13.5): validates the path, refuses with 409 while a run is in progress
/// or an edit session has unsaved changes (unless <c>discard</c>), closes the edit sessions, asks the <see cref="WorkspaceHost"/>
/// for the Core of the new workspace and remembers it in the user settings. One switch at a time.
/// </summary>
public sealed class WorkspaceSwitcher(
    WorkspaceHost host,
    UserSettingsStore settings,
    string defaultWorkspace,
    string? startupWorkspace,
    string? startupDataDirectory,
    ILogger<WorkspaceSwitcher> logger)
{
    private static readonly string[] SeededWorkflows = ["hello-script", "greet-llm", "ask-and-continue"];

    private readonly SemaphoreSlim _switch = new(1, 1);
    private WorkspaceSource _source = WorkspaceSource.Explicit;

    /// <summary>
    /// Opens the workspace the start-up resolution chose, creating and seeding it when it has no files. A workspace that came from
    /// the user's own history (last or default) is remembered; an explicit one is not (it does not touch the user settings).
    /// </summary>
    public async Task OpenInitialAsync(WorkspaceResolution resolution)
    {
        _source = resolution.Source;
        var dataDirectory = SameAsStartup(resolution.Path) ? startupDataDirectory : null;
        if (SampleWorkspace.EnsureCreated(resolution.Path))
        {
            logger.LogInformation("Example workspace created at {Workspace}", resolution.Path);
        }

        await host.OpenAsync(resolution.Path, dataDirectory);

        if (resolution.Source != WorkspaceSource.Explicit)
        {
            Remember(resolution.Path);
        }
    }

    public WorkspaceInfo Describe()
    {
        var current = UserSettingsStore.Normalize(host.Workspace);
        var recent = settings.Load().Recent
            .Select(path => new RecentWorkspace(path, NameOf(path), Directory.Exists(path), UserSettingsStore.SamePath(path, current)))
            .ToList();
        return new WorkspaceInfo(
            current,
            NameOf(current),
            UserSettingsStore.SamePath(current, defaultWorkspace),
            IsSample(),
            _source.ToString().ToLowerInvariant() is "lastopened" ? "last" : _source.ToString().ToLowerInvariant(),
            WorkspaceLocations.FindGitRepository(current),
            host.Options.ResolveDataDirectory(),
            UserSettingsStore.Normalize(defaultWorkspace),
            recent);
    }

    public async Task<WorkspaceInfo> OpenAsync(OpenWorkspaceRequest request)
    {
        string path;
        try
        {
            path = WorkspaceLocations.ValidateOpen(request.Path, host.Workspace, request.Create == true);
        }
        catch (WorkspaceOpenException ex)
        {
            throw new ApiException(new ApiError(ex.Message) { Code = ex.Code });
        }

        await _switch.WaitAsync();
        try
        {
            if (UserSettingsStore.SamePath(path, host.Workspace))
            {
                Remember(path);
                return Describe();
            }

            if (host.Get<RunManager>().HasActiveRuns())
            {
                throw new ApiException(new ApiError("A run is in progress: wait for it to finish or cancel it before opening another workspace.")
                {
                    Status = StatusCodes.Status409Conflict,
                    Code = "runs_active"
                });
            }

            var store = host.Get<PackageStore>();
            var sessions = store.OpenSessions();
            if (request.Discard != true)
            {
                var unsaved = sessions
                    .Where(s => !s.ReadOnly && store.HasChanges(s))
                    .Select(s => new { id = s.PackageId, name = NameOfPackage(store, s.PackageId) })
                    .ToList();
                if (unsaved.Count > 0)
                {
                    throw new ApiException(new ApiError("Some open packages have unsaved changes: save them or confirm to discard them before opening another workspace.")
                    {
                        Status = StatusCodes.Status409Conflict,
                        Code = "unsaved_changes",
                        Extra = new() { ["packages"] = unsaved }
                    });
                }
            }

            // Seeded before the store opens it (the seed only goes into a folder without files); the zips are read back with the
            // reader of the workspace that is still open.
            Directory.CreateDirectory(path);
            SampleWorkspace.EnsureCreated(path, host.Get<YamlReader>());

            // Everything below the check is committed: the edit sessions of the old workspace end, then the new Core replaces the old.
            foreach (var session in sessions)
            {
                store.Close(session, discard: true);
            }

            await host.OpenAsync(path, SameAsStartup(path) ? startupDataDirectory : null);

            _source = WorkspaceSource.Opened;
            Remember(path);
            logger.LogInformation("Workspace opened: {Workspace}", path);
            return Describe();
        }
        finally
        {
            _switch.Release();
        }
    }

    private bool SameAsStartup(string path) => startupWorkspace != null && UserSettingsStore.SamePath(path, startupWorkspace);

    private void Remember(string path)
    {
        if (!settings.RecordOpened(path))
        {
            logger.LogWarning("The user settings could not be written ({File}); the workspace will not be remembered", settings.Path);
        }
    }

    private static string NameOf(string path) => System.IO.Path.GetFileName(path.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar)) is { Length: > 0 } name ? name : path;

    private static string NameOfPackage(PackageStore store, string id)
    {
        try
        {
            return store.Get(id).Name;
        }
        catch (Exception ex) when (ex is PackageNotFoundException or IOException)
        {
            return id;
        }
    }

    private bool IsSample()
    {
        try
        {
            var store = host.Get<PackageStore>();
            var names = Directory.Exists(store.WorkflowsDirectory)
                ? Directory.EnumerateFiles(store.WorkflowsDirectory, "*.zip").Select(f => System.IO.Path.GetFileNameWithoutExtension(f)).ToList()
                : [];
            var configs = System.IO.Path.Combine(store.WorkspaceDirectory, "library", "configs");
            var libraryOk = !Directory.Exists(configs)
                || Directory.EnumerateFiles(configs).All(f => string.Equals(System.IO.Path.GetFileNameWithoutExtension(f), "default", StringComparison.OrdinalIgnoreCase));
            return names.Count > 0 && libraryOk && names.All(n => SeededWorkflows.Contains(n, StringComparer.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
