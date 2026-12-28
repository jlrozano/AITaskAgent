using System.Reflection;
using AITaskAgent.Configuration;
using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace AITaskAgent.ClaudeCode.Tests;

/// <summary>
/// What the provider says about itself (<see cref="ILlmService.Describe"/>): it needs no BaseUrl and has no API key, its
/// schema is the set of options <see cref="ClaudeCodeSettings.From"/> reads, and its models are a fixed list. Nothing
/// here launches a process: the service is built with a logger alone and neither described nor listed models run it.
/// </summary>
public sealed class ProviderDescriptionTests
{
    private const string Llm = "AITaskAgent:LlmProviders";

    private static ILlmService Service() => new ClaudeCodeLlmService(NullLogger<ClaudeCodeLlmService>.Instance);

    [Fact]
    public void Effort_is_the_reasoning_option_with_its_closed_levels()
    {
        JsonSchema schema = Service().Describe().Schema;
        Assert.Equal("Effort", LlmProviderSchema.ReasoningKeyOf(schema));
        Assert.Equal(["low", "medium", "high", "xhigh", "max"], LlmProviderSchema.ReasoningLevelsOf(schema.Properties["Effort"]));
        Assert.Equal(["low", "medium", "high", "xhigh", "max"], schema.Properties["Effort"].Enumeration.Select(e => e!.ToString()));
    }

    private static LlmEnvironment Environment(Dictionary<string, string?> values)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
        services.AddLogging();
        services.AddClaudeCodeLlmService();
        services.AddAITaskAgent();
        using var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IOptions<LlmEnvironment>>().Value;
    }

    // ───────────────────────── binding ─────────────────────────

    [Fact]
    public void A_provider_binds_without_BaseUrl_and_gets_the_executable_looked_up_in_PATH()
    {
        var environment = Environment(new()
        {
            [$"{Llm}:Providers:Claude:ServiceType"] = "claude-code",
            [$"{Llm}:Profiles:default:Provider"] = "Claude",
            [$"{Llm}:Profiles:default:Model"] = "sonnet"
        });

        LlmProvider provider = environment.Providers["Claude"];
        Assert.IsType<ClaudeCodeLlmService>(provider.Service);
        Assert.Equal("claude", provider.BaseUrl);
        Assert.Equal(ClaudeCodeSettings.DefaultCliPath, provider.BaseUrl);
        Assert.Null(provider.ApiKey);

        // And that default is what the settings of a call resolve to.
        var settings = ClaudeCodeSettings.From(new LlmRequest { Conversation = new ConversationContext(), Model = "sonnet", BaseUrl = provider.BaseUrl });
        Assert.Equal("claude", settings.CliPath);
    }

    [Fact]
    public void A_configured_executable_is_kept()
    {
        var environment = Environment(new()
        {
            [$"{Llm}:Providers:Claude:ServiceType"] = "claude-code",
            [$"{Llm}:Providers:Claude:BaseUrl"] = "C:/tools/claude.exe",
            [$"{Llm}:Profiles:default:Provider"] = "Claude",
            [$"{Llm}:Profiles:default:Model"] = "sonnet"
        });

        Assert.Equal("C:/tools/claude.exe", environment.Providers["Claude"].BaseUrl);
    }

    [Fact]
    public void Profile_defaults_that_Claude_Code_does_not_take_do_not_reach_its_profiles()
    {
        var environment = Environment(new()
        {
            [$"{Llm}:Providers:Claude:ServiceType"] = "claude-code",
            [$"{Llm}:ProfileDefaults:Inference:Temperature"] = "0.2",
            [$"{Llm}:ProfileDefaults:Inference:TopP"] = "0.9",
            [$"{Llm}:ProfileDefaults:Inference:RequestTimeoutSeconds"] = "900",
            [$"{Llm}:ProfileDefaults:Inference:Options:MaxTurns"] = "4",
            [$"{Llm}:ProfileDefaults:Inference:Options:reasoning_effort"] = "low",
            [$"{Llm}:Profiles:default:Provider"] = "Claude",
            [$"{Llm}:Profiles:default:Model"] = "sonnet"
        });

        LlmInferenceSettings inference = environment.Profiles["default"].Inference!;
        Assert.Equal(900, inference.RequestTimeoutSeconds);
        Assert.Equal(4, inference.GetOption<int?>(ClaudeCodeSettings.MaxTurnsKey));
        Assert.Null(inference.Temperature);
        Assert.Null(inference.TopP);
        Assert.Null(inference.GetOption<string>("reasoning_effort"));
    }

    // ───────────────────────── schema ─────────────────────────

    [Fact]
    public void The_provider_needs_nothing_has_no_key_and_defaults_its_executable()
    {
        LlmProviderDescription description = Service().Describe();
        JsonSchema schema = description.Schema;

        Assert.Empty(schema.RequiredProperties);
        Assert.Equal("claude", schema.Properties["BaseUrl"].Default);
        Assert.Equal(LlmProviderSchema.ProviderOnly, LlmProviderSchema.ScopesOf(schema.Properties["BaseUrl"]));
        Assert.DoesNotContain("ApiKey", schema.Properties.Keys);
        Assert.DoesNotContain("ApiVersion", schema.Properties.Keys);
        Assert.DoesNotContain(schema.Properties.Values, p => LlmProviderSchema.IsSecret(p));
        // Options the service does not read are ignored, not forwarded anywhere.
        Assert.False(schema.AllowAdditionalProperties);
    }

    [Fact]
    public void Every_property_has_a_location_and_a_scope()
    {
        JsonSchema schema = Service().Describe().Schema;

        foreach ((string key, JsonSchemaProperty property) in schema.Properties)
        {
            string? path = LlmProviderSchema.PathOf(property);
            Assert.False(string.IsNullOrWhiteSpace(path), $"'{key}' has no x-path.");
            Assert.Equal(key, LlmProviderSchema.KeyOf(path!));
            Assert.True(path == "BaseUrl" || path!.StartsWith("Inference.", StringComparison.Ordinal), $"'{key}' is at '{path}'.");

            var scopes = LlmProviderSchema.ScopesOf(property);
            Assert.Contains(LlmProviderSchema.ProviderScope, scopes);
            Assert.All(scopes, s => Assert.Contains(s, LlmProviderSchema.AllScopes));
            Assert.False(string.IsNullOrWhiteSpace(property.Description), $"'{key}' has no description.");
        }

        Assert.All(schema.RequiredProperties, required => Assert.Contains(required, schema.Properties.Keys));
    }

    [Fact]
    public void The_free_options_are_exactly_the_keys_the_settings_read()
    {
        JsonSchema schema = Service().Describe().Schema;

        // Every "...Key" constant of ClaudeCodeSettings is an option From() reads.
        string[] read = [.. typeof(ClaudeCodeSettings)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string) && f.Name.EndsWith("Key", StringComparison.Ordinal))
            .Select(f => (string)f.GetRawConstantValue()!)
            .Order(StringComparer.Ordinal)];
        string[] declared = [.. schema.Properties
            .Where(p => LlmProviderSchema.PathOf(p.Value)!.StartsWith(LlmProviderSchema.OptionsPrefix, StringComparison.Ordinal))
            .Select(p => p.Key)
            .Order(StringComparer.Ordinal)];

        Assert.True(read.Length > 40, "The option keys of ClaudeCodeSettings were not found.");
        Assert.Equal(read, declared);
    }

    [Fact]
    public void Only_the_typed_properties_Claude_Code_takes_are_declared()
    {
        JsonSchema schema = Service().Describe().Schema;
        string[] typed = [.. schema.Properties
            .Where(p => LlmProviderSchema.PathOf(p.Value) is { } path
                && LlmProviderSchema.IsInferencePath(path)
                && !path.StartsWith(LlmProviderSchema.OptionsPrefix, StringComparison.Ordinal))
            .Select(p => p.Key)
            .Order(StringComparer.Ordinal)];

        // No Temperature, TopP, Stop or UseMaxCompletionTokens: claude -p has no equivalent and the provider reads none.
        Assert.Equal(new[] { "JsonSupport", "MaxTokens", "RequestTimeoutSeconds", "UseStreaming" }, typed);
        Assert.Equal("Inference.RequestTimeoutSeconds", LlmProviderSchema.PathOf(schema.Properties["RequestTimeoutSeconds"]));
        Assert.Equal(ClaudeCodeSettings.DefaultTimeoutSeconds, schema.Properties["RequestTimeoutSeconds"].Default);
    }

    [Fact]
    public void Defaults_and_values_are_the_ones_of_the_settings()
    {
        JsonSchema schema = Service().Describe().Schema;
        // The settings of a request without options: what the code really defaults to.
        var defaults = ClaudeCodeSettings.From(new LlmRequest { Conversation = new ConversationContext(), Model = "sonnet" });

        Assert.Equal(defaults.ToolMode.ToString(), schema.Properties[ClaudeCodeSettings.ToolModeKey].Default);
        Assert.Equal(Enum.GetNames<ToolMode>(), schema.Properties[ClaudeCodeSettings.ToolModeKey].Enumeration.Cast<string>());
        Assert.Equal(defaults.Isolation.ToString(), schema.Properties[ClaudeCodeSettings.IsolationKey].Default);
        Assert.Equal(defaults.Output.ToString(), schema.Properties[ClaudeCodeSettings.OutputModeKey].Default);
        Assert.Equal(defaults.SystemPrompt.ToString(), schema.Properties[ClaudeCodeSettings.SystemPromptModeKey].Default);
        Assert.Equal(defaults.FrameworkTools.ToString(), schema.Properties[ClaudeCodeSettings.FrameworkToolsKey].Default);
        Assert.Equal(defaults.PromptCache.ToString(), schema.Properties[ClaudeCodeSettings.PromptCacheKey].Default);
        Assert.Equal(defaults.CommandShell.ToString(), schema.Properties[ClaudeCodeSettings.CommandShellKey].Default);
        Assert.Equal(defaults.OnMaxTurns.ToString(), schema.Properties[ClaudeCodeSettings.OnMaxTurnsKey].Default);
        Assert.Equal(defaults.Session.ToString(), schema.Properties[ClaudeCodeSettings.SessionModeKey].Default);
        Assert.Equal(defaults.Attachments.ToString(), schema.Properties[ClaudeCodeSettings.AttachmentsKey].Default);
        Assert.Equal(defaults.PermissionMode, schema.Properties[ClaudeCodeSettings.PermissionModeKey].Default);
        Assert.Equal(defaults.PermissionPrompts, schema.Properties[ClaudeCodeSettings.PermissionPromptsKey].Default);
        Assert.Equal(defaults.InProcessServerName, schema.Properties[ClaudeCodeSettings.InProcessServerNameKey].Default);
        Assert.Equal(defaults.InProcessQualifyToolNames, schema.Properties[ClaudeCodeSettings.InProcessQualifyToolNamesKey].Default);
        Assert.Equal(defaults.InProcessMaxResultSizeChars, schema.Properties[ClaudeCodeSettings.InProcessMaxResultSizeCharsKey].Default);
        Assert.Equal(defaults.InProcessIdleTimeout.TotalSeconds, schema.Properties[ClaudeCodeSettings.InProcessIdleTimeoutSecondsKey].Default);
        Assert.Equal(defaults.MaxTurnsAnswerPrompt, schema.Properties[ClaudeCodeSettings.MaxTurnsAnswerPromptKey].Default);
        Assert.Equal(defaults.MaxAttachmentBytes, schema.Properties[ClaudeCodeSettings.MaxAttachmentBytesKey].Default);
        Assert.Equal(defaults.QuotaStopUtilization, schema.Properties[ClaudeCodeSettings.QuotaStopUtilizationKey].Default);
        Assert.Equal(defaults.QuotaCooldown.TotalSeconds, schema.Properties[ClaudeCodeSettings.QuotaCooldownSecondsKey].Default);
        Assert.Equal(defaults.MaxConcurrentRequests, schema.Properties[ClaudeCodeSettings.MaxConcurrentRequestsKey].Default);
        Assert.Equal(defaults.RetryMaxAttempts, schema.Properties[ClaudeCodeSettings.RetryMaxAttemptsKey].Default);
        Assert.Equal(defaults.RetryInitialDelay.TotalSeconds, schema.Properties[ClaudeCodeSettings.RetryInitialDelaySecondsKey].Default);
        Assert.Equal(defaults.RetryMaxDelay.TotalSeconds, schema.Properties[ClaudeCodeSettings.RetryMaxDelaySecondsKey].Default);
        Assert.Equal(defaults.ContextTokens, schema.Properties[ClaudeCodeSettings.ContextTokensKey].Default);
        Assert.Equal(defaults.SessionRetentionHours, schema.Properties[ClaudeCodeSettings.SessionRetentionHoursKey].Default);
        Assert.Equal(defaults.DisallowedTools, (string[])schema.Properties[ClaudeCodeSettings.DisallowedToolsKey].Default!);
        Assert.Equal(defaults.Timeout!.Value.TotalSeconds, Convert.ToDouble(schema.Properties["RequestTimeoutSeconds"].Default));
        foreach (string off in new[]
                 {
                     ClaudeCodeSettings.PassMaxTokensKey, ClaudeCodeSettings.TracePromptKey, ClaudeCodeSettings.VerifyHintKey,
                     ClaudeCodeSettings.TurnBudgetHintKey, ClaudeCodeSettings.KeepSessionsKey
                 })
        {
            Assert.Equal(false, schema.Properties[off].Default);
        }

        // Defaults that depend on another option are explained, not declared: Tools and MaxTurns change with ToolMode,
        // the executable with BaseUrl, the folders with the temp directory.
        foreach (string computed in new[]
                 {
                     ClaudeCodeSettings.ToolsKey, ClaudeCodeSettings.MaxTurnsKey, ClaudeCodeSettings.CliPathKey,
                     ClaudeCodeSettings.WorkingDirectoryKey, ClaudeCodeSettings.TempDirectoryKey
                 })
        {
            Assert.Null(schema.Properties[computed].Default);
        }

        // State shared between calls stops at the profile; what each call reads may also be set by a step.
        Assert.Equal(LlmProviderSchema.ProviderAndProfile, LlmProviderSchema.ScopesOf(schema.Properties[ClaudeCodeSettings.MaxConcurrentRequestsKey]));
        Assert.Equal(LlmProviderSchema.ProviderAndProfile, LlmProviderSchema.ScopesOf(schema.Properties[ClaudeCodeSettings.CliPathKey]));
        Assert.Equal(LlmProviderSchema.AllScopes, LlmProviderSchema.ScopesOf(schema.Properties[ClaudeCodeSettings.ToolsKey]));
        Assert.Equal("Inference.Options.Tools", LlmProviderSchema.PathOf(schema.Properties[ClaudeCodeSettings.ToolsKey]));
    }

    // ───────────────────────── models ─────────────────────────

    [Fact]
    public async Task The_models_are_the_fixed_aliases_and_a_full_id_may_be_typed()
    {
        LlmProviderDescription description = Service().Describe();
        Assert.True(description.CanListModels);
        Assert.True(description.AllowsCustomModel);

        // Nothing is read from the request: not the executable (a path, not a URL) and no key.
        LlmModelList list = await Service().ListModelsAsync(new LlmModelListRequest { BaseUrl = "C:/does/not/exist/claude.exe" });

        Assert.Equal(LlmModelList.SourceBuiltin, list.Source);
        Assert.Equal(new[] { "haiku", "opus", "sonnet" }, list.Models.Select(m => m.Name));
        Assert.All(list.Models, m =>
        {
            Assert.False(string.IsNullOrWhiteSpace(m.DisplayName));
            Assert.Null(m.ContextWindow);
            Assert.Null(m.InputPricePerMillion);
            Assert.Null(m.OutputPricePerMillion);
            Assert.Null(m.CachedInputPricePerMillion);
        });
    }
}
