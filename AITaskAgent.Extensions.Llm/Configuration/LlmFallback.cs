namespace AITaskAgent.LLM.Configuration;

/// <summary>
/// A fallback of a role: an alternative model and provider, tried when a call fails.
/// </summary>
/// <param name="Model">Model to call on this fallback.</param>
/// <param name="Provider">Provider that serves this fallback.</param>
/// <param name="Inference">Inference settings for this fallback. Null uses the provider's settings.</param>
public record LlmFallback(
    string Model,
    LlmProvider Provider,
    LlmInferenceSettings? Inference = null
);