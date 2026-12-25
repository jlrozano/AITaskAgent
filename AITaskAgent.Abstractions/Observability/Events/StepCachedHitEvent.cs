namespace AITaskAgent.Observability.Events;

/// <summary>
/// Event for a step result retrieved from cache (cache hit).
/// </summary>
/// <remarks>The framework does not emit it at present: there is no step result cache that raises it.</remarks>
public sealed record StepCachedHitEvent : ProgressEventBase
{
    /// <inheritdoc />
    public override string EventType => "step.cached_hit";

    /// <summary>The path of the step that was retrieved from cache.</summary>
    public string? StepPath { get; init; }
}