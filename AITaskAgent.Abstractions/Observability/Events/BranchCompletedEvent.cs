namespace AITaskAgent.Observability.Events;

/// <summary>Event emitted by <c>ParallelStep</c> when one of its branches finishes, whether it succeeded, failed or suspended.</summary>
public sealed record BranchCompletedEvent : ProgressEventBase
{
    /// <summary>Value of <see cref="EventType"/> for this event.</summary>
    public const string EventTypeName = "branch.completed";

    /// <summary>Path of the branch's step within the pipeline, when known.</summary>
    public string? StepPath { get; init; }

    /// <summary>Name of the step that runs as the branch.</summary>
    public string BranchName { get; init; } = string.Empty;

    /// <summary>Unique id (a GUID) of this branch run; the matching <see cref="BranchStartedEvent"/> carries the same one.</summary>
    public string BranchId { get; init; } = string.Empty;

    /// <summary>Whether the branch finished without error and without suspending.</summary>
    public bool Success { get; init; }

    /// <summary>How long the branch ran. Zero when the branch threw an exception.</summary>
    public TimeSpan Duration { get; init; }

    /// <summary>Error of the branch when <see cref="Success"/> is <c>false</c>.</summary>
    public string? ErrorMessage { get; init; }

    /// <inheritdoc />
    public override string EventType => EventTypeName;
}
