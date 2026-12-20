namespace AITaskAgent.Observability.Events;

/// <summary>Event emitted by <c>LoopStep</c> when the loop reaches its maximum number of iterations without a child breaking out of it.</summary>
public sealed record LoopExhaustedEvent : ProgressEventBase
{
    /// <inheritdoc />
    public override string EventType => AITaskAgent.Core.AITaskAgentConstants.EventTypes.LoopExhausted;

    /// <summary>Name of the loop step.</summary>
    public string LoopName { get; init; } = string.Empty;

    /// <summary>Number of iterations that ran.</summary>
    public int IterationsCompleted { get; init; }

    /// <summary>Iteration limit the loop was configured with.</summary>
    public int MaxIterations { get; init; }
}
