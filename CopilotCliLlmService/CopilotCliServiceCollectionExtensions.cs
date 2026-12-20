using AITaskAgent.LLM.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace AITaskAgent.CopilotCli;

/// <summary>Extension methods that register the Copilot CLI provider in an <see cref="IServiceCollection"/>.</summary>
public static class CopilotCliServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="CopilotCliLlmService"/> as an <see cref="ILlmService"/> named <c>copilot-cli</c>, so a provider with
    /// <c>"ServiceType": "copilot-cli"</c> resolves to it (the binder matches <c>ServiceType</c> to <c>ILlmService.Name</c>). It is inserted at the head
    /// of the collection, as the framework's Claude Code extension does: the last <see cref="ILlmService"/> registered is the one
    /// <c>GetService&lt;ILlmService&gt;()</c> returns, and a subscription provider must never become the default by registration order.
    /// Calling it twice registers the service once.
    /// </summary>
    public static IServiceCollection AddCopilotCliLlmService(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (services.Any(d => d.ServiceType == typeof(CopilotCliLlmService)))
        {
            return services;
        }

        services.AddSingleton<CopilotCliLlmService>();
        services.Insert(0, ServiceDescriptor.Singleton<ILlmService>(static sp => sp.GetRequiredService<CopilotCliLlmService>()));
        return services;
    }
}
