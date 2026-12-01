using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace WorkflowDesigner.Core.Engine;

/// <summary>
/// What each LLM service the Core can register (<see cref="EngineServices.KnownLlmServices"/>) says about itself
/// (<see cref="ILlmService.Describe"/>): the schema of a provider that uses it and whether its models can be listed. The
/// designer asks the service instead of keeping its own table per service type: the catalog publishes the description,
/// the configuration is validated against it and the listing of models is delegated to it.
/// </summary>
/// <remarks>
/// One instance of each service is created on first use, with a logger that writes nowhere, and kept for the life of
/// the process: describing and listing need nothing but the instance (no engine, no configuration). These instances
/// never run a step; a run registers its own.
/// </remarks>
internal static class LlmServiceDescriptions
{
    private static readonly Lazy<ServiceProvider> Instances = new(() =>
    {
        ServiceCollection services = new();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        foreach (Type type in EngineServices.KnownLlmServices.Values.Distinct())
        {
            // The same way a run registers them (EngineServices.Create), so the same constructor is used.
            services.AddSingleton(type);
        }

        return services.BuildServiceProvider();
    });

    /// <summary>
    /// The service <paramref name="serviceType"/> resolves to (<see cref="EngineServices.CanonicalServiceType"/>: the rule
    /// of a run); null when the Core knows none by that name (a service registered by the host, a typo).
    /// </summary>
    public static ILlmService? Find(string? serviceType)
        => serviceType != null
           && EngineServices.CanonicalServiceType(serviceType) is { } canonical
           && EngineServices.KnownLlmServices.TryGetValue(canonical, out Type? type)
            ? (ILlmService)Instances.Value.GetRequiredService(type)
            : null;

    /// <summary>
    /// The description of the service <paramref name="serviceType"/> resolves to. A service type the Core does not know
    /// is held to <see cref="LlmProviderDescription.Generic"/>, which is what the framework holds a service to when it
    /// says nothing about itself (BaseUrl required, no model listing).
    /// </summary>
    public static LlmProviderDescription Describe(string? serviceType)
        => Find(serviceType)?.Describe() ?? LlmProviderDescription.Generic;

    /// <summary>The <c>ServiceType</c> of a provider entry as the framework reads it: its own, else the provider's name.</summary>
    public static string ServiceTypeOf(string providerName, System.Text.Json.Nodes.JsonObject? provider)
        => Workspace.EnvironmentJson.GetString(provider, "ServiceType") is { Length: > 0 } type ? type : providerName;
}
