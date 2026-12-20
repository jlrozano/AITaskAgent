using AITaskAgent.Configuration;
using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace AITaskAgent.Tests;

/// <summary>
/// ILlmEnvironmentValidator runs the startup's own rules (LlmEnvironmentBinder) with a sink that collects: its first error
/// is the message the startup throws, and it reports every problem, plus what the startup accepts in silence.
/// </summary>
public sealed class LlmEnvironmentValidatorTests
{
    private const string Llm = "AITaskAgent:LlmProviders";

    private class StubService(string name) : ILlmService
    {
        public string Name => name;
        public Task<LlmResult> InvokeAsync(LlmRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(LlmResult.Success([]));
        public IAsyncEnumerable<LlmStreamChunk> InvokeStreamingAsync(LlmRequest request, CancellationToken cancellationToken = default)
            => AsyncEnumerable.Empty<LlmStreamChunk>();
        public int EstimateTokenCount(string text) => text.Length / 4;
        public int GetMaxContextTokens(string? model = null) => 8192;
        public virtual LlmProviderDescription Describe() => LlmProviderDescription.Generic;
    }

    /// <summary>No URL, a required option left to the profiles, only its listed models, other options ignored.</summary>
    private sealed class ClosedService() : StubService("closed-cli")
    {
        public override LlmProviderDescription Describe()
        {
            JsonSchema schema = LlmProviderSchema.Create("closed", additionalOptions: false)
                .AddBaseUrl("Executable.", required: false, defaultValue: "tool.exe");
            schema.AddProperty("Inference.Options.Effort", JsonObjectType.String, "Effort.", LlmProviderSchema.ProviderAndProfile, required: true);
            return new LlmProviderDescription(schema, CanListModels: true, AllowsCustomModel: false);
        }
    }

    private static ILlmService[] Services() => [new StubService("stub"), new StubService("openai-chat"), new StubService("openai-responses"), new ClosedService()];

    private static IConfiguration Config(Dictionary<string, string?> values)
        => new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(kv => $"{Llm}:{kv.Key}", kv => kv.Value)).Build();

    private static LlmEnvironmentValidationResult Validate(Dictionary<string, string?> values, LlmEnvironmentValidationOptions? options = null)
        => new LlmEnvironmentValidator(Services()).Validate(Config(values).GetSection(Llm), options);

    /// <summary>The message the startup throws, or null when it starts.</summary>
    private static string? StartupError(Dictionary<string, string?> values)
    {
        ServiceCollection services = new();
        services.AddSingleton(Config(values));
        foreach (ILlmService service in Services())
        {
            services.AddSingleton(service);
        }

        services.AddAITaskAgent();
        using ServiceProvider provider = services.BuildServiceProvider();
        try
        {
            _ = provider.GetRequiredService<IOptions<LlmEnvironment>>().Value;
            return null;
        }
        catch (InvalidOperationException ex)
        {
            return ex.Message;
        }
    }

    private static Dictionary<string, string?> Valid() => new()
    {
        ["Providers:P1:ServiceType"] = "stub",
        ["Providers:P1:BaseUrl"] = "https://example.test",
        ["Profiles:default:Provider"] = "P1",
        ["Profiles:default:Model"] = "m"
    };

    private static Dictionary<string, string?> With(params (string Key, string? Value)[] changes)
    {
        Dictionary<string, string?> values = Valid();
        foreach ((string key, string? value) in changes)
        {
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

    public static TheoryData<string> BrokenEnvironments() =>
    [
        "missing-base-url", "unknown-service", "ambiguous-service", "profile-without-provider", "profile-unknown-provider",
        "profile-without-model", "missing-default-profile", "fallback-unknown-provider", "fallback-without-model",
        "profile-inference-left-to-profiles", "several-at-once"
    ];

    private static Dictionary<string, string?> Broken(string name) => name switch
    {
        "missing-base-url" => With(("Providers:P1:BaseUrl", null)),
        "unknown-service" => With(("Providers:P1:ServiceType", "gemini")),
        "ambiguous-service" => With(("Providers:P1:ServiceType", "openai")),
        "profile-without-provider" => With(("Profiles:default:Provider", null)),
        "profile-unknown-provider" => With(("Profiles:default:Provider", "P2")),
        "profile-without-model" => With(("Profiles:default:Model", null)),
        "missing-default-profile" => With(("DefaultProfile", "writer")),
        "fallback-unknown-provider" => With(("FallbackProviders:0:Provider", "Ghost"), ("FallbackProviders:0:Model", "m")),
        "fallback-without-model" => With(("Profiles:default:Fallbacks:0:Provider", "P1")),
        "profile-inference-left-to-profiles" => With(("Providers:C:ServiceType", "closed-cli"), ("Profiles:c:Provider", "C"), ("Profiles:c:Model", "x")),
        _ => With(("Providers:P1:BaseUrl", null), ("Profiles:default:Model", null), ("Profiles:other:Provider", "Nope"), ("DefaultProfile", "writer"))
    };

    [Theory]
    [MemberData(nameof(BrokenEnvironments))]
    public void The_first_error_is_the_message_the_startup_throws(string name)
    {
        Dictionary<string, string?> values = Broken(name);

        string? startup = StartupError(values);
        LlmEnvironmentValidationResult result = Validate(values);

        Assert.NotNull(startup);
        Assert.False(result.IsValid);
        Assert.Equal(startup, result.Errors[0].Message);
    }

    [Fact]
    public void A_valid_environment_has_no_problems_and_starts()
    {
        Assert.Null(StartupError(Valid()));
        LlmEnvironmentValidationResult result = Validate(Valid());
        Assert.True(result.IsValid);
        Assert.Empty(result.Problems);
    }

    [Fact]
    public void A_missing_section_has_no_problems()
    {
        LlmEnvironmentValidationResult result = new LlmEnvironmentValidator(Services()).Validate(new ConfigurationBuilder().Build().GetSection(Llm));
        Assert.Same(LlmEnvironmentValidationResult.Valid, result);
    }

    [Fact]
    public void Every_error_is_reported_with_its_location()
    {
        LlmEnvironmentValidationResult result = Validate(Broken("several-at-once"));

        Assert.Equal(
            ["Providers:P1:BaseUrl", "Profiles:default", "Profiles:other:Provider", "DefaultProfile"],
            result.Errors.Select(e => e.Path).ToArray());
        Assert.Equal("LLM provider 'P1' has no BaseUrl configured.", result.Errors[0].Message);
        Assert.Contains("Available profiles: default, other.", result.Errors[3].Message);
    }

    [Fact]
    public void Users_of_a_provider_that_cannot_be_built_are_not_blamed_for_it()
    {
        LlmEnvironmentValidationResult result = Validate(With(("Providers:P1:ServiceType", "gemini")));

        LlmEnvironmentProblem error = Assert.Single(result.Errors);
        Assert.Equal("Providers:P1:ServiceType", error.Path);
    }

    [Fact]
    public void A_partial_service_name_is_a_warning()
    {
        LlmEnvironmentValidationResult result = Validate(With(("Providers:P1:ServiceType", "stu")));

        Assert.True(result.IsValid);
        LlmEnvironmentProblem warning = Assert.Single(result.Warnings);
        Assert.Equal("LLM provider 'P1' requests service type 'stu', resolved by partial name to 'stub'. Use the exact name.", warning.Message);
    }

    [Fact]
    public void A_model_the_provider_does_not_list_is_a_warning_for_an_open_service_and_an_error_for_a_closed_one()
    {
        LlmEnvironmentValidationResult open = Validate(With(("Providers:P1:Models:0:Name", "listed")));
        Assert.True(open.IsValid);
        Assert.Equal("LLM profile 'default' uses model 'm', which provider 'P1' does not list. Listed models: listed.", Assert.Single(open.Warnings).Message);

        LlmEnvironmentValidationResult closed = Validate(With(
            ("Providers:C:ServiceType", "closed-cli"), ("Providers:C:Models:0:Name", "only"), ("Providers:C:Inference:Options:Effort", "low"),
            ("Profiles:c:Provider", "C"), ("Profiles:c:Model", "other")));
        LlmEnvironmentProblem error = Assert.Single(closed.Errors);
        Assert.Equal("Profiles:c:Model", error.Path);
        Assert.Contains("does not list", error.Message);

        // The startup accepts it: the check is the validator's own.
        Assert.Null(StartupError(With(
            ("Providers:C:ServiceType", "closed-cli"), ("Providers:C:Models:0:Name", "only"), ("Providers:C:Inference:Options:Effort", "low"),
            ("Profiles:c:Provider", "C"), ("Profiles:c:Model", "other"))));
    }

    [Fact]
    public void What_the_startup_ignores_is_a_warning()
    {
        LlmEnvironmentValidationResult result = Validate(With(
            ("Providers:C:ServiceType", "closed-cli"), ("Providers:C:Inference:Options:Effort", "low"), ("Providers:C:Inference:Options:Bogus", "1"),
            ("Providers:P1:Inference:Temprature", "0.2")));

        Assert.True(result.IsValid);
        Assert.Contains(result.Warnings, w => w.Path == "Providers:C:Inference:Options:Bogus" && w.Message.Contains("will be ignored"));
        Assert.Contains(result.Warnings, w => w.Path == "Providers:P1:Inference:Temprature" && w.Message.Contains("not a typed inference setting"));
    }

    [Fact]
    public void A_typed_setting_of_the_wrong_type_is_an_error_the_startup_also_refuses()
    {
        Dictionary<string, string?> values = With(("Profiles:default:Inference:MaxTokens", "many"), ("Providers:P1:Inference:UseStreaming", "maybe"));

        LlmEnvironmentValidationResult result = Validate(values);

        Assert.Equal(["Providers:P1:Inference:UseStreaming", "Profiles:default:Inference:MaxTokens"], result.Errors.Select(e => e.Path).ToArray());
        Assert.Equal("LLM profile 'default': Inference.MaxTokens must be a whole number.", result.Errors[1].Message);
        Assert.ThrowsAny<Exception>(() => StartupError(values));
    }

    [Fact]
    public void A_variable_reference_is_a_value_present_and_is_not_type_checked_when_variables_are_not_expanded()
    {
        Dictionary<string, string?> values = With(
            ("Providers:P1:BaseUrl", "${LLM_VALIDATOR_TEST_UNSET_URL}"),
            ("Providers:P1:Inference:Temperature", "${LLM_VALIDATOR_TEST_UNSET_T}"),
            ("ProfileDefaults:Inference:MaxTokens", "${LLM_VALIDATOR_TEST_UNSET_M}"));

        LlmEnvironmentValidationResult literal = Validate(values, new LlmEnvironmentValidationOptions { ExpandEnvironmentVariables = false });
        Assert.Empty(literal.Problems);

        // Expanded as the startup does: the variable does not exist, so the number is the literal text.
        LlmEnvironmentValidationResult expanded = Validate(values);
        Assert.Equal(["Providers:P1:Inference:Temperature", "ProfileDefaults:Inference:MaxTokens"], expanded.Errors.Select(e => e.Path).ToArray());
    }

    [Fact]
    public void ProfileDefaults_take_only_typed_settings_and_Options()
    {
        LlmEnvironmentValidationResult result = Validate(With(
            ("ProfileDefaults:Other", "1"), ("ProfileDefaults:Inference:Whatever", "1"), ("ProfileDefaults:Inference:Options:x", "y")));

        Assert.Equal(["ProfileDefaults:Other", "ProfileDefaults:Inference:Whatever"], result.Errors.Select(e => e.Path).ToArray());
        Assert.Equal("ProfileDefaults.Other is not a known setting (Inference).", result.Errors[0].Message);
    }

    [Fact]
    public void A_required_option_left_to_the_profiles_may_come_from_ProfileDefaults()
    {
        Dictionary<string, string?> values = With(("Providers:C:ServiceType", "closed-cli"), ("Profiles:c:Provider", "C"), ("Profiles:c:Model", "x"));
        Assert.Equal("Profiles:c:Inference:Options:Effort", Assert.Single(Validate(values).Errors).Path);

        values["ProfileDefaults:Inference:Options:Effort"] = "medium";
        Assert.Empty(Validate(values).Problems);
        Assert.Null(StartupError(values));
    }

    [Fact]
    public void An_empty_DefaultProfile_is_one_error()
    {
        LlmEnvironmentProblem error = Assert.Single(Validate(With(("DefaultProfile", ""))).Errors);
        Assert.Equal("DefaultProfile is empty. Remove the key to use 'default' or name a profile.", error.Message);
    }

    [Fact]
    public void Shapes_the_startup_cannot_read_are_reported_entry_by_entry()
    {
        LlmEnvironmentValidationResult result = Validate(With(
            ("Providers:Bad", "text"), ("Providers:P1:Models:x", "1"), ("Profiles:r:Provider", "Bad"), ("Profiles:r:Model", "m")));

        Assert.Equal(["Providers:Bad", "Providers:P1:Models"], result.Errors.Select(e => e.Path).ToArray());
        Assert.Equal("LLM provider 'Bad' must be an object.", result.Errors[0].Message);
    }

    [Fact]
    public void AddAITaskAgent_registers_the_validator_and_a_host_one_wins()
    {
        ServiceCollection services = new();
        services.AddSingleton(Config(Valid()));
        services.AddAITaskAgent();
        using (ServiceProvider provider = services.BuildServiceProvider())
        {
            Assert.IsType<LlmEnvironmentValidator>(provider.GetRequiredService<ILlmEnvironmentValidator>());
        }

        ServiceCollection custom = new();
        LlmEnvironmentValidator mine = new([]);
        custom.AddSingleton<ILlmEnvironmentValidator>(mine);
        custom.AddAITaskAgent();
        using ServiceProvider withMine = custom.BuildServiceProvider();
        Assert.Same(mine, withMine.GetRequiredService<ILlmEnvironmentValidator>());
    }
}
