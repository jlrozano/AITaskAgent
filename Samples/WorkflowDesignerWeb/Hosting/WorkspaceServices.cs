using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using WorkflowDesigner.Core;
using WorkflowDesigner.Core.Catalog;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Engine;
using WorkflowDesigner.Core.Execution;
using WorkflowDesigner.Core.Library;
using WorkflowDesigner.Core.Nuget;
using WorkflowDesigner.Core.Packages;
using WorkflowDesigner.Core.Sessions;
using WorkflowDesigner.Core.Plugins;
using WorkflowDesigner.Core.Validation;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesignerWeb.Hosting;

/// <summary>
/// How the web backend gets the services that belong to the open workspace (architecture §13.5). The endpoints keep asking for
/// <c>PackageStore</c>, <c>RunManager</c>... as parameters; those types are not singletons of the backend's container but of
/// the <see cref="WorkspaceHost"/>'s, and each request is handed a view of its services (<see cref="WorkspaceRequestServices"/>)
/// that looks them up in the host at that moment. Opening another workspace therefore needs no change in any endpoint.
/// </summary>
public static class WorkspaceServices
{
    /// <summary>The types that live and die with a workspace.</summary>
    public static readonly IReadOnlyList<Type> Bound =
    [
        typeof(WorkflowDesignerOptions), typeof(StepCatalog), typeof(YamlReader), typeof(PackageStore), typeof(LibraryStore),
        typeof(SecretsManager), typeof(ToolCatalog), typeof(WorkflowValidator), typeof(RunManager), typeof(SessionManager),
        typeof(WorkspaceMigration), typeof(PackageTrust), typeof(HookCatalog), typeof(CodeCompletion), typeof(PackageNuget), typeof(PluginService)
    ];

    private static readonly HashSet<Type> BoundSet = [.. Bound];

    /// <summary>
    /// Registers the host, the switcher and the bound types. A bound type resolved straight from the backend's container
    /// (tests, start-up) comes from the host too; requests do not go through this path (see <see cref="WorkspaceRequestServices"/>).
    /// </summary>
    public static IServiceCollection AddWorkspaceHost(this IServiceCollection services, WorkflowDesignerOptions options)
    {
        services.TryAddSingleton<ISecretProtector>(_ => SecretProtectors.ForCurrentUser());
        services.TryAddSingleton(_ => new MasterKeyProvider(options.MasterKey));
        services.AddSingleton(sp =>
        {
            var loggers = sp.GetRequiredService<ILoggerFactory>();
            return new WorkspaceHost(
                options,
                sp.GetRequiredService<ISecretProtector>(),
                sp.GetRequiredService<MasterKeyProvider>(),
                child =>
                {
                    child.AddSingleton(loggers);
                    child.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
                    child.AddSingleton<PackageTrust>();
                })
            {
                // Plugins (architecture §25.9): per workspace, approved in two steps from the API.
                PluginTrust = _ => new ApprovalTrustPolicy(),
                PluginLogger = loggers.CreateLogger("WorkflowDesigner.Plugins")
            };
        });
        // Not bound to a workspace (its cache is keyed by service, URL and a hash of the key): it lives in the backend's container. Without this
        // registration the endpoint that lists a provider's models takes the parameter for a request body and answers 400.
        services.TryAddSingleton(_ => new ProviderModelCatalog());
        foreach (var type in Bound)
        {
            services.AddTransient(type, sp => sp.GetRequiredService<WorkspaceHost>().Services.GetRequiredService(type));
        }

        return services;
    }

    /// <summary>Wraps each request's services so that the bound types come from the current workspace.</summary>
    public static IApplicationBuilder UseWorkspaceServices(this IApplicationBuilder app) =>
        app.Use((context, next) =>
        {
            context.RequestServices = new WorkspaceRequestServices(context.RequestServices, context.RequestServices.GetRequiredService<WorkspaceHost>());
            return next(context);
        });

    internal static bool IsBound(Type type) => BoundSet.Contains(type);
}

/// <summary>
/// The service provider of one request: <see cref="WorkspaceServices.Bound"/> types come from the <see cref="WorkspaceHost"/>
/// as it is at that moment, everything else from the request's own provider. Resolving the bound ones through the
/// request scope instead would make it dispose a store or a run manager at the end of the request.
/// </summary>
internal sealed class WorkspaceRequestServices(IServiceProvider inner, WorkspaceHost host) : IServiceProvider, ISupportRequiredService
{
    public object? GetService(Type serviceType)
        => WorkspaceServices.IsBound(serviceType) ? host.Services.GetService(serviceType) : inner.GetService(serviceType);

    public object GetRequiredService(Type serviceType)
        => WorkspaceServices.IsBound(serviceType)
            ? host.Services.GetRequiredService(serviceType)
            : inner.GetRequiredService(serviceType);
}
