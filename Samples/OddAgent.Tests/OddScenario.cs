using Newtonsoft.Json.Linq;
using System.Text;

namespace OddAgent.Tests;

/// <summary>A tool call the scripted model emits, see <see cref="OddScenario.ToolCalls"/>.</summary>
internal sealed record ScriptedToolCall(OddCall Kind, int Run, string Tool, string ArgumentsJson);

/// <summary>
/// One scenario of <c>docs/odd-agent/visor/test.js</c>: the flags of <c>sim.js</c> (same names and defaults), the plan the model proposes and the
/// answers of the fake <c>dotnet</c>/<c>git</c> that go with it.
/// </summary>
internal sealed record OddScenario
{
    public const string ReadonlyAnswer = "Respuesta basada en lo leído con las tools de lectura (simulada).";
    public const string AmbiguousQuestion = "¿Quieres que modifique el código o solo que te explique cómo hacerlo?";
    public const string DecisionQuestion = "¿El importe negativo se rechaza o se convierte en abono?";

    /// <summary>What the user wrote; <c>check_doc</c> demands it literally after <c>L1: </c>.</summary>
    public string Message { get; init; } = "Añade validación de importes negativos en los pedidos";

    public string Intent { get; init; } = "change";

    /// <summary>Intent the scripted classifier answers from its second call on (null: the same <see cref="Intent"/> every time).</summary>
    public string? FollowUpIntent { get; init; }

    /// <summary>The scripted classifier flags <c>isNewRequest</c> from its second call on (the reply to a question was really another request).</summary>
    public bool FollowUpIsNewRequest { get; init; }

    public bool NeedsDecision { get; init; }

    public string Size { get; init; } = "small";

    public string Risk { get; init; } = "low";

    public int Tasks { get; init; } = 1;

    public bool Resume { get; init; }

    public bool AutoCommit { get; init; }

    public bool DocFailsOnce { get; init; }

    public bool VerifierRejectsOnce { get; init; }

    /// <summary>The verifier rejects T1 in its first N calls (so a task can end the loop unfinished).</summary>
    public int VerifierRejectsTimes { get; init; }

    /// <summary>The scripted classifier flags <c>isNewRequest</c> already in its first call (a message that, with a task open, is another request).</summary>
    public bool FirstIsNewRequest { get; init; }

    /// <summary>RED never observed: the focused test passes before anything is implemented.</summary>
    public bool NoRed { get; init; }

    /// <summary>The first full run (regression) fails.</summary>
    public bool RegressionBreaks { get; init; }

    /// <summary>The RED run ends in a compilation error instead of a failing test.</summary>
    public bool CompileErrorRed { get; init; }

    /// <summary>
    /// A test of a NEW symbol: the first RED run ends in a compilation error (the symbol does not exist yet: CS0117), and the next attempt, with the skeleton
    /// the coder creates first, fails at run time (RED) and then passes (GREEN).
    /// </summary>
    public bool CompileThenRed { get; init; }

    /// <summary>The persisted task document of a resumed run uses CRLF line ends (what a Windows write tool produces).</summary>
    public bool CrLfDoc { get; init; }

    /// <summary>Cost in USD that every scripted model call reports (null: no cost, as a model without prices).</summary>
    public decimal? CostPerCallUsd { get; init; }

    /// <summary>Cost cap of the run (<see cref="OddSettings.MaxCostUsd"/>); 0 means none.</summary>
    public decimal MaxCostUsd { get; init; }

    /// <summary>Whether the scripted scout asks for the three exploration lanes (<c>needsFanOut</c>). True keeps the pre-scout behaviour of the older scenarios.</summary>
    public bool NeedsFanOut { get; init; } = true;

    /// <summary>What the scripted <c>recall</c> step answers (it ends up in <c>context.memory</c>).</summary>
    public string MemoryNote { get; init; } = "Sin memoria relevante.";

    /// <summary>
    /// Tool calls the scripted model makes (the engine really executes them): "the <c>Run</c>-th run (1-based) of a step of kind <c>Kind</c> asks
    /// for <c>Tool</c> with <c>ArgumentsJson</c>". The follow-up call after the tool result answers normally; if the tool ended the loop
    /// (<c>run_command</c> asking for a permission) there is no follow-up call.
    /// </summary>
    public IReadOnlyList<ScriptedToolCall> ToolCalls { get; init; } = [];

    /// <summary>What the scripted scout puts in <c>testRunner</c> (empty: it saw no literal command).</summary>
    public string ScoutTestRunner { get; init; } = "dotnet test";

    /// <summary>The <c>findings</c> of the scripted scout.</summary>
    public IReadOnlyList<string> ScoutFindings { get; init; } = ["src/Pedidos/Validador.cs:12 valida el importe", "tests/PedidosTests.cs:30 cubre el validador"];

    /// <summary>The planner returns an empty <c>specs</c> (the flow must fall back to a single S1 with the literal request).</summary>
    public bool OmitSpecs { get; init; }

    /// <summary>The assumption the scripted <c>frame</c> reports (empty: none).</summary>
    public string Assumption { get; init; } = "";

    /// <summary>The planner finds that the whole request is already met: <c>alreadySatisfied</c> with its evidence, no tasks and no <c>docName</c>.</summary>
    public bool AlreadySatisfied { get; init; }

    /// <summary>Evidence the planner cites when <see cref="AlreadySatisfied"/> (path:line of code and tests).</summary>
    public string SatisfiedEvidence { get; init; } = "src/Pedidos/Validador.cs:12 rechaza el importe negativo; tests/PedidosTests.cs:30 lo prueba";

    /// <summary>The first N plans the model returns have no tasks and no <c>alreadySatisfied</c> (an invalid plan); the next ones are the normal plan.</summary>
    public int EmptyPlanTimes { get; init; }

    /// <summary>Durable findings the scripted read-only answer declares (empty: none, so <c>remember</c> is not reached).</summary>
    public IReadOnlyList<string> ReadonlyFindings { get; init; } = [];

    public string DocName => "cambio-demo";

    public static readonly string[] Bases = ["Pedidos", "Facturas", "Pedidos/Reglas", "Informes", "Clientes"];

    /// <summary>Same generator as <c>genTasks</c> of sim.js.</summary>
    public JArray TaskList(int count) => new(Enumerable.Range(1, count).Select(i => new JObject
    {
        ["id"] = "T" + i,
        ["title"] = $"Cambio {i} en {Bases[(i - 1) % Bases.Length]}",
        ["specs"] = new JArray("S" + i),
        ["paths"] = new JArray("src/" + Bases[(i - 1) % Bases.Length]),
        ["testFilter"] = "FullyQualifiedName~Tarea" + i,
        ["estLines"] = 150
    }));

    /// <summary>The literal text of S<paramref name="i"/> (what the planner extracts from the request): the request itself for a single requirement.</summary>
    public string SpecText(int i) => Tasks == 1 ? Message : $"{Message} (parte {i})";

    /// <summary>Same as the planner's <c>specs</c>: one <c>{ id, text }</c> per task.</summary>
    public JArray SpecList(int count) => new(Enumerable.Range(1, count).Select(i => new JObject { ["id"] = "S" + i, ["text"] = SpecText(i) }));

    /// <summary>The plan of the <paramref name="call"/>-th planner call (1-based): invalid for the first <see cref="EmptyPlanTimes"/>, then the scenario's.</summary>
    public JObject PlanJsonFor(int call)
    {
        if (call <= EmptyPlanTimes)
        {
            JObject empty = PlanJson();
            empty["tasks"] = new JArray();
            return empty;
        }

        return PlanJson();
    }

    public JObject PlanJson() => AlreadySatisfied ? SatisfiedPlan() : NormalPlan();

    private JObject SatisfiedPlan() => new()
    {
        ["size"] = "small",
        ["riskItems"] = new JArray(),
        ["riskReason"] = "",
        ["summary"] = "lo pedido ya existe",
        ["resumeTestReason"] = "",
        ["specs"] = SpecList(1),
        ["tasks"] = new JArray(),
        ["alreadySatisfied"] = true,
        ["evidence"] = SatisfiedEvidence
    };

    private JObject NormalPlan() => new()
    {
        ["docName"] = DocName,
        ["size"] = Size,
        ["riskItems"] = Risk == "high" ? new JArray(3) : new JArray(),
        ["riskReason"] = Risk == "high" ? "cambia un contrato que otros consumen" : "",
        ["summary"] = "validación de importes",
        ["resumeTestReason"] = Size == "large" ? "no se retoma solo con git diff" : "",
        ["specs"] = OmitSpecs ? new JArray() : SpecList(Tasks),
        ["tasks"] = TaskList(Tasks)
    };

    /// <summary>Same text as <c>docText</c> of sim.js: the format <c>check_doc</c> and <c>load_plan</c> read.</summary>
    public string DocText(JObject plan, string message, bool withLog, string eol)
    {
        StringBuilder text = new();
        void Line(string s) => text.Append(s).Append(eol);
        Line("# " + plan["docName"]);
        Line("Risk: " + (plan["riskItems"] is JArray { Count: > 0 } ? "high" : "low"));
        Line("## Specs");
        foreach (JToken s in plan["specs"] is JArray { Count: > 0 } specs ? specs : SpecList(((JArray)plan["tasks"]!).Count))
        {
            Line($"{s["id"]}: {s["text"]}");
        }

        Line("## Tasks");
        foreach (JToken t in (JArray)plan["tasks"]!)
        {
            Line($"- [ ] {t["id"]} | {string.Join(",", t["specs"]!.Select(s => (string)s!))} | {string.Join(";", t["paths"]!.Select(s => (string)s!))} | {t["testFilter"]} | {t["title"]}");
        }

        text.Append("## Log").Append(eol);
        if (withLog)
        {
            text.Append("L1: ").Append(message).Append(eol);
        }

        return text.ToString();
    }

    // Representative `dotnet test` outputs (stdout; the tool prints the summary line there).
    public const string RedOutput =
        "Failed Tarea1 [8 ms]\n  Error Message:\n   Assert.Equal() Failure: Expected: 0 Actual: 1\n"
        + "Failed!  - Failed:     1, Passed:     0, Skipped:     0, Total:     1, Duration: 12 ms - Pedidos.Tests.dll (net10.0)\n";

    public const string RedOutputSpanish =
        "Con error!  - Con error:     1, Superado:     0, Omitido:     0, Total:     1, Duración: 12 ms - Pedidos.Tests.dll (net10.0)\n";

    public const string GreenOutput =
        "Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 9 ms - Pedidos.Tests.dll (net10.0)\n";

    public const string CompileErrorOutput =
        "C:/repo/src/Pedidos/Validador.cs(12,9): error CS0103: The name 'Importes' does not exist in the current context [C:/repo/Pedidos.csproj]\n"
        + "Build FAILED.\n    1 Error(s)\n";

    /// <summary>What <c>dotnet test</c> prints (es-ES SDK 10.0.403, captured) when the test uses a method that does not exist yet.</summary>
    public const string NewSymbolCompileErrorOutput =
        "C:/repo/tests/TextTools.Tests/TextOpsTests.cs(33,40): error CS0117: 'TextOps' no contiene una definición para 'Slugify' [C:/repo/tests/TextTools.Tests/TextTools.Tests.csproj]\n";

    /// <summary>Real <c>dotnet test</c> output, es-ES, SDK 10.0.403, three tests failing at run time (captured 2026-11-01 on a copy of TextTools with a stub <c>Slugify</c>); the paths are shortened.</summary>
    public const string RealRedSpanish =
        "[xUnit.net 00:00:00.59]     TextTools.Tests.TextOpsTests.Slugify_converts_text(input: \"Hello, World!\", expected: \"hello-world\") [FAIL]\n"
        + "  Con error TextTools.Tests.TextOpsTests.Slugify_converts_text(input: \"Hello, World!\", expected: \"hello-world\") [< 1 ms]\n"
        + "  Mensaje de error:\n   Assert.Equal() Failure: Strings differ\n           ↓ (pos 0)\nExpected: \"hello-world\"\nActual:   \"\"\n"
        + "  Seguimiento de la pila:\n     at TextTools.Tests.TextOpsTests.Slugify_converts_text(String input, String expected) in C:/repo/tests/TextTools.Tests/TextOpsTests.cs:line 33\n"
        + "\nCon error! - Con error:     3, Superado:     1, Omitido:     0, Total:     4, Duración: 50 ms - TextTools.Tests.dll (net10.0)\n";

    /// <summary>Real es-ES success summary (same capture): note <c>Con error: 0</c>, which a pattern looking for «Con error» takes for a failure.</summary>
    public const string RealGreenSpanish =
        "Serie de pruebas para C:/repo/tests/TextTools.Tests/bin/Debug/net10.0/TextTools.Tests.dll (.NETCoreApp,Version=v10.0)\n1 archivos de prueba en total coincidieron con el patrón especificado.\n\n"
        + "Correctas! - Con error:     0, Superado:     3, Omitido:     0, Total:     3, Duración: 33 ms - TextTools.Tests.dll (net10.0)\n";

    /// <summary>The NuGet failure of the F2 stop (no USERPROFILE/APPDATA in the child): no CS/MSB code (reproduced 2026-11-01 with the minimal environment; the SDK path is shortened).</summary>
    public const string RestoreFailureOutput =
        "  Determinando los proyectos que se van a restaurar...\n"
        + "C:/Program Files/dotnet/sdk/10.0.403/NuGet.targets(782,5): error : Value cannot be null. (Parameter 'path1') [C:/repo/src/TextTools/TextTools.csproj]\n";

    public const string RegressionFailedOutput =
        "Failed PedidosExistentes.Totales [5 ms]\n"
        + "Failed!  - Failed:     1, Passed:    41, Skipped:     0, Total:    42, Duration: 1 s - Pedidos.Tests.dll (net10.0)\n";

    public const string RegressionOkOutput =
        "Passed!  - Failed:     0, Passed:    42, Skipped:     0, Total:    42, Duration: 1 s - Pedidos.Tests.dll (net10.0)\n";

    /// <summary>The script.json of the fake dotnet/git: one rule per task filter (the two lanes of a batch must not share a counter), the regression and git.</summary>
    public JObject FakeToolScript()
    {
        JArray rules = [];
        int count = Math.Max(Tasks, 3);
        for (int i = 1; i <= count; i++)
        {
            JArray responses = [];
            if (NoRed)
            {
                responses.Add(Response(0, GreenOutput));
            }
            else if (CompileErrorRed)
            {
                responses.Add(Response(1, CompileErrorOutput));
            }
            else if (CompileThenRed)
            {
                responses.Add(Response(1, NewSymbolCompileErrorOutput));
                for (int cycle = 0; cycle < 9; cycle++)
                {
                    responses.Add(Response(1, RedOutput));
                    responses.Add(Response(0, GreenOutput));
                }
            }
            else
            {
                // RED then GREEN, as many times as a task can be redone.
                for (int cycle = 0; cycle < 9; cycle++)
                {
                    responses.Add(Response(1, RedOutput));
                    responses.Add(Response(0, GreenOutput));
                }
            }

            rules.Add(Rule("dotnet", $"~Tarea{i} ", responses));
        }

        JArray regression = RegressionBreaks
            ? [Response(1, RegressionFailedOutput, "test host process crashed"), Response(0, RegressionOkOutput)]
            : [Response(0, RegressionOkOutput)];
        rules.Add(Rule("dotnet", "test --nologo", regression));
        rules.Add(Rule("git", "add -A", [Response(0, "")]));
        rules.Add(Rule("git", "commit", [Response(0, "[main abc1234] feat: validación de importes\n")]));
        return new JObject { ["rules"] = rules };
    }

    private static JObject Rule(string tool, string match, JArray responses) => new() { ["tool"] = tool, ["match"] = match, ["responses"] = responses };

    private static JObject Response(int exit, string stdout, string stderr = "") => new() { ["exit"] = exit, ["stdout"] = stdout, ["stderr"] = stderr };
}
