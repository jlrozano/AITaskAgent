using AITaskAgent.ClaudeCode;
using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Support;

namespace KitsDemo;

/// <summary>
/// The <c>claude-code</c> service with the demo's default under each request: <c>InProcessMaxResultSizeChars</c> when neither the
/// provider nor the profile nor the step set it. Done here, not in <c>llm.json</c>, so the user's file is not touched and every
/// path to the provider gets it (chat, agents, a model picked in the composer, fallbacks).
/// </summary>
internal sealed class ClaudeCodeDemoDefaults(ILlmService inner, int maxResultSizeChars) : ILlmService
{
    public string Name => inner.Name;

    public Task<LlmResult> InvokeAsync(LlmRequest request, CancellationToken cancellationToken = default) =>
        inner.InvokeAsync(With(request), cancellationToken);

    public IAsyncEnumerable<LlmStreamChunk> InvokeStreamingAsync(LlmRequest request, CancellationToken cancellationToken = default) =>
        inner.InvokeStreamingAsync(With(request), cancellationToken);

    public int EstimateTokenCount(string text) => inner.EstimateTokenCount(text);

    public int GetMaxContextTokens(string? model = null) => inner.GetMaxContextTokens(model);

    public LlmProviderDescription Describe() => inner.Describe();

    public Task<LlmModelList> ListModelsAsync(LlmModelListRequest request, CancellationToken cancellationToken = default) =>
        inner.ListModelsAsync(request, cancellationToken);

    /// <summary>The request as the service gets it.</summary>
    internal LlmRequest With(LlmRequest request)
    {
        if (maxResultSizeChars <= 0 || request.Options.GetValue(ClaudeCodeSettings.InProcessMaxResultSizeCharsKey, StringComparison.OrdinalIgnoreCase) is not null)
        {
            return request;
        }

        // A copy: the step keeps its request for later attempts, which may go to another provider.
        LlmRequest copy = request.Copy();
        copy.Options[ClaudeCodeSettings.InProcessMaxResultSizeCharsKey] = maxResultSizeChars;
        return copy;
    }
}
