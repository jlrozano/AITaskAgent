using AITaskAgent.LLM.Conversation.Context;
using System.Diagnostics;

namespace AITaskAgent.Agents;

/// <summary>A question a process asked, from the turn that asked it until it is answered, times out or the process ends.</summary>
internal sealed class PendingQuestion(string questionId, AgentQuestionTarget target, string text, string stopText, int activation)
{
    public string QuestionId { get; } = questionId;

    public AgentQuestionTarget Target { get; } = target;

    public string Text { get; } = text;

    /// <summary>The alternatives offered with a question to the user (2 to 4), or none for an open question.</summary>
    public IReadOnlyList<string> Options { get; init; } = [];

    /// <summary>The text the ask tool ended the turn with: the turn asked this question only if its result is that cut.</summary>
    public string StopText { get; } = stopText;

    /// <summary>The activation whose turn asked it (the path of the question event).</summary>
    public int Activation { get; } = activation;

    public DateTimeOffset AskedAt { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// How long it had already waited before the flow that asked it was closed at rest (zero for a question asked in
    /// this execution): a restored question gets what was left of its timeout, not a whole one.
    /// </summary>
    public TimeSpan WaitedBefore { get; init; }

    /// <summary>When this object was created: from here the wait of this execution counts.</summary>
    public DateTimeOffset CountingSince { get; } = DateTimeOffset.UtcNow;

    /// <summary>The timeout of a user question (<see cref="AgentCoordinatorOptions.UserQuestionTimeout"/>), cancelled once it no longer waits.</summary>
    public CancellationTokenSource? Timer { get; set; }

    /// <summary>A question to the coordinator already shown to the principal in some activation.</summary>
    public bool Offered { get; set; }

    /// <summary>
    /// Completed once the question event has been sent: the re-activation an answer starts waits for it, so the answer
    /// and start events of the next activation never come out before the question they follow.
    /// </summary>
    public TaskCompletionSource Announced { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

/// <summary>
/// The question the principal asked the user with its own <see cref="AgentToolNames.AskUser"/>, from the tool call that
/// asked it until a user message answers it, it times out or another question replaces it.
/// </summary>
internal sealed class PrincipalQuestion(string questionId, string text, IReadOnlyList<string> options, int activation)
{
    public string QuestionId { get; } = questionId;

    public string Text { get; } = text;

    /// <summary>The alternatives offered (2 to 4), or none for an open question.</summary>
    public IReadOnlyList<string> Options { get; } = options;

    /// <summary>The activation of the principal that asked it (the path of the question event).</summary>
    public int Activation { get; } = activation;

    public DateTimeOffset AskedAt { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>How long it had already waited before the flow that asked it was closed at rest (see <see cref="PendingQuestion.WaitedBefore"/>).</summary>
    public TimeSpan WaitedBefore { get; init; }

    /// <summary>When this object was created: from here the wait of this execution counts.</summary>
    public DateTimeOffset CountingSince { get; } = DateTimeOffset.UtcNow;

    /// <summary>Its timeout (<see cref="AgentCoordinatorOptions.UserQuestionTimeout"/>), cancelled once it no longer waits.</summary>
    public CancellationTokenSource? Timer { get; set; }

    /// <summary>
    /// The plan this question asks the user to confirm (<see cref="AgentCoordinatorOptions.PlanConfirmation"/>), or null
    /// for a question the principal asked with <see cref="AgentToolNames.AskUser"/>.
    /// </summary>
    public AgentPlanInfo? Plan { get; init; }
}

/// <summary>
/// A question of the principal that is no longer open and whose closing event has not been sent yet: answered by a
/// user message (<paramref name="Answer"/> is its text) or timed out (<paramref name="Answer"/> is null).
/// </summary>
internal sealed record PrincipalQuestionClosure(PrincipalQuestion Question, string? Answer);

/// <summary>A re-activation waiting for a free worker slot (or started at once when there is one).</summary>
internal sealed record Activation(string Message, PendingQuestion? Answered, AgentQuestionTarget? AnsweredBy, bool TimedOut)
{
    /// <summary>The answer as it was given, without the messages of the inbox <see cref="Message"/> may add; null when it is not an answer.</summary>
    public string? Answer { get; init; }
}

/// <summary>
/// One launched sub-agent: its conversation (owned by the session and reused by every activation), its inbox and its
/// state. Every mutable member is read and written under the session's lock; the conversation is only touched by the
/// one worker activation the session allows at a time.
/// </summary>
internal sealed class AgentProcess(string processId, AgentCatalogEntry definition, string task, ConversationContext conversation, CancellationToken sessionToken)
{
    public string ProcessId { get; } = processId;

    public AgentCatalogEntry Definition { get; } = definition;

    public string Task { get; } = task;

    public ConversationContext Conversation { get; } = conversation;

    /// <summary>Cancels this process only; linked to the session's token, so ending the coordinator cancels it too.</summary>
    public CancellationTokenSource Cancellation { get; } = CancellationTokenSource.CreateLinkedTokenSource(sessionToken);

    /// <summary>Messages sent while it runs, not yet delivered.</summary>
    public List<string> Inbox { get; } = [];

    /// <summary>
    /// Every message the principal sent it after its task (<see cref="AgentToolNames.SendMessage"/>), in order:
    /// <see cref="AgentToolNames.ReadResults"/> shows them with the task, so the principal knows what it asked since.
    /// </summary>
    public List<string> Messages { get; } = [];

    /// <summary>The processes whose results it was launched with (<c>inputs</c>), in order; empty when none.</summary>
    public IReadOnlyList<string> Inputs { get; init; } = [];

    /// <summary>
    /// The principal read its final result (<see cref="AgentToolNames.ReadResults"/>) after it ended, before the
    /// notice of that end reached it; reset when a message re-activates it.
    /// </summary>
    public bool ResultRead { get; set; }

    /// <summary>
    /// Messages a tool of the current turn appended to its result. They count as delivered only when the turn ends with
    /// an answer the model wrote after them; a turn cut right after that tool batch puts them back in <see cref="Inbox"/>.
    /// </summary>
    public List<string> DeliveredThisTurn { get; } = [];

    public AgentProcessState State { get; set; } = AgentProcessState.Running;

    public int Activations { get; set; }

    public DateTimeOffset StartedAt { get; init; } = DateTimeOffset.UtcNow;

    public DateTimeOffset? EndedAt { get; set; }

    /// <summary>The final text of the last completed activation (readable for the whole flow).</summary>
    public string? Result { get; set; }

    public string? Error { get; set; }

    /// <summary>The exception behind <see cref="Error"/>, when the worker caught one: only for the log of its end.</summary>
    public Exception? Fault { get; set; }

    /// <summary>
    /// The span its <c>Agent.&lt;name&gt;</c> spans hang from: what launched it (<see cref="AgentTelemetry.LaunchContext"/>).
    /// Every worker of the process uses it, whatever thread starts it, so an answer that arrives in a request of the host
    /// continues the trace of the flow.
    /// </summary>
    public ActivityContext TraceParent { get; init; }

    /// <summary>
    /// The span of its last activation, for what uses its result or answers to it to link to; default without tracing, for a
    /// plan (its steps have the spans) and for a process restored from a saved state.
    /// </summary>
    public ActivityContext LastSpan { get; set; }

    /// <summary>The questions the ask tools recorded during the current turn (retries included).</summary>
    public List<PendingQuestion> AskedThisTurn { get; } = [];

    /// <summary>The question it waits on (states WaitingUser / WaitingCoordinator).</summary>
    public PendingQuestion? Question { get; set; }

    /// <summary>The principal cancelled it: its end does not wake the principal.</summary>
    public bool CancelledByPrincipal { get; set; }

    /// <summary>Who cancelled it on purpose (the principal, the user, the host), for its error; null otherwise.</summary>
    public string? CancelReason { get; set; }

    /// <summary>The agents this process of the agent creator created, in order, for the answer of its command; empty otherwise.</summary>
    public List<CreatedAgentInfo> CreatedAgents { get; } = [];

    /// <summary>
    /// The command of the user that launched it (<c>/create-agent</c>), or null when the principal did. Such a process
    /// answers the user: its end does not wake the principal and the principal cannot message or cancel it.
    /// </summary>
    public string? CommandId { get; init; }

    /// <summary>The name of that command.</summary>
    public string? CommandName { get; init; }

    /// <summary>
    /// The command of the user that launched this agent directly (<c>/name task</c>), or null. Unlike
    /// <see cref="CommandId"/>, such a process is one of the principal's: its end wakes the principal, which presents or
    /// integrates its result as with the agents it launches; it does not count toward the principal's launches.
    /// </summary>
    public string? LaunchCommandId { get; init; }

    /// <summary>
    /// What this process runs when it is a plan (<see cref="AgentToolNames.RunPlan"/>): the plan's own process, which
    /// takes no worker slot and whose steps are processes of their own; null for an agent's process.
    /// </summary>
    public PlanRun? Plan { get; init; }

    /// <summary>The plan this process is a step of (its id), or null.</summary>
    public string? PlanId { get; init; }

    /// <summary>The id of its step in that plan, or null.</summary>
    public string? PlanStepId { get; init; }

    /// <summary>Completed the first time the process reaches a final state (<see cref="IsFinal"/>): a plan waits on it for each of its steps.</summary>
    public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool IsWaiting => State is AgentProcessState.WaitingUser or AgentProcessState.WaitingCoordinator;

    public bool IsFinal => State is AgentProcessState.Completed or AgentProcessState.Failed or AgentProcessState.Cancelled;

    public AgentProcessInfo ToInfo() => new(ProcessId, Definition.Name, Task, State, Activations, StartedAt, EndedAt, Error)
    {
        Origin = Definition.Origin,
        CommandId = CommandId,
        LaunchCommandId = LaunchCommandId,
        PlanId = PlanId,
        PlanStepId = PlanStepId,
        Plan = Plan?.Info
    };
}
