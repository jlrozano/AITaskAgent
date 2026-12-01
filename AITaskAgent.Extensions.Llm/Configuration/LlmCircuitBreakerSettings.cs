namespace AITaskAgent.LLM.Configuration;

/// <summary>
/// Per-provider override of the circuit breaker settings (<c>AITaskAgent:LlmProviders:Providers:&lt;name&gt;:CircuitBreaker</c>).
/// A value left null takes the global one from <c>AITaskAgent:CircuitBreaker</c> (<c>CircuitBreakerOptions</c>).
/// </summary>
public sealed class LlmCircuitBreakerSettings
{
    /// <summary>Consecutive provider failures that open the circuit; 0 or less turns the breaker off for this provider.</summary>
    public int? FailureThreshold { get; set; }

    /// <summary>Seconds the circuit stays open before the provider is called again.</summary>
    public int? OpenDurationSeconds { get; set; }
}
