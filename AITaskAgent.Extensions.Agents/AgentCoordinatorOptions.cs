using AITaskAgent.LLM.Skills;
using AITaskAgent.LLM.Tools.Abstractions;

namespace AITaskAgent.Agents;

/// <summary>When a finished sub-agent wakes the principal.</summary>
public enum AgentWakePolicy
{
    /// <summary>Every completion (success, failure or cancellation not requested by the principal) wakes it. The default.</summary>
    EachCompletion,

    /// <summary>Completions are held until no worker is running, then delivered together.</summary>
    AllCompleted
}

/// <summary>How the principal learns the result of a finished sub-agent.</summary>
public enum AgentResultDelivery
{
    /// <summary>
    /// The message names the process (id, agent, task, status) and the principal reads the result with
    /// <see cref="AgentToolNames.ReadResults"/> when it wants it. The default: a long result does not land in the
    /// principal's conversation unless the principal asks for it.
    /// </summary>
    Reference,

    /// <summary>The result (or the error) travels inside the completion message.</summary>
    Inline
}

/// <summary>Limits and policies of an <see cref="AgentCoordinatorStep"/>.</summary>
/// <remarks>
/// Reaching a limit never fails the step: launching beyond <see cref="MaxConcurrentAgents"/> or
/// <see cref="MaxTotalAgents"/> answers the principal's launch tool with an error text, and reaching
/// <see cref="MaxPrincipalActivations"/> logs a warning, stops waking the principal, waits for the running workers and
/// returns the principal's last result.
/// </remarks>
public sealed record AgentCoordinatorOptions
{
    /// <summary>
    /// Most workers running at once. A launch beyond it is refused; a re-activation (an answer, a pending message, a
    /// message to a completed process) waits for a free slot, in arrival order, in state <see cref="AgentProcessState.Queued"/>.
    /// </summary>
    public int MaxConcurrentAgents { get; init; } = 4;

    /// <summary>Most processes launched in one flow.</summary>
    public int MaxTotalAgents { get; init; } = 20;

    /// <summary>Most activations of the principal in one flow, the first one included.</summary>
    public int MaxPrincipalActivations { get; init; } = 20;

    /// <summary>When a completion wakes the principal. User messages and questions to the coordinator always wake it.</summary>
    public AgentWakePolicy WakePolicy { get; init; } = AgentWakePolicy.EachCompletion;

    /// <summary>Whether the result travels by reference (the default) or inline in the completion message.</summary>
    public AgentResultDelivery ResultDelivery { get; init; } = AgentResultDelivery.Reference;

    /// <summary>
    /// How long a question to the user may wait; when set it must be positive (the coordinator's constructor checks it).
    /// Null (the default) is no limit of its own: only the coordinator step's
    /// timeout (and the run's) bounds the wait. When it expires the question is withdrawn, an
    /// <c>AgentQuestionTimedOutEvent</c> is sent and the agent is re-activated with an input saying that no answer
    /// arrived and that it should continue with its best judgement or finish.
    /// </summary>
    public TimeSpan? UserQuestionTimeout { get; init; }

    /// <summary>
    /// How long the coordinator may stay at rest before it closes the flow by itself, keeping its state; when set it
    /// must be positive (the coordinator's constructor checks it). Null (the default): it never closes by itself.
    /// The coordinator is at rest when it only waits for the user: no worker running or queued, the principal not
    /// running and with nothing pending, and a question of the principal open or a process waiting for an answer.
    /// The clock only runs then, and anything that happens starts it again. When it expires the coordinator stops
    /// taking messages, and the run ends suspended (<see cref="AgentCoordinatorStep.RestSuspendMarker"/>) with the
    /// state of the flow in its context, so a host can resume it later (see <see cref="AgentCoordinatorStep"/>).
    /// Unlike <see cref="UserQuestionTimeout"/>, which withdraws the question and goes on, this one keeps it.
    /// It only closes a flow that waits for the user. A flow that is still working when its time is up is closed in
    /// the same way by a finite <c>Timeout</c> of the coordinator step, which first lets what is running finish.
    /// </summary>
    public TimeSpan? IdleTimeout { get; init; }

    /// <summary>
    /// Agents beyond the fixed catalog: the agent creator, the agents of the conversation and of the library, and the
    /// commands that manage them. Null (the default): off, the principal has only its catalog.
    /// </summary>
    public AgentCreationOptions? Creation { get; init; }

    /// <summary>
    /// Tools every sub-agent gets besides its own: those of the catalog, those created in the conversation and those of
    /// the library (not the principal, nor the agent creator). One the agent already has by that name is not added again,
    /// and only the first of two with the same name counts. Each is wrapped like the agent's own tools. A
    /// <c>SuspendTool</c> and the names of the question tools (<see cref="AgentToolNames.IsReservedForAgents"/>) are
    /// refused by the coordinator's constructor. Empty by default.
    /// </summary>
    /// <remarks>
    /// The constructor adds them to the steps of the catalog (a step shared by two coordinators keeps what both add);
    /// a created agent gets them when its step is built. The agent creator is told about them (<c>list_models</c> lists
    /// them apart), so it does not grant them again, and <see cref="AgentToolNames.ListAgents"/> lists them once for all
    /// agents instead of in the capabilities of each one.
    /// </remarks>
    public IReadOnlyList<ITool> SharedTools { get; init; } = [];

    /// <summary>
    /// Skills every sub-agent gets besides its own, under the same rules as <see cref="SharedTools"/>. Like the skills of
    /// a created agent, they are given as auto skills (indexed in its system prompt and read with <c>load_skill</c>),
    /// whatever their invocation: nobody activates a skill for a sub-agent. Empty by default.
    /// </summary>
    public IReadOnlyList<SkillDefinition> SharedSkills { get; init; } = [];

    /// <summary>
    /// Most characters of results a launch may hand an agent with <c>inputs</c> (the sum of the results, without the
    /// headers the coordinator puts around each one). 60 000 by default; null: no limit. When set it must be positive
    /// (the coordinator's constructor checks it).
    /// </summary>
    /// <remarks>
    /// A launch beyond it is refused with an error text that gives the size of each input and the limit, and nothing is
    /// launched: the principal chooses fewer inputs or puts what matters of them in the task. The results are never cut,
    /// because an agent that works from half a document does not know it lacks the rest.
    /// </remarks>
    public int? MaxInputCharacters { get; init; } = 60_000;

    /// <summary>
    /// Where the processes of a conversation are kept beyond its flows (<see cref="IAgentResultStore"/>). Null (the
    /// default): the store of the run's services, if any. Used only when the run has a conversation key
    /// (<see cref="AgentConversation.SetKey"/>): then the process ids are unique in the conversation and the principal
    /// reads the finished processes of its earlier flows, read-only.
    /// </summary>
    public IAgentResultStore? ResultStore { get; init; }

    /// <summary>
    /// A directory of <c>.md</c> templates that replace, file by file, the texts the coordinator sends to models
    /// (<see cref="AgentPromptProvider"/>, names in <see cref="AgentPromptNames"/>). Null (the default): the templates
    /// built into the package. The coordinator's constructor loads it, so a missing directory or an override with an
    /// unknown placeholder fails there.
    /// </summary>
    public string? PromptsDirectory { get; init; }

    /// <summary>
    /// When the user is asked to confirm a plan of the principal (<see cref="AgentToolNames.RunPlan"/>) before it runs:
    /// with more than one agent step (<see cref="PlanConfirmation.MultiStep"/>, the default), always or never. The
    /// question is the principal's own <see cref="AgentToolNames.AskUser"/>, with the plan and two options
    /// (<see cref="AgentPromptNames.PlanOptionRun"/> and <see cref="AgentPromptNames.PlanOptionChange"/>): the run option
    /// starts the plan without waking the principal; any other answer reaches the principal as a user message, so it
    /// revises the plan. A principal whose step does not answer with plain text cannot ask, and its plans run at once.
    /// </summary>
    public PlanConfirmation PlanConfirmation { get; init; } = PlanConfirmation.MultiStep;

    /// <summary>
    /// A directory of YAML workflows (<see cref="AgentWorkflowLoader"/>) the principal can run by name with
    /// <see cref="AgentToolNames.RunPlan"/>, on the same engine as its own plans and with the same restriction: agent
    /// steps, <c>GroupStep</c> and <c>ParallelStep</c> only. Read once per coordinator, the first time a flow needs it;
    /// a missing directory or a file that is not valid is a warning, not a failure. Null (the default): no workflows.
    /// </summary>
    public string? WorkflowsDirectory { get; init; }

    /// <summary>
    /// Commands of the <c>/</c> space the user may not call in the flows of this coordinator, by name: those it answers by
    /// itself (<see cref="AgentCommandNames"/>) and those of the host's <c>ICommandRegistry</c>. They leave the
    /// <c>/</c> menu and <c>/help</c>, and a <c>/name</c> of one is refused (<see cref="AgentCommandCodes.NotUserInvocable"/>)
    /// instead of running. Null or empty (the default): every command is offered.
    /// </summary>
    public IReadOnlySet<string>? DisabledCommands { get; init; }
}
