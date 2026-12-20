using AITaskAgent.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AITaskAgent.LLM.AspNetCore;

/// <summary>
/// Registers the services the LLM configuration endpoints need.
/// </summary>
public static class LlmConfigServiceCollectionExtensions
{
    /// <summary>
    /// Registers what <c>MapLlmConfigEndpoints</c> needs. The stores of <paramref name="configure"/> (<c>EnvironmentFile</c>,
    /// <c>TemplatesFolder</c>) are registered only when the host has not registered its own <see cref="ILlmEnvironmentStore"/> /
    /// <see cref="ILlmTemplateStore"/> before this call. The <c>ILlmService</c> instances are the ones the host registered (any number).
    /// </summary>
    public static IServiceCollection AddLlmConfigEndpoints(this IServiceCollection services, Action<LlmConfigOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        LlmConfigOptions options = new();
        configure?.Invoke(options);

        services.AddSingleton(options);

        // Validation is the framework's (the startup's rules over the registered ILlmService instances); a validator the
        // host registered itself wins.
        services.AddLlmEnvironmentValidator();
        if (!string.IsNullOrWhiteSpace(options.EnvironmentFile))
        {
            services.TryAddSingleton<ILlmEnvironmentStore>(_ => new JsonFileLlmEnvironmentStore(options.EnvironmentFile, options.SectionPath));
        }

        if (!string.IsNullOrWhiteSpace(options.TemplatesFolder))
        {
            services.TryAddSingleton<ILlmTemplateStore>(_ => new FolderLlmTemplateStore(options.TemplatesFolder));
        }

        return services;
    }
}
