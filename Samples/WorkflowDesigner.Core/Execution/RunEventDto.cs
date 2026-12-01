using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace WorkflowDesigner.Core.Execution;

/// <summary>One event of a run as the designer shows it (architecture §7, <c>RunEventDto</c>).</summary>
public sealed record RunEventDto
{
    /// <summary>Position in the run's log: 1, 2, 3... without gaps (assigned by <see cref="RunEventLog"/>).</summary>
    [JsonPropertyName("seq")]
    public long Seq { get; init; }

    /// <summary>The run.</summary>
    [JsonPropertyName("runId")]
    public string RunId { get; init; } = string.Empty;

    /// <summary>When the event happened.</summary>
    [JsonPropertyName("ts")]
    public DateTimeOffset Ts { get; init; }

    /// <summary>One of <see cref="RunEventTypes"/>.</summary>
    [JsonPropertyName("type")]
    public string Type { get; init; } = string.Empty;

    /// <summary>Id of the step the event is about (the step's <c>id</c> in the YAML).</summary>
    [JsonPropertyName("stepId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? StepId { get; init; }

    /// <summary>Execution path of the step, ending with its id (<c>group/Iter_2/child</c>); absent when the event has none.</summary>
    [JsonPropertyName("stepPath")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? StepPath { get; init; }

    /// <summary><c>info</c>, <c>warning</c> or <c>error</c>.</summary>
    [JsonPropertyName("level")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Level { get; init; }

    /// <summary>Human-readable summary.</summary>
    [JsonPropertyName("message")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Message { get; init; }

    /// <summary>Figures of the event (see <see cref="RunEventMapper"/>); only JSON scalars.</summary>
    [JsonPropertyName("data")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, JsonNode?>? Data { get; init; }
}

/// <summary>Values of <see cref="RunEventDto.Type"/>.</summary>
public static class RunEventTypes
{
    public const string RunStarted = "run.started";
    public const string RunCompleted = "run.completed";
    public const string RunFailed = "run.failed";
    public const string RunCancelled = "run.cancelled";

    /// <summary>Last event of a run a step suspended; <c>data</c>: stepId, stepPath, marker, message, dataToReview, rejectionReason.</summary>
    public const string RunSuspended = "run.suspended";

    /// <summary>Second event of a resumed run; <c>data.resumedFrom</c> is the suspended run.</summary>
    public const string RunResumed = "run.resumed";
    public const string StepStarted = "step.started";
    public const string StepCompleted = "step.completed";
    public const string StepProgress = "step.progress";
    public const string StepTimeout = "step.timeout";
    public const string StepRetry = "step.retry";
    public const string BranchStarted = "branch.started";
    public const string BranchCompleted = "branch.completed";
    public const string LlmResponse = "llm.response";
    public const string ToolStarted = "tool.started";
    public const string ToolCompleted = "tool.completed";
    public const string Log = "log";
}

/// <summary>Values of <see cref="RunEventDto.Level"/>.</summary>
public static class RunEventLevels
{
    public const string Info = "info";
    public const string Warning = "warning";
    public const string Error = "error";
}
