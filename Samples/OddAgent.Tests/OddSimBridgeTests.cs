using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Conversation.Context;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using OddAgent.Sim;

namespace OddAgent.Tests;

/// <summary>
/// The file bridge of <c>OddAgent.Sim</c> end to end: the real engine (YAML flow, scripts, real <c>ExecStep</c> over the fake dotnet/git, SwitchSteps, loops,
/// real file and memory tools) with a model that lives in the other side of <c>requests/</c> and <c>responses/</c>. A responder THREAD of the test plays the
/// agent: it reads each <c>req-NNNN.json</c>, rebuilds the call and answers with what <see cref="ScriptedOddLlm"/> says for it.
/// One collection: the fake tools are found through PATH, which is process-wide.
/// </summary>
[Collection("OddFakePath")]
public sealed class OddSimBridgeTests
{
    private static OddScenario ReadThenChange() => new() { Intent = "readonly", FollowUpIntent = "change", NeedsFanOut = false };

    private sealed record SimOutcome(int Exit, string Output, string Error, string Bridge, BridgeResponder Responder, ScriptedOddLlm Brain);

    /// <summary>Runs the simulator over a harness (fake tools on PATH, repository) with a responder thread.</summary>
    private static async Task<SimOutcome> RunSimAsync(
        OddHarness h, string[] messages, Func<ResponderCall, string?>? answerWith = null, Func<int, bool>? silentFor = null,
        TimeSpan? timeout = null, params string[] extra)
    {
        string bridge = Path.Combine(h.Root, "bridge");
        string docs = Path.Combine(h.Root, "sim-docs");
        string state = Path.Combine(h.Root, "sim-state");
        ScriptedOddLlm brain = new(h.Scenario, docs);
        using BridgeResponder responder = new(bridge, brain, answerWith, silentFor);

        List<string> args = ["--repo", h.RepoRoot, "--bridge", bridge, "--docs", docs, "--state", state];
        foreach (string message in messages)
        {
            args.AddRange(["--message", message]);
        }

        args.AddRange(extra);
        StringWriter output = new();
        StringWriter error = new();
        using CancellationTokenSource cancel = new(TimeSpan.FromMinutes(4));
        responder.Start();
        int exit = await SimProgram.RunAsync(args, output, error, harden: false, new SimHooks(timeout ?? TimeSpan.FromMinutes(2), TimeSpan.FromMilliseconds(20)), cancel.Token);
        responder.Stop();
        if (responder.Fault is not null)
        {
            // Without this the run only reports that a response never came, two minutes later.
            throw new InvalidOperationException("The test responder stopped answering: " + responder.Fault.Message, responder.Fault);
        }

        return new SimOutcome(exit, output.ToString(), error.ToString(), bridge, responder, brain);
    }

    private static JObject ReadJson(string path) => JObject.Parse(File.ReadAllText(path));

    private static string Req(string bridge, int number) => Path.Combine(bridge, "requests", BridgePaths.RequestId(number) + ".json");

    [Fact]
    public async Task A_readonly_turn_and_a_small_change_run_end_to_end_through_the_bridge()
    {
        using OddHarness h = new(ReadThenChange() with
        {
            // The coder asks for a real tool first: the engine runs it and calls the model again with its result (a second request of the same step).
            ToolCalls = [new ScriptedToolCall(OddCall.CoderRed, 1, "list_dir", """{"DirectoryPath":"."}""")]
        });

        SimOutcome run = await RunSimAsync(h, ["¿Qué hace IsPalindrome?", h.Scenario.Message]);

        Assert.True(run.Exit == 0, run.Output + run.Error);

        // Both turns ended and the summaries say so.
        JObject status = ReadJson(Path.Combine(run.Bridge, "status.json"));
        Assert.Equal("finished", (string?)status["state"]);
        Assert.Equal(JTokenType.Null, status["currentRequest"]!.Type);
        Assert.Equal(2, (int)status["turn"]!);
        Assert.Equal(2, ((JArray)status["result"]!["turns"]!).Count);
        JObject turn1 = ReadJson(Path.Combine(run.Bridge, "turns", "turn-1.json"));
        JObject turn2 = ReadJson(Path.Combine(run.Bridge, "turns", "turn-2.json"));
        Assert.Equal("done", (string?)turn1["status"]);
        Assert.Equal(OddScenario.ReadonlyAnswer, (string?)turn1["response"]);
        Assert.Equal("done", (string?)turn2["status"]);
        Assert.NotNull(turn2["finalReport"]);
        Assert.Equal(0m, (decimal)turn2["costUsd"]!);

        // Every model call of the engine has its request (json and md), in order, and the agent always found the status that said so.
        int calls = run.Brain.Calls.Count;
        Assert.True(calls > 10, "the flow should have made a dozen model calls, made " + calls);
        for (int n = 1; n <= calls; n++)
        {
            Assert.True(File.Exists(Req(run.Bridge, n)), $"req-{n:0000}.json is missing");
            Assert.True(File.Exists(Path.Combine(run.Bridge, "requests", BridgePaths.RequestId(n) + ".md")));
        }

        Assert.False(File.Exists(Req(run.Bridge, calls + 1)));
        Assert.Empty(run.Responder.StatusViolations);

        // What a model would receive: step, role, rendered prompts, tools and schema.
        JObject authorize = run.Responder.Requests.First(r => (string?)r["step"]!["name"] == "authorize");
        Assert.Equal("Triage", (string?)authorize["role"]);
        Assert.Equal("MODEL_TRIAGE", (string?)authorize["model"]);
        Assert.Contains("authorize", (string)authorize["step"]!["path"]!, StringComparison.Ordinal);
        Assert.Contains("clasificador de autorización", (string)authorize["systemPrompt"]!, StringComparison.Ordinal);
        Assert.DoesNotContain("{{", (string)authorize["prompt"]!, StringComparison.Ordinal);
        Assert.NotNull(authorize["outputSchema"]);
        Assert.Contains("isNewRequest", authorize["outputSchema"]!.ToString(), StringComparison.Ordinal);
        Assert.Empty((JArray)authorize["tools"]!);

        JObject answer = run.Responder.Requests.First(r => (string?)r["step"]!["name"] == "answer_readonly");
        string[] readonlyTools = [.. ((JArray)answer["tools"]!).Select(t => (string)t["name"]!)];
        Assert.Contains("view_file", readonlyTools);
        Assert.DoesNotContain("write_to_file", readonlyTools);
        Assert.NotNull(((JArray)answer["tools"]!)[0]["parameters"]);

        // The tool call of the coder: the engine executed list_dir and the next request carries its result as a tool message.
        JObject[] red = [.. run.Responder.Requests.Where(r => (string?)r["step"]!["name"] == "test_a" && (string?)r["role"] == "Coder")];
        Assert.True(red.Length >= 2, "the tool call should have produced a follow-up request");
        Assert.Equal("tool", (string?)red[1]["lastMessageRole"]);
        JArray followUp = (JArray)red[1]["messages"]!;
        Assert.Contains(followUp, m => (string?)m["role"] == "assistant" && m["toolCalls"] is JArray { Count: > 0 });
        Assert.Contains(followUp, m => (string?)m["role"] == "tool" && ((string?)m["content"] ?? "").Length > 0);

        // The real ExecStep ran the (fake) dotnet for RED, GREEN and the regression, and the trace says what the deterministic steps saw.
        Assert.Contains(h.FakeCalls(), c => c.Tool == "dotnet" && c.Args.Contains("Tarea1 ", StringComparison.Ordinal));
        Assert.Contains(h.FakeCalls(), c => c.Tool == "dotnet" && c.Args == "test --nologo");
        JObject[] trace = [.. File.ReadAllLines(Path.Combine(run.Bridge, "trace.jsonl")).Where(l => l.Length > 0).Select(JObject.Parse)];
        Assert.Equal(calls, trace.Count(t => (string?)t["type"] == "request"));
        Assert.Equal(calls, trace.Count(t => (string?)t["type"] == "response"));
        Assert.Contains(trace, t => (string?)t["type"] == "step" && (string?)t["name"] == "check_red_a" && (bool)t["ok"]!);
        Assert.Contains(trace, t => (string?)t["type"] == "step" && (string?)t["name"] == "red_a" && ((string?)t["output"] ?? "").Contains("Failed", StringComparison.Ordinal));
        Assert.Contains(trace, t => (string?)t["type"] == "step" && (string?)t["name"] == "by_intent");
        Assert.Contains(trace, t => (string?)t["type"] == "turn-end" && (int)t["turn"]! == 2);
    }

    [Fact]
    public async Task An_output_that_breaks_the_schema_is_warned_and_the_engine_asks_again_with_its_own_feedback()
    {
        using OddHarness h = new(new OddScenario { Intent = "readonly", NeedsFanOut = false });
        bool broken = false;

        SimOutcome run = await RunSimAsync(h, [h.Scenario.Message], call =>
        {
            if (call.Step == "authorize" && !broken)
            {
                broken = true;
                return """{ "content": "{\"intent\":\"bogus\"}", "note": "respuesta rota a proposito" }""";
            }

            return null;
        });

        Assert.True(run.Exit == 0, run.Output + run.Error);
        JObject[] authorizes = [.. run.Responder.Requests.Where(r => (string?)r["step"]!["name"] == "authorize")];
        Assert.Equal(2, authorizes.Length);

        // The bridge left an early warning for the broken one...
        int first = (int)authorizes[0]["number"]!;
        string warning = Path.Combine(run.Bridge, "requests", BridgePaths.RequestId(first) + ".error.md");
        Assert.True(File.Exists(warning));
        string text = File.ReadAllText(warning);
        Assert.Contains("schema", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("isNewRequest", text, StringComparison.Ordinal);

        // ...and the framework (not the bridge) opened the retry: a new request whose messages now hold the rejected answer and the engine's error text.
        JObject retry = authorizes[1];
        Assert.Equal(BridgePaths.RequestId(first), (string?)retry["retryOf"]);
        JArray messages = (JArray)retry["messages"]!;
        Assert.True(messages.Count > ((JArray)authorizes[0]["messages"]!).Count);
        Assert.Equal("user", (string?)messages.Last()["role"]);
        Assert.Contains("bogus", string.Join("\n", messages.Select(m => (string?)m["content"])), StringComparison.Ordinal);
        Assert.Contains(File.ReadAllLines(Path.Combine(run.Bridge, "trace.jsonl")), l => l.Contains("\"schema-invalid\"", StringComparison.Ordinal));
        Assert.Equal("done", (string?)ReadJson(Path.Combine(run.Bridge, "turns", "turn-1.json"))["status"]);
    }

    [Fact]
    public async Task A_response_the_bridge_cannot_use_is_rejected_with_a_message_and_the_same_request_keeps_waiting()
    {
        using OddHarness h = new(new OddScenario { Intent = "readonly", NeedsFanOut = false });

        SimOutcome run = await RunSimAsync(h, [h.Scenario.Message], call => call.Number == 1
            ? call.Attempt switch
            {
                1 => "esto no es json {{{",
                2 => """{ "content": "", "toolCalls": [ { "name": "no_existe", "arguments": {} } ] }""",
                3 => """{ "note": "ni contenido ni tools" }""",
                _ => null
            }
            : null);

        Assert.True(run.Exit == 0, run.Output + run.Error);
        string responses = Path.Combine(run.Bridge, "responses");
        Assert.True(File.Exists(Path.Combine(responses, "res-0001.rejected-1.json")));
        Assert.True(File.Exists(Path.Combine(responses, "res-0001.rejected-2.json")));
        Assert.True(File.Exists(Path.Combine(responses, "res-0001.rejected-3.json")));
        Assert.True(File.Exists(Path.Combine(responses, "res-0001.json")));
        string error = File.ReadAllText(Path.Combine(run.Bridge, "requests", "req-0001.error.md"));
        Assert.Contains("SIGUE esperando", error, StringComparison.Ordinal);
        JObject[] trace = [.. File.ReadAllLines(Path.Combine(run.Bridge, "trace.jsonl")).Where(l => l.Length > 0).Select(JObject.Parse)];
        string[] problems = [.. trace.Where(t => (string?)t["type"] == "rejected").Select(t => (string)t["problem"]!)];
        Assert.Equal(3, problems.Length);
        Assert.Contains("no es JSON", problems[0], StringComparison.Ordinal);
        Assert.Contains("no_existe", problems[1], StringComparison.Ordinal);
        Assert.Contains("memory_context", problems[1], StringComparison.Ordinal);
        Assert.Contains("ni 'content' ni 'toolCalls'", problems[2], StringComparison.Ordinal);

        // No second request was opened for it: the rejected ones are not model calls of the engine.
        Assert.Equal(run.Brain.Calls.Count, run.Responder.Requests.Count);
        Assert.Equal("done", (string?)ReadJson(Path.Combine(run.Bridge, "turns", "turn-1.json"))["status"]);
    }

    [Fact]
    public async Task A_request_nobody_answers_fails_the_turn_with_a_clear_message_when_the_wait_runs_out()
    {
        using OddHarness h = new(new OddScenario { Intent = "readonly", NeedsFanOut = false });

        SimOutcome run = await RunSimAsync(h, [h.Scenario.Message], silentFor: number => number == 1, timeout: TimeSpan.FromMilliseconds(600));

        Assert.Equal(3, run.Exit);
        JObject status = ReadJson(Path.Combine(run.Bridge, "status.json"));
        Assert.Equal("failed", (string?)status["state"]);
        Assert.Equal(JTokenType.Null, status["currentRequest"]!.Type);
        Assert.Equal("failed", (string?)ReadJson(Path.Combine(run.Bridge, "turns", "turn-1.json"))["status"]);
        string failure = File.ReadAllLines(Path.Combine(run.Bridge, "trace.jsonl")).First(l => l.Contains("\"bridge-failure\"", StringComparison.Ordinal));
        Assert.Contains("Caduco la espera de req-0001", failure, StringComparison.Ordinal);
        Assert.Contains("res-0001.json", failure, StringComparison.Ordinal);
        Assert.Equal(1, run.Responder.Requests.Count(r => (string?)r["step"]!["name"] == "recall"));
    }

    [Fact]
    public async Task The_abort_file_stops_the_waiting_call_at_once()
    {
        using OddHarness h = new(new OddScenario { Intent = "readonly", NeedsFanOut = false });
        string bridge = Path.Combine(h.Root, "bridge");

        // Nobody answers; the "agent" puts the ABORT file as soon as the first request appears.
        Task abort = Task.Run(async () =>
        {
            for (int i = 0; i < 12_000 && !File.Exists(Path.Combine(bridge, "requests", "req-0001.json")); i++)
            {
                await Task.Delay(10);
            }

            File.WriteAllText(Path.Combine(bridge, "ABORT"), "");
        });

        SimOutcome run = await RunSimAsync(h, [h.Scenario.Message], silentFor: _ => true);
        await abort;

        Assert.Equal(3, run.Exit);
        Assert.Contains(File.ReadAllLines(Path.Combine(run.Bridge, "trace.jsonl")), l => l.Contains("se aborto", StringComparison.Ordinal));
        Assert.Equal("failed", (string?)ReadJson(Path.Combine(run.Bridge, "status.json"))["state"]);
    }

    [Fact]
    public async Task A_permission_the_agent_asks_for_is_denied_unless_it_is_granted_with_grant()
    {
        OddScenario scenario = new()
        {
            NeedsFanOut = false,
            ToolCalls = [new ScriptedToolCall(OddCall.CoderRed, 1, "run_command", """{"command":"cargo","args":["--version"],"reason":"ver la versión de cargo"}""")]
        };
        using OddHarness h = new(scenario);

        SimOutcome run = await RunSimAsync(h, [scenario.Message]);

        Assert.True(run.Exit == 0, run.Output + run.Error);
        JObject turn = ReadJson(Path.Combine(run.Bridge, "turns", "turn-1.json"));
        JArray decisions = (JArray)turn["permissionDecisions"]!;
        Assert.Single(decisions);
        Assert.Equal("cargo", (string?)decisions[0]["command"]);
        Assert.False((bool)decisions[0]["granted"]!);
        Assert.Contains("--grant", (string)decisions[0]["why"]!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_status_file_is_written_atomically()
    {
        // The file the agent polls is atomic: a reader never sees a half written status.
        string dir = Path.Combine(Path.GetTempPath(), "odd-sim-atomic-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        using CancellationTokenSource stop = new();
        Task reader = Task.CompletedTask;
        try
        {
            string path = Path.Combine(dir, "status.json");
            int torn = 0;
            reader = Task.Run(() =>
            {
                while (!stop.IsCancellationRequested)
                {
                    try
                    {
                        if (File.Exists(path))
                        {
                            JObject.Parse(File.ReadAllText(path));
                        }
                    }
                    catch (IOException)
                    {
                        // The writer holds it for a moment: not a torn read.
                    }
                    catch (JsonException)
                    {
                        Interlocked.Increment(ref torn);
                    }

                    // A poller, like the agent: it lets go of the file between reads. Windows cannot rename over an open file, so a
                    // reader that never lets go starves the writer (AtomicFile gives up after about a second of refusals), which is
                    // what made this test fail under the load of the full suite.
                    Thread.Sleep(1);
                }
            });

            string big = new('x', 200_000);
            for (int i = 0; i < 200; i++)
            {
                AtomicFile.Write(path, new JObject { ["i"] = i, ["pad"] = big }.ToString());
            }

            await stop.CancelAsync();
            await reader;
            Assert.Equal(0, torn);
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
        }
        finally
        {
            // Whatever failed above, the reader stops before the folder is removed: a reader left spinning kept the file open (the
            // delete failed and hid the first error) and burned a core for the rest of the run.
            await stop.CancelAsync();
            await reader;
            Directory.Delete(dir, recursive: true);
        }
    }
}

/// <summary>Command line of the simulator: what must not run, does not create anything.</summary>
public sealed class AtomicFileTests
{
    [Fact]
    public void Giving_up_on_a_target_held_open_leaves_no_temporary_file()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // Elsewhere a rename over an open file succeeds, so the write never gives up.
        }

        string dir = Path.Combine(Path.GetTempPath(), "odd-atomic-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            string path = Path.Combine(dir, "state.json");
            File.WriteAllText(path, "{}");
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Assert.ThrowsAny<Exception>(() => AtomicFile.Write(path, "{\"a\":1}"));
            }

            Assert.Equal("{}", File.ReadAllText(path));
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}

public sealed class OddSimArgsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "odd-sim-args-" + Guid.NewGuid().ToString("N")[..8]);

    public OddSimArgsTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "repo"));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Repo => Path.Combine(_root, "repo");

    private string[] Valid(params string[] more) =>
        ["--repo", Repo, "--bridge", Path.Combine(_root, "bridge"), "--docs", Path.Combine(_root, "docs"), "--state", Path.Combine(_root, "state"), "--message", "hola", .. more];

    private async Task<(int Exit, string Output, string Error)> RunAsync(params string[] args)
    {
        StringWriter output = new();
        StringWriter error = new();
        int exit = await SimProgram.RunAsync(args, output, error, harden: false, hooks: null, CancellationToken.None);
        return (exit, output.ToString(), error.ToString());
    }

    private void AssertNothingCreated()
    {
        Assert.Equal(["repo"], Directory.GetFileSystemEntries(_root).Select(Path.GetFileName));
        Assert.Empty(Directory.GetFileSystemEntries(Repo));
    }

    [Fact]
    public async Task Help_exits_with_2_prints_the_usage_and_creates_nothing()
    {
        foreach (string[] args in new[] { new[] { "--help" }, ["-h"], ["/?"], [.. Valid(), "--help"], ["--help", .. Valid()] })
        {
            (int exit, string output, string error) = await RunAsync(args);
            Assert.Equal(2, exit);
            Assert.Contains("OddAgent.Sim", error, StringComparison.Ordinal);
            Assert.Equal("", output);
            AssertNothingCreated();
        }
    }

    [Theory]
    [InlineData("--bogus")]
    [InlineData("posicional")]
    [InlineData("--bridge")]
    [InlineData("--timeout-min=0")]
    [InlineData("--timeout-min=abc")]
    [InlineData("--grant=powershell")]
    public async Task An_unknown_or_incomplete_argument_exits_with_2_and_creates_nothing(string extra)
    {
        (int exit, string output, string error) = await RunAsync([.. Valid(), extra]);

        Assert.Equal(2, exit);
        Assert.Equal("", output);
        Assert.Contains("Uso:", error, StringComparison.Ordinal);
        AssertNothingCreated();
    }

    [Theory]
    [InlineData("--repo")]
    [InlineData("--bridge")]
    [InlineData("--docs")]
    [InlineData("--state")]
    [InlineData("--message")]
    public async Task A_missing_required_option_exits_with_2_and_names_it(string option)
    {
        List<string> args = [.. Valid()];
        int at = args.IndexOf(option);
        args.RemoveRange(at, 2);

        (int exit, _, string error) = await RunAsync([.. args]);

        Assert.Equal(2, exit);
        Assert.Contains(option, error, StringComparison.Ordinal);
        AssertNothingCreated();
    }

    [Fact]
    public async Task The_framework_repository_is_rejected_whatever_the_way_it_is_named()
    {
        // By the marker file in the root...
        File.WriteAllText(Path.Combine(Repo, "AITaskAgent.slnx"), "<Solution />");
        (int exit, _, string error) = await RunAsync(Valid());
        Assert.Equal(2, exit);
        Assert.Contains("AITaskAgent.slnx", error, StringComparison.Ordinal);

        // ...and by the location, with the real checkout (or any path under it).
        string framework = Path.Combine(SimArgs.FrameworkRoot, "Samples");
        (int underExit, _, string underError) = await RunAsync("--repo", framework, "--bridge", Path.Combine(_root, "bridge"), "--docs", Path.Combine(_root, "docs"), "--state", Path.Combine(_root, "state"), "--message", "hola");
        Assert.Equal(2, underExit);
        Assert.True(underError.Contains("framework", StringComparison.OrdinalIgnoreCase) || underError.Contains("existente", StringComparison.Ordinal), underError);
        Assert.False(Directory.Exists(Path.Combine(_root, "bridge")));
        Assert.False(Directory.Exists(Path.Combine(_root, "docs")));
        Assert.False(Directory.Exists(Path.Combine(_root, "state")));
    }

    [Fact]
    public void Folders_inside_the_analysed_repository_and_a_used_bridge_are_rejected()
    {
        SimOptions options = SimArgs.Parse(Valid()).Options!;

        Assert.Null(SimArgs.Validate(options, out _));
        foreach (SimOptions inside in new[]
        {
            options with { Bridge = Path.Combine(Repo, "bridge") },
            options with { Docs = Path.Combine(Repo, "docs") },
            options with { State = Path.Combine(Repo, ".state") }
        })
        {
            Assert.Contains("dentro del repositorio", SimArgs.Validate(inside, out _), StringComparison.Ordinal);
        }

        Assert.Contains("distintas", SimArgs.Validate(options with { Docs = options.Bridge }, out _), StringComparison.Ordinal);

        Directory.CreateDirectory(options.Bridge);
        File.WriteAllText(Path.Combine(options.Bridge, "res-0001.json"), "{}");
        Assert.Contains("no esta vacia", SimArgs.Validate(options, out _), StringComparison.Ordinal);
    }

    [Fact]
    public void The_auto_answer_file_is_a_list_of_texts_or_an_object_with_answers()
    {
        string list = Path.Combine(_root, "a.json");
        string obj = Path.Combine(_root, "b.json");
        string bad = Path.Combine(_root, "c.json");
        File.WriteAllText(list, """["uno","dos"]""");
        File.WriteAllText(obj, """{ "answers": ["tres"] }""");
        File.WriteAllText(bad, """{ "answers": [1] }""");
        SimOptions options = SimArgs.Parse(Valid()).Options!;

        Assert.Null(SimArgs.Validate(options with { AutoAnswerFile = list }, out IReadOnlyList<string> first));
        Assert.Equal(["uno", "dos"], first);
        Assert.Null(SimArgs.Validate(options with { AutoAnswerFile = obj }, out IReadOnlyList<string> second));
        Assert.Equal(["tres"], second);
        Assert.Contains("--auto-answer", SimArgs.Validate(options with { AutoAnswerFile = bad }, out _), StringComparison.Ordinal);
        Assert.Contains("--auto-answer", SimArgs.Validate(options with { AutoAnswerFile = Path.Combine(_root, "falta.json") }, out _), StringComparison.Ordinal);
    }

    [Fact]
    public void Several_messages_and_grants_are_collected_in_order()
    {
        SimOptions options = SimArgs.Parse([.. Valid("--message", "segundo", "--grant", "cargo", "--grant=node-tool", "--timeout-min", "7")]).Options!;

        Assert.Equal(["hola", "segundo"], options.Messages);
        Assert.Equal(["cargo", "node-tool"], options.Grants);
        Assert.Equal(7, options.TimeoutMinutes);
    }
}

/// <summary>What the responder knows about the request it is answering.</summary>
/// <param name="Number">Ordinal of the request.</param>
/// <param name="Attempt">1 for the first answer to this request; 2 and up after the bridge rejected the previous one.</param>
/// <param name="Step">Name of the step of the request.</param>
/// <param name="Request">The request as the bridge wrote it.</param>
internal sealed record ResponderCall(int Number, int Attempt, string Step, JObject Request);

/// <summary>
/// The agent of the tests: a thread that polls <c>requests/</c>, rebuilds each call and writes <c>responses/res-NNNN.json</c> with the answer of the
/// <see cref="ScriptedOddLlm"/> (or the text <c>answerWith</c> chooses). After writing it waits a moment: if the bridge moves the file away (it rejected it),
/// the next attempt is written. It also checks, before answering, that <c>status.json</c> says the request is the one waiting.
/// </summary>
internal sealed class BridgeResponder(string bridge, ScriptedOddLlm brain, Func<ResponderCall, string?>? answerWith, Func<int, bool>? silentFor) : IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly List<JObject> _requests = [];
    private Task? _loop;

    public IReadOnlyList<JObject> Requests
    {
        get
        {
            lock (_requests)
            {
                return [.. _requests];
            }
        }
    }

    public List<string> StatusViolations { get; } = [];

    /// <summary>What ended the loop, when it was not <see cref="Stop"/>; the run fails with it instead of waiting for an answer that never comes.</summary>
    public Exception? Fault { get; private set; }

    public void Start() => _loop = Task.Run(LoopAsync);

    public void Stop()
    {
        _stop.Cancel();
        try
        {
            _loop?.Wait(TimeSpan.FromSeconds(10));
        }
        catch (AggregateException)
        {
            // The loop only ends by cancellation.
        }
    }

    public void Dispose()
    {
        Stop();
        _stop.Dispose();
    }

    private async Task LoopAsync()
    {
        HashSet<int> done = [];
        string requests = Path.Combine(bridge, "requests");
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                if (Directory.Exists(requests))
                {
                    foreach (string file in Directory.GetFiles(requests, "req-????.json").Order(StringComparer.Ordinal))
                    {
                        int number = int.Parse(Path.GetFileName(file).AsSpan(4, 4), System.Globalization.CultureInfo.InvariantCulture);
                        if (done.Add(number))
                        {
                            JObject request = JObject.Parse(Shared(() => File.ReadAllText(file)));
                            lock (_requests)
                            {
                                _requests.Add(request);
                            }

                            if (silentFor?.Invoke(number) != true)
                            {
                                await AnswerAsync(number, request);
                            }
                        }
                    }
                }

                await Task.Delay(10, _stop.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception e)
            {
                Fault = e;
                return;
            }
        }
    }

    /// <summary>
    /// Runs a file operation that can meet the simulator on the same file: it replaces <c>status.json</c> and reads the responses
    /// while this agent works on them, and Windows answers a sharing violation or access denied for that instant. A polling agent
    /// tries again; anything that lasts past two seconds is thrown.
    /// </summary>
    private static T Shared<T>(Func<T> io)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return io();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < 200)
            {
                Thread.Sleep(10);
            }
        }
    }

    private async Task AnswerAsync(int number, JObject request)
    {
        string statusFile = Path.Combine(bridge, "status.json");
        JObject status = JObject.Parse(Shared(() => File.ReadAllText(statusFile)));
        if ((string?)status["state"] != "waiting" || (string?)status["currentRequest"] != BridgePaths.RequestId(number))
        {
            StatusViolations.Add($"{BridgePaths.RequestId(number)}: status.json said {status["state"]} / {status["currentRequest"]}");
        }

        string step = (string?)request["step"]!["name"] ?? "";
        string response = Path.Combine(bridge, "responses", BridgePaths.ResponseId(number) + ".json");
        string? brainAnswer = null;
        for (int attempt = 1; ; attempt++)
        {
            string? text = answerWith?.Invoke(new ResponderCall(number, attempt, step, request));
            if (text is null)
            {
                brainAnswer ??= await BrainAnswerAsync(request);
                text = brainAnswer;
            }

            AtomicFile.Write(response, text);

            // A file that is not JSON looks half written to the bridge for two seconds: age it so the test does not wait.
            _ = Shared(() =>
            {
                File.SetLastWriteTimeUtc(response, DateTime.UtcNow.AddMinutes(-1));
                return 0;
            });

            // Accepted responses stay; a rejected one is moved away by the bridge within a poll or two.
            bool rejected = false;
            for (int i = 0; i < 40 && !_stop.IsCancellationRequested; i++)
            {
                await Task.Delay(25, _stop.Token);
                if (!File.Exists(response))
                {
                    rejected = true;
                    break;
                }
            }

            if (!rejected)
            {
                return;
            }
        }
    }

    private async Task<string> BrainAnswerAsync(JObject request)
    {
        ConversationContext conversation = new();
        foreach (JToken m in (JArray)request["messages"]!)
        {
            conversation.History.AddMessage(new Message
            {
                Role = (string)m["role"]!,
                Content = (string?)m["content"],
                Name = (string?)m["name"],
                ToolCallId = (string?)m["toolCallId"],
                ToolCalls = m["toolCalls"] is JArray calls
                    ? [.. calls.Select(c => new ToolCall { Id = (string)c["id"]!, Name = (string)c["name"]!, Arguments = c["arguments"]!.Type == JTokenType.String ? (string)c["arguments"]! : c["arguments"]!.ToString(Formatting.None) })]
                    : null
            });
        }

        LlmRequest rebuilt = new()
        {
            Conversation = conversation,
            Model = (string)request["model"]!,
            SystemPrompt = (string?)request["systemPrompt"],
            Tools = [.. ((JArray)request["tools"]!).Select(t => new ToolDefinition { Name = (string)t["name"]!, Description = (string)t["description"]!, ParametersJsonSchema = t["parameters"]!.ToString(Formatting.None) })]
        };

        LlmResult result = await brain.InvokeAsync(rebuilt);
        JObject answer = new() { ["content"] = result.Content, ["note"] = "respondedor de test" };
        if (result.ToolCalls is { Count: > 0 } toolCalls)
        {
            answer["toolCalls"] = new JArray(toolCalls.Select(c => new JObject { ["name"] = c.Name, ["arguments"] = JToken.Parse(c.Arguments) }));
        }

        return answer.ToString(Formatting.Indented);
    }
}
