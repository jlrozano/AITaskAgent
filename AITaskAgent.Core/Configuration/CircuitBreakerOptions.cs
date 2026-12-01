namespace AITaskAgent.Configuration;

/// <summary>
/// Circuit breaker configuration options (<c>AITaskAgent:CircuitBreaker</c>).
/// </summary>
/// <remarks>
/// The LLM extension keeps one breaker per configured LLM provider and uses these values as the default for all of
/// them; a provider can override either value in its own <c>CircuitBreaker</c> section. A
/// <see cref="FailureThreshold"/> of 0 or less turns the breaker off.
/// </remarks>
public sealed class CircuitBreakerOptions
{
    /// <summary>Number of consecutive failures before opening circuit. 0 or less disables the breaker.</summary>
    public int FailureThreshold { get; init; } = 5;

    /// <summary>Duration in seconds the circuit remains open.</summary>
    public int OpenDurationSeconds { get; init; } = 60;
}
