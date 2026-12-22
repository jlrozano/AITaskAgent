using AITaskAgent.Configuration;
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Core.Steps;
using AITaskAgent.LLM.Constants;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Globalization;

namespace AITaskAgent.Agents;

/// <content>
/// Rest and time limit: the controlled close of a flow that only waits for the user, or whose step ran out of time,
/// the state it saves and how a restored session goes on from it, and what the storage holds while a question of the
/// principal is open.
/// </content>
/// <remarks>
/// <para>
/// <b>State.</b> One JSON object (<see cref="DumpLocked"/>) with everything the session keeps in memory: the processes
/// (with the conversation of those that can still be activated), the open questions of the three kinds, what is pending
/// for the principal and the counters. The principal's conversation is not in it: it travels in the context. It is
/// plain JSON so that any context storage keeps it, and it lives in the context's metadata under a key of the
/// coordinator, because <c>SaveStateAsync</c> and <c>RestoreStateAsync</c> of a step get no context and one coordinator
/// step may run several flows at once.
/// </para>
/// <para>
/// <b>Where it is decided.</b> Whether the session is at rest, the close itself, a user message, an answer and the
/// timeout of a question read and write the same state under the session's lock. The close is a single routine
/// (<see cref="TryClose"/>) that only acts on what it finds under that lock. It has two triggers: the idle timeout,
/// and the coordinator's loop when a drain has nothing left working.
/// </para>
/// <para>
/// <b>Drain.</b> When the time limit of the coordinator step expires (<see cref="BeginDrain"/>, called by the step's
/// timeout hook while the step's token is still alive), the session stops starting work and cancels the commands of
/// the user that run aside: the principal is not activated again, no agent is launched, a re-activation is held in the queue instead of started, a user message or
/// answer is refused and the timeouts of the questions leave them open. The activation of the principal and the
/// workers that are running end by themselves, each bounded by the timeout of its own step. Then the flow is closed
/// keeping everything: what is pending for the principal (completions, user messages, questions) and the queue.
/// Resuming it wakes the principal with what was pending and starts the queue. A flow with nothing left to go on
/// with simply ends with its result.
/// </para>
/// </remarks>
public sealed partial class AgentSession
{
    /// <summary>
    /// Format version of the state. 2 added the agents of the conversation, the specification and the command of each
    /// process, the notes and the skills pending for the principal, and the counter of commands; 3 added the plans (the
    /// plan of a plan's process, the plan and step of each of its steps, the plan a question of the principal proposes
    /// and the plans confirmed but not started). A state of version 1 or 2 is still read (as a flow with none of them).
    /// </summary>
    internal const int StateVersion = 3;

    private const int OldestStateVersion = 1;

    internal const string StateKind = "agent-coordinator";

    private const string InterruptedError =
        "interrupted: the flow was restored from a state saved while this process was working; its turn was not run again";

    // As the LLM context serializes its conversation: no type names, and dates stay as they are written.
    private static readonly JsonSerializer StateSerializer = JsonSerializer.Create(new JsonSerializerSettings
    {
        TypeNameHandling = TypeNameHandling.None,
        DateParseHandling = DateParseHandling.None
    });

    private static readonly TimeSpan LongestWait = TimeSpan.FromMilliseconds(int.MaxValue);

    // All under _gate. An activation of the principal is in progress; the step's time limit expired and the session
    // only waits for what is running (it never goes back); the state of a controlled close (the session is closed
    // from then on) and what caused it; the result a restored flow starts its loop with; the question of the
    // principal whose state the storage holds now.
    private bool _principalActive;
    private bool _draining;
    private JObject? _closedState;
    private AgentCloseReason? _closeReason;
    private IStepResult? _restoredLast;
    private bool _restored;
    private bool _closeFailed;
    private string? _savedQuestionId;
    private bool _noStorageWarned;

    // Completed when the session is being closed (CloseAsync): this execution of the flow is over, whatever ended it.
    private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The metadata key of the state of this coordinator in its run's context.</summary>
    private string StateKey => $"__agent_coordinator_state_{FlowId}:{CoordinatorPath}__";

    /// <summary>What the pipeline keeps as the saved state of the suspended step: the format of the state in the context.</summary>
    internal static JObject StateHeader() => new() { ["kind"] = StateKind, ["version"] = StateVersion };

    /// <summary>Whether <paramref name="state"/> is a header this version wrote.</summary>
    internal static bool IsStateHeader(object? state) =>
        state is JObject header && header.Value<string>("kind") == StateKind && IsReadableVersion(header.Value<int?>("version"));

    private static bool IsReadableVersion(int? version) => version is >= OldestStateVersion and <= StateVersion;

    // ═══════════════════════════════════════════════════════════════════════════
    // REST, DRAIN AND THE CONTROLLED CLOSE
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>Completes when this execution of the flow is over, whatever ended it (the session is being closed).</summary>
    internal Task Ended => _ended.Task;

    /// <summary>Whether this is the session of <paramref name="coordinator"/>.</summary>
    internal bool BelongsTo(AgentCoordinatorStep coordinator) => ReferenceEquals(_coordinator, coordinator);

    /// <summary>
    /// Under the lock: the session holds new work because it is draining. No queued activation is started and a new
    /// one is queued, so the state of the close keeps it. Not once the principal is stopped: that flow keeps no state,
    /// it only lets its workers finish.
    /// </summary>
    private bool HoldingLocked => _draining && !_principalStopped;

    /// <summary>
    /// Under the lock: the drain is complete and the flow has something to go on with. Nothing works any more (the
    /// principal is not running, no worker runs), and a re-activation is held, a question is open, or something is
    /// pending for the principal. With nothing to go on with, the flow is over instead.
    /// </summary>
    private bool DrainedLocked() =>
        HoldingLocked && !_closed && !_principalActive && _running.Count == 0 && _commands.Count == 0 && !PlanBusyLocked()
        && (_queue.Count > 0 || _principalQuestion != null || _order.Any(p => p.IsWaiting) || WantsPrincipalLocked());

    /// <summary>
    /// The time limit of the coordinator step has expired and the step is not cancelled yet: from here the session
    /// starts no work and waits for what is running (see the remarks of this part of the class), and the coordinator's
    /// loop closes the flow keeping its state once nothing works. The caller then waits for <see cref="Ended"/>.
    /// </summary>
    /// <returns>
    /// True when the step is going to end by itself: draining, or already ending (a flow that had decided its end, or
    /// whose principal is stopped, just finishes). False inside a parallel branch, where a suspension would be lost:
    /// nothing changes and the step is cut as any step that runs out of time.
    /// </returns>
    internal bool BeginDrain(TimeSpan timeout)
    {
        bool started = false;
        bool branch = false;
        lock (_gate)
        {
            if (!_closed && !_principalStopped)
            {
                branch = _context.BranchName != null;
                if (!branch)
                {
                    started = !_draining;
                    _draining = true;
                }
            }
        }

        if (branch)
        {
            _logger.LogWarning(
                "Coordinator {Step}: its time limit of {Timeout} expired inside a parallel branch, where a suspension is not propagated; the flow is cut (flow {FlowId}).",
                CoordinatorName, timeout, FlowId);
            return false;
        }

        if (started)
        {
            _logger.LogInformation(
                "Coordinator {Step}: its time limit of {Timeout} expired; it starts no more work, waits for what is running and then closes the flow keeping its state (flow {FlowId}).",
                CoordinatorName, timeout, FlowId);

            // The commands of the user running aside are cancelled (outside the lock: their callbacks are host code):
            // one that does not end by itself would keep the drain from completing. The processes they launched are
            // workers, and finish as the others do.
            try
            {
                _commandCancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The session has already been closed.
            }
            catch (AggregateException ex)
            {
                _logger.LogWarning(ex, "Coordinator {Step}: cancelling the running commands threw (flow {FlowId}).", CoordinatorName, FlowId);
            }

            Signal();
        }

        return true;
    }

    /// <summary>
    /// Under the lock: the session only waits for the user. No worker runs or is queued, the principal is not running
    /// and has nothing to be woken for, and there is something to wait for: a question of the principal, or a process
    /// that waits for an answer.
    /// </summary>
    private bool AtRestLocked() =>
        !_closed && !_principalStopped && !_principalActive
        && _running.Count == 0 && _queue.Count == 0 && _commands.Count == 0 && !PlanBusyLocked()
        && (_principalQuestion != null || _order.Any(p => p.IsWaiting))
        && !WantsPrincipalLocked();

    /// <summary>
    /// The coordinator's wait for a change of state. At rest and with <see cref="AgentCoordinatorOptions.IdleTimeout"/>,
    /// the wait is bounded: when nothing happens in that time it asks for the controlled close. Anything that happens
    /// ends the wait, so the next one starts the clock again.
    /// </summary>
    private async Task WaitForChangeAsync(bool atRest, CancellationToken token)
    {
        if (!atRest || _coordinator.Options.IdleTimeout is not { } idle)
        {
            await _signal.WaitAsync(token);
            return;
        }

        if (await _signal.WaitAsync(idle < LongestWait ? idle : LongestWait, token))
        {
            return;
        }

        _coordinator.IdleExpired?.Invoke(this);
        TryClose($"it only waited for the user for {idle}");
    }

    /// <summary>
    /// The controlled close: the session stops taking messages and answers, keeps its whole state and wakes the
    /// coordinator's loop, which ends the run suspended with that state in the context. It closes a session that is
    /// at rest or, when the step's time limit expired (<see cref="BeginDrain"/>), one whose drain is complete
    /// (<see cref="DrainedLocked"/>). False, and nothing changes, otherwise (a message, an answer or a timeout got
    /// there first, a worker runs, the principal is running) or when it runs inside a parallel branch, where a
    /// suspension would be lost.
    /// </summary>
    /// <remarks>
    /// The one routine of the close, whatever asks for it: it decides on the state it finds under the lock, not on
    /// what its caller saw before, and that state also says what the close is for (<see cref="AgentCloseReason"/>): a
    /// session that is draining is closed because of its time limit, whoever calls. It has two callers:
    /// <see cref="AgentCoordinatorOptions.IdleTimeout"/> and the coordinator's loop when a drain is complete.
    /// </remarks>
    /// <param name="reason">Why it is asked for, for the log.</param>
    internal bool TryClose(string reason)
    {
        bool branch = false;
        bool drain;
        Exception? failure = null;
        lock (_gate)
        {
            drain = HoldingLocked;
            if (!(drain ? DrainedLocked() : AtRestLocked()))
            {
                return false;
            }

            if (_context.BranchName != null)
            {
                branch = true;
            }
            else
            {
                // The state first: the session is closed only once it has one. Taken under the lock because what it
                // reads (and the decision above) must not change in between; at rest or drained no worker writes a
                // conversation, so it only reads.
                try
                {
                    _closedState = DumpLocked(drain ? "timeout" : "rest", withQueue: drain);
                    _closed = true;
                    _closeReason = drain ? AgentCloseReason.StepTimeout : AgentCloseReason.Idle;

                    // The run's own save takes the place of the one made when the principal asked: same storage key.
                    _savedQuestionId = null;
                }
                catch (Exception ex)
                {
                    _closedState = null;
                    _closeFailed = true;
                    failure = ex;
                }
            }
        }

        if (failure != null)
        {
            _logger.LogWarning(failure,
                drain
                    ? "Coordinator {Step}: its time is up but the state of the flow could not be written ({Reason}); the flow ends with its last result instead of being kept (flow {FlowId})."
                    : "Coordinator {Step}: not closed at rest, the state of the flow could not be written ({Reason}); it goes on waiting (flow {FlowId}).",
                CoordinatorName, reason, FlowId);
            Signal();
            return false;
        }

        if (branch)
        {
            _logger.LogWarning(
                "Coordinator {Step}: not closed at rest ({Reason}): it runs inside a parallel branch, where a suspension is not propagated (flow {FlowId}).",
                CoordinatorName, reason, FlowId);
            return false;
        }

        _logger.LogInformation(
            "Coordinator {Step}: closed {Cause}, {Reason}; the run ends suspended with the state of the flow and can be resumed (flow {FlowId}).",
            CoordinatorName, drain ? "with its time up" : "at rest", reason, FlowId);
        Signal();
        return true;
    }

    /// <summary>
    /// After the loop ended: when a controlled close ended it, its state goes into the context (what a storage keeps)
    /// and the result is the suspension the pipeline registers and persists; null otherwise.
    /// </summary>
    private IStepResult? ClosedAtRestResult()
    {
        JObject? state;
        lock (_gate)
        {
            state = _closedState;
        }

        if (state == null)
        {
            return null;
        }

        _context.Metadata[StateKey] = state;
        return RestResult();
    }

    /// <summary>
    /// The suspended result of a flow that keeps its state: what it waits for as its message, and its snapshot to
    /// review (with <see cref="AgentFlowSnapshot.CloseReason"/> when a controlled close ended the run).
    /// </summary>
    private AwaitingInputResult RestResult()
    {
        AgentFlowSnapshot snapshot = GetSnapshot();
        int userQuestions = snapshot.PendingQuestions.Count(q => q.Target == AgentQuestionTarget.User);
        string message = snapshot.PrincipalQuestion?.Question
            ?? (snapshot.CloseReason == AgentCloseReason.StepTimeout && userQuestions == 0
                ? "The agent flow reached the time limit of its step and was closed keeping its state; resume it to go on."
                : $"The agent flow waits for the user to answer {userQuestions} question(s) of its agents.");
        return new AwaitingInputResult(_coordinator, message)
        {
            SuspendInfo = AgentCoordinatorStep.RestSuspendMarker,
            DataToReview = JObject.FromObject(snapshot, StateSerializer),
            RequestedBy = CoordinatorName
        };
    }

    /// <summary>
    /// Under the lock: a drain whose close could not write the state of the flow. The flow then ends with what it has
    /// (the waiting processes are cancelled), with the warning of <see cref="TryClose"/>, instead of draining for ever.
    /// </summary>
    private bool DrainCloseFailedLocked() => _closeFailed && HoldingLocked && !_closed;

    /// <summary>Takes the state a previous execution left in the context, if any.</summary>
    internal JObject? TakeSavedState() =>
        _context.Metadata.TryRemove(StateKey, out object? value) ? value as JObject : null;

    // ═══════════════════════════════════════════════════════════════════════════
    // THE STATE
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Under the lock: the whole state of the session as JSON. The conversation of a process is kept only when the
    /// process can still be activated (completed, or waiting for an answer); one that runs or is queued is restored as
    /// interrupted, and its conversation, which its worker may be writing right now, is not read.
    /// With <paramref name="withQueue"/> (the close of a drain, where no worker runs) the queued re-activations are
    /// kept too, each with its input and its place in the queue, and are started again when the flow is restored.
    /// </summary>
    private JObject DumpLocked(string reason, bool withQueue = false)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        JArray processes = new(_order.Select(p => Dump(p, now)));
        if (withQueue)
        {
            for (int i = 0; i < _queue.Count; i++)
            {
                (AgentProcess process, Activation activation) = _queue[i];
                JObject item = (JObject)processes[_order.IndexOf(process)];
                item["conversation"] = Dump(process.Conversation);
                item["queued"] = new JObject
                {
                    ["order"] = i,
                    ["message"] = activation.Message,
                    ["answered"] = activation.Answered is { } answered ? Dump(answered, now) : null,
                    ["answeredBy"] = activation.AnsweredBy?.ToString(),
                    ["timedOut"] = activation.TimedOut,
                    ["answer"] = activation.Answer
                };
            }
        }

        return new JObject
        {
            ["kind"] = StateKind,
            ["version"] = StateVersion,
            ["reason"] = reason,
            ["flowId"] = FlowId,
            ["coordinator"] = CoordinatorName,
            ["savedAt"] = Iso(now),
            ["processCounter"] = _processCounter,
            ["principalActivations"] = _principalActivations,
            ["principalAskedIn"] = _principalAskedIn,
            ["pendingUser"] = new JArray(_pendingUser.Select(m => (JToken)m)),
            ["pendingFinished"] = new JArray(_pendingFinished.Select(id => (JToken)id)),
            ["principalQuestion"] = _principalQuestion is { } open ? Dump(open, now) : null,
            ["principalClosed"] = new JArray(_principalClosed.Select(c => new JObject { ["question"] = Dump(c.Question, now), ["answer"] = c.Answer })),
            ["processes"] = processes,
            ["conversationKey"] = _conversationKey,
            ["conversationAgents"] = new JArray(_conversationView.Select(a => a.ToJson())),
            ["principalNotes"] = new JArray(_principalNotes.Select(n => (JToken)n)),
            ["pendingSkills"] = new JArray(_pendingSkills.Select(n => (JToken)n)),
            ["commandCounter"] = _commandCounter,
            ["approvedPlans"] = new JArray(_approvedPlans.Select(a => new JObject
            {
                ["plan"] = a.Plan.ToJson(),
                ["question"] = Dump(a.Question, now),
                ["answer"] = a.Answer
            }))
        };
    }

    private static JObject Dump(AgentProcess process, DateTimeOffset now) => new()
    {
        ["processId"] = process.ProcessId,
        ["agent"] = process.Definition.Name,
        ["task"] = process.Task,
        ["state"] = process.State.ToString(),
        ["activations"] = process.Activations,
        ["startedAt"] = Iso(process.StartedAt),
        ["endedAt"] = process.EndedAt is { } ended ? Iso(ended) : JValue.CreateNull(),
        ["result"] = process.Result,
        ["error"] = process.Error,
        ["cancelledByPrincipal"] = process.CancelledByPrincipal,
        ["inbox"] = new JArray(process.Inbox.Select(m => (JToken)m)),
        ["messages"] = new JArray(process.Messages.Select(m => (JToken)m)),
        ["inputs"] = new JArray(process.Inputs.Select(m => (JToken)m)),
        ["question"] = process.IsWaiting && process.Question is { } question ? Dump(question, now) : null,
        ["conversation"] = process.IsWaiting || process.State == AgentProcessState.Completed ? Dump(process.Conversation) : null,
        ["spec"] = process.Definition.Specification?.ToJson(),
        ["commandId"] = process.CommandId,
        ["commandName"] = process.CommandName,
        ["launchCommandId"] = process.LaunchCommandId,
        ["createdAgents"] = process.CreatedAgents.Count > 0 ? JArray.FromObject(process.CreatedAgents) : null,
        ["plan"] = process.Plan?.Info.ToJson(),
        ["planId"] = process.PlanId,
        ["planStep"] = process.PlanStepId
    };

    private static JObject Dump(PendingQuestion question, DateTimeOffset now) => new()
    {
        ["questionId"] = question.QuestionId,
        ["target"] = question.Target.ToString(),
        ["text"] = question.Text,
        ["options"] = new JArray(question.Options.Select(o => (JToken)o)),
        ["stopText"] = question.StopText,
        ["activation"] = question.Activation,
        ["askedAt"] = Iso(question.AskedAt),
        ["waitedMs"] = WaitedMs(question.WaitedBefore, question.CountingSince, now),
        ["offered"] = question.Offered
    };

    private static JObject Dump(PrincipalQuestion question, DateTimeOffset now) => new()
    {
        ["questionId"] = question.QuestionId,
        ["text"] = question.Text,
        ["options"] = new JArray(question.Options.Select(o => (JToken)o)),
        ["activation"] = question.Activation,
        ["askedAt"] = Iso(question.AskedAt),
        ["waitedMs"] = WaitedMs(question.WaitedBefore, question.CountingSince, now),
        ["plan"] = question.Plan?.ToJson()
    };

    private static JObject Dump(ConversationContext conversation) => new()
    {
        ["conversationId"] = conversation.ConversationId,
        ["maxTokens"] = conversation.History.MaxTokens,
        ["messages"] = JArray.FromObject(conversation.History.Messages.ToList(), StateSerializer),
        ["metadata"] = JObject.FromObject(conversation.Metadata, StateSerializer),
        ["startedAt"] = conversation.StartedAt.ToString("O", CultureInfo.InvariantCulture),
        ["lastActivityAt"] = conversation.LastActivityAt.ToString("O", CultureInfo.InvariantCulture)
    };

    private static string Iso(DateTimeOffset value) => value.ToString("O", CultureInfo.InvariantCulture);

    // The state comes back as it was written (a storage in memory keeps the object), as text re-read without date
    // parsing (the file storage), or with its dates already parsed by a storage that reads JSON with the defaults.
    private static DateTimeOffset Moment(JToken? value) => value is JValue { Value: DateTimeOffset or DateTime } typed
        ? typed.Value<DateTimeOffset>()
        : DateTimeOffset.Parse(value!.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private static long WaitedMs(TimeSpan before, DateTimeOffset since, DateTimeOffset now) =>
        (long)Math.Max(0, (before + (now - since)).TotalMilliseconds);

    // ═══════════════════════════════════════════════════════════════════════════
    // RESTORING
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Makes this new session the one <paramref name="state"/> was saved from, and gives it the response the run was
    /// resumed with: a text is a user message (as <see cref="PostUserMessage"/>: it answers the open question of the
    /// principal), an <see cref="AgentQuestionAnswer"/> answers a question of a process (as <see cref="AnswerQuestion"/>).
    /// No response, or an empty text, resumes the flow as it is: the principal is woken by what was pending, if anything.
    /// A response that fits nothing is logged and dropped: the session is left at rest again. Called before
    /// <see cref="RunAsync"/>, which then goes on with the loop instead of activating the principal with the step's input.
    /// </summary>
    /// <remarks>
    /// Processes saved as running or queued (a state saved while they worked) are not run again: they end as failed with
    /// an error that says they were interrupted, and the principal is told as of any finished process. The exception is
    /// a queued process saved with its re-activation (the close of a drain): it is started again, in its place in the
    /// queue. The timeouts of the questions start again with what was left of them when the state was saved.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The state was not written by this version.</exception>
    internal async Task RestoreAsync(JObject state, object? response)
    {
        if (state.Value<string>("kind") != StateKind || !IsReadableVersion(state.Value<int?>("version")))
        {
            throw new InvalidOperationException(
                $"Step '{CoordinatorName}': the saved state of the flow {FlowId} was not written by this version of the agent coordinator; it cannot be restored.");
        }

        // Outside the lock (host code): the agents of the conversation go back to its registry (a restart lost them),
        // and the agents of the processes that ran created ones are built again, checked against the options of now.
        Dictionary<string, AgentCatalogEntry> created = await RestoreCreatedAgentsAsync(state);
        string? responseText = response switch
        {
            string text => text,
            UserInput marked => marked.Text,
            _ => null
        };
        Routed? routedResponse = !string.IsNullOrWhiteSpace(responseText) ? Route(responseText) : null;

        List<AgentProcess> interrupted = [];
        List<AgentProcess> plans = [];
        List<(int Order, AgentProcess Process, Activation Activation)> held = [];
        List<string> dropped = [];
        string? refused = null;
        int restored;
        lock (_gate)
        {
            _processCounter = state.Value<int>("processCounter");
            _principalActivations = state.Value<int>("principalActivations");
            _principalAskedIn = state.Value<int>("principalAskedIn");

            foreach (JObject item in state["processes"]?.OfType<JObject>() ?? [])
            {
                string processId = item.Value<string>("processId")!;
                string agent = item.Value<string>("agent")!;
                AgentPlanInfo? plan = AgentPlanInfo.FromJson(item["plan"]);
                if ((plan != null ? _coordinator.PlanEntry : _coordinator.Agents.FirstOrDefault(a => a.Name == agent) ?? created.GetValueOrDefault(processId)) is not { } definition
                    || !Enum.TryParse(item.Value<string>("state"), out AgentProcessState saved))
                {
                    dropped.Add($"{processId} ({agent})");
                    continue;
                }

                AgentProcess process = new(processId, definition, item.Value<string>("task") ?? string.Empty,
                    item["conversation"] is JObject conversation ? Restore(conversation) : NewConversation(), _cancellation.Token)
                {
                    StartedAt = Moment(item["startedAt"]),
                    TraceParent = _traceContext,
                    CommandId = item.Value<string>("commandId"),
                    CommandName = item.Value<string>("commandName"),
                    LaunchCommandId = item.Value<string>("launchCommandId"),
                    Inputs = [.. item["inputs"]?.Values<string>().OfType<string>() ?? []],
                    Plan = plan != null ? new PlanRun(plan) : null,
                    PlanId = item.Value<string>("planId"),
                    PlanStepId = item.Value<string>("planStep")
                };
                process.State = saved;
                process.Activations = item.Value<int>("activations");
                process.EndedAt = item["endedAt"] is JValue { Value: not null } ended ? Moment(ended) : null;
                process.Result = item.Value<string>("result");
                process.Error = item.Value<string>("error");
                process.CancelledByPrincipal = item.Value<bool>("cancelledByPrincipal");
                process.CreatedAgents.AddRange(item["createdAgents"] is JArray createdAgents ? createdAgents.ToObject<List<CreatedAgentInfo>>() ?? [] : []);
                process.Inbox.AddRange(item["inbox"]?.Values<string>().OfType<string>() ?? []);
                process.Messages.AddRange(item["messages"]?.Values<string>().OfType<string>() ?? []);
                _processes[processId] = process;
                _order.Add(process);

                if (process.Plan != null)
                {
                    // A plan that was running runs again on the engine once the flow is restored: each step finds its
                    // process by its id, and only what had not started starts.
                    if (!process.IsFinal)
                    {
                        plans.Add(process);
                    }
                }
                else if (process.IsWaiting && item["question"] is JObject question)
                {
                    process.Question = RestoreQuestion(question);
                }
                else if (saved == AgentProcessState.Queued && item["queued"] is JObject queued)
                {
                    // A re-activation that was held when the flow was closed with its time up: started below, in its place.
                    held.Add((queued.Value<int>("order"), process, new Activation(
                        queued.Value<string>("message") ?? string.Empty,
                        queued["answered"] is JObject answered ? RestoreQuestion(answered) : null,
                        Enum.TryParse(queued.Value<string>("answeredBy"), out AgentQuestionTarget answeredBy) ? answeredBy : null,
                        queued.Value<bool>("timedOut"))
                    { Answer = queued.Value<string>("answer") }));
                }
                else if (!process.IsFinal)
                {
                    // It worked, or waited for a slot, when the state was saved: nothing runs its turn again.
                    EndLocked(process, AgentProcessState.Failed, InterruptedError);
                    interrupted.Add(process);
                }
            }

            _pendingUser.AddRange(state["pendingUser"]?.Values<string>().OfType<string>() ?? []);
            _principalNotes.AddRange(state["principalNotes"]?.Values<string>().OfType<string>() ?? []);
            _pendingSkills.AddRange(state["pendingSkills"]?.Values<string>().OfType<string>() ?? []);
            _commandCounter = state.Value<int?>("commandCounter") ?? 0;
            _pendingFinished.InsertRange(0, (state["pendingFinished"]?.Values<string>().OfType<string>() ?? []).Where(_processes.ContainsKey));
            if (state["principalQuestion"] is JObject open)
            {
                _principalQuestion = RestorePrincipalQuestion(open);
            }

            foreach (JObject closure in state["principalClosed"]?.OfType<JObject>() ?? [])
            {
                _principalClosed.Add(new PrincipalQuestionClosure(RestorePrincipalQuestion((JObject)closure["question"]!), closure.Value<string>("answer")));
            }

            foreach (JObject approved in state["approvedPlans"]?.OfType<JObject>() ?? [])
            {
                if (AgentPlanInfo.FromJson(approved["plan"]) is { } plan && approved["question"] is JObject asked)
                {
                    _approvedPlans.Add(new ApprovedPlan(plan, RestorePrincipalQuestion(asked), approved.Value<string>("answer") ?? string.Empty));
                }
            }

            // What the flow would return if it ended with no further activation of the principal: its last answer. A
            // flow whose principal never ran (only commands) has none: it ends with what the last command answered.
            _restored = true;
            _restoredLast = _principalActivations > 0
                ? new StepResult<string>(_coordinator.Principal,
                    _context.Conversation.History.Messages.LastOrDefault(m => m.Role == LlmConstants.MessageRoles.Assistant)?.Content ?? string.Empty)
                : null;
            restored = _order.Count;

            // The queue of the saved flow, before anything the response may add to it.
            foreach ((_, AgentProcess process, Activation activation) in held.OrderBy(h => h.Order))
            {
                StartOrQueueLocked(process, activation);
            }

            // The plans that were running, once every process they may find is back.
            foreach (AgentProcess plan in plans)
            {
                TrackLocked(Task.Run(() => RunPlanAsync(plan, confirmed: false, restarted: true)));
            }

            // The response first and the timeouts after it, all under this lock: an answer that comes with the resume
            // closes its question before a timeout that was about to expire can.
            switch (response)
            {
                case null:
                    break;
                case string or UserInput:
                    if (routedResponse != null)
                    {
                        // Taken whatever the session is doing: the host has already given it (a session whose time
                        // is up again keeps it pending in its state). Read as any message of the user: a command runs,
                        // a skill is activated for the principal's next turn.
                        ApplyLocked(routedResponse);
                    }

                    break;
                case AgentQuestionAnswer answer when !string.IsNullOrWhiteSpace(answer.ProcessId) && !string.IsNullOrWhiteSpace(answer.QuestionId) && answer.Answer != null:
                    TryAnswer(answer.ProcessId, answer.QuestionId, answer.Answer, AgentQuestionTarget.User, out refused, resuming: true);
                    break;
                default:
                    refused = $"a response of type {response.GetType().Name} is neither a user message (a text or a {nameof(UserInput)}) nor an {nameof(AgentQuestionAnswer)}";
                    break;
            }

            if (_coordinator.Options.UserQuestionTimeout is { } timeout)
            {
                foreach (AgentProcess process in _order.Where(p => p.State == AgentProcessState.WaitingUser && p.Question != null))
                {
                    PendingQuestion question = process.Question!;
                    question.Timer = CancellationTokenSource.CreateLinkedTokenSource(_cancellation.Token);
                    AddTimerLocked(question.Timer);
                    TrackLocked(TimeOutQuestionAsync(process, question, Left(timeout, question.WaitedBefore), question.Timer.Token));
                }

                if (_principalQuestion is { } waiting)
                {
                    waiting.Timer = CancellationTokenSource.CreateLinkedTokenSource(_cancellation.Token);
                    AddTimerLocked(waiting.Timer);
                    TrackLocked(TimeOutPrincipalQuestionAsync(waiting, Left(timeout, waiting.WaitedBefore), waiting.Timer.Token));
                }
            }
        }

        _logger.LogInformation(
            "Coordinator {Step}: flow {FlowId} restored from its saved state ({Reason}): {Processes} process(es), interrupted: {Interrupted}.",
            CoordinatorName, FlowId, state.Value<string>("reason"), restored,
            interrupted.Count == 0 ? "none" : string.Join(", ", interrupted.Select(p => p.ProcessId)));
        if (dropped.Count > 0)
        {
            _logger.LogWarning(
                "Coordinator {Step}: processes of the saved state left out, their agent is not in the catalog any more or their state is unknown: {Dropped} (flow {FlowId}).",
                CoordinatorName, string.Join(", ", dropped), FlowId);
        }

        if (refused != null)
        {
            _logger.LogWarning(
                "Coordinator {Step}: the response the flow {FlowId} was resumed with was not taken ({Refused}); the flow is left waiting as it was.",
                CoordinatorName, FlowId, refused);
        }

        Signal();
        foreach (AgentProcess process in interrupted)
        {
            await SendCompletedEventAsync(process);
        }
    }

    /// <summary>
    /// Outside the lock, before a restore: puts the saved agents of the conversation back in its registry (those it has
    /// are left as they are, and so is one the library has now: another flow of the conversation saved it there while
    /// this one was at rest) and builds the agents of the saved processes that ran a created agent, by process id. A
    /// specification that no longer fits the creation options, or a flow without them, leaves its process out (with
    /// the warning of the processes whose agent is gone).
    /// </summary>
    private async Task<Dictionary<string, AgentCatalogEntry>> RestoreCreatedAgentsAsync(JObject state)
    {
        Dictionary<string, AgentCatalogEntry> created = new(StringComparer.Ordinal);
        if (_factory == null || _conversationAgents == null)
        {
            return created;
        }

        foreach (JObject saved in state["conversationAgents"]?.OfType<JObject>() ?? [])
        {
            if (!AgentSpecification.TryFromJson(saved, out AgentSpecification? agent, out string? problem))
            {
                _logger.LogWarning("Coordinator {Step}: an agent of the conversation in the saved state is left out: {Problem} (flow {FlowId}).",
                    CoordinatorName, problem, FlowId);
                continue;
            }

            if (_conversationAgents.Find(_conversationKey, agent!.Name) == null && await InLibraryAsync(agent.Name))
            {
                _logger.LogInformation("Coordinator {Step}: the agent '{Agent}' of the saved state is in the library now; it is not put back in the conversation (flow {FlowId}).",
                    CoordinatorName, agent.Name, FlowId);
                continue;
            }

            _conversationAgents.TryAdd(_conversationKey, agent, int.MaxValue);
        }

        RefreshConversationView();
        foreach (JObject item in state["processes"]?.OfType<JObject>() ?? [])
        {
            string? processId = item.Value<string>("processId");
            if (processId == null || item["spec"] is not JObject saved || !AgentSpecification.TryFromJson(saved, out AgentSpecification? agent, out _))
            {
                continue;
            }

            if (_factory.Validate(agent!) is { } problem)
            {
                _logger.LogWarning("Coordinator {Step}: the agent '{Agent}' of process {ProcessId} is not available any more: {Reason} (flow {FlowId}).",
                    CoordinatorName, agent!.Name, processId, problem, FlowId);
                continue;
            }

            created[processId] = DefinitionFor(agent!);
        }

        return created;
    }

    /// <summary>Whether the library has an agent of that name now (false without a library, or when it cannot be read).</summary>
    private async Task<bool> InLibraryAsync(string name)
    {
        if (_library == null)
        {
            return false;
        }

        try
        {
            return await _library.GetAsync(name, CancellationToken.None) != null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Coordinator {Step}: the agent library could not be read (flow {FlowId}).", CoordinatorName, FlowId);
            return false;
        }
    }

    private static TimeSpan Left(TimeSpan timeout, TimeSpan waited) => timeout > waited ? timeout - waited : TimeSpan.Zero;

    /// <summary>A question of a process as it was saved.</summary>
    private static PendingQuestion RestoreQuestion(JObject saved)
    {
        PendingQuestion question = new(
            saved.Value<string>("questionId")!,
            Enum.Parse<AgentQuestionTarget>(saved.Value<string>("target")!),
            saved.Value<string>("text") ?? string.Empty,
            saved.Value<string>("stopText") ?? string.Empty,
            saved.Value<int>("activation"))
        {
            // A state saved before the questions of the processes carried options has none: an open question.
            Options = [.. saved["options"]?.Values<string>().OfType<string>() ?? []],
            AskedAt = Moment(saved["askedAt"]),
            WaitedBefore = TimeSpan.FromMilliseconds(saved.Value<long>("waitedMs")),
            Offered = saved.Value<bool>("offered")
        };

        // Its event was sent by the execution that saved it: the activation an answer starts has nothing to wait for.
        question.Announced.TrySetResult();
        return question;
    }

    private static PrincipalQuestion RestorePrincipalQuestion(JObject saved) =>
        new(saved.Value<string>("questionId")!, saved.Value<string>("text") ?? string.Empty,
            [.. saved["options"]?.Values<string>().OfType<string>() ?? []], saved.Value<int>("activation"))
        {
            AskedAt = Moment(saved["askedAt"]),
            WaitedBefore = TimeSpan.FromMilliseconds(saved.Value<long>("waitedMs")),
            Plan = AgentPlanInfo.FromJson(saved["plan"])
        };

    /// <summary>The conversation of a process as it was saved, with the token counter and options of this run.</summary>
    private ConversationContext Restore(JObject saved)
    {
        ConversationContext conversation = new(
            saved.Value<int>("maxTokens"),
            _context.Conversation.History.TokenCounter,
            _context.ServiceProvider.GetService<ILogger<ConversationContext>>(),
            _context.ServiceProvider.GetService<IOptions<AITaskAgentOptions>>()?.Value.Conversation)
        {
            ConversationId = saved.Value<string>("conversationId") ?? Guid.NewGuid().ToString(),
            Metadata = saved["metadata"]?.ToObject<Dictionary<string, object?>>(StateSerializer) ?? [],
            StartedAt = Instant(saved["startedAt"])
        };
        conversation.History.AddMessages(saved["messages"]?.ToObject<List<Message>>(StateSerializer) ?? []);
        conversation.LastActivityAt = Instant(saved["lastActivityAt"]);
        return conversation;
    }

    private static DateTime Instant(JToken? value) => value switch
    {
        JValue { Value: DateTime date } => date,
        JValue { Value: DateTimeOffset moment } => moment.UtcDateTime,
        _ => DateTime.Parse(value!.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
    };

    // ═══════════════════════════════════════════════════════════════════════════
    // THE STORAGE WHILE THE PRINCIPAL'S QUESTION IS OPEN
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Keeps the storage in step with the open question of the principal: a question that has just been asked has the
    /// flow saved under the flow id, in the form the pipeline resumes (the run goes on and nothing is suspended), and a
    /// question that is no longer open (a user message answered it, it timed out, it was withdrawn) has that save
    /// deleted. What to do is decided under the lock; the storage is called outside it, from the coordinator's loop only.
    /// </summary>
    /// <remarks>
    /// A new question replaces the save of the one before it (same key), and so does the run's own save when the flow
    /// is closed at rest. Without a registered <see cref="IPipelineContextStorage"/>, or when the context cannot be
    /// stored, a warning is logged and the flow goes on as it is.
    /// </remarks>
    private async Task SyncSavedQuestionAsync(CancellationToken token)
    {
        IPipelineContextStorage? storage = _context.ServiceProvider.GetService(typeof(IPipelineContextStorage)) as IPipelineContextStorage;
        JObject? state = null;
        string? open;
        bool warn = false;
        Exception? dumpFailure = null;
        lock (_gate)
        {
            open = _closed || _principalStopped ? null : _principalQuestion?.QuestionId;
            if (open == _savedQuestionId)
            {
                return;
            }

            if (storage == null)
            {
                warn = !_noStorageWarned;
                _noStorageWarned = true;
            }
            else
            {
                try
                {
                    state = open == null ? null : DumpLocked("question");
                    _savedQuestionId = open;
                }
                catch (Exception ex)
                {
                    dumpFailure = ex;
                    _savedQuestionId = null;
                }
            }
        }

        if (dumpFailure != null)
        {
            _logger.LogWarning(dumpFailure,
                "Coordinator {Step}: the state of the flow could not be written while question {QuestionId} of the principal is open; it goes on unsaved (flow {FlowId}).",
                CoordinatorName, open, FlowId);
            await DeleteSavedAsync(storage!, "the state of its new question could not be written");
            return;
        }

        if (storage == null)
        {
            if (warn)
            {
                _logger.LogWarning(
                    "Coordinator {Step}: the principal asked the user but no IPipelineContextStorage is registered; the flow is not saved while the question is open (flow {FlowId}).",
                    CoordinatorName, FlowId);
            }

            return;
        }

        if (state == null)
        {
            await DeleteSavedAsync(storage, "its question is no longer open");
            return;
        }

        try
        {
            await SaveSuspendedCopyAsync(storage, state, token);
            _logger.LogDebug("Coordinator {Step}: flow {FlowId} saved with question {QuestionId} of the principal open; the run goes on.", CoordinatorName, FlowId, open);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex,
                "Coordinator {Step}: the flow could not be saved while question {QuestionId} of the principal is open; it goes on unsaved (flow {FlowId}).",
                CoordinatorName, open, FlowId);
            lock (_gate)
            {
                _savedQuestionId = null;
            }

            // Whatever an earlier question left there is not this flow's state any more.
            await DeleteSavedAsync(storage, "the save of its new question failed");
        }
    }

    /// <summary>
    /// When the step is about to return <paramref name="result"/> (null: it failed): a flow that ended (with a result or an error) is not
    /// resumable, so what a question still open left in the storage is deleted. A suspended result is left alone: the
    /// pipeline saves the run under the same key. So is a step that was <paramref name="cut"/> (cancelled, or out of
    /// time) with the question still open, whether the cut surfaces as this result or as an exception: nothing closed
    /// that question, and its save is what a host can resume the flow from.
    /// </summary>
    internal async Task ReleaseSavedQuestionAsync(IStepResult? result, bool cut)
    {
        bool delete;
        lock (_gate)
        {
            delete = _savedQuestionId != null && result?.SuspendInfo == null && !cut;
            _savedQuestionId = null;
        }

        if (delete && _context.ServiceProvider.GetService(typeof(IPipelineContextStorage)) is IPipelineContextStorage storage)
        {
            await DeleteSavedAsync(storage, "the flow ended");
        }
    }

    private async Task DeleteSavedAsync(IPipelineContextStorage storage, string why)
    {
        try
        {
            await storage.DeleteAsync(FlowId, CancellationToken.None);
            _logger.LogDebug("Coordinator {Step}: saved state of flow {FlowId} deleted: {Why}.", CoordinatorName, FlowId, why);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Coordinator {Step}: the saved state of flow {FlowId} could not be deleted ({Why}).", CoordinatorName, FlowId, why);
        }
    }

    /// <summary>
    /// Saves a copy of the run's context that the pipeline resumes as a run suspended at the coordinator, with
    /// <paramref name="state"/> in it, and leaves the live context as it is.
    /// </summary>
    /// <remarks>
    /// The copy is made with the context serializer, so what is stored is what any suspension would store. The keys a
    /// resume looks for are the pipeline's own, so the pipeline writes them: a stand-in step with the coordinator's
    /// name and path returns the suspended result on the copy, which has no event channel, and nothing of it reaches
    /// the run that goes on.
    /// </remarks>
    private async Task SaveSuspendedCopyAsync(IPipelineContextStorage storage, JObject state, CancellationToken token)
    {
        LlmPipelineContext target = new(null, _context.ServiceProvider) { Conversation = NewConversation() };
        PipelineContext copy = PipelineContextSerializer.FromJson(PipelineContextSerializer.ToJson(_context), target);
        copy.Runtime = _runtime;
        copy.Metadata[StateKey] = state;

        // The result of an earlier close of this flow would be taken for this execution's.
        copy.StepResults.TryRemove(CoordinatorPath, out _);

        string parent = CoordinatorPath.Length > CoordinatorName.Length ? CoordinatorPath[..^(CoordinatorName.Length + 1)] : string.Empty;
        if (parent.Length > 0)
        {
            copy.AddPathPart(parent);
        }

        IStepResult registered = await _runtime.ExecuteStepsWithNextStepsAsync(
            [new SavePointStep(CoordinatorName, RestResult())], new StepResult<string>(_coordinator, string.Empty), copy,
            $"{CoordinatorName} (saved question)", token);
        if (registered.SuspendInfo == null || !PipelineResume.IsSuspended(copy) || PipelineResume.GetSuspendedStepPath(copy) != CoordinatorPath)
        {
            throw new InvalidOperationException(
                $"the copy of the context was not registered as suspended at '{CoordinatorPath}'" + (registered.HasError ? $": {registered.Error?.Message}" : "."));
        }

        await storage.SaveAsync(FlowId, copy, token);
    }

    /// <summary>
    /// Stands in for the coordinator on a copy of the context: it returns the suspended result at once, so the pipeline
    /// registers the copy as a run suspended at the coordinator, with the same saved-state header the coordinator gives.
    /// </summary>
    private sealed class SavePointStep : StepBase
    {
        private readonly IStepResult _suspended;

        public SavePointStep(string name, IStepResult suspended)
            : base(name, typeof(IStepResult), typeof(IStepResult))
        {
            _suspended = suspended;
            MaxRetries = 1;
        }

        protected override Task<IStepResult> ExecuteAsync(
            IStepResult input, PipelineContext context, int attempt, IStepResult? lastStepResult, CancellationToken cancellationToken) =>
            Task.FromResult(_suspended);

        protected override Task<object?> SaveStateAsync() => Task.FromResult<object?>(StateHeader());
    }
}
