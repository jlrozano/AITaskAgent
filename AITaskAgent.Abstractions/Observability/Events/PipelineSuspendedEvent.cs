namespace AITaskAgent.Observability.Events;

/// <summary>
/// Event emitted when a pipeline enters HITL suspension state waiting for human input.
/// </summary>
public sealed record PipelineSuspendedEvent : ProgressEventBase
{
    /// <inheritdoc />
    public override string EventType => AITaskAgent.Core.AITaskAgentConstants.EventTypes.PipelineSuspended;

    /// <summary>Full path to the target step awaiting input.</summary>
    public required string TargetStepPath { get; init; }

    /// <summary>Whether the suspension happened inside a parallel branch rather than in the main flow.</summary>
    public bool IsBranchSuspension { get; init; }

    /// <summary>Name of the branch that suspended; meaningful when <see cref="IsBranchSuspension"/> is <c>true</c>.</summary>
    public string? BranchName { get; init; }

    /// <summary>Error message if suspension occurred due to an error. The pipeline does not set it: null in the events it emits.</summary>
    public string? ErrorMessage { get; init; }
}
