namespace AITaskAgent.Core.Models;

/// <summary>
/// Exception thrown when an LLM provider returns a response with no choices
/// (e.g., empty response from OpenRouter models on free tier).
/// It often indicates a transient condition, but nothing in the framework throws it or retries it: the default
/// predicate of <see cref="AITaskAgent.Resilience.RetryPolicy"/> does not include it, and a step that throws it is not
/// retried by the pipeline (exceptions are fatal there). A caller that wants it retried says so in
/// <see cref="AITaskAgent.Resilience.RetryPolicy.ShouldRetry"/>.
/// </summary>
public sealed class LlmResponseEmptyException : Exception
{
    /// <summary>Model that returned the empty response.</summary>
    public string Model { get; }
    /// <summary>Provider that returned the empty response.</summary>
    public string Provider { get; }

    /// <summary>Creates the exception for a response with no choices.</summary>
    /// <param name="model">Model that returned the empty response.</param>
    /// <param name="provider">Provider that returned the empty response.</param>
    public LlmResponseEmptyException(string model, string provider)
        : base($"LLM provider '{provider}' returned an empty response for model '{model}' (0 choices)")
    {
        Model = model;
        Provider = provider;
    }

    /// <summary>Creates the exception for a response with no choices, with an inner exception.</summary>
    /// <param name="model">Model that returned the empty response.</param>
    /// <param name="provider">Provider that returned the empty response.</param>
    /// <param name="innerException">Exception that caused the failure.</param>
    public LlmResponseEmptyException(string model, string provider, Exception innerException)
        : base($"LLM provider '{provider}' returned an empty response for model '{model}' (0 choices)", innerException)
    {
        Model = model;
        Provider = provider;
    }
}