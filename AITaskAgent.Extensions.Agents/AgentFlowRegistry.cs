using AITaskAgent.LLM.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;

namespace AITaskAgent.Agents;

/// <summary>
/// Where a host finds the running coordinator sessions by flow id (the run's <c>CorrelationId</c>): to post a user
/// message, answer a sub-agent's question or read a snapshot. Optional: register it with
/// <see cref="AgentCoordinationServiceCollectionExtensions.AddAgentCoordination"/>; without it the coordinator works
/// the same and its session is reachable in process with <see cref="AgentSession.TryGet"/>.
/// </summary>
/// <remarks>
/// A coordinator registers its session when it starts and removes it when it returns, so a flow id that is not here
/// is a flow that has not started its coordinator or has finished it.
/// </remarks>
public sealed class AgentFlowRegistry
{
    private readonly ConcurrentDictionary<string, AgentSession> _sessions = new(StringComparer.Ordinal);

    /// <summary>Flow ids with a running coordinator.</summary>
    public IReadOnlyCollection<string> ActiveFlowIds => [.. _sessions.Keys];

    /// <summary>The running session of <paramref name="flowId"/>.</summary>
    public bool TryGetSession(string flowId, [NotNullWhen(true)] out AgentSession? session)
    {
        ArgumentNullException.ThrowIfNull(flowId);
        return _sessions.TryGetValue(flowId, out session);
    }

    /// <summary>Posts a user message to the flow; false when the flow has no running coordinator or it refused it.</summary>
    public bool PostUserMessage(string flowId, string text) =>
        TryGetSession(flowId, out AgentSession? session) && session.PostUserMessage(text);

    /// <summary>Answers a user question of a process; false when the flow or the question is not waiting for it.</summary>
    public bool AnswerQuestion(string flowId, string processId, string questionId, string answer) =>
        TryGetSession(flowId, out AgentSession? session) && session.AnswerQuestion(processId, questionId, answer);

    /// <summary>
    /// Cancels a process of the flow for the user (<see cref="AgentSession.CancelProcess"/>); false when the flow has no
    /// running coordinator, there is no such process, it had already finished or the coordinator is closing.
    /// </summary>
    public bool CancelProcess(string flowId, string processId) =>
        TryGetSession(flowId, out AgentSession? session) && session.CancelProcess(processId);

    /// <summary>The snapshot of the flow, or null when it has no running coordinator.</summary>
    public AgentFlowSnapshot? GetSnapshot(string flowId) =>
        TryGetSession(flowId, out AgentSession? session) ? session.GetSnapshot() : null;

    internal bool TryRegister(AgentSession session) => _sessions.TryAdd(session.FlowId, session);

    internal void Unregister(AgentSession session) =>
        _sessions.TryRemove(new KeyValuePair<string, AgentSession>(session.FlowId, session));
}

/// <summary>DI registration of the agent coordination services.</summary>
public static class AgentCoordinationServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="AgentFlowRegistry"/>, for agent creation an <see cref="InMemoryConversationAgentRegistry"/> as the
    /// <see cref="IConversationAgentRegistry"/>, and an <see cref="InMemoryAgentResultStore"/> as the
    /// <see cref="IAgentResultStore"/> with its <see cref="AgentResultPurgeService"/>, as singletons (once; a registry or a
    /// store the host registered first wins; <see cref="AddAgentResultStore"/> replaces the store).
    /// </summary>
    public static IServiceCollection AddAgentCoordination(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<AgentFlowRegistry>();
        services.TryAddSingleton<IConversationAgentRegistry, InMemoryConversationAgentRegistry>();
        services.TryAddSingleton<IAgentResultStore>(sp => new InMemoryAgentResultStore(sp.GetService<TimeProvider>()));
        AddPurge(services);
        return services;
    }

    /// <summary>
    /// Registers the <see cref="IAgentResultStore"/> of the processes of each conversation, replacing any registered
    /// before: a <see cref="FileAgentResultStore"/> on <paramref name="directory"/>, or an <see cref="InMemoryAgentResultStore"/>
    /// when it is null; and its <see cref="AgentResultPurgeService"/> (once), with <paramref name="configure"/> applied to
    /// its <see cref="AgentResultStoreOptions"/> (retention and sweep interval). A <see cref="TimeProvider"/> registered
    /// by the host is the clock of both.
    /// </summary>
    public static IServiceCollection AddAgentResultStore(this IServiceCollection services, string? directory = null, Action<AgentResultStoreOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (directory != null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        }

        services.RemoveAll<IAgentResultStore>();
        services.AddSingleton<IAgentResultStore>(sp => directory == null
            ? new InMemoryAgentResultStore(sp.GetService<TimeProvider>())
            : new FileAgentResultStore(directory, sp.GetService<Microsoft.Extensions.Logging.ILogger<FileAgentResultStore>>(), sp.GetService<TimeProvider>()));
        AddPurge(services);
        if (configure != null)
        {
            services.Configure(configure);
        }

        return services;
    }

    private static void AddPurge(IServiceCollection services)
    {
        services.AddOptions<AgentResultStoreOptions>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<Microsoft.Extensions.Hosting.IHostedService, AgentResultPurgeService>(sp => new AgentResultPurgeService(
            sp.GetRequiredService<IAgentResultStore>(),
            sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<AgentResultStoreOptions>>(),
            sp.GetService<Microsoft.Extensions.Logging.ILogger<AgentResultPurgeService>>(),
            sp.GetService<TimeProvider>())));
    }

    /// <summary>Registers a <see cref="FileAgentLibrary"/> on <paramref name="directory"/> as the <see cref="IAgentLibrary"/> (once).</summary>
    /// <param name="services">The services.</param>
    /// <param name="directory">The folder of the library.</param>
    /// <param name="pinModel">
    /// Whether an agent added or updated with a profile is written with the provider and model that profile has at that
    /// moment (<see cref="FileAgentLibrary.PinModel"/>, looked up in the <see cref="ILlmAgentResolver"/>), so that a later
    /// change of the profile does not change it. False (the default): agents keep their profile.
    /// </param>
    public static IServiceCollection AddAgentLibrary(this IServiceCollection services, string directory, bool pinModel = false)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        services.TryAddSingleton<IAgentLibrary>(sp => new FileAgentLibrary(directory, sp.GetService<Microsoft.Extensions.Logging.ILogger<FileAgentLibrary>>())
        {
            PinModel = pinModel
                ? profile => sp.GetService<ILlmAgentResolver>() is { } resolver && resolver.TryGetProfile(profile, out LlmProfile? found)
                             && !string.IsNullOrWhiteSpace(found.Provider.Name)
                    ? new AgentModelChoice(found.Provider.Name!, found.Model)
                    : null
                : null
        });
        return services;
    }

    /// <summary>
    /// Registers the <see cref="AgentCatalog"/> of the agent files of <paramref name="directory"/>
    /// (<see cref="AgentCatalog.LoadDirectory"/>, read when it is first resolved) as a singleton, once; <paramref name="configure"/>
    /// returns it changed, typically with its common tools and skills: <c>c =&gt; c.WithCommon(tools: ["get_current_time"])</c>.
    /// </summary>
    /// <remarks>
    /// The files are not validated against the LLM environment here: that happens when an agent is built
    /// (<see cref="AgentCatalog.ToAgent"/>, <see cref="AgentCoordinatorStep.FromCatalog"/>), with the environment of that moment.
    /// It also replaces the <see cref="ILlmAgentResolver"/> with a <see cref="CatalogLlmAgentResolver"/> over the current
    /// LLM environment, so that a name given to a step (a YAML step's <c>profileName</c>) may be one of the catalog's agents.
    /// </remarks>
    /// <param name="services">The services.</param>
    /// <param name="directory">The folder of the agent files (<c>*.md</c>, not its subfolders).</param>
    /// <param name="configure">Changes the catalog read (its common tools and skills); null keeps it.</param>
    public static IServiceCollection AddAgentsFromDirectory(this IServiceCollection services, string directory, Func<AgentCatalog, AgentCatalog>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        services.TryAddSingleton(_ =>
        {
            AgentCatalog catalog = new(AgentCatalog.LoadDirectory(directory));
            return configure?.Invoke(catalog) ?? catalog;
        });
        services.Replace(ServiceDescriptor.Transient<ILlmAgentResolver>(sp => new CatalogLlmAgentResolver(
            sp.GetService<Microsoft.Extensions.Options.IOptionsMonitor<LlmEnvironment>>()?.CurrentValue ?? new LlmEnvironment(),
            sp.GetRequiredService<AgentCatalog>(),
            () => AgentResolution.FromServices(sp))));
        return services;
    }
}
