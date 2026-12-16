using System.Net;
using System.Text;
using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Models;
using Microsoft.Extensions.Logging.Abstractions;
using NJsonSchema;

namespace GeminiLlmService.Tests;

/// <summary>
/// What the Gemini service says about its provider entries (<see cref="ILlmService.Describe"/>) and its listing of
/// models (<c>models.list</c>) against a fake handler: no request leaves the process and no SDK client is created.
/// </summary>
public class GeminiProviderDescriptionTests
{
    private const string Key = "AIza-secret-key";

    private sealed class FakeHandler(params (HttpStatusCode Status, string Body)[] script) : HttpMessageHandler
    {
        public List<(Uri Uri, string? ApiKey, string? Authorization)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var (status, body) = script[Math.Min(Requests.Count, script.Length - 1)];
            Requests.Add((
                request.RequestUri!,
                request.Headers.TryGetValues("x-goog-api-key", out var values) ? string.Join(",", values) : null,
                request.Headers.Authorization?.ToString()));
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private static ILlmService Service() => new GeminiLlmService(NullLogger<GeminiLlmService>.Instance);

    [Fact]
    public void EnableThinking_is_the_reasoning_option()
    {
        JsonSchema schema = Service().Describe().Schema;
        Assert.Equal("EnableThinking", LlmProviderSchema.ReasoningKeyOf(schema));
        Assert.Equal(["false", "true"], LlmProviderSchema.ReasoningLevelsOf(schema.Properties["EnableThinking"]));
    }

    [Fact]
    public void Every_property_has_a_location_and_a_scope_and_nothing_is_required()
    {
        LlmProviderDescription description = Service().Describe();
        JsonSchema schema = description.Schema;

        Assert.True(description.CanListModels);
        Assert.True(description.AllowsCustomModel);
        Assert.Empty(schema.RequiredProperties);
        Assert.Equal(GeminiLlmService.DefaultBaseUrl, schema.Properties["BaseUrl"].Default);
        Assert.True(LlmProviderSchema.IsSecret(schema.Properties["ApiKey"]));
        // Unknown options are ignored with a warning, not forwarded.
        Assert.False(schema.AllowAdditionalProperties);

        foreach ((string key, JsonSchemaProperty property) in schema.Properties)
        {
            string? path = LlmProviderSchema.PathOf(property);
            Assert.False(string.IsNullOrWhiteSpace(path), $"'{key}' has no x-path.");
            Assert.Equal(key, LlmProviderSchema.KeyOf(path!));
            var scopes = LlmProviderSchema.ScopesOf(property);
            Assert.Contains(LlmProviderSchema.ProviderScope, scopes);
            Assert.All(scopes, s => Assert.Contains(s, LlmProviderSchema.AllScopes));
            Assert.False(string.IsNullOrWhiteSpace(property.Description), $"'{key}' has no description.");
        }
    }

    [Fact]
    public void The_schema_declares_what_the_service_reads_and_nothing_it_ignores()
    {
        var keys = Service().Describe().Schema.Properties.Keys;

        Assert.All(
            new[]
            {
                "BaseUrl", "ApiKey", "ApiVersion", "Temperature", "TopP", "MaxTokens", "Stop", "UseStreaming", "JsonSupport",
                "TopK", "ThinkingConfig", "EnableThinking", "ThinkingBudget", "ChoiceCount",
                GeminiLlmService.RetryMaxAttemptsKey, GeminiLlmService.RetryInitialDelaySecondsKey, GeminiLlmService.RetryMaxDelaySecondsKey
            },
            key => Assert.Contains(key, keys));

        // The SDK call takes no per-request timeout from the settings, and the rest mean nothing to Gemini.
        Assert.All(
            new[] { "RequestTimeoutSeconds", "StreamingInactivityTimeoutSeconds", "UseMaxCompletionTokens", "ToolSupport", "MaxConcurrentRequests" },
            key => Assert.DoesNotContain(key, keys));

        JsonSchema schema = Service().Describe().Schema;
        Assert.Equal("Inference.Options.TopK", LlmProviderSchema.PathOf(schema.Properties["TopK"]));
        Assert.Equal(GeminiLlmService.DefaultRetryMaxAttempts, schema.Properties[GeminiLlmService.RetryMaxAttemptsKey].Default);
        Assert.Equal(new[] { "IncludeThoughts", "ThinkingBudget" }, schema.Properties["ThinkingConfig"].Properties.Keys);
    }

    [Fact]
    public async Task Lists_the_models_that_generate_content_page_by_page_with_their_context_window()
    {
        var handler = new FakeHandler(
            (HttpStatusCode.OK, """
                {"models":[
                  {"name":"models/gemini-b","displayName":"Gemini B","inputTokenLimit":1048576,"supportedGenerationMethods":["generateContent","countTokens"]},
                  {"name":"models/embedding-1","displayName":"Embedding","supportedGenerationMethods":["embedContent"]},
                  {"displayName":"no name"}
                ],"nextPageToken":"page 2"}
                """),
            (HttpStatusCode.OK, """
                {"models":[
                  {"name":"models/gemini-a","displayName":"gemini-a","inputTokenLimit":32768,"supportedGenerationMethods":["generateContent"]},
                  {"name":"tuned-no-methods"}
                ]}
                """));

        LlmModelList list = await Service().ListModelsAsync(
            new LlmModelListRequest { BaseUrl = "https://generativelanguage.test/", ApiKey = Key, Handler = handler });

        Assert.Equal(LlmModelList.SourceApi, list.Source);
        Assert.Equal(new[] { "gemini-a", "gemini-b", "tuned-no-methods" }, list.Models.Select(m => m.Name));
        Assert.Null(list.Models[0].DisplayName);
        Assert.Equal(32768, list.Models[0].ContextWindow);
        Assert.Equal("Gemini B", list.Models[1].DisplayName);
        Assert.Equal(1048576, list.Models[1].ContextWindow);
        // The Gemini API reports no price.
        Assert.All(list.Models, m =>
        {
            Assert.Null(m.InputPricePerMillion);
            Assert.Null(m.OutputPricePerMillion);
            Assert.Null(m.CachedInputPricePerMillion);
        });

        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal("https://generativelanguage.test/v1beta/models?pageSize=1000", handler.Requests[0].Uri.ToString());
        Assert.Equal("https://generativelanguage.test/v1beta/models?pageSize=1000&pageToken=page%202", handler.Requests[1].Uri.AbsoluteUri);
        // The key travels in its header, never in the URL or as a bearer token.
        Assert.All(handler.Requests, r =>
        {
            Assert.Equal(Key, r.ApiKey);
            Assert.Null(r.Authorization);
            Assert.DoesNotContain(Key, r.Uri.ToString());
        });
    }

    [Theory]
    [InlineData(null, null, "https://generativelanguage.googleapis.com/v1beta/models?pageSize=1000")]
    [InlineData(null, "v1alpha", "https://generativelanguage.googleapis.com/v1alpha/models?pageSize=1000")]
    [InlineData("https://proxy.test/gemini", null, "https://proxy.test/gemini/v1beta/models?pageSize=1000")]
    [InlineData("https://proxy.test/v1beta/", "v1alpha", "https://proxy.test/v1beta/models?pageSize=1000")]
    [InlineData("https://proxy.test/v1", null, "https://proxy.test/v1/models?pageSize=1000")]
    public async Task The_url_comes_from_the_BaseUrl_the_ApiVersion_or_the_defaults(string? baseUrl, string? apiVersion, string expected)
    {
        var handler = new FakeHandler((HttpStatusCode.OK, """{"models":[]}"""));

        LlmModelList list = await Service().ListModelsAsync(
            new LlmModelListRequest { BaseUrl = baseUrl, ApiVersion = apiVersion, ApiKey = Key, Handler = handler });

        Assert.Empty(list.Models);
        Assert.Equal(expected, Assert.Single(handler.Requests).Uri.ToString());
    }

    [Fact]
    public async Task Without_a_key_nothing_is_asked()
    {
        var handler = new FakeHandler((HttpStatusCode.OK, """{"models":[]}"""));

        var ex = await Assert.ThrowsAsync<LlmModelListException>(
            () => Service().ListModelsAsync(new LlmModelListRequest { ProviderName = "Google", ApiKey = "  ", Handler = handler }));

        Assert.Equal(LlmModelListException.NoKey, ex.Code);
        Assert.Contains("'Google'", ex.Message);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "models_unauthorized")]
    [InlineData(HttpStatusCode.BadRequest, "models_failed")]
    public async Task A_rejected_listing_never_carries_the_key_or_the_providers_body(HttpStatusCode status, string code)
    {
        var handler = new FakeHandler((status, "{\"error\":{\"message\":\"API key not valid: " + Key + " body-marker\"}}"));

        var ex = await Assert.ThrowsAsync<LlmModelListException>(
            () => Service().ListModelsAsync(new LlmModelListRequest { ApiKey = Key, Handler = handler }));

        Assert.Equal(code, ex.Code);
        Assert.DoesNotContain(Key, ex.ToString());
        Assert.DoesNotContain("body-marker", ex.ToString());
    }

    [Fact]
    public async Task A_listing_stops_at_the_page_limit()
    {
        // A server that always says there is another page.
        var handler = new FakeHandler((HttpStatusCode.OK, """{"models":[{"name":"models/m"}],"nextPageToken":"again"}"""));

        LlmModelList list = await Service().ListModelsAsync(new LlmModelListRequest { ApiKey = Key, Handler = handler });

        Assert.Equal("m", Assert.Single(list.Models).Name);
        Assert.Equal(AITaskAgent.LLM.Support.LlmModelListHttp.MaxPages, handler.Requests.Count);
    }
}
