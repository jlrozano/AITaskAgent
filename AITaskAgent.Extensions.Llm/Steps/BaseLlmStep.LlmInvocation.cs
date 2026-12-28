using AITaskAgent.Core;
using AITaskAgent.Core.Base;
using AITaskAgent.Core.Hooks;
using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Constants;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Streaming;
using AITaskAgent.LLM.Support;
using AITaskAgent.LLM.Tools.Abstractions;
using AITaskAgent.LLM.Tools.Base;
using AITaskAgent.LLM.Resilience;
using AITaskAgent.Observability.Events;
using AITaskAgent.Resilience;
using Microsoft.Extensions.Logging;
using System.Diagnostics;
using System.Text;

namespace AITaskAgent.LLM.Steps;

public abstract partial class BaseLlmStep
{
    private async Task<LlmResult> InvokeLlmWithToolsAsync(
        LlmRequest request,
        PipelineContext context,
        int toolIteration,
        CancellationToken cancellationToken)
    {
        if (toolIteration >= MaxToolIterations)
        {
            // Typed so it is never taken for a provider outage: SwitchToNextFallback only changes
            // engine on LlmProviderException, so the same tool loop is not replayed against every
            // fallback. A derived step can still recognise it and pick another strategy - the
            // conversation keeps every tool result until the bookmark is restored.
            Logger.LogWarning(
                "Step {StepName} stopped: maximum tool iterations ({Max}) exceeded without a final answer",
                Name, MaxToolIterations);

            return LlmResult.Failure(new ToolIterationLimitExceededException(Name, MaxToolIterations), false);
        }

        var model = GetModel(context);

        if (Logger.IsEnabled(LogLevel.Debug))
        {
            Logger.LogDebug(
                "LLM invoke starting (iteration {Iteration}), model: {Model}, tools available: {ToolCount}",
                toolIteration,
                model,
                request.Tools?.Count ?? 0);
        }

        LlmResult result;
        try
        {
            result = await InvokeProviderObservedAsync(request, context, toolIteration, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // A provider that throws (broken stream...) instead of returning a Failure is still a
            // provider failure: typing it here is what lets SwitchToNextFallback tell it apart from a
            // failure of the step's own logic. A requested cancellation propagates as is. A 4xx other
            // than 408/429 (a bad key, a malformed request) is not transient: sending it again fails again, and neither
            // is a NotSupportedException (a streaming service that cannot send an attachment refuses before any call).
            Logger.LogError(ex, "LLM invocation of step {StepName} threw (iteration {Iteration})", Name, toolIteration);
            var retriable = LlmProviderFailure.IsWorthRetrying(ex);
            return LlmResult.Failure(new LlmProviderException(ex.Message, ex, isRetriable: retriable), retriable);
        }

        var primaryCandidate = result.Candidates.FirstOrDefault();

        if (!result.IsSuccess || primaryCandidate == null)
        {
            if (result.IsSuccess)
            {
                // A successful call that carries no candidate leaves nothing to work with. Log it:
                // otherwise this failure surfaces to the user with no trace of where it came from.
                Logger.LogError(
                    "LLM reported success with no candidates (model: {Model}, iteration: {Iteration}, "
                    + "tokens: {Tokens}). Check the provider response logged by the LLM service.",
                    model,
                    toolIteration,
                    result.TokensUsed);

                return LlmResult.Failure(new Exception("No response from LLM"), true);
            }
            return result;
        }

        // The response's tags have run (InvokeLlmAsync processes them for both transports): one of
        // them may have asked for input. The loop stops here, before its tool calls, if any.
        if (TryTakeSuspension(context, SuspendPoint.AfterResponse))
        {
            return result;
        }

        if (primaryCandidate.ToolCalls == null || primaryCandidate.ToolCalls.Count == 0)
        {
            if (Logger.IsEnabled(LogLevel.Debug))
            {
                Logger.LogDebug(
                    "LLM returned final response (no tool calls), tokens: {Tokens}",
                    result.TokensUsed);
            }

            return result;
        }

        // Canonicalize the response (duplicate tool calls removed) before it is written to the conversation.
        primaryCandidate = CanonicalizeToolCallsResponse(primaryCandidate);

        var toolCalls = primaryCandidate.ToolCalls!;

        if (Logger.IsEnabled(LogLevel.Trace))
        {
            // What the model wrote in this turn besides the calls: its text between tool calls and its reasoning.
            Logger.LogTrace(
                "Step {StepName} iteration {Iteration} model turn (finish: {FinishReason}, reasoning tokens: {ReasoningTokens})\n" +
                "[Content]: {Content}\n[Reasoning]: {Reasoning}\n[ToolCalls]: {ToolCalls}",
                Name,
                toolIteration + 1,
                primaryCandidate.RawFinishReason ?? primaryCandidate.FinishReason?.ToString(),
                result.ReasoningTokens,
                primaryCandidate.Content,
                primaryCandidate.Reasoning,
                string.Join(", ", toolCalls.Select(c => $"{c.Name}({c.Arguments})")));
        }

        if (IsStuckRepeatingToolCalls(GetState(context), toolCalls, out var stuckMessage))
        {
            // The turn's content (which may carry the references of tags that already ran) is kept as the answer.
            return StopWithMessage(result, primaryCandidate, stuckMessage, keepContent: true);
        }

        if (Logger.IsEnabled(LogLevel.Information))
        {
            if (result.ReasoningTokens is { } turnReasoningTokens)
            {
                Logger.LogInformation(
                    "LLM requested {ToolCount} canonical tool calls (iteration {Iteration}, reasoning tokens: {ReasoningTokens})",
                    toolCalls.Count,
                    toolIteration + 1,
                    turnReasoningTokens);
            }
            else
            {
                Logger.LogInformation(
                    "LLM requested {ToolCount} canonical tool calls (iteration {Iteration})",
                    toolCalls.Count,
                    toolIteration + 1);
            }
        }
        if (Logger.IsEnabled(LogLevel.Debug))
        {
            Logger.LogDebug(
                "Tool calls (iteration {Iteration}): {ToolNames}",
                toolIteration + 1,
                string.Join(", ", toolCalls.Select(c => c.Name)));
        }

        // The text goes in with the tool calls. It carries the references of any tag that already
        // ran this turn, so the model can see in its own history that the action is done - dropping
        // it (the old behaviour) is what let the model repeat a write it had already performed.
        GetState(context).Conversation?.AddAssistantMessageWithToolCalls(toolCalls, primaryCandidate.Content);

        var stopRequested = await ExecuteToolCallsAsync(
            Name,
            toolCalls,
            TurnTools(GetState(context)),
            context,
            cancellationToken);

        // A tool of the batch asked for input: the calls and their results are in the conversation,
        // and the answer will follow them as a user message when the run resumes. Before the stop
        // request below, so a tool that does both suspends rather than ending the turn.
        if (TryTakeSuspension(context, SuspendPoint.AfterToolCalls))
        {
            return result;
        }

        if (stopRequested is { } stop)
        {
            // A tool asked to end the loop. This turn's text is already in the conversation with its calls, so the
            // final answer is the tool's message rather than a second copy of it.
            // An expected stop (a question that ends the turn) is routine; only an unexpected one is a warning.
            Logger.Log(stop.Expected ? LogLevel.Debug : LogLevel.Warning,
                "Step {StepName} stopped: a tool asked to end the tool loop ({Reason})", Name, stop.Message);
            return StopWithMessage(result, primaryCandidate, stop.Message, keepContent: false);
        }

        // Recursively invoke LLM after tool results are added to conversation.
        // We accumulate tokens and cost across iterations to provide an accurate total in the final result.
        var nextResult = await InvokeLlmWithToolsAsync(
            request,
            context,
            toolIteration + 1,
            cancellationToken);

        // A failure of a later iteration (the iteration limit included) keeps the usage of the iterations before it:
        // onToolLimit sums it with its final answer, and returning nextResult as it came lost it.
        return WithUsageOf(result, nextResult);
    }

    /// <summary>
    /// <paramref name="later"/> (its candidates, model, error) with the usage of <paramref name="earlier"/> added to its
    /// own. The cost stays null only when neither result has one: 0 would read as a free call, not as a model without a price.
    /// </summary>
    private static LlmResult WithUsageOf(LlmResult earlier, LlmResult later)
    {
        static int? Sum(int? a, int? b) => a is null && b is null ? null : (a ?? 0) + (b ?? 0);
        decimal? cost = earlier.CostUsd is null && later.CostUsd is null ? null : (earlier.CostUsd ?? 0) + (later.CostUsd ?? 0);

        if (!later.IsSuccess)
        {
            return new LlmResult
            {
                Error = later.Error,
                IsRetriable = later.IsRetriable,
                Candidates = later.Candidates,
                TokensUsed = Sum(earlier.TokensUsed, later.TokensUsed),
                PromptTokens = Sum(earlier.PromptTokens, later.PromptTokens),
                CompletionTokens = Sum(earlier.CompletionTokens, later.CompletionTokens),
                ReasoningTokens = Sum(earlier.ReasoningTokens, later.ReasoningTokens),
                CachedPromptTokens = Sum(earlier.CachedPromptTokens, later.CachedPromptTokens),
                CostUsd = cost,
                Model = later.Model ?? earlier.Model,
                NativeResponse = later.NativeResponse
            };
        }

        return LlmResult.Success(
            later.Candidates,
            tokensUsed: (earlier.TokensUsed ?? 0) + (later.TokensUsed ?? 0),
            promptTokens: (earlier.PromptTokens ?? 0) + (later.PromptTokens ?? 0),
            completionTokens: (earlier.CompletionTokens ?? 0) + (later.CompletionTokens ?? 0),
            costUsd: cost,
            model: later.Model,
            nativeResponse: later.NativeResponse,
            reasoningTokens: Sum(earlier.ReasoningTokens, later.ReasoningTokens),
            cachedPromptTokens: Sum(earlier.CachedPromptTokens, later.CachedPromptTokens));
    }

    // InvocationState.TagsExecutedInLastResponse: tag names executed while processing the most recent LLM
    // response, whichever channel carried them. Reset on every call to InvokeLlmAsync and read right after by
    // ExecuteToolCallsAsync, which runs before the next invocation. Like the repeat detector's window, it lives in the
    // per-invocation state and not in a field: the same step object serves concurrent runs.

    /// <summary>Iterations remembered by the repeat detector.</summary>
    private const int ToolCallWindowSize = 10;

    /// <summary>Iterations of the window in which the same read-only call may appear before the step is cut.</summary>
    private const int ReadOnlyRepeatLimit = 3;

    /// <summary>Forgets the previous turn's tool calls; called at the start of every turn.</summary>
    private static void ResetToolCallRepeatTracking(InvocationState state)
    {
        state.ToolCallWindow.Clear();
        state.ToolCallProgressWindow.Clear();
        state.ConsecutiveIdenticalToolCalls = 0;
    }

    /// <summary>
    /// Detects a model looping on the same tool calls.
    ///
    /// MaxToolIterations already bounds the loop, but waiting for it wastes several round-trips and
    /// tells the model nothing. Two rules cut it as soon as it is clear no progress is being made:
    /// - A read-only call whose key shows up in 3 or more of the last 10 iterations (this one
    ///   included), consecutive or not: it catches cycles (A,B,A,B,A) that comparing each iteration
    ///   with the previous one cannot see. Re-reading a file twice can be legitimate exploration; a
    ///   third time inside the window is not.
    ///   A turn whose response executed a tag (a note, a file write...) is progress: only occurrences
    ///   from the last such turn on count, and a progress turn never counts as a repetition itself.
    ///   Re-reading after writing a note is the designed behaviour of protocols that discard what was read.
    ///   A handler implementing <see cref="ITagProgressAware"/> can declare a run as adding nothing new (the same note
    ///   written again): that run is not progress and the repetition count keeps running.
    /// - Calls that modify stay strict: the same set repeated on consecutive iterations is cut on the
    ///   2nd repetition, since repeating a write with identical arguments cannot be exploration.
    /// </summary>
    private bool IsStuckRepeatingToolCalls(InvocationState state, List<ToolCall> toolCalls, out string message)
    {
        message = "";
        var window = state.ToolCallWindow;

        var keys = toolCalls.Select(LlmHelpers.NormalizeToolCallKey).ToHashSet();

        var identicalToPrevious = window.Count > 0 && keys.SetEquals(window.Last());
        state.ConsecutiveIdenticalToolCalls = identicalToPrevious ? state.ConsecutiveIdenticalToolCalls + 1 : 0;

        // Window as it was before this iteration; the current one counts as one more occurrence.
        var previous = window.ToList();
        var previousProgress = state.ToolCallProgressWindow.ToList();
        var progressNow = state.ProgressTagsInLastResponse.Count > 0;
        window.Enqueue(keys);
        state.ToolCallProgressWindow.Enqueue(progressNow);
        while (window.Count > ToolCallWindowSize)
        {
            window.Dequeue();
            state.ToolCallProgressWindow.Dequeue();
        }

        var isReadOnly = (ToolCall call) =>
            TurnTools(state).FirstOrDefault(t => t.Name.Equals(call.Name, StringComparison.OrdinalIgnoreCase))?.IsReadOnly == true;

        var windowStart = Math.Max(0, previous.Count - (ToolCallWindowSize - 1));
        // Occurrences only count from the last turn with progress; if this very turn made progress, none do.
        windowStart = Math.Max(windowStart, Math.Max(0, previousProgress.LastIndexOf(true)));
        var occurrences = (ToolCall call) =>
        {
            if (progressNow) return 1;
            var key = LlmHelpers.NormalizeToolCallKey(call);
            return 1 + previous.Skip(windowStart).Count(iteration => iteration.Contains(key));
        };
        var repeatedReadOnly = toolCalls
            .Where(isReadOnly)
            .Where(call => occurrences(call) >= ReadOnlyRepeatLimit)
            .ToList();

        var mutatingRepeat = identicalToPrevious
            && state.ConsecutiveIdenticalToolCalls > 1
            && !toolCalls.All(isReadOnly);

        if (repeatedReadOnly.Count == 0 && !mutatingRepeat)
        {
            if (identicalToPrevious && Logger.IsEnabled(LogLevel.Debug))
            {
                Logger.LogDebug(
                    "Step {StepName} repeated the same tool calls ({Count} consecutive)",
                    Name, state.ConsecutiveIdenticalToolCalls);
            }
            return false;
        }

        var culprits = mutatingRepeat ? toolCalls : repeatedReadOnly;
        var names = string.Join(", ", culprits.Select(c => c.Name).Distinct());
        var times = mutatingRepeat
            ? state.ConsecutiveIdenticalToolCalls + 1
            : culprits.Max(occurrences);

        Logger.LogWarning(
            "Step {StepName} stopped: tool calls [{Tools}] repeated {Count} times without progress",
            Name, names, times);

        message =
            $"Execution stopped: [{names}] was called {times} times " +
            (mutatingRepeat ? "in a row " : $"within the last {ToolCallWindowSize} iterations ") +
            "with identical arguments and no progress. Answer with the information you already have.";

        return true;
    }

    /// <summary>
    /// Turns a tool-calling response into a final one carrying <paramref name="message"/>, so the
    /// model learns why it was cut off instead of the step failing opaquely. With
    /// <paramref name="keepContent"/>, a turn that wrote text keeps it as the answer (the message
    /// only fills an empty one). Either way the candidate is marked with
    /// <see cref="LlmResponse.ToolLoopStopMessage"/>, so a derived step can tell the cut from an
    /// answer the model chose to give.
    /// </summary>
    private static LlmResult StopWithMessage(LlmResult result, LlmResponse candidate, string message, bool keepContent)
    {
        var stopped = candidate with
        {
            Content = keepContent && !string.IsNullOrWhiteSpace(candidate.Content) ? candidate.Content : message,
            ToolCalls = null,
            FinishReason = FinishReason.Stop,
            ToolLoopStopMessage = message
        };

        return LlmResult.Success(
            [stopped],
            tokensUsed: result.TokensUsed,
            promptTokens: result.PromptTokens,
            completionTokens: result.CompletionTokens,
            costUsd: result.CostUsd,
            model: result.Model,
            nativeResponse: result.NativeResponse,
            reasoningTokens: result.ReasoningTokens,
            cachedPromptTokens: result.CachedPromptTokens);
    }

    /// <summary>
    /// <c>onToolLimit</c>: when the tool loop ended without an answer (the iteration limit, a repeat cut or a tool
    /// asking to stop) and the hook decides on a final answer, adds its prompt as a user message and calls the model
    /// once more with <c>tool_choice: none</c> (tool definitions stay, so the cached prefix does). This runs inside
    /// the same attempt: the invocation's bookmark and <c>state.Message</c> are untouched, so <c>FinalizeAsync</c>
    /// still rewinds the tool traffic and the final-answer prompt and writes the canonical user/assistant pair of
    /// the original turn - which is what keeps a stateful (shared-conversation) step correct. No fallback
    /// machinery is involved. Without the hook nothing changes.
    /// </summary>
    private async Task<LlmResult> HandleToolLimitAsync(LlmResult llmResult, InvocationState state, PipelineContext context, CancellationToken cancellationToken)
    {
        if (LlmHooks?.OnToolLimit is not { } hook || state.Conversation == null || state.Request == null)
        {
            return llmResult;
        }

        ToolLimitReason reason;
        string message;
        if (!llmResult.IsSuccess && llmResult.Error is ToolIterationLimitExceededException limit)
        {
            reason = ToolLimitReason.IterationLimit;
            message = limit.Message;
        }
        else if (llmResult.IsSuccess && llmResult.Candidates.FirstOrDefault()?.ToolLoopStopMessage is { } stopMessage)
        {
            reason = ToolLimitReason.LoopCut;
            message = stopMessage;
        }
        else
        {
            return llmResult;
        }

        ToolLimitDecision decision = await HookDispatch.InvokeAsync(
            nameof(LlmStepHooks.OnToolLimit), Name, hook, new ToolLimitArgs(this, context, reason, message, MaxToolIterations));
        if (decision?.FinalAnswerPrompt is not { } prompt)
        {
            return llmResult;
        }

        Logger.LogWarning("Step {StepName}: tool loop ended ({Reason}); asking the model for a final answer without tools", Name, reason);

        state.Conversation.AddUserMessage(prompt);

        // tool_choice goes on the copy (its options are a clone, see LlmInferenceSettings' copy constructor): set on
        // state.Request, it stayed there and every later attempt of this invocation (a retry after a rejected
        // answer) went out unable to call tools.
        LlmRequest finalRequest = state.Request.Copy();
        finalRequest.Options["tool_choice"] = "none";

        LlmResult final;
        try
        {
            final = await InvokeProviderObservedAsync(finalRequest, context, iteration: null, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Same treatment as a throwing provider in the tool loop: a typed provider failure, so the fallback
            // chain and the retry flag see it, instead of an exception escaping the step.
            Logger.LogError(ex, "LLM invocation of step {StepName} threw in the final-answer turn", Name);
            var retriable = LlmProviderFailure.IsWorthRetrying(ex);
            return LlmResult.Failure(new LlmProviderException(ex.Message, ex, isRetriable: retriable), retriable);
        }

        if (!final.IsSuccess || final.Candidates.FirstOrDefault() is not { } candidate)
        {
            return final;
        }

        if (candidate.ToolCalls is { Count: > 0 })
        {
            // A provider that ignores tool_choice: the calls cannot be run now, the text is what is left.
            Logger.LogWarning("Step {StepName}: the model called tools in the final-answer turn; the calls are dropped", Name);
            candidate = candidate with { ToolCalls = null };
            final = LlmResult.Success([candidate], final.TokensUsed, final.PromptTokens, final.CompletionTokens, final.CostUsd,
                final.Model, final.NativeResponse, final.ReasoningTokens, final.CachedPromptTokens);
        }

        // The tool loop's usage still counts, whether it was cut or hit the iteration limit (whose failure now
        // carries the usage of its iterations): sum it with the final answer's.
        return WithUsageOf(llmResult, final);
    }

    private List<ToolCall> DeduplicateToolCalls(List<ToolCall> toolCalls)
    {
        Dictionary<string, ToolCall> uniqueCalls = [];

        foreach (var toolCall in toolCalls)
        {
            var key = LlmHelpers.NormalizeToolCallKey(toolCall);
            if (!uniqueCalls.ContainsKey(key))
            {
                uniqueCalls[key] = toolCall;
            }
        }

        if (uniqueCalls.Count < toolCalls.Count)
        {
            if (Logger.IsEnabled(LogLevel.Warning))
            {
                Logger.LogWarning("Deduplicated {Removed} duplicate tool calls from batch of {Total}",
                    toolCalls.Count - uniqueCalls.Count, toolCalls.Count);
            }
        }

        return [.. uniqueCalls.Values];
    }

    /// <summary>
    /// Runs the batch; returns the message of the first tool that asked to end the loop, if any, and whether the stop was
    /// expected (every tool that asked marked it <see cref="ToolLoopStopRequestedException.IsExpected"/>).
    /// </summary>
    private async Task<(string Message, bool Expected)?> ExecuteToolCallsAsync(
        string stepName,
        List<ToolCall> toolCalls,
        IList<ITool>? availableTools,
        PipelineContext context,
        CancellationToken cancellationToken)
    {
        var conversation = GetState(context).Conversation;

        if (availableTools == null || availableTools.Count == 0)
        {
            if (Logger.IsEnabled(LogLevel.Warning))
            {
                Logger.LogWarning("No tools available, cannot execute tool calls");
            }

            foreach (var toolCall in toolCalls)
            {
                conversation?.AddToolMessage(toolCall.Id, "Error: No tools available");
            }

            return null;
        }

        (string Message, bool Expected)? stopRequested = null;

        foreach (var toolCall in toolCalls)
        {
            var tool = availableTools.FirstOrDefault(t => t.Name.Equals(toolCall.Name, StringComparison.OrdinalIgnoreCase));

            if (tool == null)
            {
                var errorMessage = DescribeMissingTool(GetState(context), toolCall.Name);
                conversation?.AddToolMessage(toolCall.Id, errorMessage);
                continue;
            }

            try
            {
                var result = await ToolInvoker.InvokeAsync(
                    tool,
                    toolCall.Arguments,
                    context,
                    stepName,
                    Logger,
                    cancellationToken);

                conversation?.AddToolMessage(toolCall.Id, result ?? string.Empty);
            }
            catch (ToolLoopStopRequestedException ex)
            {
                // Its message is the tool's result, so every call keeps its answer; the loop ends after the batch.
                conversation?.AddToolMessage(toolCall.Id, ex.Message);
                // An unexpected stop in the batch makes the whole stop unexpected, so its warning is not lost.
                stopRequested = stopRequested is { } first
                    ? (first.Message, first.Expected && ex.IsExpected)
                    : (ex.Message, ex.IsExpected);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // A requested cancellation is not a tool failure: it propagates (the rest of the batch does not run, and the
                // step is finalized as cancelled, which rewinds the turn). A tool's own limit is a TimeoutException and stays here.
                // An LlmTool logs its own failure once (with or without stack, by kind); only the others are logged here.
                if (!ex.Data.Contains(LlmTool.FailureLoggedDataKey) && Logger.IsEnabled(LogLevel.Error))
                {
                    Logger.LogError(ex, "Tool {ToolName} execution failed", toolCall.Name);
                }
                conversation?.AddToolMessage(toolCall.Id, $"Error executing tool: {ex.Message}");
            }
        }

        return stopRequested;
    }

    /// <summary>
    /// <see cref="InvokeProviderAsync"/> with the telemetry of one provider call: the <c>LLM.Invoke</c> span, which covers
    /// this call only (the tools and the next iterations are its siblings, not its children), the LLM metrics and one summary
    /// line. <paramref name="iteration"/> is null for the final answer asked without tools after a tool limit.
    /// </summary>
    private async Task<LlmResult> InvokeProviderObservedAsync(
        LlmRequest request,
        PipelineContext context,
        int? iteration,
        CancellationToken cancellationToken)
    {
        var model = GetModel(context);
        var llmServiceName = GetLlmService(context)?.Name;
        var fallback = GetState(context).FallbackIndex;

        using var activity = Telemetry.StartActivity("LLM.Invoke", ActivityKind.Client);
        if (activity != null)
        {
            activity.SetTag(AITaskAgentConstants.TelemetryTags.StepName, Name);
            activity.SetTag(AITaskAgentConstants.TelemetryTags.CorrelationId, context.CorrelationId);
            activity.SetTag(AITaskAgentConstants.TelemetryTags.ConversationId, request.Conversation.ConversationId);
            activity.SetTag(AITaskAgentConstants.TelemetryTags.LlmModel, model);
            activity.SetTag(AITaskAgentConstants.TelemetryTags.LlmProvider, llmServiceName);
            activity.SetTag("llm.iteration", iteration);
            activity.SetTag("llm.final_answer", iteration == null ? true : null);
            activity.SetTag("llm.has_tools", request.Tools?.Count > 0);
            activity.SetTag("llm.fallback_index", fallback > 0 ? fallback : null);
            if (Telemetry.WantsContent(activity))
            {
                Telemetry.SetContent(activity, "llm.system_prompt", request.SystemPrompt);
                Telemetry.SetContent(activity, "llm.messages", RenderMessages(request), keepEnd: true);
            }
        }

        var stopwatch = Stopwatch.StartNew();
        LlmResult result;
        try
        {
            result = await InvokeProviderAsync(request, context, cancellationToken);
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested)
            {
                activity?.SetTag("llm.cancelled", true);
            }
            else
            {
                Telemetry.SetError(activity, ex);
            }

            throw;
        }

        stopwatch.Stop();
        var circuitOpen = IsCircuitRejection(result);

        if (activity != null)
        {
            activity.SetTag(AITaskAgentConstants.TelemetryTags.TokensUsed, result.TokensUsed);
            activity.SetTag("llm.prompt_tokens", result.PromptTokens);
            activity.SetTag("llm.completion_tokens", result.CompletionTokens);
            activity.SetTag("llm.cached_prompt_tokens", result.CachedPromptTokens);
            activity.SetTag("llm.reasoning_tokens", result.ReasoningTokens);
            activity.SetTag("llm.cost_usd", (double?)result.CostUsd);
            activity.SetTag("llm.finish_reason", result.FinishReason);
            activity.SetTag("llm.circuit_open", circuitOpen ? true : null);
            if (!result.IsSuccess)
            {
                Telemetry.SetError(activity, result.Error);
            }
            else if (Telemetry.WantsContent(activity))
            {
                Telemetry.SetContent(activity, "llm.content", result.Content);
                Telemetry.SetContent(activity, "llm.tool_calls",
                    result.ToolCalls is { Count: > 0 } calls ? string.Join("\n", calls.Select(c => $"{c.Name}({c.Arguments})")) : null);
            }
        }

        // An open circuit did not call the provider: it is not an LLM request, so neither llm.requests nor
        // llm.duration counts it (it carries no tokens or cost either, so the context figures stay as they were).
        if (!circuitOpen)
        {
            if (Metrics.Enabled)
            {
                Metrics.LlmDuration.Record(
                    stopwatch.Elapsed.TotalMilliseconds,
                    new KeyValuePair<string, object?>(AITaskAgentConstants.TelemetryTags.LlmModel, model),
                    new KeyValuePair<string, object?>(AITaskAgentConstants.TelemetryTags.LlmProvider, llmServiceName));
            }

            UpdateContextMetrics(context, result);
        }

        if (result.IsSuccess && Logger.IsEnabled(LogLevel.Information))
        {
            Logger.LogInformation(
                "LLM call of step {StepName}: {Model} ({Provider}) in {DurationMs:0} ms, tokens {PromptTokens} in / {CompletionTokens} out, cost {CostUsd} USD, finish reason {FinishReason}",
                Name, model, llmServiceName, stopwatch.Elapsed.TotalMilliseconds, result.PromptTokens, result.CompletionTokens, result.CostUsd, result.FinishReason);
        }

        return result;
    }

    /// <summary>The messages a request sends, one after another with their role (the system prompt apart).</summary>
    private static string RenderMessages(LlmRequest request) =>
        string.Join("\n---\n", request.Conversation
            .GetMessagesForRequest(maxTokens: request.SlidingWindowMaxTokens, useSlidingWindow: request.UseSlidingWindow)
            .Select(m => $"[{m.Role}]: {m.Content}"));

    /// <summary>
    /// <see cref="InvokeLlmAsync"/> behind the circuit breaker of the current provider
    /// (<see cref="LlmCircuitBreakerRegistry"/>, resolved from <see cref="PipelineContext.ServiceProvider"/>; without it
    /// the provider is called as is). An open circuit does not call the provider: it returns a non-retriable
    /// <see cref="LlmProviderException"/> wrapping <see cref="CircuitBreakerOpenException"/>, so SwitchToNextFallback
    /// moves to the next provider at once. What reaches this point has already been through the provider's own
    /// retries; a requested cancellation, a 4xx other than 408/429 and a request the service refused to build
    /// (<see cref="NotSupportedException"/>) are neither counted nor reset the count. A success resets it.
    /// </summary>
    private async Task<LlmResult> InvokeProviderAsync(
        LlmRequest request,
        PipelineContext context,
        CancellationToken cancellationToken)
    {
        var breaker = GetCircuitBreaker(context);
        if (breaker != null && !breaker.AllowRequest())
        {
            var provider = GetProvider(context);
            var message =
                $"Circuit breaker for LLM provider '{provider.Name ?? provider.Service.Name}' is open after "
                + $"{breaker.FailureThreshold} consecutive failures; the provider is not called for "
                + $"{breaker.OpenDuration.TotalSeconds:0.#} s after it opened.";
            Logger.LogWarning("Step {StepName}: {Message}", Name, message);
            return LlmResult.Failure(new LlmProviderException(message, new CircuitBreakerOpenException(message), isRetriable: false), false);
        }

        LlmResult result;
        try
        {
            result = await InvokeLlmAsync(request, context, Name, cancellationToken);
        }
        catch (Exception ex) when (breaker != null && (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested))
        {
            if (LlmProviderFailure.CountsForCircuit(ex))
            {
                breaker.RecordFailure(ex);
            }
            throw;
        }

        if (breaker != null)
        {
            if (result.IsSuccess)
            {
                breaker.RecordSuccess();
            }
            else if (LlmProviderFailure.CountsForCircuit(result.Error))
            {
                breaker.RecordFailure(result.Error);
            }
        }

        return result;
    }

    /// <summary>
    /// The result given to a call of a tool the step does not have. A tag called as a tool gets its instructions
    /// again (or, when its tag already ran in this response, the news that the action is done).
    /// </summary>
    private string DescribeMissingTool(InvocationState state, string toolName)
    {
        // A model calling a tag as if it were a tool isn't a normal recoverable tool
        // failure (wrong path, missing file) - it ignored the instructions already sitting
        // in its own system prompt (see EnrichSystemPromptWithTags). A generic
        // "not found" doesn't fix that: it doesn't point back at those instructions, so nothing
        // changes and the model repeats the exact same broken call. Restating the tag's own
        // GetInstructions() verbatim - not a paraphrase - gives it the exact usage spec again,
        // right when it is needed, instead of trusting it to go re-read a system prompt that
        // may be several turns and tool results back by now.
        var matchingTag = TagHandlers?.FirstOrDefault(
            h => h.TagName.Equals(toolName, StringComparison.OrdinalIgnoreCase));

        if (matchingTag != null && state.TagsExecutedInLastResponse.Contains(toolName))
        {
            // The model wrote the tag AND called it as a tool in the same response, so the
            // action already happened. Restating GetInstructions() here would tell it to
            // write the tag "now" - which it just did - and those contradictory
            // instructions are what kept the loop alive: it cannot comply with both, so it
            // retried the call until the repeat detector killed the step.
            Logger.LogInformation(
                "Model called '{ToolName}' as a tool, but its tag already ran in this response - "
                + "told it the action is done instead of restating the instructions.",
                toolName);

            return
                $"'{toolName}' already ran: you wrote the tag in this same response and " +
                "the action completed - its result is recorded in your message above. Do not " +
                "call it as a tool and do not write the tag again. Just tell the user what " +
                "you did.";
        }

        if (matchingTag != null)
        {
            Logger.LogWarning(
                "Model called '{ToolName}' as a tool - it is a registered tag. Restated its instructions.",
                toolName);

            return
                $"Error: '{toolName}' is not a callable tool. It is a tag documented in your " +
                "own system prompt, under \"IN-TEXT ACTION TAGS (NOT TOOLS)\" - check it. " +
                "Here are its instructions again:\n\n" +
                matchingTag.GetInstructions() +
                "\n\nWrite the tag directly in your response text now, with the actual content " +
                "inside it - do not call it as a function.";
        }

        Logger.LogError("Tool '{ToolName}' not found in registry", toolName);
        return $"Error: Tool '{toolName}' not found";
    }

    /// <summary>True for the failure <see cref="InvokeProviderAsync"/> returns when the circuit is open and the provider was not called.</summary>
    private static bool IsCircuitRejection(LlmResult result) =>
        !result.IsSuccess && result.Error is LlmProviderException { InnerException: CircuitBreakerOpenException };

    private CircuitBreaker? GetCircuitBreaker(PipelineContext context) =>
        (context.ServiceProvider.GetService(typeof(LlmCircuitBreakerRegistry)) as LlmCircuitBreakerRegistry)
            ?.GetBreaker(GetProvider(context));

    private async Task<LlmResult> InvokeLlmAsync(
        LlmRequest request,
        PipelineContext context,
        string stepName,
        CancellationToken cancellationToken)
    {
        // Scoped to this single response: ExecuteToolCallsAsync reads it right after this method
        // returns, before the next invocation clears it again.
        GetState(context).TagsExecutedInLastResponse.Clear();
        GetState(context).ProgressTagsInLastResponse.Clear();

        var llmService = GetLlmService(context);
        var model = GetModel(context);
        var provider = GetProvider(context);

        if (Logger.IsEnabled(LogLevel.Trace))
        {
            var promptLog = $"[System]: {(string.IsNullOrEmpty(request.SystemPrompt) ? "<Empty>" : request.SystemPrompt)}\n---\n{RenderMessages(request)}";

            if (request.Tools?.Count > 0)
            {
                var toolsLog = string.Join(", ", request.Tools.Select(t => t.Name));
                promptLog += $"\n---\n[Tools]: {toolsLog}";
            }

            Logger.LogTrace("[LLM] Step {StepName} Request:\n{Prompts}", stepName, promptLog);
        }

        LlmResult result;
        if (!request.UseStreaming)
        {
            // Direct invocation without internal fallback loop.
            // The RetryMiddleware handles validation-based retries for structural/semantic failures and step errors without exceptions.
            result = await llmService.InvokeAsync(request, cancellationToken);

            // A batch response is the streaming case with one chunk per channel: the same scanner
            // runs over the reasoning and then the content, so tags behave identically whichever
            // transport and whichever channel carried them. Tag handling must not depend on
            // FinalizeAsync, which only RetryMiddleware calls - a step invoked directly (bypassing
            // IPipeline, as several samples do) would otherwise never get its tags processed at all.
            //
            // Only the primary candidate is scanned: it is the one the step goes on to use, and a
            // tag is an action with side effects - running the alternatives' tags too would write
            // n versions of the same file and let the last one win.
            if (result.IsSuccess && TagHandlers?.Count > 0 && result.Candidates.Count > 0)
            {
                var candidate = result.Candidates[0];
                var scanner = new StreamingTagParser(TagHandlers, Logger) { StepName = Name };

                string? purgedReasoning = null;
                if (!string.IsNullOrEmpty(candidate.Reasoning))
                {
                    purgedReasoning = await scanner.ProcessChunkAsync(candidate.Reasoning, context, cancellationToken)
                        + await scanner.FlushAsync(context, cancellationToken);
                }

                // A tag cannot span channels, hence the flush above; whatever ran while scanning
                // the reasoning is referenced from the content, which is what gets persisted - the
                // reasoning itself never is.
                var reasoningReferences = scanner.CompletedTagReferences.ToList();

                var purgedContent = string.IsNullOrEmpty(candidate.Content)
                    ? string.Empty
                    : await scanner.ProcessChunkAsync(candidate.Content, context, cancellationToken);
                purgedContent += await scanner.FlushAsync(context, cancellationToken);
                purgedContent = AppendReferences(purgedContent, reasoningReferences);

                GetState(context).TagsExecutedInLastResponse.UnionWith(scanner.ExecutedTags);
                GetState(context).ProgressTagsInLastResponse.UnionWith(scanner.ProgressTags);

                var processedCandidates = new List<LlmResponse>(result.Candidates)
                {
                    [0] = candidate with
                    {
                        Content = purgedContent,
                        Reasoning = purgedReasoning ?? candidate.Reasoning
                    }
                };

                result = LlmResult.Success(
                    processedCandidates,
                    tokensUsed: result.TokensUsed,
                    promptTokens: result.PromptTokens,
                    completionTokens: result.CompletionTokens,
                    costUsd: result.CostUsd,
                    model: result.Model,
                    nativeResponse: result.NativeResponse,
                    reasoningTokens: result.ReasoningTokens,
                    cachedPromptTokens: result.CachedPromptTokens);
            }
        }
        else
        {
            // Accumulators per choice index to support multiple candidates (n > 1)
            Dictionary<int, StringBuilder> contentBuilders = [];
            Dictionary<int, StringBuilder> reasoningBuilders = [];
            Dictionary<int, Dictionary<int, (string? Id, string? Name, StringBuilder Args, NativeObject? Native)>> choiceToolCallBuilders = [];
            Dictionary<int, FinishReason> finishReasons = [];
            Dictionary<int, string?> rawFinishReasons = [];
            var totalTokens = 0;
            int? promptTokens = null;
            int? completionTokens = null;
            int? reasoningTokens = null;
            int? cachedPromptTokens = null;

            // The scanner's state machine spans chunks, and only the primary choice (index 0) gets
            // one: it is the choice the step goes on to use, and a tag is an action with side
            // effects that the discarded alternatives must not trigger. Every delta of that choice
            // goes through it in arrival order, reasoning or not - a tag is a tag wherever the model
            // wrote it. While a tag is open nothing is emitted; its placeholder is emitted where the
            // tag closed. Other choices' text passes through untouched.
            Dictionary<int, StreamingTagParser> tagScanners = [];
            Dictionary<int, bool> lastChannelWasThinking = [];
            Dictionary<int, List<string>> reasoningReferences = [];
            var handlers = TagHandlers ?? [];

            StreamingTagParser? ScannerFor(int idx)
            {
                if (idx != 0 || handlers.Count == 0)
                {
                    return null;
                }

                if (!tagScanners.TryGetValue(idx, out var scanner))
                {
                    tagScanners[idx] = scanner = new StreamingTagParser(handlers, Logger) { StepName = Name };
                }
                return scanner;
            }

            // Emits purged text and files it under the channel it came from.
            async Task EmitPurgedAsync(int idx, string text, bool isThinking)
            {
                if (string.IsNullOrEmpty(text)) return;

                (isThinking ? reasoningBuilders[idx] : contentBuilders[idx]).Append(text);

                await context.SendEventAsync(new LlmResponseEvent
                {
                    StepName = stepName,
                    StepPath = context.CurrentStepPath,
                    Content = text,
                    FinishReason = FinishReason.Streaming,
                    IsThinking = isThinking,
                    ChoiceIndex = idx,
                    CorrelationId = context.CorrelationId
                }, cancellationToken);
            }

            await foreach (var chunk in llmService.InvokeStreamingAsync(request, cancellationToken))
            {
                var choiceIdx = chunk.ChoiceIndex;

                // Ensure builders exist for this choice
                if (!contentBuilders.ContainsKey(choiceIdx)) contentBuilders[choiceIdx] = new StringBuilder();
                if (!reasoningBuilders.ContainsKey(choiceIdx)) reasoningBuilders[choiceIdx] = new StringBuilder();
                if (!choiceToolCallBuilders.ContainsKey(choiceIdx)) choiceToolCallBuilders[choiceIdx] = [];
                if (!reasoningReferences.ContainsKey(choiceIdx)) reasoningReferences[choiceIdx] = [];

                if (!string.IsNullOrEmpty(chunk.Delta))
                {
                    var scanner = ScannerFor(choiceIdx);

                    if (scanner == null)
                    {
                        await EmitPurgedAsync(choiceIdx, chunk.Delta, chunk.IsThinking);
                    }
                    else
                    {
                        // A tag cannot span channels: when the stream switches between reasoning and
                        // content, whatever is still open was never a tag and goes out as plain text.
                        if (lastChannelWasThinking.TryGetValue(choiceIdx, out var previousWasThinking)
                            && previousWasThinking != chunk.IsThinking)
                        {
                            await EmitPurgedAsync(choiceIdx, await scanner.FlushAsync(context, cancellationToken), previousWasThinking);
                        }
                        lastChannelWasThinking[choiceIdx] = chunk.IsThinking;

                        var referencesBefore = scanner.CompletedTagReferences.Count;
                        var purged = await scanner.ProcessChunkAsync(chunk.Delta, context, cancellationToken);
                        await EmitPurgedAsync(choiceIdx, purged, chunk.IsThinking);

                        // References produced while scanning reasoning get appended to the content at
                        // the end: the reasoning is not persisted, the record of the action must be.
                        if (chunk.IsThinking)
                        {
                            for (var i = referencesBefore; i < scanner.CompletedTagReferences.Count; i++)
                            {
                                reasoningReferences[choiceIdx].Add(scanner.CompletedTagReferences[i]);
                            }
                        }
                    }
                }

                if (chunk.ToolCallUpdates != null)
                {
                    var toolBuilders = choiceToolCallBuilders[choiceIdx];
                    foreach (var update in chunk.ToolCallUpdates)
                    {
                        if (!toolBuilders.TryGetValue(update.Index, out var builder))
                        {
                            builder = (null, null, new StringBuilder(), null);
                        }

                        if (update.ToolCallId != null) builder.Id = update.ToolCallId;
                        if (update.FunctionName != null) builder.Name = update.FunctionName;
                        if (update.FunctionArgumentsUpdate != null) builder.Args.Append(update.FunctionArgumentsUpdate);
                        if (update.Native != null) builder.Native = update.Native;

                        toolBuilders[update.Index] = builder;
                    }
                }

                if (chunk.IsComplete)
                {
                    if (chunk.FinishReason.HasValue) finishReasons[choiceIdx] = chunk.FinishReason.Value;
                    if (chunk.RawFinishReason != null) rawFinishReasons[choiceIdx] = chunk.RawFinishReason;

                    if (chunk.TokensUsed.HasValue)
                    {
                        totalTokens = chunk.TokensUsed.Value;
                    }
                }

                // The usage block (with the prompt/completion split) may come in the finish_reason
                // chunk or in a separate final chunk (Ollama). Always capture it.
                if (chunk.PromptTokens.HasValue) promptTokens = chunk.PromptTokens.Value;
                if (chunk.CompletionTokens.HasValue) completionTokens = chunk.CompletionTokens.Value;
                if (chunk.ReasoningTokens.HasValue) reasoningTokens = chunk.ReasoningTokens.Value;
                if (chunk.CachedPromptTokens.HasValue) cachedPromptTokens = chunk.CachedPromptTokens.Value;
            }

            // End of stream: a tag still open was never a tag - its text goes out as plain text on
            // the channel it was on, and no handler runs (nothing was opened, so nothing leaks).
            foreach (var (choiceIdx, scanner) in tagScanners)
            {
                var wasThinking = lastChannelWasThinking.GetValueOrDefault(choiceIdx, false);
                await EmitPurgedAsync(choiceIdx, await scanner.FlushAsync(context, cancellationToken), wasThinking);
                GetState(context).TagsExecutedInLastResponse.UnionWith(scanner.ExecutedTags);
                GetState(context).ProgressTagsInLastResponse.UnionWith(scanner.ProgressTags);
            }

            // Finalize all candidates
            List<LlmResponse> candidates = [];
            foreach (var choiceIdx in contentBuilders.Keys.OrderBy(k => k))
            {
                var content = AppendReferences(
                    contentBuilders[choiceIdx].ToString(),
                    reasoningReferences.GetValueOrDefault(choiceIdx) ?? []);
                var reasoning = reasoningBuilders[choiceIdx].Length > 0 ? reasoningBuilders[choiceIdx].ToString() : null;

                var fReason = finishReasons.GetValueOrDefault(choiceIdx, FinishReason.Stop);
                var rawFReason = rawFinishReasons.GetValueOrDefault(choiceIdx);

                List<ToolCall> toolCalls = [];
                if (choiceToolCallBuilders.TryGetValue(choiceIdx, out var toolBuilders))
                {
                    foreach (var kvp in toolBuilders.OrderBy(k => k.Key))
                    {
                        (var id, var toolName, var args, var native) = kvp.Value;
                        if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(toolName))
                        {
                            toolCalls.Add(new ToolCall
                            {
                                Id = id,
                                Name = toolName,
                                Arguments = args?.ToString() ?? string.Empty,
                                Native = native
                            });
                        }
                    }
                }

                candidates.Add(new LlmResponse
                {
                    Index = choiceIdx,
                    Content = content,
                    Reasoning = reasoning,
                    ToolCalls = toolCalls,
                    FinishReason = fReason,
                    RawFinishReason = rawFReason
                });
            }

            // If no candidates were streamed but it was "successful", something is wrong, but we handle it
            if (candidates.Count == 0)
            {
                candidates.Add(new LlmResponse { Index = 0, Content = string.Empty });
            }

            var primaryCandidate = candidates[0];
            var finalReason = primaryCandidate.FinishReason ?? FinishReason.Other;
            var streamedCost = PriceOf(provider, model, model, promptTokens, completionTokens, cachedPromptTokens);

            await context.SendEventAsync(new LlmResponseEvent
            {
                StepName = stepName,
                StepPath = context.CurrentStepPath,
                Content = string.Empty,
                ToolCalls = primaryCandidate.ToolCalls,
                FinishReason = finalReason,
                RawFinishReason = primaryCandidate.RawFinishReason,
                ChoiceIndex = primaryCandidate.Index,
                TokensUsed = totalTokens,
                PromptTokens = promptTokens,
                CompletionTokens = completionTokens,
                CachedPromptTokens = cachedPromptTokens,
                CostUsd = streamedCost,
                Model = model,
                Provider = llmService?.Name,
                CorrelationId = context.CorrelationId
            }, cancellationToken);

            result = LlmResult.Success(
                candidates,
                tokensUsed: totalTokens,
                promptTokens: promptTokens,
                completionTokens: completionTokens,
                costUsd: streamedCost,
                model: model,
                reasoningTokens: reasoningTokens,
                cachedPromptTokens: cachedPromptTokens);
        }

        // Services report tokens but not cost: they never see the provider's model catalogue.
        // Filling it here covers every provider at once and keeps LlmProvider.Models - which
        // declares the per-million prices - from being configuration nobody reads.
        if (result.CostUsd is null && result.IsSuccess)
        {
            result.CostUsd = PriceOf(provider, result.Model, model, result.PromptTokens, result.CompletionTokens, result.CachedPromptTokens);
        }

        // ── Post-assembly normalization ──

        foreach (var candidate in result.Candidates)
        {
            if (candidate == null) continue;

            if (Logger.IsEnabled(LogLevel.Trace))
            {
                var toolsInfo = "";
                if (candidate.ToolCalls != null && candidate.ToolCalls.Count > 0)
                {
                    var calls = candidate.ToolCalls.Select(tc => $"{tc.Name}({tc.Arguments})");
                    toolsInfo = $"\n[ToolCalls]: {string.Join(", ", calls)}";
                }

                Logger.LogTrace("[LLM] Step {StepName} Final Response:\n{Content}{ToolsInfo}\n[Finish: {FinishReason}, Tokens: {Tokens}]",
                    stepName, candidate.Content, toolsInfo, candidate.FinishReason, result.TokensUsed);
            }

            if (!request.UseStreaming)
            {
                var reason = candidate.FinishReason ?? FinishReason.Other;
                var rawReason = candidate.RawFinishReason;

                if (reason == FinishReason.Other)
                {
                    if (Logger.IsEnabled(LogLevel.Warning))
                    {
                        Logger.LogWarning("Unknown LLM finish reason: {RawReason}", rawReason);
                    }
                }

                // Send thinking event first if present
                if (!string.IsNullOrEmpty(candidate.Reasoning))
                {
                    await context.SendEventAsync(new LlmResponseEvent
                    {
                        StepName = stepName,
                        StepPath = context.CurrentStepPath,
                        Content = candidate.Reasoning,
                        IsThinking = true,
                        ChoiceIndex = candidate.Index,
                        FinishReason = FinishReason.Streaming, // Indicates more is coming
                        CorrelationId = context.CorrelationId
                    }, cancellationToken);
                }

                // The primary choice always gets its final event, even when empty: it carries the call's usage, and an
                // empty answer (a reasoning model that spends MaxTokens thinking) is precisely the one that costs most.
                var isPrimary = ReferenceEquals(candidate, result.Candidates[0]);
                if (isPrimary || !string.IsNullOrEmpty(candidate.Content) || (candidate.ToolCalls != null && candidate.ToolCalls.Count > 0))
                {
                    await context.SendEventAsync(new LlmResponseEvent
                    {
                        StepName = stepName,
                        StepPath = context.CurrentStepPath,
                        Content = candidate.Content ?? string.Empty,
                        ToolCalls = candidate.ToolCalls,
                        FinishReason = reason,
                        RawFinishReason = rawReason,
                        ChoiceIndex = candidate.Index,
                        TokensUsed = result.TokensUsed ?? 0,
                        PromptTokens = isPrimary ? result.PromptTokens : null,
                        CompletionTokens = isPrimary ? result.CompletionTokens : null,
                        CachedPromptTokens = isPrimary ? result.CachedPromptTokens : null,
                        CostUsd = isPrimary ? result.CostUsd : null,
                        Model = model,
                        Provider = llmService?.Name,
                        CorrelationId = context.CorrelationId
                    }, cancellationToken);
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Cost of one call. The price is looked up by the model the service says answered and, if that one has none, by
    /// the model that was requested: Azure answers with the versioned model name (<c>gpt-4.1-mini-2025-04-14</c>) while
    /// the catalogue, like the role, names the deployment.
    /// </summary>
    private static decimal? PriceOf(Configuration.LlmProvider provider, string? responseModel, string requestedModel, int? promptTokens, int? completionTokens, int? cachedPromptTokens) =>
        provider.CalculateCost(responseModel ?? requestedModel, promptTokens, completionTokens, cachedPromptTokens)
        ?? (responseModel != null && !string.Equals(responseModel, requestedModel, StringComparison.OrdinalIgnoreCase)
            ? provider.CalculateCost(requestedModel, promptTokens, completionTokens, cachedPromptTokens)
            : null);

    /// <summary>
    /// Appends to <paramref name="content"/> the references of tags that ran while scanning the
    /// reasoning. The reasoning itself is shown to the user but never persisted; the record of an
    /// action it carried must survive in the content, or the model cannot see in its own history
    /// that the action is done.
    /// </summary>
    /// <param name="content">Purged response content.</param>
    /// <param name="reasoningReferences">Placeholders produced by tags found in the reasoning.</param>
    private static string AppendReferences(string content, IReadOnlyList<string> reasoningReferences)
    {
        var references = string.Join("\n", reasoningReferences.Where(r => !string.IsNullOrEmpty(r)));

        if (references.Length == 0)
        {
            return content;
        }

        return string.IsNullOrEmpty(content) ? references : $"{content}\n{references}";
    }

    private LlmResponse CanonicalizeToolCallsResponse(LlmResponse response)
    {
        if (response.ToolCalls == null || response.ToolCalls.Count <= 1)
        {
            return response;
        }

        var uniqueToolCalls = DeduplicateToolCalls(response.ToolCalls);

        return uniqueToolCalls.Count == response.ToolCalls.Count ? response : CloneResponseWithToolCalls(response, uniqueToolCalls);
    }

    private static LlmResponse CloneResponseWithToolCalls(
    LlmResponse response,
    List<ToolCall>? toolCalls)
    {
        return new LlmResponse
        {
            Index = response.Index,
            Content = response.Content,
            Reasoning = response.Reasoning,
            FinishReason = response.FinishReason,
            RawFinishReason = response.RawFinishReason,
            ToolCalls = toolCalls
        };
    }

}
