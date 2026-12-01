using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WorkflowDesigner.Core.Workspace;

/// <summary>
/// The user's own settings of the designer, kept outside every workspace (and outside the repository):
/// the workspace opened last and the recent ones. Written by the web backend when a workspace is opened.
/// </summary>
public sealed class UserSettings
{
    /// <summary>Workspace opened last (absolute path), or null.</summary>
    [JsonPropertyName("lastWorkspace")]
    public string? LastWorkspace { get; set; }

    /// <summary>Recently opened workspaces, most recent first, at most <see cref="UserSettingsStore.MaxRecent"/>.</summary>
    [JsonPropertyName("recent")]
    public List<string> Recent { get; set; } = [];

    /// <summary>
    /// NuGet sources (folders or URLs) the designer may read packages from, after the ones the host is given explicitly (architecture §16.4).
    /// Shared by the web backend and the CLI; empty = offline.
    /// </summary>
    [JsonPropertyName("nugetSources")]
    public List<string> NuGetSources { get; set; } = [];

    /// <summary>
    /// What the settings screen manages (architecture §20.2): named sources that can be disabled, and the cache folder. The plain
    /// <see cref="NuGetSources"/> list is still read (as enabled sources named after themselves) and is folded into this one the first
    /// time the screen saves.
    /// </summary>
    [JsonPropertyName("nuget")]
    public WorkflowDesigner.Core.Nuget.NuGetUserSettings? NuGet { get; set; }

    /// <summary>
    /// Assemblies that always come from the host, besides the built-in set (<c>SharedAssemblySet</c>): <c>"Acme.*"</c> or <c>"Acme."</c> is a
    /// prefix, <c>"Acme.Contracts"</c> an exact name. Read at start-up by the web backend and the CLI; a change needs a restart. The host
    /// must really have the assembly; for a package that needs its own version of it, this setting is the wrong place.
    /// </summary>
    [JsonPropertyName("sharedAssemblies")]
    public List<string> SharedAssemblies { get; set; } = [];

    /// <summary>Every source of the file, as entries: the plain list first, then the named ones.</summary>
    public List<WorkflowDesigner.Core.Nuget.NuGetSourceEntry> AllNuGetSources()
        => [.. (NuGetSources ?? []).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => new WorkflowDesigner.Core.Nuget.NuGetSourceEntry { Name = s.Trim(), Source = s.Trim() }),
            .. NuGet?.Sources ?? []];
}

/// <summary>
/// Reads and writes <see cref="UserSettings"/> in one JSON file. The default file is
/// <c>%LOCALAPPDATA%\WorkflowDesigner\settings.json</c> (<c>~/.local/share/WorkflowDesigner/settings.json</c> on Linux and macOS).
/// Reading is tolerant (a missing or unreadable file is empty settings); writing is atomic. Tests must always pass their own path.
/// </summary>
public sealed class UserSettingsStore(string path)
{
    /// <summary>Most recent workspaces kept.</summary>
    public const int MaxRecent = 10;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly object _gate = new();

    /// <summary>The settings file.</summary>
    public string Path { get; } = System.IO.Path.GetFullPath(path);

    /// <summary>The default settings file of the current user.</summary>
    public static string DefaultPath()
        => System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WorkflowDesigner", "settings.json");

    /// <summary>The settings; empty when the file is missing or does not read.</summary>
    public UserSettings Load()
    {
        lock (_gate)
        {
            return LoadUnlocked();
        }
    }

    /// <summary>Makes <paramref name="workspace"/> the last workspace and the first of the recent ones. False when the file could not be written.</summary>
    public bool RecordOpened(string workspace)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspace);
        var full = Normalize(workspace);
        lock (_gate)
        {
            var settings = LoadUnlocked();
            settings.LastWorkspace = full;
            settings.Recent = [full, .. settings.Recent.Where(p => !SamePath(p, full))];
            if (settings.Recent.Count > MaxRecent)
            {
                settings.Recent.RemoveRange(MaxRecent, settings.Recent.Count - MaxRecent);
            }

            return TrySave(settings);
        }
    }

    /// <summary>
    /// Saves the NuGet part of the settings (the sources the user manages and the cache folder), folding the old plain
    /// <c>nugetSources</c> list into it; the rest of the file is kept. False when the file could not be written.
    /// </summary>
    public bool SaveNuGet(WorkflowDesigner.Core.Nuget.NuGetUserSettings nuget)
    {
        ArgumentNullException.ThrowIfNull(nuget);
        lock (_gate)
        {
            var settings = LoadUnlocked();
            settings.NuGet = nuget;
            settings.NuGetSources = [];
            return TrySave(settings);
        }
    }

    /// <summary>Same folder, as the file system compares them.</summary>
    public static bool SamePath(string a, string b)
        => string.Equals(Normalize(a), Normalize(b), OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>Absolute path without a trailing separator (a root keeps it).</summary>
    public static string Normalize(string path)
    {
        var full = System.IO.Path.GetFullPath(path);
        var root = System.IO.Path.GetPathRoot(full);
        return full.Length > (root?.Length ?? 0) ? full.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar) : full;
    }

    private UserSettings LoadUnlocked()
    {
        try
        {
            if (!File.Exists(Path))
            {
                return new UserSettings();
            }

            var settings = JsonSerializer.Deserialize<UserSettings>(File.ReadAllText(Path)) ?? new UserSettings();
            settings.Recent = [.. (settings.Recent ?? []).Where(p => !string.IsNullOrWhiteSpace(p) && System.IO.Path.IsPathFullyQualified(p)).Take(MaxRecent)];
            if (settings.LastWorkspace != null && !System.IO.Path.IsPathFullyQualified(settings.LastWorkspace))
            {
                settings.LastWorkspace = null;
            }

            return settings;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return new UserSettings();
        }
    }

    private bool TrySave(UserSettings settings)
    {
        try
        {
            var directory = System.IO.Path.GetDirectoryName(Path)!;
            Directory.CreateDirectory(directory);
            var temporary = $"{Path}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(settings, Json), new UTF8Encoding(false));
            File.Move(temporary, Path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
