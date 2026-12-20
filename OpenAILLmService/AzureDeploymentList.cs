using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Support;
using Newtonsoft.Json.Linq;

namespace OpenAILLmService;

/// <summary>
/// The listing shared by the Azure OpenAI services: a profile's <c>Model</c> is a deployment name, so the list is the
/// resource's deployments, <c>GET {BaseUrl}/openai/deployments?api-version=2022-12-01</c> with the <c>api-key</c> header.
/// Only deployments whose <c>status</c> is <c>succeeded</c> are returned, with the underlying model as description.
/// <c>/openai/v1/models</c> is not used: it lists the model catalogue, not the deployments.
/// </summary>
internal static class AzureDeploymentList
{
    /// <summary>The api-version of the deployments API (fixed: the provider's own ApiVersion may not offer it).</summary>
    internal const string ApiVersion = "2022-12-01";

    /// <exception cref="LlmModelListException">
    /// See <see cref="LlmModelListHttp"/>; a 404 or 400 (a resource where the deployments API no longer exists) is a
    /// <see cref="LlmModelListException.NotSupported"/> that asks to add the deployments by hand.
    /// </exception>
    internal static async Task<LlmModelList> ListAsync(LlmModelListRequest request, string serviceName, CancellationToken cancellationToken)
        => await ListAsync(request, serviceName, AzureRetailPrices.Shared, cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// The deployments, with the prices of their model from <paramref name="prices"/> (see <see cref="AzureRetailPrices"/>);
    /// a failure of the prices API leaves the list without prices.
    /// </summary>
    internal static async Task<LlmModelList> ListAsync(
        LlmModelListRequest request, string serviceName, AzureRetailPrices prices, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        string label = LlmModelListHttp.LabelOf(request, serviceName);
        Uri root = LlmModelListHttp.RequireHttpUrl(request.BaseUrl, label);
        Uri url = new(root.ToString().TrimEnd('/') + "/openai/deployments?api-version=" + ApiVersion);

        JToken body;
        try
        {
            body = await LlmModelListHttp.GetJsonAsync(request, url, message =>
            {
                message.Headers.TryAddWithoutValidation("api-key", request.ApiKey ?? "");
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (LlmModelListException ex) when (ex.Code == LlmModelListException.Failed
            && (ex.Message.Contains("HTTP 404", StringComparison.Ordinal) || ex.Message.Contains("HTTP 400", StringComparison.Ordinal)))
        {
            throw new LlmModelListException(
                LlmModelListException.NotSupported,
                $"The Azure OpenAI resource of provider '{label}' does not offer the deployments API; add the deployment names by hand.");
        }

        List<LlmModelInfo> models = [];
        foreach (JToken item in (body as JObject)?["data"] as JArray ?? [])
        {
            string? id = LlmModelListHttp.Text((item as JObject)?["id"]);
            if (string.IsNullOrWhiteSpace(id)
                || !string.Equals(LlmModelListHttp.Text(item["status"]), "succeeded", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string? model = LlmModelListHttp.Text(item["model"]);
            models.Add(new LlmModelInfo(id, string.IsNullOrWhiteSpace(model) || model == id ? null : model));
            if (models.Count >= LlmModelListHttp.MaxModels)
                break;
        }

        IReadOnlyList<LlmModelInfo> priced = await prices.AddPricesAsync(models, request, cancellationToken).ConfigureAwait(false);
        return new LlmModelList(LlmModelListHttp.Sorted(priced), LlmModelList.SourceApi);
    }
}
