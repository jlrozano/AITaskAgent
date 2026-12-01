using AITaskAgent.NugetLoader;
using Microsoft.Extensions.DependencyInjection;
using WorkflowDesigner.Core;
using WorkflowDesigner.Core.Packages;
using WorkflowDesigner.Core.Plugins;

namespace WorkflowDesigner.Cli;

/// <summary>
/// The Core registered for one command. There are two kinds: a persistent one over <c>--workspace</c> and <c>--data</c>
/// (<see cref="Open"/>: runs, sessions and suspended runs live in the data folder) and a throwaway one in a temporary
/// folder (<see cref="OpenTemporary"/>: <c>validate</c> only needs the Core to read a zip, and must leave nothing
/// behind). The CLI never creates folders in the current directory.
/// </summary>
internal sealed class CliHost : IAsyncDisposable
{
    private readonly string? _temporaryRoot;

    private CliHost(WorkflowDesignerOptions options, string? temporaryRoot, MasterKey? key, ITrustPolicy? pluginTrust, string? pluginsData)
    {
        Options = options;
        _temporaryRoot = temporaryRoot;
        MasterKey = key;

        // The master password goes in before the Core is registered: MasterKeyProvider takes Options.MasterKey (and, without it,
        // WORKFLOW_DESIGNER_KEY, which MasterKey.Resolve has already weighed against --key and --key-file).
        options.MasterKey = key?.Reveal();

        // The plugins go in before the catalog exists (it is built on first use): every engine collection then has their steps.
        if (pluginTrust != null)
        {
            Plugins = PluginSupport.Attach(options, pluginTrust, pluginsData);
        }

        Services = new ServiceCollection().AddWorkflowDesigner(options).BuildServiceProvider();
    }

    public WorkflowDesignerOptions Options { get; }

    /// <summary>The workspace folder (<c>workflows/&lt;name&gt;.zip</c>).</summary>
    public string Workspace => Options.Workspace;

    /// <summary>The data folder: sessions, suspended runs, relative <c>Storage</c> directories.</summary>
    public string DataDirectory => Options.ResolveDataDirectory();

    public bool IsTemporary => _temporaryRoot != null;

    /// <summary>
    /// The master password given with <c>--key</c>, <c>--key-file</c> or <c>WORKFLOW_DESIGNER_KEY</c>; the Core gets it as
    /// <see cref="WorkflowDesignerOptions.MasterKey"/> (it opens the <c>enc:v2</c> secrets of the packages).
    /// </summary>
    public MasterKey? MasterKey { get; }

    public ServiceProvider Services { get; }

    /// <summary>The plugins of this host (architecture §25.9), or null when the command does not use them. Call <see cref="LoadPluginsAsync"/> before the catalog is used.</summary>
    public PluginService? Plugins { get; }

    /// <summary>
    /// Loads the installed plugins from the cache or their folder (never from a source): the ones approved by their remembered hash load, the rest are
    /// reported on <paramref name="stderr"/> as warnings. Returns how many problems there were; 0 when this host has no plugins.
    /// </summary>
    public Task<int> LoadPluginsAsync(TextWriter stderr)
        => Plugins == null ? Task.FromResult(0) : PluginSupport.LoadAsync(Plugins, stderr);

    public PackageStore Packages => Services.GetRequiredService<PackageStore>();

    /// <summary>The default data folder: <c>%LOCALAPPDATA%\WorkflowDesigner\data</c> or <c>~/.local/share/WorkflowDesigner/data</c>.</summary>
    public static string DefaultDataDirectory()
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WorkflowDesigner", "data");

    /// <param name="workspace">Value of <c>--workspace</c>; it must exist.</param>
    /// <param name="data">Value of <c>--data</c>. Default: <c>&lt;workspace&gt;/data</c> or, without workspace, the default data folder.</param>
    /// <param name="key">The master password, when given.</param>
    /// <param name="nugetSources">NuGet sources given with <c>--nuget-source</c>.</param>
    /// <param name="nugetCache">Value of <c>--nuget-cache</c>; default <c>&lt;data&gt;/nuget</c>.</param>
    /// <param name="plugins">Folders given with <c>--plugins</c>; <c>WORKFLOW_DESIGNER_PLUGINS</c>, <c>&lt;workspace&gt;/plugins</c>, <c>&lt;workspace&gt;/extensions</c> (legacy) and <c>&lt;install dir&gt;/plugins</c> are added by the Core.</param>
    /// <param name="scriptRoots">Folders given with <c>--script-root</c>: where <c>file.readText</c>/<c>file.exists</c> may read (none by default).</param>
    /// <param name="pluginTrust">Non-null: the host has plugins (<c>&lt;data&gt;/plugins</c>, <c>&lt;data&gt;/nuget-repo</c>) under this trust policy; commands that run workflows pass <see cref="NeverTrust"/>.</param>
    public static CliHost Open(
        string? workspace, string? data, MasterKey? key = null, IReadOnlyList<string>? nugetSources = null, string? nugetCache = null,
        IReadOnlyList<string>? plugins = null, IReadOnlyList<string>? scriptRoots = null, ITrustPolicy? pluginTrust = null)
    {
        string? workspaceDir = null;
        if (workspace != null)
        {
            workspaceDir = Path.GetFullPath(workspace);
            if (!Directory.Exists(workspaceDir))
            {
                throw new UsageException($"Workspace '{workspace}' does not exist.");
            }
        }

        var dataDir = data != null
            ? Path.GetFullPath(data)
            : workspaceDir != null ? Path.Combine(workspaceDir, "data") : DefaultDataDirectory();

        // Without a workspace, the packages the CLI imports for its sessions live next to the data.
        var options = new WorkflowDesignerOptions { Workspace = workspaceDir ?? Path.Combine(dataDir, "workspace"), DataDirectory = dataDir };
        ConfigureNuget(options, nugetSources, nugetCache);
        ConfigurePlugins(options, plugins);
        ConfigureScripts(options, scriptRoots);
        TempFolders.Sweep();
        return new CliHost(options, null, key, pluginTrust, null);
    }

    /// <summary>
    /// A Core over an empty temporary workspace that is deleted on dispose. With <paramref name="pluginTrust"/> the host has plugins, kept in
    /// <paramref name="pluginsData"/> (<c>--data</c>, else the default data folder) and not in the throwaway one.
    /// </summary>
    public static CliHost OpenTemporary(
        MasterKey? key = null, IReadOnlyList<string>? nugetSources = null, string? nugetCache = null, IReadOnlyList<string>? plugins = null,
        ITrustPolicy? pluginTrust = null, string? pluginsData = null)
    {
        var root = TempFolders.NewPath();
        Directory.CreateDirectory(root);
        try
        {
            TempFolders.Sweep();
            var options = new WorkflowDesignerOptions { Workspace = Path.Combine(root, "workspace"), DataDirectory = Path.Combine(root, "data") };
            // The data folder is throwaway, the NuGet cache is not: what 'package restore' fetched must be there for the next command.
            // With plugins the cache is the one of the data folder they live in, the one 'plugin install' filled.
            ConfigureNuget(options, nugetSources, nugetCache, Path.Combine(pluginTrust == null ? DefaultDataDirectory() : DataFolder(pluginsData), "nuget"));
            ConfigurePlugins(options, plugins);
            return new CliHost(options, root, key, pluginTrust, pluginTrust == null ? null : DataFolder(pluginsData));
        }
        catch
        {
            TempFolders.TryDelete(root);
            throw;
        }
    }

    /// <summary>The data folder of a host without workspace: <c>--data</c> as an absolute path, else the default one.</summary>
    internal static string DataFolder(string? data) => Path.GetFullPath(data ?? DefaultDataDirectory());

    /// <summary>
    /// NuGet sources (architecture section 16.4): <c>--nuget-source</c> (repeatable) and then <c>WORKFLOW_DESIGNER_NUGET_SOURCES</c> (separated by <c>;</c>);
    /// the cache is <c>--nuget-cache</c>, then the cache of the user settings file, then <c>&lt;data&gt;/nuget</c>. The CLI reads (never writes) the same user settings file as the web backend (<see cref="CliSettings"/>).
    /// </summary>
    private static void ConfigureNuget(WorkflowDesignerOptions options, IReadOnlyList<string>? sources, string? cache, string? fallbackCache = null)
    {
        var settings = CliSettings.Load();
        options.NuGetSources = WorkflowDesigner.Core.Nuget.NugetSourceConfig.Resolve(sources, settings);
        options.NuGetCacheDirectory = WorkflowDesigner.Core.Nuget.NugetUserConfig.ResolveCache(cache, settings) ?? fallbackCache;
    }

    /// <summary>
    /// The folders the host functions <c>file.readText</c>/<c>file.exists</c> may read under (architecture §18.4): <c>--script-root</c> (repeatable).
    /// Without one, those functions fail even though the CLI trusts the package it runs.
    /// </summary>
    internal static void ConfigureScripts(WorkflowDesignerOptions options, IReadOnlyList<string>? roots)
        => options.ScriptFileRoots = [.. (roots ?? []).Where(r => r.Length > 0).Select(Path.GetFullPath)];

    /// <summary>
    /// Plugin folders (architecture §25.9): <c>--plugins</c> (repeatable) and then <c>WORKFLOW_DESIGNER_PLUGINS</c>; the workspace's
    /// <c>plugins</c> and legacy <c>extensions</c> folders and the install directory's are looked at by the Core itself.
    /// </summary>
    internal static void ConfigurePlugins(WorkflowDesignerOptions options, IReadOnlyList<string>? directories)
        => options.PluginDirectories = PluginDirectoryConfig.Resolve(directories);

    /// <summary>
    /// The options of a command that reads the catalog without opening a workspace (<c>list-steps</c>, <c>package info</c>): the plugin
    /// folders given, and the NuGet cache a plugin's closure is read from (<c>--nuget-cache</c>, else <c>&lt;data&gt;/nuget</c> of <c>--data</c> when given, else the CLI's default one).
    /// </summary>
    internal static WorkflowDesignerOptions StandaloneOptions(IReadOnlyList<string>? plugins, string? nugetCache = null, string? workspace = null, string? data = null)
    {
        var options = new WorkflowDesignerOptions { NuGetCacheDirectory = WorkflowDesigner.Core.Nuget.NugetUserConfig.ResolveCache(nugetCache, CliSettings.Load()) ?? Path.GetFullPath(Path.Combine(data ?? DefaultDataDirectory(), "nuget")) };
        if (workspace != null)
        {
            options.Workspace = Path.GetFullPath(workspace);
        }

        ConfigurePlugins(options, plugins);
        return options;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Services.DisposeAsync();
        }
        finally
        {
            if (_temporaryRoot != null)
            {
                TempFolders.TryDelete(_temporaryRoot);
            }
        }
    }
}

/// <summary>
/// The CLI's own temporary folders (<c>%TEMP%/workflow-designer-cli/&lt;guid&gt;</c>): throwaway hosts and the folder of a
/// loose YAML run. They are deleted by whoever creates them in a <c>finally</c>; whatever a killed process left behind is
/// swept when a command starts (older than 24 hours). The extractions of a zip run live in the data folder
/// (<c>work/run-*</c>) and are swept by the Core the same way.
/// </summary>
internal static class TempFolders
{
    public static readonly TimeSpan StaleAfter = TimeSpan.FromHours(24);

    /// <summary>Test hook: a root for the calling async flow only, so parallel tests can look for leftovers without seeing each other's folders.</summary>
    internal static readonly AsyncLocal<string?> RootOverride = new();

    public static string Root => RootOverride.Value ?? Path.Combine(Path.GetTempPath(), "workflow-designer-cli");

    /// <summary>A path under <see cref="Root"/> that does not exist yet.</summary>
    public static string NewPath() => Path.Combine(Root, Guid.NewGuid().ToString("N"));

    /// <summary>Deletes the CLI temporary folders not touched for <see cref="StaleAfter"/>; never throws.</summary>
    public static void Sweep()
    {
        try
        {
            if (!Directory.Exists(Root))
            {
                return;
            }

            var limit = DateTime.UtcNow - StaleAfter;
            foreach (var folder in Directory.EnumerateDirectories(Root))
            {
                if (Directory.GetLastWriteTimeUtc(folder) < limit)
                {
                    TryDelete(folder);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort.
        }
    }

    public static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Under the temp directory; the next sweep takes it.
        }
    }
}

/// <summary>
/// The master password (specification §5.4). Priority <c>--key</c> &gt; <c>--key-file</c> &gt; <c>WORKFLOW_DESIGNER_KEY</c>.
/// Never printed: <see cref="ToString"/> hides it.
/// </summary>
internal sealed class MasterKey
{
    public const string Variable = "WORKFLOW_DESIGNER_KEY";

    public static readonly OptionSpec[] Options = [new("key", true), new("key-file", true)];

    /// <summary>Test hook: the value of <c>WORKFLOW_DESIGNER_KEY</c> for the calling async flow only (null = read the real environment).</summary>
    internal static readonly AsyncLocal<string?> EnvironmentOverride = new();

    private readonly string _value;

    private MasterKey(string value, string source)
    {
        _value = value;
        Source = source;
    }

    /// <summary>Where it came from: <c>--key</c>, <c>--key-file</c> or the environment variable.</summary>
    public string Source { get; }

    /// <summary>The password. Only the Core's <c>MasterKeyProvider</c> and <c>package rekey</c> use it.</summary>
    public string Reveal() => _value;

    public override string ToString() => $"MasterKey({Source})";

    /// <summary>The password the command line and the environment give, or null.</summary>
    /// <exception cref="UsageException">The key file does not exist or is empty.</exception>
    public static MasterKey? Resolve(CliArguments parsed, TextWriter stderr)
    {
        if (parsed.Get("key") is { } literal)
        {
            if (literal.Length == 0)
            {
                throw new UsageException("--key is empty.");
            }

            // It stays in the shell history and in the process list.
            stderr.WriteLine("warning: --key leaves the password in the shell history and the process list; prefer --key-file or WORKFLOW_DESIGNER_KEY.");
            return new MasterKey(literal, "--key");
        }

        if (parsed.Get("key-file") is { } file)
        {
            if (!File.Exists(file))
            {
                throw new UsageException($"Key file '{file}' does not exist.");
            }

            using var reader = new StreamReader(file);
            var first = reader.ReadLine() ?? string.Empty;
            return first.Length == 0 ? throw new UsageException($"Key file '{file}' has an empty first line.") : new MasterKey(first, "--key-file");
        }

        return FromEnvironment();
    }

    /// <summary>The password from <c>WORKFLOW_DESIGNER_KEY</c> alone, or null.</summary>
    public static MasterKey? FromEnvironment()
        => (EnvironmentOverride.Value ?? Environment.GetEnvironmentVariable(Variable)) is { Length: > 0 } fromEnvironment
            ? new MasterKey(fromEnvironment, Variable)
            : null;

    /// <summary>The first line of a password file (for <c>--old-key-file</c> and <c>--new-key-file</c>); never echoed.</summary>
    /// <exception cref="UsageException">The file does not exist or its first line is empty.</exception>
    public static string ReadFile(string file, string option)
    {
        if (!File.Exists(file))
        {
            throw new UsageException($"Key file '{file}' ({option}) does not exist.");
        }

        using var reader = new StreamReader(file);
        var first = reader.ReadLine() ?? string.Empty;
        return first.Length == 0 ? throw new UsageException($"Key file '{file}' ({option}) has an empty first line.") : first;
    }
}
