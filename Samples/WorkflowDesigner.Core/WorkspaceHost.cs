using AITaskAgent.NugetLoader;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using WorkflowDesigner.Core.Execution;
using WorkflowDesigner.Core.Library;
using WorkflowDesigner.Core.Packages;
using WorkflowDesigner.Core.Sessions;
using WorkflowDesigner.Core.Plugins;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesigner.Core;

/// <summary>
/// The Core of the workspace that is open, replaceable while the host runs (architecture §13.5). Every service that is bound to
/// the workspace root (<see cref="PackageStore"/>, <see cref="LibraryStore"/>, <see cref="RunManager"/>, <see cref="SessionManager"/>,
/// <see cref="WorkspaceMigration"/>, the catalog, the validator...) lives in one child <see cref="Services"/> container built by
/// <see cref="WorkflowDesignerServiceCollectionExtensions.AddWorkflowDesigner"/> over the options of that workspace; <see cref="OpenAsync"/> builds the container of another
/// workspace and, once it is ready, replaces and disposes the previous one (releasing its package locks).
/// What is not bound to a root is created once and shared by every container: the secret protector and the
/// <see cref="MasterKeyProvider"/>, so the master password that is unlocked stays unlocked when the workspace changes (the
/// verifiers belong to each package and library, not to the password).
/// </summary>
/// <remarks>
/// Hosts that never switch (the CLI, the tests of the Core) keep using <see cref="WorkflowDesignerServiceCollectionExtensions.AddWorkflowDesigner"/>
/// directly. This class does not check that nothing is running: callers (the web backend's switcher) must.
/// </remarks>
public sealed class WorkspaceHost(
    WorkflowDesignerOptions template,
    ISecretProtector protector,
    MasterKeyProvider keys,
    Action<IServiceCollection>? configure = null) : IAsyncDisposable
{
    private readonly object _gate = new();
    private WorkflowDesignerOptions _options = template;
    private ServiceProvider? _services;
    private bool _disposed;

    /// <summary>The container of the open workspace.</summary>
    /// <exception cref="InvalidOperationException">No workspace has been opened yet.</exception>
    public ServiceProvider Services => Volatile.Read(ref _services) ?? throw new InvalidOperationException("No workspace is open yet.");

    /// <summary>Whether a workspace is open.</summary>
    public bool IsOpen => Volatile.Read(ref _services) != null;

    /// <summary>The options of the open workspace (the template, before the first <see cref="OpenAsync"/>).</summary>
    public WorkflowDesignerOptions Options => Volatile.Read(ref _options);

    /// <summary>The open workspace folder.</summary>
    public string Workspace => Options.Workspace;

    /// <summary>The master password shared by every workspace.</summary>
    public MasterKeyProvider Keys => keys;

    /// <summary>
    /// When set, each workspace opened gets its plugins (architecture §25.9): a <see cref="PluginService"/> over its options, with the trust
    /// policy this returns, whose recorded plugins are loaded (and whose plugin roots are rescanned) before the workspace's catalog is built.
    /// The types of the plugins of a workspace opened before stay in the process (they cannot be unloaded) but not in the registry, catalog
    /// or runs of the next one.
    /// </summary>
    public Func<WorkflowDesignerOptions, ITrustPolicy>? PluginTrust { get; init; }

    /// <summary>Logger of the plugins of each workspace (problems at load, installs).</summary>
    public ILogger? PluginLogger { get; init; }

    /// <summary>The service of the open workspace.</summary>
    public T Get<T>() where T : notnull => Services.GetRequiredService<T>();

    /// <summary>
    /// Opens <paramref name="workspace"/>: builds its container (which creates its <c>workflows/</c> and data folders), resolves the
    /// <see cref="SessionManager"/> so that it follows resumes, replaces the current container and disposes the previous one.
    /// Everything but the paths is taken from the options in use (the host's changes to them carry over). When building fails
    /// nothing changes.
    /// </summary>
    public async Task OpenAsync(string workspace, string? dataDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspace);
        ObjectDisposedException.ThrowIf(_disposed, this);

        var options = Options.CloneFor(Path.GetFullPath(workspace), dataDirectory is { Length: > 0 } ? Path.GetFullPath(dataDirectory) : null);
        var services = new ServiceCollection();
        if (PluginTrust is { } trust)
        {
            // Before the container: the catalog it builds already has the steps of the loaded plugins.
            var plugins = PluginService.Create(options, trust(options), PluginLogger);
            await plugins.LoadAsync();
            services.AddSingleton(plugins);
        }

        services.AddSingleton(protector);
        services.AddSingleton(keys);
        configure?.Invoke(services);
        services.AddWorkflowDesigner(options);
        var provider = services.BuildServiceProvider();
        try
        {
            provider.GetRequiredService<PackageStore>();
            provider.GetRequiredService<SessionManager>();
        }
        catch
        {
            await provider.DisposeAsync();
            throw;
        }

        ServiceProvider? previous;
        lock (_gate)
        {
            previous = _services;
            Volatile.Write(ref _options, options);
            Volatile.Write(ref _services, provider);
        }

        if (previous != null)
        {
            await previous.DisposeAsync();
        }
    }

    /// <summary>Disposes the container of the open workspace (releases the package locks, cancels the runs).</summary>
    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        ServiceProvider? current;
        lock (_gate)
        {
            current = _services;
            _services = null;
        }

        if (current != null)
        {
            await current.DisposeAsync();
        }
    }
}
