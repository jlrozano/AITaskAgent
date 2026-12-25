using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Support;

namespace AITaskAgent.LLM.Abstractions;

/// <summary>
/// Service for interacting with Large Language Models.
/// </summary>
public interface ILlmService
{
    /// <summary>
    /// Name of the service. A provider entry of <c>AITaskAgent:LlmProviders</c> selects its service by this name
    /// (its <c>ServiceType</c>, or the entry's key without one), ignoring case.
    /// </summary>
    string Name { get; }

    /// <summary>
    /// Invokes the LLM with a request and returns the complete response.
    /// </summary>
    Task<LlmResult> InvokeAsync(
        LlmRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Invokes the LLM with streaming response.
    /// </summary>
    IAsyncEnumerable<LlmStreamChunk> InvokeStreamingAsync(
        LlmRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Estimates token count for text (useful for context management).
    /// </summary>
    int EstimateTokenCount(string text);

    /// <summary>
    /// Gets the maximum context window size for the model.
    /// </summary>
    int GetMaxContextTokens(string? model = null);

    /// <summary>
    /// What a provider entry needs when it uses this service: the JSON Schema of its properties (which are required,
    /// their defaults, where each lives in the common configuration and at which levels it may be set; see
    /// <see cref="LlmProviderSchema"/>) and whether <see cref="ListModelsAsync"/> is implemented. The framework
    /// validates a provider against it when it binds <c>AITaskAgent:LlmProviders</c>.
    /// </summary>
    /// <remarks>
    /// The default is <see cref="LlmProviderDescription.Generic"/>: BaseUrl required, ApiKey an optional secret, the
    /// typed inference properties and no model listing, which is what every provider was held to before services
    /// described themselves. It needs nothing but the instance: no request, no network.
    /// </remarks>
    LlmProviderDescription Describe() => LlmProviderDescription.Generic;

    /// <summary>
    /// The models of a provider that uses this service, asked to the provider's API (or a fixed list, for a service
    /// with nothing to ask). Prices and context windows are filled only where the provider returns them.
    /// </summary>
    /// <param name="request">The provider's connection values, already expanded and decrypted, and the transport limits.</param>
    /// <param name="cancellationToken">Cancels the listing.</param>
    /// <exception cref="LlmModelListException">
    /// The models cannot be listed; its <see cref="LlmModelListException.Code"/> says why. The default implementation
    /// always fails with <see cref="LlmModelListException.NotSupported"/>.
    /// </exception>
    Task<LlmModelList> ListModelsAsync(LlmModelListRequest request, CancellationToken cancellationToken = default)
        => Task.FromException<LlmModelList>(LlmModelListHttp.NotSupported(Name));
}

