namespace AITaskAgent.Observability.Events;

/// <summary>Event emitted by <c>ParallelStep</c> when one of its branches starts. <see cref="BranchCompletedEvent"/> follows when it finishes.</summary>
public sealed record BranchStartedEvent : ProgressEventBase
{
    /// <summary>Value of <see cref="EventType"/> for this event.</summary>
    public const string EventTypeName = "branch.started";

    /// <summary>Path of the branch's step within the pipeline, when known.</summary>
    public string? StepPath { get; init; }

    /// <summary>Name of the step that runs as the branch.</summary>
    public string BranchName { get; init; } = string.Empty;

    /// <summary>Unique id (a GUID) of this branch run; the matching <see cref="BranchCompletedEvent"/> carries the same one.</summary>
    public string BranchId { get; init; } = string.Empty;

    /// <inheritdoc />
    public override string EventType => EventTypeName;
}
