using AITaskAgent.Core.Abstractions;
using AITaskAgent.FileTools.Tools;
using AITaskAgent.LLM.Tools.Abstractions;
using Newtonsoft.Json.Linq;
using System.Text.RegularExpressions;

namespace OddAgent.Tests;

/// <summary>
/// Valoración de la simulación 2026-11-01, §3 y §5 (puntos 2 a 8): lo que reciben los prompts. Usa el modelo guionizado, que registra cada llamada tal como el modelo la vio.
/// One collection: the fake tools are found through PATH, which is process-wide.
/// </summary>
[Collection("OddFakePath")]
public sealed partial class OddPromptFlowFixesTests
{
    private static readonly string Message = new OddScenario().Message;

    private static async Task<(OddHarness H, IStepResult Result)> RunAsync(OddScenario scenario)
    {
        OddHarness h = new(scenario);
        await h.PrepareAsync();
        IStepResult result = await h.RunAsync().WaitAsync(TimeSpan.FromMinutes(3));
        return (h, result);
    }

    private static string Specs(string prompt) => prompt.Split("Specs que cubre (id y texto literal):\n")[1].Split("Rutas permitidas:")[0];

    // ── 5.2 S#: definidos con su texto y propagados con él ────────────────────

    [Fact]
    public async Task The_planner_schema_has_specs_with_id_and_text_and_the_plan_prompt_says_to_quote_the_request()
    {
        (OddHarness h, IStepResult result) = await RunAsync(new OddScenario());
        using (h)
        {
            Assert.False(result.HasError, result.Error?.Message);
            JObject schema = JObject.Parse(File.ReadAllText(Path.Combine(OddHarness.PackageDirectory, "schemas", "Plan.json")));
            Assert.Contains("specs", schema["required"]!.Select(t => (string?)t));
            Assert.Equal(["id", "text"], schema["properties"]!["specs"]!["items"]!["required"]!.Select(t => (string?)t!));

            string system = h.Llm.Of(OddCall.Plan)[0].System!;
            Assert.Contains("Los S# no existen hasta que tú los defines", system, StringComparison.Ordinal);
            Assert.Contains("TEXTO LITERAL", system, StringComparison.Ordinal);
            Assert.Contains("un único `S1` con la petición citada", system, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Every_writer_gets_each_S_with_its_literal_text_in_red_and_in_green()
    {
        (OddHarness h, IStepResult result) = await RunAsync(new OddScenario { Tasks = 2 });
        using (h)
        {
            Assert.False(result.HasError, result.Error?.Message);
            OddScenario s = h.Scenario;

            foreach (OddCall kind in new[] { OddCall.CoderRed, OddCall.CoderGreen })
            {
                IReadOnlyList<OddLlmCall> calls = h.Llm.Of(kind);
                Assert.Equal(2, calls.Count);
                OddLlmCall t1 = Assert.Single(calls, c => c.User.Contains("tarea T1", StringComparison.Ordinal));
                OddLlmCall t2 = Assert.Single(calls, c => c.User.Contains("tarea T2", StringComparison.Ordinal));
                Assert.Equal("S1: " + s.SpecText(1) + "\n", Specs(t1.User));
                Assert.Equal("S2: " + s.SpecText(2) + "\n", Specs(t2.User));
                Assert.NotEqual(s.SpecText(1), s.SpecText(2));
            }
        }
    }

    [Fact]
    public async Task A_plan_with_no_specs_gets_a_single_S1_with_the_literal_request()
    {
        (OddHarness h, IStepResult result) = await RunAsync(new OddScenario { OmitSpecs = true });
        using (h)
        {
            Assert.False(result.HasError, result.Error?.Message);

            Assert.Equal("S1: " + Message + "\n", Specs(h.Llm.Of(OddCall.CoderRed)[0].User));
            Assert.Equal("S1: " + Message + "\n", Specs(h.Llm.Of(OddCall.CoderGreen)[0].User));
            JToken plan = h.Meta("plan")!;
            Assert.Equal("S1", (string?)plan["specs"]![0]!["id"]);
            Assert.Equal(Message, (string?)plan["specs"]![0]!["text"]);
        }
    }

    [Fact]
    public async Task A_resumed_task_takes_the_texts_of_the_S_from_the_task_document()
    {
        (OddHarness h, IStepResult result) = await RunAsync(new OddScenario { Resume = true, Tasks = 3, Message = "sigue" });
        using (h)
        {
            Assert.False(result.HasError, result.Error?.Message);
            OddScenario s = h.Scenario;

            OddLlmCall t2 = Assert.Single(h.Llm.Of(OddCall.CoderRed), c => c.User.Contains("tarea T2", StringComparison.Ordinal));
            OddLlmCall t3 = Assert.Single(h.Llm.Of(OddCall.CoderRed), c => c.User.Contains("tarea T3", StringComparison.Ordinal));
            Assert.Equal("S2: " + s.SpecText(2) + "\n", Specs(t2.User));
            Assert.Equal("S3: " + s.SpecText(3) + "\n", Specs(t3.User));
        }
    }

    [Fact]
    public async Task The_scribe_is_told_to_write_the_specs_of_the_plan_as_they_are()
    {
        (OddHarness h, IStepResult result) = await RunAsync(new OddScenario { Size = "large", Tasks = 2 });
        using (h)
        {
            Assert.False(result.HasError, result.Error?.Message);

            OddLlmCall doc = h.Llm.Of(OddCall.CreateDoc)[0];
            Assert.Contains("`specs` del plan", doc.System!, StringComparison.Ordinal);
            // The plan the scribe reads carries the texts.
            Assert.Contains(h.Scenario.SpecText(1), doc.User, StringComparison.Ordinal);
            Assert.Contains(h.Scenario.SpecText(2), doc.User, StringComparison.Ordinal);
        }
    }

    // ── 5.3 Documento de tarea vacío ─────────────────────────────────────────

    [Fact]
    public async Task With_no_task_document_the_writer_is_told_so_instead_of_an_empty_pair_of_parentheses()
    {
        (OddHarness h, IStepResult result) = await RunAsync(new OddScenario());
        using (h)
        {
            Assert.False(result.HasError, result.Error?.Message);

            foreach (OddCall kind in new[] { OddCall.CoderRed, OddCall.CoderGreen })
            {
                string system = h.Llm.Of(kind)[0].System!;
                Assert.Contains("Documento de tarea: No hay documento de tarea; la tarea es la que recibes en el mensaje.", system, StringComparison.Ordinal);
                Assert.DoesNotContain("tarea ()", system, StringComparison.Ordinal);
            }

            Assert.EndsWith("ninguna", h.Llm.Of(OddCall.Authorize)[0].User.TrimEnd(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task With_a_task_document_the_writer_gets_its_path()
    {
        (OddHarness h, IStepResult result) = await RunAsync(new OddScenario { Size = "large", Risk = "high", Tasks = 2 });
        using (h)
        {
            Assert.False(result.HasError, result.Error?.Message);

            string system = h.Llm.Of(OddCall.CoderRed)[0].System!;
            Assert.Matches(@"Documento de tarea: .*cambio-demo\.md\.", system);
            Assert.DoesNotContain("No hay documento de tarea", system, StringComparison.Ordinal);
            Assert.Matches(@"Documento de tarea: .*cambio-demo\.md\n", h.Llm.Of(OddCall.Verifier)[0].User);
        }
    }

    [Theory]
    [InlineData("small", "low")]
    [InlineData("large", "high")]
    public async Task No_prompt_of_a_whole_run_renders_an_empty_hole_or_an_unresolved_placeholder(string size, string risk)
    {
        (OddHarness h, IStepResult result) = await RunAsync(new OddScenario { Size = size, Risk = risk, Tasks = 2 });
        using (h)
        {
            Assert.False(result.HasError, result.Error?.Message);
            AssertNoHoles(h);
        }
    }

    [Theory]
    [InlineData("readonly")]
    [InlineData("ambiguous")]
    public async Task No_prompt_of_a_question_or_an_ambiguous_turn_renders_a_hole(string intent)
    {
        (OddHarness h, IStepResult result) = await RunAsync(new OddScenario { Intent = intent });
        using (h)
        {
            Assert.False(result.HasError, result.Error?.Message);
            AssertNoHoles(h);
        }
    }

    private static void AssertNoHoles(OddHarness h)
    {
        Assert.NotEmpty(h.Llm.Calls);
        foreach (OddLlmCall call in h.Llm.Calls)
        {
            foreach (string text in new[] { call.System ?? "", call.User })
            {
                Assert.DoesNotContain("{{", text, StringComparison.Ordinal);
                Assert.False(EmptyParentheses().IsMatch(text), $"{call.Kind}: empty parentheses in:\n{text}");
                Assert.False(LabelWithNoValue().IsMatch(text), $"{call.Kind}: a label with nothing after it:\n{LabelWithNoValue().Match(text).Value}\n--- in:\n{text}");
            }
        }
    }

    // «()» that is not the end of a name (`Assert.Equal() Failure` in a test output is not a hole): a pair of empty parentheses where a value should be.
    [GeneratedRegex(@"(?<![\w.>\]])\(\)")]
    private static partial Regex EmptyParentheses();

    // «Etiqueta: » at the end of a line: the value after it rendered empty.
    [GeneratedRegex(@"^.*\S: +$", RegexOptions.Multiline)]
    private static partial Regex LabelWithNoValue();

    // ── 5.4 «Para y pregunta» frente a «escribe el test» ─────────────────────

    [Fact]
    public async Task The_writer_advances_when_the_title_is_enough_and_stops_only_for_an_ambiguity_that_changes_public_behaviour()
    {
        (OddHarness h, IStepResult result) = await RunAsync(new OddScenario());
        using (h)
        {
            Assert.False(result.HasError, result.Error?.Message);
            string system = h.Llm.Of(OddCall.CoderRed)[0].System!;

            Assert.Contains("AVANZA", system, StringComparison.Ordinal);
            Assert.Contains("Supuestos", system, StringComparison.Ordinal);
            Assert.Contains("SOLO si la ambigüedad cambia el comportamiento público", system, StringComparison.Ordinal);
            Assert.DoesNotContain("para y devuelve la pregunta. No adivines", system, StringComparison.Ordinal);
        }
    }

    // ── 5.5 scout.testRunner ─────────────────────────────────────────────────

    [Fact]
    public async Task A_test_runner_the_scout_saw_is_passed_as_seen()
    {
        (OddHarness h, IStepResult result) = await RunAsync(new OddScenario { ScoutTestRunner = "dotnet test" });
        using (h)
        {
            Assert.False(result.HasError, result.Error?.Message);
            Assert.Contains("Ejecutor de tests: dotnet test (visto por el scout)", h.Llm.Of(OddCall.Plan)[0].User, StringComparison.Ordinal);
            Assert.Matches("\"testRunnerSeen\": *true", h.Llm.Of(OddCall.Plan)[0].User);
        }
    }

    [Fact]
    public async Task A_test_runner_the_scout_did_not_see_is_a_marked_default_never_a_fact()
    {
        (OddHarness h, IStepResult result) = await RunAsync(new OddScenario { ScoutTestRunner = "" });
        using (h)
        {
            Assert.False(result.HasError, result.Error?.Message);
            string plan = h.Llm.Of(OddCall.Plan)[0].User;

            Assert.Contains("Ejecutor de tests: dotnet test (VALOR POR DEFECTO del flujo", plan, StringComparison.Ordinal);
            Assert.Contains("no es un hecho observado", plan, StringComparison.Ordinal);
            Assert.Matches("\"testRunner\": *\"\"", plan);
            Assert.Matches("\"testRunnerSeen\": *false", plan);
            Assert.Contains("SOLO si has visto el comando literal", h.Llm.Of(OddCall.Scout)[0].System!, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task For_a_repository_that_is_not_dotnet_there_is_no_default_runner()
    {
        (OddHarness h, IStepResult result) = await RunAsync(new OddScenario { ScoutTestRunner = "", ScoutFindings = ["app/main.py:10 valida el importe", "tests/test_main.py:3 lo cubre"] });
        using (h)
        {
            Assert.False(result.HasError, result.Error?.Message);
            string plan = h.Llm.Of(OddCall.Plan)[0].User;

            Assert.Contains("Ejecutor de tests: sin determinar: el scout no vio ningún comando", plan, StringComparison.Ordinal);
            Assert.DoesNotContain("VALOR POR DEFECTO", plan, StringComparison.Ordinal);
        }
    }

    // ── 5.7 frame y 5.8 plan ─────────────────────────────────────────────────

    [Fact]
    public async Task Frame_is_told_what_to_answer_when_no_decision_is_needed()
    {
        (OddHarness h, IStepResult result) = await RunAsync(new OddScenario());
        using (h)
        {
            Assert.False(result.HasError, result.Error?.Message);
            Assert.Contains("Si `needsDecision` es false, `question` es `\"\"` y `options` es `[]`", h.Llm.Of(OddCall.Frame)[0].System!, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Plan_is_told_the_format_of_paths_docName_and_testFilter()
    {
        (OddHarness h, IStepResult result) = await RunAsync(new OddScenario());
        using (h)
        {
            Assert.False(result.HasError, result.Error?.Message);
            string system = h.Llm.Of(OddCall.Plan)[0].System!;

            Assert.Contains("rutas relativas a la raíz del repositorio (nunca absolutas)", system, StringComparison.Ordinal);
            Assert.Contains("SIN extensión", system, StringComparison.Ordinal);
            Assert.Contains("sintaxis del ejecutor de tests", system, StringComparison.Ordinal);
            Assert.Contains("`FullyQualifiedName~Nombre`", system, StringComparison.Ordinal);
        }
    }

    // ── 5.6 argumentos desconocidos de las tools de lectura ──────────────────

    [Fact]
    public void An_argument_the_schema_does_not_declare_is_unknown_and_the_alias_the_tool_accepts_is_not()
    {
        string schema = new FindByNameTool().GetDefinition().ParametersJsonSchema!;

        Assert.Equal(["SearchDirectory"], UnknownArgumentGuard.Unknown(schema, """{ "SearchDirectory": "src" }"""));
        Assert.Equal(["Excludez", "Foo"], UnknownArgumentGuard.Unknown(schema, """{ "Directory": "src", "Excludez": [], "Foo": 1 }""").Order());
        Assert.Empty(UnknownArgumentGuard.Unknown(schema, """{ "Directory": "src", "Pattern": "**/*.cs", "Skip": 0 }"""));
        Assert.Empty(UnknownArgumentGuard.Unknown(schema, """{ "directory": "src", "pattern": "**/*.cs" }"""));
        Assert.Empty(UnknownArgumentGuard.Unknown(schema, """{ "path": "src" }"""));
        Assert.Empty(UnknownArgumentGuard.Unknown(schema, "{}"));
        Assert.Empty(UnknownArgumentGuard.Unknown(schema, "not json at all"));
        Assert.Equal(["Directory", "Excludes", "Extensions", "Pattern", "Skip", "Take"], UnknownArgumentGuard.ValidNames(schema).Order());
    }

    [Fact]
    public void The_error_lists_what_was_not_recognised_and_what_is_valid()
    {
        string message = UnknownArgumentGuard.Message(["SearchDirectory"], UnknownArgumentGuard.ValidNames(new FindByNameTool().GetDefinition().ParametersJsonSchema));

        Assert.Contains("argumento no reconocido: SearchDirectory", message, StringComparison.Ordinal);
        Assert.Contains("válidos: Excludes, Extensions, Pattern, Directory, Skip, Take", message, StringComparison.Ordinal);
    }

    [Fact]
    public void Every_read_only_file_tool_of_the_framework_is_covered_and_declares_its_properties()
    {
        foreach (ITool tool in new ITool[] { new ViewFileTool(), new ViewFileOutlineTool(), new ViewCodeItemTool(), new ListDirTool(), new FindByNameTool(), new GrepSearchTool() })
        {
            Assert.Contains(tool.Name, UnknownArgumentGuard.GuardedTools);
            Assert.True(tool.IsReadOnly, tool.Name);
            Assert.NotEmpty(UnknownArgumentGuard.ValidNames(tool.GetDefinition().ParametersJsonSchema));
        }

        Assert.Equal(6, UnknownArgumentGuard.GuardedTools.Count);
    }

    [Fact]
    public async Task In_a_real_run_a_misspelled_argument_gets_an_error_the_model_sees_and_a_valid_one_does_not()
    {
        (OddHarness h, IStepResult result) = await RunAsync(new OddScenario
        {
            ToolCalls =
            [
                new ScriptedToolCall(OddCall.Scout, 1, "find_by_name", """{ "SearchDirectory": "src", "Pattern": "*.cs" }"""),
                new ScriptedToolCall(OddCall.ExploreCode, 1, "find_by_name", """{ "Directory": ".", "Pattern": "*.cs" }""")
            ]
        });
        using (h)
        {
            Assert.False(result.HasError, result.Error?.Message);

            string wrong = Assert.Single(h.Llm.Of(OddCall.Scout), c => c.ToolResult != null).ToolResult!;
            Assert.Contains("argumento no reconocido: SearchDirectory", wrong, StringComparison.Ordinal);
            Assert.Contains("válidos:", wrong, StringComparison.Ordinal);

            string right = Assert.Single(h.Llm.Of(OddCall.ExploreCode), c => c.ToolResult != null).ToolResult!;
            Assert.DoesNotContain("argumento no reconocido", right, StringComparison.Ordinal);
        }
    }
}
