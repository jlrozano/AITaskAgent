namespace AITaskAgent.Observability.Events;

/// <summary>
/// Event emitted when a tool starts execution.
/// </summary>
public sealed record ToolStartedEvent : ProgressEventBase
{
    /// <inheritdoc />
    public override string EventType => AITaskAgent.Core.AITaskAgentConstants.EventTypes.ToolStarted;

    /// <summary>
    /// Path of the step execution that ran the tool (<c>PipelineContext.CurrentStepPath</c>), or null when the sender
    /// did not set it. Tells apart two executions of the same step at once (the same agent in two processes).
    /// </summary>
    public string? StepPath { get; init; }

    /// <summary>Name of the tool being executed.</summary>
    public required string ToolName { get; init; }

    /// <summary>
    /// Text the step or tool wants shown for this event, rendered from its <c>Display</c> template
    /// (null when it has none or the template failed). See <c>DisplayTextRenderer</c>.
    /// </summary>
    public string? Display { get; init; }

    /// <summary>
    /// Additional data. <c>LlmTool</c> puts the call's raw JSON arguments under <c>LlmTool.ParametersDataKey</c>
    /// (<c>"parameters"</c>); derived tool classes may add more (<c>EnrichStartedEvent</c>).
    /// </summary>
    public Dictionary<string, object>? AdditionalData { get; init; }
}
