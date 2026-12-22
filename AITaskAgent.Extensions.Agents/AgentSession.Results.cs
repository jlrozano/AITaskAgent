using System.Diagnostics;
using AITaskAgent.Core.Base;
using AITaskAgent.Agents.Events;
using AITaskAgent.LLM.Conversation.Context;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Globalization;
using System.Text;

namespace AITaskAgent.Agents;

/// <content>
/// The processes of the conversation beyond this flow (<see cref="IAgentResultStore"/>), the results a launch hands an
/// agent (<c>inputs</c>) and the result the principal presents as its answer (<see cref="AgentToolNames.PresentResult"/>).
/// </content>
/// <remarks>
/// <para>
/// <b>Store.</b> Used only when the run has a conversation key (<see cref="AgentConversation.SetKey"/>) and there is a
/// store (<see cref="AgentCoordinatorOptions.ResultStore"/>, else the one of the run's services). Then every process id
/// comes from the conversation's counter in the store (reserved outside the lock, taken under it), every process is
/// saved when it is launched and each time it ends, and the flow and each activation of the principal count as
/// activity of the conversation. The writes are host code: they are chained in order, outside the lock, and the session
/// awaits the chain when it closes. A store that fails is logged and the flow goes on as if it had none (a process id
/// then comes from the flow's own counter).
/// </para>
/// <para>
/// <b>Earlier flows.</b> A process id that is not one of this flow's is looked up in the store: its record can be read
/// (<see cref="AgentToolNames.ReadResults"/>, <see cref="AgentToolNames.ListAgents"/>), passed as an input and presented,
/// and nothing else: it takes no message, answer or cancel, and the error says so.
/// </para>
/// </remarks>
public sealed partial class AgentSession
{
    private const int InputTaskPreviewLength = 300;

    private IAgentResultStore? _store;
    private string? _storeConversation;
    private bool _storeWarned;

    // Under _gate. The chain of writes to the store, in order; the activation of the principal that presented a result.
    private Task _storeTail = Task.CompletedTask;
    private int _principalPresentedIn;

    /// <summary>Called by the constructor: the store of the conversation, when the run has a conversation key.</summary>
    private void InitializeResults(LlmPipelineContext context)
    {
        if (!AgentConversation.TryGetKey(context, out string? key))
        {
            return;
        }

        _store = _coordinator.Options.ResultStore ?? context.ServiceProvider.GetService<IAgentResultStore>();
        _storeConversation = _store == null ? null : key;
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // THE STORE
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Outside the lock: the next process id of the conversation from the store, or null (no store, or it failed: the
    /// caller takes one of the flow's own counter).
    /// </summary>
    private async Task<string?> ReserveProcessIdAsync()
    {
        if (_store is not { } store)
        {
            return null;
        }

        int floor;
        lock (_gate)
        {
            floor = _processCounter;
        }

        try
        {
            int number = await store.NextProcessNumberAsync(_storeConversation!, floor, CancellationToken.None);
            return $"p-{number.ToString(CultureInfo.InvariantCulture)}";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            WarnStore(ex, "a process id could not be reserved; this flow numbers its processes by itself, and an id may repeat one of an earlier flow");
            return null;
        }
    }

    /// <summary>Under the lock: the id of a new process, the reserved one when it is free, else the next of the flow's counter.</summary>
    private string TakeProcessIdLocked(string? reserved)
    {
        if (reserved != null && !_processes.ContainsKey(reserved))
        {
            _processCounter = Math.Max(_processCounter, AgentResultRecord.NumberOf(reserved) ?? 0);
            return reserved;
        }

        string id;
        do
        {
            id = $"p-{(++_processCounter).ToString(CultureInfo.InvariantCulture)}";
        }
        while (_processes.ContainsKey(id));

        return id;
    }

    /// <summary>Under the lock: saves the process as it is now (in order, outside the lock).</summary>
    private void SaveRecordLocked(AgentProcess process)
    {
        if (_store is not { } store)
        {
            return;
        }

        AgentResultRecord record = new(FlowId, process.ProcessId, process.Definition.Name, process.Task, process.State, process.StartedAt, process.EndedAt)
        {
            MessagesSent = [.. process.Messages],
            Result = process.Result,
            Error = process.Error,
            CommandName = process.CommandName,
            Inputs = [.. process.Inputs],
            UpdatedAt = DateTimeOffset.UtcNow
        };
        string conversation = _storeConversation!;
        EnqueueStoreLocked($"process {process.ProcessId}", () => store.SaveAsync(conversation, record, CancellationToken.None));
    }

    /// <summary>Under the lock: marks activity of the conversation (a flow started, the principal woken).</summary>
    private void TouchConversationLocked()
    {
        if (_store is { } store)
        {
            string conversation = _storeConversation!;
            EnqueueStoreLocked("activity", () => store.TouchAsync(conversation, CancellationToken.None));
        }
    }

    private void EnqueueStoreLocked(string what, Func<Task> write) => _storeTail = WriteAfterAsync(_storeTail, what, write);

    private async Task WriteAfterAsync(Task previous, string what, Func<Task> write)
    {
        // Out of the caller's lock before the store (host code) runs; the previous write never faults.
        await Task.Yield();
        await previous;
        try
        {
            await write();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            WarnStore(ex, $"{what} could not be saved");
        }
    }

    /// <summary>Awaits every write to the store queued so far (the session is closing).</summary>
    private async Task FlushStoreAsync()
    {
        Task tail;
        lock (_gate)
        {
            tail = _storeTail;
        }

        await tail;
    }

    private void WarnStore(Exception ex, string what)
    {
        bool first;
        lock (_gate)
        {
            first = !_storeWarned;
            _storeWarned = true;
        }

        if (first)
        {
            _logger.LogWarning(ex, "Coordinator {Step}: the agent result store failed: {What} (flow {FlowId}, conversation {Conversation}). Later failures of this flow are logged at debug level.",
                CoordinatorName, what, FlowId, _storeConversation);
        }
        else
        {
            _logger.LogDebug(ex, "Coordinator {Step}: the agent result store failed: {What} (flow {FlowId}).", CoordinatorName, what, FlowId);
        }
    }

    /// <summary>
    /// Outside the lock: the stored records of <paramref name="processIds"/> (those that are not this flow's), by id;
    /// those the store does not have, or cannot read, are left out.
    /// </summary>
    private async Task<Dictionary<string, AgentResultRecord>> ReadStoredAsync(IEnumerable<string> processIds)
    {
        Dictionary<string, AgentResultRecord> found = new(StringComparer.Ordinal);
        if (_store is not { } store)
        {
            return found;
        }

        foreach (string id in processIds.Distinct(StringComparer.Ordinal))
        {
            try
            {
                if (await store.GetAsync(_storeConversation!, id, CancellationToken.None) is { } record)
                {
                    found[id] = record;
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                WarnStore(ex, $"process {id} could not be read");
            }
        }

        return found;
    }

    /// <summary>Outside the lock: the stored records of the conversation that are not processes of this flow, by process number.</summary>
    private async Task<List<AgentResultRecord>> ListEarlierAsync()
    {
        if (_store is not { } store)
        {
            return [];
        }

        IReadOnlyList<AgentResultRecord> all;
        try
        {
            all = await store.ListAsync(_storeConversation!, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            WarnStore(ex, "the processes of the conversation could not be listed");
            return [];
        }

        lock (_gate)
        {
            return [.. all.Where(r => !_processes.ContainsKey(r.ProcessId))];
        }
    }

    /// <summary>Outside the lock: the ids of <paramref name="processIds"/> that are not processes of this flow.</summary>
    private List<string> NotLocal(IEnumerable<string> processIds)
    {
        lock (_gate)
        {
            return [.. processIds.Where(id => !_processes.ContainsKey(id)).Distinct(StringComparer.Ordinal)];
        }
    }

    /// <summary>The error for a process of an earlier flow asked to do what only a live one does.</summary>
    private static string ReadOnlyError(AgentResultRecord record, string what) =>
        $"Error: process {record.ProcessId} (agent '{record.AgentName}') belongs to an earlier flow of this conversation and is read-only: it takes no {what}. "
        + $"Read its result with {AgentToolNames.ReadResults}, present it with {AgentToolNames.PresentResult}, or launch an agent with inputs [\"{record.ProcessId}\"] to build on it.";

    /// <summary>A stored record as <see cref="AgentToolNames.ReadResults"/> shows it.</summary>
    private JObject StoredItem(AgentResultRecord record)
    {
        JObject item = new()
        {
            ["processId"] = record.ProcessId,
            ["agent"] = record.AgentName,
            ["task"] = record.Task,
            ["status"] = StatusText(record.State),
            ["flow"] = string.Equals(record.FlowId, FlowId, StringComparison.Ordinal) ? "current" : "earlier",
            ["readOnly"] = true
        };
        if (record.MessagesSent.Count > 0)
        {
            item["messagesSent"] = new JArray(record.MessagesSent.Select(m => (JToken)m));
        }

        if (record.Inputs.Count > 0)
        {
            item["inputs"] = new JArray(record.Inputs.Select(m => (JToken)m));
        }

        switch (record.State)
        {
            case AgentProcessState.Completed:
                item["result"] = record.Result;
                break;
            case AgentProcessState.Failed:
            case AgentProcessState.Cancelled:
                item["error"] = record.Error ?? "cancelled";
                break;
            default:
                item["note"] = "it had not finished when its flow saved it; it has no result";
                break;
        }

        return item;
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // LAUNCHING, WITH INPUTS
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Launches a process of <paramref name="definition"/> and returns at once; never waits for it. With
    /// <paramref name="inputs"/>, the results of those finished processes (of this flow or of earlier ones) follow the
    /// task in the agent's first message, verbatim; the process keeps <paramref name="task"/> alone as its task.
    /// </summary>
    internal async Task<string> LaunchAsync(AgentCatalogEntry definition, string task, IReadOnlyList<string>? inputs = null)
    {
        task = AgentFactory.PlainToolNames(task, definition.Step);
        List<string> ids = [.. (inputs ?? []).Where(i => !string.IsNullOrWhiteSpace(i)).Select(i => i.Trim()).Distinct(StringComparer.Ordinal)];

        // What can refuse the launch is checked first, so that no process id of the conversation is spent on it.
        Dictionary<string, AgentResultRecord> stored = await ReadStoredAsync(NotLocal(ids));
        lock (_gate)
        {
            if (LaunchRefusalLocked(definition) is { } refused)
            {
                return refused;
            }

            if (!ComposeInputsLocked(task, ids, stored, out _, out string? inputError))
            {
                return inputError!;
            }
        }

        string? reserved = await ReserveProcessIdAsync();
        AgentProcess process;
        lock (_gate)
        {
            // Again: the state may have changed while the id was reserved.
            if (LaunchRefusalLocked(definition) is { } refused)
            {
                return refused;
            }

            if (!ComposeInputsLocked(task, ids, stored, out string message, out string? inputError))
            {
                return inputError!;
            }

            string processId = TakeProcessIdLocked(reserved);
            process = new AgentProcess(processId, definition, task, NewConversation(), _cancellation.Token) { Inputs = ids, TraceParent = AgentTelemetry.LaunchContext(_traceContext) };
            _processes[processId] = process;
            _order.Add(process);
            StartWorkerLocked(process, new Activation(message, null, null, false));
            SaveRecordLocked(process);
        }

        JObject launched = new()
        {
            ["processId"] = process.ProcessId,
            ["agent"] = definition.Name,
            ["status"] = "running",
            ["note"] = "The agent works in the background. End your turn; you will be told when it finishes."
        };
        if (ids.Count > 0)
        {
            launched["inputs"] = new JArray(ids.Select(i => (JToken)i));
        }

        return launched.ToString(Formatting.None);
    }

    /// <summary>Under the lock: why a launch of <paramref name="definition"/> is refused now, or null.</summary>
    private string? LaunchRefusalLocked(AgentCatalogEntry definition)
    {
        AgentCoordinatorOptions options = _coordinator.Options;
        if (!IsLaunchableLocked(definition))
        {
            return $"Error: the agent '{definition.Name}' is not in this coordinator's catalog.";
        }

        if (_closed)
        {
            return "Error: the coordinator is closing; no agent can be launched.";
        }

        if (_draining)
        {
            return "Error: the time limit of this run is up and the coordinator is closing it; no agent can be launched now. "
                + "End your turn: the flow keeps its state and goes on when it is resumed.";
        }

        if (_running.Count >= options.MaxConcurrentAgents || _queue.Count > 0)
        {
            int byUser = _order.Count(p => p.CommandId != null && (_running.Contains(p.ProcessId) || p.State == AgentProcessState.Queued));
            return $"Error: at most {options.MaxConcurrentAgents} agents can run at once and {_running.Count} are running"
                + (_queue.Count > 0 ? $" with {_queue.Count} more waiting for a slot" : "")
                + (byUser > 0 ? $" ({byUser} of them started by the user, which you cannot cancel)" : "") + ". "
                + "Wait until one finishes (you will be told) or cancel one, then launch again.";
        }

        // The processes the user started with a command do not count: they are not the principal's launches.
        int launched = _order.Count(p => p.CommandId == null && p.LaunchCommandId == null && p.Plan == null);
        return launched >= options.MaxTotalAgents
            ? $"Error: this flow already launched {launched} agents, its limit. Work with the results you have."
            : null;
    }

    /// <summary>
    /// Under the lock: the first message of a launch, the task followed by the result of each input with a header that
    /// says whose it is; false, with the error for the model, when an input does not exist, has not finished, has no
    /// result, or the results together pass <see cref="AgentCoordinatorOptions.MaxInputCharacters"/>.
    /// </summary>
    private bool ComposeInputsLocked(string task, List<string> ids, Dictionary<string, AgentResultRecord> stored, out string message, out string? error)
    {
        message = task;
        error = null;
        if (ids.Count == 0)
        {
            return true;
        }

        List<(string Id, string Agent, string Task, string Result, bool Earlier)> found = [];
        foreach (string id in ids)
        {
            if (_processes.TryGetValue(id, out AgentProcess? p))
            {
                if (p.State != AgentProcessState.Completed)
                {
                    error = p.IsFinal
                        ? $"Error: input {id} (agent '{p.Definition.Name}') ended with status '{StatusText(p.State)}' and has no result to pass. Launch without it."
                        : $"Error: input {id} (agent '{p.Definition.Name}') has not finished (status '{StatusText(p.State)}'). Wait until you are told it finished, then launch again.";
                    return false;
                }

                found.Add((id, p.Definition.Name, p.Task, p.Result ?? string.Empty, false));
            }
            else if (stored.TryGetValue(id, out AgentResultRecord? record))
            {
                if (record.State != AgentProcessState.Completed)
                {
                    error = $"Error: input {id} (agent '{record.AgentName}', of an earlier flow) ended with status '{StatusText(record.State)}' and has no result to pass. Launch without it.";
                    return false;
                }

                found.Add((id, record.AgentName, record.Task, record.Result ?? string.Empty, true));
            }
            else
            {
                error = $"Error: input '{id}' is not a process of this conversation. See {AgentToolNames.ListAgents} for the processes and their ids.";
                return false;
            }
        }

        int total = found.Sum(f => f.Result.Length);
        if (_coordinator.Options.MaxInputCharacters is { } max && total > max)
        {
            error = $"Error: the inputs add up to {total.ToString(CultureInfo.InvariantCulture)} characters and a launch may hand at most {max.ToString(CultureInfo.InvariantCulture)} ("
                + string.Join(", ", found.Select(f => $"{f.Id}: {f.Result.Length.ToString(CultureInfo.InvariantCulture)}"))
                + "). Nothing was launched: pass fewer inputs, or put what the agent needs of them in the task.";
            return false;
        }

        // The engine of the templates has no loops: each input is rendered with its template, and the block of all of
        // them is the task's template's {{ items }}.
        AgentPromptProvider prompts = _coordinator.Prompts;
        IEnumerable<string> items = found.Select((f, i) => prompts.Render(AgentPromptNames.InputsItem, new AgentPromptModels.Input(
            i + 1, found.Count, f.Id, f.Agent, f.Earlier ? prompts.Get(AgentPromptNames.InputsEarlierOrigin) : string.Empty,
            Flat(f.Task, InputTaskPreviewLength), f.Result.TrimEnd())));
        message = prompts.Render(AgentPromptNames.Inputs, new AgentPromptModels.TaskWithInputs(task.TrimEnd(), found.Count, string.Join("\n\n", items)));
        return true;
    }

    private static string Flat(string text, int max)
    {
        string flat = text.ReplaceLineEndings(" ").Trim();
        return flat.Length <= max ? flat : flat[..max] + "…";
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // READING, AND WHAT A PROCESS OF AN EARLIER FLOW REFUSES
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// <see cref="AgentToolNames.ReadResults"/>: the processes of this flow as they are now, and those of earlier flows as
    /// the store keeps them (marked as such and read-only).
    /// </summary>
    internal async Task<string> ReadResultsAsync(IReadOnlyList<string> processIds)
    {
        Dictionary<string, AgentResultRecord> stored = await ReadStoredAsync(NotLocal(processIds));
        JArray results = [];
        lock (_gate)
        {
            LinkResultsLocked(processIds);
            foreach (string id in processIds)
            {
                if (_processes.TryGetValue(id, out AgentProcess? p))
                {
                    results.Add(ResultItemLocked(p));
                }
                else if (stored.TryGetValue(id, out AgentResultRecord? record))
                {
                    results.Add(StoredItem(record));
                }
                else
                {
                    results.Add(new JObject { ["processId"] = id, ["error"] = "unknown process id" });
                }
            }
        }

        return results.ToString(Formatting.None);
    }

    /// <summary>Under the lock: the call in progress (a tool of the principal) uses the results of the finished ones of <paramref name="processIds"/>.</summary>
    private void LinkResultsLocked(IReadOnlyList<string> processIds)
    {
        Activity? span = Telemetry.Current;
        span?.SetTag("agent.results", string.Join(",", processIds));
        AgentTelemetry.Link(span, AgentTelemetry.ResultLink, WithSpansLocked(processIds.Where(id => _processes.GetValueOrDefault(id)?.IsFinal == true)));
    }

    /// <summary>
    /// <see cref="AgentToolNames.SendMessage"/>: as <see cref="SendMessage"/>, and for a process of an earlier flow an error
    /// that says it is read-only.
    /// </summary>
    internal async Task<string> SendMessageAsync(string processId, string message) =>
        NotLocal([processId]).Count > 0 && (await ReadStoredAsync([processId])).GetValueOrDefault(processId) is { } record
            ? ReadOnlyError(record, "messages")
            : SendMessage(processId, message);

    /// <summary>
    /// <see cref="AgentToolNames.AnswerQuestion"/>: as <see cref="AnswerFromCoordinator"/>, and for a process of an earlier
    /// flow an error that says it is read-only.
    /// </summary>
    internal async Task<string> AnswerFromCoordinatorAsync(string processId, string questionId, string answer) =>
        NotLocal([processId]).Count > 0 && (await ReadStoredAsync([processId])).GetValueOrDefault(processId) is { } record
            ? ReadOnlyError(record, "answers")
            : AnswerFromCoordinator(processId, questionId, answer);

    /// <summary>The record of a process of an earlier flow, when <paramref name="processId"/> is one; null otherwise.</summary>
    private async Task<AgentResultRecord?> EarlierProcessAsync(string processId) =>
        NotLocal([processId]).Count > 0 ? (await ReadStoredAsync([processId])).GetValueOrDefault(processId) : null;

    // ═══════════════════════════════════════════════════════════════════════════
    // PRESENTING A RESULT
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// <see cref="AgentToolNames.PresentResult"/>: the answer of the principal's turn is the result of
    /// <paramref name="processId"/> (of this flow or of an earlier one), after <paramref name="intro"/> when there is one.
    /// Sends <see cref="AgentResultPresentedEvent"/> and returns (true) the text that ends the turn, or (false) an error
    /// text for the model.
    /// </summary>
    internal async Task<(bool Presented, string Text)> PresentResultAsync(string processId, string? intro)
    {
        AgentResultRecord? stored = await EarlierProcessAsync(processId);
        string agent;
        string result;
        bool earlier;
        int activation;
        lock (_gate)
        {
            if (_closed || _principalStopped)
            {
                return (false, "Error: the coordinator is closing; nothing can be presented.");
            }

            if (_principalPresentedIn == _principalActivations)
            {
                return (false, "Error: this turn already presented a result; only one per turn.");
            }

            if (_principalAskedIn == _principalActivations)
            {
                return (false, "Error: this turn asked the user a question and ends with it; present the result in a later turn.");
            }

            if (_processes.TryGetValue(processId, out AgentProcess? p))
            {
                if (p.State != AgentProcessState.Completed || p.Result == null)
                {
                    return (false, p.IsFinal
                        ? $"Error: process {processId} (agent '{p.Definition.Name}') ended with status '{StatusText(p.State)}' and has no result to present."
                        : $"Error: process {processId} (agent '{p.Definition.Name}') has not finished (status '{StatusText(p.State)}'); you are told when it does.");
                }

                agent = p.Definition.Name;
                result = p.Result;
                earlier = false;

                // The principal delivered it: a notice of its end still pending must not make it answer it again.
                p.ResultRead = true;
            }
            else if (stored != null)
            {
                if (stored.State != AgentProcessState.Completed || stored.Result == null)
                {
                    return (false, $"Error: process {processId} (agent '{stored.AgentName}', of an earlier flow) ended with status '{StatusText(stored.State)}' and has no result to present.");
                }

                agent = stored.AgentName;
                result = stored.Result;
                earlier = !string.Equals(stored.FlowId, FlowId, StringComparison.Ordinal);
            }
            else
            {
                return (false, $"Error: unknown process id '{processId}'. See {AgentToolNames.ListAgents}.");
            }

            LinkResultsLocked([processId]);
            _principalPresentedIn = _principalActivations;
            activation = _principalActivations;
        }

        string text = intro == null ? result : intro + "\n\n" + result;
        await _context.SendEventAsync(new AgentResultPresentedEvent
        {
            StepName = CoordinatorName,
            CorrelationId = FlowId,
            StepPath = PrincipalPath(activation),
            ProcessId = processId,
            AgentName = agent,
            Intro = intro,
            Result = result,
            Text = text,
            FromEarlierFlow = earlier
        }, CancellationToken.None);

        _logger.LogInformation("Coordinator {Step}: the principal presented the result of process {ProcessId} ({Agent}{Earlier}) as its answer (flow {FlowId}).",
            CoordinatorName, processId, agent, earlier ? ", of an earlier flow" : string.Empty, FlowId);
        return (true, text);
    }
}
