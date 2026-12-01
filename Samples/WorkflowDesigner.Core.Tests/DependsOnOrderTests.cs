using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Execution;
using WorkflowDesigner.Core.Validation;

namespace WorkflowDesigner.Core.Tests;

/// <summary>
/// Pins what the engine really does with <c>dependsOn</c>, because the designer writes linear workflows (no
/// <c>dependsOn</c>) and warns when a document has one. YamlPipelineFactory orders the top-level steps with Kahn's
/// algorithm: steps without dependencies go first in declaration order, then the dependents as they become ready. So
/// mixing steps with and without <c>dependsOn</c> does NOT keep the written order.
/// </summary>
public sealed class DependsOnOrderTests
{
    private const string Mixed = """
        name: mixed
        steps:
          - id: A
            type: ScriptStep
            script: return 1;
          - id: B
            type: ScriptStep
            dependsOn: [A]
            script: return 2;
          - id: C
            type: ScriptStep
            script: return 3;
        """;

    private const string Linear = """
        name: linear
        steps:
          - id: A
            type: ScriptStep
            script: return 1;
          - id: B
            type: ScriptStep
            script: return 2;
          - id: C
            type: ScriptStep
            script: return 3;
        """;

    private static async Task<string[]> StartedOrderAsync(string name, string yaml)
    {
        await using TestWorkspace ws = new();
        ws.Store.SaveWorkflow(yaml);

        string runId = await ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id, Input = JsonNode.Parse("{}")! });
        RunInfo info = await ws.Runs.WaitAsync(runId).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(RunStatuses.Completed, info.Status);

        (IReadOnlyList<RunEventDto> replay, RunEventReader live) = ws.Runs.GetEvents(runId)!.Subscribe(0);
        live.Dispose();
        return [.. replay.Where(e => e.Type == RunEventTypes.StepStarted).Select(e => e.StepId!)];
    }

    [Fact]
    public async Task Mixing_steps_with_and_without_dependsOn_runs_A_C_B_not_the_written_order()
    {
        Assert.Equal(["A", "C", "B"], await StartedOrderAsync("mixed", Mixed));
    }

    [Fact]
    public async Task Without_dependsOn_the_order_is_the_declaration_order()
    {
        Assert.Equal(["A", "B", "C"], await StartedOrderAsync("linear", Linear));
    }

    [Fact]
    public async Task Validation_warns_about_dependsOn_without_changing_ok_or_errors()
    {
        await using TestWorkspace ws = new();

        ValidationResult mixed = await ws.Validator.ValidateYamlAsync(ws.Main, Mixed);
        Assert.True(mixed.Ok, string.Join("\n", mixed.Errors.Select(e => e.Message)));
        Assert.Empty(mixed.Errors);
        WorkflowWarning warning = Assert.Single(mixed.Warnings);
        Assert.Equal("B", warning.StepId);
        Assert.Contains("dependsOn puede reordenar la ejecución respecto al orden escrito", warning.Message);
        Assert.Contains("A, B(dependsOn A), C se ejecuta A, C, B", warning.Message);

        ValidationResult linear = await ws.Validator.ValidateYamlAsync(ws.Main, Linear);
        Assert.True(linear.Ok);
        Assert.Empty(linear.Warnings);
    }

    [Fact]
    public async Task Warnings_accompany_errors_too_and_serialize_as_warnings()
    {
        await using TestWorkspace ws = new();
        WorkflowDocument document = new()
        {
            Name = "w",
            Steps =
            [
                new StepNode { Id = "a", Type = "ScriptStep", Properties = new JsonObject { ["script"] = "return 1;" } },
                new StepNode { Id = "b", Type = "ScriptStep", DependsOn = ["zzz"], Properties = new JsonObject { ["script"] = "return 2;" } }
            ]
        };

        ValidationResult result = await ws.Validator.ValidateAsync(ws.Main, document);

        Assert.False(result.Ok);
        Assert.Single(result.Errors);
        Assert.Single(result.Warnings);
        JsonNode json = JsonNode.Parse(WorkflowJson.Serialize(result))!;
        Assert.Equal("b", json["warnings"]![0]!["stepId"]!.GetValue<string>());
        Assert.False(json["ok"]!.GetValue<bool>());
    }
}
