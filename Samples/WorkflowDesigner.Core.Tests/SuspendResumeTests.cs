using Microsoft.Extensions.DependencyInjection;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Execution;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesigner.Core.Tests;

/// <summary>
/// Suspension and resumption through <see cref="RunManager"/> (architecture §10.3) with real YAML: ScriptStep →
/// SuspendStep → ScriptStep. "Counters" are the <c>step.started</c> events of each run: a step served from the cache on
/// resume emits none. Restarts are simulated with a second Core (another <see cref="RunManager"/>) on the same workspace.
/// </summary>
public sealed class SuspendResumeTests
{
    private const string AskYaml = """
        name: ask-and-continue
        steps:
          - id: prepare
            type: ScriptStep
            script: |
              return { order: input.order, total: input.qty * 10 };
          - id: ask
            type: SuspendStep
            message: "Approve order {{input.order}}?"
            dataToReview: input
            marker: awaiting-approval
            outputSchema: Approval
          - id: finish
            type: ScriptStep
            script: |
              return { approved: input.approved, comment: input.comment, version: 1 };
        """;

    private const string ApprovalSchema = """
        { "type": "object", "properties": { "approved": { "type": "boolean" }, "comment": { "type": "string" } }, "required": ["approved"] }
        """;

    private static readonly JsonNode Input = JsonNode.Parse("""{ "order": 7, "qty": 2 }""")!;

    private static async Task<TestWorkspace> NewWorkspaceAsync(string? contextStorage = null)
    {
        TestWorkspace ws = new();
        ws.Store.SaveWorkflow(AskYaml);
        await ws.Store.SaveSchemaAsync("Approval", ApprovalSchema);
        if (contextStorage != null)
        {
            ws.Environment.Save(new JsonObject
            {
                ["Providers"] = new JsonObject(),
                ["Profiles"] = new JsonObject(),
                ["Storage"] = JsonNode.Parse(contextStorage)
            });
        }

        return ws;
    }

    /// <summary>A second Core on the same workspace: what a restart of the backend (or another CLI process) sees.</summary>
    private static ServiceProvider SecondCore(TestWorkspace ws)
        => new ServiceCollection()
            .AddSingleton(ws.Protector)
            .AddWorkflowDesigner(new WorkflowDesignerOptions { Workspace = ws.Root, ConfigureEngineServices = ws.Options.ConfigureEngineServices })
            .BuildServiceProvider();

    private static async Task<(RunInfo Info, List<RunEventDto> Events)> FinishAsync(RunManager runs, string runId)
    {
        RunInfo info = await runs.WaitAsync(runId).WaitAsync(TimeSpan.FromSeconds(60));
        return (info, [.. runs.GetEvents(runId)!.Snapshot(0)]);
    }

    private static string[] Started(List<RunEventDto> events)
        => [.. events.Where(e => e.Type == RunEventTypes.StepStarted).Select(e => e.StepId!)];

    [Fact]
    public async Task A_run_suspends_with_its_question_and_resumes_as_a_new_run_without_repeating_finished_steps()
    {
        await using TestWorkspace ws = await NewWorkspaceAsync();

        string first = await ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id, Input = Input });
        (RunInfo suspended, List<RunEventDto> events) = await FinishAsync(ws.Runs, first);

        Assert.Equal(RunStatuses.Suspended, suspended.Status);
        Assert.Equal("ask", suspended.Suspension!.StepId);
        Assert.Equal("ask", suspended.Suspension.StepPath);
        Assert.Equal("awaiting-approval", suspended.Suspension.Marker);
        Assert.Equal("Approve order 7?", suspended.Suspension.Message);
        Assert.Equal(20, suspended.Suspension.DataToReview!["total"]!.GetValue<int>());
        Assert.Null(suspended.Suspension.RejectionReason);
        Assert.Equal(["prepare", "ask"], Started(events));

        RunEventDto last = events[^1];
        Assert.Equal(RunEventTypes.RunSuspended, last.Type);
        Assert.Equal("ask", last.Data!["stepId"]!.GetValue<string>());
        Assert.Equal("ask", last.Data["stepPath"]!.GetValue<string>());
        Assert.Equal("awaiting-approval", last.Data["marker"]!.GetValue<string>());
        Assert.Equal("Approve order 7?", last.Data["message"]!.GetValue<string>());
        Assert.Equal(7, last.Data["dataToReview"]!["order"]!.GetValue<int>());

        string record = ws.DataPath("runs", "suspended", first + ".json");
        Assert.True(File.Exists(record));
        Assert.Contains("type: SuspendStep", JsonNode.Parse(File.ReadAllText(record))!["yaml"]!.GetValue<string>());
        SuspendedRunDto listed = Assert.Single(ws.Runs.ListSuspended());
        Assert.Equal(first, listed.RunId);
        Assert.Equal("main", listed.Workflow);
        Assert.Equal(ws.Id, listed.PackageId);
        Assert.True(listed.Resumable);

        string second = await ws.Runs.ResumeAsync(first, JsonNode.Parse("""{ "approved": true, "comment": "ok" }"""));
        (RunInfo done, List<RunEventDto> resumedEvents) = await FinishAsync(ws.Runs, second);

        Assert.NotEqual(first, second);
        Assert.Equal(RunStatuses.Completed, done.Status);
        Assert.Equal(first, done.ResumedFrom);
        Assert.True(done.Result!["approved"]!.GetValue<bool>());
        Assert.Equal("ok", done.Result["comment"]!.GetValue<string>());
        Assert.Equal(RunEventTypes.RunStarted, resumedEvents[0].Type);
        Assert.Equal(RunEventTypes.RunResumed, resumedEvents[1].Type);
        Assert.Equal(first, resumedEvents[1].Data!["resumedFrom"]!.GetValue<string>());
        Assert.DoesNotContain("prepare", Started(resumedEvents));
        Assert.Contains("finish", Started(resumedEvents));

        Assert.False(File.Exists(record));
        Assert.Empty(ws.Runs.ListSuspended());
        await Assert.ThrowsAsync<KeyNotFoundException>(() => ws.Runs.ResumeAsync(first, JsonNode.Parse("""{ "approved": true }""")));
    }

    [Fact]
    public async Task A_response_that_does_not_match_the_output_schema_suspends_again_with_the_reason()
    {
        await using TestWorkspace ws = await NewWorkspaceAsync();
        string first = await ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id, Input = Input });
        await FinishAsync(ws.Runs, first);

        string retry = await ws.Runs.ResumeAsync(first, JsonNode.Parse("""{ "approved": "maybe" }"""));
        (RunInfo rejected, List<RunEventDto> events) = await FinishAsync(ws.Runs, retry);

        Assert.Equal(RunStatuses.Suspended, rejected.Status);
        Assert.Contains("approved", rejected.Suspension!.RejectionReason);
        Assert.Equal(RunEventTypes.RunSuspended, events[^1].Type);
        Assert.NotNull(events[^1].Data!["rejectionReason"]);
        Assert.Equal(retry, Assert.Single(ws.Runs.ListSuspended()).RunId);
        Assert.Equal(first, ws.Runs.ListSuspended()[0].ResumedFrom);

        string last = await ws.Runs.ResumeAsync(retry, JsonNode.Parse("""{ "approved": false }"""));
        (RunInfo done, List<RunEventDto> lastEvents) = await FinishAsync(ws.Runs, last);

        Assert.Equal(RunStatuses.Completed, done.Status);
        Assert.False(done.Result!["approved"]!.GetValue<bool>());
        Assert.DoesNotContain("prepare", Started(lastEvents));
        Assert.Empty(ws.Runs.ListSuspended());
    }

    [Fact]
    public async Task With_a_file_context_storage_a_run_suspended_before_a_restart_resumes_after_it()
    {
        await using TestWorkspace ws = await NewWorkspaceAsync("""{ "Context": { "Type": "file", "Directory": "contexts" } }""");
        string first = await ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id, Input = Input });
        Assert.Equal(RunStatuses.Suspended, (await FinishAsync(ws.Runs, first)).Info.Status);
        Assert.Single(Directory.GetFiles(ws.PackageData("contexts"), "ctx-*.json"));

        // The workflow changes after the suspension: the resume runs the snapshot that suspended.
        ws.Store.SaveWorkflow(AskYaml.Replace("version: 1", "version: 2", StringComparison.Ordinal));

        await using ServiceProvider restarted = SecondCore(ws);
        RunManager runs = restarted.GetRequiredService<RunManager>();
        SuspendedRunDto listed = Assert.Single(runs.ListSuspended());
        Assert.True(listed.Resumable);
        Assert.Equal(RunStatuses.Suspended, runs.GetRun(first)!.Status);

        string resumed = await runs.ResumeAsync(first, JsonNode.Parse("""{ "approved": true }"""));
        (RunInfo done, List<RunEventDto> events) = await FinishAsync(runs, resumed);

        Assert.Equal(RunStatuses.Completed, done.Status);
        Assert.Equal(1, done.Result!["version"]!.GetValue<int>());
        Assert.DoesNotContain("prepare", Started(events));
        Assert.Empty(runs.ListSuspended());
        Assert.Empty(Directory.GetFiles(ws.PackageData("contexts"), "ctx-*.json"));
    }

    [Fact]
    public async Task With_a_memory_context_storage_a_restart_keeps_the_record_but_resuming_is_a_conflict()
    {
        await using TestWorkspace ws = await NewWorkspaceAsync();
        string first = await ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id, Input = Input });
        await FinishAsync(ws.Runs, first);

        await using ServiceProvider restarted = SecondCore(ws);
        RunManager runs = restarted.GetRequiredService<RunManager>();

        Assert.False(Assert.Single(runs.ListSuspended()).Resumable);
        var ex = await Assert.ThrowsAsync<SuspendedRunConflictException>(() => runs.ResumeAsync(first, JsonNode.Parse("""{ "approved": true }""")));
        Assert.Contains("memory", ex.Message);

        // Cancelling discards it, also from the process that did not run it.
        Assert.True(runs.Cancel(first));
        Assert.Null(runs.GetRun(first));
        Assert.Empty(ws.Runs.ListSuspended());
    }

    [Fact]
    public async Task Cancelling_a_suspended_run_deletes_its_record_and_its_context()
    {
        await using TestWorkspace ws = await NewWorkspaceAsync("""{ "Context": { "Type": "file", "Directory": "contexts" } }""");
        string first = await ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id, Input = Input });
        await FinishAsync(ws.Runs, first);

        Assert.True(ws.Runs.Cancel(first));

        Assert.Equal(RunStatuses.Cancelled, ws.Runs.GetRun(first)!.Status);
        Assert.Empty(ws.Runs.ListSuspended());
        Assert.Empty(Directory.GetFiles(ws.PackageData("contexts"), "ctx-*.json"));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => ws.Runs.ResumeAsync(first, JsonNode.Parse("""{ "approved": true }""")));
    }

    [Fact]
    public async Task The_initial_context_reaches_the_templates_and_the_conversation_continues_across_runs()
    {
        await using TestWorkspace ws = new(_ => "hello");
        ws.UseScriptedEnvironment();
        JsonObject env = ws.Environment.Read();
        env["Storage"] = JsonNode.Parse("""{ "Conversation": { "Type": "file", "Directory": "conversations" } }""");
        ws.Environment.Save(env);
        ws.Store.SaveWorkflow("""
            name: greet
            steps:
              - { id: say, type: LlmStep, userPrompt: "Hi from {{context.customer}}" }
            """);

        RunContextRequest context = new() { Metadata = new JsonObject { ["customer"] = "ACME" }, ConversationId = "session-1" };
        string first = await ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id, Context = context });
        Assert.Equal(RunStatuses.Completed, (await FinishAsync(ws.Runs, first)).Info.Status);
        Assert.True(File.Exists(ws.PackageData(Path.Combine("conversations", "session-1.json")))
            || Directory.EnumerateFiles(ws.PackageData("conversations")).Any());

        string second = await ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id, Context = context });
        Assert.Equal(RunStatuses.Completed, (await FinishAsync(ws.Runs, second)).Info.Status);

        Assert.All(ws.Llm.Requests, r => Assert.Equal("Hi from ACME", r.User));
        Assert.Equal([1, 3], ws.Llm.HistorySizes);
    }

    [Theory]
    [InlineData("""{ "conversationId": "../escape" }""")]
    [InlineData("""{ "metadata": { "__resume_state_x__": 1 } }""")]
    public async Task An_invalid_context_is_rejected_before_the_run_starts(string context)
    {
        await using TestWorkspace ws = await NewWorkspaceAsync();

        await Assert.ThrowsAnyAsync<ArgumentException>(() => ws.Runs.StartAsync(new RunRequest
        {
            PackageId = ws.Id,
            Input = Input,
            Context = System.Text.Json.JsonSerializer.Deserialize<RunContextRequest>(context)
        }));
        Assert.Empty(ws.Runs.ListRuns());
    }

    [Fact]
    public async Task An_unknown_suspended_run_cannot_be_resumed()
    {
        await using TestWorkspace ws = await NewWorkspaceAsync();
        await Assert.ThrowsAsync<KeyNotFoundException>(() => ws.Runs.ResumeAsync(new string('a', 32), null));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => ws.Runs.ResumeAsync("../../config", null));
    }
}

public sealed class DiscardSuspendedTests
{
    [Fact]
    public async Task Discarding_deletes_the_record_and_an_unknown_id_is_false()
    {
        await using TestWorkspace ws = new();
        ws.Store.SaveWorkflow("""
            name: ask
            steps:
              - { id: ask, type: SuspendStep, message: "Name?" }
            """);
        string runId = await ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id });
        Assert.Equal(RunStatuses.Suspended, (await ws.Runs.WaitAsync(runId).WaitAsync(TimeSpan.FromSeconds(60))).Status);

        Assert.True(ws.Runs.DiscardSuspended(runId));
        Assert.Empty(ws.Runs.ListSuspended());
        Assert.False(ws.Runs.DiscardSuspended(runId));
        Assert.False(ws.Runs.DiscardSuspended("not-a-run"));
    }
}
