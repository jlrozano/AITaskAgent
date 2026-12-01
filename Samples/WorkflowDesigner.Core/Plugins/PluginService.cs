using AITaskAgent.Configuration;
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Hooks;
using AITaskAgent.Core.Steps;
using AITaskAgent.LLM.Tools.Abstractions;
using AITaskAgent.NugetLoader;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using WorkflowDesigner.Core.Catalog;
using WorkflowDesigner.Core.Engine;
using WorkflowDesigner.Core.Nuget;

namespace WorkflowDesigner.Core.Plugins;

/// <summary>
/// The plugins of one workspace (architecture §25.9): folder plugins found in the plugin roots and NuGet plugins installed while the host
/// runs, loaded with <see cref="PluginLoader"/> into the process, approved in two steps, and wired into every engine collection the Core
/// builds for these options (catalog, validation, run, hooks, tools). One mutable service per options object, created with
/// <see cref="Create"/>; <see cref="PluginsChanged"/> is raised when something is loaded and the <see cref="StepCatalog"/> attached to it
/// refreshes. Its folders: <c>&lt;data&gt;/plugins</c> (<c>plugins.json</c> and the NuGet locks, migrated from <c>&lt;data&gt;/step-packages</c>),
/// <c>&lt;data&gt;/nuget-repo</c> (the local repository of <c>.nupkg</c> files, always a source of the plugins and only of them) and the
/// designer's NuGet cache.
/// </summary>
/// <remarks>
/// Adding is live for both origins (a NuGet install, or a folder approved after a <see cref="RescanAsync">rescan</see>); removing or
/// updating a loaded plugin needs a restart (load contexts are not collectible). The sources are read when the service is created: a change of
/// the NuGet settings applies to the next workspace opened (or the next start). Nothing of a plugin is loaded before it is approved.
/// </remarks>
public sealed class PluginService
{
    /// <summary>Problem codes that do not stop a plugin (it loads with them).</summary>
    internal static readonly IReadOnlySet<string> WarningCodes = new HashSet<string>(
        ["info-mismatch", "info-failed", "ignored-extension", "legacy-manifest", "legacy-duplicate", "invalid-hook", "invalid-response-type", "invalid-contribution", "type-load-failed"], StringComparer.Ordinal);

    private readonly WorkflowDesignerOptions _options;
    private readonly StepRegistry _registry;
    private readonly PluginLoader _loader;
    private readonly ILogger _logger;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, LoadReport> _lastReports = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, PendingTrust> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _removedWhileLoaded = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, IReadOnlyList<string>> _toolNames = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<PluginProblemDto> _ignoredFolders = [];
    private long _revision;

    private PluginService(WorkflowDesignerOptions options, StepRegistry registry, PluginLoaderOptions loaderOptions, ITrustPolicy trust, ILogger logger)
    {
        _options = options;
        _registry = registry;
        _logger = logger;
        LoaderOptions = loaderOptions with { Accept = Accept };
        Repository = new LocalNupkgRepository(
            RepositoryDirectory(options), new NupkgLimits { MaxBytes = Math.Max(1, options.MaxPluginUploadBytes) }, loaderOptions.TargetFramework);
        _loader = new PluginLoader(LoaderOptions, registry, new CapturingTrust(trust, this), logger);
        _loader.PluginsChanged += (_, report) =>
        {
            PublishSecrets();
            Remember(report);
            Interlocked.Increment(ref _revision);
            PluginsChanged?.Invoke(this, report);
        };
    }

    /// <summary>
    /// Creates the service of <paramref name="options"/> and attaches it to them: from then on every engine collection built for these options
    /// gets the contributions of the loaded plugins. Nothing is loaded yet: call <see cref="LoadAsync"/>.
    /// </summary>
    /// <param name="options">The options of the workspace (one service per options object).</param>
    /// <param name="trust">Asked before a plugin's code is loaded: <see cref="ApprovalTrustPolicy"/> for the web backend, an explicit choice for the CLI.</param>
    /// <param name="logger">Optional.</param>
    /// <exception cref="InvalidOperationException">These options already have a service.</exception>
    public static PluginService Create(WorkflowDesignerOptions options, ITrustPolicy trust, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(trust);
        if (options.Plugins != null)
        {
            throw new InvalidOperationException("These options already have a plugin service.");
        }

        // The registry the loader fills starts with the steps of the engine (core, the host's own), so a plugin step whose tag is taken is a
        // collision of the plugin at install instead of a step silently missing from every collection.
        StepRegistry registry = new();
        foreach ((string tag, Type type) in EngineServices.Create(options, environment: null, LlmServiceMode.None).GetOrAddStepRegistry().GetRegisteredTypes())
        {
            registry.Add(type, tag);
        }

        string data = options.ResolveDataDirectory();
        // UNC and device paths reach the network and are refused as sources (NugetUserConfig.Validate does it for the settings page; a value of
        // appsettings, of the environment variable or of a settings file edited by hand reaches here unchecked): left out, with a warning.
        IReadOnlyList<string> configured = [.. options.NuGetSources.Where(s => !string.IsNullOrWhiteSpace(s))];
        foreach (string refused in configured.Where(PluginFolder.IsNetworkPath))
        {
            (logger ?? NullLogger.Instance).LogWarning("NuGet source '{Source}' is a network or device path: it is not used for plugins.", refused);
        }

        configured = [.. configured.Where(s => !PluginFolder.IsNetworkPath(s))];
        PluginLoaderOptions loaderOptions = new()
        {
            // The local repository is always a source of the plugins (and only of them: options.NuGetSources, which the C# unit's
            // `requires` use, does not get it). It goes first: what the user uploaded wins over a feed with the same id and version.
            Sources = [RepositoryDirectory(options), .. configured],
            AllowNetwork = true,
            AllowRemote = configured.Any(NugetSource.IsRemote),
            CacheDirectory = new PackageNuget(options).ResolverOptions(allowNetwork: false).CacheDirectory,
            InstallDirectory = Path.Combine(data, "plugins"),
            LegacyStepPackagesDirectory = Path.Combine(data, "step-packages"),
            SourcesOptionName = null
        };
        PluginService service = new(options, registry, loaderOptions, trust, logger ?? NullLogger.Instance);
        options.Plugins = service;
        return service;
    }

    /// <summary>The service attached to <paramref name="options"/>, or null when the host created none.</summary>
    public static PluginService? Of(WorkflowDesignerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options.Plugins;
    }

    /// <summary>The folder of the local repository of <paramref name="options"/>: <c>&lt;data&gt;/nuget-repo</c>.</summary>
    public static string RepositoryDirectory(WorkflowDesignerOptions options) => Path.Combine(options.ResolveDataDirectory(), "nuget-repo");

    /// <summary>Raised after a plugin changed what is registered or installed (on the thread of the operation). The catalog refreshes on it.</summary>
    public event EventHandler<LoadReport>? PluginsChanged;

    /// <summary>The loader's folders and sources (with <see cref="PluginLoaderOptions.Accept"/> set to the tool-name rule).</summary>
    public PluginLoaderOptions LoaderOptions { get; }

    /// <summary>The local repository of <c>.nupkg</c> files (<c>&lt;data&gt;/nuget-repo</c>).</summary>
    public LocalNupkgRepository Repository { get; }

    /// <summary>True when no remote (<c>https</c>) source is configured: installs only read the local repository, folder sources and the cache.</summary>
    public bool Offline => !LoaderOptions.AllowRemote;

    /// <summary>Counts the changes of what is loaded (a cache key for derived listings).</summary>
    public long Revision => Interlocked.Read(ref _revision);

    /// <summary>The plugins of <c>plugins.json</c>.</summary>
    public IReadOnlyList<InstalledPlugin> Installed => _loader.Installed;

    /// <summary>The plugins registered in this process.</summary>
    public IReadOnlyList<LoadedPlugin> Loaded => _loader.Loaded;

    /// <summary>Problems of <c>plugins.json</c> itself.</summary>
    public IReadOnlyList<LoadProblem> StoreProblems => _loader.StoreProblems;

    /// <summary>
    /// The folders searched for folder plugins, in order: explicit, <c>&lt;workspace&gt;/plugins</c>, <c>&lt;workspace&gt;/extensions</c> (the legacy
    /// root: <c>extension.json</c> is read as <c>plugin.json</c>) and <c>&lt;install dir&gt;/plugins</c>.
    /// </summary>
    public IReadOnlyList<PluginRootDto> Roots
    {
        get
        {
            List<PluginRootDto> roots = [];
            void Add(string path, string origin, bool legacy = false)
            {
                string full = Path.GetFullPath(path);
                if (!PluginFolder.IsNetworkPath(full) && !roots.Any(r => string.Equals(r.Path, full, StringComparison.OrdinalIgnoreCase)))
                {
                    roots.Add(new PluginRootDto(full, origin) { Legacy = legacy });
                }
            }

            foreach (string directory in _options.PluginDirectories.Where(d => !string.IsNullOrWhiteSpace(d)))
            {
                Add(directory, PluginScopes.Explicit);
            }

            if (_options.AutoDiscoverPlugins)
            {
                Add(Path.Combine(_options.Workspace, "plugins"), PluginScopes.Workspace);
                // The root of the extension era: a folder with `extension.json` there is read as a plugin (warning `legacy-manifest`) and
                // waits for the user's approval like any other, so a published extension shows up as pending without moving it by hand.
                Add(Path.Combine(_options.Workspace, "extensions"), PluginScopes.Workspace, legacy: true);
                Add(Path.Combine(AppContext.BaseDirectory, "plugins"), PluginScopes.Install);
            }

            return roots;
        }
    }

    /// <summary>Names of the <c>[ResponseType]</c> schemas of the loaded plugins (valid in <c>outputSchema</c> and <c>schema:</c>).</summary>
    public IReadOnlyList<string> ResponseTypeNames => [.. Loaded.SelectMany(p => p.ResponseTypes).Select(r => r.Name).Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>What the loaded plugins contribute, for the engine collections.</summary>
    internal IReadOnlyList<PluginParts> Parts => [.. Loaded.Select(PluginParts.From)];

    /// <summary>
    /// Loads every recorded plugin from its folder or the cache (never from a source), then <see cref="RescanAsync">rescans</see> the roots for
    /// folders that are not recorded yet (they wait for trust unless the policy approves them). Call it when the host starts, before the
    /// catalog is built. Problems are logged and returned.
    /// </summary>
    public async Task<IReadOnlyList<LoadReport>> LoadAsync(CancellationToken cancellationToken = default)
    {
        foreach (string note in _loader.StoreNotes)
        {
            _logger.LogInformation("Plugins ({Folder}): {Note}", LoaderOptions.InstallDirectory, note);
        }

        foreach (LoadProblem problem in _loader.StoreProblems)
        {
            _logger.LogWarning("Plugins ({Folder}): {Code}: {Message}", LoaderOptions.InstallDirectory, problem.Code, problem.Message);
        }

        IReadOnlyList<LoadReport> reports = await PluginTrust.WithCallAsync(new TrustCall(null), () => _loader.LoadInstalledAsync(cancellationToken));
        foreach (LoadReport report in reports)
        {
            Remember(report);
            Log(report);
        }

        PublishSecrets();

        Interlocked.Increment(ref _revision);
        IReadOnlyList<LoadReport> found = await RescanAsync(cancellationToken);
        return [.. reports, .. found];
    }

    /// <summary>
    /// Looks at the plugin roots again: every folder plugin there that <c>plugins.json</c> does not record is installed through the trust
    /// policy (so with <see cref="ApprovalTrustPolicy"/> or <see cref="NeverTrust"/> it only becomes a pending request, read from metadata,
    /// nothing loaded). A root may itself be a plugin folder (it has <c>plugin.json</c> or <c>extension.json</c>). Returns one report per folder looked at.
    /// </summary>
    public async Task<IReadOnlyList<LoadReport>> RescanAsync(CancellationToken cancellationToken = default)
    {
        HashSet<string> recorded = new(Installed.Where(p => p.Folder != null).Select(p => Path.GetFullPath(p.Folder!)), StringComparer.OrdinalIgnoreCase);
        List<LoadReport> reports = [];
        List<PluginProblemDto> ignored = [];
        foreach (PluginRootDto root in Roots)
        {
            foreach (string folder in PluginFolders(root.Path))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (recorded.Contains(folder))
                {
                    continue;
                }

                // A folder of the legacy root whose id is already installed from another folder (the plugin was republished into plugins/,
                // the old copy stayed): it is not offered as an update of that plugin on every rescan, where approving it by mistake would
                // point the plugin back at the old folder. It is reported, and can still be approved by naming it (POST /api/plugins, CLI).
                // (Read again: a folder of an earlier root of this same rescan may have just been installed with that id.)
                if (root.Legacy && PluginFolder.ReadManifest(folder).Manifest is { } manifest
                    && Installed.FirstOrDefault(p => string.Equals(p.Id, manifest.Id, StringComparison.OrdinalIgnoreCase)) is { } owner)
                {
                    string where = owner.Folder != null ? $"the folder '{owner.Folder}'" : $"NuGet ({owner.Version})";
                    string message = $"Legacy folder '{folder}' is ignored: plugin '{owner.Id}' is installed from {where}. Delete the old folder (or approve it by name to switch back).";
                    _logger.LogInformation("Plugins: {Message}", message);
                    ignored.Add(new PluginProblemDto(manifest.Id, manifest.Version, LegacyDuplicateCode, message, folder));
                    reports.Add(new LoadReport { Id = manifest.Id, Version = manifest.Version, Origin = PluginOrigin.Folder, Folder = folder, Problems = [new LoadProblem(LegacyDuplicateCode, message)] });
                    continue;
                }

                PluginInstallResult result = await InstallFolderAsync(folder, id: null, approval: null, cancellationToken);
                reports.Add(result.Report);
            }
        }

        lock (_lock)
        {
            _ignoredFolders = ignored;
        }

        return reports;
    }

    /// <summary>Problem code of a folder of the legacy root that a rescan leaves out because its id is installed from another folder (a warning).</summary>
    public const string LegacyDuplicateCode = "legacy-duplicate";

    /// <summary>
    /// Installs the NuGet plugin <paramref name="id"/> at <paramref name="version"/> (a version or range, never floating). When the trust policy
    /// refuses, nothing is loaded or recorded and <see cref="PluginInstallResult.Pending"/> says what would be loaded; installing again with
    /// <paramref name="approval"/> (its SHA-512 and closure) lets <see cref="ApprovalTrustPolicy"/> approve exactly that.
    /// </summary>
    public async Task<PluginInstallResult> InstallAsync(string id, string version, PluginApproval? approval = null, CancellationToken cancellationToken = default)
    {
        TrustCall call = new(approval);
        LoadReport report = await PluginTrust.WithCallAsync(call, () => _loader.InstallAsync(id, version, cancellationToken));
        return Finish(report, call, rememberInvalid: false);
    }

    /// <summary>
    /// Installs (approves) the folder plugin of <paramref name="folder"/>: its manifest's id, else <paramref name="id"/>, else the folder name. The
    /// whole tree is hashed and approved; the folder is used in place and recorded in <c>plugins.json</c>. The two-step trust is the same as
    /// <see cref="InstallAsync"/> (the folder's tree hash is the <see cref="PluginApproval.Sha512"/>). UNC and device paths are refused.
    /// </summary>
    public async Task<PluginInstallResult> InstallFolderAsync(string folder, string? id = null, PluginApproval? approval = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        TrustCall call = new(approval);
        LoadReport report = await PluginTrust.WithCallAsync(call, () => _loader.InstallFolderAsync(folder, id, cancellationToken));
        return Finish(report, call, rememberInvalid: true);
    }

    /// <summary>Uninstalls <paramref name="id"/>: the next start does not load it; its steps stay registered here until the process restarts.</summary>
    public async Task<RemoveResult> RemoveAsync(string id, CancellationToken cancellationToken = default)
    {
        RemoveResult result = await _loader.RemoveAsync(id, cancellationToken);
        if (!result.Removed)
        {
            // A failed install or a pending request is not in plugins.json but still has a card: dismissing it is a successful removal.
            string trimmed = id?.Trim() ?? string.Empty;
            lock (_lock)
            {
                bool dismissed = _lastReports.Remove(trimmed);
                foreach (string key in _pending.Keys.Where(k => string.Equals(_pending[k].Request.Id, trimmed, StringComparison.OrdinalIgnoreCase)).ToList())
                {
                    _pending.Remove(key);
                    dismissed = true;
                }

                if (dismissed && !_removedWhileLoaded.Contains(trimmed) && !Loaded.Any(p => string.Equals(p.Id, trimmed, StringComparison.OrdinalIgnoreCase)))
                {
                    return new RemoveResult(trimmed, true, false, $"Plugin '{trimmed}' was not installed; its failed or pending entry is dismissed.");
                }
            }

            return result;
        }

        if (result.Removed)
        {
            lock (_lock)
            {
                _lastReports.Remove(result.Id);
                foreach (string key in _pending.Keys.Where(k => string.Equals(_pending[k].Request.Id, result.Id, StringComparison.OrdinalIgnoreCase)).ToList())
                {
                    _pending.Remove(key);
                }

                if (result.RestartRequired)
                {
                    _removedWhileLoaded.Add(result.Id);
                }
            }
        }

        return result;
    }

    /// <summary>The plugins, the problems, the requests waiting for approval, the roots and the folders.</summary>
    public Task<PluginListDto> ListAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Describe());
    }

    /// <summary>The same as <see cref="ListAsync"/>, synchronously.</summary>
    public PluginListDto Describe()
    {
        IReadOnlyList<InstalledPlugin> installed = Installed;
        IReadOnlyDictionary<string, LoadedPlugin> loaded = Loaded.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<PluginRootDto> roots = Roots;
        Dictionary<string, LoadReport> reports;
        List<PendingTrust> pending;
        HashSet<string> removed;
        lock (_lock)
        {
            reports = new(_lastReports, StringComparer.OrdinalIgnoreCase);
            DateTimeOffset oldest = DateTimeOffset.UtcNow - ApprovalTrustPolicy.ShownLifetime;
            pending = [.. _pending.Values.Where(p => p.AskedAtUtc >= oldest).OrderBy(p => p.Request.Id, StringComparer.OrdinalIgnoreCase)];
            removed = new(_removedWhileLoaded, StringComparer.OrdinalIgnoreCase);
        }

        List<PluginDto> plugins = [];
        foreach (InstalledPlugin entry in installed.OrderBy(p => p.Id, StringComparer.OrdinalIgnoreCase))
        {
            plugins.Add(Dto(entry, loaded.GetValueOrDefault(entry.Id), reports.GetValueOrDefault(entry.Id), roots));
        }

        // Folders found by a rescan (or installs) that are not recorded: waiting for trust, or failed.
        foreach (LoadReport report in reports.Values.Where(r => !installed.Any(p => string.Equals(p.Id, r.Id, StringComparison.OrdinalIgnoreCase)) && !removed.Contains(r.Id))
                     .OrderBy(r => r.Id, StringComparer.OrdinalIgnoreCase))
        {
            plugins.Add(Dto(null, loaded.GetValueOrDefault(report.Id), report, roots));
        }

        // A plugin removed while it is loaded stays in the process (load contexts are not collectible): it keeps its card, as restart-required,
        // until the next start.
        foreach (LoadedPlugin gone in Loaded.Where(p => removed.Contains(p.Id) && !plugins.Any(d => string.Equals(d.Id, p.Id, StringComparison.OrdinalIgnoreCase)))
                     .OrderBy(p => p.Id, StringComparer.OrdinalIgnoreCase))
        {
            plugins.Add(Dto(null, gone, null, roots));
        }

        // A legacy folder the last rescan left out (its id is installed from another folder): a note on that plugin and a problem of the list.
        IReadOnlyList<PluginProblemDto> ignored;
        lock (_lock)
        {
            ignored = _ignoredFolders;
        }

        for (int i = 0; i < plugins.Count; i++)
        {
            string id = plugins[i].Id;
            List<string> extra = [.. ignored.Where(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)).Select(p => p.Message)];
            if (extra.Count > 0)
            {
                plugins[i] = plugins[i] with { Notes = [.. plugins[i].Notes, .. extra] };
            }
        }

        List<PluginProblemDto> problems = [.. _loader.StoreProblems.Select(p => new PluginProblemDto(null, null, p.Code, p.Message))];
        foreach (LoadReport report in reports.Values.OrderBy(r => r.Id, StringComparer.OrdinalIgnoreCase))
        {
            problems.AddRange(report.Problems.Select(p => new PluginProblemDto(report.Id, report.Version, p.Code, p.Message, report.Folder)));
        }

        problems.AddRange(ignored);

        return new PluginListDto(
            plugins, problems, [.. pending.Select(TrustRequestDto.From)], roots,
            Path.GetFullPath(LoaderOptions.InstallDirectory), Path.GetFullPath(LoaderOptions.CacheDirectory), Repository.Folder,
            LoaderOptions.Sources, Offline, removed.Count > 0 || plugins.Any(p => p.State == PluginStates.RestartRequired));
    }

    /// <summary>The loaded plugins as DTOs (what the catalog lists).</summary>
    public IReadOnlyList<PluginDto> DescribeLoaded() => [.. Describe().Plugins.Where(p => FindLoaded(p.Id) != null)];

    /// <summary>The loaded plugin <paramref name="id"/> (ignoring case), or null.</summary>
    public LoadedPlugin? FindLoaded(string id) => Loaded.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>The recorded plugin <paramref name="id"/> (ignoring case), or null.</summary>
    public InstalledPlugin? FindInstalled(string id) => Installed.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>The scope of a folder plugin: the root it is in (or is), else <c>explicit</c>.</summary>
    public string ScopeOf(string folder)
    {
        string full = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        foreach (PluginRootDto root in Roots)
        {
            string path = root.Path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(full, path, StringComparison.OrdinalIgnoreCase)
                || string.Equals(Path.GetDirectoryName(full), path, StringComparison.OrdinalIgnoreCase))
            {
                return root.Origin;
            }
        }

        return PluginScopes.Explicit;
    }

    /// <summary>Refreshes <paramref name="catalog"/> every time a plugin changes what is registered.</summary>
    public void Attach(StepCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        PluginsChanged += (_, _) => catalog.Refresh();
    }

    // ── Local repository of .nupkg files ─────────────────────────────────────

    /// <summary>
    /// Adds the <c>.nupkg</c> in <paramref name="content"/> to the local repository (id and version from its nuspec). Nothing is installed or loaded.
    /// A package whose id and version the installed plugin, its lock or the NuGet cache already have with other bytes is refused
    /// (<c>package_conflict</c>, and a file it added is taken out again): installing it would load that other copy, never this one.
    /// </summary>
    /// <exception cref="NupkgException"><c>invalid_nupkg</c>, <c>package_conflict</c>, <c>too_large</c>.</exception>
    public async Task<AddNupkgResultDto> AddNupkgAsync(Stream content, CancellationToken cancellationToken = default)
        => AddNupkgResultDto.From(Checked(await Repository.AddAsync(content, cancellationToken)));

    /// <summary>Adds a <c>.nupkg</c> file of this machine to the local repository (the CLI's <c>plugin repo add</c>), with the check of <see cref="AddNupkgAsync"/>.</summary>
    /// <exception cref="NupkgException">As <see cref="AddNupkgAsync"/>, and <c>invalid_path</c>.</exception>
    public async Task<AddNupkgResultDto> AddNupkgFileAsync(string path, CancellationToken cancellationToken = default)
        => AddNupkgResultDto.From(Checked(await Repository.AddFileAsync(path, cancellationToken)));

    /// <summary>Adds every <c>.nupkg</c> of a folder (at most <see cref="NupkgLimits.MaxFilesPerFolder"/>), each with its result or its error.</summary>
    public async Task<IReadOnlyList<AddNupkgFolderItemDto>> AddNupkgFolderAsync(string folder, CancellationToken cancellationToken = default)
        => [.. (await Repository.AddFolderAsync(folder, cancellationToken)).Select(CheckedItem).Select(i => new AddNupkgFolderItemDto(
            i.File, i.Result is { } r ? AddNupkgResultDto.From(r) : null, i.Error is { } e ? new PluginMessageDto(e.Code, e.Message) : null))];

    /// <summary>The added package, unless installing it would load other bytes (<see cref="PluginLoader.ContentConflict"/>): then it is taken out of the repository again (when this call added it) and refused.</summary>
    private NupkgAddResult Checked(NupkgAddResult added)
    {
        if (_loader.ContentConflict(added.Package.Id, added.Package.Version, added.Package.Sha512) is not { } conflict)
        {
            return added;
        }

        if (!added.AlreadyPresent)
        {
            Repository.Remove(added.Package.Id, added.Package.Version);
        }

        throw new NupkgException("package_conflict", conflict.Message);
    }

    private NupkgFolderItem CheckedItem(NupkgFolderItem item)
    {
        if (item.Result is not { } result)
        {
            return item;
        }

        try
        {
            return item with { Result = Checked(result) };
        }
        catch (NupkgException ex)
        {
            return item with { Result = null, Error = ex };
        }
    }

    /// <summary>The packages of the local repository and the files that are not valid packages.</summary>
    public NupkgRepositoryDto ListRepository()
    {
        NupkgListing listing = Repository.List();
        return new NupkgRepositoryDto(
            Repository.Folder,
            [.. listing.Packages.Select(p => new NupkgPackageDto(p.Id, p.Version, p.Sha512, p.Size, [.. p.Dependencies.Select(d => new NupkgDependencyDto(d.Id, d.Range, d.AvailableIn))]))],
            [.. listing.Problems.Select(p => new PluginMessageDto(p.Code, p.Message))]);
    }

    /// <summary>Removes a package from the local repository (what is installed is not touched). False when it is not there.</summary>
    /// <exception cref="ArgumentException">The id or version is not valid.</exception>
    public bool RemoveFromRepository(string id, string version) => Repository.Remove(id, version);

    // ── Engine collections ───────────────────────────────────────────────────

    /// <summary>
    /// Wires the loaded plugins into an engine collection before the host's registrations: configuration, hooks, templates, tools and response
    /// types (<see cref="PluginWiring.ApplyContributions"/>).
    /// </summary>
    internal void ApplyContributions(IServiceCollection services) => PluginWiring.ApplyContributions(services, Parts, _logger);

    /// <summary>Adds the plugins' step types after the host's registrations: a tag the collection already has keeps its type.</summary>
    internal void AddSteps(IServiceCollection services) => PluginWiring.AddSteps(services, Parts, strict: false);

    // ── Internals ────────────────────────────────────────────────────────────

    private PluginInstallResult Finish(LoadReport report, TrustCall call, bool rememberInvalid)
    {
        if (rememberInvalid || report.Problems.All(p => p.Code != "invalid-package"))
        {
            Remember(report);
        }

        // The loader's word, not «an entry with this version exists»: an older entry of the same version stays when the new content is
        // approved but cannot be loaded, and that is not an install.
        bool installed = report.Approved && report.Recorded;
        if (installed)
        {
            lock (_lock)
            {
                _removedWhileLoaded.Remove(report.Id);
            }
        }

        _logger.LogInformation(
            "Plugin {Id} {Version} ({Origin}): approved {Approved}, installed {Installed}, {Count} step(s) registered, problems: {Problems}.",
            report.Id, report.Version, PluginIdentity.OriginText(report.Origin), report.Approved, installed, report.Registered.Count,
            string.Join(", ", report.Problems.Select(p => p.Code)));
        return new PluginInstallResult(report, report.Approved ? null : call.Pending, installed);
    }

    /// <summary>
    /// Tells the configuration stores which settings of the loaded plugins are secrets (<see cref="PluginSecretFields"/>): the fields their
    /// schemas mark <c>x-secret</c>, so they are encrypted on disk, masked in the API, left out of an export and of the trust hash.
    /// </summary>
    private void PublishSecrets()
    {
        foreach (LoadedPlugin plugin in Loaded)
        {
            PluginParts parts = PluginParts.From(plugin);
            PluginSecretFields.Set(plugin.Id, PluginWiring.SecretPaths(PluginWiring.ConfigurationSchema(parts, _logger)));
        }
    }

    private void Log(LoadReport report)
    {
        foreach (LoadProblem problem in report.Problems)
        {
            _logger.LogWarning("Plugin {Id} {Version}: {Code}: {Message}", report.Id, report.Version, problem.Code, problem.Message);
        }
    }

    /// <summary>
    /// The host's last word before a plugin is registered (<see cref="PluginLoaderOptions.Accept"/>): a tool name that another loaded plugin
    /// already offers refuses the whole plugin (<c>collision</c>, naming both). A tool with the name of one of FileTools or of an MCP server of a
    /// package is not refused: a step that names it is invalid (<c>tool_ambiguous</c>) and the tool list says so.
    /// </summary>
    private IReadOnlyList<LoadProblem> Accept(LoadedPlugin candidate)
    {
        PluginParts parts = PluginParts.From(candidate);
        IReadOnlyList<string> names = [.. PluginWiring.CreateTools(parts, PluginWiring.ContextOf(parts, new ConfigurationBuilder().Build()), _logger)
            .Select(t => t.Name).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase)];
        List<LoadProblem> problems = [];
        lock (_lock)
        {
            foreach (LoadedPlugin other in Loaded.Where(p => !string.Equals(p.Id, candidate.Id, StringComparison.OrdinalIgnoreCase)))
            {
                if (!_toolNames.TryGetValue(other.Id, out IReadOnlyList<string>? theirs))
                {
                    continue;
                }

                foreach (string name in names.Where(n => theirs.Contains(n, StringComparer.OrdinalIgnoreCase)))
                {
                    problems.Add(new LoadProblem("collision",
                        $"Tool '{name}' of plugin '{candidate.Id}' {candidate.Version} ({PluginIdentity.OriginText(candidate.Origin)}) is already offered by "
                        + $"plugin '{other.Id}' {other.Version} ({PluginIdentity.OriginText(other.Origin)}): the plugin is not loaded."));
                }
            }

            // An update of a loaded plugin is offered here too (loaded aside, nothing registered): the loaded version keeps its names until the restart.
            if (problems.Count == 0 && FindLoaded(candidate.Id) == null)
            {
                _toolNames[candidate.Id] = names;
            }
        }

        return problems;
    }

    private PluginDto Dto(InstalledPlugin? entry, LoadedPlugin? loaded, LoadReport? report, IReadOnlyList<PluginRootDto> roots)
    {
        string id = entry?.Id ?? report?.Id ?? loaded!.Id;
        PluginOrigin origin = entry?.Origin ?? report?.Origin ?? loaded!.Origin;
        string version = entry?.Version ?? report?.Version ?? loaded!.Version;
        string? folder = entry?.Folder ?? report?.Folder ?? (origin == PluginOrigin.Folder ? loaded?.Folder : null);
        bool removed;
        lock (_lock)
        {
            removed = _removedWhileLoaded.Contains(id);
        }

        List<LoadProblem> stopping = [.. (report?.Problems ?? []).Where(p => !WarningCodes.Contains(p.Code))];
        string? loadedVersion = loaded != null && !string.Equals(loaded.Version, version, StringComparison.OrdinalIgnoreCase) ? loaded.Version : null;
        string state;
        PluginMessageDto? error = null;
        if (removed || loadedVersion != null || report?.RestartRequired == true)
        {
            state = PluginStates.RestartRequired;
            error = stopping.FirstOrDefault(p => p.Code == "restart-required") is { } restart
                ? new PluginMessageDto(restart.Code, restart.Message)
                : removed && entry == null ? new PluginMessageDto("removed", "Se quitó; desaparecerá al reiniciar.") : null;
        }
        else if (loaded != null)
        {
            state = PluginStates.Loaded;
        }
        else if (stopping.FirstOrDefault(p => p.Code == "not-approved") is { } notApproved)
        {
            state = PluginStates.PendingTrust;
            error = new PluginMessageDto(notApproved.Code, notApproved.Message);
        }
        else
        {
            state = PluginStates.Error;
            error = stopping.FirstOrDefault() is { } first
                ? new PluginMessageDto(first.Code, first.Message)
                : new PluginMessageDto("not-loaded", $"Plugin '{id}' {version} is recorded but was not loaded in this process.");
        }

        PluginContributions? contributions = report?.Contributions;
        PluginParts? parts = loaded != null ? PluginParts.From(loaded) : null;
        IReadOnlyList<PluginStepDto> steps = loaded != null
            ? [.. loaded.Steps.OrderBy(s => s.Tag, StringComparer.Ordinal).Select(s => new PluginStepDto(s.Tag, s.Type.FullName ?? s.Type.Name))]
            : contributions != null
                ? [.. contributions.Steps.Select(s => new PluginStepDto(s.Tag, s.TypeName))]
                : [.. (entry?.Steps ?? []).Select(t => new PluginStepDto(t, string.Empty))];
        IReadOnlyList<PluginHookDto> hooks = loaded != null
            ? [.. loaded.Hooks.Select(h => new PluginHookDto(h.Name, HookKindText(h.Kind), h.Description))]
            : [.. (contributions?.Hooks ?? []).Select(h => new PluginHookDto(h.Name, HookKindText(h.Kind), h.Description))];
        IReadOnlyList<string> responseTypes = loaded != null
            ? [.. loaded.ResponseTypes.Select(r => r.Name)]
            : [.. (contributions?.ResponseTypes ?? []).Select(r => r.Name)];
        IReadOnlyList<string> tools;
        lock (_lock)
        {
            tools = loaded != null && _toolNames.TryGetValue(id, out IReadOnlyList<string>? names) ? names : [];
        }

        IPluginConfiguration? configuration = parts != null ? PluginWiring.CreateConfiguration(parts, _logger) : null;
        PluginExtensionDto? extension = loaded?.Extension is { } driver
            ? new PluginExtensionDto(driver.TypeName, driver.Declared.Entries, driver.Registered.Entries, driver.Missing, driver.Extra)
            : contributions?.Extension is { } named ? new PluginExtensionDto(named.TypeName, [], [], [], []) : null;
        IReadOnlyList<string> rootSections = configuration?.RootSections is { } sections
            ? [.. sections.Where(s => PluginConfigurationRules.Problem(s) == null).Select(s => s.Trim())]
            : [];
        (IReadOnlyList<PluginScriptObjectDto> scriptObjects, IReadOnlyList<string> objectProblems) = parts != null ? PluginScripts.Describe(parts) : ([], []);
        (IReadOnlyList<AITaskAgent.Script.Hosting.ScriptLibrary> scriptLibraries, IReadOnlyList<string> libraryProblems) =
            parts != null ? PluginScripts.LibrariesOf(parts) : ([], []);
        return new PluginDto(
            id, version, PluginIdentity.OriginText(origin), state,
            origin == PluginOrigin.Folder && folder != null ? ScopeOf(folder) : null,
            folder,
            entry?.Sha512,
            entry?.InstalledAtUtc,
            entry?.Description ?? loaded?.Description,
            state == PluginStates.Loaded ? null : error,
            loadedVersion,
            steps, tools, hooks, responseTypes,
            loaded != null ? loaded.TemplateSources.Count > 0 : contributions?.TemplateSources.Count > 0,
            parts != null ? PluginWiring.ConfigurationSchema(parts, _logger) : null,
            rootSections,
            [.. (report?.Problems ?? []).Where(p => WarningCodes.Contains(p.Code)).Select(p => new PluginMessageDto(p.Code, p.Message)),
             .. objectProblems.Select(p => new PluginMessageDto("script-object", p)),
             .. libraryProblems.Select(p => new PluginMessageDto("script-library", p))],
            [.. report?.Notes ?? []])
        {
            Extension = extension,
            ScriptObjects = scriptObjects,
            ScriptLibraries = [.. scriptLibraries.Select(l => l.Name)]
        };
    }

    private static string HookKindText(HookKind kind) => kind switch
    {
        HookKind.StepValidator => "validator",
        HookKind.ResultValidator => "resultValidator",
        _ => "hook"
    };

    private void Remember(LoadReport report)
    {
        lock (_lock)
        {
            _lastReports[report.Id] = report;
            if (report.Approved)
            {
                _pending.Remove(PendingKey(report.Origin, report.Id));
            }
        }
    }

    internal void RecordPending(PendingTrust pending)
    {
        lock (_lock)
        {
            _pending[PendingKey(pending.Request.Origin, pending.Request.Id)] = pending;
        }
    }

    private static string PendingKey(PluginOrigin origin, string id) => PluginIdentity.OriginText(origin) + ":" + id;

    /// <summary>The plugin folders under a root: the root itself when it is one, else each subfolder with a manifest or a DLL at its top.</summary>
    internal static IEnumerable<string> PluginFolders(string root)
    {
        if (!Directory.Exists(root) || PluginFolder.IsNetworkPath(root))
        {
            return [];
        }

        static bool HasManifest(string folder)
            => File.Exists(Path.Combine(folder, PluginFolder.ManifestName)) || File.Exists(Path.Combine(folder, PluginFolder.LegacyManifestName));

        if (HasManifest(root))
        {
            return [Path.GetFullPath(root)];
        }

        try
        {
            return Directory.EnumerateDirectories(root)
                .Where(d => HasManifest(d) || Directory.EnumerateFiles(d, "*.dll").Any())
                .Select(Path.GetFullPath)
                .Order(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>The host's policy, recording each refused request for the call in progress and for <see cref="ListAsync"/>.</summary>
    private sealed class CapturingTrust(ITrustPolicy inner, PluginService owner) : ITrustPolicy
    {
        public async ValueTask<bool> ApproveAsync(TrustRequest request, CancellationToken cancellationToken)
        {
            bool approved = await inner.ApproveAsync(request, cancellationToken);
            if (!approved)
            {
                PendingTrust pending = new(request, PluginTrust.ClosureOf(request), DateTimeOffset.UtcNow);
                if (PluginTrust.Current is { } call)
                {
                    call.Pending = pending;
                }

                owner.RecordPending(pending);
            }

            return approved;
        }
    }
}

/// <summary>Helpers on NuGet source strings.</summary>
internal static class NugetSource
{
    /// <summary>True for an <c>http(s)://</c> source.</summary>
    public static bool IsRemote(string source)
        => source.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || source.StartsWith("http://", StringComparison.OrdinalIgnoreCase);
}
