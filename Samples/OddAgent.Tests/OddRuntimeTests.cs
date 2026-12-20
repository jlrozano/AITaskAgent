using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Core.Steps;
using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Constants;
using Newtonsoft.Json.Linq;
using System.Text.Json.Nodes;

namespace OddAgent.Tests;

/// <summary>Settings: substitution of the package's markers, provider, key handling and the Verifier-differs-from-Coder rule.</summary>
public sealed class OddSettingsTests
{
    private static JsonObject PackageConfig()
        => JsonNode.Parse(File.ReadAllText(Path.Combine(OddHarness.PackageDirectory, "config.json")))!.AsObject();

    private static OddSettings Full() => new()
    {
        ApiKey = "sk-secret-value",
        DefaultModel = "small",
        Models = new(StringComparer.OrdinalIgnoreCase) { ["Coder"] = "strong-a", ["Verifier"] = "strong-b", ["Planner"] = "strong-a" }
    };

    [Fact]
    public void Markers_are_replaced_per_role_and_default_without_touching_the_package_file()
    {
        JsonObject original = PackageConfig();
        JsonObject applied = Full().ApplyTo(original, null);

        Assert.Equal("strong-a", (string?)applied["Profiles"]!["Coder"]!["Model"]);
        Assert.Equal("strong-b", (string?)applied["Profiles"]!["Verifier"]!["Model"]);
        Assert.Equal("small", (string?)applied["Profiles"]!["Triage"]!["Model"]);
        Assert.Equal("MODEL_CODER", (string?)original["Profiles"]!["Coder"]!["Model"]);
        foreach (string role in OddRoles.All)
        {
            Assert.DoesNotContain("MODEL_", (string)applied["Profiles"]![role]!["Model"]!);
        }
    }

    [Fact]
    public void A_package_written_with_the_former_keys_is_applied_with_the_current_ones()
    {
        JsonObject legacy = PackageConfig();
        legacy["DefaultRole"] = legacy["DefaultProfile"]!.DeepClone();
        legacy["Roles"] = legacy["Profiles"]!.DeepClone();
        legacy.Remove("DefaultProfile");
        legacy.Remove("Profiles");

        JsonObject applied = Full().ApplyTo(legacy, null);

        Assert.Null(applied["Roles"]);
        Assert.Null(applied["DefaultRole"]);
        Assert.Equal("Triage", (string?)applied["DefaultProfile"]);
        Assert.Equal("strong-a", (string?)applied["Profiles"]!["Coder"]!["Model"]);
        Assert.NotNull(legacy["Roles"]);
    }

    [Fact]
    public void Provider_type_and_url_come_from_the_settings_and_the_key_from_the_variable_name()
    {
        OddSettings settings = Full();
        settings.ApiKey = null;
        settings.ServiceType = "openrouter";
        settings.BaseUrl = "https://openrouter.ai/api/v1";
        settings.ApiKeyEnvVar = "ODD_TEST_KEY_VAR";
        Environment.SetEnvironmentVariable("ODD_TEST_KEY_VAR", "sk-from-env");
        try
        {
            JsonObject applied = settings.ApplyTo(PackageConfig(), null);
            JsonObject main = applied["Providers"]!["Main"]!.AsObject();

            Assert.Equal("openrouter", (string?)main["ServiceType"]);
            Assert.Equal("https://openrouter.ai/api/v1", (string?)main["BaseUrl"]);
            Assert.Equal("${ODD_TEST_KEY_VAR}", (string?)main["ApiKey"]);
            Assert.DoesNotContain("sk-from-env", applied.ToJsonString());
        }
        finally
        {
            Environment.SetEnvironmentVariable("ODD_TEST_KEY_VAR", null);
        }
    }

    [Fact]
    public void A_missing_key_variable_fails_with_its_name_and_never_with_a_value()
    {
        OddSettings settings = Full();
        settings.ApiKey = null;
        settings.ApiKeyEnvVar = "ODD_TEST_UNDEFINED_VAR";

        OddConfigurationException e = Assert.Throws<OddConfigurationException>(() => settings.ApplyTo(PackageConfig(), null));
        Assert.Contains("ODD_TEST_UNDEFINED_VAR", e.Message);
    }

    [Fact]
    public void An_injected_service_needs_no_key_and_is_the_providers_service_type()
    {
        OddSettings settings = Full();
        settings.ApiKey = null;
        settings.ApiKeyEnvVar = "ODD_TEST_UNDEFINED_VAR";

        JsonObject applied = settings.ApplyTo(PackageConfig(), "my-service");
        Assert.Equal("my-service", (string?)applied["Providers"]!["Main"]!["ServiceType"]);
    }

    [Fact]
    public void A_role_without_model_fails_naming_the_roles_and_the_variables()
    {
        OddSettings settings = new() { ApiKey = "k" };
        settings.Models["Coder"] = "a";

        OddConfigurationException e = Assert.Throws<OddConfigurationException>(() => settings.ApplyTo(PackageConfig(), null));
        Assert.Contains("Triage", e.Message);
        Assert.Contains("ODD_MODEL_TRIAGE", e.Message);
        Assert.DoesNotContain("Coder,", e.Message);
    }

    [Fact]
    public void Verifier_equal_to_Coder_fails_unless_opted_out()
    {
        OddSettings settings = Full();
        settings.Models["Verifier"] = "STRONG-A";

        OddConfigurationException e = Assert.Throws<OddConfigurationException>(() => settings.ApplyTo(PackageConfig(), null));
        Assert.Contains("Verifier", e.Message);
        Assert.Contains("Coder", e.Message);
        Assert.Contains("AllowSameVerifierModel", e.Message);

        settings.AllowSameVerifierModel = true;
        JsonObject applied = settings.ApplyTo(PackageConfig(), null);
        Assert.Equal("STRONG-A", (string?)applied["Profiles"]!["Verifier"]!["Model"]);
    }

    [Fact]
    public void Verifier_equal_to_Coder_through_the_default_model_also_fails()
    {
        OddSettings settings = new() { ApiKey = "k", DefaultModel = "same" };
        Assert.Throws<OddConfigurationException>(() => settings.ApplyTo(PackageConfig(), null));
    }

    [Fact]
    public void Json_file_is_read_and_the_environment_overrides_it()
    {
        string json = """
            { "serviceType": "openai", "baseUrl": "https://a.example/v1", "defaultModel": "m1", "maxCostUsd": 3,
              "models": { "coder": "c1", "Verifier": "v1" } }
            """;
        string dir = Path.Combine(Path.GetTempPath(), "odd-settings-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            string path = Path.Combine(dir, "odd.settings.json");
            File.WriteAllText(path, json);
            Dictionary<string, string> env = new()
            {
                [OddSettings.EnvModel("Verifier")] = "v-env",
                [OddSettings.EnvMaxCostUsd] = "7.5",
                [OddSettings.EnvBaseUrl] = "https://env.example/v1"
            };

            OddSettings s = OddSettings.Load(path, name => env.GetValueOrDefault(name));

            Assert.Equal("openai", s.ServiceType);
            Assert.Equal("https://env.example/v1", s.BaseUrl);
            Assert.Equal("c1", s.ModelOf("Coder"));
            Assert.Equal("v-env", s.ModelOf("Verifier"));
            Assert.Equal("m1", s.ModelOf("Triage"));
            Assert.Equal(7.5m, s.MaxCostUsd);
            Assert.Null(s.ApiKey);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void An_api_key_in_the_file_is_rejected_without_echoing_it()
    {
        OddConfigurationException e = Assert.Throws<OddConfigurationException>(() => OddSettings.FromJson("""{ "apiKey": "sk-do-not-print" }"""));
        Assert.DoesNotContain("sk-do-not-print", e.Message);
        Assert.Contains("environment variable", e.Message);
    }

    [Fact]
    public void Unknown_keys_roles_and_negative_caps_are_errors()
    {
        Assert.Throws<OddConfigurationException>(() => OddSettings.FromJson("""{ "modelz": {} }"""));
        Assert.Throws<OddConfigurationException>(() => new OddSettings { Models = { ["Wizard"] = "x" } }.Validate());
        Assert.Throws<OddConfigurationException>(() => new OddSettings { MaxCostUsd = -1 }.Validate());
    }

    [Fact]
    public void The_example_file_loads_and_is_valid()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "odd.settings.example.json");
        OddSettings s = OddSettings.Load(path, _ => null);
        s.Validate();

        Assert.NotEqual(s.ModelOf("Coder"), s.ModelOf("Verifier"));
        foreach (string role in OddRoles.All)
        {
            Assert.NotNull(s.ModelOf(role));
        }

        Assert.DoesNotContain("sk-", File.ReadAllText(path));
    }

    [Fact]
    public void Runtime_refuses_to_start_with_unusable_settings()
    {
        string repo = Path.Combine(Path.GetTempPath(), "odd-rt-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(repo);
        try
        {
            Assert.Throws<OddConfigurationException>(() => OddRuntime.Create(new OddRuntimeOptions
            {
                RepoRoot = repo,
                PackageDirectory = OddHarness.PackageDirectory,
                Settings = new OddSettings { ApiKey = "k" }
            }));
        }
        finally
        {
            Directory.Delete(repo, recursive: true);
        }
    }
}

/// <summary>The cost guard on its own, with fake LLM results.</summary>
public sealed class CostGuardMiddlewareTests
{
    private sealed class FakeLlmResult(IStep step, decimal? cost) : StepResult<string>(step, "x"), ILlmStepResult
    {
        public string AssistantMessage { get; set; } = "x";

        public decimal? CostUsd { get; } = cost;

        public FinishReason? FinishReason => null;

        public string? Model => "m";

        public int? TokensUsed => null;

        public string GetAssistantMessageOrDefault(string? defaultMessage = null) => AssistantMessage;
    }

    private static readonly EmptyStep Step = new();

    private static Task<IStepResult> Invoke(PipelineContext context, IStepResult result, Action? onRun = null)
        => CostGuardMiddleware.Instance.InvokeAsync(Step, new FakeLlmResult(Step, null), context, _ =>
        {
            onRun?.Invoke();
            return Task.FromResult(result);
        }, CancellationToken.None);

    [Fact]
    public async Task No_cap_counts_nothing_and_never_cuts()
    {
        PipelineContext context = new();
        CostGuardMiddleware.SetLimit(context, 0);

        IStepResult r = await Invoke(context, new FakeLlmResult(Step, 99m));

        Assert.False(r.HasError);
        Assert.Equal(0m, CostGuardMiddleware.Spent(context));
    }

    [Fact]
    public async Task Costs_add_up_and_the_run_is_cut_when_the_total_goes_over_the_cap()
    {
        PipelineContext context = new();
        CostGuardMiddleware.SetLimit(context, 1m);

        Assert.False((await Invoke(context, new FakeLlmResult(Step, 0.4m))).HasError);
        Assert.False((await Invoke(context, new FakeLlmResult(Step, 0.6m))).HasError); // exactly the cap: not over it
        Assert.Equal(1.0m, CostGuardMiddleware.Spent(context));

        IStepResult cut = await Invoke(context, new FakeLlmResult(Step, 0.1m));

        Assert.True(cut.HasError);
        CostLimitExceededException e = Assert.IsType<CostLimitExceededException>(cut.Error!.OriginalException);
        Assert.Equal(1.1m, e.SpentUsd);
        Assert.Equal(1m, e.LimitUsd);
        Assert.Contains("Cost cap exceeded", e.Message);
    }

    [Fact]
    public async Task A_step_that_starts_over_the_cap_does_not_run()
    {
        PipelineContext context = new();
        CostGuardMiddleware.SetLimit(context, 1m);
        await Invoke(context, new FakeLlmResult(Step, 2m));

        bool ran = false;
        IStepResult r = await Invoke(context, new FakeLlmResult(Step, null), () => ran = true);

        Assert.False(ran);
        Assert.IsType<CostLimitExceededException>(r.Error!.OriginalException);
    }

    [Fact]
    public async Task The_same_result_seen_by_nested_steps_is_counted_once()
    {
        PipelineContext context = new();
        CostGuardMiddleware.SetLimit(context, 10m);
        FakeLlmResult result = new(Step, 1m);

        await Invoke(context, result);
        await Invoke(context, result);

        Assert.Equal(1m, CostGuardMiddleware.Spent(context));
    }

    [Fact]
    public async Task Results_without_cost_count_as_zero_and_other_contexts_are_independent()
    {
        PipelineContext a = new();
        PipelineContext b = new();
        CostGuardMiddleware.SetLimit(a, 1m);
        CostGuardMiddleware.SetLimit(b, 1m);

        await Invoke(a, new FakeLlmResult(Step, null));
        await Invoke(a, new FakeLlmResult(Step, 0.9m));
        await Invoke(b, new FakeLlmResult(Step, 0.5m));

        Assert.Equal(0.9m, CostGuardMiddleware.Spent(a));
        Assert.Equal(0.5m, CostGuardMiddleware.Spent(b));
    }
}

/// <summary>The cost guard in the real workflow: the scripted model reports a cost per call.</summary>
[Collection("OddFakePath")]
public sealed class OddCostGuardScenarioTests
{
    [Fact]
    public async Task A_run_over_the_cap_is_cut_with_the_typed_error_and_does_no_work()
    {
        using OddHarness h = new(new OddScenario { CostPerCallUsd = 0.4m, MaxCostUsd = 1m });
        await h.PrepareAsync();

        IStepResult result = await h.RunAsync().WaitAsync(TimeSpan.FromMinutes(3));

        Assert.True(result.HasError);
        CostLimitExceededException e = Assert.IsType<CostLimitExceededException>(result.Error!.OriginalException);
        Assert.Equal(1m, e.LimitUsd);
        Assert.True(e.SpentUsd > 1m);
        Assert.True(CostGuardMiddleware.Spent(h.Context) > 1m);

        // Cut during the exploration: the model was not asked for the plan, nothing ran, nothing was committed.
        Assert.Empty(h.Llm.Of(OddCall.Plan));
        Assert.Empty(h.Llm.Of(OddCall.CoderRed));
        Assert.Empty(h.FakeCalls());
    }

    [Fact]
    public async Task The_same_run_without_cap_or_under_it_completes()
    {
        foreach (decimal cap in new[] { 0m, 100m })
        {
            using OddHarness h = new(new OddScenario { CostPerCallUsd = 0.4m, MaxCostUsd = cap });
            await h.PrepareAsync();

            IStepResult result = await h.RunAsync().WaitAsync(TimeSpan.FromMinutes(3));

            Assert.False(result.HasError, result.Error?.Message);
            Assert.Equal("done", (string?)((JObject)(result.Value as JToken ?? JToken.FromObject(result.Value!)))["status"]);
            // The per-call meter reports what the run spent even with no cap (the guard itself still only acts when there is one).
            Assert.True(CostGuardMiddleware.Spent(h.Context) > 0m);
        }
    }
}
