using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Nodes;
using AITaskAgent.Agents;
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Commands;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Core.Steps;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.Observability;

namespace KitsDemo.Agents;

/// <summary>What <c>POST /messages</c> did with a message.</summary>
/// <param name="Status">HTTP status.</param>
/// <param name="FlowId">The flow the message went to (200 only).</param>
/// <param name="Delivery"><c>started</c>, <c>posted</c> or <c>resumed</c> (200 only).</param>
/// <param name="Error">The error body (4xx only).</param>
public sealed record AgentFlowPostResult(int Status, string? FlowId = null, string? Delivery = null, AgentFlowError? Error = null);

/// <summary>What <c>POST /processes/{processId}/cancel</c> did.</summary>
public enum AgentFlowProcessCancel
{
    /// <summary>The flow in flight has no such process, or it had already ended.</summary>
    NotFound,

    /// <summary>The coordinator of the flow in flight cancelled it (its <c>agent.completed</c> follows).</summary>
    Cancelled,

    /// <summary>The flow was at rest: it was resumed with <c>/cancel</c> for that process, as if the user had typed it.</summary>
    Resumed,

    /// <summary>The session has no flow in flight or at rest.</summary>
    NoFlow,

    /// <summary>The flow in flight is being closed and takes nothing now.</summary>
    Closing,
}

/// <summary>What <c>POST /answers</c> did with an answer.</summary>
public enum AgentFlowAnswer
{
    /// <summary>Nobody waits for that answer.</summary>
    NotPending,

    /// <summary>The flow in flight took it.</summary>
    Accepted,

    /// <summary>The flow was at rest and the answer woke it.</summary>
    Resumed,

    /// <summary>The question still waits, but its flow is being closed and takes no answer now: the answer is to be sent again.</summary>
    Closing,
}

/// <summary>What <c>GET /state</c> answers.</summary>
/// <param name="SessionId">The session.</param>
/// <param name="Running">Whether a flow is in flight.</param>
/// <param name="FlowId">The flow in flight or, with none, the flow at rest; null when the session has neither.</param>
/// <param name="LastSeq">The newest <c>seq</c> of the session log.</param>
/// <param name="Snapshot">The coordinator's snapshot of the flow in flight, or of the flow at rest as it was put to rest; null otherwise.</param>
/// <param name="PrincipalQuestion">The question of the principal that no user message has followed yet, or null.</param>
/// <param name="Hibernated">Whether the session has a flow at rest: not running, saved, and woken by the next message or answer.</param>
/// <param name="CreatedAgents">
/// The agents created beyond the catalog that this session can launch: those of its conversation and those of the library,
/// read now from where they live (they outlive the flows).
/// </param>
public sealed record AgentFlowState(
    string SessionId, bool Running, string? FlowId, long LastSeq, AgentFlowSnapshot? Snapshot, AgentPrincipalQuestion? PrincipalQuestion, bool Hibernated,
    IReadOnlyList<AgentFlowCreatedAgent> CreatedAgents);

/// <summary>An agent of the conversation or of the library, as <c>GET /state</c> lists it.</summary>
/// <param name="Name">Its name (<c>launch_agent</c>, <c>/save-agent</c>, <c>/delete-agent</c>).</param>
/// <param name="Description">What it does.</param>
/// <param name="Origin">Conversation (this session only) or library (every session).</param>
/// <param name="Provider">The provider of its model.</param>
/// <param name="Model">Its model.</param>
/// <param name="Tools">Its tools.</param>
/// <param name="Skills">Its skills.</param>
/// <param name="CreatedAt">When it was created.</param>
/// <param name="Profile">The profile it names, or null when it names a provider and a model (then <paramref name="Provider"/> and <paramref name="Model"/>; empty when it names a profile).</param>
/// <param name="UserInvocable">Whether the user can launch it with <c>/name task</c> (its file's <c>user-invocable</c>).</param>
/// <param name="DisableModelInvocation">Whether the principal is kept from launching it (its file's <c>disable-model-invocation</c>).</param>
/// <param name="Unavailable">
/// Why the flow in flight (or at rest) cannot launch it; null when it can, or when no flow has checked it: availability
/// depends on the options of a flow (a model of the simulated mode is not one of the real mode).
/// </param>
public sealed record AgentFlowCreatedAgent(
    string Name, string Description, AgentOrigin Origin, string Provider, string Model, IReadOnlyList<string> Tools, IReadOnlyList<string> Skills,
    DateTimeOffset CreatedAt, string? Unavailable, string? Profile = null, bool UserInvocable = true, bool DisableModelInvocation = false);

/// <summary>A question the principal asked the user with the coordinator's <c>ask_user</c> (<c>CoordinatorQuestionEvent</c>).</summary>
/// <param name="FlowId">The flow in which it was asked (it may be over: the question outlives it).</param>
/// <param name="QuestionId"><c>q-</c> and 8 hex digits.</param>
/// <param name="Question">The question.</param>
/// <param name="Options">The alternatives offered (2 to 4), or none: the user may always answer in free text.</param>
/// <param name="AskedAt">When the principal asked it.</param>
public sealed record AgentPrincipalQuestion(string FlowId, string QuestionId, string Question, IReadOnlyList<string> Options, DateTimeOffset AskedAt)
{
    /// <summary>
    /// The plan the question proposes (<c>run_plan</c> waiting for the user's confirmation), as <c>plan.started</c> carries
    /// it; null for any other question.
    /// </summary>
    public JsonNode? Plan { get; init; }
}

/// <summary>
/// The agent-flow sessions of the host, in memory. A session is a conversation: the principal's conversation, kept
/// between flows, the flow in flight (if any) and the log of events its SSE subscribers read. A flow runs in the
/// background, on a task of its own: it is never tied to the HTTP request that started it, only to the host's lifetime
/// and to its own cancellation.
/// </summary>
/// <remarks>
/// A session has at most one open question of its principal (the coordinator's <c>ask_user</c> ends the principal's
/// turn with it; a new one replaces it). The coordinator keeps the flow alive while it is open, and the next user
/// message accepted in the session closes it: posted to that flow, it is the answer the principal is woken with, and
/// its <c>user.message</c> carries the <c>questionId</c>. The coordinator's timeout closes it too
/// (<c>principal.question_timed_out</c>). A flow that dies with the question open (a cancellation, its time limit, an
/// error) answers nothing: the question stays open here after the flow is over, and the next message, which starts a
/// new flow, closes it.
/// <para>
/// A message is the answer to that question unless it is a command or an unknown <c>/name</c> (the coordinator runs
/// those aside and leaves the question open); a skill called with its text is an answer.
/// </para>
/// <para>
/// <b>Lifetime.</b> A session exists from the first request that names it (a message, or the event stream a page opens
/// before writing; <c>GET /state</c> of an unknown session answers an empty state and creates nothing). A session with no
/// flow in flight and no stream connected that has not been used for <c>KitsDemo:Agents:SessionIdleMinutes</c> (1440 by
/// default) is released with what it holds: its log, the principal's conversation and its flow at rest (whose saved
/// state is deleted). The sessions are checked at most once a minute, when one is used.
/// </para>
/// <para>
/// <b>Rest.</b> A flow that only waits for the user for its rest limit is closed by its coordinator: the run ends
/// suspended and the pipeline saves its context in the registered <c>IPipelineContextStorage</c>. The session then
/// remembers it as its flow at rest (<c>flow.hibernated</c>) and is free of a flow in flight. The next message, or the
/// answer to a question of one of its sub-agents, loads that context and resumes the run with it, in the same flow
/// (<c>flow.resumed</c>). What a flow at rest needs besides its saved context (its coordinator, with the steps and the
/// model of the flow) lives in this memory: it does not outlive the host, whatever the storage.
/// The coordinator closes a flow the same way when the time limit of its step expires, once what was running has
/// finished (<c>flow.hibernated</c> says which of the two it was, in <c>reason</c>); such a flow may have no question
/// open, and the next message resumes it all the same.
/// </para>
/// </remarks>
public sealed class AgentFlowSessions : IAsyncDisposable, IDisposable
{
    private const int SubscriptionCapacity = 16384;
    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan DeliveryWait = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan DeliveryPoll = TimeSpan.FromMilliseconds(20);

    /// <summary>The message of the <c>flow.closing</c> error, in <paramref name="language"/>.</summary>
    internal static string ClosingMessage(UiLanguage language) => language.Pick(
        "The running flow is closing and takes no messages or answers now. Wait until it ends (flow.completed) or goes to rest (flow.hibernated) and send it again.",
        "El flujo en marcha se está cerrando y ahora no admite mensajes ni respuestas. Espera a que termine (flow.completed) o quede en reposo (flow.hibernated) y vuelve a enviarlo.");

    private readonly ConcurrentDictionary<string, Session> _sessions = new(StringComparer.Ordinal);
    private readonly IServiceProvider _services;
    private readonly AgentFlowRegistry _registry;
    private readonly IEventChannel _events;
    private readonly IAgentFlowFactory _factory;
    private readonly CancellationToken _stopping;
    private readonly ILogger<AgentFlowSessions> _logger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly int _logCapacity;
    private readonly TimeSpan _sessionIdle;
    private readonly TimeProvider _time;
    private long _nextSweep;

    /// <param name="services">The root provider: a flow outlives the request that starts it, so its context cannot hold the request's scope.</param>
    /// <param name="registry">Where the running coordinators are found by flow id.</param>
    /// <param name="events">The event channel of the framework.</param>
    /// <param name="factory">Builds the coordinator of each flow.</param>
    /// <param name="lifetime">The host's lifetime: stopping the host cancels every flow.</param>
    /// <param name="configuration">
    /// <c>KitsDemo:Agents:EventLogCapacity</c>: events kept per session (default 5000); <c>KitsDemo:Agents:SessionIdleMinutes</c>:
    /// how long an unused session is kept (default 1440).
    /// </param>
    /// <param name="loggerFactory">Logger factory.</param>
    /// <param name="time">The clock of the expiry of sessions (the system's by default).</param>
    public AgentFlowSessions(
        IServiceProvider services,
        AgentFlowRegistry registry,
        IEventChannel events,
        IAgentFlowFactory factory,
        IHostApplicationLifetime lifetime,
        IConfiguration configuration,
        ILoggerFactory loggerFactory,
        TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(lifetime);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(loggerFactory);
        _services = services;
        _registry = registry;
        _events = events;
        _factory = factory;
        _stopping = lifetime.ApplicationStopping;
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<AgentFlowSessions>();
        _logCapacity = configuration.GetValue<int?>("KitsDemo:Agents:EventLogCapacity") is { } capacity and > 0 ? capacity : AgentFlowEventLog.DefaultCapacity;
        _sessionIdle = TimeSpan.FromMinutes(configuration.GetValue<int?>("KitsDemo:Agents:SessionIdleMinutes") is { } idle and > 0 ? idle : 1440);
        _time = time ?? TimeProvider.System;
    }

    /// <summary>The factory of the host (its catalog).</summary>
    public IAgentFlowFactory Factory => _factory;

    /// <summary>The event log of a session (created on first use).</summary>
    public AgentFlowEventLog GetLog(string sessionId) => Get(sessionId).Log;

    /// <summary>The sessions held now.</summary>
    public int Count => _sessions.Count;

    /// <summary>
    /// What keeps the secrets out of what a session sends: those of every flow it has run (a flow at rest, or the text of
    /// an error, outlives the flow that wrote it).
    /// </summary>
    public AgentFlowRedactor RedactorOf(string sessionId) => _sessions.TryGetValue(sessionId, out Session? session) ? session.Redactor : AgentFlowRedactor.None;
    /// <summary>
    /// Takes a user message: with a flow in flight, it posts the message to its principal; with a flow at rest, it
    /// resumes that flow with the message; with neither, it starts a flow.
    /// It returns as soon as the message is accepted, never when the model answers.
    /// </summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="text">The user's text.</param>
    /// <param name="options">The options, used only when a flow starts (their language also for the errors of this call).</param>
    /// <param name="requestServices">The services of the HTTP request, for the factory.</param>
    /// <param name="cancellationToken">Aborts the wait of this call, never a flow.</param>
    public async Task<AgentFlowPostResult> PostMessageAsync(string sessionId, string text, AgentFlowOptions options, IServiceProvider requestServices, CancellationToken cancellationToken)
    {
        // Twice at most: a flow that ends while the message is on its way is followed by a new one (or, if it went to
        // rest, resumed), and a start or a resume that loses the race against another POST delivers to the flow that
        // one put in flight.
        for (int round = 0; round < 2; round++)
        {
            Session session = Get(sessionId);
            if (session.Current is { } running)
            {
                switch (await DeliverAsync(session, running, text, cancellationToken))
                {
                    case Delivery.Posted:
                        return new AgentFlowPostResult(StatusCodes.Status200OK, running.FlowId, "posted");
                    case Delivery.Closing:
                        return Closing();
                    default:
                        break;
                }
            }

            if (session.Dormant is { } dormant)
            {
                Resume resume = await TryResumeAsync(
                    session, dormant, new StepResult<string>(new EmptyStep(), text),
                    () => AcceptMessage(session, dormant.FlowId, dormant.Plan, text, "resumed"),
                    cancellationToken);
                if (resume == Resume.Resumed)
                {
                    return new AgentFlowPostResult(StatusCodes.Status200OK, dormant.FlowId, "resumed");
                }

                if (resume == Resume.Lost)
                {
                    // Another request put a flow in flight first: this message goes to it.
                    continue;
                }

                // Its saved context is gone: the flow is over, and this message starts a new one.
            }

            AgentFlowBuild build = _factory.Build(new AgentFlowRequest(text, options), requestServices);
            if (build.Error is { } error)
            {
                return new AgentFlowPostResult(error.Status, Error: error);
            }

            if (TryStart(sessionId, session, build.Plan!, text) is { } flowId)
            {
                return new AgentFlowPostResult(StatusCodes.Status200OK, flowId, "started");
            }
        }

        return Closing();

        AgentFlowPostResult Closing() => new(StatusCodes.Status409Conflict, Error: new AgentFlowError(
            StatusCodes.Status409Conflict, "flow.closing", ClosingMessage(options.Language)));
    }

    /// <summary>
    /// Answers a question a sub-agent addressed to the user. An accepted answer is logged (<c>user.answer</c>) in the same
    /// step, so it precedes the <c>agent.answered</c> it causes and a client that replays the log shows what was answered.
    /// With the flow at rest, the answer resumes it; whether that question waits is known from the snapshot the flow
    /// was put to rest with, so an answer nobody waits for does not wake it.
    /// A coordinator whose time is up takes no answer while it waits for what is running, although the question still
    /// waits: when that run ends at rest in a short while the answer resumes the flow, and otherwise it is
    /// <see cref="AgentFlowAnswer.Closing"/>, to be sent again.
    /// </summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="processId">The process that asked.</param>
    /// <param name="questionId">Its question.</param>
    /// <param name="text">The answer.</param>
    /// <param name="cancellationToken">Aborts the wait of this call, never a flow.</param>
    public async Task<AgentFlowAnswer> AnswerAsync(string sessionId, string processId, string questionId, string text, CancellationToken cancellationToken)
    {
        if (Find(sessionId) is not { } session)
        {
            return AgentFlowAnswer.NotPending;
        }

        (string, JsonNode?)[] fields = [("processId", processId), ("questionId", questionId), ("text", session.Redactor.Redact(text))];

        // Twice at most: a resume that loses the race against another request answers the flow that one put in flight.
        for (int round = 0; round < 2; round++)
        {
            if (session.Current is { } run)
            {
                // A flow that has just been resumed registers its coordinator an instant later.
                await RegisteredAsync(run, cancellationToken);
                if (session.Log.AppendIf(() => _registry.AnswerQuestion(run.FlowId, processId, questionId, text), "user.answer", run.FlowId, fields))
                {
                    return AgentFlowAnswer.Accepted;
                }

                // Refused with the question still waiting: the coordinator is closing the flow (its time is up and it
                // waits for what runs, or it has just put it to rest). Nobody else can have taken the question.
                if (_registry.GetSnapshot(run.FlowId)?.PendingQuestions.Any(q => q.ProcessId == processId && q.QuestionId == questionId && q.Target == AgentQuestionTarget.User) != true)
                {
                    return AgentFlowAnswer.NotPending;
                }

                await Task.WhenAny(run.Ended, Task.Delay(DeliveryWait, cancellationToken));
                cancellationToken.ThrowIfCancellationRequested();
                if (!run.Ended.IsCompleted)
                {
                    return AgentFlowAnswer.Closing;
                }

                // The run is over: at rest, the answer resumes the flow below.
                continue;
            }

            if (session.Dormant is not { } dormant
                || !dormant.Snapshot.PendingQuestions.Any(q => q.ProcessId == processId && q.QuestionId == questionId && q.Target == AgentQuestionTarget.User))
            {
                return AgentFlowAnswer.NotPending;
            }

            Resume resume = await TryResumeAsync(
                session, dormant, new StepResult<AgentQuestionAnswer>(new EmptyStep(), new AgentQuestionAnswer(processId, questionId, text)),
                () => session.Log.Append("user.answer", dormant.FlowId, fields), cancellationToken);
            if (resume != Resume.Lost)
            {
                return resume == Resume.Resumed ? AgentFlowAnswer.Resumed : AgentFlowAnswer.NotPending;
            }
        }

        return AgentFlowAnswer.NotPending;
    }

    /// <summary>
    /// Cancels the flow in flight (the coordinator cancels its running processes and ends those that wait or are
    /// queued, each with its <c>agent.completed</c> cancelled), or discards the flow at rest (its saved context is
    /// deleted, each of its live processes gets its <c>agent.completed</c> cancelled and it ends with
    /// <c>flow.completed</c>, reason <c>cancelled</c>); false when the session has neither.
    /// </summary>
    public async Task<bool> CancelAsync(string sessionId)
    {
        if (Find(sessionId) is not { } session)
        {
            return false;
        }

        FlowRun? run;
        DormantFlow? dormant = null;
        lock (session.Gate)
        {
            run = session.Current;
            if (run is null && session.Dormant is { } resting)
            {
                dormant = resting;
                session.Dormant = null;

                // Its live processes end with it, as those of a flow in flight do: a client that follows the log sees
                // each one cancelled instead of waiting forever for an answer nobody will take.
                foreach (AgentProcessInfo p in resting.Snapshot.Processes.Where(p => p.State is not (AgentProcessState.Completed or AgentProcessState.Failed or AgentProcessState.Cancelled)))
                {
                    session.Log.Append("agent.completed", resting.FlowId, ("processId", p.ProcessId), ("agent", p.AgentName), ("status", "cancelled"),
                        ("durationMs", (long)Math.Max(0, (_time.GetUtcNow() - p.StartedAt).TotalMilliseconds)), ("error", "cancelled: the flow at rest was discarded"));
                }

                session.Log.Append("flow.completed", resting.FlowId, ("reason", "cancelled"));
            }
        }

        if (run is not null)
        {
            return run.Cancel();
        }

        if (dormant is null)
        {
            return false;
        }

        await DeleteSavedAsync(dormant.FlowId);
        return true;
    }

    /// <summary>
    /// Stops a process of the session's flow for the user (the stop button of its card), whoever launched it. In flight,
    /// the coordinator cancels it (<see cref="AgentFlowRegistry.CancelProcess"/>): its <c>agent.completed</c> comes as
    /// <c>cancelled</c>, and the principal is told as of any process that ends. At rest, the flow is resumed with
    /// <c>/cancel processId</c>, exactly as if the user had typed it (the command, its <c>user.message</c> and its answer
    /// are in the log).
    /// </summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="processId">The process (<c>p-N</c>).</param>
    /// <param name="requestServices">The services of the HTTP request (a resume may need to start a flow).</param>
    /// <param name="language">The language of the client, for a flow the resume may have to start.</param>
    /// <param name="cancellationToken">Aborts the wait of this call, never a flow.</param>
    public async Task<AgentFlowProcessCancel> CancelProcessAsync(string sessionId, string processId, IServiceProvider requestServices, UiLanguage language, CancellationToken cancellationToken)
    {
        if (Find(sessionId) is not { } session)
        {
            return AgentFlowProcessCancel.NoFlow;
        }

        if (session.Current is { } run)
        {
            await RegisteredAsync(run, cancellationToken);
            if (_registry.CancelProcess(run.FlowId, processId))
            {
                return AgentFlowProcessCancel.Cancelled;
            }

            // Refused: no such process, it had ended, or the coordinator is closing (then it still runs, and so does the flow).
            AgentProcessInfo? process = _registry.GetSnapshot(run.FlowId)?.Processes.FirstOrDefault(p => p.ProcessId == processId);
            return process is { State: not (AgentProcessState.Completed or AgentProcessState.Failed or AgentProcessState.Cancelled) } && !run.Ended.IsCompleted
                ? AgentFlowProcessCancel.Closing
                : AgentFlowProcessCancel.NotFound;
        }

        if (session.Dormant is { } dormant)
        {
            if (dormant.Snapshot.Processes.FirstOrDefault(p => p.ProcessId == processId) is not { State: not (AgentProcessState.Completed or AgentProcessState.Failed or AgentProcessState.Cancelled) })
            {
                return AgentFlowProcessCancel.NotFound;
            }

            AgentFlowPostResult posted = await PostMessageAsync(sessionId, $"/{AgentCommandNames.Cancel} {processId}", new AgentFlowOptions { Language = language }, requestServices, cancellationToken);
            return posted.Status == StatusCodes.Status200OK ? AgentFlowProcessCancel.Resumed : AgentFlowProcessCancel.Closing;
        }

        return AgentFlowProcessCancel.NoFlow;
    }

    /// <summary>
    /// The session as it is now. The snapshot is null with no flow in flight or at rest, and also for the instants in
    /// which a flow is starting or closing and its coordinator is not registered; for a flow at rest it is the one it
    /// was put to rest with. The open question of the principal is here for a client that connects when its
    /// <c>principal.question</c> is no longer in the log.
    /// </summary>
    public async Task<AgentFlowState> GetStateAsync(string sessionId, CancellationToken cancellationToken)
    {
        if (Find(sessionId) is not { } session)
        {
            // Nothing to report, and nothing is created for it: the agents of the library are still listed.
            return new AgentFlowState(sessionId, false, null, 0, null, null, false, await CreatedAgentsAsync(sessionId, null, cancellationToken));
        }

        FlowRun? run;
        DormantFlow? dormant;
        lock (session.Gate)
        {
            run = session.Current;
            dormant = run is null ? session.Dormant : null;
        }

        AgentFlowSnapshot? snapshot = run is null ? dormant?.Snapshot : _registry.GetSnapshot(run.FlowId);
        return new AgentFlowState(
            sessionId, run is not null, run?.FlowId ?? dormant?.FlowId, session.Log.LastSeq,
            snapshot, session.Question, dormant is not null, await CreatedAgentsAsync(sessionId, snapshot, cancellationToken));
    }

    /// <summary>
    /// The <c>/</c> space for the menu of the client: that of a flow started now (<see cref="IAgentFlowFactory.GetSlashEntries"/>:
    /// commands, skills, the agents of the catalog) and, with creation on, the agents of the library and of the
    /// conversation of <paramref name="sessionId"/>, each one only when no entry has its name (a command or a skill hides
    /// an agent, as in the flow) and the user may launch it, with its origin as <see cref="SlashEntry.Group"/>, described by
    /// the factory in <paramref name="language"/> and sorted by name.
    /// </summary>
    public async Task<IReadOnlyList<SlashEntry>> GetSlashEntriesAsync(bool creation, string? sessionId, UiLanguage language, IServiceProvider requestServices, CancellationToken cancellationToken)
    {
        List<SlashEntry> entries = [.. _factory.GetSlashEntries(creation, language, requestServices)];
        if (creation && _factory.CreationAvailable)
        {
            HashSet<string> taken = new(entries.Select(e => e.Name), StringComparer.Ordinal);
            foreach (AgentFlowCreatedAgent agent in await CreatedAgentsAsync(sessionId ?? string.Empty, null, cancellationToken))
            {
                // One the user may not launch (user-invocable: false) still takes its name, as in the flow, but is not listed.
                if (SlashInput.IsValidName(agent.Name) && taken.Add(agent.Name) && agent.UserInvocable)
                {
                    entries.Add(_factory.Describe(new SlashEntry(SlashEntryKind.Agent, agent.Name, agent.Description, $"/{agent.Name} <task>")
                    {
                        Group = AgentCoordinatorStep.OriginGroup(agent.Origin)
                    }, language));
                }
            }
        }

        return [.. entries.OrderBy(e => e.Name, StringComparer.Ordinal)];
    }

    /// <summary>
    /// The agents of the session's conversation (its key is the session id) and of the library, with what the snapshot of
    /// the flow says about each one, if it lists it. A library that cannot be read is left out with a warning.
    /// </summary>
    private async Task<IReadOnlyList<AgentFlowCreatedAgent>> CreatedAgentsAsync(string sessionId, AgentFlowSnapshot? snapshot, CancellationToken cancellationToken)
    {
        List<AgentSpecification> specs = [.. _services.GetService<IConversationAgentRegistry>()?.GetAgents(sessionId) ?? []];
        if (_services.GetService<IAgentLibrary>() is { } library)
        {
            try
            {
                specs.AddRange((await library.ListAsync(cancellationToken)).Select(a => a.WithOrigin(AgentOrigin.Library)));
            }
            catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException)
            {
                _logger.LogWarning(e, "Agent library could not be read for the state of session {SessionId}.", sessionId);
            }
        }

        return [.. specs.Select(a => new AgentFlowCreatedAgent(
            a.Name, a.Description, a.Origin, a.Provider ?? string.Empty, a.Model ?? string.Empty, a.Tools, a.Skills, a.CreatedAt,
            snapshot?.CreatedAgents.FirstOrDefault(c => c.Name == a.Name && c.Origin == a.Origin)?.Unavailable, a.Profile, a.UserInvocable, a.DisableModelInvocation))];
    }

    /// <summary>Cancels the flows in flight and waits (briefly) for them: no flow outlives the host.</summary>
    public async ValueTask DisposeAsync()
    {
        List<Task> ending = CancelAll();
        if (ending.Count > 0)
        {
            await Task.WhenAny(Task.WhenAll(ending), Task.Delay(TimeSpan.FromSeconds(5)));
        }
    }

    /// <summary>Cancels the flows in flight (a container disposed synchronously does not wait for them).</summary>
    public void Dispose() => CancelAll();

    private List<Task> CancelAll()
    {
        List<Task> ending = [];
        foreach (Session session in _sessions.Values)
        {
            if (session.Current is { } run)
            {
                run.Cancel();
                ending.Add(run.Ended);
            }
        }

        return ending;
    }

    /// <summary>The session, created when it does not exist (a message, the event stream).</summary>
    private Session Get(string sessionId)
    {
        Sweep();
        while (true)
        {
            Session session = _sessions.GetOrAdd(sessionId, _ => new Session(new AgentFlowEventLog(_logCapacity)));
            if (!session.Released)
            {
                session.Touch(_time.GetTimestamp());
                return session;
            }

            // Released an instant ago: it is out of the dictionary, or about to be.
            _sessions.TryRemove(new KeyValuePair<string, Session>(sessionId, session));
        }
    }

    /// <summary>The session if it exists: what only reads or acts on one never creates it.</summary>
    private Session? Find(string sessionId)
    {
        Sweep();
        if (!_sessions.TryGetValue(sessionId, out Session? session) || session.Released)
        {
            return null;
        }

        session.Touch(_time.GetTimestamp());
        return session;
    }

    /// <summary>
    /// Releases the sessions unused for longer than the limit with no flow in flight and no stream connected (see the
    /// remarks of the class). At most once a minute.
    /// </summary>
    private void Sweep()
    {
        long now = _time.GetTimestamp();
        long next = Interlocked.Read(ref _nextSweep);
        if (now < next || Interlocked.CompareExchange(ref _nextSweep, now + (long)(SweepInterval.TotalSeconds * _time.TimestampFrequency), next) != next)
        {
            return;
        }

        foreach ((string id, Session session) in _sessions)
        {
            DormantFlow? discarded;
            lock (session.Gate)
            {
                if (session.Current is not null || session.Log.Readers > 0 || _time.GetElapsedTime(session.LastUsed, now) < _sessionIdle)
                {
                    continue;
                }

                session.Released = true;
                discarded = session.Dormant;
                session.Dormant = null;
            }

            _sessions.TryRemove(new KeyValuePair<string, Session>(id, session));
            if (discarded is not null)
            {
                _ = DeleteSavedAsync(discarded.FlowId);
            }

            // The conversation is gone, and with it the processes of its earlier flows (the purge would drop them later anyway).
            _ = DeleteResultsAsync(id);

            _logger.LogInformation("Agent session released after {Minutes} min without use{Rest}.", (int)_sessionIdle.TotalMinutes, discarded is null ? "" : ", with its flow at rest");
        }
    }

    /// <summary>
    /// Whether a message is an answer to the open question of the principal: plain text or a skill called with its text
    /// is; a command or an unknown <c>/name</c> is not (the coordinator runs it aside and the question stays open).
    /// </summary>
    private bool Answers(AgentFlowPlan plan, string text)
    {
        if (!SlashInput.TryParse(text, out SlashInput? input))
        {
            return true;
        }

        return plan.Coordinator.GetSlashEntries(_services).FirstOrDefault(e => e.Name == input.Name)?.Kind == SlashEntryKind.Skill;
    }

    /// <summary>
    /// Under the session's gate: logs the <c>user.message</c> of a message that is being accepted and, when it answers the
    /// open question of the principal, closes it (in the same step).
    /// </summary>
    private void AcceptMessage(Session session, string flowId, AgentFlowPlan plan, string text, string delivery)
    {
        bool answers = Answers(plan, text);
        session.Log.Append("user.message", flowId, UserMessage(session, text, delivery, answers));
        if (answers)
        {
            session.Question = null;
        }
    }

    private enum Delivery
    {
        Posted,
        Ended,
        Closing,
    }

    /// <summary>What became of an attempt to resume the flow at rest.</summary>
    private enum Resume
    {
        /// <summary>This request resumed it: the flow is in flight again.</summary>
        Resumed,

        /// <summary>Another request got there first (it resumed it, or discarded it); nothing was done.</summary>
        Lost,

        /// <summary>Its saved context is not in the storage any more: the flow ended with an error.</summary>
        Gone,
    }

    /// <summary>
    /// Resumes the flow at rest with <paramref name="response"/>: its context is loaded from the storage and, if the
    /// flow is still the session's flow at rest and nothing is in flight, the run starts again in the background. That
    /// check, the session taking the flow as its flow in flight, <c>flow.resumed</c> and what
    /// <paramref name="announce"/> logs (the message or the answer that woke it) happen in one step under the session's
    /// gate, the one <see cref="TryStart"/> uses: of two requests that arrive together, one resumes and the other finds
    /// a flow in flight.
    /// </summary>
    private async Task<Resume> TryResumeAsync(Session session, DormantFlow dormant, IStepResult response, Action announce, CancellationToken cancellationToken)
    {
        LlmPipelineContext? context = null;
        try
        {
            if (_services.GetService<IPipelineContextStorage>() is { } storage)
            {
                context = await storage.LoadAsync(dormant.FlowId, cancellationToken) as LlmPipelineContext;
            }
        }
        catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException)
        {
            _logger.LogWarning(e, "Agent flow {FlowId}: its saved context could not be loaded.", dormant.FlowId);
        }

        lock (session.Gate)
        {
            if (session.Current is not null || !ReferenceEquals(session.Dormant, dormant) || session.Released)
            {
                return Resume.Lost;
            }

            session.Dormant = null;
            if (context is null)
            {
                session.Log.Append("flow.completed", dormant.FlowId, ("reason", "error"),
                    ("error", dormant.Plan.Language.Pick(
                        "The flow was at rest and its saved state is no longer available: it cannot be resumed.",
                        "El flujo estaba en reposo y su estado guardado ya no está disponible: no se puede reanudar.")));
                return Resume.Gone;
            }

            // The principal's conversation is the one the context was saved with (the same object with a storage in
            // memory, a restored one with any other): it is the session's from here on.
            session.Conversation = context.Conversation;

            // Subscribed before the run exists, so its first event is not missed.
            IEventSubscription subscription = _events.CreateSubscription(SubscriptionCapacity, dormant.FlowId);
            FlowRun run = new(dormant.FlowId, dormant.Plan, CancellationTokenSource.CreateLinkedTokenSource(_stopping));
            session.Current = run;
            session.Log.Append("flow.resumed", dormant.FlowId);
            announce();

            _ = Task.Run(() => RunAsync(session, run, dormant.Plan, context, subscription, response, dormant.Translator), CancellationToken.None);
            return Resume.Resumed;
        }
    }

    /// <summary>Waits, briefly, until the coordinator of a flow in flight is registered (or the flow is over).</summary>
    private async Task RegisteredAsync(FlowRun run, CancellationToken cancellationToken)
    {
        long deadline = Environment.TickCount64 + (long)DeliveryWait.TotalMilliseconds;
        while (!run.Ended.IsCompleted && !_registry.TryGetSession(run.FlowId, out _) && Environment.TickCount64 < deadline)
        {
            await Task.WhenAny(run.Ended, Task.Delay(DeliveryPoll, cancellationToken));
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    /// <summary>Deletes what the storage holds of a flow that will not be resumed; a failure is only logged.</summary>
    /// <summary>Removes what the result store keeps of a released session (its id is the conversation key).</summary>
    private async Task DeleteResultsAsync(string sessionId)
    {
        try
        {
            if (_services.GetService<IAgentResultStore>() is { } store)
            {
                await store.RemoveConversationAsync(sessionId, CancellationToken.None);
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            _logger.LogWarning(e, "Agent session: the results of its agent processes could not be deleted.");
        }
    }

    private async Task DeleteSavedAsync(string flowId)
    {
        try
        {
            if (_services.GetService<IPipelineContextStorage>() is { } storage)
            {
                await storage.DeleteAsync(flowId, CancellationToken.None);
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            _logger.LogWarning(e, "Agent flow {FlowId}: its saved context could not be deleted.", flowId);
        }
    }

    /// <summary>
    /// Posts the message to the flow in flight. The coordinator is not registered for an instant after the start, and
    /// refuses messages once it has decided the end or while it closes the flow because its time is up: in the first case
    /// the post is tried again, in the second the run is about to end, and the caller starts a new flow with this message
    /// or, when the flow went to rest, resumes it. <see cref="Delivery.Closing"/> when neither happens in a short while
    /// (a flow that no longer activates its principal, or is being closed, but still has sub-agents working).
    /// </summary>
    private async Task<Delivery> DeliverAsync(Session session, FlowRun run, string text, CancellationToken cancellationToken)
    {
        long deadline = Environment.TickCount64 + (long)DeliveryWait.TotalMilliseconds;
        while (true)
        {
            if (run.Ended.IsCompleted)
            {
                return Delivery.Ended;
            }

            if (_registry.TryGetSession(run.FlowId, out AgentSession? coordinator))
            {
                // Under the session's gate, so the message that is accepted is the one that closes the open question.
                // The event is appended in the same step as the post, so it precedes the activation it wakes.
                lock (session.Gate)
                {
                    bool answers = Answers(run.Plan, text);
                    if (session.Log.AppendIf(() => coordinator.PostUserMessage(text), "user.message", run.FlowId, UserMessage(session, text, "posted", answers)))
                    {
                        if (answers)
                        {
                            session.Question = null;
                        }

                        return Delivery.Posted;
                    }
                }
            }

            if (Environment.TickCount64 >= deadline)
            {
                return Delivery.Closing;
            }

            await Task.WhenAny(run.Ended, Task.Delay(DeliveryPoll, cancellationToken));
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    /// <summary>Starts a flow if the session has none, in flight or at rest; null when another request put one there first.</summary>
    private string? TryStart(string sessionId, Session session, AgentFlowPlan plan, string text)
    {
        lock (session.Gate)
        {
            if (session.Current is not null || session.Dormant is not null || session.Released)
            {
                return null;
            }

            session.Redactor = session.Redactor.With(plan.Redactor ?? AgentFlowRedactor.None);

            // The principal's conversation is the session's: the same object goes to every flow, so a flow starts where
            // the previous one ended. The framework rewinds a turn that fails or is cancelled, so what stays is whole turns.
            session.Conversation ??= new ConversationContext(1_000_000, plan.TokenCounter);
            LlmPipelineContext context = new(_events, _services) { Conversation = session.Conversation };
            string flowId = context.CorrelationId;

            // The session is the conversation for the agents it creates too: every flow of the session sees them (the
            // key travels in the context's metadata, so a flow resumed from its saved state keeps it).
            AgentConversation.SetKey(context, sessionId);

            // Subscribed before the run exists, so its first event is not missed.
            IEventSubscription subscription = _events.CreateSubscription(SubscriptionCapacity, flowId);
            FlowRun run = new(flowId, plan, CancellationTokenSource.CreateLinkedTokenSource(_stopping));
            session.Current = run;

            // The host's catalog; the agent creator, when there is one, goes apart.
            AgentCoordinatorStep coordinator = plan.Coordinator;
            AgentCatalogEntry? creator = coordinator.Creator;
            session.Log.Append("flow.started", flowId,
                ("simulated", plan.Simulated), ("provider", plan.Provider), ("model", plan.Model), ("profile", plan.Profile),
                ("agents", new JsonArray([.. coordinator.Agents.Where(a => !ReferenceEquals(a, creator)).Select(a => new JsonObject { ["name"] = a.Name, ["description"] = a.Description })])),
                ("creation", coordinator.Options.Creation is not null), ("creator", creator?.Name),
                ("options", new JsonObject
                {
                    ["wakePolicy"] = coordinator.Options.WakePolicy.ToString(),
                    ["resultDelivery"] = coordinator.Options.ResultDelivery.ToString(),
                    ["maxConcurrentAgents"] = coordinator.Options.MaxConcurrentAgents,
                    ["questionTimeoutSeconds"] = coordinator.Options.UserQuestionTimeout is { } asked ? (long)asked.TotalSeconds : 0,
                    ["idleTimeoutSeconds"] = (long)(coordinator.Options.IdleTimeout?.TotalSeconds ?? 0),
                    ["coordinatorTimeoutSeconds"] = coordinator.Timeout is { } limit && limit != Timeout.InfiniteTimeSpan ? (long)limit.TotalSeconds : 0,
                }));
            AcceptMessage(session, flowId, plan, text, "started");

            AgentFlowEventTranslator translator = new(
                session.Log, flowId, plan.Coordinator, session.NextCallId, (question, activation) => OpenQuestion(session, question, activation),
                questionId => TimeOutQuestion(session, flowId, questionId), plan.Redactor, _loggerFactory.CreateLogger<AgentFlowEventTranslator>())
            {
                ProcessOf = processId => _registry.GetSnapshot(flowId)?.Processes.FirstOrDefault(p => p.ProcessId == processId),
                PromptOf = (name, origin) => PromptOfAsync(sessionId, name, origin),
                Describe = entry => _factory.Describe(entry, plan.Language),
            };
            _ = Task.Run(() => RunAsync(session, run, plan, context, subscription, new StepResult<string>(new EmptyStep(), text), translator), CancellationToken.None);
            return flowId;
        }
    }

    /// <summary>
    /// The system prompt of an agent the session created, from where it lives now (the event that announces it does not
    /// carry it); null when it is not there any more or the library cannot be read.
    /// </summary>
    private async Task<string?> PromptOfAsync(string sessionId, string name, AgentOrigin origin)
    {
        try
        {
            AgentSpecification? spec = origin == AgentOrigin.Library
                ? _services.GetService<IAgentLibrary>() is { } library ? await library.GetAsync(name, CancellationToken.None) : null
                : _services.GetService<IConversationAgentRegistry>()?.Find(sessionId, name);
            return spec?.SystemPrompt;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            _logger.LogWarning(e, "The prompt of the agent {Agent} could not be read.", name);
            return null;
        }
    }

    /// <summary>
    /// Under the session's gate: the fields of the <c>user.message</c> of a message that is being accepted. With a
    /// question of the principal open and a message that answers it, it carries its <c>questionId</c>; the caller closes
    /// the question once the event is in the log.
    /// </summary>
    private static (string, JsonNode?)[] UserMessage(Session session, string text, string delivery, bool answers)
    {
        // A key the user pasted is hidden too: the log is replayed to anyone who opens the session.
        string shown = session.Redactor.Redact(text);
        return answers && session.Question is { } open
            ? [("text", shown), ("delivery", delivery), ("questionId", open.QuestionId)]
            : [("text", shown), ("delivery", delivery)];
    }

    /// <summary>
    /// A question the principal asked the user becomes the open question of the session (replacing an earlier one) and
    /// is logged, in one step: a user message is accepted either before <c>principal.question</c> is in the log, and
    /// does not close it, or after it, and does.
    /// </summary>
    private static void OpenQuestion(Session session, AgentPrincipalQuestion question, int activation)
    {
        lock (session.Gate)
        {
            session.Question = question;
            session.Log.Append("principal.question", question.FlowId,
                ("activation", activation), ("questionId", question.QuestionId), ("question", question.Question),
                ("options", new JsonArray([.. question.Options.Select(o => (JsonNode?)JsonValue.Create(o))])),
                ("plan", question.Plan?.DeepClone()));
        }
    }

    /// <summary>
    /// The coordinator withdrew a question of the principal that nobody answered in time. If it is still the open
    /// question of the session, it is closed and <c>principal.question_timed_out</c> is logged, in one step. If a user
    /// message closed it here first (its <c>user.message</c> carries the id), nothing is logged: one closing signal
    /// per question.
    /// </summary>
    private static void TimeOutQuestion(Session session, string flowId, string questionId)
    {
        lock (session.Gate)
        {
            if (session.Question?.QuestionId != questionId)
            {
                return;
            }

            session.Question = null;
            session.Log.Append("principal.question_timed_out", flowId, ("questionId", questionId));
        }
    }

    /// <summary>
    /// One run of a flow, from the pipeline run to <c>flow.completed</c> or, when the coordinator put the flow to rest,
    /// to <c>flow.hibernated</c> (with its <c>reason</c>: <c>idle</c> or <c>timeout</c>). The events still buffered when the run returns are translated before that event is
    /// appended, so it is the last one of its run.
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="run">The flow in flight.</param>
    /// <param name="plan">The plan of the flow: the same one in every run of it.</param>
    /// <param name="context">A new context for the first run; the saved one for a run that resumes the flow.</param>
    /// <param name="subscription">The events of the flow, subscribed before this run.</param>
    /// <param name="input">The user's message for the first run; what the flow is resumed with otherwise (a message, or an answer).</param>
    /// <param name="translator">The translator of the flow: the same one in every run, so what it tracks goes on.</param>
    private async Task RunAsync(
        Session session, FlowRun run, AgentFlowPlan plan, LlmPipelineContext context, IEventSubscription subscription, IStepResult input, AgentFlowEventTranslator translator)
    {
        string reason = "completed";
        string? failure = null;
        AgentFlowSnapshot? resting = null;
        try
        {
            Task reader = Task.Run(() => translator.PumpAsync(subscription.Reader), CancellationToken.None);
            try
            {
                // The run has the flow's limit; the coordinator step has its own, shorter, set by the factory.
                IStepResult result = await new Pipeline(plan.FlowTimeout, plan.StepTimeout, _loggerFactory).ExecuteAsync(
                    "agent-flow", [plan.Coordinator], input, context,
                    pipelineTimeout: plan.FlowTimeout, cancellationToken: run.Token);
                if (result.HasError)
                {
                    reason = run.Token.IsCancellationRequested ? "cancelled" : "error";
                    failure = result.Error?.Message ?? plan.Language.Pick("The flow ended with an error.", "El flujo terminó con error.");
                }
                else
                {
                    // The coordinator closed the flow keeping its state (it only waited for the user, or the time of
                    // its step was up): the pipeline has saved the run.
                    resting = AgentCoordinatorStep.GetRestSnapshot(result);
                }
            }
            catch (OperationCanceledException) when (run.Token.IsCancellationRequested)
            {
                reason = "cancelled";
            }
            catch (OperationCanceledException)
            {
                // Not ours: the run's own limit.
                reason = "error";
                failure = plan.Language.Pick(
                    string.Create(CultureInfo.InvariantCulture, $"The flow exceeded its time limit ({plan.FlowTimeout.TotalMinutes:0.#} min)."),
                    string.Create(CultureInfo.InvariantCulture, $"El flujo superó su tiempo máximo ({plan.FlowTimeout.TotalMinutes:0.#} min)."));
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                reason = "error";
                failure = e.Message;
            }
            finally
            {
                await subscription.DisposeAsync();
                await reader;
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            _logger.LogError(e, "Agent flow {FlowId} of session ended with an unexpected failure.", run.FlowId);
            reason = "error";
            failure ??= e.Message;
        }

        if (resting is null)
        {
            // The flow is over: nothing of it stays in the storage (the coordinator leaves the save of an open question
            // of the principal there when the run is cut, and a resumed run that fails leaves its context).
            await DeleteSavedAsync(run.FlowId);
        }

        // In one step with freeing the session: the next flow's flow.started cannot precede this event.
        lock (session.Gate)
        {
            if (resting is not null)
            {
                session.Dormant = new DormantFlow(run.FlowId, plan, translator, resting);
                session.Log.Append("flow.hibernated", run.FlowId,
                    ("reason", resting.CloseReason == AgentCloseReason.StepTimeout ? "timeout" : "idle"));
            }
            else
            {
                List<(string, JsonNode?)> fields = [("reason", reason)];
                if (reason == "error" && failure is not null)
                {
                    fields.Add(("error", ChatEndpoints.Safe((plan.Redactor ?? AgentFlowRedactor.None).Redact(failure))));
                }

                session.Log.Append("flow.completed", run.FlowId, [.. fields]);
            }

            session.Current = null;
        }

        session.Touch(_time.GetTimestamp());
        run.End();
    }

    /// <summary>
    /// A flow at rest: what resuming it needs besides its saved context. The plan has the coordinator of the flow (a new
    /// one is built per flow, and its steps belong to it), and the snapshot says what the flow waits for.
    /// </summary>
    private sealed record DormantFlow(string FlowId, AgentFlowPlan Plan, AgentFlowEventTranslator Translator, AgentFlowSnapshot Snapshot);

    /// <summary>A session: its log, the principal's conversation, the flow in flight or at rest and the open question of the principal.</summary>
    private sealed class Session
    {
        private int _calls;
        private long _lastUsed;
        private volatile FlowRun? _current;
        private volatile DormantFlow? _dormant;
        private volatile AgentPrincipalQuestion? _question;

        public Lock Gate { get; } = new();

        public Session(AgentFlowEventLog log)
        {
            Log = log;
            log.RedactJoined = text => Redactor.Redact(text);
        }

        public AgentFlowEventLog Log { get; }

        /// <summary>The principal's conversation, the same object in every flow of the session.</summary>
        public ConversationContext? Conversation { get; set; }

        /// <summary>The flow in flight. Written under <see cref="Gate"/>.</summary>
        public FlowRun? Current { get => _current; set => _current = value; }

        /// <summary>The flow at rest; never together with a flow in flight. Written under <see cref="Gate"/>.</summary>
        public DormantFlow? Dormant { get => _dormant; set => _dormant = value; }

        /// <summary>
        /// The question the principal asked the user that no user message has followed and that has not timed out.
        /// Read and written under <see cref="Gate"/> (the state endpoint reads it as it is, like <see cref="Current"/>).
        /// </summary>
        public AgentPrincipalQuestion? Question { get => _question; set => _question = value; }

        /// <summary>The secrets of every flow the session ran. Written under <see cref="Gate"/>.</summary>
        public AgentFlowRedactor Redactor { get; set; } = AgentFlowRedactor.None;

        /// <summary>Out of the host: whoever still holds it must get the session again. Written under <see cref="Gate"/>.</summary>
        public bool Released { get; set; }

        /// <summary>When it was last used (a timestamp of the host's <see cref="TimeProvider"/>).</summary>
        public long LastUsed => Interlocked.Read(ref _lastUsed);

        public void Touch(long now) => Interlocked.Exchange(ref _lastUsed, now);

        /// <summary>A tool call id that is unique in the session.</summary>
        public string NextCallId() => "tc" + Interlocked.Increment(ref _calls).ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>A flow in flight: its id, its plan, its cancellation and the moment it is over.</summary>
    private sealed class FlowRun(string flowId, AgentFlowPlan plan, CancellationTokenSource cancellation)
    {
        private readonly Lock _gate = new();
        private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _disposed;

        public string FlowId { get; } = flowId;

        public AgentFlowPlan Plan { get; } = plan;

        public CancellationToken Token { get; } = cancellation.Token;

        /// <summary>Completes when <c>flow.completed</c> has been appended and the session is free.</summary>
        public Task Ended => _ended.Task;

        /// <summary>Asks the flow to stop; false when it is already over. The callbacks run on the pool, not under the lock.</summary>
        public bool Cancel()
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    return false;
                }

                _ = cancellation.CancelAsync();
                return true;
            }
        }

        public void End()
        {
            lock (_gate)
            {
                _disposed = true;
                cancellation.Dispose();
            }

            _ended.TrySetResult();
        }
    }
}
