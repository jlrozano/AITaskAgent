using AITaskAgent.Core.Abstractions;
using Newtonsoft.Json.Linq;

namespace OddAgent.Tests;

/// <summary>
/// Step 5 of docs/odd-agent/FASE1-DISENO.md against the real engine and the scripted model: proportional exploration (decision 7: <c>scout</c> and
/// <c>fanout_gate</c>), memory in the flow (decision 8: <c>recall</c> and <c>remember</c>) and the pending permission (decision 4:
/// <c>awaiting_permission</c> and the way back in). The tools are the real ones: when the scripted model asks for <c>run_command</c> or
/// <c>memory_save</c> the engine executes it.
/// </summary>
[Collection("OddFakePath")]
public sealed class OddWorkflowPhase3Tests
{
    private const string AskNode = """{"command":"cargo","args":["--version"],"reason":"ver la versión de cargo"}""";

    private static readonly string[] WriteTools = ["write_to_file", "replace_file_content", "multi_replace_file_content"];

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

    private static int Count(OddHarness h, OddCall kind) => h.Llm.Of(kind).Count;

    private static IReadOnlyList<FakeToolCall> Dotnet(OddHarness h) => [.. h.FakeCalls().Where(c => c.Tool == "dotnet")];

    private static string[] Strings(JToken? token) => [.. ((JArray)token!).Select(t => (string)t!)];

    private static int Position(OddHarness h, OddCall kind) => h.Llm.Calls.ToList().FindIndex(c => c.Kind == kind);

    // ── 1. explore proporcionado ─────────────────────────────────────────────

    [Fact]
    public async Task Scout_that_needs_no_fan_out_skips_the_three_lanes_and_still_feeds_frame_and_plan()
    {
        (OddHarness h, IStepResult result) = await RunAsync(new OddScenario { NeedsFanOut = false });
        using (h)
        {
            JObject json = Out(result);

            Assert.Equal("done", (string?)json["status"]);
            Assert.Equal(1, Count(h, OddCall.Scout));
            Assert.Equal(0, Count(h, OddCall.ExploreDocs));
            Assert.Equal(0, Count(h, OddCall.ExploreCode));
            Assert.Equal(0, Count(h, OddCall.ExploreTests));
            Assert.Equal(1, Count(h, OddCall.Frame));
            Assert.Equal(1, Count(h, OddCall.Plan));

            // context.f_docs/f_code/f_tests keep the shape of Findings and carry what the scout saw.
            Assert.Equal(["src/Pedidos/Validador.cs:12 valida el importe", "tests/PedidosTests.cs:30 cubre el validador"], Strings(h.Meta("f_code")!["files"]));
            Assert.Equal(["no se ha mirado quién más usa el validador"], Strings(h.Meta("f_code")!["risks"]));
            Assert.Equal("dotnet test", (string?)h.Meta("f_code")!["testRunner"]);
            Assert.Equal("dotnet test", (string?)h.Meta("f_tests")!["testRunner"]);
            Assert.Empty(Strings(h.Meta("f_docs")!["files"]));

            // frame and plan received them (and the scout's own pass), and the work went on to RED and GREEN.
            Assert.Contains("src/Pedidos/Validador.cs:12", h.Llm.Of(OddCall.Frame)[0].User, StringComparison.Ordinal);
            Assert.Contains("src/Pedidos/Validador.cs:12", h.Llm.Of(OddCall.Plan)[0].User, StringComparison.Ordinal);
            Assert.Equal(["T1"], Strings(h.Meta("done")));
            Assert.Equal(3, Dotnet(h).Count);
        }
    }

    [Fact]
    public async Task Scout_that_asks_for_the_fan_out_runs_the_three_lanes_starting_from_what_it_found()
    {
        (OddHarness h, IStepResult result) = await RunAsync(new OddScenario { NeedsFanOut = true });
        using (h)
        {
            Assert.Equal("done", (string?)Out(result)["status"]);
            Assert.Equal(1, Count(h, OddCall.Scout));
            Assert.Equal(1, Count(h, OddCall.ExploreDocs));
            Assert.Equal(1, Count(h, OddCall.ExploreCode));
            Assert.Equal(1, Count(h, OddCall.ExploreTests));
            Assert.True(Position(h, OddCall.Scout) < Position(h, OddCall.ExploreDocs));
            Assert.True(Position(h, OddCall.Scout) < Position(h, OddCall.ExploreCode));
            Assert.True(Position(h, OddCall.Scout) < Position(h, OddCall.ExploreTests));

            // Each lane starts from the scout's findings...
            foreach (OddCall lane in new[] { OddCall.ExploreDocs, OddCall.ExploreCode, OddCall.ExploreTests })
            {
                Assert.Contains("src/Pedidos/Validador.cs:12", h.Llm.Of(lane)[0].User, StringComparison.Ordinal);
            }

            // ...and their results, not the scout's, are what frame and plan consume.
            Assert.Equal(["src/Pedidos/Validador.cs"], Strings(h.Meta("f_code")!["files"]));
            Assert.Equal(["docs/decisiones.md"], Strings(h.Meta("f_docs")!["files"]));
            Assert.Equal(["tests/PedidosTests.cs"], Strings(h.Meta("f_tests")!["files"]));
        }
    }

    [Fact]
    public async Task Scout_is_read_only_and_cheap()
    {
        (OddHarness h, _) = await RunAsync(new OddScenario { NeedsFanOut = false });
        using (h)
        {
            OddLlmCall scout = h.Llm.Of(OddCall.Scout)[0];
            Assert.Equal("MODEL_EXPLORER", scout.Model);
            Assert.Contains("view_file", scout.Tools);
            Assert.Contains("memory_search", scout.Tools);
            Assert.Contains("memory_context", scout.Tools);
            Assert.DoesNotContain(scout.Tools, t => WriteTools.Contains(t) || t is "run_command" or "memory_save" or "memory_session_summary");
            Assert.Contains("~3 llamadas", scout.System, StringComparison.Ordinal);
        }
    }

    // ── 2. memoria en el flujo ───────────────────────────────────────────────

    [Fact]
    public async Task Recall_runs_first_with_only_memory_tools_and_its_summary_reaches_frame_and_plan()
    {
        const string note = "- decisión previa: los importes negativos se rechazan (docs/odd/pedidos/importes.md)";
        (OddHarness h, IStepResult result) = await RunAsync(new OddScenario { NeedsFanOut = false, MemoryNote = note });
        using (h)
        {
            Assert.Equal("done", (string?)Out(result)["status"]);
            Assert.Equal(0, Position(h, OddCall.Recall));
            Assert.Equal(1, Position(h, OddCall.Authorize));

            OddLlmCall recall = h.Llm.Of(OddCall.Recall)[0];
            Assert.Equal(["memory_context", "memory_search"], recall.Tools.Order());

            Assert.Equal(note, (string?)h.Meta("memory"));
            Assert.Contains(note, h.Llm.Of(OddCall.Frame)[0].User, StringComparison.Ordinal);
            Assert.Contains(note, h.Llm.Of(OddCall.Plan)[0].User, StringComparison.Ordinal);

            // The original request survives the extra step: authorize still got it as its input.
            Assert.Contains(h.Scenario.Message, h.Llm.Of(OddCall.Authorize)[0].User, StringComparison.Ordinal);
            Assert.Equal(h.Scenario.Message, (string?)h.Meta("userMessage"));
        }
    }

    [Fact]
    public async Task Remember_runs_after_close_saves_only_through_memory_tools_and_the_turn_still_ends_with_the_final_report()
    {
        const string save = """{"path":"pedidos/importes/validacion","title":"Validación de importes","content":"## Verificado\n- RED y GREEN observados\n\n## Creído sin probar\n- comportamiento en Windows","type":"decision","topic_key":"pedidos-importes"}""";
        (OddHarness h, IStepResult result) = await RunAsync(new OddScenario
        {
            NeedsFanOut = false,
            ToolCalls = [new ScriptedToolCall(OddCall.Remember, 1, "memory_save", save)]
        });
        using (h)
        {
            JObject json = Out(result);

            // The close step's report is still the turn's output (remember sits between close and finish).
            Assert.Equal("done", (string?)json["status"]);
            Assert.Equal("Risk: none", (string?)json["riskLine"]);
            Assert.Equal(1, Count(h, OddCall.Close));
            Assert.True(Position(h, OddCall.Close) < Position(h, OddCall.Remember));

            // Remember: only the two writing memory tools, and its prompt carries the final report (verified apart from believed).
            IReadOnlyList<OddLlmCall> calls = h.Llm.Of(OddCall.Remember);
            Assert.Equal(2, calls.Count); // the call that saved and the follow-up after the tool result
            Assert.Equal(["memory_save", "memory_session_summary"], calls[0].Tools.Order());
            Assert.Contains("believedNotProven", calls[0].User, StringComparison.Ordinal);
            Assert.Contains("Tarea con RED y GREEN observados", calls[0].User, StringComparison.Ordinal);
            Assert.StartsWith("Guardado", calls[1].ToolResult, StringComparison.Ordinal);

            // The real memory_save wrote the document under <docsRoot>/odd.
            string file = Path.Combine(h.DocsRoot, "odd", "pedidos", "importes", "validacion.md");
            Assert.True(File.Exists(file), file);
            Assert.Contains("Creído sin probar", File.ReadAllText(file), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Recall_calls_the_read_memory_tools_for_real()
    {
        (OddHarness h, IStepResult result) = await RunAsync(new OddScenario
        {
            Intent = "readonly",
            ToolCalls =
            [
                new ScriptedToolCall(OddCall.Recall, 1, "memory_context", "{}"),
                new ScriptedToolCall(OddCall.AnswerReadonly, 1, "memory_search", """{"query":"importes"}""")
            ]
        });
        using (h)
        {
            Assert.Equal("done", (string?)Out(result)["status"]);
            Assert.NotNull(h.Llm.Of(OddCall.Recall)[1].ToolResult);
            Assert.DoesNotContain("not found", h.Llm.Of(OddCall.Recall)[1].ToolResult!, StringComparison.OrdinalIgnoreCase);
            Assert.NotNull(h.Llm.Of(OddCall.AnswerReadonly)[1].ToolResult);
            Assert.DoesNotContain("not found", h.Llm.Of(OddCall.AnswerReadonly)[1].ToolResult!, StringComparison.OrdinalIgnoreCase);
        }
    }

    // ── tools por rol: permisos por estructura ───────────────────────────────

    [Fact]
    public async Task Tools_are_limited_by_role_across_a_whole_run()
    {
        (OddHarness h, IStepResult result) = await RunAsync(new OddScenario { Size = "large", Risk = "high", Tasks = 2, NeedsFanOut = true });
        using (h)
        {
            Assert.Equal("done", (string?)Out(result)["status"]);

            foreach (OddLlmCall call in h.Llm.Calls)
            {
                switch (call.Kind)
                {
                    // No tools at all: they judge what they are given.
                    case OddCall.Authorize:
                    case OddCall.Frame:
                    case OddCall.Plan:
                    case OddCall.Close:
                        Assert.Empty(call.Tools);
                        break;
                    case OddCall.Recall:
                        Assert.Equal(["memory_context", "memory_search"], call.Tools.Order());
                        break;
                    // Read-only roles: never a write tool, never run_command, never a memory write.
                    case OddCall.Scout:
                    case OddCall.AnswerReadonly:
                    case OddCall.ExploreDocs:
                    case OddCall.ExploreCode:
                    case OddCall.ExploreTests:
                    case OddCall.Verifier:
                        Assert.DoesNotContain(call.Tools, t => WriteTools.Contains(t) || t is "run_command" or "memory_save" or "memory_session_summary");
                        break;
                    case OddCall.CoderRed:
                    case OddCall.CoderGreen:
                        Assert.Contains("run_command", call.Tools);
                        Assert.DoesNotContain(call.Tools, t => t.StartsWith("memory_", StringComparison.Ordinal));
                        break;
                    case OddCall.CreateDoc:
                    case OddCall.SyncDoc:
                        Assert.DoesNotContain(call.Tools, t => t is "run_command" || t.StartsWith("memory_", StringComparison.Ordinal));
                        break;
                    case OddCall.Remember:
                        Assert.Equal(["memory_save", "memory_session_summary"], call.Tools.Order());
                        break;
                }
            }

            // The verifier in particular: neither memory nor commands, only reading.
            Assert.All(h.Llm.Of(OddCall.Verifier), c => Assert.DoesNotContain(c.Tools, t => t.StartsWith("memory_", StringComparison.Ordinal) || t == "run_command"));
        }
    }

    // ── 3. permiso pendiente ─────────────────────────────────────────────────

    [Fact]
    public async Task A_command_outside_the_allow_list_ends_the_turn_with_awaiting_permission_and_nothing_else_runs()
    {
        (OddHarness h, IStepResult result) = await RunAsync(new OddScenario
        {
            NeedsFanOut = false,
            ToolCalls = [new ScriptedToolCall(OddCall.CoderRed, 1, "run_command", AskNode)]
        });
        using (h)
        {
            JObject json = Out(result);

            Assert.Equal("awaiting_permission", (string?)json["status"]);
            Assert.Equal("cargo", (string?)json["command"]);
            Assert.Equal(["--version"], Strings(json["args"]));
            Assert.Equal("ver la versión de cargo", (string?)json["reason"]);
            Assert.Contains("cargo --version", (string?)json["response"], StringComparison.Ordinal);
            Assert.False((bool)json["proceed"]!);

            // The host sees the same request through the library API.
            PermissionRequest? request = OddPermissions.GetRequest(h.Context);
            Assert.NotNull(request);
            Assert.Equal("cargo", request.Command);

            // The tool loop ended with the request: no follow-up call, and no step after the writer ran.
            Assert.Single(h.Llm.Of(OddCall.CoderRed));
            Assert.Equal(0, Count(h, OddCall.CoderGreen));
            Assert.Equal(0, Count(h, OddCall.Close));
            Assert.Equal(0, Count(h, OddCall.Remember));
            Assert.Equal(0, Count(h, OddCall.Verifier));
            Assert.Empty(h.FakeCalls());
            Assert.Empty(Strings(h.Meta("done")));
            Assert.Empty((JArray)h.Meta("evidence")!);
            Assert.True(h.Meta("awaitingPermission") is { Type: JTokenType.Object });
        }
    }

    [Fact]
    public async Task A_permission_asked_while_implementing_stops_before_GREEN_and_the_regression()
    {
        (OddHarness h, IStepResult result) = await RunAsync(new OddScenario
        {
            NeedsFanOut = false,
            ToolCalls = [new ScriptedToolCall(OddCall.CoderGreen, 1, "run_command", AskNode)]
        });
        using (h)
        {
            JObject json = Out(result);

            Assert.Equal("awaiting_permission", (string?)json["status"]);
            Assert.Equal("cargo", (string?)json["command"]);

            // RED was observed (before the request) and nothing after it ran: no GREEN, no regression, nothing marked done.
            Assert.Equal(["test --filter FullyQualifiedName~Tarea1 --nologo"], Dotnet(h).Select(c => c.Args));
            Assert.Empty(Strings(h.Meta("done")));
            Assert.Equal(0, Count(h, OddCall.Close));
        }
    }

    [Fact]
    public async Task A_permission_asked_by_one_lane_of_a_batch_stops_the_batch_without_regression_or_marking_tasks()
    {
        (OddHarness h, IStepResult result) = await RunAsync(new OddScenario
        {
            Size = "large",
            Risk = "high",
            Tasks = 2,
            NeedsFanOut = false,
            ToolCalls = [new ScriptedToolCall(OddCall.CoderRed, 1, "run_command", AskNode)]
        });
        using (h)
        {
            JObject json = Out(result);

            Assert.Equal("awaiting_permission", (string?)json["status"]);
            Assert.DoesNotContain(Dotnet(h), c => c.Args == "test --nologo");
            Assert.Empty(Strings(h.Meta("done")));
            Assert.Equal(0, Count(h, OddCall.Verifier));
            Assert.Equal(0, Count(h, OddCall.SyncDoc));
            Assert.Equal(0, Count(h, OddCall.Close));
            Assert.DoesNotContain(h.FakeCalls(), c => c.Tool == "git");
            Assert.Equal(1, (int)h.Meta("iteration")!);
        }
    }

    // ── el camino de vuelta: Grant / Deny y un mensaje nuevo ─────────────────

    [Fact]
    public async Task After_Grant_the_granted_message_re_enters_the_work_with_the_same_plan_and_the_command_now_runs()
    {
        (OddHarness h, IStepResult first) = await RunAsync(new OddScenario
        {
            NeedsFanOut = false,
            ToolCalls =
            [
                new ScriptedToolCall(OddCall.CoderRed, 1, "run_command", AskNode),

                // The retry asks for a command that is not on PATH: once it is on the list the tool no longer stops, it tries to run it.
                new ScriptedToolCall(OddCall.CoderRed, 2, "run_command", """{"command":"odd-granted-fake","args":[]}""")
            ]
        });
        using (h)
        {
            Assert.Equal("awaiting_permission", (string?)Out(first)["status"]);
            int authorizeBefore = Count(h, OddCall.Authorize);

            // What the host does: grant, open the next turn (a new context that carries the workflow's keys) and send the standard message.
            Assert.True(h.Runtime.Permissions.Grant("odd-granted-fake"));
            h.NextTurn();
            JObject json = Out(await h.RunAsync(new JObject { ["message"] = OddPermissions.GrantedMessage("odd-granted-fake") }).WaitAsync(TimeSpan.FromMinutes(3)));

            Assert.Equal("done", (string?)json["status"]);

            // Not a new request: the plan, the original message and the exploration are kept; nothing was classified or planned again.
            Assert.Equal(authorizeBefore, Count(h, OddCall.Authorize));
            Assert.Equal(1, Count(h, OddCall.Recall));
            Assert.Equal(1, Count(h, OddCall.Scout));
            Assert.Equal(1, Count(h, OddCall.Plan));
            Assert.Equal(h.Scenario.Message, (string?)h.Meta("userMessage"));
            Assert.True(h.Meta("awaitingPermission") is null or { Type: JTokenType.Null });

            // The writer got the reply in its prompt, and the command was no longer a permission request (it ran, and was not found).
            IReadOnlyList<OddLlmCall> reds = h.Llm.Of(OddCall.CoderRed);
            Assert.Equal(3, reds.Count); // asked and stopped; retry asks again; follow-up after the tool result
            Assert.Contains(OddPermissions.GrantedMessage("odd-granted-fake"), reds[1].User, StringComparison.Ordinal);
            Assert.Contains("no se encuentra en el PATH", reds[2].ToolResult, StringComparison.Ordinal);
            Assert.Null(OddPermissions.GetRequest(h.Context));

            // The task finished normally: RED, GREEN, one regression, done, report and memory.
            Assert.Equal(["T1"], Strings(h.Meta("done")));
            Assert.Equal(3, Dotnet(h).Count);
            Assert.Equal(1, Count(h, OddCall.Close));
            Assert.Equal(1, Count(h, OddCall.Remember));
        }
    }

    [Fact]
    public async Task After_Deny_the_denied_message_re_enters_and_the_agent_cannot_ask_again()
    {
        (OddHarness h, IStepResult first) = await RunAsync(new OddScenario
        {
            NeedsFanOut = false,
            ToolCalls =
            [
                new ScriptedToolCall(OddCall.CoderRed, 1, "run_command", AskNode),
                new ScriptedToolCall(OddCall.CoderRed, 2, "run_command", AskNode)
            ]
        });
        using (h)
        {
            Assert.Equal("awaiting_permission", (string?)Out(first)["status"]);

            h.NextTurn();
            OddPermissions.Deny(h.Context, "cargo");
            JObject json = Out(await h.RunAsync(new JObject { ["message"] = OddPermissions.DeniedMessage("cargo") }).WaitAsync(TimeSpan.FromMinutes(3)));

            Assert.Equal("done", (string?)json["status"]);
            IReadOnlyList<OddLlmCall> reds = h.Llm.Of(OddCall.CoderRed);
            Assert.Contains(OddPermissions.DeniedMessage("cargo"), reds[1].User, StringComparison.Ordinal);
            Assert.Contains("ya denegó", reds[2].ToolResult, StringComparison.Ordinal);
            Assert.Null(OddPermissions.GetRequest(h.Context));
            Assert.Equal(["T1"], Strings(h.Meta("done")));
        }
    }

    [Fact]
    public async Task A_turn_after_a_closed_permission_is_a_new_request_again()
    {
        (OddHarness h, IStepResult first) = await RunAsync(new OddScenario
        {
            NeedsFanOut = false,
            ToolCalls = [new ScriptedToolCall(OddCall.CoderRed, 1, "run_command", AskNode)]
        });
        using (h)
        {
            Assert.Equal("awaiting_permission", (string?)Out(first)["status"]);
            h.NextTurn();
            Assert.Equal("done", (string?)Out(await h.RunAsync(new JObject { ["message"] = OddPermissions.DeniedMessage("cargo") }).WaitAsync(TimeSpan.FromMinutes(3)))["status"]);

            // The next message is not a reply to a permission: the wait mark was consumed, so the flow classifies it as a new request.
            int authorize = Count(h, OddCall.Authorize);
            h.NextTurn();
            JObject json = Out(await h.RunAsync(new JObject { ["message"] = "otra cosa distinta" }).WaitAsync(TimeSpan.FromMinutes(3)));
            Assert.Equal("done", (string?)json["status"]);
            Assert.Equal(authorize + 1, Count(h, OddCall.Authorize));
            Assert.Equal("otra cosa distinta", (string?)h.Meta("userMessage"));
        }
    }

    // ── 4. finish siempre lleva status ───────────────────────────────────────

    [Theory]
    [InlineData("readonly", "done")]
    [InlineData("ambiguous", "awaiting_user")]
    [InlineData("change", "done")]
    public async Task Finish_always_carries_a_status(string intent, string expected)
    {
        (OddHarness h, IStepResult result) = await RunAsync(new OddScenario { Intent = intent, NeedsFanOut = false });
        using (h)
        {
            JObject json = Out(result);
            Assert.Equal(expected, (string?)json["status"]);
            Assert.Null(json["command"]);
        }
    }
}
