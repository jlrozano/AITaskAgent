using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Hooks;
using AITaskAgent.Core.StepResults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Engine;
using WorkflowDesigner.Core.Execution;
using WorkflowDesigner.Core.Validation;

namespace WorkflowDesigner.Core.Tests;

/// <summary>Hooks, validators and result validators in the designer (architecture §14): document, YAML round trip, validation, listing and a run.</summary>
public sealed class HooksTests
{
    /// <summary>A validator that fails for every value whose JSON text contains "bad".</summary>
    private sealed class DiValidator : IStepValidator
    {
        public string Id => "Di.Check";

        public Task<(bool IsValid, string? Error)> ValidateAsync(IStepResult result, AITaskAgent.Core.Models.PipelineContext context, CancellationToken cancellationToken)
            => Task.FromResult<(bool, string?)>((true, null));
    }

    /// <summary>Registers the hooks of these tests the way a host does: its own registry in <c>ConfigureEngineServices</c>.</summary>
    internal static void RegisterTestHooks(IServiceCollection services)
    {
        HookRegistry registry = new();
        registry.Add("Test.Tag", HookKind.Hook, (HookAround<PostProcessArgs, IStepResult>)((_, next) => next()), "Passes the result through.");
        registry.Add("Test.Done", HookKind.Hook, (Func<FinalizeArgs, Task>)(_ => Task.CompletedTask));
        registry.Add("Test.NoBad", HookKind.StepValidator, (Func<ValidateArgs, Task<(bool IsValid, string? Error)>>)(args =>
            Task.FromResult<(bool, string?)>(args.Result.Value?.ToString()?.Contains("bad", StringComparison.Ordinal) == true ? (false, "contains bad") : (true, null))));
        registry.Add("Test.Shape", HookKind.ResultValidator, (Func<ResultValidateArgs, Task<(bool IsValid, string? Error)>>)(args =>
            Task.FromResult<(bool, string?)>(args.Result.Value?.ToString()?.Contains("ugly", StringComparison.Ordinal) == true ? (false, "shape is ugly") : (true, null))));
        services.RemoveAll<HookRegistry>();
        services.RemoveAll<IHookRegistry>();
        services.AddSingleton(registry);
        services.AddSingleton<IHookRegistry>(registry);
        services.AddSingleton<IStepValidator, DiValidator>();
    }

    private static TestWorkspace Workspace() => new(configure: o =>
    {
        Action<IServiceCollection>? previous = o.ConfigureEngineServices;
        o.ConfigureEngineServices = services =>
        {
            previous?.Invoke(services);
            RegisterTestHooks(services);
        };
    });

    private static StepNode Script(string id, string script = "return input;") => new()
    {
        Id = id,
        Type = "ScriptStep",
        Properties = new JsonObject { ["script"] = script }
    };

    [Fact]
    public async Task Hooks_and_validators_round_trip_through_yaml_and_the_document_json()
    {
        await Task.CompletedTask;
        await using TestWorkspace ws = Workspace();
        const string yaml = """
            name: hooked
            steps:
              - id: s
                type: ScriptStep
                hooks:
                  postProcess: Test.Tag
                  onFinalize: Test.Done
                validators:
                  - Test.NoBad
                resultValidators:
                  - Test.Shape
                  - schema:Out
                script: return input;
            """;

        WorkflowDocument document = ws.Reader.Read(yaml).Document;
        StepNode step = Assert.Single(document.Steps);

        Assert.Equal(["postProcess", "onFinalize"], step.Hooks!.Keys);
        Assert.Equal("Test.Tag", step.Hooks["postProcess"]);
        Assert.Equal(["Test.NoBad"], step.Validators);
        Assert.Equal(["Test.Shape", "schema:Out"], step.ResultValidators);
        Assert.False(step.Properties.ContainsKey("hooks"));

        string emitted = YamlEmitter.Emit(document);
        WorkflowDocument again = ws.Reader.Read(emitted).Document;
        StepNode back = Assert.Single(again.Steps);
        Assert.Equal(step.Hooks, back.Hooks);
        Assert.Equal(step.Validators, back.Validators);
        Assert.Equal(step.ResultValidators, back.ResultValidators);
        Assert.Equal(emitted, YamlEmitter.Emit(again));

        // The shared DTO carries them and omits them when absent.
        JsonObject json = (JsonObject)JsonNode.Parse(WorkflowJson.Serialize(document))!;
        JsonObject jsonStep = (JsonObject)json["steps"]![0]!;
        Assert.Equal("Test.Tag", jsonStep["hooks"]!["postProcess"]!.GetValue<string>());
        Assert.Equal("Test.NoBad", jsonStep["validators"]![0]!.GetValue<string>());
        WorkflowDocument fromJson = WorkflowJson.Deserialize<WorkflowDocument>(WorkflowJson.Serialize(document))!;
        Assert.Equal(step.Hooks, fromJson.Steps[0].Hooks);
        Assert.False(((JsonObject)JsonNode.Parse(WorkflowJson.Serialize(new WorkflowDocument { Name = "x", Steps = [Script("a")] }))!)["steps"]![0]!.AsObject().ContainsKey("hooks"));
    }

    [Theory]
    [InlineData("hooks: [a]", "'hooks' must be a mapping")]
    [InlineData("validators: x", "'validators' must be a list of names")]
    [InlineData("resultValidators: {a: b}", "'resultValidators' must be a list of names")]
    public async Task A_malformed_key_is_reported_with_its_step(string line, string expected)
    {
        await Task.CompletedTask;
        await using TestWorkspace ws = Workspace();

        WorkflowYamlException ex = Assert.Throws<WorkflowYamlException>(() => ws.Reader.Read($"name: n\nsteps:\n  - id: s\n    type: ScriptStep\n    {line}\n    script: return 1;\n"));

        Assert.Contains(ex.Errors, e => e.Message.Contains(expected, StringComparison.Ordinal) && e.StepId == "s");
    }

    [Fact]
    public async Task Registered_names_validate_and_compile()
    {
        await using TestWorkspace ws = Workspace();
        StepNode step = Script("s");
        step.Hooks = new() { ["postProcess"] = "Test.Tag", ["onFinalize"] = "Test.Done" };
        step.Validators = ["Test.NoBad", "Di.Check"];
        step.ResultValidators = ["Test.Shape"];

        ValidationResult result = await ws.Validator.ValidateAsync(ws.Main, new WorkflowDocument { Name = "ok", Steps = [step] });

        Assert.True(result.Ok, string.Join("\n", result.Errors.Select(e => e.Message)));
        Assert.DoesNotContain(result.Warnings, w => w.Message.Contains("maxRetries", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Every_wrong_name_is_reported_at_once_with_its_kind_slot_and_line()
    {
        await using TestWorkspace ws = Workspace();
        await ws.Store.SaveSchemaAsync("Out", """{ "type": "object" }""");
        StepNode step = Script("s");
        step.Hooks = new() { ["nope"] = "Test.Tag", ["onFinalize"] = "Missing.Hook", ["postProcess"] = "Test.NoBad" };
        step.Validators = ["Test.Shape", "Absent"];
        step.ResultValidators = ["schema:Out", "schema:Nowhere", "Test.NoBad"];
        WorkflowDocument document = new() { Name = "bad", Steps = [step] };
        EmittedYaml emitted = YamlEmitter.EmitWithMap(document);
        int hooksLine = Array.FindIndex(emitted.Yaml.Split('\n'), l => l.TrimStart().StartsWith("hooks:", StringComparison.Ordinal)) + 1;

        ValidationResult result = await ws.Validator.ValidateAsync(ws.Main, document);

        Assert.False(result.Ok);
        string all = string.Join("\n", result.Errors.Select(e => e.Message));
        Assert.Contains("'nope' is not a hook slot of 'ScriptStep'", all);
        Assert.Contains("hooks.onFinalize: 'Missing.Hook' is not a registered hook", all);
        Assert.Contains("hooks.postProcess: 'Test.NoBad' is a step validator, not a hook", all);
        Assert.Contains("validators: 'Test.Shape' is a result validator, not a step validator", all);
        Assert.Contains("validators: 'Absent' is not a registered step validator", all);
        Assert.Contains("'schema:Nowhere' names a schema that does not exist", all);
        Assert.Contains("resultValidators: 'Test.NoBad' is a step validator, not a result validator", all);
        Assert.DoesNotContain("schema:Out'", all);
        Assert.Equal(7, result.Errors.Count);
        Assert.All(result.Errors, e => Assert.Equal("s", e.StepId));
        Assert.Equal(hooksLine, result.Errors.First(e => e.Message.Contains("nope", StringComparison.Ordinal)).Line);
    }

    [Fact]
    public async Task The_signature_is_checked_by_the_factory_when_the_pipeline_is_built()
    {
        await using TestWorkspace ws = Workspace();
        StepNode step = Script("s");
        step.Hooks = new() { ["onFinalize"] = "Test.Tag" }; // registered with another delegate type (postProcess around)

        ValidationResult result = await ws.Validator.ValidateAsync(ws.Main, new WorkflowDocument { Name = "n", Steps = [step] });

        WorkflowError error = Assert.Single(result.Errors);
        Assert.Contains("signature", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("s", error.StepId);
    }

    [Theory]
    [InlineData("ScriptStep", 3, true)]
    [InlineData("ScriptStep", 1, false)]
    [InlineData("ScriptStep", null, false)]
    public async Task A_validator_on_a_deterministic_step_with_retries_warns(string type, int? retries, bool warns)
    {
        await using TestWorkspace ws = Workspace();
        StepNode step = Script("s");
        step.Type = type;
        step.Validators = ["Test.NoBad"];
        if (retries != null)
        {
            step.Properties["maxRetries"] = retries;
        }

        ValidationResult result = await ws.Validator.ValidateAsync(ws.Main, new WorkflowDocument { Name = "n", Steps = [step] });

        Assert.True(result.Ok, string.Join("\n", result.Errors.Select(e => e.Message)));
        Assert.Equal(warns, result.Warnings.Any(w => w.StepId == "s" && w.Message.Contains("maxRetries: 1", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task The_catalog_lists_registered_hooks_and_di_validators_sorted_with_their_kind()
    {
        await Task.CompletedTask;
        await using TestWorkspace ws = Workspace();

        IReadOnlyList<HookInfoDto> hooks = new HookCatalog(ws.Options).List();

        Assert.Equal(["Di.Check", "Test.Done", "Test.NoBad", "Test.Shape", "Test.Tag"], hooks.Select(h => h.Name));
        HookInfoDto tag = hooks.Single(h => h.Name == "Test.Tag");
        Assert.Equal(("hook", "host", "Passes the result through."), (tag.Kind, tag.Source, tag.Description));
        Assert.Equal("HookAround<PostProcessArgs, IStepResult>", tag.Signature);
        Assert.Equal("stepValidator", hooks.Single(h => h.Name == "Test.NoBad").Kind);
        Assert.Equal("resultValidator", hooks.Single(h => h.Name == "Test.Shape").Kind);
        HookInfoDto di = hooks.Single(h => h.Name == "Di.Check");
        Assert.Equal(("stepValidator", "di"), (di.Kind, di.Source));
    }

    [Fact]
    public async Task Without_a_host_registration_nothing_is_listed()
    {
        await Task.CompletedTask;
        await using TestWorkspace ws = new();

        Assert.Empty(new HookCatalog(ws.Options).List());
    }

    [Fact]
    public async Task The_catalog_offers_the_hook_slots_and_the_structural_keys_of_each_step()
    {
        await Task.CompletedTask;
        await using TestWorkspace ws = new();

        var script = ws.Catalog.Catalog.Steps.Single(s => s.Tag == "ScriptStep");
        var llm = ws.Catalog.Catalog.Steps.Single(s => s.Tag == "LlmStep");

        Assert.Contains("postProcess", script.HookSlots!.Select(h => h.Name));
        Assert.DoesNotContain("onToolLimit", script.HookSlots!.Select(h => h.Name));
        Assert.Contains("onToolLimit", llm.HookSlots!.Select(h => h.Name));
        Assert.All(new[] { script, llm }, s => Assert.Subset(s.Structural.ToHashSet(), new HashSet<string> { "hooks", "validators", "resultValidators" }));
    }

    [Fact]
    public async Task A_run_applies_the_validators_a_failing_one_fails_the_step()
    {
        await using TestWorkspace ws = Workspace();
        StepNode good = Script("good", "return { v: 'fine' };");
        good.Validators = ["Test.NoBad"];
        good.ResultValidators = ["Test.Shape"];
        StepNode bad = Script("bad", "return { v: 'bad' };");
        bad.Validators = ["Test.NoBad"];

        string okRun = await ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id, Document = new WorkflowDocument { Name = "ok", Steps = [good] } });
        RunInfo ok = await ws.Runs.WaitAsync(okRun).WaitAsync(TimeSpan.FromSeconds(60));
        string badRun = await ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id, Document = new WorkflowDocument { Name = "bad", Steps = [bad] } });
        RunInfo failed = await ws.Runs.WaitAsync(badRun).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(RunStatuses.Completed, ok.Status);
        Assert.Equal(RunStatuses.Failed, failed.Status);
        Assert.Contains("contains bad", failed.Error);
    }

    [Fact]
    public async Task A_run_applies_a_result_validator_too()
    {
        await using TestWorkspace ws = Workspace();
        StepNode ugly = Script("ugly", "return { v: 'ugly' };");
        ugly.ResultValidators = ["Test.Shape"];

        string runId = await ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id, Document = new WorkflowDocument { Name = "u", Steps = [ugly] } });
        RunInfo info = await ws.Runs.WaitAsync(runId).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(RunStatuses.Failed, info.Status);
        Assert.Contains("shape is ugly", info.Error);
    }
}
