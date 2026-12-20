using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Support;
using AITaskAgent.Resilience;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace OpenAILLmService;

/// <summary>
/// OpenRouter implementation. The chat-completions protocol is identical to OpenAI's, so today this
/// only adds the attribution headers OpenRouter's own dashboard reads (they used to be sent to every
/// vendor unconditionally by the base class, which leaked OpenRouter's identity into requests that
/// had nothing to do with it). This class is also the intended home for OpenRouter-specific concepts
/// that are not implemented yet - model routing/fallback preferences, per-generation cost lookups -
/// since those are OpenRouter's own product surface, never meaningful for another vendor.
/// </summary>
public sealed class OpenRouterLlmService(ILogger<OpenRouterLlmService> logger, RetryPolicy? retryPolicy = null)
    : OpenAILlmService(logger, retryPolicy)
{
    /// <inheritdoc />
    public override string Name => "openrouter";

    /// <summary>
    /// The properties of an OpenRouter provider: those of <see cref="OpenAILlmService"/>, with <c>BaseUrl</c> required
    /// (the default of the base class is OpenAI's own API, not OpenRouter's). The listing also brings what OpenRouter's
    /// API returns for each model: context window and prices.
    /// </summary>
    public override LlmProviderDescription Describe() => new(
        OpenAIProviderSchemas.Create("OpenRouter (OpenAI-compatible chat completions API).")
            .WithTitle("OpenRouter")
            .AddBaseUrl("Base URL of the OpenRouter API, up to the version segment (the service appends /chat/completions).")
            .AddApiKey("OpenRouter API key, sent as a bearer token.")
            .AddChatCompletions(),
        CanListModels: true);

    /// <summary>The provider's BaseUrl, with no default: OpenAI's own API is not OpenRouter's.</summary>
    protected internal override string? ModelListBaseUrl(LlmModelListRequest request) => request.BaseUrl;

    /// <summary>
    /// An entry of OpenRouter's <c>GET /models</c>: besides <c>id</c> and <c>name</c>, <c>context_length</c> (tokens) and
    /// <c>pricing</c>, whose <c>prompt</c>, <c>completion</c> and <c>input_cache_read</c> are USD per token written as
    /// strings (a negative value marks a price that varies, reported as unknown).
    /// </summary>
    protected internal override LlmModelInfo? ReadListedModel(JToken item)
    {
        if (base.ReadListedModel(item) is not { } model)
            return null;

        var pricing = item["pricing"] as JObject;
        return model with
        {
            ContextWindow = LlmModelListHttp.Tokens(item["context_length"]),
            InputPricePerMillion = LlmModelListHttp.PerMillionFromPerToken(pricing?["prompt"]),
            OutputPricePerMillion = LlmModelListHttp.PerMillionFromPerToken(pricing?["completion"]),
            CachedInputPricePerMillion = LlmModelListHttp.PerMillionFromPerToken(pricing?["input_cache_read"])
        };
    }

    /// <inheritdoc />
    protected internal override void ConfigureExtraHeaders(HttpClient client, LlmRequest request)
    {
        client.DefaultRequestHeaders.Remove("HTTP-Referer");
        client.DefaultRequestHeaders.Remove("X-Title");
        client.DefaultRequestHeaders.Add("HTTP-Referer", "https://github.com/AITaskFramework");
        client.DefaultRequestHeaders.Add("X-Title", "AITaskFramework");
    }
}
