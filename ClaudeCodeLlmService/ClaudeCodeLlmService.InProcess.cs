using AITaskAgent.LLM.Constants;
using AITaskAgent.LLM.Models;
using Microsoft.Extensions.Logging;

namespace AITaskAgent.ClaudeCode;

/// <summary>
/// <see cref="ToolMode.InProcess"/>: one Claude Code process per turn of the framework's tool loop. The first invocation starts it and reads until the model
/// calls framework tools (returned as <see cref="LlmResponse.ToolCalls"/>, the process left waiting) or until its <c>result</c>; each later invocation of
/// the same conversation hands the results the framework produced to that process and reads again.
/// </summary>
public partial class ClaudeCodeLlmService
{
    /// <summary>
    /// Key of <c>ConversationContext.Metadata</c> where <see cref="ToolMode.InProcess"/> leaves the live turn of the conversation (a string: the metadata is
    /// persisted). It is there only while a process waits for the results of the calls it returned.
    /// </summary>
    public const string LiveTurnMetadataKey = "claude-code.live-turn";

    /// <summary>
    /// The framework allows no more tool calls: the request has no tools, or it asks for none (<c>tool_choice: none</c>, what the step's loop sets for the
    /// final answer after its iteration limit or a cut of the loop).
    /// </summary>
    private static bool NoMoreTools(LlmRequest request) =>
        request.Tools is not { Count: > 0 }
        || string.Equals(request.Options.GetValue("tool_choice", StringComparison.OrdinalIgnoreCase)?.ToString(), "none", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The invocation carries the key of a live turn: when the conversation continues it (see <see cref="ClaudeCodeLiveTurn.Plan"/>) the results are
    /// delivered and the turn is read again; otherwise the turn is stopped, a warning says why, and null lets the invocation start a new call with the
    /// conversation as it is (resuming the session by conversation if it has a valid state, else with the whole history as a transcript).
    /// </summary>
    private async Task<LlmResult?> TryContinueTurnAsync(
        string key, ClaudeCodeSettings settings, ClaudeCodePrompt.Built built, LlmRequest request, ClaudeCodeStreamSink? sink, CancellationToken cancellationToken)
    {
        request.Conversation.Metadata.Remove(LiveTurnMetadataKey);
        if (ClaudeCodeLiveTurns.Take(key) is not { } turn)
        {
            _logger.LogWarning(
                "claude-code (in process): the live turn {Key} of the conversation no longer exists (its process ended, it was abandoned or idle too long, or the host restarted); a new call starts with the conversation as it is.",
                key);
            return null;
        }

        var noMoreTools = NoMoreTools(request);
        var reason = "its process ended while it waited";
        var plan = turn.IsAlive ? turn.Plan(request.Conversation, noMoreTools, out reason) : null;
        if (plan == null)
        {
            _logger.LogWarning(
                "claude-code (in process): the live turn {Key} cannot go on ({Reason}); its process is stopped and a new call starts with the conversation as it is.",
                key, reason);
            await turn.StopAsync();
            return null;
        }

        turn.Invocations++;
        try
        {
            if (turn.Gate.QuotaBlock() is { } blocked)
            {
                await turn.StopAsync();
                return blocked;
            }

            using (await turn.Gate.EnterAsync(cancellationToken))
            {
                if (turn.Gate.QuotaBlock() is { } blockedNow)
                {
                    await turn.StopAsync();
                    return blockedNow;
                }

                if (noMoreTools && _logger.IsEnabled(LogLevel.Information))
                    _logger.LogInformation("claude-code (in process): the framework allows no more tool calls; the turn {Key} refuses the next ones and waits for the final answer.", key);
                // The process runs with the settings of the invocation that started it: it streams only if that one did.
                turn.AttachStream(turn.Settings.PartialMessages ? sink : null,
                    StreamPlan(turn.Settings, turn.HasAttachments, tagsWithTools: false, refusing: noMoreTools || turn.Server.Refusal != null));
                turn.Deliver(plan, refuse: noMoreTools);
                var pause = await turn.WaitAsync(settings.Timeout, cancellationToken);
                return await AfterPauseAsync(turn, pause, settings, built, request);
            }
        }
        catch
        {
            await turn.StopAsync();
            throw;
        }
    }

    /// <summary>The first invocation of a turn: session decision (as in <see cref="ToolMode.Native"/>), then the attempts of <c>RetryMaxAttempts</c>.</summary>
    private async Task<LlmResult> StartTurnAsync(
        ClaudeCodeSettings settings, ClaudeCodePrompt.Built built, LlmRequest request, ClaudeCodeStreamSink? sink, CancellationToken cancellationToken)
    {
        string? lockedId = null;
        try
        {
            ClaudeCodeSessionRun? session = null;
            if (settings.Session == SessionMode.Conversation && built.Turns != null)
            {
                SweepOldSessions(settings);
                if (ClaudeCodeSessionState.Parse(request.Conversation.Metadata.GetValueOrDefault(SessionMetadataKey)) is { } known)
                {
                    await EnterSessionAsync(known.Id, cancellationToken);
                    lockedId = known.Id;
                }

                var state = ClaudeCodeSessionState.Parse(request.Conversation.Metadata.GetValueOrDefault(SessionMetadataKey));
                session = ClaudeCodeSessionRun.Decide(state, built, tags: false, _logger);
            }

            var gate = _gates.For(GateKey(settings.CliPath), settings.MaxConcurrentRequests);
            var delay = settings.RetryInitialDelay;
            for (var attempt = 1; ; attempt++)
            {
                if (gate.QuotaBlock() is { } blocked)
                    return blocked;

                LlmResult result;
                using (await gate.EnterAsync(cancellationToken))
                {
                    result = gate.QuotaBlock() ?? await StartAttemptAsync(settings, built, request, gate, session, sink, cancellationToken);
                }

                // Nothing was returned to the framework yet when a start fails, so a retry is safe (unless streamed text already reached it); a timeout
                // is not retried (see RunWithRetriesAsync).
                if (result.IsSuccess || !result.IsRetriable || attempt >= settings.RetryMaxAttempts
                    || result.Error?.Data["ClaudeCodeErrorKind"] as string == nameof(ClaudeCodeErrorKind.Timeout)
                    || sink is { HasEmittedContent: true })
                    return result;

                _logger.LogWarning("claude-code attempt {Attempt}/{Max} failed for model {Model}, retrying in {Delay} ms: {Reason}",
                    attempt, settings.RetryMaxAttempts, request.Model, (int)delay.TotalMilliseconds, result.Error?.Message);
                await Task.Delay(delay, cancellationToken);
                delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, settings.RetryMaxDelay.TotalMilliseconds));
            }
        }
        finally
        {
            if (lockedId != null)
                ExitSession(lockedId);
        }
    }

    private async Task<LlmResult> StartAttemptAsync(
        ClaudeCodeSettings settings, ClaudeCodePrompt.Built built, LlmRequest request, ClaudeCodeGate gate, ClaudeCodeSessionRun? session, ClaudeCodeStreamSink? sink,
        CancellationToken cancellationToken)
    {
        if (TryBuild(settings, built, request, session?.Id, resume: session?.Resumed ?? false, out var failure, session?.Resumed == true ? session.Prompt : null,
                session?.Resumed == true ? session.SentTurns : null) is not { } command)
            return failure!;

        var hooks = HookDispatcher(request);
        if (_logger.IsEnabled(LogLevel.Information))
            _logger.LogInformation(
                "Invoking claude-code model {Model} (in process): prompt {PromptChars} chars, system {SystemChars} chars, framework tools {FrameworkTools} ({Server}), built-in tools [{Tools}], mcp [{Mcp}], hooks {Hooks}, commands {Commands}, isolation {Isolation}, max turns {MaxTurns}, prompt cache {PromptCache}, session {Session}",
                settings.Model, (session?.Resumed == true ? session.Prompt : built.Prompt).Length, built.System.Length, request.Tools!.Count, settings.InProcessServerName,
                string.Join(",", settings.Tools), string.Join(",", settings.McpServers.Keys), hooks?.Count ?? 0, settings.AllowedCommands.Count, settings.EffectiveIsolationFor(built.Attachments != null),
                settings.MaxTurns > 0 ? settings.MaxTurns.ToString(System.Globalization.CultureInfo.InvariantCulture) : "no cap", command.PromptCacheApplied,
                session == null ? "none" : $"{(session.Resumed ? "resumed" : "new")} {session.Id} ({session.Sent} messages sent)");
        if (settings.TracePrompt && _logger.IsEnabled(LogLevel.Trace))
            _logger.LogTrace("claude-code prompt:\n[system]: {System}\n---\n{Prompt}", built.System, session?.Resumed == true ? session.Prompt : built.Prompt);

        var observer = request.Conversation?.Metadata.GetValueOrDefault(ClaudeCodeActivity.ObserverKey) as IClaudeCodeActivityObserver;
        var monitorLock = new Lock();
        var monitor = new ClaudeCodeStreamMonitor(settings, observer);
        var server = new ClaudeCodeInProcessServer(settings.InProcessServerName, [.. request.Tools!], _logger, settings.InProcessMaxResultSizeChars)
        {
            Refusal = NoMoreTools(request) ? ClaudeCodeLiveTurn.RefusalText : null
        };
        var turn = new ClaudeCodeLiveTurn(command, settings, monitor, monitorLock, server, hooks, gate, Meter, _logger, request.Model)
        {
            Session = session, Invocations = 1, HasAttachments = built.Attachments != null
        };
        turn.AttachStream(sink, StreamPlan(settings, turn.HasAttachments, tagsWithTools: false, refusing: server.Refusal != null));
        ClaudeCodeLiveTurns.Register(turn);
        try
        {
            using var startDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (settings.Timeout is { } limit)
                startDeadline.CancelAfter(limit);
            ClaudeCodeInteractiveProcess? process;
            ProcessOutcome? refused;
            try
            {
                (process, refused) = await ClaudeCodeInteractiveProcess.StartAsync(
                    command, line =>
                    {
                        lock (monitorLock)
                            return monitor.OnLine(line);
                    },
                    server, hooks, _logger, startDeadline.Token);
            }
            catch (ProcessStartFailedException ex)
            {
                Meter.RecordFailure(TimeSpan.Zero);
                await turn.StopAsync(finished: true);
                return Fail(ClaudeCodeErrorKind.StartFailed, ex.Message, retriable: false, ex);
            }
            catch (OperationCanceledException) when (startDeadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                await turn.StopAsync(finished: true);
                return Interpret(new ProcessOutcome(-1, "", "", TimedOut: true, TimeSpan.Zero), monitor, settings, request, gate, session, session?.Resumed ?? false, turn);
            }

            if (refused != null)
            {
                await turn.StopAsync(finished: true);
                return Interpret(refused, monitor, settings, request, gate, session, session?.Resumed ?? false, turn);
            }

            turn.Process = process;
            var pause = await turn.WaitAsync(settings.Timeout, cancellationToken);

            // Not a retry of RetryMaxAttempts: the call never reached the model.
            if (session is { Resumed: true } && pause.Outcome is { Aborted: false, TimedOut: false } stopped && SessionIsMissing(stopped, monitor))
            {
                _logger.LogWarning("claude-code: the session {SessionId} of the conversation does not exist (deleted, or saved on another machine); starting a new one with the whole history.", session.Id);
                await turn.StopAsync(finished: true);
                session.RestartAsNew();
                return await StartAttemptAsync(settings, built, request, gate, session, sink, cancellationToken);
            }

            return await AfterPauseAsync(turn, pause, settings, built, request);
        }
        catch
        {
            await turn.StopAsync();
            throw;
        }
    }

    /// <summary>
    /// What an invocation returns from its pause: the framework calls (the turn is parked and its key left in the conversation; the tokens are those of the
    /// assistant messages read in this part, the cost is the turn's and comes with the last part, so it is 0 here), or the end of the process (the final
    /// answer, with what the <c>result</c> adds to the tokens already reported and the cost of the whole turn; the session state is written).
    /// </summary>
    private async Task<LlmResult> AfterPauseAsync(ClaudeCodeLiveTurn turn, ClaudeCodeTurnPause pause, ClaudeCodeSettings settings, ClaudeCodePrompt.Built built, LlmRequest request)
    {
        // This invocation streams no more: what the process prints until the next one reads it is not its caller's.
        turn.AttachStream(null, null);
        var session = turn.Session;
        if (pause.Calls is { } calls)
        {
            var usage = turn.TakeStreamUsage();
            var text = turn.TakeText();
            if (session != null)
            {
                // The session holds the turn in progress: no later call may resume it until the turn ends and writes its state.
                request.Conversation.Metadata.Remove(SessionMetadataKey);
                RecordSession(turn.Settings, session.Id);
            }

            turn.MessagesAtPause = request.Conversation.History.Messages.Count;
            request.Conversation.Metadata[LiveTurnMetadataKey] = ClaudeCodeLiveTurns.Park(turn, settings.InProcessIdleTimeout);
            if (_logger.IsEnabled(LogLevel.Information))
                _logger.LogInformation(
                    "claude-code (in process): {Count} framework tool call(s) returned to the framework ({Names}); the turn {Key} waits for the result(s) (invocation {Invocation}, prompt tokens {Prompt}, output {Output}, list cost 0 USD in this part: the turn's comes with its last invocation; tool calls so far [{Tools}]).",
                    calls.Count, string.Join(", ", calls.Select(c => c.Name)), turn.Key, turn.Invocations, usage.Prompt, usage.Output, turn.ToolSummary());
            return LlmResult.Success(
                [new LlmResponse
                {
                    Content = text,
                    ToolCalls = [.. calls.Select(c => c.ToToolCall())],
                    FinishReason = FinishReason.ToolCalls,
                    RawFinishReason = "tool_use"
                }],
                tokensUsed: usage.Total,
                promptTokens: usage.Prompt,
                completionTokens: usage.Output,
                costUsd: 0m,
                model: turn.Monitor.LastModel ?? request.Model,
                cachedPromptTokens: usage.CacheRead);
        }

        var outcome = pause.Outcome!;
        if (turn.Monitor.ObserverFailure is { } observerFailure)
            _logger.LogWarning("claude-code: the activity observer threw and was dropped for this call: {Failure}", observerFailure);
        if (turn.Hooks != null)
            _logger.LogInformation("claude-code (hooks): {Calls} hook callback(s) answered ({Failures} with no opinion after a failure or a time-out).",
                turn.Hooks.Calls, turn.Hooks.Failures);
        _logger.LogInformation("claude-code (in process): the turn {Key} ended after {Invocations} invocation(s): {Calls} framework call(s) returned, {Refused} refused.",
            turn.Key, turn.Invocations, turn.Server.Calls, turn.Server.Refused);

        var result = Interpret(outcome, turn.Monitor, turn.Settings, request, turn.Gate, session, session?.Resumed ?? false, turn);
        if (!result.IsSuccess)
            turn.RecordFailedUsage();
        await turn.StopAsync(finished: true);
        if (session != null)
        {
            if (result.IsSuccess)
            {
                session.AdvanceTo(built);
                request.Conversation.Metadata[SessionMetadataKey] = session.NextState().Serialize();
            }

            // Also after a failure: the call may have left the file of a new session nobody will resume, which only the sweep can delete.
            RecordSession(turn.Settings, session.Id);
        }

        return result;
    }
}
