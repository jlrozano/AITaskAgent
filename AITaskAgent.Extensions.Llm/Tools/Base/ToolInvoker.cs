using AITaskAgent.Core;
using AITaskAgent.Core.Base;
using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Tools.Abstractions;
using Microsoft.Extensions.Logging;
using System.Diagnostics;

namespace AITaskAgent.LLM.Tools.Base;

/// <summary>
/// Runs a tool with the framework's basic telemetry: the <c>Tool.&lt;name&gt;</c> span, the tool metrics and the log lines of
/// the call. What executes tools (the step's tool loop, an MCP server over them) calls <see cref="InvokeAsync"/> instead of
/// <see cref="ITool.ExecuteAsync"/>, so every <see cref="ITool"/> is measured, whatever it derives from: the same idea as the
/// pipeline's middleware with steps.
/// </summary>
/// <remarks>
/// <para>
/// One call makes one span. An <see cref="LlmTool"/> reached through here, decorators included, joins the span already open
/// for its name (its <c>EnrichActivity*</c> hooks receive it); one called directly gets the same telemetry on its own.
/// </para>
/// <para>
/// It sends no <c>tool.started</c>/<c>tool.completed</c> events: they are what a host paints, and <see cref="LlmTool"/> and
/// the MCP wrapper send their own. It does not log failures either: the caller decides what one means.
/// </para>
/// </remarks>
public static class ToolInvoker
{
    private static readonly AsyncLocal<Invocation?> Ambient = new();

    /// <summary>Executes <paramref name="tool"/>; the parameters and the outcome (exceptions included) are those of <see cref="ITool.ExecuteAsync"/>.</summary>
    public static Task<string> InvokeAsync(
        ITool tool,
        string argumentsJson,
        PipelineContext context,
        string stepName,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tool);
        return RunAsync(tool.Name, argumentsJson, context, stepName, logger, invocation =>
        {
            Ambient.Value = invocation;
            return tool.ExecuteAsync(argumentsJson, context, stepName, logger, cancellationToken);
        });
    }

    /// <summary>
    /// Whether the tool <paramref name="name"/> is being run by <see cref="InvokeAsync"/> and nobody joined that call yet:
    /// true once per call, so a decorator that runs its inner tool twice gets a span for the second run.
    /// </summary>
    internal static bool TryJoin(string name, out Activity? activity)
    {
        if (Ambient.Value is { } invocation && invocation.Name == name && invocation.TryJoin())
        {
            activity = invocation.Activity;
            return true;
        }

        activity = null;
        return false;
    }

    /// <summary>The telemetry of one call around <paramref name="body"/>.</summary>
    internal static async Task<string> RunAsync(
        string name,
        string argumentsJson,
        PipelineContext context,
        string stepName,
        ILogger logger,
        Func<Invocation, Task<string>> body)
    {
        using Activity? activity = Telemetry.StartActivity($"Tool.{name}", ActivityKind.Internal);
        activity?.SetTag(AITaskAgentConstants.TelemetryTags.ToolName, name);
        activity?.SetTag(AITaskAgentConstants.TelemetryTags.StepName, stepName);
        activity?.SetTag(AITaskAgentConstants.TelemetryTags.CorrelationId, context.CorrelationId);
        Telemetry.SetContent(activity, "tool.arguments", argumentsJson);

        logger.LogInformation("Tool {ToolName} called ({ArgumentChars} chars of arguments)", name, argumentsJson?.Length ?? 0);
        logger.LogTrace("Tool {ToolName} arguments: {Arguments}", name, argumentsJson);

        long started = Stopwatch.GetTimestamp();
        bool success = false;
        try
        {
            string result = await body(new Invocation(name, activity));
            success = true;
            activity?.SetStatus(ActivityStatusCode.Ok);
            Telemetry.SetContent(activity, "tool.result", result);

            logger.LogDebug("Tool {ToolName} completed in {DurationMs} ms ({ResultChars} chars)",
                name, Stopwatch.GetElapsedTime(started).TotalMilliseconds, result?.Length ?? 0);
            logger.LogTrace("Tool {ToolName} result: {Result}", name, result);
            return result!;
        }
        catch (ToolLoopStopRequestedException stop) when (stop.IsExpected)
        {
            // How ask_user or run_plan end the turn: the tool did its job, and the message is its result.
            success = true;
            activity?.SetStatus(ActivityStatusCode.Ok);
            activity?.SetTag("tool.ended_turn", true);
            Telemetry.SetContent(activity, "tool.result", stop.Message);
            logger.LogDebug("Tool {ToolName} ended the turn", name);
            throw;
        }
        catch (Exception ex)
        {
            Telemetry.SetError(activity, ex);
            throw;
        }
        finally
        {
            double duration = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            activity?.SetTag("tool.duration_ms", duration);
            activity?.SetTag("tool.success", success);

            if (Metrics.Enabled)
            {
                Metrics.ToolExecutions.Add(1,
                    new KeyValuePair<string, object?>(AITaskAgentConstants.TelemetryTags.ToolName, name),
                    new KeyValuePair<string, object?>(AITaskAgentConstants.TelemetryTags.StepSuccess, success));

                Metrics.ToolDuration.Record(duration,
                    new KeyValuePair<string, object?>(AITaskAgentConstants.TelemetryTags.ToolName, name));
            }
        }
    }

    /// <summary>One call in progress.</summary>
    internal sealed class Invocation(string name, Activity? activity)
    {
        private int _joined;

        public string Name { get; } = name;

        public Activity? Activity { get; } = activity;

        public bool TryJoin() => Interlocked.Exchange(ref _joined, 1) == 0;
    }
}
