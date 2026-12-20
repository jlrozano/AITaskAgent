using AITaskAgent.Agents;
using AITaskAgent.Core.Commands;

namespace KitsDemo.Agents;

/// <summary>
/// What a host plugs into the agent-flow endpoints: the catalog it offers and how one flow is built. The sessions,
/// the background runner and the HTTP + SSE transport know nothing else about the host.
/// </summary>
public interface IAgentFlowFactory
{
    /// <summary>The agents a flow can launch, as <c>GET /catalog</c> lists them.</summary>
    IReadOnlyList<AgentFlowAgentInfo> Agents { get; }

    /// <summary>Whether <see cref="AgentFlowOptions.Simulated"/> is honoured (a scripted model, no cost).</summary>
    bool SimulatedAvailable { get; }

    /// <summary>Whether <see cref="AgentFlowOptions.Creation"/> is honoured: the host lets flows create agents.</summary>
    bool CreationAvailable { get; }

    /// <summary>
    /// The <c>/</c> space a flow started now would have (commands of the coordinator, skills and the agents of its
    /// catalog), sorted by name, for the <c>/</c> menu of the client. It builds no model and calls none.
    /// </summary>
    /// <param name="creation">With agent creation on (it adds <c>/agents</c>, <c>/create-agent</c>, <c>/delete-agent</c>, <c>/save-agent</c>).</param>
    /// <param name="language">The language of the client, for the descriptions (<see cref="Describe"/>).</param>
    /// <param name="services">The services of the request (the skills of the host).</param>
    IReadOnlyList<SlashEntry> GetSlashEntries(bool creation, UiLanguage language, IServiceProvider services);

    /// <summary>
    /// An entry of the <c>/</c> space as the client shows it: the coordinator describes its own commands in English, and
    /// the host may put them in its language. Applied to <see cref="GetSlashEntries"/>, to the agents the menu adds, to the
    /// entries of <c>/help</c> and to those of <c>command.unknown</c>. By default, the entry as it is.
    /// </summary>
    /// <param name="entry">The entry as the coordinator (or the session) built it.</param>
    /// <param name="language">The language of the client (of the request, or of the flow the entry belongs to).</param>
    SlashEntry Describe(SlashEntry entry, UiLanguage language) => entry;

    /// <summary>
    /// Builds the coordinator of one flow, or says why it cannot start. Runs inside the POST, before anything is
    /// started, so it must not call a model. The steps must be new on every call: a principal belongs to one coordinator.
    /// </summary>
    /// <param name="request">The user's text and the options of the request.</param>
    /// <param name="requestServices">The services of the HTTP request (scoped services, such as options snapshots, resolve here).</param>
    AgentFlowBuild Build(AgentFlowRequest request, IServiceProvider requestServices);
}

/// <summary>An agent of the catalog.</summary>
public sealed record AgentFlowAgentInfo(string Name, string Description);

/// <summary>The message that starts a flow.</summary>
public sealed record AgentFlowRequest(string Text, AgentFlowOptions Options);

/// <summary>The <c>options</c> of <c>POST /messages</c>; they only count when the message starts a flow.</summary>
public sealed record AgentFlowOptions
{
    private static readonly AgentCoordinatorOptions Defaults = new();

    /// <summary>A scripted model instead of a real one.</summary>
    public bool Simulated { get; init; }

    /// <summary>Profile (or agent) name; null: the default profile of the configuration.</summary>
    public string? Profile { get; init; }

    /// <summary>
    /// Agent creation on (the default): the agent creator in the catalog, <c>/create-agent</c> and the other commands of
    /// created agents, and <c>launch_agent</c> for the agents of the conversation and of the library. Ignored when the
    /// host does not offer it (<see cref="IAgentFlowFactory.CreationAvailable"/>).
    /// </summary>
    public bool Creation { get; init; } = true;

    public AgentWakePolicy WakePolicy { get; init; } = Defaults.WakePolicy;

    public AgentResultDelivery ResultDelivery { get; init; } = Defaults.ResultDelivery;

    public int MaxConcurrentAgents { get; init; } = Defaults.MaxConcurrentAgents;

    /// <summary>Seconds a question to the user may wait; 0: no limit of its own.</summary>
    public int QuestionTimeoutSeconds { get; init; }

    /// <summary>Seconds a flow may only wait for the user before it is put to rest; 0: the host's configuration.</summary>
    public int IdleTimeoutSeconds { get; init; }

    /// <summary>
    /// Seconds the coordinator step may run before it closes the flow keeping its state, once what is running has
    /// finished; 0: the host computes it from the limits of the run and of a step.
    /// </summary>
    public int CoordinatorTimeoutSeconds { get; init; }

    /// <summary>
    /// The language of the client, from the request's <c>Accept-Language</c> header (never from the JSON options): the texts
    /// the demo writes for the flow (its errors, the scripted model, the coordinator's own prompts) follow it.
    /// </summary>
    public UiLanguage Language { get; init; }

    /// <summary>These options as the coordinator takes them (the limits not offered to the client keep their defaults).</summary>
    /// <param name="idleTimeout">The rest limit the host resolved for this flow; null: the coordinator never closes by itself.</param>
    /// <param name="creation">What the host lets this flow create, or null with creation off.</param>
    public AgentCoordinatorOptions ToCoordinatorOptions(TimeSpan? idleTimeout = null, AgentCreationOptions? creation = null) => new()
    {
        WakePolicy = WakePolicy,
        ResultDelivery = ResultDelivery,
        MaxConcurrentAgents = MaxConcurrentAgents,
        UserQuestionTimeout = QuestionTimeoutSeconds > 0 ? TimeSpan.FromSeconds(QuestionTimeoutSeconds) : null,
        IdleTimeout = idleTimeout,
        Creation = creation,
    };
}

/// <summary>A flow ready to run.</summary>
/// <param name="Coordinator">The coordinator step, with its principal and agents, built for this flow only.</param>
/// <param name="Simulated">Whether a scripted model answers.</param>
/// <param name="Provider">Provider name, for <c>flow.started</c>.</param>
/// <param name="Model">Model name, for <c>flow.started</c>.</param>
/// <param name="Profile">Profile name, or null when no configured profile is used.</param>
/// <param name="TokenCounter">Token estimate of the provider, for the conversation of the principal.</param>
/// <param name="FlowTimeout">Limit of the whole run.</param>
/// <param name="StepTimeout">Limit of a step that declares none.</param>
/// <param name="Redactor">
/// The secrets of the environment the flow runs in (every API key it could reach, fallbacks included): none of them may
/// reach a text sent to the client. Null: none.
/// </param>
/// <param name="Language">The language of the client that started the flow: the texts the host writes for it follow it.</param>
public sealed record AgentFlowPlan(
    AgentCoordinatorStep Coordinator,
    bool Simulated,
    string Provider,
    string Model,
    string? Profile,
    Func<string, int> TokenCounter,
    TimeSpan FlowTimeout,
    TimeSpan StepTimeout,
    AgentFlowRedactor? Redactor = null,
    UiLanguage Language = UiLanguage.En);

/// <summary>Why a flow cannot start: an HTTP status and the <c>{ code, message }</c> body.</summary>
public sealed record AgentFlowError(int Status, string Code, string Message);

/// <summary>The outcome of <see cref="IAgentFlowFactory.Build"/>: a plan or an error.</summary>
public sealed record AgentFlowBuild
{
    private AgentFlowBuild(AgentFlowPlan? plan, AgentFlowError? error)
    {
        Plan = plan;
        Error = error;
    }

    public AgentFlowPlan? Plan { get; }

    public AgentFlowError? Error { get; }

    public static AgentFlowBuild Ready(AgentFlowPlan plan) => new(plan, null);

    public static AgentFlowBuild Rejected(int status, string code, string message) => new(null, new AgentFlowError(status, code, message));
}
