using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace AITaskAgent.ClaudeCode;

/// <summary>
/// One <c>claude</c> process on the interactive transport (<c>--input-format stream-json</c>, stdin open), used by <see cref="ToolMode.InProcess"/> and
/// by any call with hooks. It can outlive the invocation that started it: the live turn of <see cref="ToolMode.InProcess"/> keeps it while the framework
/// runs its tools.
/// </summary>
/// <remarks>
/// <para>
/// With hooks, an <c>initialize</c> that registers them goes first and its answer is awaited (up to <see cref="ClaudeCodeProcessRunner.InitializeTimeout"/>):
/// an error, <c>hooks_applied: false</c> or no answer stop the process before the prompt (<see cref="ProcessOutcome.HooksProblem"/>). That answer carries the
/// account of the subscription: it is consumed here and never reaches the line callback, the stdout kept or a log. Then the prompt goes as a user message
/// line.
/// </para>
/// <para>
/// A reader goes through stdout line by line for the whole life of the process. Control requests go, each on its own task (a slow callback or a
/// <c>tools/call</c> waiting for the framework does not stop the reading), to the hooks (<c>hook_callback</c>) or to the in-process server
/// (<c>mcp_message</c>); their answers are written back one at a time. Every other line goes to the line callback; when it returns true the process tree is
/// killed (<see cref="Aborted"/>). stdin is closed once the turn is over (<c>session_state_changed: idle</c> after a <c>result</c>, or
/// <see cref="ClaudeCodeProcessRunner.ResultIdleGrace"/> after the last <c>result</c>), and the process gets <see cref="ClaudeCodeProcessRunner.ExitGrace"/> to
/// exit before it is killed (the result it printed still stands).
/// </para>
/// <para>
/// <see cref="Changed"/> completes whenever something an owner waits for may have happened (a <c>tools/call</c> signalled with <see cref="Signal"/>, a
/// <c>result</c>, an abort, the end of the process): capture it before checking the state, then await it.
/// </para>
/// </remarks>
internal sealed class ClaudeCodeInteractiveProcess
{
    private readonly Process _process;
    private readonly ClaudeCodeProcessRunner.StdinChannel _stdin;
    private readonly Func<string, bool>? _onLine;
    private readonly ClaudeCodeInProcessServer? _server;
    private readonly ClaudeCodeHookDispatcher? _hooks;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _life = new();
    private readonly List<Task> _pending = [];
    private readonly StringBuilder _stdout = new();
    private readonly Task<string> _stderr;
    private readonly TaskCompletionSource<string?> _initialized = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task _reading = Task.CompletedTask;
    private Task _exited = Task.CompletedTask;
    private int _aborted;
    private int _results;
    private int _killedAfterClose;
    private int _shutDown;
    private volatile bool _resultSeen;

    private ClaudeCodeInteractiveProcess(Process process, Func<string, bool>? onLine, ClaudeCodeInProcessServer? server, ClaudeCodeHookDispatcher? hooks, ILogger logger)
    {
        _process = process;
        _stdin = new ClaudeCodeProcessRunner.StdinChannel(process.StandardInput);
        _onLine = onLine;
        _server = server;
        _hooks = hooks;
        _logger = logger;
        _stderr = ClaudeCodeProcessRunner.ReadToEndAsync(process.StandardError, 256 * 1024, CancellationToken.None);
    }

    /// <summary>The line callback (the monitor) asked to stop, or the in-process server flagged a runaway: the process was killed.</summary>
    public bool Aborted => Volatile.Read(ref _aborted) == 1;

    /// <summary>A <c>result</c> line was printed.</summary>
    public bool ResultSeen => _resultSeen;

    /// <summary>Completes once the process has exited and its stdout has been read to the end.</summary>
    public Task Exited => _exited;

    /// <summary>See the remarks of the class.</summary>
    public Task Changed => Volatile.Read(ref _changed).Task;

    /// <summary>Time since the process started.</summary>
    public TimeSpan Elapsed => _clock.Elapsed;

    /// <summary>
    /// Starts the process, registers the hooks and writes the prompt. Returns the process, or (with hooks) the outcome of a process stopped before the
    /// prompt because the hooks were not registered. Throws <see cref="ProcessStartFailedException"/> when it cannot start and
    /// <see cref="OperationCanceledException"/> when <paramref name="cancellationToken"/> ends while the hooks are being registered (the process is gone then).
    /// </summary>
    public static async Task<(ClaudeCodeInteractiveProcess? Process, ProcessOutcome? Refused)> StartAsync(
        ClaudeCodeCommand command, Func<string, bool>? onLine, ClaudeCodeInProcessServer? server, ClaudeCodeHookDispatcher? hooks, ILogger? logger,
        CancellationToken cancellationToken)
    {
        logger ??= NullLogger.Instance;
        var started = new ClaudeCodeInteractiveProcess(ClaudeCodeProcessRunner.Start(command), onLine, server, hooks, logger);
        started.BeginReading();
        try
        {
            if (hooks != null)
            {
                await started._stdin.WriteLineAsync(hooks.InitializeRequest(ClaudeCodeProcessRunner.InitializeRequestId));
                var waitTimeout = Task.Delay(ClaudeCodeProcessRunner.InitializeTimeout, cancellationToken);
                var first = await Task.WhenAny(started._initialized.Task, started._exited, waitTimeout);
                if (first == waitTimeout)
                    await waitTimeout; // throws when the deadline came
                // A process that died before answering: its exit code and stderr explain why, through the normal outcome.
                var problem = first == started._initialized.Task
                    ? await started._initialized.Task
                    : first == started._exited
                        ? null
                        : $"Claude Code did not answer the initialize that registers the hooks within {ClaudeCodeProcessRunner.InitializeTimeout.TotalSeconds:0} s.";
                if (problem != null)
                {
                    logger.LogWarning("claude-code (hooks): {Problem} The call is stopped before the prompt.", problem);
                    started.Kill();
                    var stderr = await ClaudeCodeProcessRunner.Safe(started._stderr);
                    await started.ShutdownAsync();
                    return (null, new ProcessOutcome(-1, "", stderr, TimedOut: false, started.Elapsed, HooksProblem: problem));
                }

                if (!started._exited.IsCompleted)
                    logger.LogDebug("claude-code (hooks): {Count} hook(s) registered.", hooks.Count);
            }

            await started._stdin.WriteLineAsync(ClaudeCodeInProcessServer.UserMessage(command.StandardInput));
            return (started, null);
        }
        catch
        {
            started.Kill();
            await started.ShutdownAsync();
            throw;
        }
    }

    /// <summary>Wakes whoever awaits <see cref="Changed"/>.</summary>
    public void Signal()
    {
        var previous = Interlocked.Exchange(ref _changed, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        previous.TrySetResult();
    }

    private void BeginReading()
    {
        _reading = Task.Run(async () =>
        {
            try
            {
                while (await _process.StandardOutput.ReadLineAsync() is { } line)
                    OnLine(line);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                // the process is gone
            }
        });

        _exited = Task.Run(async () =>
        {
            try
            {
                await _process.WaitForExitAsync();
            }
            catch (InvalidOperationException)
            {
                // disposed: it is gone
            }

            await ClaudeCodeProcessRunner.Drain(_reading, TimeSpan.FromSeconds(10));
            Signal();
        });
    }

    private void OnLine(string line)
    {
        JObject? parsed = null;
        if (line.Length > 0 && line[0] == '{')
        {
            try
            {
                parsed = JObject.Parse(line);
            }
            catch (JsonReaderException)
            {
                // not a message: it goes to the monitor like any other line
            }
        }

        if (parsed != null && ClaudeCodeInProcessServer.IsControlLine(parsed))
        {
            if (!Aborted)
                Dispatch(parsed);
            return;
        }

        // Never passed on: the answer to the initialize carries the account of the subscription.
        if (parsed?["type"]?.Value<string>() == "control_response")
        {
            OnControlResponse(parsed);
            return;
        }

        lock (_stdout)
        {
            if (_stdout.Length < ClaudeCodeProcessRunner.MaxOutputChars)
                _stdout.Append(line, 0, Math.Min(line.Length, ClaudeCodeProcessRunner.MaxOutputChars - _stdout.Length)).AppendLine();
        }

        if (!Aborted && _onLine != null && _onLine(line))
            Abort();

        switch (parsed?["type"]?.Value<string>())
        {
            case "result":
                _resultSeen = true;
                CloseAfterIdleGrace(Interlocked.Increment(ref _results));
                Signal();
                break;
            case "system" when _resultSeen && parsed["subtype"]?.Value<string>() == "session_state_changed" && parsed["state"]?.Value<string>() == "idle":
                _ = CloseStdinAsync();
                break;
        }
    }

    // One control line to whoever serves it: hook callbacks to the hooks, MCP messages to the in-process server, anything else gets an error.
    private async Task<string?> Route(JObject control, string requestId, CancellationToken token)
    {
        if (control["type"]?.Value<string>() == "control_cancel_request")
        {
            _hooks?.Cancel(requestId);
            return _server == null ? null : await _server.HandleAsync(control, token);
        }

        var request = control["request"] as JObject;
        if (request?["subtype"]?.Value<string>() == "hook_callback")
            return _hooks != null
                ? await _hooks.HandleAsync(requestId, request, token)
                : ClaudeCodeInProcessServer.Error(requestId, "No hooks were registered.");
        return _server != null
            ? await _server.HandleAsync(control, token)
            : ClaudeCodeInProcessServer.Error(requestId, $"Unsupported control request subtype: {request?["subtype"]?.Value<string>() ?? "(none)"}");
    }

    // The answer to a request of this side: only the initialize. Its body (with the account) is read for two fields and dropped.
    private void OnControlResponse(JObject line)
    {
        var response = line["response"] as JObject;
        if (response?["request_id"]?.Value<string>() != ClaudeCodeProcessRunner.InitializeRequestId)
        {
            _logger.LogDebug("claude-code (interactive): an unexpected control_response was ignored.");
            return;
        }

        if (response["subtype"]?.Value<string>() != "success")
            _initialized.TrySetResult($"Claude Code refused the initialize that registers the hooks: {response["error"]?.Value<string>() ?? "no detail"}.");
        else if (response["response"]?["hooks_applied"]?.Type == JTokenType.Boolean && response["response"]!["hooks_applied"]!.Value<bool>() == false)
            _initialized.TrySetResult("Claude Code answered the initialize with hooks_applied: false; the hooks of the call were not registered.");
        else
            _initialized.TrySetResult(null);
    }

    private void Dispatch(JObject control)
    {
        var requestId = control["request_id"]?.Value<string>() ?? "";
        var token = _life.Token;
        var task = Task.Run(async () =>
        {
            string? response;
            try
            {
                response = await Route(control, requestId, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return; // the process is ending: nobody reads the answer
            }
            catch (OperationCanceledException)
            {
                response = ClaudeCodeInProcessServer.Error(requestId, "Cancelled.");
            }
            catch (Exception ex)
            {
                // A malformed request the server could not read: the CLI still waits for an answer, so it gets an error instead of a hang.
                _logger.LogWarning(ex, "claude-code (in process): the control request {RequestId} could not be handled.", requestId);
                response = ClaudeCodeInProcessServer.Error(requestId, "The control request could not be handled.");
            }

            if (response != null)
                await _stdin.WriteLineAsync(response);

            if (_server?.Runaway == true)
                Abort();
        });
        lock (_pending)
        {
            _pending.RemoveAll(t => t.IsCompleted);
            _pending.Add(task);
        }
    }

    private void CloseAfterIdleGrace(int result)
    {
        _ = Task.Delay(ClaudeCodeProcessRunner.ResultIdleGrace, _life.Token).ContinueWith(
            t =>
            {
                if (!t.IsCanceled && Volatile.Read(ref _results) == result)
                {
                    _logger.LogDebug("claude-code (interactive): no idle state {Grace} s after the result; closing stdin.", ClaudeCodeProcessRunner.ResultIdleGrace.TotalSeconds);
                    _ = CloseStdinAsync();
                }
            },
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>The turn is over: stdin is closed and the process gets <see cref="ClaudeCodeProcessRunner.ExitGrace"/> to exit on its own (about a second).</summary>
    private async Task CloseStdinAsync()
    {
        await _stdin.CloseAsync();
        if (await Task.WhenAny(_exited, Task.Delay(ClaudeCodeProcessRunner.ExitGrace)) != _exited && !HasExited())
        {
            Interlocked.Exchange(ref _killedAfterClose, 1);
            _logger.LogWarning("claude-code (interactive): the process did not exit {Grace} s after stdin was closed; killing it.", ClaudeCodeProcessRunner.ExitGrace.TotalSeconds);
            ClaudeCodeProcessRunner.Kill(_process);
        }
    }

    private bool HasExited()
    {
        try
        {
            return _process.HasExited;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    private void Abort()
    {
        if (Interlocked.Exchange(ref _aborted, 1) != 0)
            return;
        Kill();
    }

    /// <summary>Kills the process tree and cancels the control requests still pending (they are not answered). Safe to call more than once.</summary>
    public void Kill()
    {
        ClaudeCodeProcessRunner.Kill(_process);
        try
        {
            _life.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        Signal();
    }

    /// <summary>What the process left, once <see cref="Exited"/> completed. Killed only because it lingered after its result: the result is the answer (exit code 0).</summary>
    public async Task<ProcessOutcome> FinishAsync()
    {
        await _exited;
        int exitCode;
        try
        {
            exitCode = _process.ExitCode;
        }
        catch (InvalidOperationException)
        {
            exitCode = -1;
        }

        if (Volatile.Read(ref _killedAfterClose) == 1 && _resultSeen)
            exitCode = 0;
        return new ProcessOutcome(exitCode, StandardOutput(), await ClaudeCodeProcessRunner.Safe(_stderr), TimedOut: false, Elapsed, Aborted);
    }

    /// <summary>Kills the process and returns the outcome of a call that ran out of time.</summary>
    public async Task<ProcessOutcome> TimedOutAsync()
    {
        Kill();
        var drained = await ClaudeCodeProcessRunner.Drain(_reading, TimeSpan.FromSeconds(5));
        return new ProcessOutcome(-1, drained ? StandardOutput() : "", await ClaudeCodeProcessRunner.Safe(_stderr), TimedOut: true, Elapsed);
    }

    private string StandardOutput()
    {
        lock (_stdout)
            return _stdout.ToString();
    }

    /// <summary>
    /// Nothing outlives the process: it is killed if still running, the control requests still pending are cancelled and awaited (up to
    /// <see cref="ClaudeCodeProcessRunner.ToolDrainTimeout"/>, logged if they do not end), stdin is closed. Runs once.
    /// </summary>
    public async Task ShutdownAsync()
    {
        if (Interlocked.Exchange(ref _shutDown, 1) != 0)
            return;
        Kill();
        await _stdin.CloseAsync();
        Task[] left;
        lock (_pending)
            left = [.. _pending];
        if (left.Length > 0 && !await ClaudeCodeProcessRunner.Drain(Task.WhenAll(left), ClaudeCodeProcessRunner.ToolDrainTimeout))
            _logger.LogWarning("claude-code (interactive): {Count} control request(s) did not end within {Seconds} s of being cancelled.",
                left.Count(t => !t.IsCompleted), ClaudeCodeProcessRunner.ToolDrainTimeout.TotalSeconds);
        await ClaudeCodeProcessRunner.Drain(_exited, TimeSpan.FromSeconds(5));
        _process.Dispose();
    }

    /// <summary>Closes stdin and nothing else (what the end of the host does to the pipe); used by the live probe of a parked process.</summary>
    internal Task CloseInputOnlyAsync() => _stdin.CloseAsync();

    /// <summary>Kills the process tree at once, without waiting (the host is exiting).</summary>
    public void KillNow() => ClaudeCodeProcessRunner.Kill(_process);
}
