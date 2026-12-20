using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Support;
using AITaskAgent.Resilience;
using Microsoft.Extensions.Logging;

namespace OpenAILLmService;

/// <summary>
/// Azure OpenAI Responses API. Two shapes, chosen by <see cref="LlmRequest.ApiVersion"/>:
/// <list type="bullet">
/// <item>empty: the v1 API, <c>{endpoint}/openai/v1/responses</c>, no <c>api-version</c>; <c>Model</c> is the deployment
/// name and travels in the body.</item>
/// <item>set: the legacy API, <c>{endpoint}/openai/responses?api-version=...</c>.</item>
/// </list>
/// Both authenticate with the <c>api-key</c> header.
/// </summary>
public sealed class AzureOpenAIResponsesLlmService(ILogger<AzureOpenAIResponsesLlmService> logger, RetryPolicy? retryPolicy = null)
    : OpenAIResponsesLlmService(logger, retryPolicy)
{
    /// <inheritdoc />
    public override string Name => "azure-openai-responses";

    /// <summary>
    /// The properties of an Azure OpenAI Responses provider: <c>BaseUrl</c> (the resource endpoint) is required,
    /// <c>ApiVersion</c> chooses the API shape (see the class remarks) and the key travels in the <c>api-key</c> header.
    /// A profile's <c>Model</c> is a deployment name; the listing returns the resource's deployments.
    /// </summary>
    public override LlmProviderDescription Describe() => new(
        OpenAIProviderSchemas.Create("Azure OpenAI Responses API. A profile's Model is the deployment name.")
            .WithTitle("Azure OpenAI Responses")
            .AddBaseUrl("Endpoint of the Azure OpenAI resource (the service appends /openai/v1/responses, or /openai/responses with an ApiVersion).")
            .AddApiKey("Key of the resource, sent in the api-key header.")
            .AddApiVersion("Empty: the v1 API, without api-version. Set: the legacy API, sent as the api-version query string.")
            .AddResponses()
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
            throw new InvalidOperationException("Azure OpenAI requires Model to be the deployment name.");

        return string.IsNullOrWhiteSpace(request.ApiVersion)
            ? $"{baseUrl}/openai/v1/responses"
            : $"{baseUrl}/openai/responses?api-version={Uri.EscapeDataString(request.ApiVersion)}";
    }

    /// <inheritdoc />
    protected internal override void ConfigureAuthentication(HttpClient client, LlmRequest request)
    {
        client.DefaultRequestHeaders.Authorization = null;
        client.DefaultRequestHeaders.Remove("api-key");
        client.DefaultRequestHeaders.TryAddWithoutValidation("api-key", request.ApiKey ?? "");
    }
}
