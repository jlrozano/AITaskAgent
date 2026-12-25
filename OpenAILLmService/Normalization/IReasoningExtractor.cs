using AITaskAgent.LLM.Models;

namespace OpenAILLmService.Normalization;

/// <summary>
/// Moves the reasoning out of the answer text of a model that writes it inline, for example inside think tags.
/// Implementations are registered with <see cref="OpenAiPluginRegistry.RegisterExtractor"/>.
/// </summary>
public interface IReasoningExtractor
{
    /// <summary>
    /// Streaming: processes one chunk and returns content and reasoning separately.
    /// State between chunks is kept in the <see cref="TagExtractionContext"/>.
    /// </summary>
    ChunkResult ProcessChunk(string delta, TagExtractionContext ctx);

    /// <summary>
    /// Flush when a choice closes (its finish_reason or the end of the stream): releases any text still held.
    /// </summary>
    ChunkResult Flush(TagExtractionContext ctx);

    /// <summary>
    /// Post-assembly (non-streaming): normalizes an <see cref="LlmResponse"/> by moving
    /// reasoning from Content to Reasoning.
    /// </summary>
    LlmResponse NormalizeAssembled(LlmResponse response);
}