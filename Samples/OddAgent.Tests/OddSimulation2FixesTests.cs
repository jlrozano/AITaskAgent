using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.StepResults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Newtonsoft.Json.Linq;
using OddAgent.Cli;
using OddAgent.Host;

namespace OddAgent.Tests;

/// <summary>
/// The proposals of docs/odd-agent/valoracion-simulacion-2-2026-11-01.md applied to the package: the evidence <c>close</c> receives (regression, commands),
/// the <c>assumption</c> that travels, the «already satisfied» branch, the context of <c>recall</c>, the ids <c>remember</c> needs, the read-only
/// branch that remembers durable findings, and what the writers are told. All against the real engine with the scripted model.
/// </summary>
[Collection("OddFakePath")]
public sealed class OddSimulation2FixesTests
{
    private const string RegressionLabel = "Regresión completa (comando, código de salida y cola del resultado): ";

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

    private static JToken JsonAfter(string prompt, string label)
    {
        int start = prompt.IndexOf(label, StringComparison.Ordinal);
        Assert.True(start >= 0, $"'{label}' is not in the prompt:\n{prompt}");
        start += label.Length;
        int end = prompt.IndexOf('\n', start);
        return JToken.Parse(prompt[start..(end < 0 ? prompt.Length : end)]);
    }

    private static string LineAfter(string prompt, string label)
    {
        int start = prompt.IndexOf(label, StringComparison.Ordinal);
        Assert.True(start >= 0, $"'{label}' is not in the prompt:\n{prompt}");
        start += label.Length;
        int end = prompt.IndexOf('\n', start);
        return prompt[start..(end < 0 ? prompt.Length : end)].Trim();
    }

    // ── 1. close (and remember, and the verifier) receive the regression and the commands ──

    [Fact]
    public async Task Close_receives_the_regression_with_its_command_exit_code_and_result()
    {
        (OddHarness h, IStepResult result) = await RunAsync(new OddScenario { NeedsFanOut = false });
        using (h)
        {
            Assert.Equal("done", (string?)Out(result)["status"]);

            string close = h.Llm.Of(OddCall.Close)[0].User;
            JToken regression = JsonAfter(close, RegressionLabel);
            Assert.Equal("dotnet test --nologo", (string?)regression["command"]);
            Assert.Equal(0, (int?)regression["exitCode"]);
            Assert.Contains("Passed!", (string?)regression["tail"], StringComparison.Ordinal);
            Assert.Contains("Passed:    42", (string?)regression["tail"], StringComparison.Ordinal);

            // The same regression is also inside the evidence of its iteration.
            JToken evidence = JsonAfter(close, "Evidencia: ");
            Assert.Equal("dotnet test --nologo", (string?)evidence[0]!["regression"]!["command"]);
            Assert.DoesNotContain("no consta", close, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task The_evidence_has_the_command_and_the_output_tail_of_RED_and_GREEN_for_each_task_of_the_batch()
    {
        (OddHarness h, IStepResult result) = await RunAsync(new OddScenario { NeedsFanOut = false, Tasks = 2 });
        using (h)
        {
            Out(result);

            JToken evidence = JsonAfter(h.Llm.Of(OddCall.Close)[0].User, "Evidencia: ");
            JToken a = evidence[0]!["a"]!;
            JToken b = evidence[0]!["b"]!;
            Assert.Equal("T1", (string?)a["task"]);
            Assert.Equal("dotnet test --filter FullyQualifiedName~Tarea1 --nologo", (string?)a["redCommand"]);
            Assert.Equal("dotnet test --filter FullyQualifiedName~Tarea1 --nologo", (string?)a["greenCommand"]);
            Assert.Contains("Failed!", (string?)a["red"], StringComparison.Ordinal);
            Assert.Contains("Passed!", (string?)a["green"], StringComparison.Ordinal);
            Assert.Equal("T2", (string?)b["task"]);
            Assert.Equal("dotnet test --filter FullyQualifiedName~Tarea2 --nologo", (string?)b["redCommand"]);
            Assert.Equal("dotnet test --filter FullyQualifiedName~Tarea2 --nologo", (string?)b["greenCommand"]);
            // The engine does not expose the exit code of RED/GREEN (ExecStep accepts 0 and 1): it is null, not invented.
            Assert.Equal(JTokenType.Null, a["redExitCode"]!.Type);
            Assert.Equal(JTokenType.Null, a["greenExitCode"]!.Type);
        }
    }

    [Fact]
    public async Task Remember_and_the_verifier_also_receive_the_regression()
    {
        (OddHarness h, IStepResult result) = await RunAsync(new OddScenario { NeedsFanOut = false, Risk = "high" });
        using (h)
        {
            Out(result);

            foreach (OddCall kind in new[] { OddCall.Remember, OddCall.Verifier })
            {
                JToken regression = JsonAfter(h.Llm.Of(kind)[0].User, RegressionLabel);
                Assert.Equal("dotnet test --nologo", (string?)regression["command"]);
                Assert.Contains("Passed!", (string?)regression["tail"], StringComparison.Ordinal);
            }
        }
    }

    // ── 2. the assumption of frame reaches plan, close and remember ──

    [Fact]
    public async Task The_assumption_of_frame_reaches_plan_close_and_remember()
    {
        const string assumption = "Supone que un importe 0 es válido (src/Pedidos/Validador.cs:12)";
        (OddHarness h, IStepResult result) = await RunAsync(new OddScenario { NeedsFanOut = false, Assumption = assumption });
        using (h)
        {
            Out(result);

            foreach (OddCall kind in new[] { OddCall.Plan, OddCall.Close, OddCall.Remember })
            {
                Assert.Contains("Suposición de alto impacto del encuadre (puede ser vacía): " + assumption, h.Llm.Of(kind)[0].User, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public async Task Without_an_assumption_the_prompts_say_none()
    {
        (OddHarness h, IStepResult result) = await RunAsync(new OddScenario { NeedsFanOut = false });
        using (h)
        {
            Out(result);

            foreach (OddCall kind in new[] { OddCall.Plan, OddCall.Close, OddCall.Remember })
            {
                Assert.Equal("ninguna", LineAfter(h.Llm.Of(kind)[0].User, "Suposición de alto impacto del encuadre (puede ser vacía): "));
            }
        }
    }

    // ── 3. «already satisfied» ──

    [Fact]
    public async Task An_already_satisfied_plan_skips_the_work_and_the_regression_and_closes_with_the_outcome()
    {
        (OddHarness h, IStepResult result) = await RunAsync(new OddScenario { NeedsFanOut = false, AlreadySatisfied = true });
        using (h)
        {
            JObject json = Out(result);

            Assert.Equal("done", (string?)json["status"]);
            Assert.Equal("already_satisfied", (string?)json["outcome"]);
            Assert.Single(h.Llm.Of(OddCall.Plan));
            Assert.Empty(h.Llm.Of(OddCall.CoderRed));
            Assert.Empty(h.Llm.Of(OddCall.CoderGreen));
            Assert.Empty(h.Llm.Of(OddCall.CreateDoc));
            Assert.Empty(h.Llm.Of(OddCall.Verifier));
            Assert.Empty(h.FakeCalls());

            // close says so, with the evidence the plan cited, and has no regression to show.
            string close = h.Llm.Of(OddCall.Close)[0].User;
            Assert.Equal("true", LineAfter(close, "Lo pedido ya se cumplía antes de empezar (alreadySatisfied del plan): "));
            Assert.Contains("src/Pedidos/Validador.cs:12", LineAfter(close, "Evidencia de que ya se cumplía, si aplica: "), StringComparison.Ordinal);
            Assert.StartsWith("no se ejecutó", LineAfter(close, RegressionLabel), StringComparison.Ordinal);

            // The task is closed (nothing is left open for the next message).
            Assert.False(h.Context.Metadata.TryGetValue("plan", out object? plan) && plan is not null and not JValue { Type: JTokenType.Null });
            Assert.Null(h.Meta("satisfied"));
            Assert.True((bool?)((JObject)h.Context.Metadata["lastTask"]!)["plan"]!["alreadySatisfied"] == true);
        }
    }

    [Fact]
    public async Task A_normal_turn_has_no_outcome()
    {
        (OddHarness h, IStepResult result) = await RunAsync(new OddScenario { NeedsFanOut = false });
        using (h)
        {
            Assert.Null(Out(result)["outcome"]);
        }
    }

    [Fact]
    public async Task A_plan_without_tasks_and_without_already_satisfied_is_sent_back_once_and_the_corrected_plan_goes_on()
    {
        (OddHarness h, IStepResult result) = await RunAsync(new OddScenario { NeedsFanOut = false, EmptyPlanTimes = 1 });
        using (h)
        {
            JObject json = Out(result);

            Assert.Equal("done", (string?)json["status"]);
            Assert.Null(json["outcome"]);
            Assert.Equal(2, h.Llm.Of(OddCall.Plan).Count);
            Assert.Contains("ninguno", LineAfter(h.Llm.Of(OddCall.Plan)[0].User, "Problemas de tu plan anterior, si los hubo (corrígelos): "), StringComparison.Ordinal);
            string retry = h.Llm.Of(OddCall.Plan)[1].User;
            Assert.Contains("`tasks` está vacío y `alreadySatisfied` no es true", retry, StringComparison.Ordinal);
            Assert.Single(h.Llm.Of(OddCall.CoderRed));
            Assert.Single(h.Llm.Of(OddCall.CoderGreen));
        }
    }

    [Fact]
    public async Task A_plan_that_stays_invalid_fails_the_turn_with_a_clear_message_instead_of_closing_done()
    {
        (OddHarness h, IStepResult result) = await RunAsync(new OddScenario { NeedsFanOut = false, EmptyPlanTimes = 2 });
        using (h)
        {
            Assert.True(result.HasError);
            Assert.Contains("Plan inválido", result.Error!.Message, StringComparison.Ordinal);
            Assert.Equal(2, h.Llm.Of(OddCall.Plan).Count);
            Assert.Empty(h.Llm.Of(OddCall.Close));
            Assert.Empty(h.Llm.Of(OddCall.CoderRed));
        }
    }

    [Fact]
    public async Task Already_satisfied_without_evidence_is_an_invalid_plan_too()
    {
        (OddHarness h, IStepResult result) = await RunAsync(new OddScenario { NeedsFanOut = false, AlreadySatisfied = true, SatisfiedEvidence = "" });
        using (h)
        {
            Assert.True(result.HasError);
            Assert.Contains("`evidence` está vacío", result.Error!.Message, StringComparison.Ordinal);
            Assert.Empty(h.Llm.Of(OddCall.Close));
        }
    }

    [Fact]
    public void The_plan_schema_admits_already_satisfied_with_evidence_and_does_not_require_a_doc_name()
    {
        JObject schema = JObject.Parse(File.ReadAllText(Path.Combine(OddHarness.PackageDirectory, "schemas", "Plan.json")));
        string[] required = [.. ((JArray)schema["required"]!).Select(t => (string)t!)];

        Assert.Equal("boolean", (string?)schema["properties"]!["alreadySatisfied"]!["type"]);
        Assert.Equal("string", (string?)schema["properties"]!["evidence"]!["type"]);
        Assert.DoesNotContain("docName", required);
        Assert.DoesNotContain("alreadySatisfied", required);
        Assert.Contains("tasks", required);
        string system = File.ReadAllText(Path.Combine(OddHarness.PackageDirectory, "prompts", "plan_system.md"));
        Assert.Contains("alreadySatisfied", system, StringComparison.Ordinal);
    }

    // ── 4. recall sees the whole conversation ──

    [Fact]
    public async Task Recall_of_a_reply_turn_sees_the_original_request_the_question_and_the_answer()
    {
        OddHarness h = new(new OddScenario { Intent = "ambiguous", FollowUpIntent = "change", NeedsFanOut = false });
        using (h)
        {
            await h.PrepareAsync();
            Out(await h.RunAsync(new JObject { ["message"] = "mejora esto" }).WaitAsync(TimeSpan.FromMinutes(3)));
            h.NextTurn();
            Out(await h.RunAsync(new JObject { ["message"] = "el validador de pedidos" }).WaitAsync(TimeSpan.FromMinutes(3)));

            string recall = h.Llm.Of(OddCall.Recall)[1].User;
            Assert.Contains("Recupera de la memoria", recall, StringComparison.Ordinal);
            Assert.Contains("Petición original del usuario (literal): mejora esto", recall, StringComparison.Ordinal);
            Assert.Contains(OddScenario.AmbiguousQuestion, recall, StringComparison.Ordinal);
            Assert.Contains("el validador de pedidos", recall, StringComparison.Ordinal);
            Assert.Contains("Último mensaje del usuario (literal): el validador de pedidos", recall, StringComparison.Ordinal);
        }
    }

    // ── 5. remember: ids, project, labels, read-only ──

    [Fact]
    public async Task Remember_gets_the_conversation_id_and_a_stable_project_name_from_the_context()
    {
        (OddHarness h, IStepResult result) = await RunAsync(new OddScenario { NeedsFanOut = false });
        using (h)
        {
            Out(result);

            string conversationId = (string)h.Meta("conversationId")!;
            Assert.False(string.IsNullOrWhiteSpace(conversationId));
            Assert.Equal("repo", (string?)h.Meta("projectName")); // the harness repository folder is named «repo»
            string remember = h.Llm.Of(OddCall.Remember)[0].User;
            Assert.Equal("repo", LineAfter(remember, "Proyecto de memoria (primer nivel del `path` y valor de `project`): "));
            Assert.Equal(conversationId, LineAfter(remember, "conversationId (para `memory_session_summary`): "));
        }
    }

    [Fact]
    public void The_project_name_is_the_repository_folder_as_a_memory_segment()
    {
        using OddHarness h = new(new OddScenario());
        Assert.Equal("repo", h.Runtime.ProjectName);

        // Same rule the memory tools apply to a path level.
        Assert.Equal("my-app-v2", MemoryPath.SanitizeSegment("My App.v2"));
    }

    [Fact]
    public async Task The_memory_rules_separate_verified_findings_to_review_and_believed()
    {
        await Task.CompletedTask;
        string system = File.ReadAllText(Path.Combine(OddHarness.PackageDirectory, "prompts", "remember_system.md"));

        Assert.Contains("«Verificado»", system, StringComparison.Ordinal);
        Assert.Contains("«Hallazgos a revisar»", system, StringComparison.Ordinal);
        Assert.Contains("«Creído sin probar»", system, StringComparison.Ordinal);
        Assert.DoesNotContain("Guarda SOLO lo verificado", system, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_read_only_answer_with_durable_findings_goes_through_remember()
    {
        (OddHarness h, IStepResult result) = await RunAsync(new OddScenario { Intent = "readonly", ReadonlyFindings = ["src/Pedidos/Validador.cs:12 valida el importe antes de Facturas"] });
        using (h)
        {
            JObject json = Out(result);

            Assert.Equal("done", (string?)json["status"]);
            Assert.Equal(OddScenario.ReadonlyAnswer, (string?)json["response"]);
            OddLlmCall remember = Assert.Single(h.Llm.Of(OddCall.Remember));
            Assert.Contains("src/Pedidos/Validador.cs:12 valida el importe antes de Facturas", remember.User, StringComparison.Ordinal);
            Assert.Contains("Hallazgos a revisar", remember.User, StringComparison.Ordinal);
            Assert.Equal("repo", LineAfter(remember.User, "Proyecto de memoria (primer nivel del `path` y valor de `project`): "));
            Assert.Contains("memory_save", remember.Tools);
            Assert.Contains("memory_session_summary", remember.Tools);
            Assert.DoesNotContain(h.Llm.Of(OddCall.AnswerReadonly)[0].Tools, t => t is "write_to_file" or "replace_file_content");
            Assert.Empty(h.FakeCalls());
        }
    }

    [Fact]
    public async Task A_read_only_answer_without_durable_findings_does_not_touch_the_memory()
    {
        (OddHarness h, IStepResult result) = await RunAsync(new OddScenario { Intent = "readonly" });
        using (h)
        {
            Assert.Equal(OddScenario.ReadonlyAnswer, (string?)Out(result)["response"]);
            Assert.Empty(h.Llm.Of(OddCall.Remember));
        }
    }

    // ── 6. the writers do not start blind ──

    [Fact]
    public async Task The_writers_receive_the_scout_findings_and_the_implementation_receives_the_tail_of_the_RED()
    {
        (OddHarness h, IStepResult result) = await RunAsync(new OddScenario { NeedsFanOut = false });
        using (h)
        {
            Out(result);

            string red = h.Llm.Of(OddCall.CoderRed)[0].User;
            string green = h.Llm.Of(OddCall.CoderGreen)[0].User;
            foreach (string prompt in new[] { red, green })
            {
                Assert.Contains("Validador de pedidos localizado", prompt, StringComparison.Ordinal);
                Assert.Contains("src/Pedidos/Validador.cs:12 valida el importe", prompt, StringComparison.Ordinal);
            }

            string failure = LineAfter(green, "Salida del RED observado por el flujo (cola; el test falla por esto): ");
            Assert.Contains("Failed", failure, StringComparison.Ordinal);
            Assert.DoesNotContain("no disponible", failure, StringComparison.Ordinal);
            Assert.DoesNotContain("Salida del RED", red, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task The_coder_system_prompt_explains_how_to_use_replace_file_content()
    {
        (OddHarness h, IStepResult result) = await RunAsync(new OddScenario { NeedsFanOut = false });
        using (h)
        {
            Out(result);

            string system = h.Llm.Of(OddCall.CoderRed)[0].System!;
            Assert.Contains("replace_file_content", system, StringComparison.Ordinal);
            Assert.Contains("TargetContent", system, StringComparison.Ordinal);
            Assert.Contains("view_file", system, StringComparison.Ordinal);
        }
    }

    // ── console and host expose the outcome ──

    [Fact]
    public async Task The_console_shows_the_already_satisfied_outcome()
    {
        using OddHarness h = new(new OddScenario { NeedsFanOut = false, AlreadySatisfied = true });
        string settings = Path.Combine(h.Root, "odd.settings.json");
        File.WriteAllText(settings, "{}");
        using StringReader input = new(h.Scenario.Message + "\n");
        StringWriter output = new();
        StringWriter error = new();
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(2));

        int exit = await OddCliProgram.RunAsync(
            ["--repo", h.RepoRoot, "--docs", h.DocsRoot, "--settings", settings, "--state", Path.Combine(h.Root, "state"), "--quiet"],
            input, output, error, interactive: false, color: false, harden: false,
            services => { services.RemoveAll<OddRuntime>(); services.AddSingleton(h.Runtime); }, timeout.Token);

        Assert.Equal(0, exit);
        Assert.Contains("Ya cumplido", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("[resultado: already_satisfied]", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_console_gives_the_turn_timeout_warning_with_the_value_of_the_flag()
    {
        using OddHarness h = new(new OddScenario { NeedsFanOut = false });
        string settings = Path.Combine(h.Root, "odd.settings.json");
        File.WriteAllText(settings, "{}");

        async Task<(int Exit, string Error)> Run(params string[] extra)
        {
            using StringReader input = new("");
            StringWriter output = new();
            StringWriter error = new();
            int exit = await OddCliProgram.RunAsync(
                ["--repo", h.RepoRoot, "--docs", h.DocsRoot, "--settings", settings, "--state", Path.Combine(h.Root, "state"), "--quiet", .. extra],
                input, output, error, interactive: false, color: false, harden: false,
                services => { services.RemoveAll<OddRuntime>(); services.AddSingleton(h.Runtime); }, CancellationToken.None);
            return (exit, error.ToString());
        }

        // The harness settings keep pipelineTimeoutMinutes at 60: the default (60) and a lower value are silent, a higher one warns with that number.
        Assert.DoesNotContain("Aviso", (await Run()).Error, StringComparison.Ordinal);
        Assert.DoesNotContain("Aviso", (await Run("--turn-timeout", "30")).Error, StringComparison.Ordinal);
        (int exit, string error) = await Run("--turn-timeout", "120");
        Assert.Equal(0, exit);
        Assert.Contains("Aviso", error, StringComparison.Ordinal);
        Assert.Contains("(120 min)", error, StringComparison.Ordinal);
    }
}

/// <summary>The HTTP host fills <c>conversationId</c> and exposes <c>outcome</c>; the console and the simulator go through the same <c>TurnService</c>.</summary>
[Collection("OddFakePath")]
public sealed class OddSimulation2HostTests
{
    [Fact]
    public async Task The_host_puts_its_conversation_id_in_the_context_and_remember_reads_it()
    {
        using HostCase hc = new(new OddScenario { NeedsFanOut = false });

        (System.Net.HttpStatusCode code, System.Text.Json.Nodes.JsonObject body) = await hc.Turn(new { message = hc.Harness.Scenario.Message });

        Assert.Equal(System.Net.HttpStatusCode.OK, code);
        string id = (string)body["idConversacion"]!;
        string remember = hc.Harness.Llm.Of(OddCall.Remember)[0].User;
        Assert.Contains("conversationId (para `memory_session_summary`): " + id, remember, StringComparison.Ordinal);
        Assert.Contains("(primer nivel del `path` y valor de `project`): repo", remember, StringComparison.Ordinal);
        Assert.Null(body["outcome"]);
    }

    [Fact]
    public async Task The_turn_answer_exposes_the_outcome_when_the_request_was_already_satisfied()
    {
        using HostCase hc = new(new OddScenario { NeedsFanOut = false, AlreadySatisfied = true });

        (System.Net.HttpStatusCode code, System.Text.Json.Nodes.JsonObject body) = await hc.Turn(new { message = hc.Harness.Scenario.Message });

        Assert.Equal(System.Net.HttpStatusCode.OK, code);
        Assert.Equal("done", (string?)body["status"]);
        Assert.Equal("already_satisfied", (string?)body["outcome"]);
        Assert.Contains("Ya cumplido", (string?)body["response"], StringComparison.Ordinal);
        Assert.NotNull(body["finalReport"]);
        Assert.Empty(hc.Harness.FakeCalls());
    }

    [Fact]
    public async Task A_client_cannot_override_the_conversation_id_or_the_project_name_through_stored_keys()
    {
        using HostCase hc = new(new OddScenario { Intent = "ambiguous", FollowUpIntent = "change", NeedsFanOut = false });

        (_, System.Text.Json.Nodes.JsonObject first) = await hc.Turn(new { message = "mejora esto" });
        string id = (string)first["idConversacion"]!;
        (_, System.Text.Json.Nodes.JsonObject second) = await hc.Turn(new { message = "el validador", idConversacion = id });

        Assert.Equal("done", (string?)second["status"]);
        Assert.Contains("conversationId (para `memory_session_summary`): " + id, hc.Harness.Llm.Of(OddCall.Remember)[0].User, StringComparison.Ordinal);
        // The conversation's persisted keys never carry the host's own ones.
        Assert.DoesNotContain("conversationId", hc.Service<ConversationStore>().Find(id)!.Keys.Keys);
        Assert.DoesNotContain("projectName", hc.Service<ConversationStore>().Find(id)!.Keys.Keys);
    }
}
