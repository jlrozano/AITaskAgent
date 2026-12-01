using Microsoft.Extensions.DependencyInjection;

namespace WorkflowDesigner.Core;

/// <summary>Settings of the designer Core (configuration section <c>WorkflowDesigner</c> in the hosts).</summary>
public sealed class WorkflowDesignerOptions
{
    /// <summary>Workspace folder: <c>workflows/&lt;name&gt;.zip</c> (the packages) and <c>library/</c>. Created when missing.</summary>
    public string Workspace { get; set; } = Path.Combine(AppContext.BaseDirectory, "workspace");

    /// <summary>
    /// Folder of the execution data (specification §4.5): <c>packages/index.json</c>, <c>packages/&lt;id&gt;/</c> (where a
    /// relative <c>Storage</c> directory goes), <c>sessions/</c>, <c>runs/suspended/</c> and <c>work/</c> (working copies).
    /// Null = <c>&lt;Workspace&gt;/data</c>.
    /// </summary>
    public string? DataDirectory { get; set; }

    /// <summary>
    /// Age after which a suspended run's record (and its snapshot and stored context) is deleted when the
    /// <see cref="Execution.RunManager"/> starts; null (the default) keeps them until they are resumed or discarded.
    /// <see cref="Execution.RunManager.PurgeSuspended"/> does the same on demand.
    /// </summary>
    public TimeSpan? SuspendedRunRetention { get; set; }

    /// <summary>
    /// Master password for the portable secrets (<c>enc:v2:</c>, specification §5.4): <c>WorkflowDesigner:MasterKey</c> in the
    /// web backend (only for unattended services; keep it out of <c>appsettings.json</c>), and what the CLI sets from its
    /// <c>--key</c> / <c>--key-file</c> / <c>WORKFLOW_DESIGNER_KEY</c> resolution. When empty, the <c>WORKFLOW_DESIGNER_KEY</c>
    /// environment variable is used; when neither is set the secrets are locked until <see cref="Workspace.SecretsManager.Unlock"/>.
    /// Ignored when the host registers its own <see cref="Workspace.MasterKeyProvider"/>.
    /// </summary>
    public string? MasterKey { get; set; }

    /// <summary>
    /// When true, saving a configuration that needs to encrypt a new secret while no master password is unlocked fails with
    /// <see cref="Workspace.SecretsLockedException"/> (HTTP 423 <c>secrets_locked</c>) instead of falling back to the user's
    /// own <c>enc:v1:</c> encryption with a warning. Default false (the fallback keeps working as before P2; a host with an
    /// unlock dialog should set it to true so that every new secret is portable).
    /// </summary>
    public bool RequireMasterKeyForNewSecrets { get; set; }

    /// <summary>A copy of these options for another workspace: everything is kept except <see cref="Workspace"/> and <see cref="DataDirectory"/>.</summary>
    public WorkflowDesignerOptions CloneFor(string workspace, string? dataDirectory)
    {
        var copy = (WorkflowDesignerOptions)MemberwiseClone();
        copy.Workspace = workspace;
        copy.DataDirectory = dataDirectory;
        copy.PluginDirectories = [.. PluginDirectories];
        copy.ScriptFileRoots = [.. ScriptFileRoots];
        copy.ScriptGrantableFunctions = [.. ScriptGrantableFunctions];
        copy.Plugins = null;
        return copy;
    }

    /// <summary>The data folder, absolute.</summary>
    public string ResolveDataDirectory() => Path.GetFullPath(DataDirectory is { Length: > 0 } data ? data : Path.Combine(Workspace, "data"));

    /// <summary>
    /// NuGet sources for the packages a workflow package or an extension declares (architecture §16.4): folder paths or
    /// <c>https://…/index.json</c> URLs, in order of preference (<c>WorkflowDesigner:NuGetSources</c>). Never part of a package. Empty = offline:
    /// only what is already in the private cache (<c>&lt;data&gt;/nuget</c>) can be used.
    /// </summary>
    public List<string> NuGetSources { get; set; } = [];

    /// <summary>
    /// Folder of the private NuGet cache (architecture §16.4); null = <c>&lt;data&gt;/nuget</c>. A host whose data folder is throwaway (the CLI
    /// validating a zip) points it somewhere that lasts, so what <c>package restore</c> fetched is still there for the next command.
    /// </summary>
    public string? NuGetCacheDirectory { get; set; }

    /// <summary>
    /// Folders the host function <c>file.readText</c>/<c>file.exists</c> of a package's scripts may read under (architecture §18.4); never part of
    /// a package. Empty (default) = those functions fail even for a trusted package. Web: <c>WorkflowDesigner:ScriptFileRoots</c>; CLI: <c>--script-root</c>.
    /// </summary>
    public List<string> ScriptFileRoots { get; set; } = [];

    /// <summary>
    /// The host functions this host is willing to grant a trusted package that asks for them (architecture §18.4). A package's manifest can
    /// only ask; a name that is not here is never granted. Default: the three built-ins (<c>config.get</c>, <c>file.readText</c>, <c>file.exists</c>).
    /// </summary>
    public HashSet<string> ScriptGrantableFunctions { get; set; } = new(["config.get", "file.readText", "file.exists"], StringComparer.Ordinal);

    /// <summary>
    /// Explicit roots of folder plugins (architecture §25.9), in order of preference: each holds one subfolder per plugin (<c>plugin.json</c>
    /// and DLLs, a <c>dotnet publish</c> output), or is a plugin folder itself. Web: <c>WorkflowDesigner:PluginDirectories</c>; CLI:
    /// <c>--plugins</c> and <c>WORKFLOW_DESIGNER_PLUGINS</c> (<see cref="Plugins.PluginDirectoryConfig"/>). A folder found there still needs
    /// the user's approval before anything of it is loaded.
    /// </summary>
    public List<string> PluginDirectories { get; set; } = [];

    /// <summary>
    /// Largest <c>.nupkg</c> the local repository takes (<c>POST /api/plugins/files</c>, <c>plugin install --file</c>, <c>plugin repo add</c>), in bytes
    /// really read. Web: <c>WorkflowDesigner:MaxPluginUploadBytes</c>. Default 100 MiB.
    /// </summary>
    public long MaxPluginUploadBytes { get; set; } = 100L * 1024 * 1024;

    /// <summary>
    /// Also look in <c>&lt;Workspace&gt;/plugins</c>, <c>&lt;Workspace&gt;/extensions</c> (legacy) and <c>&lt;install dir&gt;/plugins</c> (default true). The tests turn it off so a stray
    /// folder next to the test assembly cannot change the catalog.
    /// </summary>
    public bool AutoDiscoverPlugins { get; set; } = true;

    /// <summary>
    /// The plugin service of this workspace, set by <see cref="Plugins.PluginService.Create"/>: every engine collection the Core builds gets the
    /// contributions of its loaded plugins. Reset when the options are cloned for another workspace, which has its own.
    /// </summary>
    internal Plugins.PluginService? Plugins { get; set; }

    /// <summary>Runs that may execute at the same time; one more is rejected. Default 1.</summary>
    public int MaxConcurrentRuns { get; set; } = 1;

    /// <summary>Finished runs kept in memory (status, result and events); older ones are forgotten. Default 20.</summary>
    public int MaxRetainedRuns { get; set; } = 20;

    /// <summary>Events kept per run for replay; older ones are dropped (the replay then starts with a warning). Default 20 000.</summary>
    public int MaxEventsPerRun { get; set; } = 20_000;

    /// <summary>Timeout of a whole run; null keeps the framework's default pipeline timeout.</summary>
    public TimeSpan? RunTimeout { get; set; }

    /// <summary>
    /// Cap of a session's memory (the <c>context.set</c> keys carried from one turn to the next), as UTF-8 bytes of its
    /// JSON. When a turn ends with more, the largest keys are left out (with a warning on the turn) until it fits.
    /// Default 256 KiB.
    /// </summary>
    public int MaxSessionMemoryBytes { get; set; } = 256 * 1024;

    /// <summary>
    /// Cap of the <c>input</c> and the <c>output</c> stored for each session turn, in characters of the text (or of the
    /// compact JSON of a non-text value). Longer values are stored cut, as text, with <c>inputTruncated</c> /
    /// <c>outputTruncated</c>. The run itself gets the whole input. Default 32 000.
    /// </summary>
    public int MaxTurnValueChars { get; set; } = 32_000;

    /// <summary>
    /// Extra registrations applied to every engine service collection the Core builds (catalog, validation and each
    /// run), after its own: plugins referenced by the host (<c>services.AddPlugin(assembly, id)</c>), tools, logging providers, or an
    /// <c>ILlmService</c> of your own for a <c>ServiceType</c> the Core does not know.
    /// </summary>
    public Action<IServiceCollection>? ConfigureEngineServices { get; set; }
}
