using System.Diagnostics;
using AITaskAgent.Core.Base;
using AITaskAgent.Agents.Events;
using AITaskAgent.Agents.Tools;
using AITaskAgent.Configuration;
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.StepResults;
using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Results;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.RegularExpressions;

namespace AITaskAgent.Agents;

/// <summary>
/// The live state of one <see cref="AgentCoordinatorStep"/> execution (one flow): the processes, their workers and
/// what is pending for the principal. A host reaches it through <see cref="AgentFlowRegistry"/> (by flow id) or, in
/// process, through <see cref="TryGet"/> with the run's context; it lives from the moment the coordinator starts until
/// it returns.
/// </summary>
/// <remarks>
/// <para>
/// <b>State and signal.</b> Everything the coordinator decides on — the running and queued workers, the waiting
/// processes, the user messages and completions not yet given to the principal, the questions to the coordinator, the
/// question the principal itself has open with the user — is
/// state guarded by one lock, and every transition (a worker ending, a question, an answer, a user message, a timeout)
/// changes it atomically under that lock. A semaphore is only the wake-up signal, released <i>after</i> the change: the
/// coordinator evaluates the state under the lock and, when there is nothing to do, waits on the semaphore. A change
/// that lands between the evaluation and the wait has already released it, so no order of events can leave the
/// coordinator asleep with work pending. No polling and no dedicated thread.
/// </para>
/// <para>
/// <b>Ending.</b> The flow ends when nothing is running or queued, nothing is pending for the principal and nobody waits
/// for an answer: no process, and not the principal either. While the question the principal asked the user is open
/// the coordinator only waits, with nothing suspended, even if no process is left; the next user message answers it.
/// Once the principal is stopped (activation limit, a native suspension), waiting processes are
/// cancelled and its own question is withdrawn, since nobody would read what they produce, and the flow ends when the
/// workers still running are done.
/// </para>
/// <para>
/// <b>Rest.</b> The coordinator is at rest when it only waits for the user. Whether it is, the controlled close that
/// ends the run suspended with the state of the flow, a user message and the timeout of a question are all decided
/// under that same lock (see the part of this class in <c>AgentSession.Rest.cs</c>).
/// </para>
/// <para>
/// <b>Draining.</b> When the time limit of the coordinator step expires, the session stops starting work and waits for
/// what is running; whether it is draining is state under that same lock too, and every decision above reads it there.
/// </para>
/// <para>
/// Nothing that can run user code (a cancellation, an event, a worker) is started while holding the lock.
/// </para>
/// </remarks>
public sealed partial class AgentSession
{
    private const int TaskPreviewLength = 500;



    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly Dictionary<string, AgentProcess> _processes = new(StringComparer.Ordinal);
    private readonly List<AgentProcess> _order = [];
    private readonly HashSet<string> _running = new(StringComparer.Ordinal);
    private readonly List<(AgentProcess Process, Activation Activation)> _queue = [];
    private readonly List<string> _pendingUser = [];
    private readonly List<string> _pendingFinished = [];
    private readonly List<Task> _background = [];
    private readonly List<CancellationTokenSource> _timers = [];
    private int _trackedSincePrune;

    // Questions of the principal already closed (answered by a user message, or timed out) whose event is still to be
    // sent: the coordinator sends it when it re-activates the principal with what closed them.
    private readonly List<PrincipalQuestionClosure> _principalClosed = [];
    private readonly CancellationTokenSource _cancellation;

    private readonly AgentCoordinatorStep _coordinator;
    private readonly LlmPipelineContext _context;
    private readonly LlmPipelineContext _workerTemplate;
    private readonly IPipelineRuntime _runtime;
    private readonly ILogger _logger;
    private readonly string _sessionId;
    private readonly string _runId;

    // The coordinator's span (default without tracing): see AgentTelemetry.
    private readonly ActivityContext _traceContext;

    private int _processCounter;
    private int _principalActivations;

    // Under _gate: what the input composed last carries of other processes, for the links of the turn that takes it.
    private List<(string Type, AgentProcess Process)> _wokenBy = [];
    private bool _principalStopped;
    private bool _closed;

    // The question the principal asked the user and nothing has closed yet (one at most), and the activation of the
    // principal that asked the last one (one question per turn).
    private PrincipalQuestion? _principalQuestion;
    private int _principalAskedIn;

    internal AgentSession(
        AgentCoordinatorStep coordinator,
        LlmPipelineContext context,
        IPipelineRuntime runtime,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        _coordinator = coordinator;
        _context = context;
        _runtime = runtime;
        _logger = logger;
        _cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _traceContext = Telemetry.Current?.Context ?? default;
        FlowId = context.CorrelationId;
        CoordinatorPath = string.IsNullOrEmpty(context.CurrentStepPath) ? coordinator.Name : $"{context.CurrentStepPath}/{coordinator.Name}";

        // Every path part carries an id of this execution: a host that runs the same context again (after a failure,
        // say) must not find the previous execution's cached results under "principal/1" or "p-1/1". The workers always
        // get a fresh one. The principal reuses the suspended execution's id and activation number when the run is
        // resuming a native suspension of the principal, so the pipeline finds its saved turn and resumes it.
        _runId = NewId();
        if (TryParseSuspendedPrincipal(context, out string? suspendedSession, out int suspendedActivation))
        {
            _sessionId = suspendedSession;
            _principalActivations = suspendedActivation - 1;
        }
        else
        {
            _sessionId = _runId;
        }

        // Taken now, before any principal activation pushes its path part: every worker clones this one, so its path
        // hangs from the coordinator and not from whichever principal activation launched it. The conversation is a
        // throwaway (each process brings its own); an empty one keeps the clone of every activation cheap.
        _workerTemplate = context.CloneForBranch() with { Conversation = NewConversation() };
        InitializeCommands(context);
        InitializeResults(context);
    }

    /// <summary>The flow id: the run's <see cref="PipelineContext.CorrelationId"/>.</summary>
    public string FlowId { get; }

    /// <summary>Name of the coordinator step.</summary>
    public string CoordinatorName => _coordinator.Name;

    /// <summary>Step path of the coordinator; activations run below it.</summary>
    public string CoordinatorPath { get; }

    /// <summary>
    /// The session of a running coordinator, from the context it runs on (the run's context, or the branch context of
    /// a parallel step). False before the coordinator starts and after it returns, and for the context of one of its
    /// agents: what runs inside an agent (a tool, a step) must not post messages as the user or answer the user's
    /// questions, so it does not get the session.
    /// </summary>
    public static bool TryGet(PipelineContext context, [NotNullWhen(true)] out AgentSession? session)
    {
        ArgumentNullException.ThrowIfNull(context);
        return AgentContextBinding.TryGetCoordinator(context, out session);
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // HOST API
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Posts a user message to the flow: it wakes the principal, which receives it (before anything else pending) in
    /// its next activation. With a question of the principal open, the message is its answer and closes it. False
    /// when the session is closed, the principal no longer runs (activation limit, pending suspension) or the session
    /// is draining because the step's time limit is up: nothing would read the message in this run, so the host keeps
    /// it and resumes the flow with it once the run has ended suspended.
    /// </summary>
    /// <remarks>
    /// The message is read first as the user wrote it: <c>/name arguments</c> runs a command (aside, with its own events;
    /// the principal is not woken), <c>/name text</c> of a skill activates the skill for the principal's next turn and
    /// posts <c>text</c>, <c>/name task</c> of an agent launches it with the task (a command too: the principal is woken
    /// when the agent ends), and an unknown <c>/name</c> sends a <see cref="Events.SlashInputUnknownEvent"/>. Neither a
    /// command, an agent launch nor an unknown name answers the open question of the principal. Each of them returns
    /// true, unless the session refuses messages for one of the reasons in the summary.
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="text"/> is null, empty or white space.</exception>
    public bool PostUserMessage(string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);

        // Read outside the lock: the registries of commands and skills are the host's.
        Routed routed = Route(text);
        lock (_gate)
        {
            if (_closed || _principalStopped || _draining)
            {
                return false;
            }

            ApplyLocked(routed);
        }

        Signal();
        return true;
    }

    /// <summary>Under the lock: a user message that has been accepted becomes pending for the principal.</summary>
    private void AcceptUserMessageLocked(string text)
    {
        // Decided here, under the lock the tool records the question under: a message accepted while the question
        // is open is its answer; one accepted before the tool recorded it is not, and leaves it open.
        if (_principalQuestion is { } question)
        {
            _principalQuestion = null;
            question.Timer?.Cancel();

            // The answer that confirms a proposed plan starts it, and is not a message for the principal.
            if (question.Plan != null && TryApprovePlanLocked(question, text))
            {
                return;
            }

            _principalClosed.Add(new PrincipalQuestionClosure(question, text));
        }

        _pendingUser.Add(text);
    }

    /// <summary>
    /// Answers a question a process addressed to the user: the process is re-activated on its own conversation with
    /// <paramref name="answer"/> as the new input message (when a worker slot is free; otherwise it is queued). False,
    /// and nothing is queued, when the session is closed, when it is draining because the step's time limit is up
    /// (the host resumes the flow with the answer) or when the process is not waiting for that user question.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="processId"/> or <paramref name="questionId"/> is null, empty or white space.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="answer"/> is null.</exception>
    public bool AnswerQuestion(string processId, string questionId, string answer)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(processId);
        ArgumentException.ThrowIfNullOrWhiteSpace(questionId);
        ArgumentNullException.ThrowIfNull(answer);
        return TryAnswer(processId, questionId, answer, AgentQuestionTarget.User, out _);
    }

    /// <summary>The process with that id, or null (for tests of the settle logic).</summary>
    internal AgentProcess? FindProcess(string processId)
    {
        lock (_gate)
        {
            return _processes.GetValueOrDefault(processId);
        }
    }

    /// <summary>The processes, their pending questions, the open question of the principal and the counters, as they are now.</summary>
    public AgentFlowSnapshot GetSnapshot()
    {
        lock (_gate)
        {
            return new AgentFlowSnapshot(
                FlowId,
                CoordinatorName,
                _principalActivations,
                _running.Count,
                _closed,
                [.. _order.Select(p => p.ToInfo())],
                [.. _order.Where(p => p.IsWaiting && p.Question != null)
                    .Select(p => new AgentQuestionInfo(FlowId, p.ProcessId, p.Question!.QuestionId, p.Definition.Name, p.Question.Target, p.Question.Text, p.Question.AskedAt)
                    {
                        Options = p.Question.Options
                    })],
                _principalQuestion is { } open ? new AgentPrincipalQuestionInfo(FlowId, open.QuestionId, open.Text, open.Options, open.AskedAt) { Plan = open.Plan } : null)
            {
                CloseReason = _closeReason,
                CreatedAgents = CreatedAgentsLocked(),
                Commands = [.. _commands.Values.OrderBy(c => c.StartedAt).Select(c => new AgentCommandInfo(c.Id, c.Input.Name, c.Input.Arguments, c.StartedAt))]
            };
        }
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // COORDINATOR LOOP
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Runs the flow: the first activation with the step's input, then wait / re-activate until the flow ends.
    /// Returns the principal's last result. The caller closes the session (<see cref="CloseAsync"/>) on every path.
    /// </summary>
    internal async Task<IStepResult> RunAsync(IStepResult input)
    {
        CancellationToken token = _cancellation.Token;
        lock (_gate)
        {
            TouchConversationLocked();
        }

        RefreshConversationView();
        await RefreshLibraryAsync(warn: true);

        // A flow restored from its saved state goes on where it was: its principal is not run with the step's input
        // (unless the principal never ran: a flow of commands only starts it with what is pending, if anything).
        // Otherwise, when the input is what the user wrote (see UserText), a command or an unknown /name does not
        // reach the principal (not when the run resumes a native suspension of the principal: its input is the answer
        // of that turn). What another step produced is text for the principal, whatever it starts with.
        IStepResult? last = _restoredLast;
        if (!_restored)
        {
            string? userText = _sessionId == _runId ? UserText(input) : null;
            Routed routed = userText != null ? Route(userText) : new PlainInput(string.Empty);
            switch (routed)
            {
                case PlainInput when input.Value is UserInput marked:
                    last = await ActivatePrincipalAsync(new StepResult<string>(_coordinator, marked.Text), token, []);
                    break;
                case PlainInput:
                    last = await ActivatePrincipalAsync(input, token, []);
                    break;
                case SkillInput skill:
                    last = await ActivatePrincipalAsync(new StepResult<string>(_coordinator, skill.Text), token, [skill.Skill]);
                    break;
                default:
                    lock (_gate)
                    {
                        ApplyLocked(routed);
                    }

                    break;
            }
        }

        IStepResult? suspended = null;

        while (true)
        {
            if (last is { HasError: true })
            {
                // The principal failed: the flow has nobody left to report to. Workers are cancelled by CloseAsync.
                MarkClosing();
                return last;
            }

            if (suspended == null && last?.SuspendInfo != null)
            {
                bool busy;
                lock (_gate)
                {
                    busy = _running.Count > 0 || _queue.Count > 0 || _commands.Count > 0 || _order.Any(p => p.IsWaiting);

                    // Decided under the same lock: from here a late user message or answer is refused, not dropped.
                    _closed |= !busy;
                }

                if (!busy)
                {
                    return last;
                }

                // Accepted limitation: the principal cannot suspend natively while workers are active (a native
                // suspension is per run, and the workers would be lost). It is returned once they are done.
                suspended = last!;
                await StopPrincipalAsync("the principal asked to suspend while sub-agents are active; the suspension is returned once the running sub-agents finish");
            }

            await SyncSavedQuestionAsync(token);
            (string Text, List<string> Skills)? next = await WaitForPrincipalInputAsync(token);
            if (next == null)
            {
                return suspended ?? ClosedAtRestResult() ?? last ?? CommandOnlyResult();
            }

            last = await ActivatePrincipalAsync(new StepResult<string>(_coordinator, next.Value.Text), token, next.Value.Skills);
        }
    }

    /// <summary>
    /// The text of <paramref name="input"/> when it is what the user wrote: a <see cref="UserInput"/>, or a text that
    /// comes from outside the pipeline (the run's own input, whose step is an <see cref="Core.Steps.EmptyStep"/>, as a host builds
    /// it). Null for what another step produced.
    /// </summary>
    private static string? UserText(IStepResult input) => input switch
    {
        { Value: UserInput marked } => marked.Text,
        { StepType: nameof(Core.Steps.EmptyStep), Value: string text } => text,
        _ => null
    };

    /// <summary>
    /// Waits until there is something for the principal (returns its input) or the flow is over (returns null). Every
    /// decision is taken on the state, under the lock; the semaphore only says that the state may have changed.
    /// </summary>
    private async Task<(string Text, List<string> Skills)?> WaitForPrincipalInputAsync(CancellationToken token)
    {
        while (true)
        {
            // A run that has been cut neither activates the principal again nor ends as if it had finished: the wait
            // below can return normally with the token cancelled, when a worker the same cut cancelled signals first.
            token.ThrowIfCancellationRequested();

            // Plans the user confirmed start first: they do not wake the principal.
            List<ApprovedPlan> approved;
            lock (_gate)
            {
                approved = ApprovedPlansLocked();
            }

            if (approved.Count > 0)
            {
                await StartApprovedPlansAsync(approved, token);
                continue;
            }

            string? text = null;
            List<string> skills = [];
            bool limit = false;
            bool end = false;
            List<PrincipalQuestionClosure> closed = [];
            int next = 0;
            bool atRest = false;
            bool drained = false;
            lock (_gate)
            {
                // While draining (the step's time is up) the principal is not activated again: what is pending for it
                // is kept in the state the flow is closed with.
                if (!_principalStopped && _closedState == null && !_draining && WantsPrincipalLocked())
                {
                    if (_principalActivations >= _coordinator.Options.MaxPrincipalActivations)
                    {
                        limit = true;
                    }
                    else
                    {
                        // The input takes them (the user message that answered, the notice of the timeout): their
                        // events go out below, before the activation that carries them.
                        closed = [.. _principalClosed];
                        next = _principalActivations + 1;
                        text = ComposePrincipalInputLocked();

                        // The skills the user called go with the activation that carries the messages they came with.
                        skills = [.. _pendingSkills];
                        _pendingSkills.Clear();
                    }
                }

                if (text == null && !limit)
                {
                    // An open question of the principal keeps the flow alive like a waiting process does: its answer is
                    // a user message, and it lands under this same lock, so it either precedes this decision (and
                    // there is input) or finds the session closed.
                    // A controlled close at rest ends the loop too, with everything that waits kept as it is.
                    // A drain with nothing left working and something to go on with is not an end: it is closed
                    // below, by the routine of the controlled close.
                    drained = DrainedLocked();
                    end = !drained && (_closedState != null || (_running.Count == 0 && _queue.Count == 0 && _commands.Count == 0 && !LivePlansLocked()
                        && (_principalStopped || (!_order.Any(p => p.IsWaiting) && _principalQuestion == null))));

                    // The end is decided here, so the session closes here: a user message or an answer that arrives
                    // between this decision and CloseAsync is refused (false) instead of accepted and never read.
                    _closed |= end;
                    atRest = !end && !drained && AtRestLocked();
                }
            }

            if (limit)
            {
                await StopPrincipalAsync($"the principal reached its limit of {_coordinator.Options.MaxPrincipalActivations} activations; the running sub-agents finish and its last result is returned");
                continue;
            }

            if (text != null)
            {
                // What the storage holds for a question that has just been closed goes before its closing event.
                await SyncSavedQuestionAsync(token);
                await SendPrincipalQuestionClosedAsync(closed, next);
                return (text, skills);
            }

            if (end)
            {
                return null;
            }

            if (drained && TryClose("the time limit of its step expired and what was running has finished"))
            {
                // Decided again under the lock by the close itself; the next round finds the closed state and ends.
                continue;
            }

            if (drained)
            {
                lock (_gate)
                {
                    // The state could not be written (TryClose warned): the flow ends with what it has.
                    end = DrainCloseFailedLocked();
                    _closed |= end;
                }

                if (end)
                {
                    return null;
                }
            }

            await WaitForChangeAsync(atRest, token);
        }
    }

    /// <summary>Under the lock: whether the principal has to be activated now.</summary>
    private bool WantsPrincipalLocked()
    {
        // A plan whose live steps all wait counts as idle: it cannot move until someone answers.
        bool idle = _running.Count == 0 && _queue.Count == 0 && !PlanBusyLocked();
        List<PendingQuestion> questions = [.. CoordinatorQuestionsLocked()];
        return _pendingUser.Count > 0
            // Its own question to the user timed out: it is told, so it concludes without the answer.
            || _principalClosed.Any(c => c.Answer == null)
            || questions.Any(q => !q.Offered)
            // A completion counts while its process is still final (a message may have re-activated it since).
            || (_pendingFinished.Any(id => _processes[id].IsFinal) && (_coordinator.Options.WakePolicy == AgentWakePolicy.EachCompletion || idle))
            // A question the principal saw and did not answer is offered again when nothing else can wake it (no
            // worker to finish, no user answer to wait for, to an agent's question or to the principal's own); the
            // activation limit bounds the repetitions.
            || (questions.Count > 0 && idle && _principalQuestion == null && !_order.Any(p => p.State == AgentProcessState.WaitingUser));
    }

    private IEnumerable<PendingQuestion> CoordinatorQuestionsLocked() =>
        _order.Where(p => p.State == AgentProcessState.WaitingCoordinator && p.Question != null).Select(p => p.Question!);

    /// <summary>
    /// Stops activating the principal: what was pending for it is dropped (with a warning naming it), the waiting
    /// processes are cancelled and the principal's own open question is withdrawn, since nobody would read what they
    /// produce. The running workers are left to finish.
    /// </summary>
    private async Task StopPrincipalAsync(string reason)
    {
        List<AgentProcess> cancelled = [];
        int droppedUser;
        List<string> droppedFinished;
        string? withdrawn = null;
        lock (_gate)
        {
            if (_principalStopped)
            {
                return;
            }

            _principalStopped = true;
            droppedUser = _pendingUser.Count;
            droppedFinished = [.. _pendingFinished.Distinct(StringComparer.Ordinal)];
            _pendingUser.Clear();
            _pendingFinished.Clear();
            _pendingSkills.Clear();
            _principalNotes.Clear();

            // No activation is left to carry an answer or a timeout notice: the open question is withdrawn without an
            // event, and what closed an earlier one is not announced.
            if (_principalQuestion is { } open)
            {
                open.Timer?.Cancel();
                _principalQuestion = null;
                withdrawn = open.QuestionId;
            }

            _principalClosed.Clear();
            foreach (AgentProcess p in _order.Where(p => p.IsWaiting || p.State == AgentProcessState.Queued))
            {
                EndLocked(p, AgentProcessState.Cancelled, "cancelled: the coordinator stopped activating the principal");
                cancelled.Add(p);
            }
        }

        _logger.LogWarning(
            "Coordinator {Step}: {Reason} (flow {FlowId}). Not delivered to the principal: {Users} user message(s), completion(s) of {Finished}; cancelled while waiting: {Cancelled}; question of the principal withdrawn: {Question}.",
            CoordinatorName, reason, FlowId, droppedUser,
            droppedFinished.Count == 0 ? "none" : string.Join(", ", droppedFinished),
            cancelled.Count == 0 ? "none" : string.Join(", ", cancelled.Select(p => p.ProcessId)),
            withdrawn ?? "none");

        Signal();
        foreach (AgentProcess p in cancelled)
        {
            await SendCompletedEventAsync(p);
        }
    }

    /// <summary>
    /// Ends the session: no new answer, message or launch is accepted, every worker and timer is cancelled and awaited
    /// (no task outlives the step), and the processes still waiting or queued are marked cancelled. Each stage runs even
    /// if the previous one failed.
    /// </summary>
    internal async Task CloseAsync()
    {
        // Whoever waits for this execution of the flow to be over (the step's timeout hook) goes on from here.
        _ended.TrySetResult();

        Task[] background = [];
        List<AgentProcess> abandoned = [];
        try
        {
            lock (_gate)
            {
                _closed = true;

                // A flow closed at rest keeps its waiting processes: its saved state has them, to go on when it is resumed.
                foreach (AgentProcess p in _order.Where(p => _closedState == null && (p.IsWaiting || p.State == AgentProcessState.Queued)))
                {
                    EndLocked(p, AgentProcessState.Cancelled, "cancelled: the coordinator ended");
                    abandoned.Add(p);
                }

                background = [.. _background];
            }
        }
        finally
        {
            try
            {
                await _cancellation.CancelAsync();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Coordinator {Step}: cancelling the sub-agents threw (flow {FlowId}).", CoordinatorName, FlowId);
            }
            finally
            {
                try
                {
                    await Task.WhenAll(background);
                }
                catch (Exception ex)
                {
                    // Workers turn their own failures into state; anything left here is a bug, logged and not rethrown.
                    _logger.LogWarning(ex, "Coordinator {Step}: a sub-agent task ended with an unexpected exception (flow {FlowId}).", CoordinatorName, FlowId);
                }
                finally
                {
                    foreach (AgentProcess p in abandoned)
                    {
                        await SendCompletedEventAsync(p);
                    }

                    // What the processes left for later flows of the conversation is written before the step returns.
                    await FlushStoreAsync();

                    lock (_gate)
                    {
                        foreach (AgentProcess p in _order)
                        {
                            p.Cancellation.Dispose();
                        }

                        foreach (CancellationTokenSource timer in _timers)
                        {
                            timer.Dispose();
                        }
                    }

                    _commandCancellation.Dispose();
                    _cancellation.Dispose();
                }
            }
        }
    }

    /// <summary>
    /// One activation of the principal, on the coordinator's own context (the run's conversation) under its own path
    /// part: without a distinct path the pipeline would return the cached result of the previous activation.
    /// </summary>
    private async Task<IStepResult> ActivatePrincipalAsync(IStepResult input, CancellationToken cancellationToken, IReadOnlyList<string> skills)
    {
        int activation;
        List<(string Type, AgentProcess Process)> wokenBy;
        lock (_gate)
        {
            activation = ++_principalActivations;
            _principalActive = true;
            (wokenBy, _wokenBy) = (_wokenBy, []);
            TouchConversationLocked();
        }

        using Activity? span = AgentTelemetry.StartPrincipal(_coordinator.Principal.Name, activation, FlowId, _context.Conversation.ConversationId, wokenBy);
        try
        {
            await ActivateSkillsAsync(skills, activation);
        }
        catch (Exception ex)
        {
            Telemetry.SetError(span, ex);
            lock (_gate)
            {
                _principalActive = false;
            }

            throw;
        }

        _context.AddPathPart($"{CoordinatorName}/{_sessionId}/principal/{activation}");
        try
        {
            IStepResult result = await _runtime.ExecuteStepsWithNextStepsAsync(
                [_coordinator.Principal], input, _context, CoordinatorName, cancellationToken);
            if (result.HasError)
            {
                span?.SetTag("agent.outcome", "failed");
                Telemetry.SetError(span, result.Error?.OriginalException, result.Error?.Message);
            }
            else
            {
                bool asked;
                lock (_gate)
                {
                    asked = _principalAskedIn == activation;
                }

                span?.SetTag("agent.outcome", asked ? "waiting_user" : "completed");
                span?.SetStatus(ActivityStatusCode.Ok);
            }

            return result;
        }
        catch (OperationCanceledException)
        {
            span?.SetTag("agent.outcome", "cancelled");
            throw;
        }
        catch (Exception ex)
        {
            span?.SetTag("agent.outcome", "failed");
            Telemetry.SetError(span, ex);
            throw;
        }
        finally
        {
            _context.RemovePathPart();
            lock (_gate)
            {
                _principalActive = false;
            }
        }
    }

    /// <summary>
    /// Under the lock: the input of a re-activation, taking what is pending — user messages first, then the notice of
    /// a question of the principal that timed out, then finished processes, then every question to the coordinator
    /// still unanswered. Each part says what it is about by itself,
    /// so it still makes sense when the principal reads it back later in its compacted conversation.
    /// </summary>
    private string ComposePrincipalInputLocked()
    {
        AgentPromptProvider prompts = _coordinator.Prompts;
        List<string> sections = [];
        _wokenBy = [];
        if (_pendingUser.Count > 0)
        {
            sections.Add(prompts.Render(_pendingUser.Count > 1 ? AgentPromptNames.WakeUserMessages : AgentPromptNames.WakeUserMessage,
                new AgentPromptModels.UserMessages(string.Join("\n\n", _pendingUser.Select(m => m.TrimEnd())))));
        }

        List<PrincipalQuestion> expired = [.. _principalClosed.Where(c => c.Answer == null).Select(c => c.Question)];
        if (expired.Count > 0)
        {
            sections.Add(prompts.Render(AgentPromptNames.WakeQuestionTimedOut, new AgentPromptModels.QuestionsTimedOut(
                string.Join("\n", expired.Select(q => prompts.Render(AgentPromptNames.WakeQuestionTimedOutItem, new AgentPromptModels.QuestionTimedOut(q.QuestionId, Preview(q.Text))))),
                prompts.Get(AgentPromptNames.NoAnswerAdvice))));
        }

        List<AgentProcess> done = [.. _pendingFinished.Distinct(StringComparer.Ordinal).Select(id => _processes[id]).Where(p => p.IsFinal)];
        if (done.Count > 0)
        {
            _wokenBy.AddRange(WithSpansLocked(done).Select(p => (AgentTelemetry.FinishedLink, p)));
            sections.Add(prompts.Render(AgentPromptNames.WakeFinished, new AgentPromptModels.ItemList(string.Join("\n", done.Select(FinishedItem)))));
        }

        List<AgentProcess> asking = [.. _order.Where(p => p.State == AgentProcessState.WaitingCoordinator && p.Question != null)];
        if (asking.Count > 0)
        {
            List<string> items = [];
            foreach (AgentProcess p in asking)
            {
                PendingQuestion q = p.Question!;
                if (!q.Offered)
                {
                    _wokenBy.Add((AgentTelemetry.QuestionLink, p));
                }

                items.Add(prompts.Render(AgentPromptNames.WakeQuestionItem, new AgentPromptModels.AgentQuestion(p.ProcessId, p.Definition.Name,
                    q.QuestionId, q.Offered ? prompts.Get(AgentPromptNames.WakeQuestionStillUnanswered) : string.Empty, q.Text, AgentToolNames.AnswerQuestion)));
                q.Offered = true;
            }

            sections.Add(prompts.Render(AgentPromptNames.WakeQuestions, new AgentPromptModels.ItemList(string.Join("\n", items))));
        }

        // Notes do not wake the principal: they ride with whatever does.
        if (_principalNotes.Count > 0)
        {
            sections.Add(prompts.Render(AgentPromptNames.WakeNotes, new AgentPromptModels.ItemList(Bullets(_principalNotes))));
        }

        _pendingUser.Clear();
        _pendingFinished.Clear();
        _principalClosed.Clear();
        _principalNotes.Clear();
        return string.Join("\n\n", sections).TrimEnd();
    }

    /// <summary>Under the lock: the processes whose spans stand for <paramref name="processes"/>: a plan has none of its own, its steps do.</summary>
    private IEnumerable<AgentProcess> WithSpansLocked(IEnumerable<AgentProcess> processes) =>
        processes.SelectMany(p => p.Plan == null ? [p] : _order.Where(step => step.PlanId == p.ProcessId)).Distinct();

    /// <summary>Under the lock: <see cref="WithSpansLocked(IEnumerable{AgentProcess})"/> of the processes of this flow among <paramref name="ids"/>.</summary>
    private List<AgentProcess> WithSpansLocked(IEnumerable<string> ids) =>
        [.. WithSpansLocked(ids.Select(id => _processes.GetValueOrDefault(id)).OfType<AgentProcess>())];

    /// <summary>Under the lock: the lines of one finished process in the wake-up message.</summary>
    private string FinishedItem(AgentProcess p)
    {
        AgentPromptProvider prompts = _coordinator.Prompts;
        List<string> lines =
        [
            prompts.Render(AgentPromptNames.WakeFinishedItem, new AgentPromptModels.FinishedProcess(p.ProcessId, p.Definition.Name, StatusText(p.State), Preview(p.Task)))
        ];
        if (p.ResultRead)
        {
            // It ended while the principal was busy and the principal already read it: the notice still comes
            // (every completion wakes it), but it must not answer the same result twice.
            lines.Add(prompts.Render(AgentPromptNames.WakeFinishedAlreadyRead, new AgentPromptModels.ProcessReference(p.ProcessId, AgentToolNames.ReadResults)));
        }

        if (_coordinator.Options.ResultDelivery == AgentResultDelivery.Inline)
        {
            lines.Add(p.State == AgentProcessState.Completed
                ? prompts.Render(AgentPromptNames.WakeFinishedResult, new AgentPromptModels.ProcessOutcome(p.ProcessId, p.Result ?? string.Empty))
                : prompts.Render(AgentPromptNames.WakeFinishedError, new AgentPromptModels.ProcessOutcome(p.ProcessId, p.Error ?? "(cancelled)")));
        }
        else
        {
            lines.Add(prompts.Render(AgentPromptNames.WakeFinishedReference, new AgentPromptModels.ProcessReference(p.ProcessId, AgentToolNames.ReadResults)));
        }

        return string.Join("\n", lines);
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // PRINCIPAL TOOLS
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// The principal's own <see cref="AgentToolNames.AskUser"/>: records the question as the open one (an earlier one
    /// still open is replaced, with no event of its own), starts its timeout if there is one and sends its event.
    /// Returns the text that ends the turn, or (false) an error text for the model when this activation already asked.
    /// </summary>
    /// <remarks>
    /// The question is open from here, not from the end of the turn. Everything that decides on it (this record, the
    /// user message that answers it, its timeout, the end of the flow) reads and writes it under the session's lock: a
    /// message accepted before this point is not its answer and one accepted after it is, whatever the turn is doing.
    /// The coordinator's loop acts on none of it before this activation has returned, so the events that close a
    /// question always follow the one that announced it.
    /// </remarks>
    internal async Task<(bool Asked, string Text)> AskUserAsync(string question, IReadOnlyList<string> options, AgentPlanInfo? plan = null)
    {
        PrincipalQuestion asked;
        lock (_gate)
        {
            if (_closed || _principalStopped)
            {
                return (false, "Error: the coordinator is closing; the user cannot be asked.");
            }

            // One question per turn: a second ask in the same batch would not stop the loop (the first one does) and
            // would replace the question the user is already reading.
            if (_principalAskedIn == _principalActivations)
            {
                return (false, "Error: this turn already asked a question; only one question per turn. Wait for its answer.");
            }

            // A presented result is the answer of this turn already.
            if (_principalPresentedIn == _principalActivations)
            {
                return (false, "Error: this turn presented a result and ends with it; ask in a later turn.");
            }

            _principalAskedIn = _principalActivations;
            _principalQuestion?.Timer?.Cancel();
            asked = new PrincipalQuestion($"q-{NewId()}", question, options, _principalActivations) { Plan = plan };
            _principalQuestion = asked;
            if (_coordinator.Options.UserQuestionTimeout is { } timeout)
            {
                asked.Timer = CancellationTokenSource.CreateLinkedTokenSource(_cancellation.Token);
                AddTimerLocked(asked.Timer);
                TrackLocked(TimeOutPrincipalQuestionAsync(asked, timeout, asked.Timer.Token));
            }
        }

        _logger.LogInformation("Coordinator {Step}: the principal asks the user question {QuestionId} (plan to confirm: {PlanId}, flow {FlowId}).",
            CoordinatorName, asked.QuestionId, plan?.ProcessId, FlowId);
        _logger.LogTrace("Question {QuestionId}: {Question}", asked.QuestionId, asked.Text);
        await _context.SendEventAsync(new CoordinatorQuestionEvent
        {
            StepName = CoordinatorName,
            CorrelationId = FlowId,
            StepPath = PrincipalPath(asked.Activation),
            QuestionId = asked.QuestionId,
            Question = asked.Text,
            Options = asked.Options,
            Plan = plan
        }, CancellationToken.None);

        return (true, plan == null
            ? CoordinatorAskUserTool.Render(_coordinator.Prompts, asked.QuestionId, asked.Text, asked.Options)
            : _coordinator.Prompts.Render(AgentPromptNames.PlanConfirmAsked, new AgentPromptModels.PlanProposed(
                plan.ProcessId, asked.QuestionId, options[0], asked.Text, AskUserOptions.Render(_coordinator.Prompts, options))));
    }

    /// <summary>
    /// <see cref="AgentCoordinatorOptions.UserQuestionTimeout"/> for the principal's question: when it is still the open
    /// one at the deadline, it is withdrawn and the principal is woken with a notice saying so.
    /// </summary>
    private async Task TimeOutPrincipalQuestionAsync(PrincipalQuestion question, TimeSpan timeout, CancellationToken token)
    {
        try
        {
            await Task.Delay(timeout, token);
        }
        catch (OperationCanceledException)
        {
            // Answered, replaced, withdrawn or session closed: the timer is not needed any more.
            return;
        }

        lock (_gate)
        {
            // Under the lock the answer lands under: whichever of the two gets here first closes the question, and the
            // other finds it is no longer the open one.
            // While draining the question is left open: the state of the close keeps it, with the time it has waited,
            // and its timeout goes on when the flow is resumed.
            if (_closed || _principalStopped || _draining || !ReferenceEquals(_principalQuestion, question))
            {
                return;
            }

            _principalQuestion = null;
            _principalClosed.Add(new PrincipalQuestionClosure(question, null));
        }

        _logger.LogInformation("Coordinator {Step}: question {QuestionId} of the principal was not answered within {Timeout}; the principal continues without it (flow {FlowId}).",
            CoordinatorName, question.QuestionId, timeout, FlowId);
        Signal();
    }

    /// <summary>
    /// The events of the questions of the principal that the input of activation <paramref name="activation"/> closes:
    /// answered by the user message it carries, or timed out. Sent before that activation starts.
    /// </summary>
    private async Task SendPrincipalQuestionClosedAsync(List<PrincipalQuestionClosure> closed, int activation)
    {
        foreach (PrincipalQuestionClosure closure in closed)
        {
            if (closure.Answer is { } answer)
            {
                _logger.LogInformation("Coordinator {Step}: the user answered question {QuestionId} of the principal (flow {FlowId}).",
                    CoordinatorName, closure.Question.QuestionId, FlowId);
                _logger.LogTrace("Answer to question {QuestionId}: {Answer}", closure.Question.QuestionId, answer);
                await _context.SendEventAsync(new CoordinatorAnsweredEvent
                {
                    StepName = CoordinatorName,
                    CorrelationId = FlowId,
                    StepPath = PrincipalPath(activation),
                    QuestionId = closure.Question.QuestionId,
                    Answer = answer
                }, CancellationToken.None);
            }
            else
            {
                await _context.SendEventAsync(new CoordinatorQuestionTimedOutEvent
                {
                    StepName = CoordinatorName,
                    CorrelationId = FlowId,
                    StepPath = PrincipalPath(activation),
                    QuestionId = closure.Question.QuestionId,
                    Timeout = _coordinator.Options.UserQuestionTimeout ?? TimeSpan.Zero
                }, CancellationToken.None);
            }
        }
    }

    /// <summary>Under the lock: a process of this flow as <see cref="AgentToolNames.ReadResults"/> shows it; a final one counts as read.</summary>
    private JObject ResultItemLocked(AgentProcess p)
    {
        JObject item = new()
        {
            ["processId"] = p.ProcessId,
            ["agent"] = p.Definition.Name,
            ["task"] = p.Task,
            ["status"] = StatusText(p.State)
        };
        if (p.Messages.Count > 0)
        {
            // What the principal asked after the task: without it, it would read the task alone and forget
            // that it had changed the brief since.
            item["messagesSent"] = new JArray(p.Messages.Select(m => (JToken)m));
        }

        if (p.Inputs.Count > 0)
        {
            item["inputs"] = new JArray(p.Inputs.Select(m => (JToken)m));
        }

        if (p.Plan is { } run)
        {
            // A plan: what it runs, and how far each step got.
            item["kind"] = "plan";
            if (run.Info.Workflow != null)
            {
                item["workflow"] = run.Info.Workflow;
            }

            item["steps"] = StepsJson(run.Info, p);
        }
        else if (p.PlanId != null)
        {
            item["plan"] = p.PlanId;
            item["planStep"] = p.PlanStepId;
        }

        if (p.IsFinal)
        {
            p.ResultRead = true;
        }

        switch (p.State)
        {
            case AgentProcessState.Completed:
                item["result"] = p.Result;
                break;
            case AgentProcessState.Failed:
            case AgentProcessState.Cancelled:
                item["error"] = p.Error ?? "cancelled";
                break;
            default:
                item["note"] = p.IsWaiting
                    ? $"waiting for an answer to question {p.Question?.QuestionId}"
                    : "still running; you will be told when it finishes";
                if (p.Result != null)
                {
                    item["previousResult"] = p.Result;
                }

                break;
        }

        return item;
    }

    internal async Task<string> ListAgentsAsync()
    {
        // The agents beyond the catalog are read again first (outside the lock): another flow of the conversation, or
        // a command of the user, may have changed them.
        RefreshConversationView();
        await RefreshLibraryAsync(warn: false);
        List<AgentResultRecord> earlier = await ListEarlierAsync();
        IReadOnlyList<AgentWorkflow> workflows = _coordinator.GetWorkflows(_logger);
        lock (_gate)
        {
            JObject list = new()
            {
                ["catalog"] = new JArray(_coordinator.Agents.Where(a => !a.DisableModelInvocation).Select(a =>
                {
                    (IReadOnlyList<string> tools, IReadOnlyList<string> skills) = _coordinator.CapabilitiesOf(a.Step);
                    return new JObject
                    {
                        ["agent"] = a.Name,
                        ["tool"] = a.ToolName,
                        ["description"] = a.Description,
                        ["tools"] = new JArray(tools.Select(t => (JToken)t)),
                        ["skills"] = new JArray(skills.Select(k => (JToken)k))
                    };
                })),
                ["processes"] = new JArray(_order.Select(p => new JObject
                {
                    ["processId"] = p.ProcessId,
                    ["agent"] = p.Definition.Name,
                    ["task"] = Preview(p.Task),
                    ["status"] = StatusText(p.State),
                    ["questionId"] = p.IsWaiting ? p.Question?.QuestionId : null,
                    ["question"] = p.IsWaiting ? p.Question?.Text : null,
                    ["launchedBy"] = p.CommandId != null ? "user" : p.LaunchCommandId != null ? $"user via /{p.Definition.Name}" : null,
                    ["inputs"] = p.Inputs.Count > 0 ? new JArray(p.Inputs.Select(i => (JToken)i)) : null,
                    ["kind"] = p.Plan != null ? "plan" : null,
                    ["plan"] = p.PlanId
                }))
            };

            if (workflows.Count > 0)
            {
                list["workflows"] = new JArray(workflows.Select(w => new JObject { ["workflow"] = w.Name, ["description"] = w.Description }));
                list["runWorkflowsWith"] = $"{AgentToolNames.RunPlan} (workflow, title, brief, inputs)";
            }

            if (_coordinator.SharedTools.Count + _coordinator.SharedSkills.Count > 0)
            {
                list["everyAgentHas"] = new JObject
                {
                    ["tools"] = new JArray(_coordinator.SharedTools.Select(t => (JToken)t.Name)),
                    ["skills"] = new JArray(_coordinator.SharedSkills.Select(k => (JToken)k.Name))
                };
            }

            if (_factory != null)
            {
                list["created"] = new JArray(CreatedAgentsLocked().Where(a => !a.DisableModelInvocation).Select(a => new JObject
                {
                    ["agent"] = a.Name,
                    ["origin"] = a.Origin == AgentOrigin.Library ? "library" : "conversation",
                    ["description"] = a.Description,
                    ["tools"] = new JArray(a.Tools.Select(t => (JToken)t)),
                    ["skills"] = new JArray(a.Skills.Select(k => (JToken)k)),
                    ["available"] = a.Available,
                    ["unavailable"] = a.Unavailable
                }));
                list["launchWith"] = $"{AgentToolNames.LaunchAgent} (agent, task) for the created agents; agent_<name> for the catalog";
            }

            if (earlier.Count > 0)
            {
                // Read-only: their results can be read, presented and passed as inputs; nothing else.
                list["earlierProcesses"] = new JArray(earlier.Select(r => new JObject
                {
                    ["processId"] = r.ProcessId,
                    ["agent"] = r.AgentName,
                    ["task"] = Preview(r.Task),
                    ["status"] = StatusText(r.State),
                    ["flow"] = string.Equals(r.FlowId, FlowId, StringComparison.Ordinal) ? "current" : "earlier",
                    ["readOnly"] = true,
                    ["launchedBy"] = r.CommandName != null ? "user" : null
                }));
            }

            return list.ToString(Formatting.None);
        }
    }

    /// <summary>
    /// A message for a process: queued in its inbox when it runs (or waits for a slot), a re-activation on its own
    /// conversation when it has completed; an error text otherwise.
    /// </summary>
    internal string SendMessage(string processId, string message)
    {
        lock (_gate)
        {
            if (!_processes.TryGetValue(processId, out AgentProcess? p))
            {
                return $"Error: unknown process id '{processId}'.";
            }

            if (p.CommandId != null)
            {
                return $"Error: process {processId} was launched by the user with /{p.CommandName} and answers the user; it takes no messages from you.";
            }

            if (p.Plan != null)
            {
                return $"Error: process {processId} is a plan and takes no messages. Message one of its steps while it runs, or cancel the plan with {AgentToolNames.Cancel} and run another one.";
            }

            if (p.PlanId != null && p.IsFinal)
            {
                return $"Error: process {processId} is a step of plan {p.PlanId} and has finished ({StatusText(p.State)}); its result already went on to the plan. It takes no more messages.";
            }

            message = AgentFactory.PlainToolNames(message, p.Definition.Step);
            switch (p.State)
            {
                case AgentProcessState.Running:
                case AgentProcessState.Queued:
                    p.Inbox.Add(message);
                    p.Messages.Add(message);
                    return $"Message queued for process {processId}: it receives it with its next tool result, or as its next input if its turn ends first.";

                case AgentProcessState.Completed:
                    if (_closed)
                    {
                        return "Error: the coordinator is closing.";
                    }

                    p.EndedAt = null;
                    p.Messages.Add(message);
                    p.ResultRead = false;
                    StartOrQueueLocked(p, new Activation(_coordinator.Prompts.Render(AgentPromptNames.CoordinatorMessage, new AgentPromptModels.CoordinatorMessage(message)), null, null, false));
                    return $"Process {processId} had completed; it continues on its conversation with your message"
                        + (p.State == AgentProcessState.Queued ? " as soon as a worker slot is free" : "")
                        + ". You will be told when it finishes.";

                case AgentProcessState.WaitingUser:
                case AgentProcessState.WaitingCoordinator:
                    return $"Error: process {processId} is not running, it waits for an answer to question {p.Question?.QuestionId}."
                        + (p.State == AgentProcessState.WaitingCoordinator ? $" Answer it with {AgentToolNames.AnswerQuestion}." : " The user has to answer it.");

                default:
                    return $"Error: process {processId} already finished ({StatusText(p.State)}); it cannot take messages.";
            }
        }
    }

    /// <summary>
    /// Cancels a process of the flow for the user (the host's stop button, or <c>/cancel</c>): whoever launched it. A
    /// process that runs is stopped (its interrupted turn leaves nothing in its conversation); one that waits or is
    /// queued ends at once. The principal is told as of any finished process, unless it was the one that launched it
    /// with a command of the user. False when there is no such process, it had already finished, or the coordinator is
    /// closing.
    /// </summary>
    public bool CancelProcess(string processId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(processId);
        (CancelOutcome outcome, _) = CancelProcessCore(processId, byPrincipal: false, out AgentProcess? ended);
        if (ended != null)
        {
            lock (_gate)
            {
                TrackLocked(Task.Run(() => SendCompletedEventAsync(ended)));
            }
        }

        return outcome is CancelOutcome.Cancelled or CancelOutcome.Cancelling;
    }

    /// <summary>
    /// <see cref="AgentToolNames.Cancel"/> of the principal: a process of this flow, by its id or by the name of its agent
    /// when that agent has exactly one live process; only the processes the principal launched (one a command of the
    /// user started is the user's to stop). The cancel is the one of <c>/cancel</c>: what the process did is kept, its
    /// interrupted turn leaves nothing in its conversation, and its <see cref="Events.AgentCompletedEvent"/> says
    /// cancelled, with <paramref name="reason"/> in its error when the principal gave one.
    /// </summary>
    internal async Task<string> CancelAsync(string? processId, string? agentName = null, string? reason = null)
    {
        if (processId == null)
        {
            if (string.IsNullOrWhiteSpace(agentName))
            {
                return "Error: name the process to stop: 'processId', or 'agent' when that agent has a single live process.";
            }

            if (ResolveByAgent(agentName.Trim(), out string? error) is not { } resolved)
            {
                return error!;
            }

            processId = resolved;
        }
        else if (await EarlierProcessAsync(processId) is { } earlier)
        {
            return ReadOnlyError(earlier, "cancel");
        }

        (CancelOutcome outcome, string? status) = CancelProcessCore(processId, byPrincipal: true, out AgentProcess? ended, reason);
        if (ended != null)
        {
            await SendCompletedEventAsync(ended);
        }

        return outcome switch
        {
            CancelOutcome.Cancelled => $"Process {processId} cancelled.",
            CancelOutcome.Cancelling => $"Process {processId} is being cancelled; its interrupted turn leaves nothing in its conversation.",
            CancelOutcome.Finished => $"Process {processId} already finished ({status}); there is nothing to stop.",
            CancelOutcome.Refused => $"Error: process {processId} was launched by the user with /{status}; only the user can stop it (with /{AgentCommandNames.Cancel} {processId}).",
            CancelOutcome.Closing => "Error: the coordinator is closing.",
            _ => $"Error: unknown process id '{processId}'."
        };
    }

    /// <summary>
    /// The live process of <paramref name="agentName"/> (its name or its launch tool, ignoring case) the principal may
    /// stop; null with the text for the model when there is none (it says whether that agent's processes had all
    /// finished or were the user's) or there are several (it lists them, to choose by id).
    /// </summary>
    private string? ResolveByAgent(string agentName, out string? error)
    {
        lock (_gate)
        {
            List<AgentProcess> ofAgent = [.. _order.Where(p =>
                string.Equals(p.Definition.Name, agentName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(p.Definition.ToolName, agentName, StringComparison.OrdinalIgnoreCase))];
            List<AgentProcess> live = [.. ofAgent.Where(p => !p.IsFinal && p.CommandId == null)];
            switch (live.Count)
            {
                case 1:
                    error = null;
                    return live[0].ProcessId;
                case > 1:
                    error = $"Error: the agent '{agentName}' has {live.Count} live processes; stop one by its processId: "
                        + string.Join("; ", live.Select(Candidate)) + ".";
                    return null;
            }

            if (ofAgent.Exists(p => !p.IsFinal))
            {
                error = $"Error: the live processes of the agent '{agentName}' were launched by the user; only the user can stop them: "
                    + string.Join("; ", ofAgent.Where(p => !p.IsFinal).Select(Candidate)) + ".";
            }
            else if (ofAgent.Count > 0)
            {
                error = $"The agent '{agentName}' has no live process in this flow; there is nothing to stop. Its processes already finished: "
                    + string.Join("; ", ofAgent.Select(Candidate)) + ".";
            }
            else
            {
                List<AgentProcess> others = [.. _order.Where(p => !p.IsFinal && p.CommandId == null)];
                error = $"Error: no process of an agent named '{agentName}' in this flow."
                    + (others.Count == 0 ? " No process is live." : " The live processes are: " + string.Join("; ", others.Select(Candidate)) + ".");
            }

            return null;
        }

        static string Candidate(AgentProcess p) => $"{p.ProcessId} ({p.Definition.Name}, {StatusText(p.State)}, task: {Preview(p.Task)})";
    }

    private enum CancelOutcome
    {
        Cancelled,
        Cancelling,
        NotFound,
        Finished,
        Refused,
        Closing
    }

    /// <summary>
    /// The cancel of a process, decided under the lock: a waiting or queued one ends here (<paramref name="ended"/>: its
    /// events are the caller's to send), a running one has its token cancelled, outside the lock. The status returned
    /// is the state of a finished process, or the command of a process the principal may not cancel. A
    /// <paramref name="reason"/> the principal gave goes after the usual one, in the error the process ends with.
    /// </summary>
    private (CancelOutcome Outcome, string? Status) CancelProcessCore(string processId, bool byPrincipal, out AgentProcess? ended, string? reason = null)
    {
        ended = null;
        CancellationTokenSource? toCancel;
        lock (_gate)
        {
            if (!_processes.TryGetValue(processId, out AgentProcess? p))
            {
                return (CancelOutcome.NotFound, null);
            }

            if (p.IsFinal)
            {
                return (CancelOutcome.Finished, StatusText(p.State));
            }

            if (byPrincipal && p.CommandId != null)
            {
                return (CancelOutcome.Refused, p.CommandName);
            }

            // A flow being closed keeps (at rest) or cancels (otherwise) its processes by itself.
            if (_closed)
            {
                return (CancelOutcome.Closing, null);
            }

            p.CancelledByPrincipal = byPrincipal;
            p.CancelReason = (byPrincipal ? "cancelled by the coordinator" : "cancelled by the user")
                + (string.IsNullOrWhiteSpace(reason) ? string.Empty : ": " + reason.Trim());
            if (p.IsWaiting || p.State == AgentProcessState.Queued)
            {
                EndLocked(p, AgentProcessState.Cancelled, p.CancelReason);
                ended = p;
                toCancel = null;
            }
            else
            {
                toCancel = p.Cancellation;
            }
        }

        if (ended != null)
        {
            Signal();
            return (CancelOutcome.Cancelled, null);
        }

        // Outside the lock: cancelling runs the registered callbacks, and continuations may run inline.
        toCancel!.Cancel();
        return (CancelOutcome.Cancelling, null);
    }

    internal string AnswerFromCoordinator(string processId, string questionId, string answer) =>
        TryAnswer(processId, questionId, answer, AgentQuestionTarget.Coordinator, out string? error)
            ? $"Answer delivered: process {processId} continues. You will be told when it finishes."
            : error!;

    private bool TryAnswer(string processId, string questionId, string answer, AgentQuestionTarget target, out string? error, bool resuming = false)
    {
        lock (_gate)
        {
            // While draining, an answer of the user is refused (the host resumes the flow with it); one of the
            // principal, whose turn is still running, is taken, and the re-activation it causes is held in the queue.
            // So is the answer a flow is resumed with: the host has already given it.
            if (_closed || _principalStopped || (_draining && target == AgentQuestionTarget.User && !resuming))
            {
                error = "Error: the coordinator no longer accepts answers.";
                return false;
            }

            if (!_processes.TryGetValue(processId, out AgentProcess? p))
            {
                error = $"Error: unknown process id '{processId}'.";
                return false;
            }

            if (!p.IsWaiting || p.Question is not { } question || question.QuestionId != questionId || question.Target != target)
            {
                error = $"Error: process {processId} is not waiting for an answer to question '{questionId}'"
                    + (target == AgentQuestionTarget.Coordinator && p.Question?.Target == AgentQuestionTarget.User ? " from the coordinator (it asked the user)." : ".");
                return false;
            }

            if (target == AgentQuestionTarget.Coordinator)
            {
                answer = AgentFactory.PlainToolNames(answer, p.Definition.Step);
            }

            p.Question = null;
            StopTimerLocked(question);
            StartOrQueueLocked(p, new Activation(WithInbox(p, answer), question, target, false) { Answer = answer });
        }

        Signal();
        error = null;
        return true;
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // SUB-AGENT SIDE
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Records a question of the process's current turn and returns the text that ends the turn, or null when the turn
    /// already asked one. The question only
    /// stands if the turn ends with exactly that cut (see the worker): a retry, a final-answer prompt or a failure
    /// after the tool call drops it. It is published when the turn has ended, never here: an answer must not
    /// re-activate a process whose previous activation is still finalizing its conversation.
    /// <paramref name="options"/> are the alternatives offered with it (none for an open question): they travel with
    /// the question and are listed in the text that ends the turn, so the agent's conversation keeps what it offered.
    /// </summary>
    internal string? RecordQuestion(AgentProcess process, AgentQuestionTarget target, string question, IReadOnlyList<string> options)
    {
        string questionId = $"q-{Guid.NewGuid().ToString("N")[..8]}";
        string stop = _coordinator.Prompts.Render(AgentPromptNames.AgentQuestionStop, new AgentPromptModels.AgentQuestionStop(questionId,
            target == AgentQuestionTarget.User ? "user" : "coordinator", question, AskUserOptions.Render(_coordinator.Prompts, options)));
        lock (_gate)
        {
            // One question per turn: a second ask in the same batch would not stop the loop (the first one does) and
            // would vanish while its result said it was sent. Null makes the tool answer that call with an error.
            if (process.AskedThisTurn.Count > 0)
            {
                return null;
            }

            process.AskedThisTurn.Add(new PendingQuestion(questionId, target, question, stop, process.Activations) { Options = options });
        }

        return stop;
    }

    /// <summary>
    /// The messages waiting in the inbox of the process, as a delimited block; false when there are none. They are
    /// remembered as delivered in this turn: if the turn is cut right after this tool batch, the model never read them
    /// and they go back to the inbox.
    /// </summary>
    internal bool TryDrainInbox(AgentProcess process, [NotNullWhen(true)] out string? block)
    {
        List<string> messages;
        lock (_gate)
        {
            if (process.Inbox.Count == 0)
            {
                block = null;
                return false;
            }

            messages = [.. process.Inbox];
            process.Inbox.Clear();
            process.DeliveredThisTurn.AddRange(messages);
        }

        block = "\n\n" + _coordinator.Prompts.Render(AgentPromptNames.InboxWhileWorking, new AgentPromptModels.ItemList(Bullets(messages)));
        return true;
    }

    /// <summary>Under the lock: <paramref name="input"/> followed by whatever is left in the inbox (which is emptied).</summary>
    private string WithInbox(AgentProcess process, string input)
    {
        if (process.Inbox.Count == 0)
        {
            return input;
        }

        string block = "\n\n" + _coordinator.Prompts.Render(AgentPromptNames.InboxAtActivation, new AgentPromptModels.ItemList(Bullets(process.Inbox)));
        process.Inbox.Clear();
        return input + block;
    }

    /// <summary>The text of an agent whose question got no answer in time.</summary>
    private string NoAnswerInput =>
        _coordinator.Prompts.Render(AgentPromptNames.AgentNoAnswer, new AgentPromptModels.NoAnswer(_coordinator.Prompts.Get(AgentPromptNames.NoAnswerAdvice)));

    /// <summary>Each text as a <c>- </c> line.</summary>
    private static string Bullets(IEnumerable<string> items) => string.Join("\n", items.Select(m => "- " + m));

    /// <summary>
    /// Under the lock: starts the activation if a worker slot is free and nobody is ahead in the queue; queues it
    /// otherwise, and always while the session holds new work (<see cref="HoldingLocked"/>).
    /// </summary>
    private void StartOrQueueLocked(AgentProcess process, Activation activation)
    {
        if (!HoldingLocked && _running.Count < _coordinator.Options.MaxConcurrentAgents && _queue.Count == 0)
        {
            StartWorkerLocked(process, activation);
        }
        else
        {
            process.State = AgentProcessState.Queued;
            _queue.Add((process, activation));
        }
    }

    /// <summary>Under the lock: starts queued activations, in arrival order, while there are free slots.</summary>
    private void StartQueuedLocked()
    {
        while (!_closed && !HoldingLocked && _queue.Count > 0 && _running.Count < _coordinator.Options.MaxConcurrentAgents)
        {
            (AgentProcess process, Activation activation) = _queue[0];
            _queue.RemoveAt(0);
            StartWorkerLocked(process, activation);
        }
    }

    /// <summary>Under the lock: marks the process running and starts a worker for one or more activations.</summary>
    private void StartWorkerLocked(AgentProcess process, Activation activation)
    {
        process.State = AgentProcessState.Running;
        process.Error = null;
        process.Fault = null;
        _running.Add(process.ProcessId);
        TrackLocked(Task.Run(() => RunWorkerAsync(process, activation)));
    }

    /// <summary>
    /// Under the lock: the final transition of a process — state, end time, out of the running set and the queue, its
    /// completion pending for the principal (unless the principal cancelled it), and the next queued activation started.
    /// </summary>
    private void EndLocked(AgentProcess process, AgentProcessState state, string? error, string? result = null)
    {
        process.State = state;
        process.Error = error;
        if (process.Question != null)
        {
            StopTimerLocked(process.Question);
            process.Question = null;
        }

        process.EndedAt = DateTimeOffset.UtcNow;
        if (state == AgentProcessState.Completed)
        {
            process.Result = result;
        }

        // A plan waiting for this step goes on (continuations run asynchronously, never under this lock).
        process.Finished.TrySetResult();

        SaveRecordLocked(process);

        _running.Remove(process.ProcessId);
        _queue.RemoveAll(q => ReferenceEquals(q.Process, process));
        if (process.CommandId != null)
        {
            // A process of a command of the user answers the user, not the principal.
            _lastCommandMessage = state == AgentProcessState.Completed ? result : error ?? "cancelled";
        }
        else if (process.PlanId == null && !process.CancelledByPrincipal && !_principalStopped && !_closed)
        {
            // A step of a plan goes on to the plan, not to the principal: the plan's own end wakes it.
            _pendingFinished.Add(process.ProcessId);
        }

        StartQueuedLocked();
    }

    /// <summary>
    /// The worker of a process: runs activations until the process finishes, asks a question or is cancelled. A
    /// message left unread when a turn ends re-activates it at once. Never throws, and always leaves the process in a
    /// final or waiting state, signalled to the coordinator: a failure is a completion for the principal.
    /// </summary>
    private async Task RunWorkerAsync(AgentProcess process, Activation start)
    {
        bool settled = false;
        List<AgentProcess> inputs;
        lock (_gate)
        {
            inputs = WithSpansLocked(process.Inputs);
        }

        using Activity? span = AgentTelemetry.Start(process, start, FlowId, _context.Conversation.ConversationId, inputs);
        try
        {
            if (process.Activations == 0)
            {
                _logger.LogInformation("Coordinator {Step}: agent {Agent} started as process {ProcessId} (plan {PlanId}, flow {FlowId}).",
                    CoordinatorName, process.Definition.Name, process.ProcessId, process.PlanId, FlowId);
                _logger.LogTrace("Task of process {ProcessId}: {Task}", process.ProcessId, process.Task);
            }

            if (start.Answered is { } answered)
            {
                await answered.Announced.Task.WaitAsync(process.Cancellation.Token);
                await SendAnswerEventAsync(process, answered, start);
            }

            string? next = start.Message;
            while (next != null)
            {
                int activation;
                lock (_gate)
                {
                    activation = ++process.Activations;
                    process.AskedThisTurn.Clear();
                    process.DeliveredThisTurn.Clear();
                }

                await _context.SendEventAsync(new AgentStartedEvent
                {
                    StepName = CoordinatorName,
                    CorrelationId = FlowId,
                    StepPath = ActivationPath(process, activation),
                    ProcessId = process.ProcessId,
                    AgentName = process.Definition.Name,
                    Task = process.Task,
                    Activation = activation,
                    Inputs = process.Inputs,
                    PlanId = process.PlanId,
                    PlanStepId = process.PlanStepId
                }, CancellationToken.None);

                IStepResult? result = null;
                string? failure = null;
                Exception? fault = null;
                try
                {
                    result = await RunAgentTurnAsync(process, next, activation);
                }
                catch (Exception ex)
                {
                    failure = ex.Message;
                    fault = ex;
                }

                // Everything that can throw is computed before taking the lock.
                bool succeeded = failure == null && result is { HasError: false };
                string? stopMessage = (result as LlmStepResult)?.ToolLoopStopMessage;
                string text = string.Empty;
                if (succeeded)
                {
                    try
                    {
                        text = ResultText(result);
                    }
                    catch (Exception ex)
                    {
                        succeeded = false;
                        failure = $"the agent's result could not be read: {ex.Message}";
                        fault = ex;
                    }
                }

                failure ??= succeeded ? null : result?.Error?.Message ?? "the agent step returned no result";

                next = null;
                PendingQuestion? asked = null;
                AgentProcessState? ended = null;
                bool held = false;
                lock (_gate)
                {
                    // Messages a tool appended in a batch after which the model was never called again (a cut turn, a
                    // failure) were not read: they go back, first, so the next input carries them.
                    if (!succeeded || stopMessage != null)
                    {
                        process.Inbox.InsertRange(0, process.DeliveredThisTurn);
                    }

                    process.DeliveredThisTurn.Clear();

                    // The turn asked a question only if it ended with exactly the cut that question's tool asked for.
                    PendingQuestion? question = succeeded
                        ? process.AskedThisTurn.FirstOrDefault(q => q.StopText == (stopMessage ?? text))
                        : null;
                    process.AskedThisTurn.Clear();

                    // The cancel (CancelReason, CancelledByPrincipal) is set under this lock and the token is cancelled just
                    // after it, outside: a turn that settles in between is already cancelled, so no question stands (and
                    // the principal is not told when it was the one that cancelled it).
                    if (process.Cancellation.IsCancellationRequested || process.CancelReason != null || process.CancelledByPrincipal)
                    {
                        EndLocked(process, AgentProcessState.Cancelled, process.CancelReason ?? (process.CancelledByPrincipal ? "cancelled by the coordinator" : "cancelled"));
                        ended = AgentProcessState.Cancelled;
                    }
                    else if (question != null && (_principalStopped || _closed))
                    {
                        EndLocked(process, AgentProcessState.Cancelled, "cancelled: it asked a question after the coordinator stopped taking answers");
                        ended = AgentProcessState.Cancelled;
                    }
                    else if (question != null)
                    {
                        process.Question = question;
                        process.State = question.Target == AgentQuestionTarget.User ? AgentProcessState.WaitingUser : AgentProcessState.WaitingCoordinator;
                        _running.Remove(process.ProcessId);
                        StartQueuedLocked();
                        asked = question;
                        if (question.Target == AgentQuestionTarget.User && _coordinator.Options.UserQuestionTimeout is { } timeout)
                        {
                            question.Timer = CancellationTokenSource.CreateLinkedTokenSource(_cancellation.Token);
                            AddTimerLocked(question.Timer);
                            TrackLocked(TimeOutQuestionAsync(process, question, timeout, question.Timer.Token));
                        }
                    }
                    else if (!succeeded)
                    {
                        process.Fault = fault;
                        EndLocked(process, AgentProcessState.Failed, failure);
                        ended = AgentProcessState.Failed;
                    }
                    else if (process.Inbox.Count > 0 && HoldingLocked)
                    {
                        // The turn ended without reading what was sent to it, and the step's time is up: the turn
                        // those messages would start now waits in the queue, which the state of the close keeps.
                        process.State = AgentProcessState.Queued;
                        _running.Remove(process.ProcessId);
                        _queue.Add((process, new Activation(WithInbox(process, string.Empty).TrimStart(), null, null, false)));
                        held = true;
                    }
                    else if (process.Inbox.Count > 0)
                    {
                        // The turn ended without reading what was sent to it: those messages are its next input.
                        next = WithInbox(process, string.Empty).TrimStart();
                    }
                    else
                    {
                        EndLocked(process, AgentProcessState.Completed, null, text);
                        ended = AgentProcessState.Completed;
                    }

                    settled = next == null;
                    if (settled)
                    {
                        AgentTelemetry.SetOutcome(span, process);
                    }
                }

                if (asked != null)
                {
                    Signal();
                    await PublishQuestionAsync(process, asked);
                }
                else if (ended != null)
                {
                    Signal();
                    await SendCompletedEventAsync(process);
                }
                else if (held)
                {
                    Signal();
                }
            }
        }
        catch (Exception ex)
        {
            if (!settled)
            {
                bool cancelled = process.Cancellation.IsCancellationRequested;
                lock (_gate)
                {
                    if (!process.IsFinal && !process.IsWaiting)
                    {
                        process.Fault = cancelled ? null : ex;
                        EndLocked(process, cancelled ? AgentProcessState.Cancelled : AgentProcessState.Failed,
                            cancelled ? process.CancelReason ?? "cancelled" : $"the worker failed: {ex.Message}");
                    }

                    AgentTelemetry.SetOutcome(span, process);
                }

                Signal();
                await SendCompletedEventAsync(process);
            }
        }
    }

    private async Task PublishQuestionAsync(AgentProcess process, PendingQuestion question)
    {
        try
        {
            _logger.LogInformation("Coordinator {Step}: agent {Agent} ({ProcessId}) asks the {Target} question {QuestionId}, with {Options} options (flow {FlowId}).",
                CoordinatorName, process.Definition.Name, process.ProcessId, question.Target, question.QuestionId, question.Options.Count, FlowId);
            _logger.LogTrace("Question {QuestionId}: {Question}", question.QuestionId, question.Text);
            Telemetry.AddEvent(Telemetry.Current, "agent.question",
                new() { ["question.id"] = question.QuestionId, ["question.target"] = question.Target.ToString() }, question.Text);
            await _context.SendEventAsync(new AgentQuestionEvent
            {
                StepName = CoordinatorName,
                CorrelationId = FlowId,
                StepPath = ActivationPath(process, question.Activation),
                ProcessId = process.ProcessId,
                AgentName = process.Definition.Name,
                QuestionId = question.QuestionId,
                Question = question.Text,
                Target = question.Target,
                Options = question.Options
            }, CancellationToken.None);
        }
        finally
        {
            question.Announced.TrySetResult();
        }
    }

    private Task SendAnswerEventAsync(AgentProcess process, PendingQuestion question, Activation start)
    {
        int next;
        lock (_gate)
        {
            next = process.Activations + 1;
        }

        if (!start.TimedOut)
        {
            _logger.LogInformation("Coordinator {Step}: question {QuestionId} of agent {Agent} ({ProcessId}) answered by the {AnsweredBy} after {WaitSeconds:0.0} s (flow {FlowId}).",
                CoordinatorName, question.QuestionId, process.Definition.Name, process.ProcessId, start.AnsweredBy ?? question.Target,
                (DateTimeOffset.UtcNow - question.AskedAt).TotalSeconds, FlowId);
            _logger.LogTrace("Answer to question {QuestionId}: {Answer}", question.QuestionId, start.Answer);
            Telemetry.AddEvent(Telemetry.Current, "agent.answered",
                new() { ["question.id"] = question.QuestionId, ["question.answered_by"] = (start.AnsweredBy ?? question.Target).ToString() }, start.Answer);
        }

        return start.TimedOut
            ? _context.SendEventAsync(new AgentQuestionTimedOutEvent
            {
                StepName = CoordinatorName,
                CorrelationId = FlowId,
                StepPath = ActivationPath(process, next),
                ProcessId = process.ProcessId,
                AgentName = process.Definition.Name,
                QuestionId = question.QuestionId,
                Timeout = _coordinator.Options.UserQuestionTimeout ?? TimeSpan.Zero
            }, CancellationToken.None)
            : _context.SendEventAsync(new AgentAnsweredEvent
            {
                StepName = CoordinatorName,
                CorrelationId = FlowId,
                StepPath = ActivationPath(process, next),
                ProcessId = process.ProcessId,
                AgentName = process.Definition.Name,
                QuestionId = question.QuestionId,
                Answer = start.Answer ?? string.Empty,
                Target = start.AnsweredBy ?? question.Target
            }, CancellationToken.None);
    }

    /// <summary>
    /// <see cref="AgentCoordinatorOptions.UserQuestionTimeout"/>: when the user question is still unanswered at the
    /// deadline, it is withdrawn and the process continues with an input saying so.
    /// </summary>
    private async Task TimeOutQuestionAsync(AgentProcess process, PendingQuestion question, TimeSpan timeout, CancellationToken token)
    {
        try
        {
            await Task.Delay(timeout, token);
        }
        catch (OperationCanceledException)
        {
            // Answered, process ended or session closed: the timer is not needed any more.
            return;
        }

        lock (_gate)
        {
            // While draining the question is left open, as the principal's: its timeout goes on when the flow is resumed.
            if (_closed || _principalStopped || _draining || process.State != AgentProcessState.WaitingUser || !ReferenceEquals(process.Question, question))
            {
                return;
            }

            process.Question = null;
            StartOrQueueLocked(process, new Activation(WithInbox(process, NoAnswerInput), question, null, true));
        }

        _logger.LogInformation("Coordinator {Step}: question {QuestionId} of process {ProcessId} was not answered within {Timeout}; the process continues without it (flow {FlowId}).",
            CoordinatorName, question.QuestionId, process.ProcessId, timeout, FlowId);
        Signal();
    }

    /// <summary>
    /// One activation of a process: its step on a branch clone of the coordinator's context (shared metadata and
    /// events, its own step path) carrying the process's own conversation, through the pipeline runtime so the
    /// middlewares apply.
    /// </summary>
    private async Task<IStepResult> RunAgentTurnAsync(AgentProcess process, string message, int activation)
    {
        LlmPipelineContext workerContext = _workerTemplate.CloneForBranch() with { Conversation = process.Conversation };

        // A branch for the framework: a SuspensionRequest made by a sub-agent tool does not suspend it (it would be
        // lost), as in a ParallelStep branch.
        workerContext.BranchName = $"{CoordinatorName}/{process.ProcessId}";
        workerContext.AddPathPart($"{CoordinatorName}/{_runId}/{process.ProcessId}/{activation}");
        AgentContextBinding.BindWorker(workerContext, this, process);
        try
        {
            return await _runtime.ExecuteStepsWithNextStepsAsync(
                [process.Definition.Step],
                new StepResult<string>(_coordinator, message),
                workerContext,
                CoordinatorName,
                process.Cancellation.Token,
                isBranchScope: true);
        }
        finally
        {
            AgentContextBinding.Unbind(workerContext, this);
        }
    }

    private void Signal() => _signal.Release();

    /// <summary>
    /// Under the lock: a task of the session (a worker, a command, a timer, an event), awaited when the session closes.
    /// Those already completed are dropped from time to time, so a long flow does not keep every task it ever ran.
    /// </summary>
    private void TrackLocked(Task task)
    {
        if (++_trackedSincePrune >= 64)
        {
            _trackedSincePrune = 0;
            foreach (Task done in _background.Where(t => t.IsFaulted))
            {
                // The session's tasks turn their own failures into state; one that throws is a bug, logged here.
                _logger.LogWarning(done.Exception, "Coordinator {Step}: a background task ended with an unexpected exception (flow {FlowId}).", CoordinatorName, FlowId);
            }

            _background.RemoveAll(t => t.IsCompleted);

            // A timer that was stopped belongs to a question that no longer waits: nothing cancels it again.
            foreach (CancellationTokenSource stopped in _timers.Where(t => t.IsCancellationRequested))
            {
                stopped.Dispose();
            }

            _timers.RemoveAll(t => t.IsCancellationRequested);
        }

        _background.Add(task);
    }

    /// <summary>Under the lock: the timer of a question, disposed when the session closes (or once stopped).</summary>
    private void AddTimerLocked(CancellationTokenSource timer) => _timers.Add(timer);

    /// <summary>
    /// Under the lock: stops the timeout of a question that no longer waits. Cancelling only completes the timer's delay;
    /// its task then returns without taking the lock, so doing it here cannot re-enter.
    /// </summary>
    private static void StopTimerLocked(PendingQuestion question) => question.Timer?.Cancel();

    /// <summary>The flow is ending: from now on posts and answers are refused.</summary>
    private void MarkClosing()
    {
        lock (_gate)
        {
            _closed = true;
        }
    }

    private async Task SendCompletedEventAsync(AgentProcess process)
    {
        await SendAgentCompletedEventAsync(process);
        if (process.CommandId != null)
        {
            await SendCommandEndedAsync(process);
        }
    }

    private Task SendAgentCompletedEventAsync(AgentProcess process)
    {
        AgentCompletedEvent completed;
        Exception? fault;
        int activations;
        int resultChars;
        lock (_gate)
        {
            fault = process.Fault;
            activations = process.Activations;
            resultChars = process.Result?.Length ?? 0;
            completed = new AgentCompletedEvent
            {
                StepName = CoordinatorName,
                CorrelationId = FlowId,
                StepPath = ActivationPath(process, process.Activations),
                ProcessId = process.ProcessId,
                AgentName = process.Definition.Name,
                Status = process.State,
                Duration = (process.EndedAt ?? DateTimeOffset.UtcNow) - process.StartedAt,
                ErrorMessage = process.Error
            };
        }

        // The one log line of the end of a process, whoever ended it.
        string kind = process.Plan != null ? "plan" : "agent";
        if (completed.Status == AgentProcessState.Failed)
        {
            _logger.LogError(fault, "Coordinator {Step}: {Kind} {Agent} ({ProcessId}) failed after {DurationMs:0} ms: {Error} (flow {FlowId}).",
                CoordinatorName, kind, completed.AgentName, completed.ProcessId, completed.Duration.TotalMilliseconds, completed.ErrorMessage, FlowId);
        }
        else if (completed.Status == AgentProcessState.Cancelled)
        {
            _logger.LogInformation("Coordinator {Step}: {Kind} {Agent} ({ProcessId}) cancelled after {DurationMs:0} ms: {Reason} (flow {FlowId}).",
                CoordinatorName, kind, completed.AgentName, completed.ProcessId, completed.Duration.TotalMilliseconds, completed.ErrorMessage, FlowId);
        }
        else
        {
            _logger.LogInformation("Coordinator {Step}: {Kind} {Agent} ({ProcessId}) ended {State} in {DurationMs:0} ms ({Activations} activations, {ResultChars} chars, flow {FlowId}).",
                CoordinatorName, kind, completed.AgentName, completed.ProcessId, completed.Status, completed.Duration.TotalMilliseconds, activations, resultChars, FlowId);
        }

        return _context.SendEventAsync(completed, CancellationToken.None);
    }

    private string ActivationPath(AgentProcess process, int activation) => $"{CoordinatorPath}/{_runId}/{process.ProcessId}/{activation}";

    private string PrincipalPath(int activation) => $"{CoordinatorPath}/{_sessionId}/principal/{activation}";

    /// <summary>
    /// When the run resumes a native suspension of this coordinator's principal, the execution id and activation of
    /// the suspended path (<c>{coordinator}/{id}/principal/{n}/{principal}</c>).
    /// </summary>
    private bool TryParseSuspendedPrincipal(PipelineContext context, [NotNullWhen(true)] out string? sessionId, out int activation)
    {
        sessionId = null;
        activation = 0;
        if (!PipelineResume.IsSuspended(context) || PipelineResume.GetSuspendedStepPath(context) is not { } path
            || !path.StartsWith(CoordinatorPath + "/", StringComparison.Ordinal))
        {
            return false;
        }

        Match match = SuspendedPrincipalPath().Match(path[(CoordinatorPath.Length + 1)..]);
        if (!match.Success || match.Groups[3].Value != _coordinator.Principal.Name)
        {
            return false;
        }

        sessionId = match.Groups[1].Value;
        activation = int.Parse(match.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
        return true;
    }

    [GeneratedRegex(@"^([0-9a-f]{8})/principal/(\d+)/(.+)$")]
    private static partial Regex SuspendedPrincipalPath();

    private static string NewId() => Guid.NewGuid().ToString("N")[..8];

    /// <summary>A conversation for a process, sized and configured like the run's.</summary>
    private ConversationContext NewConversation()
    {
        ConversationContext principal = _context.Conversation;
        return new ConversationContext(
            principal.History.MaxTokens,
            principal.History.TokenCounter,
            _context.ServiceProvider.GetService<ILogger<ConversationContext>>(),
            _context.ServiceProvider.GetService<IOptions<AITaskAgentOptions>>()?.Value.Conversation);
    }

    private static string ResultText(IStepResult? result) => result switch
    {
        null => string.Empty,
        { Value: string text } => text,
        ILlmStepResult llm => llm.AssistantMessage,
        _ => result.Value == null ? string.Empty : JsonConvert.SerializeObject(result.Value)
    };

    private static string StatusText(AgentProcessState state) => state switch
    {
        AgentProcessState.Running => "running",
        AgentProcessState.Queued => "queued",
        AgentProcessState.WaitingUser => "waiting_user",
        AgentProcessState.WaitingCoordinator => "waiting_coordinator",
        AgentProcessState.Completed => "completed",
        AgentProcessState.Failed => "failed",
        _ => "cancelled"
    };

    private static string Preview(string text) =>
        text.Length <= TaskPreviewLength ? text : text[..TaskPreviewLength] + "…";
}
