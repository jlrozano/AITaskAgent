using AITaskAgent.Core.Commands;
using AITaskAgent.Observability;
using AITaskAgent.Observability.Events;
using Microsoft.Extensions.Logging;

namespace AITaskAgent.Agents.Events;

/// <summary>
/// Common fields of the coordinator's events. <c>StepName</c> is the coordinator step, <c>CorrelationId</c> the flow id;
/// <see cref="StepPath"/> is the path the process activation runs under (or the coordinator's own path).
/// </summary>
public abstract record AgentEventBase : ProgressEventBase
{
    /// <summary>Step path of the activation the event belongs to.</summary>
    public string? StepPath { get; init; }

    /// <summary>The sub-agent process.</summary>
    public string ProcessId { get; init; } = string.Empty;

    /// <summary>The catalog agent the process runs.</summary>
    public string AgentName { get; init; } = string.Empty;

    /// <inheritdoc/>
    public override void WriteLog(ILogger logger, LogLevel level) =>
        logger.Log(level, IProgressEvent.CommonLogFormat + " process {ProcessId} ({AgentName})",
            EventType, StepName, CorrelationId, ProcessId, AgentName);
}

/// <summary>A worker started an activation of a process (the first one, or a re-activation).</summary>
public sealed record AgentStartedEvent : AgentEventBase
{
    /// <summary>The event type string: <c>agent.started</c>.</summary>
    public const string EventTypeName = "agent.started";

    /// <summary>The task the process was launched with.</summary>
    public string Task { get; init; } = string.Empty;

    /// <summary>1 for the launch; higher for an answer or pending messages.</summary>
    public int Activation { get; init; }

    /// <summary>
    /// The processes whose results the launch handed the agent (<c>inputs</c> of its launch tool), in order; empty when
    /// none. <see cref="Task"/> is the task alone: the results travel in the agent's first message, not here.
    /// </summary>
    public IReadOnlyList<string> Inputs { get; init; } = [];

    /// <summary>The plan (<see cref="AgentToolNames.RunPlan"/>) this process is a step of, or null.</summary>
    public string? PlanId { get; init; }

    /// <summary>The id of its step in that plan, or null.</summary>
    public string? PlanStepId { get; init; }

    /// <inheritdoc />
    public override string EventType => EventTypeName;
}

/// <summary>
/// A plan started (<see cref="AgentToolNames.RunPlan"/>): sent right after the <see cref="AgentStartedEvent"/> of the
/// plan's own process (whose <see cref="AgentEventBase.AgentName"/> is <see cref="AgentPlanEvents.PlanAgentName"/>), with
/// its steps. Each agent step then runs as a process of its own, whose <see cref="AgentStartedEvent"/> carries
/// <see cref="AgentStartedEvent.PlanId"/>; the plan ends with the <see cref="AgentCompletedEvent"/> of its process.
/// </summary>
public sealed record AgentPlanStartedEvent : AgentEventBase
{
    /// <summary>The event type string: <c>agent.plan_started</c>.</summary>
    public const string EventTypeName = "agent.plan_started";

    /// <summary>The plan: its title, its steps (with the process id of each agent step), its brief and inputs.</summary>
    public AgentPlanInfo Plan { get; init; } = new(string.Empty, string.Empty, new AgentPlanStep());

    /// <summary>Whether the user confirmed it before it ran (<see cref="AgentCoordinatorOptions.PlanConfirmation"/>).</summary>
    public bool Confirmed { get; init; }

    /// <inheritdoc />
    public override string EventType => EventTypeName;
}

/// <summary>Constants of the events of a plan.</summary>
public static class AgentPlanEvents
{
    /// <summary>The <see cref="AgentEventBase.AgentName"/> of a plan's own process.</summary>
    public const string PlanAgentName = "plan";
}

/// <summary>A process reached a final state.</summary>
public sealed record AgentCompletedEvent : AgentEventBase
{
    /// <summary>The event type string: <c>agent.completed</c>.</summary>
    public const string EventTypeName = "agent.completed";

    /// <summary>Completed, Failed or Cancelled.</summary>
    public AgentProcessState Status { get; init; }

    /// <summary>From the launch to the final state, waits for answers included.</summary>
    public TimeSpan Duration { get; init; }

    /// <summary>The error text when the process failed; null otherwise.</summary>
    public string? ErrorMessage { get; init; }

    /// <inheritdoc />
    public override string EventType => EventTypeName;
}

/// <summary>A process asked a question and is waiting for its answer.</summary>
public sealed record AgentQuestionEvent : AgentEventBase
{
    /// <summary>The event type string: <c>agent.question</c>.</summary>
    public const string EventTypeName = "agent.question";

    /// <summary>Identifier of the question; the answer or the timeout event carries the same id.</summary>
    public string QuestionId { get; init; } = string.Empty;

    /// <summary>The question text.</summary>
    public string Question { get; init; } = string.Empty;

    /// <summary>User: the host answers through the session; Coordinator: the principal answers.</summary>
    public AgentQuestionTarget Target { get; init; }

    /// <summary>
    /// The alternatives offered with a question to the user (2 to 4), or none for an open question and for a question
    /// to the coordinator.
    /// </summary>
    public IReadOnlyList<string> Options { get; init; } = [];

    /// <inheritdoc />
    public override string EventType => EventTypeName;
}

/// <summary>
/// A question was answered and its process re-activated. Sent when that re-activation starts (after the question's own
/// event, and later than the answer when the activation had to wait for a worker slot).
/// </summary>
public sealed record AgentAnsweredEvent : AgentEventBase
{
    /// <summary>The event type string: <c>agent.answered</c>.</summary>
    public const string EventTypeName = "agent.answered";

    /// <summary>Identifier of the question that was answered.</summary>
    public string QuestionId { get; init; } = string.Empty;

    /// <summary>The text of the answer, as it was given; empty when the flow was restored from a state saved without it.</summary>
    public string Answer { get; init; } = string.Empty;

    /// <summary>Who answered; the question's own target when the answer does not state one.</summary>
    public AgentQuestionTarget Target { get; init; }

    /// <inheritdoc />
    public override string EventType => EventTypeName;
}

/// <summary>A question to the user was not answered within <see cref="AgentCoordinatorOptions.UserQuestionTimeout"/>; the process continues without it.</summary>
public sealed record AgentQuestionTimedOutEvent : AgentEventBase
{
    /// <summary>The event type string: <c>agent.question_timed_out</c>.</summary>
    public const string EventTypeName = "agent.question_timed_out";

    /// <summary>Identifier of the question that was not answered in time.</summary>
    public string QuestionId { get; init; } = string.Empty;

    /// <summary>The <see cref="AgentCoordinatorOptions.UserQuestionTimeout"/> that elapsed.</summary>
    public TimeSpan Timeout { get; init; }

    /// <inheritdoc />
    public override string EventType => EventTypeName;
}

/// <summary>
/// Common fields of the events about the question the principal asks the user with its own <c>ask_user</c>. There is no
/// process: <c>StepName</c> is the coordinator step, <c>CorrelationId</c> the flow id and <see cref="StepPath"/> the path
/// of the activation of the principal the event belongs to.
/// </summary>
public abstract record CoordinatorQuestionEventBase : ProgressEventBase
{
    /// <summary>Step path of the activation of the principal the event belongs to.</summary>
    public string? StepPath { get; init; }

    /// <summary>Identifier of the question.</summary>
    public string QuestionId { get; init; } = string.Empty;

    /// <inheritdoc/>
    public override void WriteLog(ILogger logger, LogLevel level) =>
        logger.Log(level, IProgressEvent.CommonLogFormat + " question {QuestionId}",
            EventType, StepName, CorrelationId, QuestionId);
}

/// <summary>
/// The principal asked the user a question and ended its turn; the flow stays alive until the next user message answers
/// it or it times out. Sent by the tool, before that activation ends. A question asked while another one is open
/// replaces it: the replaced one gets no event of its own.
/// </summary>
public sealed record CoordinatorQuestionEvent : CoordinatorQuestionEventBase
{
    /// <summary>The event type string: <c>coordinator.question</c>.</summary>
    public const string EventTypeName = "coordinator.question";

    /// <summary>The question text.</summary>
    public string Question { get; init; } = string.Empty;

    /// <summary>The alternatives offered (2 to 4), or none for an open question.</summary>
    public IReadOnlyList<string> Options { get; init; } = [];

    /// <summary>
    /// The plan the question asks the user to confirm (<see cref="AgentCoordinatorOptions.PlanConfirmation"/>), with
    /// the process ids its steps will have; null for a question of <see cref="AgentToolNames.AskUser"/>. Choosing the
    /// first option runs it.
    /// </summary>
    public AgentPlanInfo? Plan { get; init; }

    /// <inheritdoc />
    public override string EventType => EventTypeName;
}

/// <summary>
/// A user message answered the open question of the principal. Sent when the principal is about to be re-activated with
/// that message (its <see cref="CoordinatorQuestionEventBase.StepPath"/> is that activation's), so later than the message.
/// The answer that confirms a plan (<see cref="CoordinatorQuestionEvent.Plan"/>) wakes nobody: its event is sent just
/// before the plan starts, with the path of the activation that asked.
/// </summary>
public sealed record CoordinatorAnsweredEvent : CoordinatorQuestionEventBase
{
    /// <summary>The event type string: <c>coordinator.answered</c>.</summary>
    public const string EventTypeName = "coordinator.answered";

    /// <summary>The text of the user message that answered it.</summary>
    public string Answer { get; init; } = string.Empty;

    /// <inheritdoc />
    public override string EventType => EventTypeName;
}

/// <summary>
/// The question of the principal was not answered within <see cref="AgentCoordinatorOptions.UserQuestionTimeout"/>: it
/// was withdrawn and the principal is about to be re-activated with a notice saying so.
/// </summary>
public sealed record CoordinatorQuestionTimedOutEvent : CoordinatorQuestionEventBase
{
    /// <summary>The event type string: <c>coordinator.question_timed_out</c>.</summary>
    public const string EventTypeName = "coordinator.question_timed_out";

    /// <summary>The <see cref="AgentCoordinatorOptions.UserQuestionTimeout"/> that elapsed.</summary>
    public TimeSpan Timeout { get; init; }

    /// <inheritdoc />
    public override string EventType => EventTypeName;
}

/// <summary>
/// Common fields of the events about what the user typed with <c>/</c> and about created agents. There is no process
/// of the catalog behind them: <c>StepName</c> is the coordinator step, <c>CorrelationId</c> the flow id and
/// <see cref="StepPath"/> the coordinator's path.
/// </summary>
public abstract record CoordinatorEventBase : ProgressEventBase
{
    /// <summary>Step path of the coordinator.</summary>
    public string? StepPath { get; init; }

    /// <inheritdoc/>
    public override void WriteLog(ILogger logger, LogLevel level) =>
        logger.Log(level, IProgressEvent.CommonLogFormat, EventType, StepName, CorrelationId);
}

/// <summary>
/// A command the user typed (<c>/name arguments</c>) started. It runs aside: the principal does not see it and is not
/// woken by it. A command that runs an agent (<c>/create-agent</c>) does it in a process of its own, with
/// <see cref="AgentProcessInfo.CommandId"/> set, whose events are the usual ones.
/// </summary>
public sealed record CommandStartedEvent : CoordinatorEventBase
{
    /// <summary>The event type string: <c>command.started</c>.</summary>
    public const string EventTypeName = "command.started";

    /// <summary><c>c-1</c>, <c>c-2</c>, ... per flow.</summary>
    public string CommandId { get; init; } = string.Empty;

    /// <summary>The command's name, without the slash.</summary>
    public string Command { get; init; } = string.Empty;

    /// <summary>The text after the name.</summary>
    public string Arguments { get; init; } = string.Empty;

    /// <inheritdoc />
    public override string EventType => EventTypeName;
}

/// <summary>
/// A command ended. It is for the user, directly: it does not go through the principal. For a command that ran an
/// agent, it is sent when that process ends, with the agent's answer.
/// </summary>
/// <remarks>
/// A client shows it by <see cref="Code"/> (a key of <see cref="AgentCommandCodes"/>, stable across versions), with the
/// values of <see cref="Args"/> in its own sentence and <see cref="Data"/> drawn as it likes. <see cref="Message"/> is
/// the same outcome as English text, for a client that does not know the code.
/// </remarks>
public sealed record CommandCompletedEvent : CoordinatorEventBase
{
    /// <summary>The event type string: <c>command.completed</c>.</summary>
    public const string EventTypeName = "command.completed";

    /// <summary>Id of the command, the same one its <c>command.started</c> event carries.</summary>
    public string CommandId { get; init; } = string.Empty;

    /// <summary>The command's name, without the slash.</summary>
    public string Command { get; init; } = string.Empty;

    /// <summary>Succeeded or Failed.</summary>
    public CommandStatus Status { get; init; }

    /// <summary>What happened, as a key of <see cref="AgentCommandCodes"/>.</summary>
    public string Code { get; init; } = string.Empty;

    /// <summary>The values the outcome names (an agent's <c>name</c>, a <c>processId</c>...), as text; see each code.</summary>
    public IReadOnlyDictionary<string, string> Args { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// The structured result, when there is one: the <c>/</c> entries for <c>/help</c>, an <see cref="AgentListing"/> for
    /// <c>/agents</c>, the <see cref="CreatedAgentInfo"/> of an agent created or saved, the <c>Value</c> of a command of the
    /// host as it gave it (the host keeps it serializable); null otherwise.
    /// </summary>
    public object? Data { get; init; }

    /// <summary>The answer, or what went wrong, for the user, in English.</summary>
    public string? Message { get; init; }

    /// <summary>The process the command ran, when it ran one (<c>/create-agent</c>, or the agent of <c>/name task</c>).</summary>
    public string? ProcessId { get; init; }

    /// <inheritdoc />
    public override string EventType => EventTypeName;
}

/// <summary>
/// The user typed <c>/name</c> with a valid name that is not a command, a skill or an agent of this flow. Nothing reached
/// the principal; <see cref="Entries"/> lists what is available and <c>Args["suggestion"]</c> the nearest name, if any.
/// </summary>
public sealed record SlashInputUnknownEvent : CoordinatorEventBase
{
    /// <summary>The event type string: <c>command.unknown</c>.</summary>
    public const string EventTypeName = "command.unknown";

    /// <summary>The name typed, without the slash.</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>The commands, skills and agents the user can call.</summary>
    public IReadOnlyList<SlashEntry> Entries { get; init; } = [];

    /// <summary><see cref="AgentCommandCodes.Unknown"/>, as <see cref="CommandCompletedEvent.Code"/>.</summary>
    public string Code { get; init; } = AgentCommandCodes.Unknown;

    /// <summary><c>name</c>: the name typed.</summary>
    public IReadOnlyDictionary<string, string> Args { get; init; } = new Dictionary<string, string>();

    /// <summary>The warning as English text.</summary>
    public string? Message { get; init; }

    /// <inheritdoc />
    public override string EventType => EventTypeName;
}

/// <summary>
/// Skills the user called with <c>/name</c> entered the system prompt of the principal for one turn. Sent just before
/// that activation of the principal (whose path is <see cref="CoordinatorEventBase.StepPath"/>).
/// </summary>
public sealed record SkillActivatedEvent : CoordinatorEventBase
{
    /// <summary>The event type string: <c>skill.activated</c>.</summary>
    public const string EventTypeName = "skill.activated";

    /// <summary>The skills activated.</summary>
    public IReadOnlyList<string> Skills { get; init; } = [];

    /// <inheritdoc />
    public override string EventType => EventTypeName;
}

/// <summary>An agent was created (by the agent creator) or saved to the library (<c>/save-agent</c>).</summary>
public sealed record AgentCreatedEvent : CoordinatorEventBase
{
    /// <summary>The event type string: <c>agent.created</c>.</summary>
    public const string EventTypeName = "agent.created";

    /// <summary>The new agent.</summary>
    public string AgentName { get; init; } = string.Empty;

    /// <summary>The agent's description.</summary>
    public string Description { get; init; } = string.Empty;

    /// <summary>Conversation or Library.</summary>
    public AgentOrigin Origin { get; init; }

    /// <summary>The provider of the agent's model, when it fixes one; empty when it names a profile.</summary>
    public string Provider { get; init; } = string.Empty;

    /// <summary>The model the agent uses, with <see cref="Provider"/>; empty when it names a profile.</summary>
    public string Model { get; init; } = string.Empty;

    /// <summary>The profile the agent runs on, when it names one; null when it fixes a provider and a model.</summary>
    public string? Profile { get; init; }

    /// <summary>The names of the agent's tools.</summary>
    public IReadOnlyList<string> Tools { get; init; } = [];

    /// <summary>The names of the agent's skills.</summary>
    public IReadOnlyList<string> Skills { get; init; } = [];

    /// <summary>The process of the creator that created it; null for <c>/save-agent</c>.</summary>
    public string? ProcessId { get; init; }

    /// <summary>The command behind it (<c>/create-agent</c>, <c>/save-agent</c>); null when the principal asked for it.</summary>
    public string? CommandId { get; init; }

    /// <inheritdoc />
    public override string EventType => EventTypeName;
}

/// <summary>
/// The principal presented the result of a process as its answer to the user (<c>present_result</c>): the turn of the
/// principal ends with <see cref="Text"/> as its answer, verbatim, and no text of the model carries it. Sent from inside
/// that activation (its <see cref="AgentEventBase.StepPath"/> is the principal's), before the activation ends.
/// </summary>
/// <remarks>
/// A client shows <see cref="Text"/> as the principal's answer of that activation, as it shows the text the model streams:
/// it is all the principal says in that turn. <see cref="AgentEventBase.ProcessId"/> and
/// <see cref="AgentEventBase.AgentName"/> name the process whose result it is.
/// </remarks>
public sealed record AgentResultPresentedEvent : AgentEventBase
{
    /// <summary>The event type string: <c>agent.result_presented</c>.</summary>
    public const string EventTypeName = "agent.result_presented";

    /// <summary>What the principal wrote before the result (<c>intro</c>); null when it gave none.</summary>
    public string? Intro { get; init; }

    /// <summary>The result of the process, as the agent wrote it.</summary>
    public string Result { get; init; } = string.Empty;

    /// <summary>The whole answer of the turn: <see cref="Intro"/>, a blank line and <see cref="Result"/> (or the result alone).</summary>
    public string Text { get; init; } = string.Empty;

    /// <summary>Whether the process ran in an earlier flow of the conversation (its result came from the <see cref="IAgentResultStore"/>).</summary>
    public bool FromEarlierFlow { get; init; }

    /// <inheritdoc />
    public override string EventType => EventTypeName;
}
