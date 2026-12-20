namespace AITaskAgent.Observability.Events;

/// <summary>
/// Emitted by the pipeline at the start of a resumed run (the context holds a suspension), right after
/// <see cref="PipelineStartedEvent"/> and before any step runs, both for a run suspended at a step and for one paused
/// between two steps. <see cref="PipelineResumedEvent"/> follows once the answer is handed over.
/// <see cref="ProgressEventBase.StepName"/> is the name of the step at <see cref="StepPath"/>.
/// </summary>
public sealed record PipelineResumingEvent : ProgressEventBase
{
    /// <summary>Value of <see cref="EventType"/> for this event.</summary>
    public const string EventTypeName = "pipeline.resuming";

    /// <summary>Path of the step at which the run was suspended (the step after which it paused, for a pause).</summary>
    public string? StepPath { get; init; }

    /// <summary>Path of the step that will take the input: the suspended step; null for a run paused between steps.</summary>
    public string? TargetStepPath { get; init; }

    /// <inheritdoc />
    public override string EventType => EventTypeName;
}
