using AITaskAgent.LLM.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Catalog;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Engine;
using WorkflowDesigner.Core.Library;
using WorkflowDesigner.Core.Packages;
using WorkflowDesigner.Core.Validation;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesigner.Core.Tests;

/// <summary>
/// What the designer takes from the LLM services' own description (<c>ILlmService.Describe</c>) instead of a table per service type: the
/// catalog's service types, what a provider must declare, and the <c>ProfileDefaults</c> section of a configuration. No network, no model.
/// </summary>
public sealed class LlmServiceSchemaTests
{
    private static JsonObject Config(JsonObject providers, JsonObject? roles = null, JsonObject? roleDefaults = null)
    {
        JsonObject config = new() { ["Providers"] = providers, ["Profiles"] = roles ?? [] };
        if (roleDefaults != null)
        {
            config["ProfileDefaults"] = roleDefaults;
        }

        return config;
    }

    private static JsonObject Scripted() => new()
    {
        ["Fake"] = new JsonObject { ["ServiceType"] = "scripted", ["BaseUrl"] = "http://localhost:1" }
    };

    // ── Catalog ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task The_catalog_publishes_each_service_type_as_its_service_describes_itself()
    {
        await using TestWorkspace ws = new();
        IReadOnlyList<ServiceTypeDto> types = ws.Catalog.Catalog.Llm!.ServiceTypes;

        Assert.Equal(EngineServices.KnownLlmServices.Keys, types.Select(t => t.Name));
        foreach (ServiceTypeDto type in types)
        {
            LlmProviderDescription description = LlmServiceDescriptions.Find(type.Name)!.Describe();
            Assert.Equal(description.CanListModels, type.ListsModels);
            Assert.Equal(description.AllowsCustomModel, type.AllowsCustomModel);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(description.Schema.ToJson()), type.Schema), type.Name);
            Assert.Equal("object", type.Schema["type"]!.GetValue<string>());
        }

        JsonObject Schema(string name) => types.Single(t => t.Name == name).Schema;
        string[] Required(string name) => [.. (Schema(name)["required"] as JsonArray ?? []).Select(r => r!.GetValue<string>())];

        // The facts the editor draws its form from, as each service states them.
        Assert.Contains("BaseUrl", Required("openrouter"));
        Assert.Contains("BaseUrl", Required("azure-openai"));
        // Chat completions speaks to many vendors: without BaseUrl a compatible provider's key would reach OpenAI.
        Assert.Contains("BaseUrl", Required("openai"));
        Assert.DoesNotContain("BaseUrl", Required("gemini"));
        Assert.DoesNotContain("BaseUrl", Required("claude-code"));
        Assert.False(Schema("openai")["properties"]!["BaseUrl"]!.AsObject().ContainsKey("default"));
        Assert.Equal("claude", Schema("claude-code")["properties"]!["BaseUrl"]!["default"]!.GetValue<string>());
        Assert.False(Schema("claude-code")["properties"]!.AsObject().ContainsKey("ApiKey"));
        Assert.False(Schema("gemini")["additionalProperties"]!.GetValue<bool>());

        JsonObject key = Schema("openrouter")["properties"]!["ApiKey"]!.AsObject();
        Assert.Equal("ApiKey", key["x-path"]!.GetValue<string>());
        Assert.True(key["x-secret"]!.GetValue<bool>());
        Assert.Equal(["provider"], key["x-scope"]!.AsArray().Select(s => s!.GetValue<string>()));
        JsonObject temperature = Schema("openai")["properties"]!["Temperature"]!.AsObject();
        Assert.Equal("Inference.Temperature", temperature["x-path"]!.GetValue<string>());
        Assert.Equal(["provider", "profile", "step"], temperature["x-scope"]!.AsArray().Select(s => s!.GetValue<string>()));

        Assert.Equal([true, true, true, true, true], types.Select(t => t.ListsModels));
    }

    [Fact]
    public async Task A_service_type_serializes_with_its_schema_as_an_object_and_the_configuration_keys_as_they_are()
    {
        await using TestWorkspace ws = new();

        JsonObject json = (JsonObject)JsonNode.Parse(WorkflowJson.Serialize(ws.Catalog.Catalog))!;

        JsonObject first = json["llm"]!["serviceTypes"]![0]!.AsObject();
        Assert.Equal(["name", "listsModels", "allowsCustomModel", "schema"], first.Select(p => p.Key));
        JsonObject properties = first["schema"]!["properties"]!.AsObject();
        Assert.Contains("BaseUrl", properties.Select(p => p.Key));
        Assert.Contains("MaxTokens", properties.Select(p => p.Key));
        Assert.DoesNotContain("baseUrl", properties.Select(p => p.Key));
    }

    [Fact]
    public async Task The_LLM_step_names_a_role_and_declares_nothing_about_the_model_or_the_inference()
    {
        await using TestWorkspace ws = new();
        StepTypeDto step = ws.Catalog.Catalog.Steps.Single(s => s.Tag == "LlmStep");
        string[] properties = [.. step.Parameters["properties"]!.AsObject().Select(p => p.Key).Order(StringComparer.Ordinal)];

        // The framework has no declarative per-step model or inference: a step names a role (profileName) and only its
        // configureRequest hook changes the request of a call.
        Assert.Contains("profileName", properties);
        Assert.DoesNotContain(properties, p => p is "model" or "inference" or "options" or "temperature" or "topP" or "maxTokens" or "provider");
        Assert.Contains(step.HookSlots ?? [], s => s.Name == "configureRequest");
    }

    // ── What a provider must declare ─────────────────────────────────────────

    [Fact]
    public async Task A_provider_whose_service_has_defaults_is_saved_without_BaseUrl_and_without_ApiKey()
    {
        await using TestWorkspace ws = new();
        JsonObject providers = new()
        {
            ["Code"] = new JsonObject { ["ServiceType"] = "claude-code" },
            ["Google"] = new JsonObject { ["ServiceType"] = "gemini" }
        };

        ws.Environment.Save(Config(providers, new JsonObject { ["default"] = new JsonObject { ["Provider"] = "Code", ["Model"] = "sonnet" } }));

        Assert.Empty(ConfigStore.Validate(ws.Environment.Read()));
        JsonObject code = ws.Environment.Read()["Providers"]!["Code"]!.AsObject();
        Assert.Equal(["ServiceType"], code.Select(p => p.Key));
    }

    [Fact]
    public async Task A_provider_missing_a_property_its_service_requires_is_rejected_naming_it()
    {
        await using TestWorkspace ws = new();
        string before = File.ReadAllText(ws.Store.ConfigPath);
        JsonObject providers = new()
        {
            ["Router"] = new JsonObject { ["ServiceType"] = "openrouter", ["ApiKey"] = "${K}" },
            ["Open"] = new JsonObject { ["ServiceType"] = "openai", ["ApiKey"] = "${K}" },
            ["Azure"] = new JsonObject { ["ServiceType"] = "azure-openai", ["BaseUrl"] = "  " },
            ["Other"] = new JsonObject { ["ServiceType"] = "scripted" },
            ["Fine"] = new JsonObject { ["ServiceType"] = "openrouter", ["BaseUrl"] = "https://openrouter.ai/api/v1" }
        };

        EnvironmentValidationException ex = Assert.Throws<EnvironmentValidationException>(() => ws.Environment.Save(Config(providers)));

        Assert.Contains("Provider 'Router' has no BaseUrl (required by service type 'openrouter').", ex.Errors);
        Assert.Contains("Provider 'Open' has no BaseUrl (required by service type 'openai').", ex.Errors);
        Assert.Contains("Provider 'Azure' has no BaseUrl (required by service type 'azure-openai').", ex.Errors);
        Assert.Contains("Provider 'Azure' has no ApiVersion (required by service type 'azure-openai').", ex.Errors);
        // A service type the Core does not know (one the host registers) is held to the generic schema, as the framework does.
        Assert.Contains("Provider 'Other' has no BaseUrl.", ex.Errors);
        Assert.DoesNotContain(ex.Errors, e => e.Contains("'Fine'", StringComparison.Ordinal));
        Assert.Equal(before, File.ReadAllText(ws.Store.ConfigPath));
    }

    [Fact]
    public async Task A_workflow_validates_against_a_provider_without_BaseUrl_like_a_run_would_bind_it()
    {
        await using TestWorkspace ws = new();
        ws.Environment.Save(Config(
            new JsonObject { ["Code"] = new JsonObject { ["ServiceType"] = "claude-code" } },
            new JsonObject { ["default"] = new JsonObject { ["Provider"] = "Code", ["Model"] = "sonnet" } }));
        WorkflowDocument document = new()
        {
            Name = "w",
            Steps = [new StepNode { Id = "ask", Type = "LlmStep", Properties = new JsonObject { ["userPrompt"] = "hi" } }]
        };

        ValidationResult result = await ws.Validator.ValidateAsync(ws.Main, document);

        Assert.True(result.Ok, string.Join("\n", result.Errors.Select(e => e.Message)));
    }

    // ── ProfileDefaults ─────────────────────────────────────────────────────────

    private static JsonObject Defaults() => new()
    {
        ["Inference"] = new JsonObject
        {
            ["Temperature"] = 0.25,
            ["MaxTokens"] = 50,
            ["Stop"] = new JsonArray("END"),
            ["Options"] = new JsonObject { ["reasoning_effort"] = "high" }
        }
    };

    [Fact]
    public async Task ProfileDefaults_survives_a_save_and_a_read_as_it_was_written()
    {
        await using TestWorkspace ws = new();
        JsonObject config = Config(Scripted(), new JsonObject { ["default"] = new JsonObject { ["Provider"] = "Fake", ["Model"] = "m" } }, Defaults());

        ws.Environment.Save(config);

        Assert.True(JsonNode.DeepEquals(Defaults(), ws.Environment.Read()["ProfileDefaults"]));
        Assert.True(JsonNode.DeepEquals(Defaults(), JsonNode.Parse(File.ReadAllText(ws.Store.ConfigPath))!["ProfileDefaults"]));

        // Saving what was read keeps it, and the package's zip carries it.
        ws.Environment.Save(ws.Environment.Read());
        ws.Save();
        JsonObject saved = (JsonObject)JsonNode.Parse(ws.Packages.ReadSaved(ws.Id).TryGetText(PackageFormat.ConfigEntry)!)!;
        Assert.True(JsonNode.DeepEquals(Defaults(), saved["ProfileDefaults"]));
    }

    [Fact]
    public void ProfileDefaults_is_an_llm_section_and_no_check_of_the_other_sections_flags_it()
    {
        JsonObject config = Config(Scripted(), roleDefaults: Defaults());

        Assert.Empty(ConfigStore.Validate(config));
        Assert.Empty(EnvironmentSections.Validate(config));
        Assert.DoesNotContain("ProfileDefaults", EnvironmentSections.Names);
        Assert.True(JsonNode.DeepEquals(Defaults(), EngineSettings.LlmSection(config)["ProfileDefaults"]));
        // It travels with the roles when a configuration is imported by sections; it is not a section id of its own.
        Assert.Equal([ConfigSections.Providers], ConfigSections.Describe(config).Select(s => s.Id));
    }

    [Theory]
    [InlineData("""5""", "ProfileDefaults must be an object.")]
    [InlineData("""{ "Inference": [] }""", "ProfileDefaults.Inference must be an object.")]
    [InlineData("""{ "Model": "m" }""", "ProfileDefaults.Model is not a known setting (Inference).")]
    [InlineData("""{ "Inference": { "Temperature": "hot" } }""", "ProfileDefaults.Inference.Temperature must be a number.")]
    [InlineData("""{ "Inference": { "MaxTokens": 1.5 } }""", "ProfileDefaults.Inference.MaxTokens must be a whole number.")]
    [InlineData("""{ "Inference": { "UseStreaming": 1 } }""", "ProfileDefaults.Inference.UseStreaming must be true or false.")]
    [InlineData("""{ "Inference": { "Stop": [ 1 ] } }""", "ProfileDefaults.Inference.Stop must be a list of texts.")]
    [InlineData("""{ "Inference": { "Options": "x" } }""", "ProfileDefaults.Inference.Options must be an object.")]
    [InlineData("""{ "Inference": { "reasoning_effort": "high" } }""", "ProfileDefaults.Inference.reasoning_effort is not a typed inference setting")]
    public async Task An_invalid_ProfileDefaults_is_rejected_and_nothing_is_written(string roleDefaults, string expected)
    {
        await using TestWorkspace ws = new();
        string before = File.ReadAllText(ws.Store.ConfigPath);
        JsonObject config = Config(Scripted());
        config["ProfileDefaults"] = JsonNode.Parse(roleDefaults);

        EnvironmentValidationException ex = Assert.Throws<EnvironmentValidationException>(() => ws.Environment.Save(config));

        Assert.Contains(ex.Errors, e => e.StartsWith(expected, StringComparison.Ordinal));
        Assert.Equal(before, File.ReadAllText(ws.Store.ConfigPath));
    }

    [Fact]
    public void ProfileDefaults_accepts_every_typed_setting_a_variable_and_any_option()
    {
        JsonObject config = Config(Scripted(), roleDefaults: (JsonObject)JsonNode.Parse("""
            { "inference": {
                "temperature": 0, "TopP": 0.9, "MaxTokens": "${MAX_TOKENS}", "UseStreaming": true, "JsonSupport": false, "ToolSupport": true,
                "Stop": [ "a", "b" ], "UseMaxCompletionTokens": false, "RequestTimeoutSeconds": 120, "StreamingInactivityTimeoutSeconds": 30,
                "Options": { "anything": { "nested": [ 1, "two" ] }, "MaxConcurrentRequests": 4 } } }
            """)!);

        Assert.Empty(ConfigStore.Validate(config));
        Assert.Empty(ConfigStore.Validate(Config(Scripted(), roleDefaults: new JsonObject())));
    }

    [Fact]
    public async Task ProfileDefaults_reaches_the_engine_between_the_provider_and_the_profile()
    {
        await using TestWorkspace ws = new();
        JsonObject providers = Scripted();
        providers["Fake"]!["Inference"] = new JsonObject { ["Temperature"] = 0.9, ["TopP"] = 0.5 };
        JsonObject config = Config(
            providers,
            new JsonObject
            {
                ["default"] = new JsonObject { ["Provider"] = "Fake", ["Model"] = "m", ["Inference"] = new JsonObject { ["MaxTokens"] = 100 } },
                ["plain"] = new JsonObject { ["Provider"] = "Fake", ["Model"] = "m" }
            },
            Defaults());
        ws.Environment.Save(config);

        await using ServiceProvider services = EngineServices.Create(ws.Options, ws.Environment.ReadForEngine(), LlmServiceMode.None).BuildServiceProvider();
        LlmEnvironment environment = services.GetRequiredService<IOptions<LlmEnvironment>>().Value;

        Assert.Equal(0.25f, environment.ProfileDefaults!.Inference!.Temperature);
        Assert.Equal("high", environment.ProfileDefaults.Inference.GetOption<string>("reasoning_effort"));

        // A default is under the role's own value and over nothing of the role's: MaxTokens is the role's, Temperature the default's.
        LlmInferenceSettings own = environment.Profiles["default"].Inference!;
        Assert.Equal((0.25f, 100), (own.Temperature, own.MaxTokens));
        LlmInferenceSettings plain = environment.Profiles["plain"].Inference!;
        Assert.Equal((0.25f, 50), (plain.Temperature, plain.MaxTokens));
        Assert.Equal(new[] { "END" }, plain.Stop);
        // A key the provider's service does not declare (the double is held to the generic schema) is left out for its roles.
        Assert.Null(plain.GetOption<string>("reasoning_effort"));
        // The provider keeps its own Inference: the defaults are merged into the roles, over it.
        Assert.Equal(0.9f, environment.Providers["Fake"].Inference!.Temperature);
    }

    // ── Importing a configuration ────────────────────────────────────────────

    [Fact]
    public async Task Importing_the_profiles_of_a_configuration_brings_its_ProfileDefaults()
    {
        await using TestWorkspace ws = new();
        JsonObject source = Config(Scripted(), new JsonObject { ["writer"] = new JsonObject { ["Provider"] = "Fake", ["Model"] = "m" } }, Defaults());
        source["DefaultProfile"] = "writer";

        // Merge by sections: the roles bring it; the providers alone do not.
        PackageSession onlyProviders = ws.NewPackage("only-providers");
        ws.Library.ApplyConfigObject(source, onlyProviders, ApplyMode.Merge, [ConfigSections.Providers]);
        Assert.Null(onlyProviders.Config.Read()["ProfileDefaults"]);

        PackageSession merged = ws.NewPackage("merged");
        ws.Library.ApplyConfigObject(source, merged, ApplyMode.Merge, [ConfigSections.Providers, ConfigSections.Profiles]);
        Assert.True(JsonNode.DeepEquals(Defaults(), merged.Config.Read()["ProfileDefaults"]));

        // Merge keeps the package's own; replace takes the source's.
        JsonObject own = new() { ["Inference"] = new JsonObject { ["Temperature"] = 1 } };
        PackageSession kept = ws.NewPackage("kept");
        kept.Config.Save(Config(Scripted(), roleDefaults: (JsonObject)own.DeepClone()));
        ws.Library.ApplyConfigObject(source, kept, ApplyMode.Merge);
        Assert.True(JsonNode.DeepEquals(own, kept.Config.Read()["ProfileDefaults"]));
        ws.Library.ApplyConfigObject(source, kept, ApplyMode.Replace, [ConfigSections.Profiles]);
        Assert.True(JsonNode.DeepEquals(Defaults(), kept.Config.Read()["ProfileDefaults"]));

        // The whole configuration, replaced: it comes with the rest.
        PackageSession whole = ws.NewPackage("whole");
        ws.Library.ApplyConfigObject(source, whole, ApplyMode.Replace);
        Assert.True(JsonNode.DeepEquals(Defaults(), whole.Config.Read()["ProfileDefaults"]));
    }
}
