namespace AITaskAgent.Observability.Events;

/// <summary>
/// Emitted by the pipeline when a resumed run hands the answer over and carries on, after
/// <see cref="PipelineResumingEvent"/>:
/// <list type="bullet">
/// <item>Run suspended at a step: when the fast-forward reaches that step and gives it the input, right before it
/// runs again. The step may still reject the answer and suspend again (a new <see cref="PipelineSuspendedEvent"/>).</item>
/// <item>Run paused between two steps: when the answer matches the paused request's schema. Not emitted when it does
/// not match and the run suspends again.</item>
/// </list>
/// <see cref="ProgressEventBase.StepName"/> is the name of the step at <see cref="StepPath"/>.
/// </summary>
public sealed record PipelineResumedEvent : ProgressEventBase
{
    /// <summary>Value of <see cref="EventType"/> for this event.</summary>
    public const string EventTypeName = "pipeline.resumed";

    /// <summary>Path of the step at which the run was suspended (the step after which it paused, for a pause).</summary>
    public string? StepPath { get; init; }

    /// <summary>
    /// Path of the step that takes the input: the suspended step itself. Null for a run that paused between steps,
    /// where no single step takes it (whichever runs next reads it through <c>PipelineSuspension.TryGetResponse</c>).
    /// </summary>
    public string? TargetStepPath { get; init; }

    /// <inheritdoc />
    public override string EventType => EventTypeName;
}
