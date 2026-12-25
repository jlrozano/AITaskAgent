namespace AITaskAgent.Observability.Events;

/// <summary>
/// Event emitted when a tool completes execution.
/// </summary>
public sealed record ToolCompletedEvent : ProgressEventBase
{
    /// <inheritdoc />
    public override string EventType => AITaskAgent.Core.AITaskAgentConstants.EventTypes.ToolCompleted;

    /// <summary>
    /// Path of the step execution that ran the tool (<c>PipelineContext.CurrentStepPath</c>), or null when the sender
    /// did not set it. Tells apart two executions of the same step at once (the same agent in two processes).
    /// </summary>
    public string? StepPath { get; init; }

    /// <summary>Name of the tool that was executed.</summary>
    public required string ToolName { get; init; }

    /// <summary>Whether the tool completed successfully.</summary>
    public bool Success { get; init; }

    /// <summary>Duration of the tool execution.</summary>
    public TimeSpan Duration { get; init; }

    /// <summary>Error message if the tool failed.</summary>
    public string? ErrorMessage { get; init; }

    /// <summary>
    /// Text the step or tool wants shown for this event, rendered from its <c>Display</c> template
    /// (null when it has none or the template failed). See <c>DisplayTextRenderer</c>.
    /// </summary>
    public string? Display { get; init; }

    /// <summary>
    /// Additional data. <c>LlmTool</c> puts the call's raw JSON arguments under <c>LlmTool.ParametersDataKey</c>
    /// (<c>"parameters"</c>) and, on success, the result under <c>LlmTool.ResultDataKey</c> (<c>"result"</c>); derived
    /// tool classes may add more (<c>EnrichCompletedEvent</c>).
    /// </summary>
    public Dictionary<string, object>? AdditionalData { get; init; }
}
