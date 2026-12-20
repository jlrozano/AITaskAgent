using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Support;
using AITaskAgent.Resilience;
using Microsoft.Extensions.Logging;
using System.Net.Http.Headers;

namespace OpenAILLmService;

/// <summary>
/// Azure OpenAI Service implementation. The chat-completions wire format is the same as OpenAI's -
/// <see cref="OpenAILlmService"/> supplies all of it - but Azure addresses a model by deployment
/// name in the URL path rather than in the request body, requires an <c>api-version</c> query
/// string, and authenticates with an <c>api-key</c> header instead of a bearer token. Those three
/// are Azure's own concept (never meaningful for OpenAI, OpenRouter, or any other vendor served by
/// the base class), so they live here rather than as a branch inside it.
/// </summary>
/// <remarks>
/// Configure <c>Model</c> as the Azure deployment name (not the underlying model name) and
/// <c>Provider.ApiVersion</c> as the API version, e.g. <c>2024-08-01-preview</c>.
/// </remarks>
public sealed class AzureOpenAILlmService(ILogger<AzureOpenAILlmService> logger, RetryPolicy? retryPolicy = null)
    : OpenAILlmService(logger, retryPolicy)
{
    /// <inheritdoc />
    public override string Name => "azure-openai";

    /// <summary>
    /// The properties of an Azure OpenAI provider: <c>BaseUrl</c> (the resource endpoint) and <c>ApiVersion</c> are
    /// required, as <see cref="GetEndpoint"/> demands, and the key travels in the <c>api-key</c> header. A profile's
    /// <c>Model</c> is a deployment name; the listing returns the resource's deployments.
    /// </summary>
    public override LlmProviderDescription Describe() => new(
        OpenAIProviderSchemas.Create("Azure OpenAI chat completions API. A profile's Model is the deployment name.")
            .WithTitle("Azure OpenAI Chat Completions")
            .AddBaseUrl("Endpoint of the Azure OpenAI resource (the service appends /openai/deployments/{deployment}/chat/completions).")
            .AddApiKey("Key of the resource, sent in the api-key header.")
            .AddApiVersion("API version sent as the api-version query string, for example 2024-08-01-preview.", required: true)
            .AddChatCompletions()
            .AddReasoningEffort()
            .AddAzurePricing(),
        CanListModels: true);

    /// <summary>The deployments of the resource: see <see cref="AzureDeploymentList"/>.</summary>
    public override Task<LlmModelList> ListModelsAsync(LlmModelListRequest request, CancellationToken cancellationToken = default)
        => AzureDeploymentList.ListAsync(request, Name, cancellationToken);

    /// <inheritdoc />
    protected internal override string GetEndpoint(LlmRequest request)
    {
        var baseUrl = request.BaseUrl?.TrimEnd('/')
            ?? throw new InvalidOperationException("Azure OpenAI requires BaseUrl (the resource endpoint).");

        if (string.IsNullOrWhiteSpace(request.Model))
        {
            throw new InvalidOperationException("Azure OpenAI requires Model to be the deployment name.");
        }

        if (string.IsNullOrWhiteSpace(request.ApiVersion))
        {
            throw new InvalidOperationException(
                "Azure OpenAI requires ApiVersion (e.g. \"2024-08-01-preview\") - set it on the provider's " +
                "configuration entry.");
        }

        return $"{baseUrl}/openai/deployments/{Uri.EscapeDataString(request.Model)}/chat/completions" +
               $"?api-version={Uri.EscapeDataString(request.ApiVersion)}";
    }

    /// <inheritdoc />
    protected internal override void ConfigureAuthentication(HttpClient client, LlmRequest request)
    {
        client.DefaultRequestHeaders.Authorization = null;
        client.DefaultRequestHeaders.Remove("api-key");
        client.DefaultRequestHeaders.TryAddWithoutValidation("api-key", request.ApiKey ?? "");
    }
}
