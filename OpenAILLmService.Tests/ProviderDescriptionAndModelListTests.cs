using System.Net;
using System.Text;
using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Models;
using Microsoft.Extensions.Logging.Abstractions;
using NJsonSchema;

namespace OpenAILLmService.Tests;

/// <summary>
/// What each service of this assembly says about its provider entries (<see cref="ILlmService.Describe"/>) and the
/// listing of models (<see cref="ILlmService.ListModelsAsync"/>) against a fake handler: no request leaves the process.
/// The services are built with a logger alone, as a host that only wants to describe them does.
/// </summary>
public class ProviderDescriptionAndModelListTests
{
    private const string Key = "sk-secret-key";

    private sealed class FakeHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public List<(Uri Uri, string? Authorization)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.RequestUri!, request.Headers.Authorization?.ToString()));
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private static ILlmService OpenAI() => new OpenAILlmService(NullLogger<OpenAILlmService>.Instance);
    private static ILlmService Responses() => new OpenAIResponsesLlmService(NullLogger<OpenAIResponsesLlmService>.Instance);
    private static ILlmService OpenRouter() => new OpenRouterLlmService(NullLogger<OpenRouterLlmService>.Instance);
    private static ILlmService Azure() => new AzureOpenAILlmService(NullLogger<AzureOpenAILlmService>.Instance);
    private static ILlmService AzureResponses() => new AzureOpenAIResponsesLlmService(NullLogger<AzureOpenAIResponsesLlmService>.Instance);

    [Fact]
    public void Reasoning_effort_is_the_marked_reasoning_option_except_on_OpenRouter()
    {
        foreach (ILlmService service in new[] { OpenAI(), Azure(), Responses(), AzureResponses() })
        {
            JsonSchema schema = service.Describe().Schema;
            Assert.Equal("reasoning_effort", LlmProviderSchema.ReasoningKeyOf(schema));
            Assert.Equal(["none", "minimal", "low", "medium", "high", "xhigh"], LlmProviderSchema.ReasoningLevelsOf(schema.Properties["reasoning_effort"]));
            // Suggested, not closed: each model takes a subset and the value is sent as it is.
            Assert.Empty(schema.Properties["reasoning_effort"].Enumeration);
            Assert.Contains(LlmProviderSchema.ProfileScope, LlmProviderSchema.ScopesOf(schema.Properties["reasoning_effort"]));
        }

        Assert.Null(LlmProviderSchema.ReasoningKeyOf(OpenRouter().Describe().Schema));
    }

    public static TheoryData<string> Services() => ["openai", "openai-responses", "openrouter", "azure-openai", "azure-openai-responses"];

    private static ILlmService Service(string name) => name switch
    {
        "openai" => OpenAI(),
        "openai-responses" => Responses(),
        "openrouter" => OpenRouter(),
        "azure-openai" => Azure(),
        _ => AzureResponses()
    };

    // ───────────────────────── schemas ─────────────────────────

    [Theory]
    [MemberData(nameof(Services))]
    public void Every_property_has_a_location_and_a_scope_and_the_required_ones_exist(string name)
    {
        ILlmService service = Service(name);
        Assert.Equal(name, service.Name);
        JsonSchema schema = service.Describe().Schema;

        Assert.NotEmpty(schema.Properties);
        foreach ((string key, JsonSchemaProperty property) in schema.Properties)
        {
            string? path = LlmProviderSchema.PathOf(property);
            Assert.False(string.IsNullOrWhiteSpace(path), $"{name}: '{key}' has no x-path.");
            Assert.Equal(key, LlmProviderSchema.KeyOf(path!));
            Assert.True(
                path is "BaseUrl" or "ApiKey" or "ApiVersion" || path!.StartsWith("Inference.", StringComparison.Ordinal),
                $"{name}: '{key}' is at '{path}', which is not a location of the provider configuration.");

            var scopes = LlmProviderSchema.ScopesOf(property);
            Assert.NotEmpty(scopes);
            Assert.All(scopes, s => Assert.Contains(s, LlmProviderSchema.AllScopes));
            Assert.Contains(LlmProviderSchema.ProviderScope, scopes);
            if (!LlmProviderSchema.IsInferencePath(path!))
            {
                Assert.Equal(LlmProviderSchema.ProviderOnly, scopes);
            }

            Assert.False(string.IsNullOrWhiteSpace(property.Description), $"{name}: '{key}' has no description.");
        }

        Assert.All(schema.RequiredProperties, required => Assert.Contains(required, schema.Properties.Keys));
        Assert.True(LlmProviderSchema.IsSecret(schema.Properties["ApiKey"]));
        Assert.DoesNotContain("ApiKey", schema.RequiredProperties);

        // Nothing reads ToolSupport, so no service of this assembly declares it.
        Assert.DoesNotContain("ToolSupport", schema.Properties.Keys);
    }

    [Fact]
    public void Each_service_requires_what_its_code_demands()
    {
        // A compatible provider without BaseUrl would send its key to OpenAI: chat completions requires it, with no default.
        JsonSchema openai = OpenAI().Describe().Schema;
        Assert.Equal(new[] { "BaseUrl" }, openai.RequiredProperties);
        Assert.Null(openai.Properties["BaseUrl"].Default);
        Assert.DoesNotContain("ApiVersion", openai.Properties.Keys);

        JsonSchema responses = Responses().Describe().Schema;
        Assert.Empty(responses.RequiredProperties);
        Assert.Equal(OpenAILlmService.DefaultBaseUrl, responses.Properties["BaseUrl"].Default);

        // The default of the base class is OpenAI's own API: OpenRouter must say where it is.
        JsonSchema openrouter = OpenRouter().Describe().Schema;
        Assert.Equal(new[] { "BaseUrl" }, openrouter.RequiredProperties);
        Assert.Null(openrouter.Properties["BaseUrl"].Default);

        JsonSchema azure = Azure().Describe().Schema;
        Assert.Equal(new[] { "BaseUrl", "ApiVersion" }, azure.RequiredProperties);

        // Empty ApiVersion is the v1 API there.
        JsonSchema azureResponses = AzureResponses().Describe().Schema;
        Assert.Equal(new[] { "BaseUrl" }, azureResponses.RequiredProperties);
        Assert.Contains("ApiVersion", azureResponses.Properties.Keys);
    }

    [Fact]
    public void Each_service_declares_the_inference_properties_it_reads()
    {
        string[] transport =
        [
            "UseStreaming", "JsonSupport", "RequestTimeoutSeconds", "StreamingInactivityTimeoutSeconds",
            OpenAILlmService.StreamingNoProgressTimeoutSecondsKey, OpenAILlmService.MaxConcurrentRequestsKey, OpenAILlmService.RetryMaxAttemptsKey,
            OpenAILlmService.RetryInitialDelaySecondsKey, OpenAILlmService.RetryMaxDelaySecondsKey
        ];

        foreach (ILlmService chat in new[] { OpenAI(), OpenRouter(), Azure() })
        {
            var keys = chat.Describe().Schema.Properties.Keys;
            Assert.All((string[])[.. transport, "Temperature", "TopP", "MaxTokens", "Stop", "UseMaxCompletionTokens"], key => Assert.Contains(key, keys));
        }

        foreach (ILlmService responses in new[] { Responses(), AzureResponses() })
        {
            var keys = responses.Describe().Schema.Properties.Keys;
            Assert.All((string[])[.. transport, "Temperature", "TopP", "MaxTokens", "reasoning_effort", "reasoning_summary", "reasoning", "verbosity"], key => Assert.Contains(key, keys));
            // The Responses body takes neither: BuildResponsesRequestBody never writes them.
            Assert.DoesNotContain("Stop", keys);
            Assert.DoesNotContain("UseMaxCompletionTokens", keys);
        }

        JsonSchema schema = OpenAI().Describe().Schema;
        Assert.Equal(300, schema.Properties["RequestTimeoutSeconds"].Default);
        Assert.Equal(120, schema.Properties["StreamingInactivityTimeoutSeconds"].Default);
        Assert.Equal(300, schema.Properties[OpenAILlmService.StreamingNoProgressTimeoutSecondsKey].Default);
        Assert.Equal("Inference.Options.StreamingNoProgressTimeoutSeconds",
            LlmProviderSchema.PathOf(schema.Properties[OpenAILlmService.StreamingNoProgressTimeoutSecondsKey]));
        Assert.Equal(LlmProviderSchema.AllScopes,
            LlmProviderSchema.ScopesOf(schema.Properties[OpenAILlmService.StreamingNoProgressTimeoutSecondsKey]));
        Assert.Equal(OpenAILlmService.DefaultMaxConcurrentRequests, schema.Properties[OpenAILlmService.MaxConcurrentRequestsKey].Default);
        Assert.Equal(OpenAILlmService.DefaultRetryMaxAttempts, schema.Properties[OpenAILlmService.RetryMaxAttemptsKey].Default);
        Assert.Equal("Inference.Options.MaxConcurrentRequests", LlmProviderSchema.PathOf(schema.Properties[OpenAILlmService.MaxConcurrentRequestsKey]));
        Assert.Equal("Inference.Temperature", LlmProviderSchema.PathOf(schema.Properties["Temperature"]));
        // The gate is created once per base URL and model: not a step's to change.
        Assert.Equal(LlmProviderSchema.ProviderAndProfile, LlmProviderSchema.ScopesOf(schema.Properties[OpenAILlmService.MaxConcurrentRequestsKey]));
        Assert.Equal(LlmProviderSchema.AllScopes, LlmProviderSchema.ScopesOf(schema.Properties[OpenAILlmService.RetryMaxAttemptsKey]));
        // Unknown options are forwarded to the API, not ignored.
        Assert.True(schema.AllowAdditionalProperties);
    }

    [Fact]
    public void Models_are_listed_by_the_services_whose_api_has_a_list_and_any_model_may_be_typed()
    {
        Assert.True(OpenAI().Describe().CanListModels);
        Assert.True(Responses().Describe().CanListModels);
        Assert.True(OpenRouter().Describe().CanListModels);
        Assert.True(Azure().Describe().CanListModels);
        Assert.True(AzureResponses().Describe().CanListModels);

        // None of them checks a model against its list: the API is what rejects an unknown one.
        Assert.All(new[] { OpenAI(), Responses(), OpenRouter(), Azure(), AzureResponses() }, s => Assert.True(s.Describe().AllowsCustomModel));
    }

    // ───────────────────────── listing ─────────────────────────

    [Fact]
    public async Task OpenAI_lists_the_ids_of_its_models_with_the_key_as_bearer()
    {
        var handler = new FakeHandler(HttpStatusCode.OK, """
            {"object":"list","data":[
              {"id":"gpt-b","object":"model","owned_by":"openai"},
              {"id":"gpt-a","name":"GPT A"},
              {"id":"gpt-a","name":"duplicate"},
              {"id":"same","name":"same"},
              {"object":"model"},
              "not an object"
            ]}
            """);

        LlmModelList list = await OpenAI().ListModelsAsync(new LlmModelListRequest { BaseUrl = "https://api.example.test/v1/", ApiKey = Key, Handler = handler });

        Assert.Equal(LlmModelList.SourceApi, list.Source);
        Assert.Equal(new[] { "gpt-a", "gpt-b", "same" }, list.Models.Select(m => m.Name));
        Assert.Equal("GPT A", list.Models[0].DisplayName);
        Assert.Null(list.Models[1].DisplayName);
        Assert.Null(list.Models[2].DisplayName);
        // The OpenAI protocol returns neither prices nor context windows, and none is made up.
        Assert.All(list.Models, m =>
        {
            Assert.Null(m.ContextWindow);
            Assert.Null(m.InputPricePerMillion);
            Assert.Null(m.OutputPricePerMillion);
            Assert.Null(m.CachedInputPricePerMillion);
        });

        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://api.example.test/v1/models", request.Uri.ToString());
        Assert.Equal("Bearer " + Key, request.Authorization);
    }

    [Fact]
    public async Task Without_BaseUrl_chat_completions_lists_nothing_and_sends_nothing()
    {
        // No fallback to OpenAI: a compatible provider's key must not reach another vendor.
        var handler = new FakeHandler(HttpStatusCode.OK, """{"data":[{"id":"local"}]}""");

        var error = await Assert.ThrowsAsync<LlmModelListException>(() => OpenAI().ListModelsAsync(new LlmModelListRequest { ApiKey = Key, Handler = handler }));

        Assert.Equal(LlmModelListException.BadConfig, error.Code);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Without_BaseUrl_and_key_the_responses_service_asks_its_default_api_with_no_authorization()
    {
        var handler = new FakeHandler(HttpStatusCode.OK, """{"data":[{"id":"local"}]}""");

        LlmModelList list = await Responses().ListModelsAsync(new LlmModelListRequest { Handler = handler });

        Assert.Equal("local", Assert.Single(list.Models).Name);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://api.openai.com/v1/models", request.Uri.ToString());
        Assert.Null(request.Authorization);
    }

    [Fact]
    public async Task The_responses_service_lists_like_the_chat_one()
    {
        var handler = new FakeHandler(HttpStatusCode.OK, """{"data":[{"id":"gpt-5"}]}""");

        LlmModelList list = await Responses().ListModelsAsync(new LlmModelListRequest { BaseUrl = "https://api.example.test/v1", ApiKey = Key, Handler = handler });

        Assert.Equal("gpt-5", Assert.Single(list.Models).Name);
        Assert.Equal("https://api.example.test/v1/models", Assert.Single(handler.Requests).Uri.ToString());
    }

    [Fact]
    public async Task OpenRouter_also_brings_the_context_window_and_the_prices_its_api_returns()
    {
        var handler = new FakeHandler(HttpStatusCode.OK, """
            {"data":[
              {"id":"vendor/priced","name":"Vendor: Priced","context_length":200000,
               "pricing":{"prompt":"0.000003","completion":"0.000015","input_cache_read":"0.0000003","request":"0"}},
              {"id":"vendor/free","name":"Vendor: Free","context_length":8192,"pricing":{"prompt":"0","completion":"0"}},
              {"id":"router/auto","pricing":{"prompt":"-1","completion":"-1"}},
              {"id":"vendor/bare"}
            ]}
            """);

        LlmModelList list = await OpenRouter().ListModelsAsync(new LlmModelListRequest { BaseUrl = "https://openrouter.test/api/v1", ApiKey = Key, Handler = handler });

        Assert.Equal(new[] { "router/auto", "vendor/bare", "vendor/free", "vendor/priced" }, list.Models.Select(m => m.Name));
        Assert.Equal("https://openrouter.test/api/v1/models", Assert.Single(handler.Requests).Uri.ToString());

        LlmModelInfo priced = list.Models[3];
        Assert.Equal("Vendor: Priced", priced.DisplayName);
        Assert.Equal(200_000, priced.ContextWindow);
        Assert.Equal(3m, priced.InputPricePerMillion);
        Assert.Equal(15m, priced.OutputPricePerMillion);
        Assert.Equal(0.3m, priced.CachedInputPricePerMillion);

        LlmModelInfo free = list.Models[2];
        Assert.Equal(0m, free.InputPricePerMillion);
        Assert.Equal(0m, free.OutputPricePerMillion);
        Assert.Null(free.CachedInputPricePerMillion);

        // A negative price marks one that varies: unknown, not a number to compute a cost with.
        LlmModelInfo auto = list.Models[0];
        Assert.Null(auto.InputPricePerMillion);
        Assert.Null(auto.OutputPricePerMillion);
        Assert.Null(auto.ContextWindow);

        LlmModelInfo bare = list.Models[1];
        Assert.Null(bare.InputPricePerMillion);
        Assert.Null(bare.ContextWindow);
    }

    [Fact]
    public async Task OpenRouter_without_BaseUrl_is_a_bad_configuration_not_a_call_to_another_vendor()
    {
        var handler = new FakeHandler(HttpStatusCode.OK, """{"data":[]}""");

        var ex = await Assert.ThrowsAsync<LlmModelListException>(
            () => OpenRouter().ListModelsAsync(new LlmModelListRequest { ProviderName = "Router", ApiKey = Key, Handler = handler }));

        Assert.Equal(LlmModelListException.BadConfig, ex.Code);
        Assert.Contains("'Router'", ex.Message);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("azure-openai")]
    [InlineData("azure-openai-responses")]
    public async Task Azure_lists_the_succeeded_deployments_with_the_api_key_header(string name)
    {
        var handler = new HeaderHandler(HttpStatusCode.OK, """
            {"data":[
              {"id":"gpt4o-prod","model":"gpt-4o","status":"succeeded"},
              {"id":"broken","model":"gpt-4o","status":"failed"},
              {"id":"same","model":"same","status":"succeeded"},
              {"model":"no-id","status":"succeeded"}
            ]}
            """);

        LlmModelList list = await Service(name).ListModelsAsync(new LlmModelListRequest { BaseUrl = "https://res.openai.azure.test/", ApiKey = Key, Handler = handler });

        Assert.Equal(LlmModelList.SourceApi, list.Source);
        Assert.Equal(new[] { "gpt4o-prod", "same" }, list.Models.Select(m => m.Name));
        Assert.Equal("gpt-4o", list.Models[0].DisplayName);
        Assert.Null(list.Models[1].DisplayName);
        var (uri, apiKey, authorization) = Assert.Single(handler.Requests, r => r.Uri.Host == "res.openai.azure.test");
        // The prices of the listing (AzureRetailPrices) go to the public prices API, without the key.
        Assert.All(handler.Requests.Where(r => r.Uri.Host != "res.openai.azure.test"), r => Assert.Null(r.ApiKey));
        Assert.Equal("https://res.openai.azure.test/openai/deployments?api-version=2022-12-01", uri.ToString());
        Assert.Equal(Key, apiKey);
        Assert.Null(authorization);
    }

    [Theory]
    [InlineData("azure-openai", HttpStatusCode.NotFound)]
    [InlineData("azure-openai-responses", HttpStatusCode.BadRequest)]
    public async Task Azure_without_the_deployments_api_asks_to_add_them_by_hand(string name, HttpStatusCode status)
    {
        var handler = new HeaderHandler(status, "{\"error\":\"" + Key + "\"}");

        var ex = await Assert.ThrowsAsync<LlmModelListException>(
            () => Service(name).ListModelsAsync(new LlmModelListRequest { ProviderName = "Az", BaseUrl = "https://res.openai.azure.test", ApiKey = Key, Handler = handler }));

        Assert.Equal(LlmModelListException.NotSupported, ex.Code);
        Assert.Contains("'Az'", ex.Message);
        Assert.Contains("by hand", ex.Message);
        Assert.DoesNotContain(Key, ex.ToString());
    }

    private sealed class HeaderHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public List<(Uri Uri, string? ApiKey, string? Authorization)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.RequestUri!, request.Headers.TryGetValues("api-key", out var v) ? v.Single() : null, request.Headers.Authorization?.ToString()));
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "models_unauthorized")]
    [InlineData(HttpStatusCode.Forbidden, "models_unauthorized")]
    [InlineData(HttpStatusCode.TooManyRequests, "models_failed")]
    public async Task A_rejected_listing_never_carries_the_key_or_the_providers_body(HttpStatusCode status, string code)
    {
        var handler = new FakeHandler(status, "{\"error\":{\"message\":\"Incorrect API key provided: " + Key + ". body-marker\"}}");

        foreach (ILlmService service in new[] { OpenAI(), OpenRouter() })
        {
            var ex = await Assert.ThrowsAsync<LlmModelListException>(
                () => service.ListModelsAsync(new LlmModelListRequest { BaseUrl = "https://api.example.test/v1", ApiKey = Key, Handler = handler }));

            Assert.Equal(code, ex.Code);
            Assert.DoesNotContain(Key, ex.ToString());
            Assert.DoesNotContain("body-marker", ex.ToString());
            Assert.DoesNotContain("api.example.test", ex.ToString());
        }
    }

    [Fact]
    public async Task A_BaseUrl_that_is_not_a_url_is_a_bad_configuration()
    {
        var ex = await Assert.ThrowsAsync<LlmModelListException>(
            () => OpenAI().ListModelsAsync(new LlmModelListRequest { ProviderName = "Local", BaseUrl = "localhost:1234", ApiKey = Key }));

        Assert.Equal(LlmModelListException.BadConfig, ex.Code);
        Assert.Contains("'Local'", ex.Message);
        Assert.DoesNotContain(Key, ex.ToString());
    }
}
