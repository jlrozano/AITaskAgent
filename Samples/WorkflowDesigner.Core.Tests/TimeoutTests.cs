using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.Steps;
using AITaskAgent.LLM.Models;
using AITaskAgent.YAML.Execution;
using Microsoft.Extensions.DependencyInjection;
using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Engine;
using WorkflowDesigner.Core.Execution;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesigner.Core.Tests;

/// <summary>
/// The <c>Timeouts</c> section of <c>config.json</c> (validation, application to the compiled steps, real cuts of a slow ScriptStep
/// with no LLM) and the <c>errorType</c> of failures (<see cref="ErrorTypes"/>, events and run result).
/// </summary>
public sealed class TimeoutTests
{
    // The script would run for 45 s (its own limit is 60 s): a cut well before that is the limit under test, and the margin is
    // wide enough that the start of the script worker under the load of the full suite cannot pass for a missing cut.
    private const string SlowScript = """
        name: slow
        steps:
          - id: slow
            type: ScriptStep
            timeoutMs: 60000
            script: |
              const end = Date.now() + 45000;
              while (Date.now() < end) { }
              return { done: true };
        """;

    private static readonly TimeSpan CutWithin = TimeSpan.FromSeconds(30);

    private static JsonObject Timeouts(string json) => new() { ["Timeouts"] = JsonNode.Parse(json) };

    // ── Validation ───────────────────────────────────────────────────────────

    [Fact]
    public void A_valid_section_and_an_absent_one_have_no_problems()
    {
        Assert.Empty(EnvironmentSections.ValidateTimeouts(new JsonObject()));
        Assert.Empty(EnvironmentSections.ValidateTimeouts(Timeouts("""{ "DefaultWorkflowTimeout": 1800, "DefaultStepTimeout": 300, "DefaultToolTimeout": 120, "Steps": { "LlmStep": 600, "NoSuchStep": 5 } }""")));
        Assert.Empty(EnvironmentSections.Validate(Timeouts("{}")));
    }

    [Theory]
    [InlineData("""{ "DefaultWorkflowTimeout": 0 }""", "Timeouts.DefaultWorkflowTimeout")]
    [InlineData("""{ "DefaultStepTimeout": -5 }""", "Timeouts.DefaultStepTimeout")]
    [InlineData("""{ "DefaultStepTimeout": 1.5 }""", "Timeouts.DefaultStepTimeout")]
    [InlineData("""{ "DefaultStepTimeout": "300" }""", "Timeouts.DefaultStepTimeout")]
    [InlineData("""{ "DefaultWorkflowTimeout": 86401 }""", "Timeouts.DefaultWorkflowTimeout")]
    [InlineData("""{ "DefaultToolTimeout": 0 }""", "Timeouts.DefaultToolTimeout")]
    [InlineData("""{ "Steps": { "LlmStep": 0 } }""", "Timeouts.Steps.LlmStep")]
    [InlineData("""{ "Steps": [ 1 ] }""", "Timeouts.Steps")]
    [InlineData("""{ "Steps": { "": 5 } }""", "Timeouts.Steps")]
    [InlineData("""{ "Other": 5 }""", "Timeouts.Other")]
    public void An_invalid_section_is_reported_with_its_path(string json, string path)
        => Assert.Contains(EnvironmentSections.ValidateTimeouts(Timeouts(json)), e => e.Contains(path, StringComparison.Ordinal));

    [Fact]
    public void A_section_that_is_not_an_object_is_reported_and_the_section_is_not_an_LLM_one()
    {
        Assert.Single(EnvironmentSections.ValidateTimeouts(new JsonObject { ["Timeouts"] = 5 }));
        Assert.DoesNotContain("Timeouts", EngineSettings.LlmSection(Timeouts("{}")).Select(kv => kv.Key));
    }

    [Fact]
    public async Task Saving_an_invalid_section_is_refused()
    {
        await using TestWorkspace ws = new();
        EnvironmentValidationException ex = Assert.Throws<EnvironmentValidationException>(
            () => ws.Environment.Save(Timeouts("""{ "DefaultStepTimeout": 0 }""")));
        Assert.Contains(ex.Errors, e => e.Contains("Timeouts.DefaultStepTimeout", StringComparison.Ordinal));
    }

    // ── Settings and what the framework receives ─────────────────────────────

    [Fact]
    public void Without_a_section_the_defaults_apply()
    {
        TimeoutSettings settings = TimeoutSettings.From(null);
        Assert.Equal(TimeSpan.FromMinutes(30), settings.Workflow);
        Assert.Equal(TimeSpan.FromMinutes(5), settings.Step);
        Assert.Empty(settings.ByType);
    }

    [Fact]
    public void The_section_is_read_in_seconds_and_a_bad_value_is_ignored()
    {
        TimeoutSettings settings = TimeoutSettings.From(Timeouts("""{ "DefaultWorkflowTimeout": 90, "DefaultStepTimeout": 7, "Steps": { "LlmStep": 120, "ScriptStep": 0 } }"""));
        Assert.Equal(TimeSpan.FromSeconds(90), settings.Workflow);
        Assert.Equal(TimeSpan.FromSeconds(7), settings.Step);
        Assert.Equal(TimeSpan.FromSeconds(120), settings.ByType["LlmStep"]);
        Assert.False(settings.ByType.ContainsKey("ScriptStep"));
        Assert.Null(settings.Tool);
        Assert.Equal(TimeSpan.FromSeconds(45), TimeoutSettings.From(Timeouts("""{ "DefaultToolTimeout": 45 }""")).Tool);
    }

    [Fact]
    public async Task The_framework_gets_the_tool_limit_only_when_it_is_set()
    {
        await using TestWorkspace ws = new();
        await using ServiceProvider services = EngineServices
            .Create(ws.Options, Timeouts("""{ "DefaultToolTimeout": 120 }"""), LlmServiceMode.None)
            .BuildServiceProvider();
        Assert.Equal(TimeSpan.FromSeconds(120),
            services.GetRequiredService<Microsoft.Extensions.Options.IOptions<AITaskAgent.Configuration.AITaskAgentOptions>>().Value.Timeouts.DefaultToolTimeout);

        await using ServiceProvider defaults = EngineServices.Create(ws.Options, null, LlmServiceMode.None).BuildServiceProvider();
        Assert.Equal(Timeout.InfiniteTimeSpan,
            defaults.GetRequiredService<Microsoft.Extensions.Options.IOptions<AITaskAgent.Configuration.AITaskAgentOptions>>().Value.Timeouts.DefaultToolTimeout);
    }

    [Fact]
    public async Task The_framework_gets_the_workflow_and_default_step_limits()
    {
        await using TestWorkspace ws = new();
        await using ServiceProvider services = EngineServices
            .Create(ws.Options, Timeouts("""{ "DefaultWorkflowTimeout": 900, "DefaultStepTimeout": 45 }"""), LlmServiceMode.Stub)
            .BuildServiceProvider();
        AITaskAgent.Core.Execution.IPipeline pipeline = services.GetRequiredService<AITaskAgent.Core.Execution.IPipeline>();
        Assert.Equal(TimeSpan.FromSeconds(900), pipeline.DefaultPipelineTimeout);
        Assert.Equal(TimeSpan.FromSeconds(45), pipeline.DefaultStepTimeout);

        await using ServiceProvider defaults = EngineServices.Create(ws.Options, null, LlmServiceMode.None).BuildServiceProvider();
        pipeline = defaults.GetRequiredService<AITaskAgent.Core.Execution.IPipeline>();
        Assert.Equal(TimeSpan.FromMinutes(30), pipeline.DefaultPipelineTimeout);
        Assert.Equal(TimeSpan.FromMinutes(5), pipeline.DefaultStepTimeout);
    }

    [Fact]
    public async Task The_per_type_limit_is_set_on_steps_without_their_own_and_containers_get_the_workflow_limit()
    {
        await using TestWorkspace ws = new();
        JsonObject env = Timeouts("""{ "DefaultWorkflowTimeout": 600, "Steps": { "ScriptStep": 11 } }""");
        await using ServiceProvider services = EngineServices.Create(ws.Options, env, LlmServiceMode.None).BuildServiceProvider();
        YamlPipeline pipeline = services.GetRequiredService<YamlPipelineFactory>().CreateFromYaml("""
            name: t
            steps:
              - id: group
                type: GroupStep
                steps:
                  - id: inner
                    type: ScriptStep
                    script: return 1;
                  - id: explicit
                    type: ScriptStep
                    timeout: "00:00:03"
                    script: return 2;
              - id: loose
                type: ScriptStep
                script: return 3;
            """);

        TimeoutSettings.From(env).Apply(pipeline.Steps, ws.Catalog);

        GroupStep group = Assert.IsAssignableFrom<GroupStep>(pipeline.Steps.Single(s => s.Name == "group"));
        Assert.Equal(TimeSpan.FromSeconds(600), group.Timeout);
        Assert.Equal(TimeSpan.FromSeconds(11), group.Steps.Single(s => s.Name == "inner").Timeout);
        Assert.Equal(TimeSpan.FromSeconds(3), group.Steps.Single(s => s.Name == "explicit").Timeout);
        Assert.Equal(TimeSpan.FromSeconds(11), pipeline.Steps.Single(s => s.Name == "loose").Timeout);
    }

    [Fact]
    public async Task A_step_type_without_an_entry_keeps_the_framework_default()
    {
        await using TestWorkspace ws = new();
        JsonObject env = Timeouts("""{ "Steps": { "LlmStep": 600 } }""");
        await using ServiceProvider services = EngineServices.Create(ws.Options, env, LlmServiceMode.None).BuildServiceProvider();
        YamlPipeline pipeline = services.GetRequiredService<YamlPipelineFactory>().CreateFromYaml("""
            name: t
            steps:
              - id: s
                type: ScriptStep
                script: return 1;
            """);
        TimeoutSettings.From(env).Apply(pipeline.Steps, ws.Catalog);
        Assert.Null(pipeline.Steps[0].Timeout);
    }

    [Fact]
    public async Task The_catalog_publishes_the_defaults_the_service_types_and_the_container_tags()
    {
        await using TestWorkspace ws = new();
        Catalog.CatalogDto catalog = ws.Catalog.Catalog;
        Assert.Equal(1800, catalog.Timeouts!.DefaultWorkflowSeconds);
        Assert.Equal(300, catalog.Timeouts.DefaultStepSeconds);
        Assert.Contains("GroupStep", catalog.Timeouts.ContainerTags);
        Assert.DoesNotContain("ScriptStep", catalog.Timeouts.ContainerTags);
        Assert.Equal(["openai", "openrouter", "azure-openai", "gemini", "claude-code"], catalog.Llm!.ServiceTypes.Select(t => t.Name));
        Assert.Equal([true, true, true, true, true], catalog.Llm.ServiceTypes.Select(t => t.ListsModels));
    }

    // ── Real cuts ────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_slow_script_is_cut_by_the_limit_of_its_type_and_the_error_says_so()
    {
        await using TestWorkspace ws = new(packageName: "slow");
        ws.Environment.Save(Timeouts("""{ "Steps": { "ScriptStep": 1 } }"""));
        ws.Store.SaveWorkflow(SlowScript);

        Stopwatch clock = Stopwatch.StartNew();
        string runId = await ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id, Input = JsonValue.Create("x") });
        RunInfo info = await ws.Runs.WaitAsync(runId).WaitAsync(TimeSpan.FromSeconds(60));
        clock.Stop();

        Assert.Equal(RunStatuses.Failed, info.Status);
        Assert.Equal("Step slow exceeded its limit of 1 s", info.Error);
        Assert.Equal(ErrorTypes.Timeout, info.ErrorType);
        Assert.True(clock.Elapsed < CutWithin, $"cut after {clock.Elapsed}");

        List<RunEventDto> events = await Events(ws, runId);
        RunEventDto completed = Assert.Single(events, e => e.Type == RunEventTypes.StepCompleted && e.StepId == "slow");
        Assert.Equal("Timeout", completed.Data!["errorType"]!.GetValue<string>());
        Assert.Equal("Step slow exceeded its limit of 1 s", completed.Data["error"]!.GetValue<string>());
        RunEventDto timeout = Assert.Single(events, e => e.Type == RunEventTypes.StepTimeout);
        Assert.Equal("Timeout", timeout.Data!["errorType"]!.GetValue<string>());
        Assert.Contains("exceeded its limit of 1 s", timeout.Message, StringComparison.Ordinal);
        RunEventDto failed = Assert.Single(events, e => e.Type == RunEventTypes.RunFailed);
        Assert.Equal("Timeout", failed.Data!["errorType"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_limit_for_another_type_does_not_cut_the_script()
    {
        await using TestWorkspace ws = new(packageName: "other");
        ws.Environment.Save(Timeouts("""{ "Steps": { "LlmStep": 1 } }"""));
        ws.Store.SaveWorkflow(SlowScript.Replace("45000", "2500", StringComparison.Ordinal));

        string runId = await ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id, Input = JsonValue.Create("x") });
        RunInfo info = await ws.Runs.WaitAsync(runId).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(RunStatuses.Completed, info.Status);
        Assert.Null(info.ErrorType);
        Assert.True(info.Result!["done"]!.GetValue<bool>());
    }

    [Fact]
    public async Task The_workflow_limit_ends_the_run_with_a_workflow_timeout()
    {
        await using TestWorkspace ws = new(packageName: "wf");
        ws.Environment.Save(Timeouts("""{ "DefaultWorkflowTimeout": 1 }"""));
        ws.Store.SaveWorkflow(SlowScript);

        Stopwatch clock = Stopwatch.StartNew();
        string runId = await ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id, Input = JsonValue.Create("x") });
        RunInfo info = await ws.Runs.WaitAsync(runId).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(RunStatuses.Failed, info.Status);
        Assert.Equal(ErrorTypes.WorkflowTimeout, info.ErrorType);
        Assert.Contains("The workflow exceeded its limit of 1 s", info.Error, StringComparison.Ordinal);
        Assert.True(clock.Elapsed < CutWithin, $"cut after {clock.Elapsed}");
    }

    [Fact]
    public async Task A_cancelled_run_is_not_a_timeout()
    {
        await using TestWorkspace ws = new(packageName: "cancel");
        ws.Store.SaveWorkflow(SlowScript);
        string runId = await ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id, Input = JsonValue.Create("x") });
        await Task.Delay(500);
        ws.Runs.Cancel(runId);
        RunInfo info = await ws.Runs.WaitAsync(runId).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(RunStatuses.Cancelled, info.Status);
        Assert.Null(info.ErrorType);
    }

    [Fact]
    public async Task A_script_that_throws_reports_the_exception_type()
    {
        await using TestWorkspace ws = new(packageName: "boom");
        ws.Store.SaveWorkflow("""
            name: boom
            steps:
              - id: boom
                type: ScriptStep
                script: |
                  throw new Error("nope");
            """);
        string runId = await ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id, Input = JsonValue.Create("x") });
        RunInfo info = await ws.Runs.WaitAsync(runId).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(RunStatuses.Failed, info.Status);
        Assert.NotNull(info.ErrorType);
        Assert.NotEqual(ErrorTypes.Timeout, info.ErrorType);
        List<RunEventDto> events = await Events(ws, runId);
        Assert.Equal(info.ErrorType, Assert.Single(events, e => e.Type == RunEventTypes.StepCompleted && e.StepId == "boom").Data!["errorType"]!.GetValue<string>());
    }

    private static async Task<List<RunEventDto>> Events(TestWorkspace ws, string runId)
    {
        (IReadOnlyList<RunEventDto> replay, RunEventReader live) = ws.Runs.GetEvents(runId)!.Subscribe(0);
        List<RunEventDto> events = [.. replay];
        using (live)
        {
            await foreach (RunEventDto evt in live.Reader.ReadAllAsync())
            {
                events.Add(evt);
            }
        }

        return events;
    }

    // ── Error types ──────────────────────────────────────────────────────────

    [Fact]
    public void Exceptions_map_to_their_error_type()
    {
        Assert.Equal("Timeout", ErrorTypes.Of(new TimeoutException("t")));
        Assert.Equal("Timeout", ErrorTypes.Of(new LlmProviderException("slow", new TimeoutException(), isRetriable: true)));
        Assert.Equal("Cancelled", ErrorTypes.Of(new OperationCanceledException()));
        Assert.Equal("Cancelled", ErrorTypes.Of(new TaskCanceledException()));
        Assert.Equal("LlmHttp401", ErrorTypes.Of(new LlmProviderException("m", new HttpRequestException("HTTP 401: {\"error\":\"bad key\"}"), isRetriable: false)));
        Assert.Equal("LlmHttp429", ErrorTypes.Of(new LlmProviderException("m", new HttpRequestException("x", null, HttpStatusCode.TooManyRequests), isRetriable: true)));
        Assert.Equal("LlmProvider", ErrorTypes.Of(new LlmProviderException("empty", null, isRetriable: false)));
        Assert.Equal("ToolIterationLimit", ErrorTypes.Of(new ToolIterationLimitExceededException("s", 3)));
        Assert.Equal("Exception:InvalidOperationException", ErrorTypes.Of(new InvalidOperationException("x")));
        Assert.Equal("Exception:FormatException", ErrorTypes.Of(new FormatException("x")));
    }

    [Fact]
    public void An_error_without_exception_is_a_validation_error_and_no_error_has_no_type()
    {
        Assert.Null(ErrorTypes.Of((IStepError?)null));
        Assert.Equal("Validation", ErrorTypes.Of(new StepError { Message = "invalid JSON" }));
        Assert.Equal("Timeout", ErrorTypes.Of(new StepError { Message = "m", OriginalException = new TimeoutException() }));
    }
}
