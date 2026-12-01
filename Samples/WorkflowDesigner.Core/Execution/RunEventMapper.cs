using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Constants;
using AITaskAgent.Observability;
using AITaskAgent.Observability.Events;
using System.Text.Json.Nodes;

namespace WorkflowDesigner.Core.Execution;

/// <summary>
/// Turns the framework's <see cref="IProgressEvent"/>s into <see cref="RunEventDto"/>s, without knowing any workflow:
/// no phases, no domain events (architecture §7). <c>seq</c> and <c>runId</c> are set by <see cref="RunEventLog"/>.
/// </summary>
/// <remarks>
/// <para>Step identity. The framework's <c>StepPath</c> on step events is the path of the step's <em>parent</em>
/// (<c>""</c> at the top level, <c>group</c> inside a group, <c>loop/Iter_2</c> inside a loop iteration,
/// <c>parallel/branch</c> inside a parallel branch), and <c>StepName</c> is the step's own id. So
/// <c>stepId</c> = <c>StepName</c>, and <c>stepPath</c> = parent path + <c>/</c> + id. Branch events carry the parallel
/// step as <c>StepName</c> and the branch's step id as <c>BranchName</c>; their <c>stepId</c> is the branch.</para>
/// <para>Dropped: streaming chunks (<see cref="LlmResponseEvent"/> with <c>FinishReason.Streaming</c>) and the
/// pipeline's own started/completed events (the run's <c>run.*</c> events replace them). Results are never copied:
/// <c>step.completed</c> carries only figures.</para>
/// </remarks>
public static class RunEventMapper
{
    /// <summary>The DTO of <paramref name="evt"/>, or null when the event is not shown.</summary>
    public static RunEventDto? Map(IProgressEvent evt)
    {
        ArgumentNullException.ThrowIfNull(evt);

        string? stepId = string.IsNullOrEmpty(evt.StepName) ? null : evt.StepName;

        RunEventDto Dto(string type, string level, string message, Dictionary<string, JsonNode?>? data = null, string? path = null, string? id = null) => new()
        {
            Ts = evt.Timestamp,
            Type = type,
            StepId = id ?? stepId,
            StepPath = path,
            Level = level,
            Message = message,
            Data = data
        };

        switch (evt)
        {
            case PipelineStartedEvent or PipelineCompletedEvent:
                return null;

            case StepStartedEvent started when started.AttemptNumber > 1:
                return Dto(RunEventTypes.StepRetry, RunEventLevels.Warning, $"{started.StepName}: attempt {started.AttemptNumber}",
                    new() { ["attempt"] = started.AttemptNumber }, JoinPath(started.StepPath, started.StepName));

            case StepStartedEvent started:
                return Dto(RunEventTypes.StepStarted, RunEventLevels.Info, $"{started.StepName} started",
                    null, JoinPath(started.StepPath, started.StepName));

            case StepCompletedEvent completed:
                return MapStepCompleted(completed, Dto);

            case StepTimeoutEvent timeout:
                return Dto(RunEventTypes.StepTimeout, RunEventLevels.Error, $"{timeout.StepName}: exceeded its limit of {Math.Round(timeout.ConfiguredTimeout.TotalSeconds):0} s",
                    new() { ["configuredTimeoutMs"] = Ms(timeout.ConfiguredTimeout), ["errorType"] = ErrorTypes.Timeout }, JoinPath(timeout.StepPath, timeout.StepName));

            case BranchStartedEvent branch:
                return Dto(RunEventTypes.BranchStarted, RunEventLevels.Info, $"Branch {branch.BranchName} of {branch.StepName} started",
                    new() { ["parallelId"] = branch.StepName }, branch.StepPath, branch.BranchName);

            case BranchCompletedEvent branch:
                return Dto(RunEventTypes.BranchCompleted, branch.Success ? RunEventLevels.Info : RunEventLevels.Error,
                    branch.Success ? $"Branch {branch.BranchName} completed" : $"Branch {branch.BranchName} failed: {branch.ErrorMessage}",
                    new()
                    {
                        ["parallelId"] = branch.StepName,
                        ["success"] = branch.Success,
                        ["durationMs"] = Ms(branch.Duration),
                        ["error"] = branch.ErrorMessage
                    }, branch.StepPath, branch.BranchName);

            case LlmResponseEvent response when response.FinishReason == FinishReason.Streaming:
                return null;

            case LlmResponseEvent response:
                return Dto(RunEventTypes.LlmResponse,
                    response.FinishReason == FinishReason.Length ? RunEventLevels.Warning : RunEventLevels.Info,
                    $"{response.StepName}: model response ({response.FinishReason}, {response.TokensUsed} tokens)",
                    new()
                    {
                        ["model"] = response.Model,
                        ["provider"] = response.Provider,
                        ["finishReason"] = response.FinishReason.ToString(),
                        ["tokens"] = response.TokensUsed,
                        ["promptTokens"] = response.PromptTokens,
                        ["completionTokens"] = response.CompletionTokens,
                        ["costUsd"] = response.CostUsd,
                        ["toolCalls"] = response.ToolCalls?.Count ?? 0,
                        ["contentLength"] = response.Content?.Length ?? 0
                    });

            case ToolStartedEvent tool:
                return Dto(RunEventTypes.ToolStarted, RunEventLevels.Info, $"{tool.StepName} → {tool.ToolName}",
                    new() { ["tool"] = tool.ToolName });

            case ToolCompletedEvent tool:
                return Dto(RunEventTypes.ToolCompleted, tool.Success ? RunEventLevels.Info : RunEventLevels.Warning,
                    tool.Success ? $"{tool.ToolName} ({Ms(tool.Duration)} ms)" : $"{tool.ToolName} failed: {tool.ErrorMessage}",
                    new() { ["tool"] = tool.ToolName, ["success"] = tool.Success, ["durationMs"] = Ms(tool.Duration), ["error"] = tool.ErrorMessage });

            case StepProgressEvent progress:
                return Dto(RunEventTypes.StepProgress, RunEventLevels.Info, progress.Message,
                    new() { ["eventType"] = progress.EventType, ["current"] = progress.CurrentProgress, ["total"] = progress.TotalProgress });

            case StepValidationEvent validation:
                return Dto(RunEventTypes.Log, validation.IsValid ? RunEventLevels.Info : RunEventLevels.Warning,
                    validation.IsValid ? $"{validation.StepName}: output valid" : $"{validation.StepName}: output invalid ({validation.ValidationError})",
                    new() { ["eventType"] = validation.EventType });

            case LoopExhaustedEvent loop:
                return Dto(RunEventTypes.Log, RunEventLevels.Warning, $"{loop.StepName}: stopped after {loop.MaxIterations} iterations without a break",
                    new() { ["eventType"] = loop.EventType, ["iterations"] = loop.IterationsCompleted });

            default:
                // Other framework events (routing, cache hits, tags, suspension...): kept as a log line with their type.
                return Dto(RunEventTypes.Log, RunEventLevels.Info, $"{evt.EventType} from {evt.StepName}", new() { ["eventType"] = evt.EventType });
        }
    }

    private static RunEventDto MapStepCompleted(
        StepCompletedEvent completed,
        Func<string, string, string, Dictionary<string, JsonNode?>?, string?, string?, RunEventDto> dto)
    {
        Dictionary<string, JsonNode?> data = new()
        {
            ["success"] = completed.Success,
            ["durationMs"] = Ms(completed.Duration),
            ["error"] = completed.ErrorMessage
        };

        if (!completed.Success)
        {
            // A step that threw past the middlewares has no result: only the message survives.
            data["errorType"] = completed.StepResult == null ? "Exception" : ErrorTypes.Of(completed.StepResult.Error) ?? ErrorTypes.Validation;
        }

        // Only figures from the result: its value (a whole document, an LLM answer) is the run's result, not an event.
        if (completed.StepResult is ILlmStepResult llm)
        {
            data["model"] = llm.Model;
            data["tokens"] = llm.TokensUsed;
            data["costUsd"] = llm.CostUsd;
        }

        return dto(RunEventTypes.StepCompleted,
            completed.Success ? RunEventLevels.Info : RunEventLevels.Error,
            completed.Success ? $"{completed.StepName} completed in {Ms(completed.Duration)} ms" : $"{completed.StepName} failed: {completed.ErrorMessage}",
            data, JoinPath(completed.StepPath, completed.StepName), null);
    }

    /// <summary>Parent path + step id (the framework's StepPath is the parent's).</summary>
    internal static string JoinPath(string? parentPath, string stepName)
        => string.IsNullOrEmpty(parentPath) ? stepName : $"{parentPath}/{stepName}";

    private static long Ms(TimeSpan duration) => (long)Math.Round(duration.TotalMilliseconds);
}
