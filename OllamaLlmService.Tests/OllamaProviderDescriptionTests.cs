using System.Net;
using System.Text;
using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Models;
using Microsoft.Extensions.Logging.Abstractions;
using NJsonSchema;

namespace AITaskAgent.Ollama.Tests;

/// <summary>
/// What the Ollama service says about its provider entries (<see cref="ILlmService.Describe"/>) and its listing of
/// models (<c>GET /api/tags</c>) against a fake handler: no request leaves the process.
/// </summary>
public class OllamaProviderDescriptionTests
{
    private sealed class FakeHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public List<(Uri Uri, string? Authorization)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.RequestUri!, request.Headers.Authorization?.ToString()));
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private static ILlmService Service() => new OllamaLlmService(NullLogger<OllamaLlmService>.Instance);

    [Fact]
    public void Think_is_the_reasoning_option_with_suggested_levels()
    {
        JsonSchema schema = Service().Describe().Schema;
        Assert.Equal("think", LlmProviderSchema.ReasoningKeyOf(schema));
        Assert.Equal(["false", "true", "low", "medium", "high"], LlmProviderSchema.ReasoningLevelsOf(schema.Properties["think"]));
        Assert.Empty(schema.Properties["think"].Enumeration);
    }

    [Fact]
    public void Every_property_has_a_location_and_a_scope_and_nothing_is_required()
    {
        LlmProviderDescription description = Service().Describe();
        JsonSchema schema = description.Schema;

        Assert.True(description.CanListModels);
        Assert.True(description.AllowsCustomModel);
        Assert.Empty(schema.RequiredProperties);
        Assert.Equal(OllamaLlmService.DefaultHost, schema.Properties["BaseUrl"].Default);
        Assert.True(LlmProviderSchema.IsSecret(schema.Properties["ApiKey"]));
        // Unknown options go to the request's options object.
        Assert.True(schema.AllowAdditionalProperties);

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
        JsonSchema schema = Service().Describe().Schema;
        var keys = schema.Properties.Keys;

        Assert.All(
            new[]
            {
                "BaseUrl", "ApiKey", "Temperature", "TopP", "MaxTokens", "Stop", "UseStreaming", "JsonSupport",
                "RequestTimeoutSeconds", "StreamingInactivityTimeoutSeconds",
                OllamaLlmService.NumCtxKey, OllamaLlmService.ContextTokensKey, "think", "keep_alive", "format"
            },
            key => Assert.Contains(key, keys));
        Assert.All(new[] { "ApiVersion", "UseMaxCompletionTokens", "ToolSupport", "MaxConcurrentRequests" }, key => Assert.DoesNotContain(key, keys));

        Assert.Equal("Inference.Options.num_ctx", LlmProviderSchema.PathOf(schema.Properties[OllamaLlmService.NumCtxKey]));
        Assert.Equal(600, schema.Properties["RequestTimeoutSeconds"].Default);
        Assert.Equal(300, schema.Properties["StreamingInactivityTimeoutSeconds"].Default);
    }

    [Theory]
    [InlineData(null, "http://localhost:11434/api/tags")]
    [InlineData("http://gpu-box:11434/v1/", "http://gpu-box:11434/api/tags")]
    [InlineData("http://gpu-box:11434/api", "http://gpu-box:11434/api/tags")]
    public async Task Lists_the_models_of_the_server(string? baseUrl, string expectedUrl)
    {
        var handler = new FakeHandler(HttpStatusCode.OK, """
            {"models":[
              {"name":"qwen3:14b","model":"qwen3:14b","size":9276198565,"details":{"family":"qwen3","parameter_size":"14.8B"}},
              {"name":"gemma3:4b","model":"gemma3:4b"},
              {"model":"no-name"}
            ]}
            """);

        LlmModelList list = await Service().ListModelsAsync(new LlmModelListRequest { BaseUrl = baseUrl, Handler = handler });

        Assert.Equal(LlmModelList.SourceApi, list.Source);
        Assert.Equal(new[] { "gemma3:4b", "qwen3:14b" }, list.Models.Select(m => m.Name));
        // Ollama reports neither a context window nor a price.
        Assert.All(list.Models, m =>
        {
            Assert.Null(m.DisplayName);
            Assert.Null(m.ContextWindow);
            Assert.Null(m.InputPricePerMillion);
            Assert.Null(m.OutputPricePerMillion);
        });

        var request = Assert.Single(handler.Requests);
        Assert.Equal(expectedUrl, request.Uri.ToString());
        Assert.Null(request.Authorization);
    }

    [Fact]
    public async Task A_key_travels_as_bearer_and_never_reaches_an_error()
    {
        const string key = "ollama-secret-key";
        var handler = new FakeHandler(HttpStatusCode.Unauthorized, "{\"error\":\"bad token " + key + " body-marker\"}");

        var ex = await Assert.ThrowsAsync<LlmModelListException>(
            () => Service().ListModelsAsync(new LlmModelListRequest { BaseUrl = "https://ollama.example.test", ApiKey = key, Handler = handler }));

        Assert.Equal(LlmModelListException.Unauthorized, ex.Code);
        Assert.Equal("Bearer " + key, Assert.Single(handler.Requests).Authorization);
        Assert.DoesNotContain(key, ex.ToString());
        Assert.DoesNotContain("body-marker", ex.ToString());
    }
}
