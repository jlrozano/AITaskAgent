using AITaskAgent.LLM.Models;

namespace AITaskAgent.LLM.Abstractions;

/// <summary>
/// Placeholder ILlmService used as a sentinel for configurable steps (<c>YamlLlmStep</c>) before
/// their agent is resolved, and by <c>BaseLlmStep</c> when the provider in use has no service. If this
/// service is ever actually invoked, it throws to make the configuration error visible immediately.
/// </summary>
internal sealed class NullLlmService : ILlmService
{
    public string Name => "Null";

    public Task<LlmResult> InvokeAsync(LlmRequest request, CancellationToken cancellationToken = default)
        => throw new InvalidOperationException(Message);

    public IAsyncEnumerable<LlmStreamChunk> InvokeStreamingAsync(LlmRequest request, CancellationToken cancellationToken = default)
        => throw new InvalidOperationException(Message);

    private const string Message =
        "NullLlmService was invoked: the step has no LLM service. Either its agent was not resolved before execution " +
        "(create the step through the step registry with its configuration, which resolves the profile from LlmEnvironment, " +
        "or call YamlLlmStep.ResolveAgent()), or the provider in use has no service (check its ServiceType in the configuration).";

    public int EstimateTokenCount(string text) => text.Length / 4;

    public int GetMaxContextTokens(string? model = null) => 0;
}
