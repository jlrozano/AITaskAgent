using AITaskAgent.LLM.Models;

namespace OpenAILLmService.Normalization;

/// <summary>
/// Registry that extends the behaviour of the OpenAI chat-completions service
/// (reasoning extractors and response normalizers). Registration is process-wide, and they run in registration order:
/// the built-in ones first, then the ones added through <see cref="RegisterExtractor"/> and <see cref="RegisterNormalizer"/>.
/// </summary>
public static class OpenAiPluginRegistry
{
    private static readonly object Gate = new();

    // Copy-on-write arrays: a registration swaps the array under the lock, a call reads whichever array is current, so
    // enumeration needs no lock and always sees the registration order.
    private static IReasoningExtractor[] _extractors =
    [
        new ThinkTagReasoningExtractor()
    ];

    private static IResponseNormalizer[] _normalizers =
    [
        new XmlToolCallNormalizer()
    ];

    /// <summary>
    /// Applies every registered extractor to an assembled (non-streaming) response.
    /// </summary>
    public static LlmResponse ApplyExtractors(LlmResponse response)
    {
        var current = response;
        foreach (var extractor in Volatile.Read(ref _extractors))
            current = extractor.NormalizeAssembled(current);
        return current;
    }

    /// <summary>
    /// Applies every registered normalizer to an assembled (non-streaming) response.
    /// </summary>
    public static LlmResponse ApplyNormalizers(LlmResponse response, NormalizationContext context)
    {
        var current = response;
        foreach (var normalizer in Volatile.Read(ref _normalizers))
            current = normalizer.Normalize(current, context);
        return current;
    }

    /// <summary>
    /// Runs one streaming chunk through every extractor.
    /// Returns the clean content and the reasoning of the current chunk, with no global accumulation.
    /// The Content of each extractor is the input delta of the next one.
    /// </summary>
    public static ChunkResult ProcessStreamChunk(string delta, TagExtractionContext ctx)
    {
        var currentDelta      = delta;
        var totalReasoning    = new System.Text.StringBuilder();

        foreach (var extractor in Volatile.Read(ref _extractors))
        {
            var result = extractor.ProcessChunk(currentDelta, ctx);
            totalReasoning.Append(result.Reasoning);
            currentDelta = result.Content;
        }

        return new ChunkResult
        {
            Content   = currentDelta,
            Reasoning = totalReasoning.ToString()
        };
    }

    /// <summary>
    /// Flush when a choice closes (its finish_reason, or the end of the stream without one).
    /// Releases any text still held by every extractor.
    /// </summary>
    public static ChunkResult FlushStream(TagExtractionContext ctx)
    {
        var totalContent   = new System.Text.StringBuilder();
        var totalReasoning = new System.Text.StringBuilder();

        foreach (var extractor in Volatile.Read(ref _extractors))
        {
            var result = extractor.Flush(ctx);
            totalContent.Append(result.Content);
            totalReasoning.Append(result.Reasoning);
        }

        return new ChunkResult
        {
            Content   = totalContent.ToString(),
            Reasoning = totalReasoning.ToString()
        };
    }

    /// <summary>Adds an extractor to the registry; it runs after the built-in one and the ones registered before it.</summary>
    public static void RegisterExtractor(IReasoningExtractor extractor)
    {
        ArgumentNullException.ThrowIfNull(extractor);
        lock (Gate) _extractors = [.. _extractors, extractor];
    }

    /// <summary>Adds a normalizer to the registry; it runs after the built-in one and the ones registered before it.</summary>
    public static void RegisterNormalizer(IResponseNormalizer normalizer)
    {
        ArgumentNullException.ThrowIfNull(normalizer);
        lock (Gate) _normalizers = [.. _normalizers, normalizer];
    }
}