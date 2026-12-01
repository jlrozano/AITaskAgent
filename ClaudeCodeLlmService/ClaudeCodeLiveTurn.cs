using System.Collections.Concurrent;
using AITaskAgent.LLM.Constants;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Models;
using Microsoft.Extensions.Logging;

namespace AITaskAgent.ClaudeCode;

/// <summary>
/// The live turns of <see cref="ToolMode.InProcess"/>: a <c>claude</c> process that returned framework tool calls and waits, alive, for the framework to
/// come back with their results. A turn is found by the key the provider leaves in the conversation
/// (<see cref="ClaudeCodeLlmService.LiveTurnMetadataKey"/>).
/// </summary>
/// <remarks>
/// <para>
/// A parked turn does not hold a slot of <c>MaxConcurrentRequests</c>: there can be more live processes than the limit, never more reading at the same
/// time. A turn nobody comes back to is killed after <c>InProcessIdleTimeoutSeconds</c> (600 s by default); <see cref="Abandon"/> kills it at once.
/// When the host process exits normally (<see cref="AppDomain.ProcessExit"/>), every live process tree is killed.
/// </para>
/// <para>Thread safety: every member may be called from any thread.</para>
/// </remarks>
public static class ClaudeCodeLiveTurns
{
    private static readonly ConcurrentDictionary<string, ClaudeCodeLiveTurn> Alive = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, ClaudeCodeLiveTurn> Parked = new(StringComparer.Ordinal);

    static ClaudeCodeLiveTurns()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => KillAllNow();
    }

    /// <summary>Live turns of this host: parked, or being read by an invocation.</summary>
    public static int Count => Alive.Count;

    /// <summary>Whether the conversation has a live turn that waits for the framework.</summary>
    public static bool IsParked(ConversationContext conversation) =>
        conversation.Metadata.GetValueOrDefault(ClaudeCodeLlmService.LiveTurnMetadataKey) is string key && Parked.ContainsKey(key);

    /// <summary>
    /// Kills, now, the live turn of the conversation (the process tree and its pending calls) and removes its key from the conversation. The next
    /// call of the conversation starts a new one with the conversation as it is. Returns false when the conversation had no live turn.
    /// Call it when a step that ran on <see cref="ToolMode.InProcess"/> ends without going back to the provider (a tool asked to stop the loop, the run
    /// suspended or was cancelled) and the process should not wait for its idle time-out.
    /// </summary>
    public static bool Abandon(ConversationContext conversation)
    {
        ArgumentNullException.ThrowIfNull(conversation);
        if (conversation.Metadata.GetValueOrDefault(ClaudeCodeLlmService.LiveTurnMetadataKey) is not string key)
            return false;
        conversation.Metadata.Remove(ClaudeCodeLlmService.LiveTurnMetadataKey);
        if (Take(key) is not { } turn)
            return false;
        turn.Logger.LogInformation("claude-code (in process): the live turn {Key} was abandoned by the host; its process is stopped.", key);
        _ = turn.StopAsync();
        return true;
    }

    /// <summary>Kills every parked turn (for example when a run is cancelled as a whole). Returns how many.</summary>
    public static int AbandonAll()
    {
        var count = 0;
        foreach (var key in Parked.Keys.ToList())
        {
            if (Take(key) is { } turn)
            {
                _ = turn.StopAsync();
                count++;
            }
        }

        return count;
    }

    internal static void Register(ClaudeCodeLiveTurn turn) => Alive[turn.Id] = turn;

    internal static void Unregister(ClaudeCodeLiveTurn turn)
    {
        Alive.TryRemove(turn.Id, out _);
        Parked.TryRemove(turn.Key, out _);
    }

    /// <summary>
    /// Parks the turn under a new key (returned: the one to leave in the conversation) until an invocation takes it again or <paramref name="idle"/>
    /// passes without one (then it is killed). A new key per pause: a stale copy of the conversation (a branch cloned before an earlier pause) or the
    /// late timer of an earlier pause can no longer reach the turn.
    /// </summary>
    internal static string Park(ClaudeCodeLiveTurn turn, TimeSpan idle)
    {
        var key = turn.NewKey();
        Parked[key] = turn;
        turn.ArmIdleTimer(idle, () =>
        {
            if (Take(key) is not { } expired)
                return;
            expired.Logger.LogWarning(
                "claude-code (in process): nobody came back to the live turn {Key} within {Seconds:0.#} s (InProcessIdleTimeoutSeconds); its process is stopped.",
                key, idle.TotalSeconds);
            _ = expired.StopAsync();
        });
        return key;
    }

    /// <summary>The parked turn with that key, no longer parked (its idle timer stopped); null when there is none.</summary>
    internal static ClaudeCodeLiveTurn? Take(string key)
    {
        if (!Parked.TryRemove(key, out var turn))
            return null;
        turn.DisarmIdleTimer();
        return turn;
    }

    private static void KillAllNow()
    {
        foreach (var turn in Alive.Values)
            turn.KillNow();
    }
}

/// <summary>What one invocation reads out of a live turn: framework calls to return, or the end of the process.</summary>
internal sealed record ClaudeCodeTurnPause(IReadOnlyList<ClaudeCodePendingCall>? Calls, ProcessOutcome? Outcome);

/// <summary>How a continuation answers the calls the framework was given: one text per call id, and what the framework added after the results.</summary>
internal sealed record ClaudeCodeContinuation(IReadOnlyDictionary<string, (string Text, bool IsError)> Answers, string? Instruction);

/// <summary>
/// One live turn of <see cref="ToolMode.InProcess"/>: the process, its monitor (usage, turns, observer), the in-process server and the hooks, the calls
/// returned to the framework and the usage already reported. Created by the invocation that starts the process; each later invocation of the same turn
/// takes it from <see cref="ClaudeCodeLiveTurns"/>, hands the results to Claude Code and reads until the next pause.
/// </summary>
internal sealed class ClaudeCodeLiveTurn
{
    /// <summary>Quiet time after a framework call during which more calls (a parallel batch) join it before it is returned.</summary>
    internal static TimeSpan BatchWindow { get; set; } = TimeSpan.FromMilliseconds(200);

    /// <summary>The text a call gets when the framework ended the tool loop without running it.</summary>
    internal const string NotExecutedText = "Not executed: the host ended the tool loop before running this call.";

    /// <summary>What a call gets once the framework allows no more tool calls in the turn.</summary>
    internal const string RefusalText = "Not executed: no more tool calls are allowed in this turn. Write your final answer now with the information you already have.";

    private readonly Lock _sync = new();
    private readonly List<ClaudeCodePendingCall> _queued = [];
    private readonly List<ClaudeCodePendingCall> _returned = [];
    private readonly Lock _monitorLock;
    private Timer? _idle;
    private int _stopped;

    public ClaudeCodeLiveTurn(
        ClaudeCodeCommand command, ClaudeCodeSettings settings, ClaudeCodeStreamMonitor monitor, Lock monitorLock, ClaudeCodeInProcessServer server,
        ClaudeCodeHookDispatcher? hooks, ClaudeCodeGate gate, ClaudeCodeUsageMeter meter, ILogger logger, string? model)
    {
        Command = command;
        Settings = settings;
        Monitor = monitor;
        _monitorLock = monitorLock;
        Server = server;
        Hooks = hooks;
        Gate = gate;
        Meter = meter;
        Logger = logger;
        Model = model;
        server.CallArrived = OnCallArrived;
    }

    /// <summary>Identity of the turn in the registry of live processes.</summary>
    public string Id { get; } = Guid.NewGuid().ToString();

    /// <summary>The key of the current pause (<see cref="ClaudeCodeLiveTurns.Park"/> gives a new one each time); the one the conversation carries.</summary>
    public string Key { get; private set; } = "";

    internal string NewKey() => Key = Guid.NewGuid().ToString();

    public ClaudeCodeCommand Command { get; }

    /// <summary>The settings of the invocation that started the turn (the process runs with them).</summary>
    public ClaudeCodeSettings Settings { get; }

    public ClaudeCodeStreamMonitor Monitor { get; }

    public ClaudeCodeInProcessServer Server { get; }

    public ClaudeCodeHookDispatcher? Hooks { get; }

    public ClaudeCodeGate Gate { get; }

    public ClaudeCodeUsageMeter Meter { get; }

    public ILogger Logger { get; }

    public string? Model { get; }

    public ClaudeCodeInteractiveProcess? Process { get; set; }

    /// <summary>The session by conversation the turn runs in, if any; its state is written when the turn ends.</summary>
    public ClaudeCodeSessionRun? Session { get; set; }

    /// <summary>Usage already reported to the framework by the invocations of this turn.</summary>
    public ClaudeCodeUsage Reported { get; private set; } = ClaudeCodeUsage.Zero;

    /// <summary>Messages the conversation had when the turn last paused: what comes after them is what the framework added.</summary>
    public int MessagesAtPause { get; set; }

    /// <summary>Invocations of the framework that read this turn so far.</summary>
    public int Invocations { get; set; }

    /// <summary>The process was started with attachments (Claude Code has its Read tool for them): its text streams by message.</summary>
    public bool HasAttachments { get; init; }

    /// <summary>Whether the process is still there (it may have died while parked).</summary>
    public bool IsAlive => Process is { } process && !process.Exited.IsCompleted && !process.Aborted && Volatile.Read(ref _stopped) == 0;

    /// <summary>Ids of the calls returned to the framework and not answered yet, in the order they were returned.</summary>
    public IReadOnlyList<string> ReturnedIds
    {
        get
        {
            lock (_sync)
                return [.. _returned.Select(c => c.ToolUseId)];
        }
    }

    private void OnCallArrived(ClaudeCodePendingCall call)
    {
        lock (_sync)
            _queued.Add(call);
        Process?.Signal();
    }

    private bool HasQueued()
    {
        lock (_sync)
            return _queued.Count > 0;
    }

    private List<ClaudeCodePendingCall> TakeQueued()
    {
        lock (_sync)
        {
            var calls = _queued.ToList();
            _queued.Clear();
            _returned.AddRange(calls);
            return calls;
        }
    }

    /// <summary>
    /// Reads until a pause: framework calls waiting (those that arrive within <see cref="BatchWindow"/> of each other go together; calls queued before this
    /// wait started go at once) or the end of the process. On time-out the process is killed and the outcome says so; on cancellation it is killed and
    /// the exception propagates.
    /// </summary>
    public async Task<ClaudeCodeTurnPause> WaitAsync(TimeSpan? timeout, CancellationToken cancellationToken)
    {
        var process = Process!;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (timeout is { } limit)
            deadline.CancelAfter(limit);
        var immediate = HasQueued();
        try
        {
            while (true)
            {
                var changed = process.Changed;
                if (process.Exited.IsCompleted)
                    return new ClaudeCodeTurnPause(null, await process.FinishAsync());
                if (HasQueued() && !process.Aborted)
                {
                    if (!immediate)
                    {
                        var window = Task.Delay(BatchWindow, deadline.Token);
                        if (await Task.WhenAny(changed, window) == changed)
                            continue; // something new: the window of silence starts again
                        await window;
                    }

                    return new ClaudeCodeTurnPause(TakeQueued(), null);
                }

                immediate = false;
                await Task.WhenAny(changed, process.Exited).WaitAsync(deadline.Token);
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                await StopAsync();
                throw;
            }

            return new ClaudeCodeTurnPause(null, await process.TimedOutAsync());
        }
    }

    /// <summary>
    /// Decides whether <paramref name="conversation"/> continues this turn: every call returned to the framework has its result (a tool message with that
    /// <c>ToolCallId</c>) and only user messages follow the last of them (they travel as an instruction with the last result); or, when the framework allows
    /// no more tools (<paramref name="noMoreTools"/>), none has a result, none is in the conversation at all, and only user messages were added since the
    /// pause (the framework cut the loop before running them and asks for a final answer). Null otherwise, with the reason.
    /// </summary>
    public ClaudeCodeContinuation? Plan(ConversationContext conversation, bool noMoreTools, out string reason)
    {
        var ids = ReturnedIds;
        var messages = conversation.History.Messages;
        if (ids.Count == 0)
        {
            reason = "the live turn has no call waiting for a result";
            return null;
        }

        var wanted = ids.ToHashSet(StringComparer.Ordinal);
        var answers = new Dictionary<string, (string, bool)>(StringComparer.Ordinal);
        var last = -1;
        for (var i = 0; i < messages.Count; i++)
        {
            var message = messages[i];
            if (message.Role == LlmConstants.MessageRoles.Tool && message.ToolCallId is { } id && wanted.Contains(id))
            {
                answers[id] = (message.Content ?? "", false);
                last = i;
            }
        }

        if (answers.Count == wanted.Count)
        {
            var tail = messages.Skip(last + 1).ToList();
            if (tail.Any(m => m.Role != LlmConstants.MessageRoles.User))
            {
                reason = $"the conversation has {tail.Count(m => m.Role != LlmConstants.MessageRoles.User)} message(s) that are not user messages after the results";
                return null;
            }

            reason = "";
            return new ClaudeCodeContinuation(answers, Instruction(tail));
        }

        var added = messages.Skip(MessagesAtPause).ToList();
        if (answers.Count == 0 && noMoreTools && added.Count > 0 && added.All(m => m.Role == LlmConstants.MessageRoles.User)
            && !messages.Any(m => m.ToolCalls?.Any(c => wanted.Contains(c.Id)) == true))
        {
            var tail = added;
            reason = "";
            return new ClaudeCodeContinuation(ids.ToDictionary(id => id, _ => (NotExecutedText, true), StringComparer.Ordinal), Instruction(tail));
        }

        reason = answers.Count == 0
            ? $"none of the {wanted.Count} call(s) returned to the framework has a result in the conversation"
            : $"only {answers.Count} of the {wanted.Count} call(s) returned to the framework have a result in the conversation";
        return null;
    }

    private static string? Instruction(IReadOnlyList<Message> users)
    {
        var text = string.Join("\n\n", users.Select(m => m.Content).Where(c => !string.IsNullOrWhiteSpace(c)));
        return text.Length == 0 ? null : text;
    }

    /// <summary>
    /// Answers the calls returned to the framework (the instruction, if any, goes after the last result as a message of the user). With
    /// <paramref name="refuse"/>, from now on every framework call is answered at once with <see cref="RefusalText"/>, the queued ones included.
    /// </summary>
    public void Deliver(ClaudeCodeContinuation continuation, bool refuse)
    {
        List<ClaudeCodePendingCall> returned;
        List<ClaudeCodePendingCall> refused = [];
        lock (_sync)
        {
            returned = [.. _returned];
            _returned.Clear();
            if (refuse)
            {
                Server.Refusal = RefusalText;
                refused = [.. _queued];
                _queued.Clear();
            }
        }

        for (var i = 0; i < returned.Count; i++)
        {
            var call = returned[i];
            var (text, isError) = continuation.Answers.TryGetValue(call.ToolUseId, out var answer) ? answer : (NotExecutedText, true);
            if (i == returned.Count - 1 && continuation.Instruction != null)
                text += "\n\n[Message from the user]\n" + continuation.Instruction;
            call.Answer.TrySetResult((text, isError));
        }

        foreach (var call in refused)
            call.Answer.TrySetResult((RefusalText, true));
    }

    /// <summary>The usage of the assistant messages seen so far and not reported yet (each message id counted once); it becomes reported.</summary>
    public ClaudeCodeUsage TakeStreamUsage()
    {
        ClaudeCodeUsage seen;
        lock (_monitorLock)
            seen = Monitor.StreamUsage;
        var delta = Subtract(seen, Reported);
        Reported += delta;
        return delta;
    }

    /// <summary>What the total of the <c>result</c> adds to what was reported (never negative); it becomes reported.</summary>
    public ClaudeCodeUsage TakeRemainder(ClaudeCodeUsage total)
    {
        var delta = Subtract(total, Reported);
        if (total.Input < Reported.Input || total.CacheCreation < Reported.CacheCreation || total.CacheRead < Reported.CacheRead || total.Output < Reported.Output)
            Logger.LogDebug("claude-code (in process): the result reports less usage than the stream showed ({Total} against {Reported}); the difference is not subtracted.", total, Reported);
        Reported += delta;
        return delta;
    }

    private static ClaudeCodeUsage Subtract(ClaudeCodeUsage a, ClaudeCodeUsage b) => new(
        Math.Max(0, a.Input - b.Input), Math.Max(0, a.CacheCreation - b.CacheCreation), Math.Max(0, a.CacheRead - b.CacheRead), Math.Max(0, a.Output - b.Output));

    /// <summary>The calls seen so far, framework and Claude Code's own apart (<see cref="ClaudeCodeStreamMonitor.ToolSummary"/>).</summary>
    public string ToolSummary()
    {
        lock (_monitorLock)
            return Monitor.ToolSummary();
    }

    /// <summary>
    /// Hands the <c>stream_event</c> lines of the process to <paramref name="sink"/> (the invocation that reads the turn now streams) with a new attempt
    /// of <paramref name="plan"/>; null stops handing them.
    /// </summary>
    public void AttachStream(ClaudeCodeStreamSink? sink, ClaudeCodeStreamPlan? plan)
    {
        lock (_monitorLock)
        {
            if (sink != null && plan != null)
                sink.Begin(plan);
            Monitor.Stream = sink;
        }
    }

    /// <summary>The text of the main loop since the last pause.</summary>
    public string TakeText()
    {
        lock (_monitorLock)
            return Monitor.TakeText();
    }

    internal void ArmIdleTimer(TimeSpan idle, Action expire)
    {
        var timer = new Timer(_ => expire(), null, Timeout.Infinite, Timeout.Infinite);
        Interlocked.Exchange(ref _idle, timer)?.Dispose();
        timer.Change(idle > TimeSpan.Zero ? idle : TimeSpan.FromMilliseconds(1), Timeout.InfiniteTimeSpan);
    }

    internal void DisarmIdleTimer() => Interlocked.Exchange(ref _idle, null)?.Dispose();

    /// <summary>
    /// Ends the turn: the process tree is killed if still running, its pending requests are cancelled, the temp files go, and it leaves the registry.
    /// A turn that did not end with its <c>result</c> (<paramref name="finished"/> false) counts as a failed call in the meter, with the usage the stream
    /// showed. Runs once.
    /// </summary>
    public async Task StopAsync(bool finished = false)
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0)
            return;
        DisarmIdleTimer();
        ClaudeCodeLiveTurns.Unregister(this);
        if (!finished)
        {
            // The meter records a turn once, when it ends: here, everything the stream showed.
            lock (_monitorLock)
                Meter.RecordAbandoned(Monitor.LastModel ?? Model, Monitor.StreamUsage, Process?.Elapsed ?? TimeSpan.Zero, Monitor.ToolCallCount);
        }

        if (Process != null)
            await Process.ShutdownAsync();
        Command.Dispose();
    }

    /// <summary>
    /// The last invocation of the turn failed: the meter has the failure but not the tokens the stream showed (an abandoned turn records them in
    /// <see cref="StopAsync"/>), so they are added here, once, for the whole turn.
    /// </summary>
    public void RecordFailedUsage()
    {
        lock (_monitorLock)
            Meter.RecordFailedUsage(Monitor.LastModel ?? Model, Monitor.StreamUsage, Monitor.ToolCallCount);
    }

    /// <summary>Kills the process tree at once (the host is exiting).</summary>
    internal void KillNow() => Process?.KillNow();
}
