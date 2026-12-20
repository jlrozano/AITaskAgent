using AITaskAgent.LLM.Models;

namespace OpenAILLmService.Normalization;

/// <summary>
/// Fixes quirks of a complete response, after the reasoning extractors have run.
/// Implementations are registered with <see cref="OpenAiPluginRegistry.RegisterNormalizer"/>.
/// </summary>
public interface IResponseNormalizer
{
    /// <summary>
    /// Normaliza una LlmResponse completamente ensamblada.
    /// Se aplica DESPUÉS del ensamblado de streaming o de la llamada non-streaming,
    /// y DESPUÉS de que los IReasoningExtractor hayan procesado su parte.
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
