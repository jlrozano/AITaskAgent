using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Models;

namespace OddAgent;

/// <summary>The run whose calls are being metered, ambient for the tasks it starts (<see cref="OddRuntime.RunAsync"/> sets it).</summary>
internal static class OddCostScope
{
    private static readonly AsyncLocal<PipelineContext?> CurrentContext = new();

    /// <summary>The context of the run in progress on this flow of execution, or null.</summary>
    public static PipelineContext? Current => CurrentContext.Value;

    /// <summary>Makes <paramref name="context"/> current until the returned scope is disposed.</summary>
    public static IDisposable Enter(PipelineContext context)
    {
        PipelineContext? previous = CurrentContext.Value;
        CurrentContext.Value = context;
        return new Scope(previous);
    }

    private sealed class Scope(PipelineContext? previous) : IDisposable
    {
        public void Dispose() => CurrentContext.Value = previous;
    }
}

/// <summary>
/// Decorates an <see cref="ILlmService"/> so that every call is accounted for the moment it returns, whatever happens to the step afterwards, and a call that
/// begins when the run is already over its cap is refused (<see cref="CostGuardMiddleware"/> explains what this adds to its post-step sum).
/// </summary>
/// <remarks>
/// The price comes from the result when the service already priced it, otherwise from <see cref="OddSettings.Prices"/> by the model that answered (or the
/// one requested), with the same formula as <c>LlmProvider.CalculateCost</c>: prompt tokens not cached at the input price, cached ones at the cached price
/// (the input price when none), completion tokens at the output price. A model with no price counts as zero, as in the framework.
/// </remarks>
public sealed class MeteringLlmService(ILlmService inner, IReadOnlyDictionary<string, OddModelPrice> prices) : ILlmService
{
    /// <inheritdoc/>
    public string Name => inner.Name;

    /// <inheritdoc/>
    public async Task<LlmResult> InvokeAsync(LlmRequest request, CancellationToken cancellationToken = default)
    {
        PipelineContext? context = OddCostScope.Current;
        if (context is not null && CostGuardMiddleware.CheckBeforeCall(context) is { } cut)
        {
            return LlmResult.Failure(cut, isRetriable: false);
        }

        LlmResult result = await inner.InvokeAsync(request, cancellationToken);
        if (context is not null && CostOf(result, request.Model) is > 0 and { } cost)
        {
            context.Metadata.AddOrUpdate(
                OddContextKeys.MeteredCostUsd,
                _ => cost,
                (_, old) => Convert.ToDecimal(old, System.Globalization.CultureInfo.InvariantCulture) + cost);
        }

        return result;
    }

    /// <inheritdoc/>
    public IAsyncEnumerable<LlmStreamChunk> InvokeStreamingAsync(LlmRequest request, CancellationToken cancellationToken = default)
    {
        if (OddCostScope.Current is { } context && CostGuardMiddleware.CheckBeforeCall(context) is { } cut)
        {
            throw cut;
        }

        return inner.InvokeStreamingAsync(request, cancellationToken);
    }

    /// <inheritdoc/>
    public int EstimateTokenCount(string text) => inner.EstimateTokenCount(text);

    /// <inheritdoc/>
    public int GetMaxContextTokens(string? model = null) => inner.GetMaxContextTokens(model);

    internal decimal? CostOf(LlmResult result, string? requestedModel)
    {
        if (result.CostUsd is { } priced)
        {
            return priced;
        }

        return PriceOf(result.Model, result) ?? PriceOf(requestedModel, result);
    }

    private decimal? PriceOf(string? model, LlmResult result)
    {
        if (string.IsNullOrWhiteSpace(model) || !prices.TryGetValue(model, out OddModelPrice? price))
        {
            return null;
        }

        int prompt = result.PromptTokens ?? 0;
        int cached = Math.Clamp(result.CachedPromptTokens ?? 0, 0, Math.Max(prompt, 0));
        return (prompt - cached) / 1_000_000m * price.InputPerMillion
             + cached / 1_000_000m * (price.CachedInputPerMillion ?? price.InputPerMillion)
             + (result.CompletionTokens ?? 0) / 1_000_000m * price.OutputPerMillion;
    }
}
