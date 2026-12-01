using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Validation;

namespace WorkflowDesigner.Core.Tests;

public sealed class DocumentRoundTripTests : IAsyncLifetime
{
    private readonly TestWorkspace _ws = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _ws.DisposeAsync();

    private WorkflowDocument RoundTrip(WorkflowDocument document)
    {
        string yaml = YamlEmitter.Emit(document);
        WorkflowDocument back = _ws.Reader.Read(yaml).Document;
        DocumentAssert.Same(document, back);
        Assert.Equal(yaml, YamlEmitter.Emit(back));
        return back;
    }

    private static StepNode Script(string id, string script = "return input;") => new()
    {
        Id = id,
        Type = "ScriptStep",
        Properties = new JsonObject { ["script"] = script }
    };

    [Theory]
    [InlineData("a: b")]
    [InlineData("# not a comment")]
    [InlineData("value # trailing")]
    [InlineData("key:")]
    [InlineData("- dash")]
    [InlineData("true")]
    [InlineData("False")]
    [InlineData("null")]
    [InlineData("~")]
    [InlineData("yes")]
    [InlineData("123")]
    [InlineData("-1.5e3")]
    [InlineData("1.10")]
    [InlineData("0x1F")]
    [InlineData("")]
    [InlineData(" leading space")]
    [InlineData("trailing space ")]
    [InlineData("with \"quotes\" and 'single'")]
    [InlineData("back\\slash")]
    [InlineData("tab\there")]
    [InlineData("crlf\r\nline")]
    [InlineData("line1\nline2")]
    [InlineData("line1\nline2\n")]
    [InlineData("line1\nline2\n\n\n")]
    [InlineData("\nstarts with newline")]
    [InlineData("  indented\nfirst line")]
    [InlineData("a\n   \nwhitespace-only line")]
    [InlineData("\n")]
    [InlineData("{ not: json }")]
    [InlineData("[1, 2]")]
    [InlineData("&anchor")]
    [InlineData("*alias")]
    [InlineData("!tag")]
    [InlineData("%directive")]
    [InlineData("@at")]
    [InlineData("`tick")]
    [InlineData("Ñandú S.A. — «ok» 😀")]
    [InlineData("bell\u0007 and del\u007f and nel\u0085")]
    public void Strings_survive_emit_and_read(string value)
    {
        WorkflowDocument document = new()
        {
            Name = value,
            Steps = [new StepNode { Id = "s", Type = "ScriptStep", Properties = new JsonObject { ["script"] = value, ["extra"] = new JsonArray(value, value), [value.Length == 0 ? "empty" : value] = value } }]
        };

        RoundTrip(document);
    }

    [Fact]
    public void Multi_line_strings_are_literal_blocks()
    {
        WorkflowDocument document = new() { Name = "blocks", Steps = [Script("s", "const a = 1; // x: y # z\nreturn a;\n")] };

        string yaml = YamlEmitter.Emit(document);

        Assert.Contains("    script: |\n      const a = 1; // x: y # z\n      return a;\n", yaml);
        RoundTrip(document);
    }

    [Fact]
    public void Json_types_are_kept()
    {
        WorkflowDocument document = new()
        {
            Name = "types",
            Steps =
            [
                new StepNode
                {
                    Id = "s",
                    Type = "Custom",
                    Properties = new JsonObject
                    {
                        ["int"] = 42,
                        ["negative"] = -7,
                        ["float"] = 0.25,
                        ["big"] = 1e20,
                        ["yes"] = true,
                        ["no"] = false,
                        ["nothing"] = null,
                        ["numberAsText"] = "42",
                        ["boolAsText"] = "true",
                        ["emptyList"] = new JsonArray(),
                        ["emptyObject"] = new JsonObject(),
                        ["list"] = new JsonArray(1, "two", null, true),
                        ["nested"] = new JsonObject
                        {
                            ["a b"] = new JsonObject { ["deep"] = new JsonArray(new JsonObject { ["x"] = 1, ["y"] = "multi\nline" }) },
                            ["matrix"] = new JsonArray(new JsonArray(1, 2), new JsonArray(new JsonObject { ["k"] = "v" }, new JsonArray())),
                            ["long"] = new JsonArray([.. Enumerable.Range(0, 40).Select(i => (JsonNode?)JsonValue.Create($"item-{i}"))])
                        },
                        ["key: with colon"] = "v",
                        ["123"] = "numeric key"
                    }
                }
            ]
        };

        WorkflowDocument back = RoundTrip(document);

        JsonObject properties = back.Steps[0].Properties;
        Assert.Equal(System.Text.Json.JsonValueKind.Number, properties["int"]!.GetValueKind());
        Assert.Equal(System.Text.Json.JsonValueKind.String, properties["numberAsText"]!.GetValueKind());
        Assert.Equal(System.Text.Json.JsonValueKind.True, properties["yes"]!.GetValueKind());
        Assert.Null(properties["nothing"]);
        Assert.True(properties.ContainsKey("nothing"));
    }

    [Fact]
    public void Structural_keys_and_containers_keep_their_place()
    {
        WorkflowDocument document = new()
        {
            Name = "shape",
            Steps =
            [
                new StepNode { Id = "first", Type = "ScriptStep", OutputSchema = "Out", Properties = new JsonObject { ["script"] = "return 1;", ["timeoutMs"] = 100 } },
                new StepNode
                {
                    Id = "route",
                    Type = "SwitchStep",
                    DependsOn = ["first"],
                    InputSchema = "Out",
                    Properties = new JsonObject { ["on"] = "input.kind" },
                    Containers = new()
                    {
                        ["cases"] = StepContainer.FromMap(new() { ["a"] = [Script("caseA")], ["b"] = [], ["c d"] = [Script("caseCD")] }),
                        ["default"] = StepContainer.FromList([new StepNode { Id = "group", Containers = new() { ["steps"] = StepContainer.FromList([Script("inner")]) } }])
                    }
                },
                new StepNode { Id = "empty", Type = "GroupStep", DependsOn = [], Containers = new() { ["steps"] = StepContainer.FromList([]) } },
                new StepNode { Id = "emptyMap", Type = "SwitchStep", Properties = new JsonObject { ["on"] = "x" }, Containers = new() { ["cases"] = StepContainer.FromMap([]) } }
            ]
        };

        string yaml = YamlEmitter.Emit(document);
        int Index(string text) => yaml.IndexOf(text, StringComparison.Ordinal);

        Assert.True(Index("  - id: route\n    type: SwitchStep\n    dependsOn: [first]\n    inputSchema: Out\n    on: input.kind\n    cases:") >= 0, yaml);
        Assert.True(Index("    default:\n      - id: group\n        steps:\n          - id: inner") >= 0, yaml);
        Assert.Contains("\n      b: []\n", yaml);
        Assert.Contains("\n      c d:\n        - id: caseCD", yaml);
        Assert.Contains("\n    dependsOn: []\n", yaml);
        Assert.Contains("    steps: []", yaml);
        Assert.Contains("    cases: {}", yaml);

        WorkflowDocument back = RoundTrip(document);
        Assert.Null(back.Steps[2].Containers!["steps"].Map);
        Assert.True(back.Steps[1].Containers!["cases"].IsMap);
        Assert.Null(back.Steps[1].Containers!["default"].Steps![0].Type);
    }

    [Fact]
    public void Random_strings_survive_emit_and_read()
    {
        Random random = new(20261018);
        const string alphabet = "ab Z9:#-?|>!&*%@`'\"\\{}[],\t\n\r~.é😀\u0001";
        for (int i = 0; i < 400; i++)
        {
            string value = new([.. Enumerable.Range(0, random.Next(0, 24)).Select(_ => alphabet[random.Next(alphabet.Length)])]);
            if (value.Any(char.IsSurrogate))
            {
                value = value.Replace("\uD83D", "").Replace("\uDE00", "") + "😀";
            }

            WorkflowDocument document = new() { Name = "r", Steps = [new StepNode { Id = "s", Type = "X", Properties = new JsonObject { ["v"] = value, [value.Length == 0 ? "k" : value] = new JsonArray(value) } }] };
            RoundTrip(document);
        }
    }

    [Fact]
    public void The_dto_survives_system_text_json()
    {
        WorkflowDocument document = _ws.Reader.Read(File.ReadAllText(Repo.Path("Samples", "YamlPipelineDemo", "examples", "script-invoice.yaml"))).Document;

        string json = WorkflowJson.Serialize(document);
        WorkflowDocument back = WorkflowJson.Deserialize<WorkflowDocument>(json)!;

        DocumentAssert.Same(document, back);
        Assert.Contains("\"containers\":{\"steps\":[", json);
        Assert.DoesNotContain("\"type\":null", json);
        Assert.Equal(YamlEmitter.Emit(document), YamlEmitter.Emit(back));
    }

    [Theory]
    [InlineData("Samples", "YamlPipelineDemo", "pipelines", "main.yaml")]
    [InlineData("Samples", "YamlPipelineDemo", "examples", "script-invoice.yaml")]
    public async Task Sample_workflows_survive_read_emit_and_compile(params string[] path)
    {
        foreach (string schema in Directory.GetFiles(Repo.Path("Samples", "YamlPipelineDemo", "schemas"), "*.json"))
        {
            File.Copy(schema, Path.Combine(_ws.Store.SchemasDirectory, Path.GetFileName(schema)));
        }

        _ws.UseScriptedEnvironment();

        string original = File.ReadAllText(Repo.Path(path));
        WorkflowDocument document = _ws.Reader.Read(original).Document;
        Assert.NotEmpty(document.Steps);

        WorkflowDocument back = RoundTrip(document);

        // Multi-line prompts and scripts stay readable blocks, as in the hand-written file.
        string emitted = YamlEmitter.Emit(back);
        Assert.Contains(path[^1] == "main.yaml"
            ? "    userPrompt: |\n      Document content: {{input.content}}\n      Classify the document"
            : "        script: |\n          // Subtotal, tax and total per invoice; strings with \":\", \"#\", \"{}\" and accents pass untouched.\n", emitted);

        ValidationResult result = await _ws.Validator.ValidateAsync(_ws.Main, back);
        Assert.True(result.Ok, string.Join("\n", result.Errors.Select(e => $"{e.Line}: {e.Message}")));
        Assert.Equal(0, _ws.Llm.Calls);
    }

    [Fact]
    public void Text_properties_keep_the_text_of_a_plain_number()
    {
        // ScriptStep.script is text: "1.10" stays "1.10" (what the factory passes), not the number 1.1.
        WorkflowDocument document = _ws.Reader.Read("name: n\nsteps:\n  - id: s\n    type: ScriptStep\n    script: 1.10\n    timeoutMs: 100\n").Document;

        Assert.Equal("1.10", document.Steps[0].Properties["script"]!.GetValue<string>());
        Assert.Equal(100, document.Steps[0].Properties["timeoutMs"]!.GetValue<long>());
    }
}
