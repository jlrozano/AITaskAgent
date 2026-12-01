using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.StepResults;
using Microsoft.Extensions.DependencyInjection;
using AITaskAgent.YAML.Execution;
using Newtonsoft.Json.Linq;
using System.Diagnostics;
using YamlDotNet.RepresentationModel;

namespace OddAgent.Tests;

/// <summary>
/// Valoración de la simulación 2026-11-01, §2 y §5.1: el flujo murió con «Step work exceeded its limit of 60 s» porque el motor da 1 minuto por step y 10 por ejecución.
/// Ahora los límites son de <see cref="OddSettings"/> (<c>stepTimeoutMinutes</c> 30, <c>pipelineTimeoutMinutes</c> 60) y los steps compuestos del paquete no llevan límite propio.
/// One collection: the fake tools are found through PATH, which is process-wide.
/// </summary>
[Collection("OddFakePath")]
public sealed class OddTimeoutsTests
{
    /// <summary>
    /// The ids of the steps of <c>workflow.yaml</c> that run other steps inside their own single execution (a LoopStep or a ParallelStep: the framework counts the time of
    /// ALL their children against their one limit) and declare «no limit», so that the pipeline limit covers them. A SwitchStep only routes, it does not wrap its branches.
    /// </summary>
    private static readonly string[] Composites = ["explore", "doc_loop", "plan_loop", "work", "work_batch"];

    private const string Infinite = "-00:00:00.0010000";

    // ── Settings: defaults, sources, validation ──────────────────────────────

    [Fact]
    public void Defaults_are_30_minutes_per_step_and_60_per_run()
    {
        OddSettings settings = new();

        Assert.Equal(30, settings.StepTimeoutMinutes);
        Assert.Equal(60, settings.PipelineTimeoutMinutes);
        Assert.Equal(TimeSpan.FromMinutes(30), settings.StepTimeout);
        Assert.Equal(TimeSpan.FromMinutes(60), settings.PipelineTimeout);
        settings.Validate();
    }

    [Fact]
    public void The_json_file_and_the_environment_set_them_and_the_environment_wins()
    {
        OddSettings fromJson = OddSettings.FromJson("""{ "stepTimeoutMinutes": 45, "pipelineTimeoutMinutes": 120 }""");
        Assert.Equal(45, fromJson.StepTimeoutMinutes);
        Assert.Equal(120, fromJson.PipelineTimeoutMinutes);

        string file = Path.Combine(Path.GetTempPath(), "odd-timeouts-" + Guid.NewGuid().ToString("N")[..8] + ".json");
        File.WriteAllText(file, """{ "stepTimeoutMinutes": 45, "pipelineTimeoutMinutes": 120 }""");
        try
        {
            OddSettings merged = OddSettings.Load(file, name => name switch
            {
                OddSettings.EnvStepTimeoutMinutes => "10.5",
                _ => null
            });

            Assert.Equal(10.5, merged.StepTimeoutMinutes);
            Assert.Equal(120, merged.PipelineTimeoutMinutes);
            Assert.Equal(TimeSpan.FromSeconds(630), merged.StepTimeout);

            OddSettings both = OddSettings.Load(null, name => name switch
            {
                OddSettings.EnvStepTimeoutMinutes => "5",
                OddSettings.EnvPipelineTimeoutMinutes => "0",
                _ => null
            });

            Assert.Equal(5, both.StepTimeoutMinutes);
            Assert.Equal(Timeout.InfiniteTimeSpan, both.PipelineTimeout);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void The_example_settings_file_documents_the_defaults()
    {
        OddSettings example = OddSettings.Load(Path.Combine(AppContext.BaseDirectory, "odd.settings.example.json"), _ => null);

        Assert.Equal(OddSettings.DefaultStepTimeoutMinutes, example.StepTimeoutMinutes);
        Assert.Equal(OddSettings.DefaultPipelineTimeoutMinutes, example.PipelineTimeoutMinutes);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("999999")]
    public void A_negative_or_absurd_limit_is_a_configuration_error_that_names_the_setting(string minutes)
    {
        OddSettings step = OddSettings.FromJson($$"""{ "stepTimeoutMinutes": {{minutes}} }""");
        Assert.Contains("stepTimeoutMinutes", Assert.Throws<OddConfigurationException>(step.Validate).Message, StringComparison.Ordinal);

        OddSettings run = OddSettings.FromJson($$"""{ "pipelineTimeoutMinutes": {{minutes}} }""");
        Assert.Contains("pipelineTimeoutMinutes", Assert.Throws<OddConfigurationException>(run.Validate).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_variable_that_is_not_a_number_is_a_configuration_error_that_names_the_variable()
    {
        OddConfigurationException error = Assert.Throws<OddConfigurationException>(() =>
            OddSettings.Load(null, name => name == OddSettings.EnvPipelineTimeoutMinutes ? "una hora" : null));

        Assert.Contains(OddSettings.EnvPipelineTimeoutMinutes, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Zero_is_no_limit()
    {
        OddSettings settings = new() { StepTimeoutMinutes = 0, PipelineTimeoutMinutes = 0 };

        settings.Validate();
        Assert.Equal(Timeout.InfiniteTimeSpan, settings.StepTimeout);
        Assert.Equal(Timeout.InfiniteTimeSpan, settings.PipelineTimeout);
    }

    // ── The host's own turn limit against the run limit ──────────────────────

    [Fact]
    public void The_defaults_of_the_host_and_of_the_console_fit_inside_the_run_limit()
    {
        OddSettings settings = new();

        // OddHostOptions.TurnTimeoutMinutes is 30 and OddCliHost.DefaultTurnTimeoutMinutes is 60 (--turn-timeout changes it); the run limit is 60.
        Assert.Null(settings.TurnTimeoutWarning(TimeSpan.FromMinutes(new OddAgent.Host.OddHostOptions().TurnTimeoutMinutes)));
        Assert.Null(settings.TurnTimeoutWarning(TimeSpan.FromMinutes(OddAgent.Cli.OddCliHost.DefaultTurnTimeoutMinutes)));
        Assert.True(new OddAgent.Host.OddHostOptions().TurnTimeoutMinutes <= settings.PipelineTimeoutMinutes);
    }

    [Fact]
    public void A_turn_limit_longer_than_the_run_limit_gets_a_warning_and_no_limit_never_does()
    {
        OddSettings settings = new() { PipelineTimeoutMinutes = 20 };

        string? warning = settings.TurnTimeoutWarning(TimeSpan.FromMinutes(30));
        Assert.NotNull(warning);
        Assert.Contains("pipelineTimeoutMinutes", warning, StringComparison.Ordinal);
        Assert.Contains("30", warning, StringComparison.Ordinal);
        Assert.Contains("20", warning, StringComparison.Ordinal);
        Assert.Null(settings.TurnTimeoutWarning(TimeSpan.FromMinutes(20)));
        Assert.Null(new OddSettings { PipelineTimeoutMinutes = 0 }.TurnTimeoutWarning(TimeSpan.FromDays(3)));
    }

    // ── The engine really gets them ──────────────────────────────────────────

    [Fact]
    public void The_runtime_applies_the_settings_to_the_engine_timeouts()
    {
        using (OddHarness defaults = new(new OddScenario()))
        {
            IPipeline pipeline = defaults.Runtime.Services.GetRequiredService<IPipeline>();
            Assert.Equal(TimeSpan.FromMinutes(30), pipeline.DefaultStepTimeout);
            Assert.Equal(TimeSpan.FromMinutes(60), pipeline.DefaultPipelineTimeout);
        }

        using (OddHarness custom = new(new OddScenario(), s => { s.StepTimeoutMinutes = 7; s.PipelineTimeoutMinutes = 90; }))
        {
            IPipeline pipeline = custom.Runtime.Services.GetRequiredService<IPipeline>();
            Assert.Equal(TimeSpan.FromMinutes(7), pipeline.DefaultStepTimeout);
            Assert.Equal(TimeSpan.FromMinutes(90), pipeline.DefaultPipelineTimeout);
        }

        using (OddHarness none = new(new OddScenario(), s => { s.StepTimeoutMinutes = 0; s.PipelineTimeoutMinutes = 0; }))
        {
            IPipeline pipeline = none.Runtime.Services.GetRequiredService<IPipeline>();
            Assert.Equal(Timeout.InfiniteTimeSpan, pipeline.DefaultStepTimeout);
            Assert.Equal(Timeout.InfiniteTimeSpan, pipeline.DefaultPipelineTimeout);
        }
    }

    [Fact]
    public void The_composite_steps_that_wrap_long_work_declare_no_limit_and_nothing_else_declares_one()
    {
        Dictionary<string, string> declared = [];
        using StreamReader reader = new(Path.Combine(OddHarness.PackageDirectory, "workflow.yaml"));
        YamlStream yaml = [];
        yaml.Load(reader);
        Collect(yaml.Documents[0].RootNode, declared);

        Assert.Equal(Composites.Order(), declared.Keys.Order());
        Assert.All(declared, d => Assert.Equal(Infinite, d.Value));
    }

    [Fact]
    public void The_engine_reads_that_declaration_as_no_limit()
    {
        using OddHarness h = new(new OddScenario());

        // The same text the package uses, on a loop and on a parallel of a small pipeline compiled by the same engine; a step without it keeps the engine's default (null).
        YamlPipeline pipeline = h.Create("""
            steps:
              - id: loop
                type: LoopStep
                maxIterations: 1
                timeout: "-00:00:00.0010000"
                steps:
                  - id: inner
                    type: ScriptStep
                    script: return 1;
              - id: plain
                type: ScriptStep
                script: return 2;
            """);

        Assert.Equal(Timeout.InfiniteTimeSpan, pipeline.Steps.Single(s => s.Name == "loop").Timeout);
        Assert.Null(pipeline.Steps.Single(s => s.Name == "plain").Timeout);
        Assert.Null(h.Runtime.Pipeline.Steps.Single(s => s.Name == "intake").Timeout);
    }

    private static void Collect(YamlNode node, Dictionary<string, string> into)
    {
        switch (node)
        {
            case YamlMappingNode map:
                string? id = map.Children.TryGetValue(new YamlScalarNode("id"), out YamlNode? idNode) ? (idNode as YamlScalarNode)?.Value : null;
                if (id != null && map.Children.TryGetValue(new YamlScalarNode("timeout"), out YamlNode? timeout))
                {
                    into[id] = ((YamlScalarNode)timeout).Value!;
                }

                foreach (KeyValuePair<YamlNode, YamlNode> child in map.Children)
                {
                    Collect(child.Value, into);
                }

                break;
            case YamlSequenceNode sequence:
                foreach (YamlNode child in sequence.Children)
                {
                    Collect(child, into);
                }

                break;
        }
    }

    // ── Before and after: the same run, with and without the composites' declaration ────

    /// <summary>
    /// Every model call takes 3.2 s and a step may take 6 s: no step is slow, but the two calls of a lane of <c>work_batch</c> (test and implementation) add up to more.
    /// A composite with no limit of its own inherits the step limit and counts ALL its children: that is what killed <c>work</c> at 60 s in the simulation.
    /// </summary>
    private const double StepMinutes = 0.1;

    private static readonly TimeSpan CallDelay = TimeSpan.FromMilliseconds(3200);

    [Fact]
    public async Task Before_a_composite_with_no_limit_of_its_own_dies_at_the_step_limit_even_if_every_child_is_fast()
    {
        string old = CopyPackage(stripCompositeTimeouts: true);
        try
        {
            using OddHarness h = new(new OddScenario(), s => { s.StepTimeoutMinutes = StepMinutes; s.PipelineTimeoutMinutes = 10; }, old);
            await h.PrepareAsync();
            h.Llm.BeforeCall = ct => Task.Delay(CallDelay, ct);

            IStepResult result = await h.RunAsync().WaitAsync(TimeSpan.FromMinutes(2));

            Assert.True(result.HasError);
            Assert.Contains("exceeded its limit of 6 s", result.Error!.Message, StringComparison.Ordinal);
            Assert.Contains("Step work exceeded its limit", result.Error!.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(old, recursive: true);
        }
    }

    [Fact]
    public async Task After_the_same_run_finishes_with_the_package_as_it_is()
    {
        using OddHarness h = new(new OddScenario(), s => { s.StepTimeoutMinutes = StepMinutes; s.PipelineTimeoutMinutes = 10; });
        await h.PrepareAsync();
        h.Llm.BeforeCall = ct => Task.Delay(CallDelay, ct);

        IStepResult result = await h.RunAsync().WaitAsync(TimeSpan.FromMinutes(3));

        Assert.False(result.HasError, result.Error?.Message);
        JObject json = (JObject)(result.Value as JToken ?? JToken.FromObject(result.Value!));
        Assert.Equal("done", (string?)json["status"]);
        Assert.Single(h.Llm.Of(OddCall.CoderGreen));
    }

    [Fact]
    public async Task A_leaf_that_is_really_slow_is_still_cut_by_the_step_limit()
    {
        using OddHarness h = new(new OddScenario(), s => { s.StepTimeoutMinutes = 0.025; s.PipelineTimeoutMinutes = 10; });
        await h.PrepareAsync();
        h.Llm.BeforeCall = ct => Task.Delay(TimeSpan.FromSeconds(10), ct);

        IStepResult result = await h.RunAsync().WaitAsync(TimeSpan.FromMinutes(2));

        Assert.True(result.HasError);
        Assert.Contains("exceeded its limit of 2 s", result.Error!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_pipeline_limit_still_cuts_the_whole_run()
    {
        using OddHarness h = new(new OddScenario(), s => { s.StepTimeoutMinutes = 5; s.PipelineTimeoutMinutes = 0.05; });
        await h.PrepareAsync();
        h.Llm.BeforeCall = ct => Task.Delay(CallDelay, ct);
        Stopwatch clock = Stopwatch.StartNew();

        IStepResult? result = null;
        Exception? cut = null;
        try
        {
            result = await h.RunAsync().WaitAsync(TimeSpan.FromMinutes(2));
        }
        catch (OperationCanceledException e)
        {
            cut = e;
        }

        Assert.True(cut is not null || result!.HasError, "the run finished although the pipeline limit (3 s) was far shorter than the work");
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), $"the cut came after {clock.Elapsed}");
        Assert.Empty(h.Llm.Of(OddCall.CoderRed));
    }

    // The package copied with the `timeout:` lines of the composites removed: how it was when the simulation died.
    private static string CopyPackage(bool stripCompositeTimeouts)
    {
        string target = Path.Combine(Path.GetTempPath(), "odd-pkg-" + Guid.NewGuid().ToString("N")[..8]);
        foreach (string file in Directory.EnumerateFiles(OddHarness.PackageDirectory, "*", SearchOption.AllDirectories))
        {
            string destination = Path.Combine(target, Path.GetRelativePath(OddHarness.PackageDirectory, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination);
        }

        if (stripCompositeTimeouts)
        {
            string yaml = Path.Combine(target, "workflow.yaml");
            string[] lines = File.ReadAllLines(yaml);
            string[] kept = [.. lines.Where(l => !l.TrimStart().StartsWith("timeout: \"" + Infinite + "\"", StringComparison.Ordinal))];
            Assert.Equal(Composites.Length, lines.Length - kept.Length);
            File.WriteAllLines(yaml, kept);
        }

        return target;
    }
}
