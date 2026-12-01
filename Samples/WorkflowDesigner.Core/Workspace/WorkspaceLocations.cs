namespace WorkflowDesigner.Core.Workspace;

/// <summary>Where a workspace path came from at start-up.</summary>
public enum WorkspaceSource
{
    /// <summary>The <c>WorkflowDesigner:Workspace</c> option (command line, environment or appsettings).</summary>
    Explicit,

    /// <summary>The <c>lastWorkspace</c> of the user settings.</summary>
    LastOpened,

    /// <summary>The default location.</summary>
    Default,

    /// <summary>Opened from the application while it was running.</summary>
    Opened
}

/// <summary>A workspace path and where it came from.</summary>
public sealed record WorkspaceResolution(string Path, WorkspaceSource Source);

/// <summary>A request to open a workspace that cannot be honoured; <see cref="Code"/> is stable (the API's <c>code</c>).</summary>
public sealed class WorkspaceOpenException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>Default location, start-up resolution, path validation and git detection of workspaces.</summary>
public static class WorkspaceLocations
{
    /// <summary>Folders whose presence says "this is a workspace" (the ones the Core creates).</summary>
    private static readonly string[] Markers = ["workflows", "library", "data"];

    private static StringComparison Comparison
        => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary><c>%USERPROFILE%\WorkflowDesigner\workspaces\default</c> (<c>~/WorkflowDesigner/workspaces/default</c> on Linux and macOS).</summary>
    public static string DefaultWorkspace()
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "WorkflowDesigner", "workspaces", "default");

    /// <summary>
    /// Start-up order: the explicit option (when not empty), then <c>lastWorkspace</c> (when that folder still exists), then
    /// <paramref name="defaultPath"/>.
    /// </summary>
    public static WorkspaceResolution Resolve(string? explicitPath, UserSettings settings, string defaultPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            return new(UserSettingsStore.Normalize(explicitPath), WorkspaceSource.Explicit);
        }

        if (settings.LastWorkspace is { Length: > 0 } last && Directory.Exists(last))
        {
            return new(UserSettingsStore.Normalize(last), WorkspaceSource.LastOpened);
        }

        return new(UserSettingsStore.Normalize(defaultPath), WorkspaceSource.Default);
    }

    /// <summary>The folder that holds a <c>.git</c> (directory or file) at or above <paramref name="path"/>, or null.</summary>
    public static string? FindGitRepository(string path)
    {
        try
        {
            var dir = new DirectoryInfo(Path.GetFullPath(path));
            while (dir != null)
            {
                var git = Path.Combine(dir.FullName, ".git");
                if (Directory.Exists(git) || File.Exists(git))
                {
                    return dir.FullName;
                }

                dir = dir.Parent;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // Not readable: not known to be in a repository.
        }

        return null;
    }

    /// <summary>
    /// Validates a path the user typed and returns it normalized. It must be absolute, not a device path, not a drive root, the
    /// profile folder or a system folder, and neither inside nor around <paramref name="currentWorkspace"/> (unless it is the same
    /// folder). Opening needs an existing workspace (<c>workflows</c>, <c>library</c> or <c>data</c> inside); creating needs a new
    /// folder, or an empty one, whose parent exists (nothing is written outside the new workspace).
    /// </summary>
    /// <exception cref="WorkspaceOpenException">Codes <c>invalid_path</c>, <c>nested_workspace</c>, <c>not_a_workspace</c>, <c>not_empty</c>.</exception>
    public static string ValidateOpen(string? path, string? currentWorkspace, bool create)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0'))
        {
            throw new WorkspaceOpenException("invalid_path", "A workspace path is required.");
        }

        if (path.StartsWith("\\\\?\\", StringComparison.Ordinal) || path.StartsWith("\\\\.\\", StringComparison.Ordinal) || !Path.IsPathFullyQualified(path))
        {
            throw new WorkspaceOpenException("invalid_path", "The path must be absolute (for example C:\\Users\\me\\WorkflowDesigner\\workspaces\\mine).");
        }

        string full;
        try
        {
            full = UserSettingsStore.Normalize(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new WorkspaceOpenException("invalid_path", $"The path is not valid: {ex.Message}");
        }

        if (string.Equals(Path.GetPathRoot(full), full, StringComparison.OrdinalIgnoreCase))
        {
            throw new WorkspaceOpenException("invalid_path", "A drive root cannot be a workspace.");
        }

        foreach (var forbidden in ForbiddenExact().Where(f => f.Length > 0))
        {
            if (UserSettingsStore.SamePath(full, forbidden))
            {
                throw new WorkspaceOpenException("invalid_path", $"'{full}' is a system or profile folder, not a workspace: use a subfolder of it.");
            }
        }

        foreach (var forbidden in ForbiddenTrees().Where(f => f.Length > 0))
        {
            if (IsInside(full, forbidden) || UserSettingsStore.SamePath(full, forbidden))
            {
                throw new WorkspaceOpenException("invalid_path", $"'{full}' is inside a system folder.");
            }
        }

        if (currentWorkspace != null && !UserSettingsStore.SamePath(full, currentWorkspace))
        {
            if (IsInside(full, currentWorkspace))
            {
                throw new WorkspaceOpenException("nested_workspace", "The path is inside the open workspace; a workspace cannot live inside another one.");
            }

            if (IsInside(currentWorkspace, full))
            {
                throw new WorkspaceOpenException("nested_workspace", "The path contains the open workspace; a workspace cannot contain another one.");
            }
        }

        if (File.Exists(full))
        {
            throw new WorkspaceOpenException("invalid_path", "The path is a file, not a folder.");
        }

        if (create)
        {
            if (Directory.Exists(full))
            {
                if (Directory.EnumerateFileSystemEntries(full).Any())
                {
                    throw new WorkspaceOpenException("not_empty", "The folder is not empty: choose a new or empty folder to create a workspace, or open it if it already is one.");
                }
            }
            else if (!Directory.Exists(Path.GetDirectoryName(full)))
            {
                throw new WorkspaceOpenException("invalid_path", "The parent folder does not exist; create it first (nothing is written outside the new workspace).");
            }

            return full;
        }

        if (!Directory.Exists(full))
        {
            throw new WorkspaceOpenException("invalid_path", "The folder does not exist.");
        }

        if (!Markers.Any(marker => Directory.Exists(Path.Combine(full, marker))))
        {
            throw new WorkspaceOpenException("not_a_workspace", "The folder does not look like a workspace (no workflows, library or data folder): use 'Create here' to make one.");
        }

        return full;
    }

    /// <summary>True when <paramref name="path"/> is strictly inside <paramref name="parent"/>.</summary>
    public static bool IsInside(string path, string parent)
    {
        var child = UserSettingsStore.Normalize(path).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var folder = UserSettingsStore.Normalize(parent).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return child.Length > folder.Length && child.StartsWith(folder, Comparison);
    }

    private static IEnumerable<string> ForbiddenExact()
    {
        yield return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
    }

    private static IEnumerable<string> ForbiddenTrees()
    {
        if (OperatingSystem.IsWindows())
        {
            yield return Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            yield return Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            yield return Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        }
        else
        {
            foreach (var folder in new[] { "/bin", "/boot", "/dev", "/etc", "/proc", "/sbin", "/sys", "/usr", "/var" })
            {
                yield return folder;
            }
        }
    }
}
