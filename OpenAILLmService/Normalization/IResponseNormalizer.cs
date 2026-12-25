using AITaskAgent.LLM.Models;

namespace OpenAILLmService.Normalization;

/// <summary>
/// Fixes quirks of a complete response, after the reasoning extractors have run.
/// Implementations are registered with <see cref="OpenAiPluginRegistry.RegisterNormalizer"/>.
/// </summary>
public interface IResponseNormalizer
{
    /// <summary>
    /// Normalizes a fully assembled <see cref="LlmResponse"/>.
    /// <see cref="OpenAILlmService"/> applies it only to non-streaming chat-completions responses,
    /// AFTER the <see cref="IReasoningExtractor"/> implementations have done their part; streamed answers are not normalized.
    /// </summary>
    LlmResponse Normalize(LlmResponse response, NormalizationContext ctx);
}

/// <summary>What a normalizer knows about the call it is normalizing.</summary>
/// <param name="StepName">Identifier of the call. <c>OpenAILlmService</c> passes the provider's <c>Name</c>.</param>
/// <param name="AvailableToolNames">Names of the tools in the request, or <c>null</c> when the request carried no tool list.</param>
public sealed record NormalizationContext(
    string StepName,
    IReadOnlyList<string>? AvailableToolNames
);
