namespace AITaskAgent.Resilience;

/// <summary>Thrown when a call is refused because the circuit is open.</summary>
/// <param name="message">Description of the refused call.</param>
public sealed class CircuitBreakerOpenException(string message) : Exception(message);

