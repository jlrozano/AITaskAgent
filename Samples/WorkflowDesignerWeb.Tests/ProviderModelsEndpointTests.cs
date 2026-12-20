using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Engine;

namespace WorkflowDesignerWeb.Tests;

/// <summary>
/// <c>POST /api/packages/{id}/providers/{name}/models</c>, the service types and timeout defaults of the catalog and the
/// <c>errorType</c> of a failed run, over a fake provider: nothing leaves the process and the key is looked for in every
/// response and log line.
/// </summary>
public sealed class ProviderModelsEndpointTests : IDisposable
{
    private const string Key = "sk-web-SECRET-9876543210";
    private const string Password = "web models password";

    /// <summary>The fake provider: answers with whatever the test set in <see cref="_answer"/> and records the Authorization header.</summary>
    private sealed class FakeProvider(ProviderModelsEndpointTests test) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            test.Authorizations.Add(request.Headers.Authorization?.ToString() ?? string.Empty);
            return Task.FromResult(test._answer(request));
        }
    }

    private sealed class LogCapture : ILoggerProvider
    {
        private readonly StringBuilder _text = new();

        public string Text
        {
            get
            {
                lock (_text)
                {
                    return _text.ToString();
                }
            }
        }

        public ILogger CreateLogger(string categoryName) => new CaptureLogger(this);

        public void Dispose()
        {
        }

        private sealed class CaptureLogger(LogCapture owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (owner._text)
                {
                    owner._text.AppendLine(formatter(state, exception)).AppendLine(exception?.ToString());
                }
            }
        }
    }

    private readonly WebTestFactory _factory;
    private readonly WebApplicationFactory<Program> _web;
    private readonly LogCapture _logs = new();
    private readonly HttpClient _client;
    private Func<HttpRequestMessage, HttpResponseMessage> _answer = _ => new HttpResponseMessage(HttpStatusCode.OK);

    public ProviderModelsEndpointTests()
    {
        _factory = new WebTestFactory { RequireMasterKey = true };
        _web = _factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<ProviderModelCatalog>();
            services.AddSingleton(_ => new ProviderModelCatalog(new FakeProvider(this)));
            services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(_logs));
        }));
        _client = _web.CreateClient();
    }

    private List<string> Authorizations { get; } = [];

    public void Dispose()
    {
        _client.Dispose();
        _web.Dispose();
        _factory.Dispose();
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private async Task<string> PackageWithProviderAsync(string name, string serviceType = "openai", string? apiVersion = null)
    {
        Assert.Equal(HttpStatusCode.OK, (await _client.PostJsonAsync("/api/secrets/unlock", new { password = Password })).StatusCode);
        var id = await Pkg.CreateOpenAsync(_client, name);
        var provider = new JsonObject { ["ServiceType"] = serviceType, ["BaseUrl"] = "https://openrouter.ai/api/v1", ["ApiKey"] = Key };
        if (apiVersion != null)
        {
            provider["ApiVersion"] = apiVersion;
        }

        var config = new JsonObject { ["Providers"] = new JsonObject { ["Router"] = provider }, ["Profiles"] = new JsonObject() };
        Http.AssertConfigSaved(await _client.PutJsonAsync($"/api/packages/{id}/config", config.ToJsonString()));
        return id;
    }

    [Fact]
    public async Task The_backend_registers_the_catalog_without_help_from_the_test()
    {
        // The other tests replace the catalog with a double; the real host must register it, or the endpoint reads it as a request body (400).
        using WebTestFactory plain = new();
        using HttpClient client = plain.CreateClient();
        Assert.NotNull(plain.Services.GetService<ProviderModelCatalog>());
        var id = await Pkg.CreateOpenAsync(client, "models-registered");

        var response = await client.PostAsync($"/api/packages/{id}/providers/Nobody/models", null);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    private void AssertNoKey(string text) => Assert.DoesNotContain(Key, text + _logs.Text, StringComparison.Ordinal);

    [Fact]
    public async Task The_models_come_back_without_the_key_and_the_provider_is_asked_with_it()
    {
        var id = await PackageWithProviderAsync("models-ok");
        _answer = _ => Json("""{ "data": [ { "id": "b/free:model", "name": "B free" }, { "id": "a/model" } ] }""");

        var response = await _client.PostAsync($"/api/packages/{id}/providers/Router/models", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        var body = JsonNode.Parse(text)!;
        Assert.Equal("api", body["source"]!.GetValue<string>());
        Assert.Equal(["a/model", "b/free:model"], body["models"]!.AsArray().Select(m => m!["name"]!.GetValue<string>()));
        Assert.Equal("B free", body["models"]![1]!["displayName"]!.GetValue<string>());
        Assert.Equal($"Bearer {Key}", Assert.Single(Authorizations));
        AssertNoKey(text);
        AssertNoKey(await (await _client.GetAsync($"/api/packages/{id}/config")).Content.ReadAsStringAsync());

        // The second call within a minute is answered from the cache.
        var again = (await (await _client.PostAsync($"/api/packages/{id}/providers/Router/models", null)).ReadJsonAsync())!;
        Assert.Equal("cache", again["source"]!.GetValue<string>());
        Assert.Single(Authorizations);
    }

    [Theory]
    [InlineData(401, "models_unauthorized")]
    [InlineData(500, "models_failed")]
    public async Task A_provider_failure_is_a_502_with_a_code_and_no_key(int providerStatus, string code)
    {
        var id = await PackageWithProviderAsync("models-fail" + providerStatus);
        _answer = _ => Json($$"""{ "error": "bad key {{Key}}" }""", (HttpStatusCode)providerStatus);

        var response = await _client.PostAsync($"/api/packages/{id}/providers/Router/models", null);

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        Assert.Equal(code, JsonNode.Parse(text)!["code"]!.GetValue<string>());
        AssertNoKey(text);
    }

    [Fact]
    public async Task What_cannot_be_asked_is_a_422_and_an_unknown_provider_a_404()
    {
        // A service type with no model listing is refused before anything is asked.
        var other = await PackageWithProviderAsync("models-other", serviceType: "something-else");
        var unsupported = await _client.PostAsync($"/api/packages/{other}/providers/Router/models", null);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unsupported.StatusCode);
        Assert.Equal("models_not_supported", (await unsupported.ReadJsonAsync())!["code"]!.GetValue<string>());

        var missing = await _client.PostAsync($"/api/packages/{other}/providers/Nope/models", null);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Empty(Authorizations);

        // Azure lists its deployments; a resource without the deployments API (404) is the same 422, after one call.
        var id = await PackageWithProviderAsync("models-azure", serviceType: "azure-openai", apiVersion: "2024-08-01-preview");
        _answer = _ => Json("""{ "error": { "code": "404" } }""", HttpStatusCode.NotFound);
        var azure = await _client.PostAsync($"/api/packages/{id}/providers/Router/models", null);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, azure.StatusCode);
        Assert.Equal("models_not_supported", (await azure.ReadJsonAsync())!["code"]!.GetValue<string>());
        Assert.Single(Authorizations);
    }

    [Fact]
    public async Task Locked_secrets_answer_423_like_a_run()
    {
        var id = await PackageWithProviderAsync("models-locked");
        _answer = _ => Json("""{ "data": [] }""");
        Assert.Equal(HttpStatusCode.OK, (await _client.PostAsync("/api/secrets/lock", null)).StatusCode);

        var response = await _client.PostAsync($"/api/packages/{id}/providers/Router/models", null);

        Assert.Equal((HttpStatusCode)423, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        Assert.Equal("secrets_locked", JsonNode.Parse(text)!["code"]!.GetValue<string>());
        Assert.Empty(Authorizations);
        AssertNoKey(text);
    }

    [Fact]
    public async Task The_catalog_carries_the_service_types_and_the_timeout_defaults()
    {
        var catalog = (await (await _client.GetAsync("/api/catalog")).ReadJsonAsync())!;
        var types = catalog["llm"]!["serviceTypes"]!.AsArray();
        Assert.Equal(["openai", "openrouter", "azure-openai", "gemini", "claude-code"], types.Select(t => t!["name"]!.GetValue<string>()));
        Assert.Equal([true, true, true, true, true], types.Select(t => t!["listsModels"]!.GetValue<bool>()));
        var timeouts = catalog["timeouts"]!;
        Assert.Equal(1800, timeouts["defaultWorkflowSeconds"]!.GetValue<int>());
        Assert.Equal(300, timeouts["defaultStepSeconds"]!.GetValue<int>());
        Assert.Contains("GroupStep", timeouts["containerTags"]!.AsArray().Select(t => t!.GetValue<string>()));
    }

    [Fact]
    public async Task The_catalog_carries_the_schema_and_the_flags_of_each_service_type()
    {
        var catalog = (await (await _client.GetAsync("/api/catalog")).ReadJsonAsync())!;
        var types = catalog["llm"]!["serviceTypes"]!.AsArray();
        Assert.All(types, t =>
        {
            Assert.Equal(["name", "listsModels", "allowsCustomModel", "schema"], t!.AsObject().Select(p => p.Key));
            // An object, not text; its property names are the configuration keys, untouched by the API's camelCase.
            Assert.IsType<JsonObject>(t["schema"]!["properties"]);
            Assert.Equal("BaseUrl", t["schema"]!["properties"]!["BaseUrl"]!["x-path"]!.GetValue<string>());
        });

        JsonNode Type(string name) => types.Single(t => t!["name"]!.GetValue<string>() == name)!;
        string[] Required(string name) => [.. (Type(name)["schema"]!["required"] as JsonArray ?? []).Select(r => r!.GetValue<string>())];

        Assert.Contains("BaseUrl", Required("openrouter"));
        Assert.Equal(["ApiVersion", "BaseUrl"], Required("azure-openai").Order(StringComparer.Ordinal));
        Assert.Empty(Required("claude-code"));
        // Chat completions speaks to many vendors: without BaseUrl a compatible provider's key would reach OpenAI.
        Assert.Contains("BaseUrl", Required("openai"));
        var key = Type("openrouter")["schema"]!["properties"]!["ApiKey"]!;
        Assert.True(key["x-secret"]!.GetValue<bool>());
        Assert.Equal(["provider"], key["x-scope"]!.AsArray().Select(s => s!.GetValue<string>()));
        Assert.Equal("Inference.MaxTokens", Type("openai")["schema"]!["properties"]!["MaxTokens"]!["x-path"]!.GetValue<string>());
        Assert.False(Type("claude-code")["schema"]!["properties"]!.AsObject().ContainsKey("ApiKey"));
        Assert.Equal("claude", Type("claude-code")["schema"]!["properties"]!["BaseUrl"]!["default"]!.GetValue<string>());
        Assert.True(Type("claude-code")["allowsCustomModel"]!.GetValue<bool>());
        Assert.False(Type("gemini")["schema"]!["additionalProperties"]!.GetValue<bool>());
    }

    [Fact]
    public async Task A_listing_brings_the_window_and_the_prices_the_provider_reports_and_never_the_key()
    {
        var id = await PackageWithProviderAsync("models-priced", serviceType: "openrouter");
        _answer = _ => Json("""
            { "data": [
                { "id": "v/priced", "name": "Priced", "context_length": 128000, "pricing": { "prompt": "0.0000025", "completion": "0.00001", "input_cache_read": "0.00000125" } },
                { "id": "v/bare" } ] }
            """);

        var response = await _client.PostAsync($"/api/packages/{id}/providers/Router/models", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        var models = JsonNode.Parse(text)!["models"]!.AsArray();
        Assert.Equal(["name"], models[0]!.AsObject().Select(p => p.Key));
        Assert.Equal(
            ["name", "displayName", "contextWindow", "inputPricePerMillion", "outputPricePerMillion", "cachedInputPricePerMillion"],
            models[1]!.AsObject().Select(p => p.Key));
        Assert.Equal(128000, models[1]!["contextWindow"]!.GetValue<int>());
        Assert.Equal(2.5m, models[1]!["inputPricePerMillion"]!.GetValue<decimal>());
        Assert.Equal(10m, models[1]!["outputPricePerMillion"]!.GetValue<decimal>());
        Assert.Equal(1.25m, models[1]!["cachedInputPricePerMillion"]!.GetValue<decimal>());
        Assert.Equal($"Bearer {Key}", Assert.Single(Authorizations));
        AssertNoKey(text);
    }

    [Fact]
    public async Task A_provider_is_saved_as_the_schema_of_its_service_allows_and_ProfileDefaults_round_trips()
    {
        var id = await Pkg.CreateOpenAsync(_client, "schema-config");
        const string config = """
            { "Providers": { "Code": { "ServiceType": "claude-code" } },
              "Profiles": { "default": { "Provider": "Code", "Model": "sonnet" } },
              "ProfileDefaults": { "Inference": { "MaxTokens": 4000, "UseStreaming": true, "Options": { "Effort": "high" } } } }
            """;

        Http.AssertConfigSaved(await _client.PutJsonAsync($"/api/packages/{id}/config", config));

        var shown = (await (await _client.GetAsync($"/api/packages/{id}/config")).ReadJsonAsync())!;
        Assert.Equal(["ServiceType"], shown["Providers"]!["Code"]!.AsObject().Select(p => p.Key));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(config)!["ProfileDefaults"], shown["ProfileDefaults"]));

        // Its models are the service's fixed list: nothing is asked.
        var listed = (await (await _client.PostAsync($"/api/packages/{id}/providers/Code/models", null)).ReadJsonAsync())!;
        Assert.Equal("builtin", listed["source"]!.GetValue<string>());
        Assert.Equal(["haiku", "opus", "sonnet"], listed["models"]!.AsArray().Select(m => m!["name"]!.GetValue<string>()));
        Assert.Empty(Authorizations);
    }

    [Theory]
    [InlineData("""{ "Providers": { "Router": { "ServiceType": "openrouter" } }, "Profiles": {} }""", "Provider 'Router' has no BaseUrl (required by service type 'openrouter').")]
    [InlineData("""{ "Providers": {}, "Profiles": {}, "ProfileDefaults": { "Inference": { "Temperature": "hot" } } }""", "ProfileDefaults.Inference.Temperature must be a number.")]
    [InlineData("""{ "Providers": {}, "Profiles": {}, "ProfileDefaults": { "Provider": "x" } }""", "ProfileDefaults.Provider is not a known setting (Inference).")]
    public async Task A_configuration_the_engine_would_refuse_is_a_422_that_names_what_is_wrong(string config, string expected)
    {
        var id = await Pkg.CreateOpenAsync(_client, "schema-invalid-" + Guid.NewGuid().ToString("N")[..8]);

        var invalid = await _client.PutJsonAsync($"/api/packages/{id}/config", config);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        var errors = (await invalid.ReadJsonAsync())!.ToJsonString(new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        Assert.Contains(expected, errors, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_invalid_timeouts_section_is_a_422()
    {
        var id = await Pkg.CreateOpenAsync(_client, "timeouts-web");
        var invalid = await _client.PutJsonAsync($"/api/packages/{id}/config", """{ "Providers": {}, "Profiles": {}, "Timeouts": { "DefaultStepTimeout": 0 } }""");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        Assert.Contains("Timeouts.DefaultStepTimeout", await invalid.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        Http.AssertConfigSaved(await _client.PutJsonAsync($"/api/packages/{id}/config",
            """{ "Providers": {}, "Profiles": {}, "Timeouts": { "DefaultWorkflowTimeout": 600, "Steps": { "ScriptStep": 20 } } }"""));
        var shown = (await (await _client.GetAsync($"/api/packages/{id}/config")).ReadJsonAsync())!;
        Assert.Equal(600, shown["Timeouts"]!["DefaultWorkflowTimeout"]!.GetValue<int>());
        Assert.Equal(20, shown["Timeouts"]!["Steps"]!["ScriptStep"]!.GetValue<int>());
    }

    [Fact]
    public async Task A_run_cut_by_its_step_limit_reports_the_timeout_and_its_type_in_the_result_and_the_events()
    {
        const string yaml = "name: slow\nsteps:\n  - id: slow\n    type: ScriptStep\n    timeoutMs: 60000\n    script: |\n      const end = Date.now() + 8000; while (Date.now() < end) { }\n      return 1;\n";
        var id = Pkg.Ensure(_factory.Workspace, "slow-web", yaml, """{ "Providers": {}, "Profiles": {}, "Timeouts": { "Steps": { "ScriptStep": 1 } } }""");

        var runId = await Http.StartRunAsync(_client, $$"""{ "package": "{{id}}", "source": "saved", "input": {} }""");
        var info = await Http.WaitRunAsync(_client, runId);

        Assert.Equal("failed", info["status"]!.GetValue<string>());
        Assert.Equal("Timeout", info["errorType"]!.GetValue<string>());
        Assert.Equal("Step slow exceeded its limit of 1 s", info["error"]!.GetValue<string>());

        using var stream = await _client.GetStreamAsync($"/api/runs/{runId}/events");
        var events = await Sse.ReadAsync(stream, m => m.Type == "run.failed");
        var completed = events.Single(m => m.Type == "step.completed" && m.Data["stepId"]!.GetValue<string>() == "slow");
        Assert.Equal("Timeout", completed.Data["data"]!["errorType"]!.GetValue<string>());
        Assert.Equal("Timeout", events.Single(m => m.Type == "run.failed").Data["data"]!["errorType"]!.GetValue<string>());
    }
}
