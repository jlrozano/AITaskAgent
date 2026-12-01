using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Engine;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesigner.Core.Tests;

/// <summary>Listing the models of a provider (<see cref="ProviderModelCatalog"/>) against a fake <see cref="HttpMessageHandler"/>: no network.</summary>
public sealed class ProviderModelCatalogTests
{
    private const string Key = "sk-test-SECRET-0123456789";

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<(Uri Url, string? Authorization, string? GoogleKey)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.RequestUri!, request.Headers.Authorization?.ToString(),
                request.Headers.TryGetValues("x-goog-api-key", out IEnumerable<string>? values) ? values.Single() : null));
            return Task.FromResult(answer(request));
        }
    }

    private sealed class HangingHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage();
        }
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static void UseProvider(TestWorkspace ws, string serviceType, string baseUrl, string apiKey = Key, string name = "P", string? apiVersion = null)
    {
        JsonObject provider = new() { ["ServiceType"] = serviceType, ["BaseUrl"] = baseUrl, ["ApiKey"] = apiKey };
        if (apiVersion != null)
        {
            provider["ApiVersion"] = apiVersion;
        }

        ws.Environment.Save(new JsonObject { ["Providers"] = new JsonObject { [name] = provider }, ["Roles"] = new JsonObject() });
    }

    [Fact]
    public async Task An_OpenAI_compatible_provider_is_asked_with_the_decrypted_key_and_its_models_come_back_sorted()
    {
        await using TestWorkspace ws = new();
        UseProvider(ws, "openai", "https://openrouter.ai/api/v1/");
        Assert.DoesNotContain(Key, File.ReadAllText(ws.Store.ConfigPath), StringComparison.Ordinal);
        FakeHandler handler = new(_ => Json("""
            { "data": [ { "id": "z-model" }, { "id": "meta/llama-3:free", "name": "Llama 3 (free)" }, { "id": "a-model", "name": "a-model" }, { "id": "" }, { "id": "z-model" } ] }
            """));

        ProviderModelsResult result = await new ProviderModelCatalog(handler).ListAsync(ws.Environment, "p");

        Assert.Equal("api", result.Source);
        Assert.Equal(["a-model", "meta/llama-3:free", "z-model"], result.Models.Select(m => m.Name));
        Assert.Equal("Llama 3 (free)", result.Models[1].DisplayName);
        Assert.Null(result.Models[0].DisplayName);
        (Uri url, string? authorization, _) = Assert.Single(handler.Requests);
        Assert.Equal("https://openrouter.ai/api/v1/models", url.ToString());
        Assert.Equal($"Bearer {Key}", authorization);
        Assert.DoesNotContain(Key, JsonSerializer.Serialize(result), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_variable_key_is_expanded_and_an_undefined_one_is_a_configuration_problem()
    {
        await using TestWorkspace ws = new();
        UseProvider(ws, "openai", "https://api.example.com/v1", "${WFD_TEST_KEY_UNDEFINED_XYZ}");
        FakeHandler handler = new(_ => Json("""{ "data": [] }"""));
        ProviderModelsException ex = await Assert.ThrowsAsync<ProviderModelsException>(() => new ProviderModelCatalog(handler).ListAsync(ws.Environment, "P"));
        Assert.Equal("models_bad_config", ex.Code);
        Assert.Contains("WFD_TEST_KEY_UNDEFINED_XYZ", ex.Message, StringComparison.Ordinal);
        Assert.Empty(handler.Requests);

        Environment.SetEnvironmentVariable("WFD_TEST_KEY_DEFINED_XYZ", "from-env");
        try
        {
            UseProvider(ws, "openai", "https://api.example.com/v1", "${WFD_TEST_KEY_DEFINED_XYZ}");
            await new ProviderModelCatalog(handler).ListAsync(ws.Environment, "P");
            Assert.Equal("Bearer from-env", Assert.Single(handler.Requests).Authorization);
        }
        finally
        {
            Environment.SetEnvironmentVariable("WFD_TEST_KEY_DEFINED_XYZ", null);
        }
    }

    [Fact]
    public async Task Gemini_lists_the_models_that_generate_content_through_every_page()
    {
        await using TestWorkspace ws = new();
        UseProvider(ws, "gemini", "https://generativelanguage.googleapis.com/");
        FakeHandler handler = new(request => request.RequestUri!.Query.Contains("pageToken=next%201", StringComparison.Ordinal)
            ? Json("""{ "models": [ { "name": "models/gemini-2.5-flash", "displayName": "Gemini 2.5 Flash", "supportedGenerationMethods": [ "generateContent" ] } ] }""")
            : Json("""
                { "models": [
                    { "name": "models/embedding-001", "displayName": "Embedding", "supportedGenerationMethods": [ "embedContent" ] },
                    { "name": "models/gemini-2.5-pro", "displayName": "Gemini 2.5 Pro", "supportedGenerationMethods": [ "generateContent", "countTokens" ] } ],
                  "nextPageToken": "next 1" }
                """));

        ProviderModelsResult result = await new ProviderModelCatalog(handler).ListAsync(ws.Environment, "P");

        Assert.Equal(["gemini-2.5-flash", "gemini-2.5-pro"], result.Models.Select(m => m.Name));
        Assert.Equal("Gemini 2.5 Flash", result.Models[0].DisplayName);
        Assert.Equal(2, handler.Requests.Count);
        Assert.All(handler.Requests, r =>
        {
            Assert.StartsWith("https://generativelanguage.googleapis.com/v1beta/models?pageSize=1000", r.Url.ToString(), StringComparison.Ordinal);
            Assert.Equal(Key, r.GoogleKey);
            Assert.DoesNotContain("key=", r.Url.Query, StringComparison.Ordinal);
        });
    }

    [Theory]
    [InlineData(401, "models_unauthorized")]
    [InlineData(403, "models_unauthorized")]
    [InlineData(500, "models_failed")]
    [InlineData(404, "models_failed")]
    public async Task A_provider_error_is_a_clear_error_that_never_carries_the_key_or_the_providers_body(int status, string code)
    {
        await using TestWorkspace ws = new();
        UseProvider(ws, "openai", "https://api.example.com/v1");
        FakeHandler handler = new(_ => Json($$"""{ "error": { "message": "Incorrect API key provided: {{Key}}" } }""", (HttpStatusCode)status));

        ProviderModelsException ex = await Assert.ThrowsAsync<ProviderModelsException>(() => new ProviderModelCatalog(handler).ListAsync(ws.Environment, "P"));

        Assert.Equal(code, ex.Code);
        Assert.Contains(status.ToString(), ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Key, ex.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("Incorrect", ex.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_network_failure_and_a_timeout_are_unreachable_without_the_url_or_the_key()
    {
        await using TestWorkspace ws = new();
        UseProvider(ws, "openai", "https://api.example.com/v1");
        FakeHandler broken = new(_ => throw new HttpRequestException($"No such host https://api.example.com/v1/models?key={Key}"));
        ProviderModelsException network = await Assert.ThrowsAsync<ProviderModelsException>(() => new ProviderModelCatalog(broken).ListAsync(ws.Environment, "P"));
        Assert.Equal("models_unreachable", network.Code);
        Assert.DoesNotContain(Key, network.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("api.example.com", network.Message, StringComparison.Ordinal);

        ProviderModelsException slow = await Assert.ThrowsAsync<ProviderModelsException>(
            () => new ProviderModelCatalog(new HangingHandler(), timeout: TimeSpan.FromMilliseconds(200)).ListAsync(ws.Environment, "P"));
        Assert.Equal("models_unreachable", slow.Code);
    }

    [Fact]
    public async Task A_caller_that_cancels_is_not_reported_as_a_provider_timeout()
    {
        await using TestWorkspace ws = new();
        UseProvider(ws, "openai", "https://api.example.com/v1");
        using CancellationTokenSource cancel = new(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new ProviderModelCatalog(new HangingHandler()).ListAsync(ws.Environment, "P", cancel.Token));
    }

    [Fact]
    public async Task A_service_without_a_listing_and_a_missing_provider_or_key_are_refused_before_any_request()
    {
        await using TestWorkspace ws = new();
        FakeHandler handler = new(_ => Json("{}"));
        ProviderModelCatalog catalog = new(handler);

        // Azure's schema requires an ApiVersion; its service says it lists no models.
        UseProvider(ws, "azure-openai", "https://x.openai.azure.com", apiVersion: "2024-08-01-preview");
        Assert.Equal("models_not_supported", (await Assert.ThrowsAsync<ProviderModelsException>(() => catalog.ListAsync(ws.Environment, "P"))).Code);

        UseProvider(ws, "something-else", "https://x.example");
        Assert.Equal("models_not_supported", (await Assert.ThrowsAsync<ProviderModelsException>(() => catalog.ListAsync(ws.Environment, "P"))).Code);

        UseProvider(ws, "gemini", "https://generativelanguage.googleapis.com/", apiKey: "");
        Assert.Equal("models_no_key", (await Assert.ThrowsAsync<ProviderModelsException>(() => catalog.ListAsync(ws.Environment, "P"))).Code);

        UseProvider(ws, "openai", "ftp://x.example");
        Assert.Equal("models_bad_config", (await Assert.ThrowsAsync<ProviderModelsException>(() => catalog.ListAsync(ws.Environment, "P"))).Code);

        await Assert.ThrowsAsync<KeyNotFoundException>(() => catalog.ListAsync(ws.Environment, "Nope"));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task An_empty_service_type_uses_the_provider_name_and_an_OpenAI_provider_without_key_is_asked_anyway()
    {
        await using TestWorkspace ws = new();
        ws.Environment.Save(new JsonObject
        {
            ["Providers"] = new JsonObject { ["OpenRouter"] = new JsonObject { ["BaseUrl"] = "https://openrouter.ai/api/v1" } },
            ["Roles"] = new JsonObject()
        });
        FakeHandler handler = new(_ => Json("""{ "data": [ { "id": "m" } ] }"""));
        ProviderModelsResult result = await new ProviderModelCatalog(handler).ListAsync(ws.Environment, "openrouter");
        Assert.Equal(["m"], result.Models.Select(m => m.Name));
        Assert.Null(Assert.Single(handler.Requests).Authorization);
    }

    [Fact]
    public async Task The_answer_is_cached_for_a_minute_per_service_url_and_key()
    {
        await using TestWorkspace ws = new();
        UseProvider(ws, "openai", "https://api.example.com/v1");
        FakeHandler handler = new(_ => Json("""{ "data": [ { "id": "m" } ] }"""));
        FakeTime clock = new();
        ProviderModelCatalog catalog = new(handler, clock: clock);

        Assert.Equal("api", (await catalog.ListAsync(ws.Environment, "P")).Source);
        Assert.Equal("cache", (await catalog.ListAsync(ws.Environment, "P")).Source);
        Assert.Single(handler.Requests);

        UseProvider(ws, "openai", "https://api.example.com/v1", "another-key");
        Assert.Equal("api", (await catalog.ListAsync(ws.Environment, "P")).Source);
        Assert.Equal(2, handler.Requests.Count);

        clock.Advance(TimeSpan.FromSeconds(61));
        Assert.Equal("api", (await catalog.ListAsync(ws.Environment, "P")).Source);
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task Locked_secrets_are_refused_like_a_run_and_nothing_is_requested()
    {
        const string password = "correct horse";
        await using TestWorkspace ws = new(keys: TestKeys.NewUnlocked(password), configure: o => o.RequireMasterKeyForNewSecrets = true);
        UseProvider(ws, "openai", "https://api.example.com/v1");
        Assert.Contains("enc:v2:", File.ReadAllText(ws.Store.ConfigPath), StringComparison.Ordinal);
        FakeHandler handler = new(_ => Json("""{ "data": [] }"""));

        ws.Keys.Lock();
        await Assert.ThrowsAsync<SecretsLockedException>(() => new ProviderModelCatalog(handler).ListAsync(ws.Environment, "P"));
        Assert.Empty(handler.Requests);

        ws.Keys.Unlock(password);
        await new ProviderModelCatalog(handler).ListAsync(ws.Environment, "P");
        Assert.Equal($"Bearer {Key}", Assert.Single(handler.Requests).Authorization);
    }

    [Fact]
    public async Task Claude_Code_answers_its_fixed_aliases_without_asking_anyone_or_reading_a_key()
    {
        await using TestWorkspace ws = new();
        // The BaseUrl of this service is the program's path, not a URL, and it has no key: neither stops the listing.
        UseProvider(ws, "claude-code", "claude", apiKey: "");
        FakeHandler handler = new(_ => Json("{}"));
        ProviderModelCatalog catalog = new(handler);

        ProviderModelsResult result = await catalog.ListAsync(ws.Environment, "P");

        Assert.Equal("builtin", result.Source);
        Assert.Equal(["haiku", "opus", "sonnet"], result.Models.Select(m => m.Name));
        Assert.All(result.Models, m => Assert.False(string.IsNullOrWhiteSpace(m.DisplayName)));
        Assert.Empty(handler.Requests);

        // A fixed list is the service's, not an answer of a provider: it is never served as "cache".
        Assert.Equal("builtin", (await catalog.ListAsync(ws.Environment, "P")).Source);

        // The provider as the service's schema allows it: no BaseUrl (the default is `claude`) and no ApiKey at all.
        ws.Environment.Save(new JsonObject
        {
            ["Providers"] = new JsonObject { ["Code"] = new JsonObject { ["ServiceType"] = "claude-code" } },
            ["Roles"] = new JsonObject()
        });
        Assert.Equal(["haiku", "opus", "sonnet"], (await catalog.ListAsync(ws.Environment, "Code")).Models.Select(m => m.Name));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task The_listing_is_the_services_own_and_brings_what_the_provider_reports()
    {
        await using TestWorkspace ws = new();
        UseProvider(ws, "openrouter", "https://openrouter.ai/api/v1");
        FakeHandler handler = new(_ => Json("""
            { "data": [
                { "id": "vendor/priced", "name": "Priced", "context_length": 200000,
                  "pricing": { "prompt": "0.000003", "completion": "0.000015", "input_cache_read": "0.0000003" } },
                { "id": "vendor/plain" } ] }
            """));

        ProviderModelsResult result = await new ProviderModelCatalog(handler).ListAsync(ws.Environment, "P");

        Assert.Equal("api", result.Source);
        ProviderModelDto plain = result.Models[0];
        ProviderModelDto priced = result.Models[1];
        Assert.Equal(("vendor/priced", "Priced", 200000), (priced.Name, priced.DisplayName, priced.ContextWindow));
        Assert.Equal((3m, 15m, 0.3m), (priced.InputPricePerMillion, priced.OutputPricePerMillion, priced.CachedInputPricePerMillion));
        Assert.Equal($"Bearer {Key}", Assert.Single(handler.Requests).Authorization);

        // What the provider does not report is left out of the JSON, and the key is nowhere in it.
        JsonObject json = (JsonObject)JsonNode.Parse(JsonSerializer.Serialize(result))!;
        Assert.Equal(["name"], json["models"]![0]!.AsObject().Select(p => p.Key));
        Assert.Equal(
            ["name", "displayName", "contextWindow", "inputPricePerMillion", "outputPricePerMillion", "cachedInputPricePerMillion"],
            json["models"]![1]!.AsObject().Select(p => p.Key));
        Assert.Equal(3m, json["models"]![1]!["inputPricePerMillion"]!.GetValue<decimal>());
        Assert.DoesNotContain(Key, json.ToJsonString(), StringComparison.Ordinal);
        Assert.Null(plain.ContextWindow);
    }

    [Fact]
    public async Task A_provider_without_BaseUrl_is_asked_at_the_default_of_its_service_when_it_has_one()
    {
        await using TestWorkspace ws = new();
        ws.Environment.Save(new JsonObject
        {
            ["Providers"] = new JsonObject
            {
                ["Open"] = new JsonObject { ["ServiceType"] = "openai", ["ApiKey"] = Key },
                ["Google"] = new JsonObject { ["ServiceType"] = "gemini", ["ApiKey"] = Key }
            },
            ["Roles"] = new JsonObject()
        });
        FakeHandler handler = new(request => request.RequestUri!.Host.Contains("google", StringComparison.Ordinal)
            ? Json("""{ "models": [ { "name": "models/g", "inputTokenLimit": 1000000, "supportedGenerationMethods": [ "generateContent" ] } ] }""")
            : Json("""{ "data": [ { "id": "o" } ] }"""));
        ProviderModelCatalog catalog = new(handler);

        Assert.Equal(["o"], (await catalog.ListAsync(ws.Environment, "Open")).Models.Select(m => m.Name));
        ProviderModelDto gemini = Assert.Single((await catalog.ListAsync(ws.Environment, "Google")).Models);
        Assert.Equal(("g", 1000000), (gemini.Name, gemini.ContextWindow));
        Assert.Equal(
            ["https://api.openai.com/v1/models", "https://generativelanguage.googleapis.com/v1beta/models?pageSize=1000"],
            handler.Requests.Select(r => r.Url.ToString()));
    }

    [Fact]
    public void Only_the_services_that_say_they_list_models_support_listing()
    {
        Assert.True(ProviderModelCatalog.Supports("openai"));
        Assert.True(ProviderModelCatalog.Supports("OpenRouter"));
        Assert.True(ProviderModelCatalog.Supports("gemini"));
        Assert.True(ProviderModelCatalog.Supports("claude-code"));
        Assert.False(ProviderModelCatalog.Supports("azure-openai"));
        Assert.False(ProviderModelCatalog.Supports(""));
        Assert.False(ProviderModelCatalog.Supports("unknown"));

        // No list of its own: what each known service answers in Describe().
        Assert.Equal(
            EngineServices.KnownLlmServices.Keys.Where(k => LlmServiceDescriptions.Describe(k).CanListModels),
            ProviderModelCatalog.SupportedServiceTypes);
        Assert.Equal(["openai", "openrouter", "gemini", "claude-code"], ProviderModelCatalog.SupportedServiceTypes);
    }

    private sealed class FakeTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 10, 18, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
