using AITaskAgent.Configuration;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.Steps;
using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Results;
using AITaskAgent.LLM.Steps;
using AITaskAgent.LLM.Support;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;
using NJsonSchema;
using System.Net;
using System.Text;

namespace AITaskAgent.Tests;

/// <summary>
/// A service describes the provider entries that use it (<see cref="ILlmService.Describe"/>): the binder of
/// <c>AITaskAgent:LlmProviders</c> validates each provider against that schema instead of demanding a BaseUrl from all
/// of them, the profile defaults (<c>ProfileDefaults</c>) sit between the provider's and the profile's inference, and the model
/// listing goes through one HTTP helper whose failures never carry a key or a body. No network: fake handlers only.
/// </summary>
public sealed class LlmProviderDescriptionTests
{
    /// <summary>A service that overrides nothing: the default interface members.</summary>
    private class PlainService : ILlmService
    {
        public virtual string Name => "plain";
        public Task<LlmResult> InvokeAsync(LlmRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(LlmResult.Success([]));
        public IAsyncEnumerable<LlmStreamChunk> InvokeStreamingAsync(LlmRequest request, CancellationToken cancellationToken = default)
            => AsyncEnumerable.Empty<LlmStreamChunk>();
        public int EstimateTokenCount(string text) => text.Length / 4;
        public int GetMaxContextTokens(string? model = null) => 8192;
    }

    /// <summary>A service that runs a program: no URL needed, a default path, one required option and a few declared ones.</summary>
    private sealed class DescribedService : PlainService, ILlmService
    {
        public override string Name => "described";

        public LlmProviderDescription Describe()
        {
            JsonSchema schema = LlmProviderSchema.Create("Test service.", additionalOptions: false)
                .AddBaseUrl("Path of the program.", required: false, defaultValue: "program")
                .AddApiVersion("Version.", required: true)
                .AddInference(nameof(LlmInferenceSettings.MaxTokens));
            schema.AddOption("Dirs", JsonObjectType.Array, "Folders.", LlmProviderSchema.AllScopes);
            schema.AddOption("Mode", JsonObjectType.String, "Mode.", LlmProviderSchema.AllScopes);
            schema.RequiredProperties.Add(schema.AddOption("Tenant", JsonObjectType.String, "Tenant.").Name);
            return new LlmProviderDescription(schema, CanListModels: false, AllowsCustomModel: false);
        }
    }

    /// <summary>A double that answers null, as a loose mock of the interface does.</summary>
    private sealed class NullDescribingService : PlainService, ILlmService
    {
        public override string Name => "nulls";
        public LlmProviderDescription Describe() => null!;
    }

    private const string Llm = "AITaskAgent:LlmProviders";

    private static LlmEnvironment Environment(Dictionary<string, string?> values)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
        services.AddSingleton<ILlmService, PlainService>();
        services.AddSingleton<ILlmService, DescribedService>();
        services.AddSingleton<ILlmService, NullDescribingService>();
        services.AddAITaskAgent();
        using var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IOptions<LlmEnvironment>>().Value;
    }

    private static Dictionary<string, string?> Described(Dictionary<string, string?>? extra = null)
    {
        var values = new Dictionary<string, string?>
        {
            [$"{Llm}:Providers:D:ServiceType"] = "described",
            [$"{Llm}:Providers:D:ApiVersion"] = "v2",
            [$"{Llm}:Providers:D:Inference:Options:Tenant"] = "acme",
            [$"{Llm}:Profiles:default:Provider"] = "D",
            [$"{Llm}:Profiles:default:Model"] = "m"
        };
        foreach (var (key, value) in extra ?? [])
        {
            // A null value removes the key: a key with a null value is still a child of its section.
            if (value == null)
            {
                values.Remove(key);
            }
            else
            {
                values[key] = value;
            }
        }

        return values;
    }

    // ───────────────────────── default members ─────────────────────────

    [Fact]
    public void A_service_that_overrides_nothing_describes_the_generic_provider()
    {
        LlmProviderDescription description = ((ILlmService)new PlainService()).Describe();
        JsonSchema schema = description.Schema;

        Assert.False(description.CanListModels);
        Assert.True(description.AllowsCustomModel);
        Assert.Equal(new[] { "BaseUrl" }, schema.RequiredProperties);
        Assert.Equal(LlmProviderSchema.ProviderOnly, LlmProviderSchema.ScopesOf(schema.Properties["BaseUrl"]));
        Assert.True(LlmProviderSchema.IsSecret(schema.Properties["ApiKey"]));
        Assert.False(LlmProviderSchema.IsSecret(schema.Properties["BaseUrl"]));
        Assert.Contains("ApiVersion", schema.Properties.Keys);

        // Every typed property of LlmInferenceSettings, each at Inference.<Name>.
        foreach (string name in LlmProviderSchema.InferenceProperties)
        {
            Assert.Equal("Inference." + name, LlmProviderSchema.PathOf(schema.Properties[name]));
            Assert.Contains(LlmProviderSchema.ProfileScope, LlmProviderSchema.ScopesOf(schema.Properties[name]));
        }

        Assert.Equal(10, LlmProviderSchema.InferenceProperties.Count);
        Assert.DoesNotContain(LlmProviderSchema.StepScope, LlmProviderSchema.ScopesOf(schema.Properties["JsonSupport"]));
        Assert.Contains(LlmProviderSchema.StepScope, LlmProviderSchema.ScopesOf(schema.Properties["Temperature"]));
    }

    [Fact]
    public async Task A_service_that_overrides_nothing_cannot_list_models()
    {
        var ex = await Assert.ThrowsAsync<LlmModelListException>(
            () => ((ILlmService)new PlainService()).ListModelsAsync(new LlmModelListRequest { BaseUrl = "https://example.test", ApiKey = "sk-secret" }));

        Assert.Equal(LlmModelListException.NotSupported, ex.Code);
        Assert.Equal("models_not_supported", ex.Code);
        Assert.Contains("'plain'", ex.Message);
        Assert.DoesNotContain("sk-secret", ex.Message);
    }

    [Fact]
    public async Task The_keywords_survive_the_json_of_the_schema()
    {
        JsonSchema original = new DescribedService().Describe().Schema;
        string json = original.ToJson();
        JObject parsed = JObject.Parse(json);

        Assert.Equal("Inference.Options.Dirs", (string?)parsed["properties"]!["Dirs"]!["x-path"]);
        Assert.Equal(new[] { "provider", "profile", "step" }, parsed["properties"]!["Dirs"]!["x-scope"]!.Select(v => (string)v!));
        Assert.Equal(new[] { "provider" }, parsed["properties"]!["BaseUrl"]!["x-scope"]!.Select(v => (string)v!));
        Assert.Equal("program", (string?)parsed["properties"]!["BaseUrl"]!["default"]);
        Assert.False((bool)parsed["additionalProperties"]!);
        Assert.Equal(new[] { "ApiVersion", "Tenant" }, parsed["required"]!.Select(v => (string)v!));

        // And they read back the same from a schema parsed from that JSON, which is what a host that received it has.
        JsonSchema back = await JsonSchema.FromJsonAsync(json);
        Assert.Equal("Inference.Options.Dirs", LlmProviderSchema.PathOf(back.Properties["Dirs"]));
        Assert.Equal(LlmProviderSchema.AllScopes, LlmProviderSchema.ScopesOf(back.Properties["Dirs"]));

        JsonSchema generic = await JsonSchema.FromJsonAsync(LlmProviderSchema.Generic().ToJson());
        Assert.True(LlmProviderSchema.IsSecret(generic.Properties["ApiKey"]));
        Assert.True((bool)JObject.Parse(LlmProviderSchema.Generic().ToJson())["properties"]!["ApiKey"]!["x-secret"]!);
    }

    // ───────────────────────── binding against the schema ─────────────────────────

    [Theory]
    [InlineData("plain")]
    [InlineData("nulls")]
    public void A_provider_of_a_service_that_describes_nothing_still_needs_a_BaseUrl(string serviceType)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Environment(new()
        {
            [$"{Llm}:Providers:P1:ServiceType"] = serviceType,
            [$"{Llm}:Profiles:default:Provider"] = "P1",
            [$"{Llm}:Profiles:default:Model"] = "m"
        }));

        Assert.Equal("LLM provider 'P1' has no BaseUrl configured.", ex.Message);
    }

    [Fact]
    public void A_provider_of_a_service_that_describes_nothing_binds_as_before()
    {
        var provider = Environment(new()
        {
            [$"{Llm}:Providers:P1:ServiceType"] = "plain",
            [$"{Llm}:Providers:P1:BaseUrl"] = "https://example.test",
            [$"{Llm}:Providers:P1:ApiKey"] = "k",
            [$"{Llm}:Profiles:default:Provider"] = "P1",
            [$"{Llm}:Profiles:default:Model"] = "m"
        }).Providers["P1"];

        Assert.Equal("https://example.test", provider.BaseUrl);
        Assert.Equal("k", provider.ApiKey);
        Assert.Null(provider.ApiVersion);
        Assert.Null(provider.Inference);
    }

    [Fact]
    public void A_provider_without_BaseUrl_gets_the_default_of_its_service()
    {
        var environment = Environment(Described());

        Assert.Equal("program", environment.Providers["D"].BaseUrl);
        Assert.Equal("v2", environment.Providers["D"].ApiVersion);
    }

    [Fact]
    public void A_configured_BaseUrl_wins_over_the_default()
    {
        var environment = Environment(Described(new() { [$"{Llm}:Providers:D:BaseUrl"] = "C:/tools/program.exe" }));

        Assert.Equal("C:/tools/program.exe", environment.Providers["D"].BaseUrl);
    }

    [Fact]
    public void A_missing_required_property_names_the_provider_and_the_property()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Environment(Described(new() { [$"{Llm}:Providers:D:ApiVersion"] = null })));

        Assert.Equal("LLM provider 'D' has no ApiVersion configured.", ex.Message);
    }

    [Fact]
    public void A_required_inference_option_may_come_from_the_provider_the_profile_or_the_profile_defaults()
    {
        // From the provider (the base case of Described()).
        Assert.Equal("acme", Environment(Described()).Providers["D"].Inference!.GetOption<string>("Tenant"));

        // From nobody: the message names the provider, the property and who uses the provider.
        var ex = Assert.Throws<InvalidOperationException>(() => Environment(Described(new() { [$"{Llm}:Providers:D:Inference:Options:Tenant"] = null })));
        Assert.Contains("'D'", ex.Message);
        Assert.Contains("Inference.Options.Tenant", ex.Message);
        Assert.Contains("profile 'default'", ex.Message);

        // From the profile.
        var fromProfile = Environment(Described(new()
        {
            [$"{Llm}:Providers:D:Inference:Options:Tenant"] = null,
            [$"{Llm}:Profiles:default:Inference:Options:Tenant"] = "profile-tenant"
        }));
        Assert.Equal("profile-tenant", fromProfile.Profiles["default"].Inference!.GetOption<string>("Tenant"));

        // From the profile defaults.
        var fromDefaults = Environment(Described(new()
        {
            [$"{Llm}:Providers:D:Inference:Options:Tenant"] = null,
            [$"{Llm}:ProfileDefaults:Inference:Options:Tenant"] = "default-tenant"
        }));
        Assert.Equal("default-tenant", fromDefaults.Profiles["default"].Inference!.GetOption<string>("Tenant"));
    }

    // ───────────────────────── profile defaults ─────────────────────────

    [Fact]
    public void Without_profile_defaults_a_profile_keeps_exactly_its_own_inference()
    {
        var environment = Environment(Described(new()
        {
            [$"{Llm}:Profiles:other:Provider"] = "D",
            [$"{Llm}:Profiles:other:Model"] = "m",
            [$"{Llm}:Profiles:other:Inference:MaxTokens"] = "100"
        }));

        Assert.Null(environment.ProfileDefaults);
        Assert.Null(environment.Profiles["default"].Inference);
        Assert.Equal(100, environment.Profiles["other"].Inference!.MaxTokens);
        Assert.Single(environment.Profiles["other"].Inference!.Options.Properties());
    }

    [Fact]
    public void Profile_defaults_reach_a_profile_under_its_own_values_and_only_for_what_its_service_declares()
    {
        var environment = Environment(Described(new()
        {
            [$"{Llm}:ProfileDefaults:Inference:MaxTokens"] = "500",
            [$"{Llm}:ProfileDefaults:Inference:Temperature"] = "0.3",          // not declared by 'described'
            [$"{Llm}:ProfileDefaults:Inference:Options:Mode"] = "default-mode",
            [$"{Llm}:ProfileDefaults:Inference:Options:Dirs:0"] = "a",
            [$"{Llm}:ProfileDefaults:Inference:Options:reasoning_effort"] = "low", // not declared by 'described'
            [$"{Llm}:Profiles:default:Inference:Options:mode"] = "profile-mode",      // another spelling of the same key
            [$"{Llm}:Profiles:default:Inference:Options:Dirs:0"] = "b",
            [$"{Llm}:Profiles:plain:Provider"] = "P",
            [$"{Llm}:Profiles:plain:Model"] = "m",
            [$"{Llm}:Providers:P:ServiceType"] = "plain",
            [$"{Llm}:Providers:P:BaseUrl"] = "https://example.test"
        }));

        Assert.Equal(0.3f, environment.ProfileDefaults!.Inference!.Temperature);

        LlmInferenceSettings described = environment.Profiles["default"].Inference!;
        Assert.Equal(500, described.MaxTokens);                        // the default, the profile sets none
        Assert.Equal("profile-mode", described.GetOption<string>("Mode")); // the profile wins
        Assert.Single(described.Options.Properties(), p => p.Name.Equals("mode", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(new[] { "a", "b" }, described.GetOption<List<string>>("Dirs")); // arrays are united, as between provider and profile
        Assert.Null(described.Temperature);                            // the service does not declare it: left out, no error
        Assert.Null(described.GetOption<string>("reasoning_effort"));

        // The generic service declares the typed properties and no free option.
        LlmInferenceSettings plain = environment.Profiles["plain"].Inference!;
        Assert.Equal(0.3f, plain.Temperature);
        Assert.Equal(500, plain.MaxTokens);
        Assert.Null(plain.GetOption<string>("Mode"));
        Assert.Null(plain.GetOption<string>("reasoning_effort"));
    }

    [Fact]
    public void Profile_defaults_also_reach_the_fallbacks()
    {
        var environment = Environment(Described(new()
        {
            [$"{Llm}:ProfileDefaults:Inference:MaxTokens"] = "500",
            [$"{Llm}:Profiles:default:Fallbacks:0:Provider"] = "D",
            [$"{Llm}:Profiles:default:Fallbacks:0:Model"] = "m2",
            [$"{Llm}:Profiles:default:Fallbacks:1:Provider"] = "D",
            [$"{Llm}:Profiles:default:Fallbacks:1:Model"] = "m3",
            [$"{Llm}:Profiles:default:Fallbacks:1:Inference:MaxTokens"] = "50"
        }));

        var fallbacks = environment.Profiles["default"].Fallbacks!;
        Assert.Equal(500, fallbacks[0].Inference!.MaxTokens);
        Assert.Equal(50, fallbacks[1].Inference!.MaxTokens);
    }

    private sealed class ProbeStep(LlmAgent agent)
        : StatelessTemplateLlmStep<LlmStringStepResult, LlmStringStepResult>("Probe", agent, templateProvider: null, promptTemplateString: "{{Input}}")
    {
        public Task<LlmRequest> BuildAsync() =>
            BuildLlmRequestAsync(
                new LlmStringStepResult(new EmptyStep("Seed")) { Content = "hi" },
                new LlmPipelineContext(),
                new ConversationContext(),
                CancellationToken.None);
    }

    [Fact]
    public async Task The_request_of_a_step_resolves_provider_then_profile_defaults_then_profile()
    {
        var environment = Environment(new()
        {
            [$"{Llm}:Providers:P:ServiceType"] = "plain",
            [$"{Llm}:Providers:P:BaseUrl"] = "https://example.test",
            [$"{Llm}:Providers:P:Inference:MaxTokens"] = "100",
            [$"{Llm}:Providers:P:Inference:Temperature"] = "0.1",
            [$"{Llm}:Providers:P:Inference:TopP"] = "0.9",
            [$"{Llm}:Providers:P:Inference:UseStreaming"] = "true",
            [$"{Llm}:ProfileDefaults:Inference:MaxTokens"] = "200",
            [$"{Llm}:ProfileDefaults:Inference:Temperature"] = "0.2",
            [$"{Llm}:ProfileDefaults:Inference:RequestTimeoutSeconds"] = "30",
            [$"{Llm}:Profiles:default:Provider"] = "P",
            [$"{Llm}:Profiles:default:Model"] = "m",
            [$"{Llm}:Profiles:default:Inference:MaxTokens"] = "300",
            [$"{Llm}:Profiles:bare:Provider"] = "P",
            [$"{Llm}:Profiles:bare:Model"] = "m"
        });

        LlmRequest request = await new ProbeStep(environment.GetAgent("default")).BuildAsync();
        Assert.Equal(300, request.MaxTokens);            // profile
        Assert.Equal(0.2f, request.Temperature);         // profile defaults over the provider
        Assert.Equal(30, request.RequestTimeoutSeconds); // profile defaults, nobody else sets it
        Assert.Equal(0.9f, request.TopP);                // provider, nobody above sets it
        Assert.True(request.UseStreaming);               // provider

        // A profile with no Inference of its own still gets the defaults over the provider.
        LlmRequest bare = await new ProbeStep(environment.GetAgent("bare")).BuildAsync();
        Assert.Equal(200, bare.MaxTokens);
        Assert.Equal(0.2f, bare.Temperature);
        Assert.Equal(0.9f, bare.TopP);
    }

    // ───────────────────────── the HTTP rules of a listing ─────────────────────────

    private sealed class FakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return respond(request, cancellationToken);
        }

        public static FakeHandler Answer(HttpStatusCode status, string body) =>
            new((_, _) => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") }));
    }

    private static readonly Uri Url = new("https://provider.test/v1/models");

    private static Task<JToken> Get(HttpMessageHandler handler, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        LlmModelListHttp.GetJsonAsync(
            new LlmModelListRequest { ApiKey = "sk-secret", Handler = handler, Timeout = timeout },
            Url,
            message => message.Headers.Add("Authorization", "Bearer sk-secret"),
            cancellationToken);

    [Fact]
    public async Task A_listing_reads_json_and_leaves_date_shaped_text_alone()
    {
        var handler = FakeHandler.Answer(HttpStatusCode.OK, """{"data":[{"id":"2024-10-21"}]}""");

        JToken body = await Get(handler);

        Assert.Equal("2024-10-21", LlmModelListHttp.Text(body["data"]![0]!["id"]));
        Assert.Equal("application/json", Assert.Single(handler.Requests).Headers.Accept.ToString());
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "models_unauthorized")]
    [InlineData(HttpStatusCode.Forbidden, "models_unauthorized")]
    [InlineData(HttpStatusCode.InternalServerError, "models_failed")]
    [InlineData(HttpStatusCode.Redirect, "models_failed")]
    public async Task A_failed_listing_says_only_the_status(HttpStatusCode status, string code)
    {
        // A provider's error body can quote the key it was sent.
        var handler = FakeHandler.Answer(status, """{"error":"Incorrect API key provided: sk-secret (body-marker)"}""");

        var ex = await Assert.ThrowsAsync<LlmModelListException>(() => Get(handler));

        Assert.Equal(code, ex.Code);
        Assert.Contains(((int)status).ToString(), ex.Message);
        Assert.DoesNotContain("sk-secret", ex.ToString());
        Assert.DoesNotContain("body-marker", ex.ToString());
        Assert.Null(ex.InnerException);
    }

    [Fact]
    public async Task A_body_that_is_not_json_or_is_too_large_fails_without_quoting_it()
    {
        var notJson = await Assert.ThrowsAsync<LlmModelListException>(() => Get(FakeHandler.Answer(HttpStatusCode.OK, "<html>sk-secret</html>")));
        Assert.Equal("models_failed", notJson.Code);
        Assert.DoesNotContain("sk-secret", notJson.ToString());
        Assert.DoesNotContain("html", notJson.ToString());

        var empty = await Assert.ThrowsAsync<LlmModelListException>(() => Get(FakeHandler.Answer(HttpStatusCode.OK, "")));
        Assert.Equal("models_failed", empty.Code);

        var large = await Assert.ThrowsAsync<LlmModelListException>(
            () => Get(FakeHandler.Answer(HttpStatusCode.OK, "\"" + new string('x', LlmModelListHttp.MaxBodyBytes + 1) + "\"")));
        Assert.Equal("models_failed", large.Code);
        Assert.Contains("too large", large.Message);
    }

    [Fact]
    public async Task A_network_error_and_a_timeout_are_unreachable_and_a_cancellation_stays_a_cancellation()
    {
        var broken = new FakeHandler((_, _) => throw new HttpRequestException("No such host: provider.test/v1/models?key=sk-secret"));
        var network = await Assert.ThrowsAsync<LlmModelListException>(() => Get(broken));
        Assert.Equal("models_unreachable", network.Code);
        Assert.DoesNotContain("provider.test", network.ToString());
        Assert.DoesNotContain("sk-secret", network.ToString());

        var hanging = new FakeHandler(async (_, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var slow = await Assert.ThrowsAsync<LlmModelListException>(() => Get(hanging, TimeSpan.FromMilliseconds(100)));
        Assert.Equal("models_unreachable", slow.Code);

        using var cancel = new CancellationTokenSource();
        cancel.CancelAfter(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Get(hanging, TimeSpan.FromSeconds(30), cancel.Token));
    }

    [Fact]
    public void A_BaseUrl_must_be_an_http_url()
    {
        Assert.Equal("https://a.test/v1", LlmModelListHttp.RequireHttpUrl(" https://a.test/v1 ", "P").ToString());

        foreach (string? bad in new[] { null, "", "  ", "claude", "C:/tools/claude.exe", "ftp://a.test" })
        {
            var ex = Assert.Throws<LlmModelListException>(() => LlmModelListHttp.RequireHttpUrl(bad, "P"));
            Assert.Equal("models_bad_config", ex.Code);
            Assert.Contains("'P'", ex.Message);
        }
    }

    [Fact]
    public void Prices_per_token_become_prices_per_million_and_unknown_ones_stay_unknown()
    {
        Assert.Equal(2.5m, LlmModelListHttp.PerMillionFromPerToken(new JValue("0.0000025")));
        Assert.Equal("2.5", LlmModelListHttp.PerMillionFromPerToken(new JValue("0.0000025"))!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(0m, LlmModelListHttp.PerMillionFromPerToken(new JValue("0")));
        Assert.Equal(15m, LlmModelListHttp.PerMillionFromPerToken(new JValue(0.000015m)));
        Assert.Null(LlmModelListHttp.PerMillionFromPerToken(new JValue("-1")));
        Assert.Null(LlmModelListHttp.PerMillionFromPerToken(new JValue("free")));
        Assert.Null(LlmModelListHttp.PerMillionFromPerToken(null));

        Assert.Equal(200_000, LlmModelListHttp.Tokens(new JValue(200000)));
        Assert.Null(LlmModelListHttp.Tokens(new JValue("200000")));
        Assert.Null(LlmModelListHttp.Tokens(new JValue(0)));
        Assert.Null(LlmModelListHttp.Tokens(new JValue(long.MaxValue)));
    }

    [Fact]
    public void A_listing_is_sorted_and_has_no_duplicates()
    {
        var models = LlmModelListHttp.Sorted([new("b"), new("A"), new("b", "second b"), new("c")]);

        Assert.Equal(new[] { "A", "b", "c" }, models.Select(m => m.Name));
        Assert.Null(models[1].DisplayName);
    }

    [Fact]
    public void A_listing_request_never_prints_its_key()
    {
        var request = new LlmModelListRequest { BaseUrl = "https://a.test", ApiKey = "sk-secret" };

        Assert.DoesNotContain("sk-secret", request.ToString());
    }
}
