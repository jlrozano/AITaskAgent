using AITaskAgent.NugetLoader;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using WorkflowDesigner.Core.Catalog;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Engine;
using WorkflowDesigner.Core.Execution;
using WorkflowDesigner.Core.Library;
using WorkflowDesigner.Core.Packages;
using WorkflowDesigner.Core.Sessions;
using WorkflowDesigner.Core.Plugins;
using WorkflowDesigner.Core.Validation;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesigner.Core;

/// <summary>Registration of the designer Core in a host (web backend, CLI).</summary>
public static class WorkflowDesignerServiceCollectionExtensions
{
    /// <summary>
    /// Registers, as singletons: <paramref name="options"/>, <see cref="StepCatalog"/>, <see cref="YamlReader"/>,
    /// <see cref="ISecretProtector"/> (unless one is already registered; by default
    /// <see cref="SecretProtectors.ForCurrentUser"/>: since P2 it only reads <c>enc:v1:</c> values and encrypts when no password is
    /// unlocked), <see cref="MasterKeyProvider"/> (unless one is already registered; it takes <see cref="WorkflowDesignerOptions.MasterKey"/>
    /// or <c>WORKFLOW_DESIGNER_KEY</c>), <see cref="PackageStore"/> (creating the workspace's
    /// <c>workflows/</c> and the data folder; disposing the container releases the locks of the open packages),
    /// <see cref="LibraryStore"/> (configurations and templates of <c>library/</c>), <see cref="SecretsManager"/> (unlock, lock and status),
    /// <see cref="ToolCatalog"/>, <see cref="WorkflowValidator"/>, <see cref="RunManager"/>, <see cref="SessionManager"/>
    /// (resolve it at start: it follows the resumes and discards of session runs) and <see cref="WorkspaceMigration"/>.
    /// There is no workspace-wide workspace or configuration store any more: each package has its own
    /// (<see cref="PackageSession.Workspace"/>, <see cref="PackageSession.Config"/>). The engine itself is not registered in
    /// the host: the Core builds its own service collection for the catalog, each validation and each run.
    /// </summary>
    public static IServiceCollection AddWorkflowDesigner(this IServiceCollection services, WorkflowDesignerOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);

        services.AddSingleton(options);
        services.AddSingleton(_ =>
        {
            StepCatalog catalog = StepCatalog.Create(options);
            // The plugins of the workspace (AddPlugins): loading one refreshes this same instance (architecture §25.9).
            PluginService.Of(options)?.Attach(catalog);
            return catalog;
        });
        services.AddSingleton(sp => new YamlReader(sp.GetRequiredService<StepCatalog>()));
        services.TryAddSingleton(_ => SecretProtectors.ForCurrentUser());
        services.TryAddSingleton(_ => new MasterKeyProvider(options.MasterKey));
        services.AddSingleton(sp => new PackageStore(
            options,
            sp.GetRequiredService<YamlReader>(),
            sp.GetRequiredService<ISecretProtector>(),
            sp.GetRequiredService<MasterKeyProvider>(),
            sp.GetService<ILogger<PackageStore>>()));
        services.AddSingleton(sp => new LibraryStore(
            options,
            sp.GetRequiredService<YamlReader>(),
            sp.GetRequiredService<StepCatalog>(),
            sp.GetRequiredService<PackageStore>(),
            sp.GetRequiredService<ISecretProtector>(),
            sp.GetRequiredService<MasterKeyProvider>(),
            sp.GetService<ILogger<LibraryStore>>()));
        services.AddSingleton(sp => new SecretsManager(
            sp.GetRequiredService<MasterKeyProvider>(),
            sp.GetRequiredService<PackageStore>(),
            sp.GetRequiredService<LibraryStore>()));
        services.AddSingleton(sp => new ToolCatalog(sp.GetService<ILoggerFactory>(), options));
        services.AddSingleton(_ => new HookCatalog(options));
        services.AddSingleton(_ => new CodeCompletion(options));
        services.AddSingleton(_ => new WorkflowDesigner.Core.Nuget.PackageNuget(options));
        services.TryAddSingleton(_ => new ProviderModelCatalog());
        services.AddSingleton(sp => new WorkflowValidator(
            sp.GetRequiredService<StepCatalog>(),
            sp.GetRequiredService<YamlReader>(),
            sp.GetRequiredService<PackageStore>(),
            options,
            sp.GetRequiredService<ToolCatalog>(),
            sp.GetRequiredService<HookCatalog>()));
        services.AddSingleton(sp => new RunManager(
            sp.GetRequiredService<StepCatalog>(),
            sp.GetRequiredService<YamlReader>(),
            sp.GetRequiredService<PackageStore>(),
            options,
            sp.GetService<ILogger<RunManager>>(),
            sp.GetRequiredService<ToolCatalog>()));
        services.AddSingleton(sp => new SessionManager(
            sp.GetRequiredService<RunManager>(),
            sp.GetRequiredService<PackageStore>(),
            options,
            sp.GetService<ILogger<SessionManager>>()));
        services.AddSingleton(sp => new WorkspaceMigration(
            sp.GetRequiredService<YamlReader>(),
            sp.GetRequiredService<PackageStore>(),
            sp.GetRequiredService<ISecretProtector>(),
            sp.GetRequiredService<MasterKeyProvider>()));
        return services;
    }

    /// <summary>
    /// Registers the <see cref="PluginService"/> of <paramref name="options"/> (architecture §25.9): created now and attached to the options, so
    /// every engine collection and the <see cref="StepCatalog"/> get the contributions of the loaded plugins. Call it before anything resolves
    /// the catalog, and <see cref="LoadPluginsAsync"/> once the provider is built. A host that opens workspaces with <see cref="WorkspaceHost"/>
    /// sets <see cref="WorkspaceHost.PluginTrust"/> instead.
    /// </summary>
    /// <param name="services">The host's collection.</param>
    /// <param name="options">The same options given to <see cref="AddWorkflowDesigner"/>.</param>
    /// <param name="trust">Asked before a plugin's code is loaded (the web backend: <see cref="ApprovalTrustPolicy"/>; the CLI: <see cref="NeverTrust"/>, or an explicit approval).</param>
    /// <param name="logger">Optional.</param>
    public static IServiceCollection AddPlugins(this IServiceCollection services, WorkflowDesignerOptions options, ITrustPolicy trust, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton(PluginService.Create(options, trust, logger));
        return services;
    }

    /// <summary>
    /// Loads the recorded plugins (from their folders and the cache, never from a source) and rescans the plugin roots when
    /// <see cref="AddPlugins"/> was called; nothing otherwise. The catalog, built before or after, ends up with their steps. Problems are
    /// logged and returned in the reports.
    /// </summary>
    public static async Task<IReadOnlyList<LoadReport>> LoadPluginsAsync(this IServiceProvider provider, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        return provider.GetService<PluginService>() is { } plugins ? await plugins.LoadAsync(cancellationToken) : [];
    }
}
