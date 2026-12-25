using System.Diagnostics;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Execution;
using WorkflowDesigner.Core.Validation;

namespace WorkflowDesigner.Core.Tests;

/// <summary>
/// The <c>timeout</c> of a step: whole seconds in the document, a duration in the YAML the framework gets, a legacy integer in a
/// file read as seconds with a warning (no LLM: slow ScriptSteps are cut by it).
/// </summary>
public sealed class StepTimeoutTests : IAsyncLifetime
{
    // The script would run for 45 s and its own limit (timeoutMs) is 60 s: only the one-second timeout under test can cut it early, and
    // the bound on the time leaves room for the start of the script worker under the load of the full suite.
    private const string Slow = "const end = Date.now() + 45000; while (Date.now() < end) { }\nreturn { done: true };";

    private const string SlowOwnLimit = "timeoutMs: 60000";

    private static readonly TimeSpan CutWithin = TimeSpan.FromSeconds(30);

    private readonly TestWorkspace _ws = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _ws.DisposeAsync();

    private static string Yaml(string timeoutLine, string script = "return 1;")
        => $"name: t\nsteps:\n  - id: s\n    type: ScriptStep\n    {timeoutLine}\n    script: |\n      {script.Replace("\n", "\n      ", StringComparison.Ordinal)}\n";

    private static WorkflowDocument Document(JsonNode? timeout, bool group = false)
    {
        StepNode step = new() { Id = "s", Type = "ScriptStep", Properties = new JsonObject { ["script"] = "return 1;", ["timeout"] = timeout?.DeepClone() } };
        return new WorkflowDocument
        {
            Name = "t",
            Steps = group
                ? [new StepNode { Id = "g", Type = "GroupStep", Properties = new JsonObject { ["timeout"] = timeout?.DeepClone() }, Containers = new() { ["steps"] = StepContainer.FromList([step]) } }]
                : [step]
        };
    }

    // ── Emitting ─────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(3200, "00:53:20")]
    [InlineData(1, "00:00:01")]
    [InlineData(90, "00:01:30")]
    [InlineData(86400, "1.00:00:00")]
    [InlineData(90061, "1.01:01:01")]
    public void Seconds_are_written_as_the_invariant_duration_and_read_back_as_seconds(long seconds, string duration)
    {
        WorkflowDocument document = Document(JsonValue.Create(seconds), group: true);

        string yaml = YamlEmitter.Emit(document);

        Assert.Equal(2, yaml.Split('\n').Count(l => l.TrimStart().StartsWith("timeout: " + duration, StringComparison.Ordinal)));
        WorkflowReadResult read = _ws.Reader.Read(yaml);
        DocumentAssert.Same(document, read.Document);
        Assert.Empty(read.AllWarnings);
        Assert.Null(read.Yaml);
        Assert.Equal(yaml, YamlEmitter.Emit(read.Document));
    }

    [Fact]
    public void The_emitted_line_map_points_at_the_timeout_line()
    {
        EmittedYaml emitted = YamlEmitter.EmitWithMap(Document(JsonValue.Create(30)));
        int line = Array.FindIndex(emitted.Yaml.Split('\n'), l => l.TrimStart().StartsWith("timeout:", StringComparison.Ordinal)) + 1;
        Assert.Equal(line, emitted.LineMap.LineOf("s", "timeout"));
    }

    [Fact]
    public void A_value_that_is_not_valid_seconds_is_written_as_it_is_for_the_validator_to_report()
    {
        string yaml = YamlEmitter.Emit(Document(JsonValue.Create("soon")));
        Assert.Contains("timeout: soon", yaml, StringComparison.Ordinal);
    }

    // ── Reading ──────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("timeout: 00:00:45")]
    [InlineData("timeout: \"00:00:45\"")]
    [InlineData("timeout: '0.00:00:45'")]
    public void A_duration_is_read_as_seconds_with_no_warning(string line)
    {
        WorkflowReadResult read = _ws.Reader.Read(Yaml(line));

        Assert.Equal(45, read.Document.Steps[0].Properties["timeout"]!.GetValue<long>());
        Assert.Empty(read.AllWarnings);
        Assert.Null(read.Yaml);
    }

    [Fact]
    public void A_numeric_timeout_is_seconds_with_a_warning_and_the_text_for_the_engine_has_the_duration_on_the_same_line()
    {
        string yaml = Yaml("timeout: 3200");

        WorkflowReadResult read = _ws.Reader.Read(yaml);

        Assert.Equal(3200, read.Document.Steps[0].Properties["timeout"]!.GetValue<long>());
        WorkflowWarning warning = Assert.Single(read.AllWarnings);
        Assert.Equal("s", warning.StepId);
        Assert.Equal(YamlReader.LegacyTimeoutWarning, warning.Message);
        Assert.Contains("timeout numérico interpretado como segundos; se reescribirá como duración", warning.Message, StringComparison.Ordinal);
        Assert.NotNull(read.Yaml);
        Assert.Equal(yaml.Replace("timeout: 3200", "timeout: 00:53:20", StringComparison.Ordinal), read.Yaml);
        Assert.Equal(yaml.Split('\n').Length, read.Yaml.Split('\n').Length);
        // Saving it (what the designer does) leaves the duration and no warning.
        Assert.Empty(_ws.Reader.Read(YamlEmitter.Emit(read.Document)).AllWarnings);
    }

    [Fact]
    public void Numeric_timeouts_of_nested_steps_are_rewritten_too()
    {
        const string yaml = "name: t\nsteps:\n  - id: g\n    type: GroupStep\n    timeout: 600\n    steps:\n      - id: a\n        type: ScriptStep\n        timeout: 20\n        script: return 1;\n";

        WorkflowReadResult read = _ws.Reader.Read(yaml);

        Assert.Equal(["g", "a"], read.AllWarnings.Select(w => w.StepId));
        Assert.Contains("timeout: 00:10:00", read.Yaml, StringComparison.Ordinal);
        Assert.Contains("timeout: 00:00:20", read.Yaml, StringComparison.Ordinal);
    }

    // ── Validation ───────────────────────────────────────────────────────────

    [Theory]
    [InlineData("timeout: soon")]
    [InlineData("timeout: 0")]
    [InlineData("timeout: -5")]
    [InlineData("timeout: 1.5")]
    [InlineData("timeout: \"3200\"")]
    [InlineData("timeout: 00:00:00")]
    [InlineData("timeout: -00:00:05")]
    [InlineData("timeout: 00:00:01.5")]
    [InlineData("timeout: true")]
    [InlineData("timeout: [1]")]
    public async Task A_value_that_is_not_a_duration_is_a_located_error_before_the_step_is_created(string line)
    {
        _ws.Store.SaveWorkflow(Yaml(line));

        ValidationResult result = await _ws.Validator.ValidatePackageAsync(_ws.Main);

        Assert.False(result.Ok);
        WorkflowError error = Assert.Single(result.Errors);
        Assert.Equal("s", error.StepId);
        Assert.Equal(5, error.Line);
        Assert.Contains("timeout", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("could not be created", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("\"soon\"")]
    [InlineData("0")]
    [InlineData("-3")]
    [InlineData("2.5")]
    [InlineData("\"00:01:00\"")]
    public async Task A_document_with_a_timeout_that_is_not_whole_seconds_is_refused(string json)
    {
        ValidationResult result = await _ws.Validator.ValidateAsync(_ws.Main, Document(JsonNode.Parse(json), group: true));

        Assert.False(result.Ok);
        Assert.Equal(["g", "s"], result.Errors.Select(e => e.StepId).Order(StringComparer.Ordinal));
        Assert.All(result.Errors, e => Assert.NotNull(e.Line));
    }

    [Fact]
    public async Task A_document_with_seconds_validates_and_a_package_with_a_numeric_timeout_validates_with_a_warning()
    {
        Assert.True((await _ws.Validator.ValidateAsync(_ws.Main, Document(JsonValue.Create(3200), group: true))).Ok);

        _ws.Store.SaveWorkflow(Yaml("timeout: 3200"));
        ValidationResult file = await _ws.Validator.ValidatePackageAsync(_ws.Main);
        Assert.True(file.Ok, string.Join("\n", file.Errors.Select(e => e.Message)));
        Assert.Contains(file.Warnings, w => w.StepId == "s" && w.Message == YamlReader.LegacyTimeoutWarning);

        // The editor validates the document, not the file: the saved file still has the number, so the warning stands until it is saved.
        WorkflowDocument document = _ws.Reader.Read(_ws.Store.ReadWorkflow()).Document;
        ValidationResult editing = await _ws.Validator.ValidateAsync(_ws.Main, document);
        Assert.True(editing.Ok);
        Assert.Contains(editing.Warnings, w => w.StepId == "s" && w.Message == YamlReader.LegacyTimeoutWarning);

        _ws.Store.SaveWorkflow(YamlEmitter.Emit(document));
        Assert.DoesNotContain((await _ws.Validator.ValidateAsync(_ws.Main, document)).Warnings, w => w.Message == YamlReader.LegacyTimeoutWarning);
        Assert.DoesNotContain((await _ws.Validator.ValidatePackageAsync(_ws.Main)).Warnings, w => w.Message == YamlReader.LegacyTimeoutWarning);
    }

    [Fact]
    public void The_catalog_offers_the_timeout_of_every_step_type_as_whole_seconds_from_one()
    {
        Assert.All(_ws.Catalog.Catalog.Steps, step =>
        {
            JsonObject timeout = Assert.IsType<JsonObject>(step.Parameters["properties"]!["timeout"]);
            Assert.Equal("integer", timeout["type"]!.GetValue<string>());
            Assert.Equal(1, timeout["minimum"]!.GetValue<int>());
            Assert.Contains("segundos", timeout["description"]!.GetValue<string>(), StringComparison.Ordinal);
        });
    }

    // ── Running ──────────────────────────────────────────────────────────────

    private async Task<RunInfo> Run(RunRequest request)
        => await _ws.Runs.WaitAsync(await _ws.Runs.StartAsync(request)).WaitAsync(TimeSpan.FromSeconds(60));

    [Fact]
    public async Task A_package_with_a_numeric_timeout_runs_and_logs_the_warning()
    {
        _ws.Store.SaveWorkflow(Yaml("timeout: 3200"));

        string runId = await _ws.Runs.StartAsync(new RunRequest { PackageId = _ws.Id, Input = JsonValue.Create("x") });
        RunInfo info = await _ws.Runs.WaitAsync(runId).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(RunStatuses.Completed, info.Status);
        (IReadOnlyList<RunEventDto> replay, RunEventReader live) = _ws.Runs.GetEvents(runId)!.Subscribe(0);
        using (live)
        {
            Assert.Contains(replay, e => e.Level == RunEventLevels.Warning && e.Message?.Contains("timeout numérico", StringComparison.Ordinal) == true);
        }
    }

    [Fact]
    public async Task A_slow_step_is_cut_by_its_own_timeout_of_one_second_given_as_a_number_a_duration_or_a_document()
    {
        foreach (string line in new[] { "timeout: 1", "timeout: 00:00:01" })
        {
            _ws.Store.SaveWorkflow(Yaml(line + "\n    " + SlowOwnLimit, Slow));
            Stopwatch clock = Stopwatch.StartNew();
            RunInfo info = await Run(new RunRequest { PackageId = _ws.Id, Input = JsonValue.Create("x") });

            Assert.Equal(RunStatuses.Failed, info.Status);
            Assert.Equal("Step s exceeded its limit of 1 s", info.Error);
            Assert.Equal(ErrorTypes.Timeout, info.ErrorType);
            Assert.True(clock.Elapsed < CutWithin, $"{line}: cut after {clock.Elapsed}");
        }

        WorkflowDocument document = Document(JsonValue.Create(1));
        document.Steps[0].Properties["script"] = Slow;
        document.Steps[0].Properties["timeoutMs"] = 60000;
        RunInfo fromDocument = await Run(new RunRequest { PackageId = _ws.Id, Document = document, Input = JsonValue.Create("x") });
        Assert.Equal(ErrorTypes.Timeout, fromDocument.ErrorType);
        Assert.Equal("Step s exceeded its limit of 1 s", fromDocument.Error);
    }

    [Fact]
    public async Task The_timeout_of_the_step_wins_over_the_limit_of_its_type()
    {
        _ws.Environment.Save(new JsonObject { ["Timeouts"] = JsonNode.Parse("""{ "Steps": { "ScriptStep": 60 } }""") });
        _ws.Store.SaveWorkflow(Yaml("timeout: 1\n    " + SlowOwnLimit, Slow));

        Stopwatch clock = Stopwatch.StartNew();
        RunInfo info = await Run(new RunRequest { PackageId = _ws.Id, Input = JsonValue.Create("x") });

        Assert.Equal(ErrorTypes.Timeout, info.ErrorType);
        Assert.Equal("Step s exceeded its limit of 1 s", info.Error);
        Assert.True(clock.Elapsed < CutWithin, $"cut after {clock.Elapsed}");
    }
}
