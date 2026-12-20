using AITaskAgent.LLM.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace AITaskAgent.ClaudeCode;

/// <summary>Registration helpers for the Claude Code provider.</summary>
public static class ClaudeCodeServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="ClaudeCodeLlmService"/> as an <see cref="ILlmService"/> named <c>claude-code</c>, so a provider
    /// with <c>"ServiceType": "claude-code"</c> resolves to it. It is inserted at the head of the collection: the last
    /// <see cref="ILlmService"/> registered is the one <c>GetService&lt;ILlmService&gt;()</c> returns, and a subscription
    /// provider must never become the default by registration order.
    /// </summary>
    public static IServiceCollection AddClaudeCodeLlmService(this IServiceCollection services)
    {
        if (services.Any(d => d.ServiceType == typeof(ClaudeCodeLlmService)))
            return services;

        services.AddSingleton<ClaudeCodeLlmService>();
        services.Insert(0, ServiceDescriptor.Singleton<ILlmService>(static sp => sp.GetRequiredService<ClaudeCodeLlmService>()));
        return services;
    }
}
