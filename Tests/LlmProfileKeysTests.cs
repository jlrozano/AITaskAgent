using System.Text.Json.Nodes;
using AITaskAgent.Configuration;
using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace AITaskAgent.Tests;

/// <summary>
/// The keys of the LLM environment are Profiles, DefaultProfile and ProfileDefaults; Roles, DefaultRole and RoleDefaults are
/// read as their former names (with a warning) until 1.0, and LlmEnvironmentMigrator rewrites a file with the new ones.
/// </summary>
public sealed class LlmProfileKeysTests
{
    private const string Llm = "AITaskAgent:LlmProviders";

    private sealed class StubService : ILlmService
    {
        public string Name => "stub";
        public Task<LlmResult> InvokeAsync(LlmRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(LlmResult.Success([]));
        public IAsyncEnumerable<LlmStreamChunk> InvokeStreamingAsync(LlmRequest request, CancellationToken cancellationToken = default)
            => AsyncEnumerable.Empty<LlmStreamChunk>();
        public int EstimateTokenCount(string text) => text.Length / 4;
        public int GetMaxContextTokens(string? model = null) => 8192;
    }

    private sealed class Capture : ILoggerProvider
    {
        public List<string> Warnings { get; } = [];
        public ILogger CreateLogger(string categoryName) => new Logger(this);
        public void Dispose() { }

        private sealed class Logger(Capture owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (logLevel == LogLevel.Warning)
                {
                    lock (owner.Warnings)
                    {
                        owner.Warnings.Add(formatter(state, exception));
                    }
                }
            }
        }
    }

    private static Dictionary<string, string?> Provider() => new()
    {
        ["Providers:P1:BaseUrl"] = "https://example.test",
        ["Providers:P1:ServiceType"] = "stub"
    };

    private static IConfiguration Config(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(kv => $"{Llm}:{kv.Key}", kv => kv.Value)).Build();

    private static (LlmEnvironment Environment, List<string> Warnings) Bind(Dictionary<string, string?> values)
    {
        Capture capture = new();
        ServiceCollection services = new();
        services.AddSingleton(Config(values));
        services.AddSingleton<ILlmService, StubService>();
        services.AddLogging(b => b.ClearProviders().AddProvider(capture));
        services.AddAITaskAgent();
        using ServiceProvider provider = services.BuildServiceProvider();
        return (provider.GetRequiredService<IOptions<LlmEnvironment>>().Value, capture.Warnings);
    }

    private static LlmEnvironmentValidationResult Validate(Dictionary<string, string?> values) =>
        new LlmEnvironmentValidator([new StubService()]).Validate(Config(values).GetSection(Llm));

    [Fact]
    public void Profiles_DefaultProfile_and_ProfileDefaults_are_the_keys()
    {
        Dictionary<string, string?> values = Provider();
        values["Profiles:writer:Provider"] = "P1";
        values["Profiles:writer:Model"] = "m1";
        values["DefaultProfile"] = "writer";
        values["ProfileDefaults:Inference:Temperature"] = "0.3";

        (LlmEnvironment env, List<string> warnings) = Bind(values);

        Assert.Equal("writer", env.DefaultProfile);
        Assert.Equal("m1", env.GetProfile().Model);
        Assert.Equal(0.3f, env.ProfileDefaults?.Inference?.Temperature);
        Assert.Equal(0.3f, env.Profiles["writer"].Inference?.Temperature);
        Assert.Empty(env.Agents); // a profile is not an agent: the resolver builds one when asked
        Assert.Null(env.GetAgent("writer").SystemPrompt);
        Assert.DoesNotContain(warnings, w => w.Contains("former name", StringComparison.Ordinal));
        Assert.True(Validate(values).Problems.Count == 0, string.Join(" | ", Validate(values).Problems));
    }

    [Fact]
    public void The_former_keys_are_read_as_an_alias_with_a_warning_and_a_role_keeps_its_system_prompt()
    {
        Dictionary<string, string?> values = Provider();
        values["Roles:writer:Provider"] = "P1";
        values["Roles:writer:Model"] = "m1";
        values["Roles:writer:SystemPrompt"] = "You write.";
        values["DefaultRole"] = "writer";
        values["RoleDefaults:Inference:Temperature"] = "0.2";

        (LlmEnvironment env, List<string> warnings) = Bind(values);

        Assert.Equal("writer", env.DefaultProfile);
        Assert.Equal("m1", env.Profiles["writer"].Model);
        Assert.Equal(0.2f, env.Profiles["writer"].Inference?.Temperature);
        Assert.Equal("You write.", env.GetAgent().SystemPrompt);
#pragma warning disable AITASK001 // the obsolete Roles is no longer filled from configuration
        Assert.Empty(env.Roles);
#pragma warning restore AITASK001
        // Logged once per process and message: another test may have logged it already, so at most once across two binds.
        static bool Alias(string w) => w.Contains("'Roles'", StringComparison.Ordinal) && w.Contains("former name of 'Profiles'", StringComparison.Ordinal);
        (_, List<string> again) = Bind(values);
        Assert.True(warnings.Count(Alias) + again.Count(Alias) <= 1);

        // The validator reports them every time, with the key that carries them.
        LlmEnvironmentValidationResult result = Validate(values);
        Assert.True(result.IsValid, string.Join(" | ", result.Errors));
        Assert.Contains(result.Warnings, w => w.Path == "Roles" && w.Message.Contains("former name of 'Profiles'", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Path == "DefaultRole");
        Assert.Contains(result.Warnings, w => w.Path == "RoleDefaults");
    }

    [Fact]
    public void With_both_names_the_new_key_wins_and_the_former_is_ignored_with_a_warning()
    {
        Dictionary<string, string?> values = Provider();
        values["Profiles:new:Provider"] = "P1";
        values["Profiles:new:Model"] = "m-new";
        values["Roles:old:Provider"] = "P1";
        values["Roles:old:Model"] = "m-old";
        values["DefaultProfile"] = "new";
        values["DefaultRole"] = "old";

        (LlmEnvironment env, _) = Bind(values);

        Assert.Equal("new", env.DefaultProfile);
        Assert.True(env.TryGetProfile("new", out _));
        Assert.False(env.TryGetProfile("old", out _));

        LlmEnvironmentValidationResult result = Validate(values);
        Assert.True(result.IsValid, string.Join(" | ", result.Errors));
        Assert.Contains(result.Warnings, w => w.Path == "Roles" && w.Message.Contains("'Profiles' is used", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Path == "DefaultRole");
    }

    [Fact]
    public void A_system_prompt_or_skills_in_a_profile_are_ignored_with_a_warning()
    {
        Dictionary<string, string?> values = Provider();
        values["Profiles:default:Provider"] = "P1";
        values["Profiles:default:Model"] = "m1";
        values["Profiles:default:SystemPrompt"] = "Ignored.";
        values["Profiles:default:Skills:0"] = "review";

        (LlmEnvironment env, _) = Bind(values);
        Assert.Null(env.GetAgent().SystemPrompt);
        Assert.Empty(env.GetAgent().Skills);

        LlmEnvironmentValidationResult result = Validate(values);
        Assert.True(result.IsValid);
        Assert.Contains(result.Warnings, w => w.Path == "Profiles:default:SystemPrompt");
        Assert.Contains(result.Warnings, w => w.Path == "Profiles:default:Skills");
    }

    [Fact]
    public void Problems_name_the_key_the_configuration_uses_and_speak_of_profiles()
    {
        Dictionary<string, string?> current = Provider();
        current["Profiles:default:Provider"] = "Nope";
        current["Profiles:default:Model"] = "m1";
        LlmEnvironmentProblem error = Assert.Single(Validate(current).Errors);
        Assert.Equal("Profiles:default:Provider", error.Path);
        Assert.Contains("LLM profile 'default'", error.Message, StringComparison.Ordinal);

        Dictionary<string, string?> legacy = Provider();
        legacy["Roles:default:Provider"] = "Nope";
        legacy["Roles:default:Model"] = "m1";
        Assert.Equal("Roles:default:Provider", Assert.Single(Validate(legacy).Errors).Path);

        Dictionary<string, string?> missingDefault = Provider();
        missingDefault["Profiles:a:Provider"] = "P1";
        missingDefault["Profiles:a:Model"] = "m1";
        LlmEnvironmentProblem noDefault = Assert.Single(Validate(missingDefault).Errors);
        Assert.Equal("DefaultProfile", noDefault.Path);
        Assert.Contains("Default LLM profile 'default'", noDefault.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_migrator_renames_the_former_keys_in_place_and_keeps_what_a_profile_does_not_have()
    {
        // A synthetic llm.json of the former shape (not a real one).
        JsonObject env = JsonNode.Parse("""
            {
              "Providers": { "openai": { "ServiceType": "openai-chat", "BaseUrl": "https://api.test", "ApiKey": "${OPENAI_KEY}" } },
              "roles": {
                "default": { "Provider": "openai", "Model": "gpt-x", "Inference": { "Temperature": 0.2 } },
                "reviewer": { "Provider": "openai", "Model": "gpt-y", "SystemPrompt": "You review.", "Skills": ["review"] }
              },
              "DefaultRole": "default",
              "RoleDefaults": { "Inference": { "MaxTokens": 4000 } },
              "FallbackProviders": []
            }
            """)!.AsObject();

        Assert.True(LlmEnvironmentMigrator.IsLegacy(env));
        LlmEnvironmentMigrationResult result = LlmEnvironmentMigrator.Migrate(env);

        Assert.True(result.Changed);
        Assert.Equal(["Providers", "Profiles", "DefaultProfile", "ProfileDefaults", "FallbackProviders"], env.Select(p => p.Key));
        Assert.Equal("gpt-x", (string)env["Profiles"]!["default"]!["Model"]!);
        Assert.Equal("default", (string)env["DefaultProfile"]!);
        Assert.Equal(4000, (int)env["ProfileDefaults"]!["Inference"]!["MaxTokens"]!);
        Assert.Equal("You review.", (string)env["Profiles"]!["reviewer"]!["SystemPrompt"]!);
        Assert.Contains(result.Notes, n => n.Contains("Profiles:reviewer:SystemPrompt", StringComparison.Ordinal));
        Assert.Contains(result.Notes, n => n.Contains("Profiles:reviewer:Skills", StringComparison.Ordinal));
        Assert.False(LlmEnvironmentMigrator.IsLegacy(env));

        // Idempotent: a migrated file has nothing to rename.
        Assert.False(LlmEnvironmentMigrator.Migrate(env).Changed);
    }

    [Fact]
    public void The_migrator_drops_a_former_key_when_the_new_one_is_also_there()
    {
        JsonObject env = JsonNode.Parse("""
            { "Profiles": { "a": { "Provider": "p", "Model": "m" } }, "Roles": { "b": { "Provider": "p", "Model": "m" } } }
            """)!.AsObject();

        LlmEnvironmentMigrationResult result = LlmEnvironmentMigrator.Migrate(env);

        Assert.True(result.Changed);
        Assert.Null(env["Roles"]);
        Assert.NotNull(env["Profiles"]!["a"]);
        Assert.Contains(result.Notes, n => n.Contains("'Roles' was removed", StringComparison.Ordinal));
    }

    [Fact]
    public void A_schema_that_still_says_role_is_read_as_profile()
    {
        JsonSchema schema = LlmProviderSchema.Create("old");
        JsonSchemaProperty property = schema.AddProperty("Inference.Options.Effort", JsonObjectType.String, "Effort.", ["provider", "role"]);
        Assert.Equal([LlmProviderSchema.ProviderScope, LlmProviderSchema.ProfileScope], LlmProviderSchema.ScopesOf(property));
    }
}
