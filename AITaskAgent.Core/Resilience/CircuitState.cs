namespace AITaskAgent.Resilience;

/// <summary>States of a <see cref="CircuitBreaker"/>.</summary>
public enum CircuitState
{
    /// <summary>Calls go through and failures are counted.</summary>
    Closed,
    /// <summary>Calls are refused until the open duration has passed.</summary>
    Open,
    /// <summary>Calls go through again: a success closes the circuit, a failure opens it.</summary>
    HalfOpen
}

