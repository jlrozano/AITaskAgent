namespace AITaskAgent.Configuration;

/// <summary>
/// Rate limiting configuration options (<c>AITaskAgent:RateLimit</c>).
/// </summary>
/// <remarks>
/// Bound with the rest of <see cref="AITaskAgentOptions"/>, but nothing in the framework reads these values:
/// <see cref="Resilience.RateLimiter"/> takes its limits as constructor arguments, with defaults of its own.
/// </remarks>
public sealed class RateLimitOptions
{
    /// <summary>Maximum tokens in the bucket.</summary>
    public int MaxTokens { get; init; } = 100;

    /// <summary>Refill interval in milliseconds.</summary>
    public int RefillIntervalMs { get; init; } = 1000;

    /// <summary>Tokens added per refill interval.</summary>
    public int TokensPerRefill { get; init; } = 10;
}
