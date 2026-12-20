namespace AITaskAgent.Agents;

/// <summary>State of a sub-agent process.</summary>
public enum AgentProcessState
{
    /// <summary>A worker is running one of its activations.</summary>
    Running,

    /// <summary>
    /// A re-activation (an answer, a pending message, a message to a completed process) waits for a free worker slot
    /// (<see cref="AgentCoordinatorOptions.MaxConcurrentAgents"/>); it keeps the flow alive like a running process.
    /// </summary>
    Queued,

    /// <summary>Its last turn asked the user; it resumes when the answer is posted to the session.</summary>
    WaitingUser,

    /// <summary>Its last turn asked the coordinator; it resumes when the principal answers.</summary>
    WaitingCoordinator,

    /// <summary>Finished with a result.</summary>
    Completed,

    /// <summary>Finished with an error (the step failed or threw).</summary>
    Failed,

    /// <summary>Cancelled (by the principal, or because the coordinator ended).</summary>
    Cancelled
}

/// <summary>Who a sub-agent's question is addressed to.</summary>
public enum AgentQuestionTarget
{
    /// <summary>The user, through the host (<see cref="AgentSession.AnswerQuestion"/>).</summary>
    User,

    /// <summary>The principal, through its <see cref="AgentToolNames.AnswerQuestion"/> tool.</summary>
    Coordinator
}

/// <summary>A process as seen in a snapshot.</summary>
public sealed record AgentProcessInfo(
    string ProcessId,
    string AgentName,
    string Task,
    AgentProcessState State,
    int Activations,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt,
    string? Error)
{
    /// <summary>Where its agent comes from: the catalog, the conversation or the library.</summary>
    public AgentOrigin Origin { get; init; } = AgentOrigin.Catalog;

    /// <summary>
    /// The command of the user that launched it (<c>/create-agent</c>), or null when the principal launched it. Such a
    /// process answers the user (<c>CommandCompletedEvent</c>), not the principal.
    /// </summary>
    public string? CommandId { get; init; }

    /// <summary>
    /// The command of the user that launched this agent directly (<c>/name task</c>), or null. Unlike
    /// <see cref="CommandId"/>, the process reports to the principal as the ones it launches do.
    /// </summary>
    public string? LaunchCommandId { get; init; }

    /// <summary>The plan (<see cref="AgentToolNames.RunPlan"/>) this process is a step of, or null.</summary>
    public string? PlanId { get; init; }

    /// <summary>The id of its step in that plan, or null.</summary>
    public string? PlanStepId { get; init; }

    /// <summary>When this process is a plan: what it runs (its steps, with the process of each agent step); null otherwise.</summary>
    public AgentPlanInfo? Plan { get; init; }
}

/// <summary>A question waiting for its answer.</summary>
public sealed record AgentQuestionInfo(
    string FlowId,
    string ProcessId,
    string QuestionId,
    string AgentName,
    AgentQuestionTarget Target,
    string Question,
    DateTimeOffset AskedAt)
{
    /// <summary>
    /// The alternatives offered with a question to the user (2 to 4), or none for an open question and for a question
    /// to the coordinator. The answer is free text whatever was offered.
    /// </summary>
    public IReadOnlyList<string> Options { get; init; } = [];
}

/// <summary>
/// The question the principal asked the user with its own <see cref="AgentToolNames.AskUser"/> and that is still open.
/// It has no process and no answer API: the next user message (<see cref="AgentSession.PostUserMessage"/>) answers it.
/// </summary>
/// <param name="FlowId">The flow.</param>
/// <param name="QuestionId"><c>q-</c> plus 8 hex characters.</param>
/// <param name="Question">The question.</param>
/// <param name="Options">The alternatives offered (2 to 4), or none for an open question.</param>
/// <param name="AskedAt">When the principal asked it.</param>
public sealed record AgentPrincipalQuestionInfo(
    string FlowId,
    string QuestionId,
    string Question,
    IReadOnlyList<string> Options,
    DateTimeOffset AskedAt)
{
    /// <summary>The plan the question asks the user to confirm (<see cref="AgentCoordinatorOptions.PlanConfirmation"/>), or null.</summary>
    public AgentPlanInfo? Plan { get; init; }
}

/// <summary>
/// Point-in-time view of a coordinator session. The pending questions are here as well as in
/// <c>AgentQuestionEvent</c> because the standard event channel drops the oldest events when a subscriber falls behind.
/// <see cref="PendingQuestions"/> are the questions of the processes; the open question of the principal, if any, is
/// <see cref="PrincipalQuestion"/>.
/// </summary>
public sealed record AgentFlowSnapshot(
    string FlowId,
    string CoordinatorName,
    int PrincipalActivations,
    int RunningWorkers,
    bool IsClosed,
    IReadOnlyList<AgentProcessInfo> Processes,
    IReadOnlyList<AgentQuestionInfo> PendingQuestions,
    AgentPrincipalQuestionInfo? PrincipalQuestion = null)
{
    /// <summary>
    /// Why the coordinator closed the flow keeping its state, so that the run ended suspended and resumable; null
    /// while the flow runs, when it ended in any other way, and in the save made while a question of the principal is
    /// open (the flow was not closed).
    /// </summary>
    public AgentCloseReason? CloseReason { get; init; }

    /// <summary>
    /// The agents beyond the catalog this flow can launch: those of its conversation and those of the library (as the
    /// flow last read it), with <see cref="CreatedAgentInfo.Available"/> false for one that no longer fits what the host
    /// allows. Empty when agent creation is off.
    /// </summary>
    public IReadOnlyList<CreatedAgentInfo> CreatedAgents { get; init; } = [];

    /// <summary>
    /// The commands of the user that are running aside (not those that run an agent: they are processes, with
    /// <see cref="AgentProcessInfo.CommandId"/>).
    /// </summary>
    public IReadOnlyList<AgentCommandInfo> Commands { get; init; } = [];
}

/// <summary>An agent of the conversation or of the library, as a snapshot or <c>/agents</c> shows it.</summary>
/// <param name="Name">Its name (launched with <c>launch_agent</c>).</param>
/// <param name="Description">What it does.</param>
/// <param name="Origin">Conversation or Library.</param>
/// <param name="Provider">The provider of its model, when it fixes one; null when it names a profile (<see cref="Profile"/>).</param>
/// <param name="Model">Its model, with <paramref name="Provider"/>.</param>
/// <param name="Tools">Its tools.</param>
/// <param name="Skills">Its skills.</param>
/// <param name="CreatedAt">When it was created.</param>
public sealed record CreatedAgentInfo(
    string Name,
    string Description,
    AgentOrigin Origin,
    string? Provider,
    string? Model,
    IReadOnlyList<string> Tools,
    IReadOnlyList<string> Skills,
    DateTimeOffset CreatedAt)
{
    /// <summary>False when it no longer fits what the host allows (<see cref="Unavailable"/> says why): it cannot be launched.</summary>
    public bool Available => Unavailable == null;

    /// <summary>Why it cannot be launched; null when it can.</summary>
    public string? Unavailable { get; init; }

    /// <summary>The profile it runs on, when it names one instead of a provider and a model.</summary>
    public string? Profile { get; init; }

    /// <summary>Its model as one text: the profile's name, or <c>provider/model</c>.</summary>
    public string ModelText => Profile ?? $"{Provider}/{Model}";

    /// <summary>Whether the user can launch it with <c>/name task</c> (<see cref="AgentSpecification.UserInvocable"/>). True by default.</summary>
    public bool UserInvocable { get; init; } = true;

    /// <summary>Whether the principal is kept from launching it (<see cref="AgentSpecification.DisableModelInvocation"/>). False by default.</summary>
    public bool DisableModelInvocation { get; init; }

    internal static CreatedAgentInfo From(AgentSpecification spec, string? unavailable) =>
        new(spec.Name, spec.Description, spec.Origin, spec.Provider, spec.Model, spec.Tools, spec.Skills, spec.CreatedAt)
        {
            Unavailable = unavailable,
            Profile = spec.Profile,
            UserInvocable = spec.UserInvocable,
            DisableModelInvocation = spec.DisableModelInvocation
        };
}

/// <summary>An agent of the catalog the host gave the coordinator (the agent creator included).</summary>
/// <param name="Name">Its name.</param>
/// <param name="Description">What it does, as the principal reads it.</param>
/// <param name="Tool">The launch tool of the principal (<c>agent_&lt;name&gt;</c>).</param>
public sealed record CatalogAgentInfo(string Name, string Description, string Tool);

/// <summary>
/// What <c>/agents</c> lists (<see cref="Events.CommandCompletedEvent.Data"/>): the agents of the catalog, of the
/// conversation and of the library, each created one with its origin and whether it can be launched now.
/// </summary>
/// <param name="Catalog">The agents of the catalog.</param>
/// <param name="Conversation">The agents created in this conversation.</param>
/// <param name="Library">The agents of the library; null when the flow has no library.</param>
public sealed record AgentListing(
    IReadOnlyList<CatalogAgentInfo> Catalog,
    IReadOnlyList<CreatedAgentInfo> Conversation,
    IReadOnlyList<CreatedAgentInfo>? Library);

/// <summary>A command of the user that is running aside.</summary>
/// <param name="CommandId"><c>c-1</c>, <c>c-2</c>, ... per flow.</param>
/// <param name="Command">Its name, without the slash.</param>
/// <param name="Arguments">The text after the name.</param>
/// <param name="StartedAt">When it started.</param>
public sealed record AgentCommandInfo(string CommandId, string Command, string Arguments, DateTimeOffset StartedAt);

/// <summary>Why the coordinator closed a flow keeping its state (<see cref="AgentFlowSnapshot.CloseReason"/>).</summary>
public enum AgentCloseReason
{
    /// <summary>It only waited for the user for <see cref="AgentCoordinatorOptions.IdleTimeout"/>.</summary>
    Idle,

    /// <summary>
    /// The time limit of the coordinator step (its <c>Timeout</c>) expired: it let what was running finish and
    /// closed. There may be no open question: resuming the flow wakes the principal with what was pending.
    /// </summary>
    StepTimeout
}
