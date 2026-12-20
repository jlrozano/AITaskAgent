using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Validation;

namespace WorkflowDesigner.Core.Tests;

public sealed class ValidationTests : IAsyncLifetime
{
    private readonly TestWorkspace _ws = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _ws.DisposeAsync();

    private static StepNode Script(string id, JsonObject? extra = null)
    {
        JsonObject properties = new() { ["script"] = "return input;" };
        foreach ((string key, JsonNode? value) in extra ?? [])
        {
            properties[key] = value?.DeepClone();
        }

        return new StepNode { Id = id, Type = "ScriptStep", Properties = properties };
    }

    private static WorkflowDocument Nested(StepNode inner) => new()
    {
        Name = "w",
        Steps =
        [
            Script("first"),
            new StepNode { Id = "group", Type = "GroupStep", DependsOn = ["first"], Containers = new() { ["steps"] = StepContainer.FromList([Script("ok"), inner]) } }
        ]
    };

    [Fact]
    public async Task A_valid_workflow_passes()
    {
        ValidationResult result = await _ws.Validator.ValidateAsync(_ws.Main, Nested(Script("inner")));

        Assert.True(result.Ok, string.Join("\n", result.Errors.Select(e => e.Message)));
        Assert.Empty(result.Errors);
    }

    [Fact]
    public async Task A_factory_error_is_located_on_the_emitted_line_and_its_step()
    {
        WorkflowDocument document = Nested(Script("inner", new JsonObject { ["notAProperty"] = 1 }));
        EmittedYaml emitted = YamlEmitter.EmitWithMap(document);
        int expectedLine = Array.FindIndex(emitted.Yaml.Split('\n'), l => l.TrimStart().StartsWith("notAProperty:", StringComparison.Ordinal)) + 1;

        ValidationResult result = await _ws.Validator.ValidateAsync(_ws.Main, document);

        WorkflowError error = Assert.Single(result.Errors);
        Assert.False(result.Ok);
        Assert.Contains("unknown property 'notAProperty'", error.Message);
        Assert.Equal(expectedLine, error.Line);
        Assert.NotNull(error.Column);
        Assert.Equal("inner", error.StepId);
    }

    [Fact]
    public async Task A_wrong_value_type_points_at_the_value()
    {
        ValidationResult result = await _ws.Validator.ValidateAsync(_ws.Main, Nested(Script("inner", new JsonObject { ["timeoutMs"] = "soon" })));

        WorkflowError error = Assert.Single(result.Errors);
        Assert.Contains("timeoutMs", error.Message);
        Assert.Equal("inner", error.StepId);
    }

    [Fact]
    public async Task Duplicate_and_slash_ids_are_reported_before_compiling()
    {
        WorkflowDocument document = Nested(Script("ok"));
        document.Steps.Add(Script("a/b"));

        ValidationResult result = await _ws.Validator.ValidateAsync(_ws.Main, document);

        Assert.Equal(2, result.Errors.Count);
        WorkflowError duplicate = Assert.Single(result.Errors, e => e.Message.StartsWith("Duplicate step id 'ok'", StringComparison.Ordinal));
        Assert.Equal("ok", duplicate.StepId);
        Assert.NotNull(duplicate.Line);
        WorkflowError slash = Assert.Single(result.Errors, e => e.StepId == "a/b");
        Assert.Contains("must not contain '/'", slash.Message);
    }

    [Fact]
    public async Task Missing_schemas_and_roles_are_reported()
    {
        _ws.UseScriptedEnvironment();
        StepNode llm = new() { Id = "ask", Type = "LlmStep", InputSchema = "Nope", Properties = new JsonObject { ["profileName"] = "ghost", ["userPrompt"] = "hi" } };
        WorkflowDocument document = new() { Name = "w", Steps = [llm] };
        YamlLineMap map = YamlEmitter.EmitWithMap(document).LineMap;

        ValidationResult result = await _ws.Validator.ValidateAsync(_ws.Main, document);

        WorkflowError schema = Assert.Single(result.Errors, e => e.Message.Contains("inputSchema 'Nope'"));
        Assert.Equal(map.LineOf("ask", "inputSchema"), schema.Line);
        WorkflowError role = Assert.Single(result.Errors, e => e.Message.Contains("profile 'ghost'"));
        Assert.Equal(map.LineOf("ask", "profileName"), role.Line);
        Assert.Equal("ask", role.StepId);
        Assert.Equal(0, _ws.Llm.Calls);
    }

    [Fact]
    public async Task An_llm_step_compiles_against_the_workspace_environment_without_calling_it()
    {
        _ws.UseScriptedEnvironment("writer");
        await _ws.Store.SaveSchemaAsync("Answer", """{ "type": "object", "properties": { "text": { "type": "string" } } }""");
        WorkflowDocument document = new()
        {
            Name = "w",
            Steps = [new StepNode { Id = "ask", Type = "LlmStep", OutputSchema = "Answer", Properties = new JsonObject { ["profileName"] = "writer", ["userPrompt"] = "hi" } }]
        };

        ValidationResult result = await _ws.Validator.ValidateAsync(_ws.Main, document);

        Assert.True(result.Ok, string.Join("\n", result.Errors.Select(e => e.Message)));
        Assert.Equal(0, _ws.Llm.Calls);
    }

    [Fact]
    public async Task A_missing_dependency_points_at_dependsOn()
    {
        WorkflowDocument document = new() { Name = "w", Steps = [Script("a"), Script("b")] };
        document.Steps[1].DependsOn = ["zzz"];
        YamlLineMap map = YamlEmitter.EmitWithMap(document).LineMap;

        ValidationResult result = await _ws.Validator.ValidateAsync(_ws.Main, document);

        WorkflowError error = Assert.Single(result.Errors);
        Assert.Equal("b", error.StepId);
        Assert.Equal(map.LineOf("b", "dependsOn"), error.Line);
    }

    [Fact]
    public async Task Yaml_text_is_validated_with_its_own_lines()
    {
        const string yaml = """
            name: text
            steps:
              - id: outer
                type: GroupStep
                steps:
                  - id: inner
                    type: NoSuchStep
            """;

        ValidationResult result = await _ws.Validator.ValidateYamlAsync(_ws.Main, yaml);

        WorkflowError error = Assert.Single(result.Errors);
        Assert.Contains("unknown type 'NoSuchStep'", error.Message);
        Assert.Equal(6, error.Line);
        Assert.Equal("inner", error.StepId);
    }

    [Fact]
    public async Task Unreadable_yaml_comes_back_with_its_position()
    {
        ValidationResult result = await _ws.Validator.ValidateYamlAsync(_ws.Main, "name: x\nsteps:\n  - id: a\n   type: [unclosed\n");

        WorkflowError error = Assert.Single(result.Errors);
        Assert.NotNull(error.Line);
        Assert.False(result.Ok);
    }

    [Fact]
    public void The_reader_reports_shape_errors_with_lines()
    {
        WorkflowYamlException ex = Assert.Throws<WorkflowYamlException>(() => _ws.Reader.Read("name: x\nother: 1\nsteps:\n  - just text\n  - type: ScriptStep\n"));

        Assert.Contains(ex.Errors, e => e.Message.Contains("Unknown key 'other'") && e.Line == 2);
        Assert.Contains(ex.Errors, e => e.Message.Contains("must be a mapping") && e.Line == 4);
        Assert.Contains(ex.Errors, e => e.Message.Contains("has no 'id'") && e.Line == 5);
    }
}
