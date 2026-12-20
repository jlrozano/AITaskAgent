using AITaskAgent.LLM.Abstractions;

namespace AITaskAgent.LLM.Configuration;

/// <summary>
/// A provider: its connection data, its models with their prices, and the <c>ILlmService</c> that calls it.
/// </summary>
public class LlmProvider
{
    /// <summary>
    /// Name of the provider in <c>AITaskAgent:LlmProviders:Providers</c> (null for a provider built in code). Used in
    /// logs and messages; the circuit breaker is kept per <see cref="LlmProvider"/> instance, not per name.
    /// </summary>
    public string? Name { get; init; }

    /// <summary>
    /// Base URL of the provider's API.
    /// </summary>
    public string? BaseUrl { get; init; } = null;
    /// <summary>
    /// API key sent to the provider.
    /// </summary>
    public string? ApiKey { get; init; } = null;
    /// <summary>
    /// Default inference settings of the provider. Profiles override them.
    /// </summary>
    public LlmInferenceSettings? Inference { get; init; } = null;
    /// <summary>
    /// Models of the provider, with their prices.
    /// </summary>
    public List<LlmModelSettings> Models { get; init; } = [];
    /// <summary>
    /// API version sent to the provider, when it uses one.
    /// </summary>
    public string? ApiVersion { get; init; } = null;
    /// <summary>
    /// Service that performs the calls to this provider.
    /// </summary>
    public required ILlmService Service { get; init; }

    /// <summary>
    /// Circuit breaker settings of this provider; null values (or a null object) take the global
    /// <c>AITaskAgent:CircuitBreaker</c> ones. See <c>LlmCircuitBreakerRegistry</c>.
    /// </summary>
    public LlmCircuitBreakerSettings? CircuitBreaker { get; init; }

    /// <summary>
    /// Keys of <c>Inference</c> the provider's service declares in its schema (<c>ILlmService.Describe</c>), ignoring case;
    /// null when unknown (a provider built in code). The inference overrides of an agent (<see cref="LlmAgent.InferenceOverrides"/>)
    /// apply to a provider only for these keys; with null they all apply.
    /// </summary>
    public IReadOnlySet<string>? InferenceKeys { get; init; }

    /// <summary>
    /// Cost in USD of a call to <paramref name="model"/>, from the per-million prices declared in
    /// <see cref="Models"/>.
    /// </summary>
    /// <remarks>
    /// Lives on the provider rather than in each ILlmService implementation because pricing is
    /// configuration, not protocol: every provider prices the same way and none of them receives
    /// the model catalogue in its request.
    /// </remarks>
    /// <param name="model">Model name, matched case-insensitively against <see cref="Models"/>; null or blank gives null.</param>
    /// <param name="promptTokens">Prompt (input) tokens of the call, cached ones included; null counts as zero.</param>
    /// <param name="completionTokens">Completion (output) tokens of the call; null counts as zero.</param>
    /// <param name="cachedPromptTokens">
    /// Prompt tokens served from the provider's prompt cache. They are part of <paramref name="promptTokens"/>, not
    /// on top of it: they are billed at <see cref="LlmModelSettings.CachedInputPricePerMillion"/> and the rest of the
    /// prompt at the normal input price. When the model declares no cached price they are billed at the normal input
    /// price, which overstates the cost rather than understating it.
    /// </param>
    /// <returns>
    /// The cost, or null when the model has no pricing configured or either of its prices is null: an unknown cost
    /// must not read as a free call.
    /// </returns>
    public decimal? CalculateCost(string? model, int? promptTokens, int? completionTokens, int? cachedPromptTokens = null)
    {
        if (string.IsNullOrWhiteSpace(model))
        {
            return null;
        }

        var settings = Models.FirstOrDefault(m =>
            string.Equals(m.Name, model, StringComparison.OrdinalIgnoreCase));

        if (settings is not { InputPricePerMillion: { } inputPrice, OutputPricePerMillion: { } outputPrice })
        {
            return null;
        }

        var prompt = promptTokens ?? 0;
        // Clamped so a provider reporting more cached tokens than prompt tokens cannot make the uncached part negative.
        var cached = Math.Clamp(cachedPromptTokens ?? 0, 0, Math.Max(prompt, 0));
        var cachedPrice = settings.CachedInputPricePerMillion ?? inputPrice;

        return (prompt - cached) / 1_000_000m * inputPrice
             + cached / 1_000_000m * cachedPrice
             + (completionTokens ?? 0) / 1_000_000m * outputPrice;
    }
}

/// <summary>
/// A model of a provider with its prices in USD per million tokens. A null price means unknown (the model is listed
/// but not priced yet), and <see cref="LlmProvider.CalculateCost"/> then reports no cost rather than zero.
/// <see cref="CachedInputPricePerMillion"/> is the price of prompt tokens served from the provider's prompt cache;
/// when null they are billed at <see cref="InputPricePerMillion"/>.
/// </summary>
public record LlmModelSettings(
    string Name,
    decimal? InputPricePerMillion,
    decimal? OutputPricePerMillion,
    LlmInferenceSettings Inference,
    decimal? CachedInputPricePerMillion = null
);