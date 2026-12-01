using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Execution;
using WorkflowDesigner.Core.Validation;

namespace WorkflowDesigner.Core.Tests;

/// <summary>Real runs: ScriptStep (JavaScript in its worker process) and LlmStep against the LLM double. No real LLM.</summary>
public sealed class RunTests
{
    private const string InvoiceYaml = """
        name: invoice-totals
        steps:
          - id: prepare
            type: GroupStep
            steps:
              - id: totals
                type: ScriptStep
                script: |
                  log("computing " + input.lines.length + " lines");
                  const subtotal = input.lines.reduce((s, l) => s + l.qty * l.unitPrice, 0);
                  return { customer: input.customer, subtotal, total: subtotal * (1 + input.taxRate) };
              - id: label
                type: ScriptStep
                script: |
                  return Object.assign({}, input, { size: input.total >= 100 ? "large" : "small" });
          - id: finish
            type: ScriptStep
            dependsOn: [prepare]
            script: |
              return { summary: input.customer + ": " + input.size };
        """;

    private static readonly JsonNode InvoiceInput = JsonNode.Parse("""{ "customer": "Ñandú", "taxRate": 0.21, "lines": [ { "qty": 2, "unitPrice": 30 }, { "qty": 1, "unitPrice": 40 } ] }""")!;

    private static async Task<List<RunEventDto>> ReadAllAsync(RunEventLog log)
    {
        (IReadOnlyList<RunEventDto> replay, RunEventReader live) = log.Subscribe(0);
        List<RunEventDto> events = [.. replay];
        using (live)
        {
            await foreach (RunEventDto evt in live.Reader.ReadAllAsync())
            {
                events.Add(evt);
            }
        }

        return events;
    }

    [Fact]
    public async Task A_script_workflow_runs_with_ordered_events_and_replay()
    {
        await using TestWorkspace ws = new(packageName: "invoice");
        ws.Store.SaveWorkflow(InvoiceYaml);

        string runId = await ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id, Input = InvoiceInput });
        RunEventLog log = ws.Runs.GetEvents(runId)!;
        Task<List<RunEventDto>> live = ReadAllAsync(log);
        RunInfo info = await ws.Runs.WaitAsync(runId).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(RunStatuses.Completed, info.Status);
        Assert.Equal("invoice", info.Workflow);
        Assert.Equal("Ñandú: large", info.Result!["summary"]!.GetValue<string>());
        Assert.NotNull(info.FinishedAt);

        List<RunEventDto> events = await live.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(Enumerable.Range(1, events.Count).Select(i => (long)i), events.Select(e => e.Seq));
        Assert.All(events, e => Assert.Equal(runId, e.RunId));
        Assert.Equal(RunEventTypes.RunStarted, events[0].Type);
        Assert.Equal(RunEventTypes.RunCompleted, events[^1].Type);

        List<(string Type, string? StepId, string? Path)> steps = [.. events
            .Where(e => e.Type is RunEventTypes.StepStarted or RunEventTypes.StepCompleted)
            .Select(e => (e.Type, e.StepId, e.StepPath))];
        Assert.Equal(
            [
                (RunEventTypes.StepStarted, "prepare", "prepare"),
                (RunEventTypes.StepCompleted, "prepare", "prepare"),
                (RunEventTypes.StepStarted, "totals", "prepare/totals"),
                (RunEventTypes.StepCompleted, "totals", "prepare/totals"),
                (RunEventTypes.StepStarted, "label", "prepare/label"),
                (RunEventTypes.StepCompleted, "label", "prepare/label"),
                (RunEventTypes.StepStarted, "finish", "finish"),
                (RunEventTypes.StepCompleted, "finish", "finish"),
            ],
            steps);

        RunEventDto completed = events.First(e => e.Type == RunEventTypes.StepCompleted && e.StepId == "totals");
        Assert.True(completed.Data!["success"]!.GetValue<bool>());
        Assert.True(completed.Data.ContainsKey("durationMs"));
        Assert.False(completed.Data.ContainsKey("result"));

        RunEventDto scriptLog = Assert.Single(events, e => e.Type == RunEventTypes.Log);
        Assert.Equal("totals", scriptLog.StepId);
        Assert.Contains("computing 2 lines", scriptLog.Message);

        // Replay after a given seq returns exactly the rest, and the completed log's reader ends at once.
        (IReadOnlyList<RunEventDto> replay, RunEventReader reader) = log.Subscribe(after: 3);
        using (reader)
        {
            Assert.Equal(events.Skip(3).Select(e => e.Seq), replay.Select(e => e.Seq));
            Assert.True(reader.Reader.Completion.IsCompleted);
        }

        Assert.Equal(RunStatuses.Completed, ws.Runs.GetRun(runId)!.Status);
    }

    /// <summary>Pins the real path format: the framework's StepPath is the parent's; loops add Iter_n, parallels add the branch.</summary>
    [Fact]
    public async Task Loop_and_parallel_steps_report_their_execution_path()
    {
        await using TestWorkspace ws = new();
        ws.Store.SaveWorkflow("""
            name: paths
            steps:
              - id: loop
                type: LoopStep
                maxIterations: 3
                steps:
                  - id: count
                    type: ScriptStep
                    script: |
                      const n = (input && input.n ? input.n : 0) + 1;
                      return { n, done: n >= 2 };
                  - id: stop
                    type: BreakStep
                    when: input.done
              - id: fan
                type: ParallelStep
                dependsOn: [loop]
                branches:
                  - id: left
                    type: ScriptStep
                    script: return 1;
                  - id: right
                    type: ScriptStep
                    script: return 2;
            """);

        string runId = await ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id, Input = JsonNode.Parse("{}") });
        RunInfo info = await ws.Runs.WaitAsync(runId).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.True(info.Status == RunStatuses.Completed, info.Error);

        IReadOnlyList<RunEventDto> events = ws.Runs.GetEvents(runId)!.Snapshot();
        HashSet<string?> paths = [.. events.Where(e => e.Type == RunEventTypes.StepStarted).Select(e => e.StepPath)];
        Assert.Contains("loop", paths);
        Assert.Contains("loop/Iter_1/count", paths);
        Assert.Contains("loop/Iter_2/stop", paths);
        Assert.DoesNotContain("loop/Iter_3/count", paths);
        Assert.Contains("fan", paths);
        Assert.Contains("fan/left/left", paths);
        Assert.Contains("fan/right/right", paths);

        RunEventDto branch = Assert.Single(events, e => e.Type == RunEventTypes.BranchCompleted && e.StepId == "left");
        Assert.Equal("fan/left", branch.StepPath);
        Assert.Equal("fan", branch.Data!["parallelId"]!.GetValue<string>());
        Assert.All(events.Where(e => e.Type == RunEventTypes.StepStarted), e => Assert.EndsWith(e.StepId!, e.StepPath));
    }

    [Fact]
    public async Task An_llm_workflow_runs_against_the_double_with_workspace_prompts()
    {
        await using TestWorkspace ws = new(respond: call => $"answer {call}");
        ws.UseScriptedEnvironment();
        ws.Store.SavePrompt("greeter", "You greet people politely.");

        WorkflowDocument document = new()
        {
            Name = "greeting",
            Steps =
            [
                new StepNode
                {
                    Id = "greet",
                    Type = "LlmStep",
                    Properties = new JsonObject { ["systemPrompt"] = "greeter", ["userPrompt"] = "Say hi to {{input.name}}", ["useConversationHistory"] = false }
                },
                new StepNode
                {
                    Id = "shout",
                    Type = "ScriptStep",
                    DependsOn = ["greet"],
                    Properties = new JsonObject { ["script"] = "return String(input).toUpperCase();" }
                }
            ]
        };

        string runId = await ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id, Document = document, Input = JsonNode.Parse("""{ "name": "Ana" }""") });
        RunInfo info = await ws.Runs.WaitAsync(runId).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.True(info.Status == RunStatuses.Completed, info.Error);
        Assert.Equal("ANSWER 1", info.Result!.GetValue<string>());
        Assert.Equal("main", info.Workflow);

        (string? system, string user) = Assert.Single(ws.Llm.Requests);
        Assert.Equal("You greet people politely.", system);
        Assert.Equal("Say hi to Ana", user);

        List<RunEventDto> events = [.. ws.Runs.GetEvents(runId)!.Snapshot()];
        RunEventDto response = Assert.Single(events, e => e.Type == RunEventTypes.LlmResponse);
        Assert.Equal("greet", response.StepId);
        Assert.Equal("fake-model", response.Data!["model"]!.GetValue<string>());
        Assert.Equal("scripted", response.Data["provider"]!.GetValue<string>());
        Assert.Contains(events, e => e.Type == RunEventTypes.StepCompleted && e.StepId == "greet" && e.Data!.ContainsKey("tokens"));
        Assert.DoesNotContain(events, e => e.Data?.Values.Any(v => v?.ToJsonString().Contains("answer 1", StringComparison.Ordinal) == true) == true);
    }

    [Fact]
    public async Task A_run_can_be_cancelled_and_the_limit_rejects_a_second_one()
    {
        await using TestWorkspace ws = new();
        WorkflowDocument endless = new()
        {
            Name = "endless",
            Steps = [new StepNode { Id = "spin", Type = "ScriptStep", Properties = new JsonObject { ["script"] = "while (true) {}", ["timeoutMs"] = 60000 } }]
        };

        string runId = await ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id, Document = endless });

        await Assert.ThrowsAsync<RunLimitExceededException>(() => ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id, Document = endless }));
        Assert.Equal(RunStatuses.Running, ws.Runs.GetRun(runId)!.Status);

        RunEventLog log = ws.Runs.GetEvents(runId)!;
        DateTime deadline = DateTime.UtcNow.AddSeconds(20);
        while (!log.Snapshot().Any(e => e.Type == RunEventTypes.StepStarted) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        Assert.True(ws.Runs.Cancel(runId));
        RunInfo info = await ws.Runs.WaitAsync(runId).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(RunStatuses.Cancelled, info.Status);
        Assert.Equal(RunEventTypes.RunCancelled, log.Snapshot()[^1].Type);
        Assert.False(ws.Runs.Cancel(runId));
    }

    [Fact]
    public async Task A_workflow_that_does_not_compile_is_rejected_at_start()
    {
        await using TestWorkspace ws = new();
        WorkflowDocument document = new()
        {
            Name = "bad",
            Steps = [new StepNode { Id = "s", Type = "ScriptStep", Properties = new JsonObject { ["script"] = "return 1;", ["bogus"] = true } }]
        };

        WorkflowValidationException ex = await Assert.ThrowsAsync<WorkflowValidationException>(() => ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id, Document = document }));

        WorkflowError error = Assert.Single(ex.Errors);
        Assert.Equal("s", error.StepId);
        Assert.NotNull(error.Line);
        Assert.Empty(ws.Runs.ListRuns());

        // The rejected start released its slot.
        string runId = await ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id, Document = new WorkflowDocument { Name = "ok", Steps = [new StepNode { Id = "s", Type = "ScriptStep", Properties = new JsonObject { ["script"] = "return 1;" } }] } });
        Assert.Equal(RunStatuses.Completed, (await ws.Runs.WaitAsync(runId).WaitAsync(TimeSpan.FromSeconds(60))).Status);
    }

    [Fact]
    public async Task A_failing_step_fails_the_run_and_old_runs_are_forgotten()
    {
        await using TestWorkspace ws = new(configure: o => o.MaxRetainedRuns = 1);
        WorkflowDocument failing = new()
        {
            Name = "boom",
            Steps = [new StepNode { Id = "boom", Type = "ScriptStep", Properties = new JsonObject { ["script"] = "throw new Error('kaput');" } }]
        };

        string first = await ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id, Document = failing });
        RunInfo info = await ws.Runs.WaitAsync(first).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(RunStatuses.Failed, info.Status);
        Assert.Contains("kaput", info.Error);
        RunEventDto stepFailed = Assert.Single(ws.Runs.GetEvents(first)!.Snapshot(), e => e.Type == RunEventTypes.StepCompleted);
        Assert.Equal(RunEventLevels.Error, stepFailed.Level);
        Assert.False(stepFailed.Data!["success"]!.GetValue<bool>());

        string second = await ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id, Document = failing });
        await ws.Runs.WaitAsync(second).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Null(ws.Runs.GetRun(first));
        Assert.Equal([second], ws.Runs.ListRuns().Select(r => r.RunId));
    }

    [Fact]
    public async Task The_input_schema_of_the_first_step_is_enforced()
    {
        await using TestWorkspace ws = new(respond: _ => "hello Eva");
        ws.UseScriptedEnvironment();
        await ws.Store.SaveSchemaAsync("Person", """{ "type": "object", "required": ["name"], "properties": { "name": { "type": "string" } } }""");
        WorkflowDocument document = new()
        {
            Name = "typed",
            // Only steps that implement IJsonSchemaStep (LlmStep) accept inputSchema.
            Steps = [new StepNode { Id = "s", Type = "LlmStep", InputSchema = "Person", Properties = new JsonObject { ["userPrompt"] = "Greet {{input.name}}" } }]
        };

        string ok = await ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id, Document = document, Input = JsonNode.Parse("""{ "name": "Eva" }""") });
        RunInfo okInfo = await ws.Runs.WaitAsync(ok).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.True(okInfo.Status == RunStatuses.Completed, okInfo.Error);
        Assert.Equal("hello Eva", okInfo.Result!.GetValue<string>());
        Assert.Equal(1, ws.Llm.Calls);

        string bad = await ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id, Document = document, Input = JsonNode.Parse("""{ "age": 3 }""") });
        RunInfo badInfo = await ws.Runs.WaitAsync(bad).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(RunStatuses.Failed, badInfo.Status);
        Assert.Contains("inputSchema", badInfo.Error);
        Assert.Equal(1, ws.Llm.Calls);
    }
}
