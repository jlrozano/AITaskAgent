using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Conversation.Storage;
using AITaskAgent.LLM.Resilience;
using AITaskAgent.LLM.Skills;
using AITaskAgent.LLM.Tools.Abstractions;
using AITaskAgent.LLM.Tools.Implementation;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Reflection;

// Same namespace as the core registration, so callers keep finding AddAITaskAgent where it was.
namespace AITaskAgent.Configuration;

/// <summary>
/// Extension methods for registering AITaskAgent with its LLM services.
/// </summary>
public static class LlmServiceCollectionExtensions
{
    /// <summary>
    /// Adds AITaskAgent services to the service collection: the core
    /// (<see cref="ServiceCollectionExtensions.AddAITaskAgentCore"/>) plus the LLM services
    /// (<see cref="AddAITaskAgentLlm"/>).
    /// </summary>
    /// <param name="services">Service collection.</param>
    /// <returns>Service collection for chaining.</returns>
    public static IServiceCollection AddAITaskAgent(
        this IServiceCollection services)
    {
        services.AddAITaskAgentCore();
        services.AddAITaskAgentLlm();
        return services;
    }

    /// <summary>
    /// Adds the LLM services: <see cref="LlmEnvironment"/> binding, conversation storage and
    /// factory, tools, and the context factory that makes the pipeline's default context an
    /// <see cref="LlmPipelineContext"/>. Expects <see cref="ServiceCollectionExtensions.AddAITaskAgentCore"/>
    /// too, which <see cref="AddAITaskAgent"/> calls.
    /// </summary>
    /// <remarks>Sugar for <c>services.AddExtension(new LlmExtension())</c>.</remarks>
    public static IServiceCollection AddAITaskAgentLlm(
        this IServiceCollection services)
        => services.AddExtension(new LlmExtension());

    /// <summary>
    /// Registers <see cref="ILlmEnvironmentValidator"/> (TryAdd: one the host registered itself wins) over the
    /// <see cref="ILlmService"/> instances registered in DI. <see cref="AddAITaskAgentLlm"/> calls it; a host that only
    /// edits the configuration (no pipelines) can call it alone.
    /// </summary>
    public static IServiceCollection AddLlmEnvironmentValidator(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<ILlmEnvironmentValidator>(sp => new LlmEnvironmentValidator(sp.GetServices<ILlmService>()));
        return services;
    }

    /// <summary>The service registrations of <see cref="LlmExtension"/>.</summary>
    internal static void RegisterLlmServices(IServiceCollection services)
    {
        // The same rules as the binding below, without throwing: every problem of an environment at once.
        services.AddLlmEnvironmentValidator();

        // LlmEnvironment, bound through internal Raw models for clean binding
        services.AddSingleton<IConfigureOptions<LlmEnvironment>>(sp =>
            new ConfigureLlmEnvironmentOptions(sp));

        // The profiles and agents by name, always from the current configuration. TryAdd: a resolver the host registers wins.
        services.TryAddTransient<ILlmAgentResolver>(sp => sp.GetRequiredService<IOptionsMonitor<LlmEnvironment>>().CurrentValue);

        // Default contexts must carry a conversation. Replace only the core's own default, so a
        // factory the application registered itself is kept, as TryAdd always allowed.
        var existingFactory = services.FirstOrDefault(d => d.ServiceType == typeof(PipelineContextFactory));
        if (existingFactory is null || existingFactory.ImplementationType == typeof(PipelineContextFactory))
        {
            services.Replace(ServiceDescriptor.Singleton<PipelineContextFactory, LlmPipelineContextFactory>());
        }

        // Chosen by AITaskAgent:Storage:Conversation (memory by default). TryAdd: a storage the host
        // registers itself wins, before this call or after it (the last registration is resolved).
        services.TryAddSingleton<IConversationStorage>(CreateConversationStorage);

        services.AddSingleton<ITools>(AvailableTools.Instance);

        // One circuit breaker per configured provider, shared by every step of the process (BaseLlmStep resolves it
        // through PipelineContext.ServiceProvider). TryAdd: a registry the host registers itself wins.
        services.TryAddSingleton(sp => new LlmCircuitBreakerRegistry(
            sp.GetService<IOptions<AITaskAgentOptions>>()?.Value.CircuitBreaker,
            sp.GetService<ILoggerFactory>(),
            sp.GetService<TimeProvider>()));

        // Tool discovery
        //AddToolDiscovery(services);

        // Conversation factory
        services.AddTransient(sp =>
        {
            var config = sp.GetRequiredService<IOptions<AITaskAgentOptions>>().Value;
            var llmService = sp.GetService<ILlmService>() ?? new NullLlmService();

            return new ConversationContext(
                config.Conversation.MaxTokens,
                llmService.EstimateTokenCount,
                sp.GetService<ILogger<ConversationContext>>(),
                config.Conversation);
        });
    }

    private static IConversationStorage CreateConversationStorage(IServiceProvider sp)
    {
        const string key = AITaskAgentConfigurationKeys.ConversationStorage;
        StorageLocationOptions options = sp.GetRequiredService<IOptions<AITaskAgentOptions>>().Value.Storage.Conversation;

        return options.GetValidatedType(key, StorageLocationOptions.Memory, StorageLocationOptions.File, StorageLocationOptions.Yaml) switch
        {
            StorageLocationOptions.File => new FileConversationStorage(options.GetRequiredDirectory(key)),
            StorageLocationOptions.Yaml => new YamlFileConversationStorage(options.GetRequiredDirectory(key)),
            _ => new InMemoryConversationStorage()
        };
    }

    /// <summary>
    /// Initializes internal static configurations and factories required by AITaskAgent Framework
    /// (<see cref="ServiceCollectionExtensions.UseAITaskAgentCore"/>) and registers the
    /// <see cref="ITool"/> services in <see cref="AvailableTools"/>.
    /// Call this once after building the ServiceProvider.
    /// </summary>
    public static IServiceProvider UseAITaskAgent(this IServiceProvider serviceProvider)
    {
        serviceProvider.UseAITaskAgentCore();

        // Built now so a wrong AITaskAgent:Storage:Conversation fails at startup, not at the first save.
        _ = serviceProvider.GetService<IConversationStorage>();

        // Register the tools
        var localTools = serviceProvider.GetServices<ITool>();
        foreach (var tool in localTools)
        {
            AvailableTools.Instance.Register(tool);
        }

        return serviceProvider;
    }

    private static void AddToolDiscovery(IServiceCollection services)
    {
        var assembly = Assembly.GetEntryAssembly() ?? Assembly.GetExecutingAssembly();

        var toolTypes = SafeGetTypes(assembly)
            .Where(t => typeof(ITool).IsAssignableFrom(t) && !t.IsInterface && !t.IsAbstract);

        foreach (var type in toolTypes)
        {
            if (!services.Any(s => s.ServiceType == typeof(ITool) && s.ImplementationType == type))
            {
                services.AddSingleton(typeof(ITool), type);
            }
        }

    }

    private static Type[] SafeGetTypes(Assembly assembly)
    {
        try { return assembly.GetTypes(); } catch { return []; }
    }

    #region Private Configuration Logic

    private class ConfigureLlmEnvironmentOptions(IServiceProvider sp) : IConfigureOptions<LlmEnvironment>
    {
        public void Configure(LlmEnvironment options)
        {
            var configuration = sp.GetRequiredService<IConfiguration>();
            var section = configuration.GetSection(AITaskAgentConfigurationKeys.LlmProviders);
            var raw = section.GetEx<LlmEnvironmentRaw>();
            if (raw == null)
            {
                return;
            }

            // The rules live in LlmEnvironmentBinder, shared with ILlmEnvironmentValidator: here the first error throws.
            // Skills named by a legacy role are looked up in the skill registry, when the host registered one (AddSkills).
            var skills = sp.GetService<ISkillRegistry>();
            LlmEnvironmentBinder.Bind(
                raw,
                sp.GetServices<ILlmService>().ToList(),
                options,
                LlmEnvironmentBinder.ThrowOnError,
                sp.GetService<ILoggerFactory>()?.CreateLogger(typeof(LlmServiceCollectionExtensions)),
                resolveSkill: name => skills?.GetSkill(name));
        }
    }

    /// <summary>
    /// The section as written. <c>Profiles</c>, <c>DefaultProfile</c> and <c>ProfileDefaults</c> are the keys; <c>Roles</c>,
    /// <c>DefaultRole</c> and <c>RoleDefaults</c> are their former names, still read (with a warning) until 1.0: null means
    /// absent, so the binder can tell which one the file uses (see <see cref="LlmEnvironmentBinder"/>).
    /// </summary>
    internal class LlmEnvironmentRaw
    {
        public Dictionary<string, LlmProviderRaw> Providers { get; set; } = [];
        public Dictionary<string, LlmProfileRaw>? Profiles { get; set; }
        public Dictionary<string, LlmProfileRaw>? Roles { get; set; }
        public string? DefaultProfile { get; set; }
        public string? DefaultRole { get; set; }
        public List<FallbackProviderSettings> FallbackProviders { get; set; } = [];
        public LlmProfileDefaults? ProfileDefaults { get; set; }
        public LlmProfileDefaults? RoleDefaults { get; set; }
    }

    /// <summary>
    /// The section as it is described to a host (<see cref="LlmExtension.ConfigurationType"/>): the current keys only. The
    /// former ones (<c>Roles</c>, <c>DefaultRole</c>, <c>RoleDefaults</c>) and a profile's system prompt and skills are read
    /// (<see cref="LlmEnvironmentRaw"/>) but not advertised.
    /// </summary>
    internal sealed class LlmEnvironmentModel
    {
        public Dictionary<string, LlmProviderRaw> Providers { get; set; } = [];
        public Dictionary<string, LlmProfileModel> Profiles { get; set; } = [];
        public string DefaultProfile { get; set; } = "default";
        public List<FallbackProviderSettings> FallbackProviders { get; set; } = [];
        public LlmProfileDefaults? ProfileDefaults { get; set; }
    }

    /// <summary>A profile entry as it is described (see <see cref="LlmEnvironmentModel"/>).</summary>
    internal sealed class LlmProfileModel
    {
        public string? Provider { get; set; }
        public string? Model { get; set; }
        public LlmInferenceSettings? Inference { get; set; }
        public List<FallbackProviderSettings>? Fallbacks { get; set; }
    }

    internal class LlmProviderRaw
    {
        public string? BaseUrl { get; set; }
        public string? ApiKey { get; set; }
        public string? ApiVersion { get; set; }
        public string? ServiceType { get; set; }
        public LlmInferenceSettings? Inference { get; set; }
        public List<LlmModelSettings> Models { get; set; } = [];
        public LlmCircuitBreakerSettings? CircuitBreaker { get; set; }
    }

    /// <summary>
    /// An entry of <c>Profiles</c> (or of the legacy <c>Roles</c>). <see cref="SystemPrompt"/> and <see cref="Skills"/> are
    /// read only to honour a legacy <c>Roles</c> entry (an agent without a name) and to warn when a <c>Profiles</c> entry
    /// carries them: a profile has neither.
    /// </summary>
    internal class LlmProfileRaw
    {
        public string? Provider { get; set; }
        public string? Model { get; set; }
        public string? SystemPrompt { get; set; }
        public LlmInferenceSettings? Inference { get; set; }
        public List<FallbackProviderSettings>? Fallbacks { get; set; }

        /// <summary>Names of the legacy role's skills, looked up in the <see cref="ISkillRegistry"/> (see <see cref="LlmAgent.Skills"/>).</summary>
        public List<string>? Skills { get; set; }
    }

    #endregion
}
