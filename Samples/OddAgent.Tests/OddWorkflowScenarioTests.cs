using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.StepResults;
using Newtonsoft.Json.Linq;
using YamlDotNet.RepresentationModel;

namespace OddAgent.Tests;

/// <summary>
/// F1 of docs/odd-agent/IMPLEMENTACION.md: the nine scenarios of docs/odd-agent/visor/test.js against the real engine (real YAML factory, real
/// ScriptStep worker with host.file, real ExecStep over a fake dotnet/git, scripted model), plus the assumptions marked [I] in §3.
/// One collection: the fake tools are found through PATH, which is process-wide.
/// </summary>
[Collection("OddFakePath")]
public sealed class OddWorkflowScenarioTests
{
    private static async Task<(OddHarness H, IStepResult Result)> RunAsync(OddScenario scenario)
    {
        OddHarness h = new(scenario);
        await h.PrepareAsync();
        IStepResult result = await h.RunAsync().WaitAsync(TimeSpan.FromMinutes(3));
        return (h, result);
    }

    private static JObject Out(IStepResult result)
    {
        Assert.False(result.HasError, result.Error?.Message);
        return (JObject)(result.Value as JToken ?? JToken.FromObject(result.Value!));
    }

    private static string[] Ids(JToken? token) => [.. ((JArray)token!).Select(t => (string)t!)];

    private static int Count(OddHarness h, OddCall kind) => h.Llm.Of(kind).Count;

    private static IReadOnlyList<FakeToolCall> Dotnet(OddHarness h) => [.. h.FakeCalls().Where(c => c.Tool == "dotnet")];

    private static IReadOnlyList<FakeToolCall> Regressions(OddHarness h) => [.. Dotnet(h).Where(c => c.Args == "test --nologo")];

    /// <summary>The line of a prompt after <paramref name="label"/>, parsed as JSON (a value rendered with <c>| json</c>).</summary>
    private static JToken JsonAfter(string prompt, string label)
    {
        int start = prompt.IndexOf(label, StringComparison.Ordinal);
        Assert.True(start >= 0, $"'{label}' is not in the prompt:\n{prompt}");
        start += label.Length;
        int end = prompt.IndexOf('\n', start);
        return JToken.Parse(prompt[start..(end < 0 ? prompt.Length : end)]);
    }

    // ── 1. solo lectura ──────────────────────────────────────────────────────

    [Fact]
    public async Task Readonly_answers_with_no_write_tool_and_no_exec()
    {
        (OddHarness h, IStepResult result) = await RunAsync(new OddScenario { Intent = "readonly" });
        using (h)
        {
            JObject json = Out(result);

            // [I](a) Steps after nested SwitchSteps receive the last child's output: front -> by_intent -> end_answer reaches proceed and finish.
            Assert.Equal("done", (string?)json["status"]);
            Assert.False((bool)json["proceed"]!);
            Assert.Equal(OddScenario.ReadonlyAnswer, (string?)json["response"]);

            Assert.Equal(1, Count(h, OddCall.Authorize));
            Assert.Equal(1, Count(h, OddCall.AnswerReadonly));
            Assert.Equal(1, Count(h, OddCall.Recall));
            Assert.Equal(3, h.Llm.Calls.Count);
            OddLlmCall answer = h.Llm.Of(OddCall.AnswerReadonly)[0];
            Assert.NotEmpty(answer.Tools);
            Assert.DoesNotContain(answer.Tools, t => t is "write_to_file" or "replace_file_content" or "multi_replace_file_content");
            Assert.Empty(h.FakeCalls());
        }
    }

    // ── 2. pregunta ──────────────────────────────────────────────────────────

    [Fact]
    public async Task Ambiguous_ends_the_turn_with_the_question()
    {
        (OddHarness h, IStepResult result) = await RunAsync(new OddScenario { Intent = "ambiguous" });
        using (h)
        {
            JObject json = Out(result);

            Assert.Equal("awaiting_user", (string?)json["status"]);
            Assert.Equal(OddScenario.AmbiguousQuestion, (string?)json["question"]);
            Assert.Equal(2, h.Llm.Calls.Count);
            Assert.Equal(1, Count(h, OddCall.Recall));
            Assert.Empty(h.FakeCalls());
        }
    }

    // ── 3. cambio pequeño ────────────────────────────────────────────────────

    [Fact]
    public async Task Small_change_goes_red_green_regression_and_closes()
    {
        (OddHarness h, IStepResult result) = await RunAsync(new OddScenario { Size = "small", Risk = "low", Tasks = 1 });
        using (h)
        {
            JObject json = Out(result);

            // The close step's schema output is the turn's result.
            Assert.Equal("done", (string?)json["status"]);
            Assert.Equal("Risk: none", (string?)json["riskLine"]);

            Assert.Equal(1, Count(h, OddCall.ExploreDocs));
            Assert.Equal(1, Count(h, OddCall.ExploreCode));
            Assert.Equal(1, Count(h, OddCall.ExploreTests));
            Assert.Equal(1, Count(h, OddCall.Frame));
            Assert.Equal(1, Count(h, OddCall.Plan));
            Assert.Equal(1, Count(h, OddCall.CoderRed));
            Assert.Equal(1, Count(h, OddCall.CoderGreen));
            Assert.Equal(0, Count(h, OddCall.CreateDoc));
            Assert.Equal(0, Count(h, OddCall.Verifier));
            Assert.Equal(0, Count(h, OddCall.SyncDoc));
            Assert.Equal(1, Count(h, OddCall.Close));

            // RED (exit 1, accepted) then GREEN, then one regression; in the repository, no git.
            Assert.Equal(["test --filter FullyQualifiedName~Tarea1 --nologo", "test --filter FullyQualifiedName~Tarea1 --nologo", "test --nologo"],
                Dotnet(h).Select(c => c.Args));
            Assert.All(h.FakeCalls(), c => Assert.Equal(Path.TrimEndingDirectorySeparator(h.RepoRoot), Path.TrimEndingDirectorySeparator(c.Cwd), ignoreCase: true));
            Assert.DoesNotContain(h.FakeCalls(), c => c.Tool == "git");
            Assert.Equal(["T1"], Ids(h.Meta("done")));
            Assert.Contains("Failed!", (string?)h.Meta("evidence")![0]!["a"]!["red"]);
            Assert.Contains("Passed!", (string?)h.Meta("evidence")![0]!["a"]!["green"]);

            // [I](c) The BreakStep that ends the `work` loop (last step, loop inside a SwitchStep) leaves it: one iteration, one regression.
            Assert.Equal(1, (int)h.Meta("iteration")!);
            Assert.Single(Regressions(h));

            // [I](b) `| json` renders nested objects and arrays in prompts: the whole plan (tasks, paths, specs) round-trips.
            JToken plan = JsonAfter(h.Llm.Of(OddCall.Close)[0].User, "Plan: ");
            Assert.Equal("T1", (string?)plan["tasks"]![0]!["id"]);
            Assert.Equal("src/Pedidos", (string?)plan["tasks"]![0]!["paths"]![0]);
            Assert.Equal(150, (int)plan["tasks"]![0]!["estLines"]!);
            Assert.Equal("low", (string?)plan["risk"]);
            JToken evidence = JsonAfter(h.Llm.Of(OddCall.Close)[0].User, "Evidencia: ");
            Assert.Contains("Failed!", (string?)evidence[0]!["a"]!["red"]);
            // The writer gets each S# with its literal text, not just the id (valoración 2026-11-01 §5.2): "S1: <text of the request>".
            Assert.Contains("Specs que cubre (id y texto literal):\nS1: " + new OddScenario().Message + "\n", h.Llm.Of(OddCall.CoderRed)[0].User, StringComparison.Ordinal);
            Assert.Equal(["src/Pedidos"], ((JArray)JsonAfter(h.Llm.Of(OddCall.CoderRed)[0].User, "Rutas permitidas: ")).Select(t => (string)t!));
        }
    }

    // ── 4. grande con decisión (HITL) ────────────────────────────────────────

    [Fact]
    public async Task Large_change_with_a_decision_suspends_resumes_and_works_in_batches()
    {
        (OddHarness h, IStepResult first) = await RunAsync(new OddScenario { Size = "large", Risk = "high", NeedsDecision = true, Tasks = 3 });
        using (h)
        {
            // First turn: the SwitchStep `gate` routes to the SuspendStep; nothing after it has run.
            Assert.False(first.HasError, first.Error?.Message);
            AwaitingInputResult waiting = Assert.IsType<AwaitingInputResult>(first);
            Assert.Equal("awaiting-decision", waiting.SuspendInfo);
            Assert.Equal(OddScenario.DecisionQuestion, waiting.Message);
            Assert.Equal(0, Count(h, OddCall.Plan));
            Assert.Equal(1, Count(h, OddCall.Frame));

            // Second turn (idContexto): the answer is the SuspendStep's output; finished steps come from the cache.
            IStepResult resumed = await h.RunAsync(new JObject { ["choice"] = "Rechazar", ["comment"] = "" }).WaitAsync(TimeSpan.FromMinutes(3));
            JObject json = Out(resumed);

            Assert.Equal("done", (string?)json["status"]);
            Assert.Equal(1, Count(h, OddCall.Authorize));
            Assert.Equal(1, Count(h, OddCall.Frame));
            Assert.Equal(1, Count(h, OddCall.Plan));
            Assert.Equal("Rechazar", (string?)h.Meta("decision")!["choice"]);
            JToken decision = JsonAfter(h.Llm.Of(OddCall.Plan)[0].User, "Decisión del usuario, si la hubo: ");
            Assert.Equal("Rechazar", (string?)decision["choice"]);

            // large: the task document exists before the first write, and check_doc accepted it.
            Assert.Equal(1, Count(h, OddCall.CreateDoc));
            string doc = Path.Combine(h.DocsRoot, "tasks", "cambio-demo.md");
            Assert.True(File.Exists(doc));
            Assert.Equal(Path.GetFullPath(doc), Path.GetFullPath((string)h.Meta("taskDoc")!), ignoreCase: true);

            // Three tasks: batch [T1, T2] in parallel (disjoint, >= 100 lines), then [T3]; risk high verifies each batch.
            Assert.Equal(3, Count(h, OddCall.CoderRed));
            Assert.Equal(3, Count(h, OddCall.CoderGreen));
            Assert.Equal(2, Count(h, OddCall.Verifier));
            Assert.Equal(2, Count(h, OddCall.SyncDoc));
            Assert.Equal(2, Regressions(h).Count);
            Assert.Equal(2, (int)h.Meta("iteration")!);
            Assert.Equal(["T1", "T2", "T3"], Ids(h.Meta("done")).Order());
            Assert.DoesNotContain(h.FakeCalls(), c => c.Tool == "git");
            Assert.StartsWith("Risk: item 3", (string?)json["riskLine"]);
        }
    }

    // ── 5. el verificador rechaza una vez (con autoCommit) ───────────────────

    [Fact]
    public async Task Verifier_rejection_reopens_the_task_and_commits_only_when_verified()
    {
        (OddHarness h, IStepResult result) = await RunAsync(
            new OddScenario { Size = "large", Risk = "high", Tasks = 2, VerifierRejectsOnce = true, AutoCommit = true });
        using (h)
        {
            JObject json = Out(result);

            Assert.Equal("done", (string?)json["status"]);
            Assert.Equal(2, Count(h, OddCall.Verifier));
            Assert.Equal(2, (int)h.Meta("iteration")!);

            // Iteration 1 does T1 and T2; the rejection of T1 reopens it, iteration 2 redoes only T1 with the verdict in its RED prompt.
            Assert.Equal(3, Count(h, OddCall.CoderRed));
            IReadOnlyList<OddLlmCall> reds = h.Llm.Of(OddCall.CoderRed);
            OddLlmCall redo = reds.Single(c => c.User.Contains("Fase RED de la tarea T1", StringComparison.Ordinal) && c.User.Contains("failedTasks", StringComparison.Ordinal) && c.User.Contains("\"T1\"", StringComparison.Ordinal));
            JToken verdict = JsonAfter(redo.User, "Veredicto previo del verificador, si rechazó esta tarea: ");
            Assert.Equal(["T1"], ((JArray)verdict["failedTasks"]!).Select(t => (string)t!));
            Assert.Equal(["T1", "T2"], Ids(h.Meta("done")).Order());
            Assert.Equal(2, Regressions(h).Count);

            // Commit: not after the rejected batch; once after the verified one.
            FakeToolCall[] git = [.. h.FakeCalls().Where(c => c.Tool == "git")];
            Assert.Equal(2, git.Length);
            Assert.Equal("add -A", git[0].Args);
            Assert.StartsWith("commit -m feat: ", git[1].Args);
            // The commit comes after the second regression (the verified batch), never after the first (the rejected one).
            List<FakeToolCall> all = [.. h.FakeCalls()];
            int secondRegression = all.FindIndex(c => c.Args == "test --nologo" && c.Call == 2);
            Assert.True(secondRegression >= 0);
            Assert.Equal(secondRegression + 1, all.IndexOf(git[0]));
            Assert.Equal(secondRegression + 2, all.IndexOf(git[1]));
        }
    }

    // ── 6. el escriba falla una vez (documento) ──────────────────────────────

    [Fact]
    public async Task Doc_loop_retries_with_the_problems_and_breaks_when_the_document_is_valid()
    {
        (OddHarness h, IStepResult result) = await RunAsync(new OddScenario { Size = "large", Risk = "low", Tasks = 2, DocFailsOnce = true });
        using (h)
        {
            JObject json = Out(result);

            Assert.Equal("done", (string?)json["status"]);

            // [I](c) The BreakStep last in `doc_loop` (inside the `doc_gate` SwitchStep) leaves the loop: two attempts, not the three allowed.
            Assert.Equal(2, Count(h, OddCall.CreateDoc));

            // [I](d) check_doc read the file with host.file: it saw the missing L1 line, the second attempt got it as a JSON list...
            string retry = h.Llm.Of(OddCall.CreateDoc)[1].User;
            JToken problems = JsonAfter(retry, "Problemas del intento anterior, si los hubo (corrígelos): ");
            Assert.Equal(["L1 no contiene la petición literal del usuario"], ((JArray)problems).Select(t => (string)t!));

            // ...and then accepted the corrected document: taskDoc is set, the work proceeded on it.
            string doc = Path.Combine(h.DocsRoot, "tasks", "cambio-demo.md");
            Assert.Equal(Path.GetFullPath(doc), Path.GetFullPath((string)h.Meta("taskDoc")!), ignoreCase: true);
            Assert.Contains("L1: " + h.Scenario.Message, File.ReadAllText(doc));
            Assert.Equal(["T1", "T2"], Ids(h.Meta("done")).Order());
            Assert.Equal(0, Count(h, OddCall.Verifier));
            Assert.Equal(1, Count(h, OddCall.SyncDoc));
        }
    }

    // ── 7. retomada ──────────────────────────────────────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Resume_rebuilds_plan_and_done_from_the_task_document(bool crlf)
    {
        OddScenario scenario = new() { Resume = true, Tasks = 3, CrLfDoc = crlf, Message = "sigue" };
        (OddHarness h, IStepResult result) = await RunAsync(scenario);
        using (h)
        {
            JObject json = Out(result);

            Assert.Equal("done", (string?)json["status"]);

            // [I](d) load_plan read the persisted document with host.file: the open task goes through ONE authorization (open_gate: a new message is
            // not a free pass), and no exploration or planning ran.
            Assert.Equal(1, Count(h, OddCall.Authorize));
            Assert.Equal(0, Count(h, OddCall.Plan));
            Assert.Equal(0, Count(h, OddCall.ExploreCode));

            // T1 was ticked in the document: only T2 and T3 are worked (parallel batch), risk high comes from the document's `Risk:` line.
            Assert.Equal(2, Count(h, OddCall.CoderRed));
            Assert.Equal(1, Count(h, OddCall.Verifier));
            Assert.Equal(1, Count(h, OddCall.SyncDoc));
            Assert.Equal(["T1", "T2", "T3"], Ids(h.Meta("done")).Order());
            Assert.Equal("high", (string?)h.Meta("plan")!["risk"]);
            Assert.Equal(1, (int)h.Meta("iteration")!);
        }
    }

    // ── 8. RED no observado ──────────────────────────────────────────────────

    [Fact]
    public async Task A_test_that_passes_without_implementation_stops_the_run_before_the_implementation()
    {
        (OddHarness h, IStepResult result) = await RunAsync(new OddScenario { Size = "small", NoRed = true });
        using (h)
        {
            Assert.True(result.HasError);
            Assert.Contains("RED no observado", result.Error!.Message, StringComparison.Ordinal);
            Assert.Equal(1, Count(h, OddCall.CoderRed));
            Assert.Equal(0, Count(h, OddCall.CoderGreen));
            Assert.Empty(Regressions(h));
        }
    }

    [Fact]
    public async Task A_red_that_is_a_compilation_error_is_not_accepted_as_red()
    {
        (OddHarness h, IStepResult result) = await RunAsync(new OddScenario { Size = "small", CompileErrorRed = true });
        using (h)
        {
            Assert.True(result.HasError);
            Assert.Contains("fallo de compilación", result.Error!.Message, StringComparison.Ordinal);
            Assert.Equal(0, Count(h, OddCall.CoderGreen));
        }
    }

    // ── 9. regresión rota ────────────────────────────────────────────────────

    [Fact]
    public async Task A_broken_regression_stops_the_turn_with_the_failure_and_closes_nothing()
    {
        (OddHarness h, IStepResult result) = await RunAsync(new OddScenario { Size = "small", RegressionBreaks = true });
        using (h)
        {
            Assert.True(result.HasError);
            Assert.Contains("regression", result.Error!.Message, StringComparison.Ordinal);
            Assert.Contains("exited with code 1", result.Error.Message, StringComparison.Ordinal);
            Assert.Single(Regressions(h));
            Assert.Equal(1, Count(h, OddCall.CoderGreen));
            Assert.Empty(Ids(h.Meta("done")));
            Assert.Equal(0, Count(h, OddCall.Verifier));
            Assert.Equal(0, Count(h, OddCall.Close));
            Assert.DoesNotContain(h.FakeCalls(), c => c.Tool == "git");
        }
    }

    // ── [I](e) el patrón de check_red_* sobre salidas realistas ──────────────

    public static TheoryData<string, string, string?> RedOutputs => new()
    {
        // output of `dotnet test`, accepted or the error the script raises (null = RED observed)
        { "failed tests (English)", OddScenario.RedOutput, null },
        { "failed tests (Spanish)", OddScenario.RedOutputSpanish, null },
        { "failed tests with a long log before the summary", string.Concat(Enumerable.Repeat("  Determining projects to restore...\n", 80)) + OddScenario.RedOutput, null },
        { "all tests pass (RED never observed)", OddScenario.GreenOutput, "RED no observado" },
        { "no test matches the filter", "No test matches the given testcase filter `FullyQualifiedName~Tarea9` in Pedidos.Tests.dll\n", "RED no observado" },
        { "compilation error", OddScenario.CompileErrorOutput, "fallo de compilación" },
        { "MSBuild error", "C:\\repo\\Pedidos.csproj : error MSB4018: The task failed unexpectedly.\n", "fallo de compilación" },
        { "failure plus compilation error", OddScenario.CompileErrorOutput + OddScenario.RedOutput, "fallo de compilación" },

        // Real es-ES output of this repo's SDK (captured): a failing test is a RED, the success summary «Correctas! - Con error: 0» is NOT.
        { "REAL failed tests (es-ES)", OddScenario.RealRedSpanish, null },
        { "REAL success summary (es-ES): «Con error: 0» is not a failure", OddScenario.RealGreenSpanish, "RED no observado" },
        { "success summary (English): «Failed: 0» is not a failure", OddScenario.GreenOutput, "RED no observado" },
        { "success summary (es-ES) with a long log", string.Concat(Enumerable.Repeat("  Determinando los proyectos que se van a restaurar...\n", 40)) + OddScenario.RealGreenSpanish, "RED no observado" },
        { "failed summary (es-ES, summary line only)", "Con error! - Con error:     2, Superado:     0, Omitido:     0, Total:     2, Duración: 9 ms - X.dll (net10.0)\n", null },
        { "failed summary (English, summary line only)", "Failed!  - Failed:    12, Passed:     0, Skipped:     0, Total:    12, Duration: 9 ms - X.dll (net10.0)\n", null },
        { "a real test failing with ArgumentNullException is a RED, not an environment failure", "  Con error X.Reject_null [3 ms]\n  Mensaje de error:\n   System.ArgumentNullException : Value cannot be null. (Parameter 'text')\nCon error! - Con error:     1, Superado:     0, Omitido:     0, Total:     1, Duración: 9 ms - X.dll (net10.0)\n", null },

        // Environment or restore failures: nothing compiled, nothing was proven (the F2 stop: NuGet without USERPROFILE).
        { "REAL restore failure without CS/MSB code (the F2 stop)", OddScenario.RestoreFailureOutput, "Fallo de entorno o restore" },
        { "NuGet package not found", "  X.csproj : error NU1101: Unable to find package Foo. No packages exist with this id in source(s): nuget.org\n", "Fallo de entorno o restore" },
        { "restore failure plus compilation error", OddScenario.RestoreFailureOutput + OddScenario.CompileErrorOutput, "Fallo de entorno o restore" },
        { "the real CS0117 of a new symbol is a compilation failure", OddScenario.NewSymbolCompileErrorOutput, "fallo de compilación" },
    };

    public static TheoryData<string, string, string?> GreenOutputs => new()
    {
        // output of `dotnet test` after the implementation, accepted or the error the script raises (null = GREEN observed)
        { "tests pass (English)", OddScenario.GreenOutput, null },
        { "REAL tests pass (es-ES)", OddScenario.RealGreenSpanish, null },
        { "REAL tests still failing (es-ES)", OddScenario.RealRedSpanish, "GREEN no alcanzado: el test sigue fallando" },
        { "tests still failing (English)", OddScenario.RedOutput, "GREEN no alcanzado: el test sigue fallando" },
        { "compilation error", OddScenario.CompileErrorOutput, "la implementación no compila" },
        { "restore failure", OddScenario.RestoreFailureOutput, "Fallo de entorno o restore" },
        { "no test matches the filter", "No test matches the given testcase filter `FullyQualifiedName~Tarea9` in Pedidos.Tests.dll\n", "GREEN no observado" },
        { "empty output", "", "GREEN no observado" },
    };

    [Theory]
    [MemberData(nameof(GreenOutputs))]
    public async Task Check_green_classifies_realistic_dotnet_test_output(string name, string output, string? expectedError)
    {
        _ = name;
        using OddHarness h = new(new OddScenario());
        foreach (string lane in new[] { "a", "b" })
        {
            string yaml = "name: check_green\nsteps:\n  - id: check\n    type: ScriptStep\n    script: |\n"
                + string.Join("\n", WorkflowScript("check_green_" + lane).Split('\n').Select(l => "      " + l)) + "\n";
            IStepResult result = await h.Create(yaml).ExecuteAsync(new JValue(output), h.NewContext()).WaitAsync(TimeSpan.FromMinutes(1));

            if (expectedError == null)
            {
                Assert.False(result.HasError, result.Error?.Message);
                Assert.Equal(output, (string?)(result.Value as JToken ?? JToken.FromObject(result.Value!)));
            }
            else
            {
                Assert.True(result.HasError);
                Assert.Contains(expectedError, result.Error!.Message, StringComparison.Ordinal);
            }
        }
    }

    [Theory]
    [InlineData("check_red_a")]
    [InlineData("check_red_b")]
    [InlineData("check_green_a")]
    [InlineData("check_green_b")]
    public async Task A_rejected_check_shows_the_tail_of_the_output_and_hides_secrets(string stepId)
    {
        using OddHarness h = new(new OddScenario());
        string yaml = "name: check\nsteps:\n  - id: check\n    type: ScriptStep\n    script: |\n"
            + string.Join("\n", WorkflowScript(stepId).Split('\n').Select(l => "      " + l)) + "\n";
        string noise = string.Concat(Enumerable.Repeat("linea de ruido muy larga para que la cola se corte ya\n", 40));
        string output = "inicio-debe-verse\n" + noise + "Final: token=abc123secreto y sk-AAAABBBBCCCCDDDD y password: hunter2\n"
            + (stepId.Contains("red", StringComparison.Ordinal) ? "Correctas! - Con error:     0, Superado:     1, Omitido:     0, Total:     1\n" : "No test matches the given testcase filter\n");

        IStepResult result = await h.Create(yaml).ExecuteAsync(new JValue(output), h.NewContext()).WaitAsync(TimeSpan.FromMinutes(1));

        Assert.True(result.HasError);
        string message = result.Error!.Message;
        Assert.Contains("Salida recibida (últimos", message, StringComparison.Ordinal);
        Assert.Contains(output.TrimEnd()[^40..], message, StringComparison.Ordinal);            // the very end of the output
        Assert.DoesNotContain("inicio-debe-verse", message, StringComparison.Ordinal);          // only the tail (~600 chars), not the whole output
        Assert.DoesNotContain("abc123secreto", message, StringComparison.Ordinal);
        Assert.DoesNotContain("AAAABBBBCCCCDDDD", message, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", message, StringComparison.Ordinal);
        Assert.True(message.Length < 1400, $"message too long: {message.Length}");
    }

    // ── RED of a NEW symbol (C#): skeleton first, so the RED fails at run time ──

    [Fact]
    public async Task A_test_of_a_new_symbol_that_does_not_compile_is_rejected_and_the_retry_with_a_skeleton_reaches_RED()
    {
        OddScenario scenario = new() { Size = "small", NeedsFanOut = false, CompileThenRed = true };
        using OddHarness h = new(scenario);
        await h.PrepareAsync();

        // First attempt: the test uses a method that does not exist yet -> CS0117 -> the policy (RED by compilation is rejected) stays as it was.
        IStepResult first = await h.RunAsync().WaitAsync(TimeSpan.FromMinutes(3));
        Assert.True(first.HasError);
        Assert.Contains("fallo de compilación", first.Error!.Message, StringComparison.Ordinal);
        Assert.Contains("CS0117", first.Error.Message, StringComparison.Ordinal);                // the tail shows the real cause at a glance
        Assert.Equal(0, Count(h, OddCall.CoderGreen));

        // Second attempt (the user asks again): the coder, told to create the skeleton first, leaves a test that fails when it runs.
        h.NextTurn();
        IStepResult second = await h.RunAsync(new JObject { ["message"] = scenario.Message }).WaitAsync(TimeSpan.FromMinutes(3));
        JObject output = Out(second);

        Assert.Equal("done", (string?)output["status"]);
        Assert.Equal(2, Count(h, OddCall.CoderRed));
        Assert.Equal(1, Count(h, OddCall.CoderGreen));
        Assert.Contains("Failed!", (string?)h.Meta("evidence")![0]!["a"]!["red"], StringComparison.Ordinal);

        // What the coder is told in both attempts: skeleton before the test, complete it in the GREEN phase, and the plan's paths cover the production file.
        foreach (OddLlmCall red in h.Llm.Of(OddCall.CoderRed).Where(c => c.ToolResult is null))
        {
            Assert.Contains("esqueleto", red.System, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("NotImplementedException", red.System, StringComparison.Ordinal);
            Assert.Contains("PRIMERO su esqueleto", red.User, StringComparison.Ordinal);
        }

        Assert.Contains("complétalo", h.Llm.Of(OddCall.CoderGreen)[0].User, StringComparison.Ordinal);
        Assert.Contains("fichero de producción", h.Llm.Of(OddCall.Plan)[0].System, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_new_symbol_that_keeps_failing_to_compile_never_reaches_the_implementation()
    {
        // The policy did not change: a RED by compilation is rejected however many times the coder repeats it.
        (OddHarness h, IStepResult result) = await RunAsync(new OddScenario { Size = "small", NeedsFanOut = false, CompileErrorRed = true });
        using (h)
        {
            Assert.True(result.HasError);
            Assert.Contains("fallo de compilación", result.Error!.Message, StringComparison.Ordinal);
            Assert.Equal(0, Count(h, OddCall.CoderGreen));
        }
    }

    [Theory]
    [MemberData(nameof(RedOutputs))]
    public async Task Check_red_classifies_realistic_dotnet_test_output(string name, string output, string? expectedError)
    {
        _ = name;
        using OddHarness h = new(new OddScenario());
        foreach (string lane in new[] { "a", "b" })
        {
            string yaml = "name: check_red\nsteps:\n  - id: check\n    type: ScriptStep\n    script: |\n"
                + string.Join("\n", WorkflowScript("check_red_" + lane).Split('\n').Select(l => "      " + l)) + "\n";
            var pipeline = h.Create(yaml);
            var context = h.NewContext();
            context.Metadata["slotA"] = new JObject { ["id"] = "T1", ["active"] = true };
            context.Metadata["slotB"] = new JObject { ["id"] = "T2", ["active"] = true };

            IStepResult result = await pipeline.ExecuteAsync(new JValue(output), context).WaitAsync(TimeSpan.FromMinutes(1));

            if (expectedError == null)
            {
                Assert.False(result.HasError, result.Error?.Message);
                Assert.Equal(lane == "a" ? "T1" : "T2", (string?)((JObject)(result.Value as JToken ?? JToken.FromObject(result.Value!)))["id"]);
                Assert.False(string.IsNullOrEmpty((string?)((JObject)context.Metadata[lane == "a" ? "evidence_a" : "evidence_b"]!)["red"]));
            }
            else
            {
                Assert.True(result.HasError);
                Assert.Contains(expectedError, result.Error!.Message, StringComparison.Ordinal);
            }
        }
    }

    // ── the package asks for what the harness grants ─────────────────────────

    [Fact]
    public void Manifest_requests_exactly_the_host_functions_the_scripts_use()
    {
        using OddHarness h = new(new OddScenario());
        string yaml = File.ReadAllText(Path.Combine(OddHarness.PackageDirectory, "workflow.yaml"));

        string[] used = [.. System.Text.RegularExpressions.Regex.Matches(yaml, @"host\.(\w+)\.(\w+)\(")
            .Select(m => m.Groups[1].Value + "." + m.Groups[2].Value).Distinct().Order()];

        Assert.Equal(used, h.Requested.Order());
    }

    /// <summary>The <c>script</c> text of a step of the package's workflow.yaml, as the engine receives it.</summary>
    internal static string WorkflowScript(string stepId)
    {
        YamlStream stream = [];
        using StreamReader reader = new(Path.Combine(OddHarness.PackageDirectory, "workflow.yaml"));
        stream.Load(reader);
        Queue<YamlNode> pending = new([stream.Documents[0].RootNode]);
        while (pending.Count > 0)
        {
            switch (pending.Dequeue())
            {
                case YamlMappingNode map:
                    if (map.Children.TryGetValue(new YamlScalarNode("id"), out YamlNode? id) && ((YamlScalarNode)id).Value == stepId
                        && map.Children.TryGetValue(new YamlScalarNode("script"), out YamlNode? script))
                    {
                        return ((YamlScalarNode)script).Value!.TrimEnd('\n');
                    }

                    foreach (YamlNode child in map.Children.Values)
                    {
                        pending.Enqueue(child);
                    }

                    break;
                case YamlSequenceNode sequence:
                    foreach (YamlNode child in sequence.Children)
                    {
                        pending.Enqueue(child);
                    }

                    break;
            }
        }

        throw new InvalidOperationException($"No step '{stepId}' with a script in workflow.yaml.");
    }
}
