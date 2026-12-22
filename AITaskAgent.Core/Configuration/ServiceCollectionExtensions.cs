using AITaskAgent.Core.Execution;
using AITaskAgent.Core.Models;
using AITaskAgent.Observability;
using AITaskAgent.Support.Caching;
using AITaskAgent.Support.Template;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AITaskAgent.Configuration;

/// <summary>
/// Extension methods for registering the AITaskAgent core services (no LLM).
/// </summary>
/// <remarks>
/// <c>AddAITaskAgent</c>/<c>UseAITaskAgent</c>, which also register the LLM services, live with
/// the LLM extension (<c>LlmServiceCollectionExtensions</c>, same namespace).
/// </remarks>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Adds the AITaskAgent core services: options, pipeline, event channel, context storage and
    /// factory, template renderer, cache and the <see cref="Core.Abstractions.IStepRegistry"/>.
    /// No LLM services; see <c>AddAITaskAgent</c> for those. Extensions are added with
    /// <see cref="ExtensionServiceCollectionExtensions.AddExtension{TExtension}"/>.
    /// </summary>
    /// <param name="services">Service collection.</param>
    /// <returns>Service collection for chaining.</returns>
    public static IServiceCollection AddAITaskAgentCore(
        this IServiceCollection services)
    {
        // 1. Load basic options
        services.AddOptions<AITaskAgentOptions>()
            .Configure<IConfiguration>((options, config) =>
            {
                config.GetSection(AITaskAgentConfigurationKeys.RootSection).BindEx(options);
            });

        // 2. Register PipelineOptions for IOptions<T>
        services.AddOptions<PipelineOptions>()
            .Configure<IOptions<AITaskAgentOptions>>((pipelineOptions, agentOptions) =>
            {
                pipelineOptions.DefaultPipelineTimeout = agentOptions.Value.Timeouts.DefaultPipelineTimeout;
                pipelineOptions.DefaultStepTimeout = agentOptions.Value.Timeouts.DefaultStepTimeout;
            });

        // 3. Register Pipeline as Singleton
        services.TryAddSingleton<IPipeline>(sp =>
        {
            var pipelineOptions = sp.GetRequiredService<IOptions<PipelineOptions>>().Value;

            // The factory of this provider, not the process-wide static one: with two providers in a
            // process the static one is whichever was built last.
            return new Pipeline(
                pipelineOptions.DefaultPipelineTimeout,
                pipelineOptions.DefaultStepTimeout,
                sp.GetRequiredService<ILoggerFactory>(),
                sp.GetRequiredService<PipelineContextFactory>());
        });

        // 4. Shared Infrastructure
        services.TryAddSingleton<ITemplateRendered, TinyTemplateRendered>();
        services.TryAddSingleton<IEventChannel>(sp =>
        {
            var options = sp.GetRequiredService<IOptions<AITaskAgentOptions>>().Value;
            var logger = sp.GetService<ILogger<EventChannel>>();
            return new EventChannel(
                new EventChannelOptions
                {
                    EventLogLevel = options.Observability.EventLogLevel,
                    ChannelCapacity = options.Observability.EventChannelCapacity
                },
                logger);
        });
        // Built only when something asks for it: UseAITaskAgentCore does when EventTelemetry.Enabled.
        services.TryAddSingleton(sp => new EventTelemetryBridge(
            sp.GetRequiredService<IEventChannel>(),
            sp.GetRequiredService<IOptions<AITaskAgentOptions>>().Value.Observability.EventTelemetry,
            sp.GetService<ILogger<EventTelemetryBridge>>()));
        // Chosen by AITaskAgent:Storage:Context (memory by default); a storage the host registers
        // itself wins: before this call through TryAdd, after it as the last registration.
        services.TryAddSingleton<IPipelineContextStorage>(CreateContextStorage);
        services.TryAddSingleton<PipelineContextFactory>();
        services.TryAddSingleton<ICacheService, MemoryCacheService>();

        // 5. Step registry (singleton instance with the core's [StepTag] steps); extensions add to it
        services.GetOrAddStepRegistry();

        return services;
    }

    /// <summary>
    /// Turns on the event bridge (<see cref="EventTelemetryBridge"/>): the events of the <c>IEventChannel</c> become spans
    /// on the <c>AITaskAgent.Events</c> ActivitySource once <c>UseAITaskAgentCore</c> (or <c>UseAITaskAgent</c>) has run.
    /// The same as <c>AITaskAgent:Observability:EventTelemetry:Enabled = true</c>; the host still adds the exporter and
    /// <c>AddSource("AITaskAgent.Events")</c>.
    /// </summary>
    /// <param name="services">Service collection.</param>
    /// <param name="configure">Adjusts the options (<see cref="EventTelemetryOptions.IncludeContent"/>...); runs after the configuration is bound.</param>
    /// <returns>Service collection for chaining.</returns>
    public static IServiceCollection AddAITaskAgentEventTelemetry(
        this IServiceCollection services,
        Action<EventTelemetryOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        // PostConfigure: after the configuration binding, whatever the order of the registrations.
        services.PostConfigure<AITaskAgentOptions>(options =>
        {
            EventTelemetryOptions telemetry = options.Observability.EventTelemetry;
            telemetry.Enabled = true;
            configure?.Invoke(telemetry);
        });

        return services;
    }

    private static IPipelineContextStorage CreateContextStorage(IServiceProvider sp)
    {
        const string key = AITaskAgentConfigurationKeys.ContextStorage;
        StorageLocationOptions options = sp.GetRequiredService<IOptions<AITaskAgentOptions>>().Value.Storage.Context;

        return options.GetValidatedType(key, StorageLocationOptions.Memory, StorageLocationOptions.File) switch
        {
            StorageLocationOptions.File => new FilePipelineContextStorage(
                options.GetRequiredDirectory(key),
                // Resolved per load, not here: the factory itself depends on this storage.
                () => sp.GetRequiredService<PipelineContextFactory>().NewContext()),
            _ => new InMemoryPipelineContextStorage()
        };
    }

    /// <summary>
    /// Initializes the core's static factories. Call this once after building the ServiceProvider
    /// (<c>UseAITaskAgent</c> calls it).
    /// </summary>
    public static IServiceProvider UseAITaskAgentCore(this IServiceProvider serviceProvider)
    {
        // Process-wide switches, like the ActivitySource and the Meter they gate.
        ObservabilityOptions observability = serviceProvider.GetRequiredService<IOptions<AITaskAgentOptions>>().Value.Observability;
        Core.Base.Telemetry.TracingEnabled = observability.EnableTracing;
        Core.Base.Telemetry.MetricsEnabled = observability.EnableMetrics;
        Core.Base.Telemetry.IncludeContent = observability.IncludeContent;
        Core.Base.Telemetry.MaxContentChars = observability.MaxContentChars;

        // Force singleton creation to initialize services
        _ = serviceProvider.GetRequiredService<IPipeline>();
        _ = serviceProvider.GetRequiredService<PipelineContextFactory>();

        // Opt-in: the bridge subscribes to the channel when it is built, so it has to be built to run.
        if (observability.EventTelemetry.Enabled)
        {
            _ = serviceProvider.GetRequiredService<EventTelemetryBridge>();
        }

        return serviceProvider;
    }
}
