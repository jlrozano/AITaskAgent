using AITaskAgent.Configuration;
using AITaskAgent.Core;
using AITaskAgent.Core.Base;
using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Tools.Abstractions;
using AITaskAgent.Observability;
using AITaskAgent.Observability.Events;
using AITaskAgent.Support.Template;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Diagnostics;

namespace AITaskAgent.LLM.Tools.Base;

/// <summary>
/// Abstract base class for LLM tools with built-in observability.
/// Uses Template Method pattern - ExecuteAsync controls flow, InternalExecuteAsync is your logic.
/// </summary>
public abstract class LlmTool : ITool, IDisplayable
{
    /// <summary>Key of the call's raw JSON arguments in the <c>AdditionalData</c> of the tool events.</summary>
    public const string ParametersDataKey = "parameters";

    /// <summary>Key of the tool's textual result in the <c>AdditionalData</c> of a successful <see cref="ToolCompletedEvent"/>.</summary>
    public const string ResultDataKey = "result";

    /// <summary>
    /// Key of <see cref="Exception.Data"/> set on a failure this class already logged, so the tool loop that catches it
    /// (through any decorator) does not log it a second time.
    /// </summary>
    internal const string FailureLoggedDataKey = "aitask.tool.failureLogged";

    /// <summary>Gets the unique name of the tool.</summary>
    public abstract string Name { get; }

    /// <summary>Gets the description of what the tool does.</summary>
    public abstract string Description { get; }

    /// <summary>
    /// Optional behavioral guidelines for the LLM on when/how to use this tool.
    /// Override in derived classes to provide proactive usage hints.
    /// </summary>
    public virtual string? UsageGuidelines => null;

    /// <inheritdoc/>
    public virtual bool IsReadOnly => false;

    /// <summary>
    /// Template of the text this tool wants shown in <c>ToolStartedEvent.Display</c>, rendered with the call's
    /// <c>args</c>, the <c>context</c> and the event's <c>data</c>; null (the default) means no text, unless the
    /// host's <c>IDisplayTextProvider</c> supplies one by name. See <c>DisplayTextRenderer</c>.
    /// </summary>
    public virtual string? DisplayStart { get; set; }

    /// <summary>
    /// Template of the text this tool wants shown in <c>ToolCompletedEvent.Display</c>; besides the start model it
    /// can use <c>result</c>, <c>success</c>, <c>error</c> and <c>durationMs</c>.
    /// </summary>
    public virtual string? DisplayEnd { get; set; }

    /// <summary>
    /// Limit of one call to this tool. Null (the default) takes <c>AITaskAgent:Timeouts:DefaultToolTimeout</c>
    /// (<see cref="TimeoutOptions.DefaultToolTimeout"/>, read from <c>PipelineContext.ServiceProvider</c>; no limit
    /// when it is not registered); <see cref="Timeout.InfiniteTimeSpan"/>, zero or a negative value means no limit
    /// for this tool. When the limit fires, the token passed to <see cref="InternalExecuteAsync"/> is cancelled and the
    /// call fails with a <see cref="TimeoutException"/>, which the step's tool loop returns to the model as the call's
    /// error; the step itself is not cancelled. A tool that does not observe its token is not cut.
    /// </summary>
    public virtual TimeSpan? ExecutionTimeout { get; set; }

    /// <summary>Gets the JSON schema for the tool parameters.</summary>
    protected abstract BinaryData ParametersSchema { get; }

    /// <summary>
    /// The text that replaces a result of this tool in the conversation once the turn that consumed it has ended, when the
    /// step keeps the tool traffic summarized (<see cref="AITaskAgent.Configuration.ToolResultRetention.Summarize"/>). It runs
    /// without an LLM; the model saw the complete result inside the turn. Override it to say what matters of a result
    /// (ids, counts, the state read) in a line. The default, <see cref="DefaultResultSummary"/>, gives the tool's name,
    /// the arguments (bounded), the size and the start of the result.
    /// </summary>
    /// <param name="argumentsJson">The arguments of the call, as the model sent them.</param>
    /// <param name="result">The result the model received (an error text included).</param>
    public virtual string SummarizeResult(string argumentsJson, string result) => DefaultResultSummary(Name, argumentsJson, result);

    /// <summary>
    /// The default summary of a tool result: <c>name(arguments) → N chars: start…</c>, with the arguments and the start bounded
    /// and their whitespace collapsed. Also used for tools that implement <see cref="ITool"/> without deriving from this class.
    /// </summary>
    public static string DefaultResultSummary(string toolName, string? argumentsJson, string? result, int maxArguments = 200, int maxStart = 200)
    {
        string args = Collapse(argumentsJson ?? string.Empty);
        string text = result ?? string.Empty;
        string start = Collapse(text);
        return "[tool result summarized] " + toolName + "(" + Bound(args, maxArguments) + ") → " + text.Length + " chars"
            + (start.Length == 0 ? "" : ": " + Bound(start, maxStart));

        static string Collapse(string s) => string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        static string Bound(string s, int max) => max <= 0 ? string.Empty : s.Length <= max ? s : s[..max] + "…";
    }

    /// <summary>The limit that applies to this call, or null for none.</summary>
    private TimeSpan? ResolveTimeout(PipelineContext context)
    {
        var limit = ExecutionTimeout
            ?? (context.ServiceProvider.GetService(typeof(IOptions<AITaskAgentOptions>)) as IOptions<AITaskAgentOptions>)
                ?.Value.Timeouts.DefaultToolTimeout;

        // CancelAfter accepts up to int.MaxValue milliseconds (about 24.8 days); anything longer is no limit in practice.
        return limit is { } value && value > TimeSpan.Zero && value.TotalMilliseconds <= int.MaxValue ? value : null;
    }

    /// <summary>
    /// Gets the provider-agnostic tool definition.
    /// </summary>
    public virtual ToolDefinition GetDefinition()
    {
        return new ToolDefinition
        {
            Name = Name,
            Description = Description,
            ParametersJsonSchema = ParametersSchema.ToString()
        };
    }

    /// <summary>
    /// Executes the tool with observability (traces, metrics, events).
    /// This is the Template Method - controls the flow and calls hooks.
    /// </summary>
    public async Task<string> ExecuteAsync(
        string argumentsJson,
        PipelineContext context,
        string stepName,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        Stopwatch stopwatch = Stopwatch.StartNew();

        using Activity? activity = Telemetry.StartActivity(
            $"Tool.{Name}",
            ActivityKind.Internal);
        activity?.SetTag(AITaskAgentConstants.TelemetryTags.ToolName, Name);
        activity?.SetTag(AITaskAgentConstants.TelemetryTags.StepName, stepName);
        activity?.SetTag(AITaskAgentConstants.TelemetryTags.CorrelationId, context.CorrelationId);

        // Hook: Derived classes add specific tags
        EnrichActivityBefore(activity, argumentsJson, context);

        // The arguments and, on success, the result travel under AdditionalData "parameters" and "result", the same keys
        // McpToolWrapper uses, so a UI can show what a call received and returned. The event holds a reference to strings
        // that exist anyway (the call's arguments and the tool message); consumers truncate before storing or sending.
        ToolStartedEvent startedEvent = new()
        {
            StepName = stepName,
            StepPath = context.CurrentStepPath,
            ToolName = Name,
            CorrelationId = context.CorrelationId,
            AdditionalData = new() { [ParametersDataKey] = argumentsJson }
        };
        // Hook: Derived classes enrich started event
        ToolStartedEvent enrichedStartedEvent = EnrichStartedEvent(startedEvent, argumentsJson, context);
        if (!enrichedStartedEvent.SuppressFromUser && enrichedStartedEvent.Display is null)
        {
            enrichedStartedEvent = enrichedStartedEvent with
            {
                Display = DisplayTextRenderer.ToolStart(
                    this, Name, argumentsJson, context,
                    enrichedStartedEvent.AdditionalData?.ToDictionary(kv => kv.Key, kv => (object?)kv.Value))
            };
        }

        await context.SendEventAsync(enrichedStartedEvent, cancellationToken);

        logger.LogDebug("Tool {ToolName} executing with arguments length: {Length}",
            Name, argumentsJson.Length);

        var result = string.Empty;
        string? errorMessage = null;
        var success = true;

        // The call's own limit, linked to the caller's token: when it fires only this call ends.
        var timeout = ResolveTimeout(context);
        using var timeoutCts = timeout.HasValue ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken) : null;
        timeoutCts?.CancelAfter(timeout!.Value);

        try
        {
            result = await InternalExecuteAsync(argumentsJson, context, logger, timeoutCts?.Token ?? cancellationToken);

            stopwatch.Stop();
            activity?.SetStatus(ActivityStatusCode.Ok);

            // Log full result as requested (no truncation)
            logger.LogDebug("Tool {ToolName} completed. Duration: {Duration}ms. Result:\n{Result}",
                Name, stopwatch.Elapsed.TotalMilliseconds, result);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            success = false;

            // The tool's limit, not the caller: a TimeoutException, which both tool loops return to the model as the
            // call's error while the step goes on. A cancellation of the caller propagates as it is.
            Exception failure = ex is OperationCanceledException && timeoutCts is { IsCancellationRequested: true }
                && !cancellationToken.IsCancellationRequested
                ? new TimeoutException($"Tool '{Name}' did not finish within its limit of {timeout!.Value.TotalSeconds:0.###} s and was cancelled.", ex)
                : ex;

            errorMessage = failure.Message;
            activity?.SetStatus(ActivityStatusCode.Error, errorMessage);

            // The one log line of the failure: the step's tool loop does not log it again (FailureLoggedDataKey). An
            // expected failure (ToolErrorException) needs no stack trace; a cancellation of the caller is not a failure.
            if (failure is ToolErrorException)
            {
                logger.LogWarning("Tool {ToolName} failed: {Error}", Name, errorMessage);
            }
            else if (failure is OperationCanceledException && cancellationToken.IsCancellationRequested)
            {
                logger.LogInformation("Tool {ToolName} was cancelled.", Name);
            }
            else
            {
                logger.LogError(failure, "Tool {ToolName} failed: {Error}", Name, errorMessage);
            }

            failure.Data[FailureLoggedDataKey] = true;

            if (!ReferenceEquals(failure, ex))
            {
                throw failure;
            }

            // Re-throw to let caller handle
            throw;
        }
        finally
        {
            TimeSpan duration = stopwatch.Elapsed;

            // Hook: Derived classes add result-specific tags
            EnrichActivityAfter(activity, result, context);

            activity?.SetTag("tool.duration_ms", duration.TotalMilliseconds);
            activity?.SetTag("tool.success", success);

            // Record native metrics
            if (Metrics.Enabled)
            {
                Metrics.ToolExecutions.Add(1,
                    new KeyValuePair<string, object?>(AITaskAgentConstants.TelemetryTags.ToolName, Name),
                    new KeyValuePair<string, object?>(AITaskAgentConstants.TelemetryTags.StepSuccess, success));

                Metrics.ToolDuration.Record(duration.TotalMilliseconds,
                    new KeyValuePair<string, object?>(AITaskAgentConstants.TelemetryTags.ToolName, Name));
            }

            ToolCompletedEvent baseEvent = new()
            {
                StepName = stepName,
                StepPath = context.CurrentStepPath,
                ToolName = Name,
                Success = success,
                Duration = duration,
                ErrorMessage = errorMessage,
                CorrelationId = context.CorrelationId,
                AdditionalData = success
                    ? new() { [ParametersDataKey] = argumentsJson, [ResultDataKey] = result }
                    : new() { [ParametersDataKey] = argumentsJson }
            };
            ToolCompletedEvent enrichedEvent = EnrichCompletedEvent(baseEvent, result, context);
            if (!enrichedEvent.SuppressFromUser && enrichedEvent.Display is null)
            {
                enrichedEvent = enrichedEvent with
                {
                    Display = DisplayTextRenderer.ToolEnd(
                        this, Name, argumentsJson, success ? result : null, context, success, errorMessage, duration,
                        enrichedEvent.AdditionalData?.ToDictionary(kv => kv.Key, kv => (object?)kv.Value))
                };
            }

            await context.SendEventAsync(enrichedEvent, cancellationToken);
        }

        return result!;
    }


    /// <summary>
    /// Internal tool logic to be implemented by derived classes.
    /// </summary>
    protected abstract Task<string> InternalExecuteAsync(
        string argumentsJson,
        PipelineContext context,
        ILogger logger,
        CancellationToken cancellationToken);

    // ═══════════════════════════════════════════════════════════════════════════
    // VIRTUAL HOOKS - Derived classes override to enrich observability data
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Hook to add OpenTelemetry tags before execution.
    /// </summary>
    protected virtual void EnrichActivityBefore(Activity? activity, string argumentsJson, PipelineContext context)
    {
        // Default: no additional tags
    }

    /// <summary>
    /// Hook to add OpenTelemetry tags after execution.
    /// </summary>
    protected virtual void EnrichActivityAfter(Activity? activity, string result, PipelineContext context)
    {
        // Default: no additional tags
    }

    /// <summary>
    /// Hook to enrich the started event with tool-specific data.
    /// </summary>
    protected virtual ToolStartedEvent EnrichStartedEvent(ToolStartedEvent baseEvent, string argumentsJson, PipelineContext context)
    {
        return baseEvent;
    }

    /// <summary>
    /// Hook to enrich the completed event with tool-specific data.
    /// </summary>
    protected virtual ToolCompletedEvent EnrichCompletedEvent(ToolCompletedEvent baseEvent, string result, PipelineContext context)
    {
        return baseEvent;
    }
}
