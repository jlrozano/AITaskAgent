using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Execution;
using WorkflowDesigner.Core.Packages;
using WorkflowDesigner.Core.Sessions;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesigner.Core.Tests;

/// <summary>
/// Sessions (architecture §11) over real YAML and ScriptSteps: memory carried from one turn to the next, nothing of the
/// framework's own state carried, suspension and resume of a turn, restarts, limits and the session files. No real LLM.
/// </summary>
public sealed class SessionTests
{
    /// <summary>Counts its own executions in the memory and remembers the last note: proves a fresh, uncached run per turn.</summary>
    private const string MemoYaml = """
        name: memo
        steps:
          - id: remember
            type: ScriptStep
            script: |
              const previous = context.get("note");
              const runs = (context.get("runs") || 0) + 1;
              context.set("runs", runs);
              context.set("note", input.text);
              return { runs: runs, previous: previous === undefined ? null : previous };
        """;

    private const string AskYaml = """
        name: ask
        steps:
          - id: prepare
            type: ScriptStep
            script: |
              context.set("asked", (context.get("asked") || 0) + 1);
              return { order: input.order };
          - id: ask
            type: SuspendStep
            message: "Approve order {{input.order}}?"
            marker: awaiting-approval
            outputSchema: Approval
          - id: finish
            type: ScriptStep
            script: |
              context.set("approved", input.approved);
              return { approved: input.approved };
        """;

    /// <summary><see cref="AskYaml"/> with an LLM step after the answer (it writes <c>TokensUsed</c>/<c>CostUsd</c>).</summary>
    private const string AskLlmYaml = """
        name: ask
        steps:
          - id: prepare
            type: ScriptStep
            script: |
              context.set("asked", (context.get("asked") || 0) + 1);
              return { order: input.order };
          - id: ask
            type: SuspendStep
            message: "Approve order {{input.order}}?"
            marker: awaiting-approval
            outputSchema: Approval
          - id: greet
            type: LlmStep
            userPrompt: "say hi"
          - id: finish
            type: ScriptStep
            script: |
              context.set("approved", true);
              return { approved: true };
        """;

    private const string ApprovalSchema = """
        { "type": "object", "properties": { "approved": { "type": "boolean" } }, "required": ["approved"] }
        """;

    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(60);

    private static async Task<SessionDto> TurnAsync(TestWorkspace ws, string session, string inputJson)
    {
        TurnStartedDto started = await ws.Sessions.StartTurnAsync(session, JsonNode.Parse(inputJson));
        return await ws.Sessions.WaitTurnAsync(session, started.N).WaitAsync(Wait);
    }

    [Fact]
    public async Task A_value_stored_with_context_set_in_one_turn_is_read_by_the_next_one_in_a_fresh_run()
    {
        await using TestWorkspace ws = new();
        ws.Store.SaveWorkflow(MemoYaml);
        SessionDto created = ws.CreateSession();

        SessionDto first = await TurnAsync(ws, created.Id, """{ "text": "uno" }""");
        SessionDto second = await TurnAsync(ws, created.Id, """{ "text": "dos" }""");

        TurnDto turn1 = first.Items.Single();
        Assert.Equal(RunStatuses.Completed, turn1.Status);
        Assert.Equal(1, turn1.Output!["runs"]!.GetValue<int>());
        Assert.Null(turn1.Output!["previous"]);

        TurnDto turn2 = second.Items[1];
        Assert.Equal(RunStatuses.Completed, turn2.Status);
        Assert.NotEqual(turn1.RunId, turn2.RunId);
        // The step ran again (a reused context would have served it from its cache) and saw the first turn's note.
        Assert.Equal(2, turn2.Output!["runs"]!.GetValue<int>());
        Assert.Equal("uno", turn2.Output!["previous"]!.GetValue<string>());
        Assert.Equal("dos", second.Memory["note"]!.GetValue<string>());
        Assert.Equal(2, second.Memory["runs"]!.GetValue<int>());

        // Each turn is a run with its own step.started events: nothing was fast-forwarded.
        Assert.Contains(ws.Runs.GetEvents(turn2.RunId)!.Snapshot(), e => e.Type == RunEventTypes.StepStarted && e.StepId == "remember");
        Assert.Equal("uno", first.Title);
        Assert.Equal("sess-" + created.Id, second.ConversationId);
    }

    [Fact]
    public async Task Suspension_state_cached_step_results_and_llm_figures_never_reach_the_memory()
    {
        await using TestWorkspace ws = new(respond: _ => "hello");
        ws.UseScriptedEnvironment();
        ws.Store.SaveWorkflow(AskLlmYaml);
        await ws.Store.SaveSchemaAsync("Approval", ApprovalSchema);
        _ = ws.Sessions;
        SessionDto created = ws.CreateSession();

        SessionDto suspended = await TurnAsync(ws, created.Id, """{ "order": 7 }""");
        TurnDto waiting = suspended.Items.Single();
        Assert.Equal(RunStatuses.Suspended, waiting.Status);
        Assert.Equal("ask", waiting.Suspension!.StepId);
        Assert.Equal("awaiting-approval", waiting.Suspension.Marker);
        Assert.Equal("Approve order 7?", waiting.Suspension.Message);
        Assert.Empty(suspended.Memory); // Only a completed turn updates the memory.

        string resumed = await ws.Runs.ResumeAsync(waiting.RunId, JsonNode.Parse("""{ "approved": true }"""));
        await ws.Sessions.WaitWrittenAsync(resumed).WaitAsync(Wait);
        await ws.Runs.WaitAsync(resumed).WaitAsync(Wait);
        SessionDto done = await ws.Sessions.WaitTurnAsync(created.Id, 1).WaitAsync(Wait);

        TurnDto turn = done.Items.Single();
        Assert.Equal(RunStatuses.Completed, turn.Status);
        Assert.Equal(resumed, turn.RunId);
        Assert.Equal(waiting.RunId, turn.ResumedFrom);
        Assert.Null(turn.Suspension);
        Assert.Equal(["approved", "asked"], done.Memory.Select(kv => kv.Key).ToArray());
        string memory = done.Memory.ToJsonString();
        Assert.DoesNotContain("__", memory);
        Assert.DoesNotContain("TokensUsed", memory);
        Assert.DoesNotContain("CostUsd", memory);
        Assert.DoesNotContain("hello", memory); // the LLM step's cached result

        // The next turn starts clean: asked counts 2, and prepare ran again instead of coming from a cache.
        SessionDto next = await TurnAsync(ws, created.Id, """{ "order": 8 }""");
        Assert.Equal(RunStatuses.Suspended, next.Items[1].Status);
        Assert.Equal("Approve order 8?", next.Items[1].Suspension!.Message);
        string discardedRun = next.Items[1].RunId;
        Assert.True(ws.Runs.DiscardSuspended(discardedRun));
        SessionDto afterDiscard = ws.Sessions.Get(created.Id);
        Assert.Equal(RunStatuses.Cancelled, afterDiscard.Items[1].Status);
        Assert.Null(afterDiscard.Items[1].Suspension);
    }

    [Fact]
    public void The_memory_keeps_only_the_workflow_keys_as_JSON()
    {
        const string resumeState = "__resume_state_0f1e__";
        Dictionary<string, object?> metadata = new()
        {
            [resumeState] = new object(),
            ["__pipeline_pending_resume_x__"] = JToken.Parse("1"),
            ["TokensUsed"] = 120,
            ["CostUsd"] = 0.01m,
            ["story"] = JToken.Parse("\"Había una vez\""),
            ["doc"] = JObject.Parse("""{ "a": [1, 2] }"""),
            ["iteration"] = 3,
            ["flag"] = true,
            ["removed"] = JValue.CreateNull(),
            ["handle"] = new object()
        };

        JsonObject memory = SessionMemory.Extract(metadata, 10_000, out IReadOnlyList<string> warnings);

        Assert.Equal(["doc", "flag", "iteration", "story"], memory.Select(kv => kv.Key).ToArray());
        Assert.Equal("Había una vez", memory["story"]!.GetValue<string>());
        Assert.Equal(2, memory["doc"]!["a"]![1]!.GetValue<int>());
        Assert.Single(warnings);
        Assert.Contains("'handle'", warnings[0]);
    }

    [Fact]
    public void Over_the_memory_limit_the_largest_keys_are_left_out_with_a_warning()
    {
        Dictionary<string, object?> metadata = new()
        {
            ["big"] = JToken.FromObject(new string('x', 2000)),
            ["small"] = JToken.FromObject("ok"),
            ["medium"] = JToken.FromObject(new string('y', 300))
        };

        JsonObject memory = SessionMemory.Extract(metadata, 500, out IReadOnlyList<string> warnings);

        Assert.Equal(["medium", "small"], memory.Select(kv => kv.Key).ToArray());
        Assert.Contains("'big'", Assert.Single(warnings));
    }

    [Fact]
    public async Task A_second_turn_is_refused_while_one_runs_or_waits_suspended()
    {
        using ManualResetEventSlim release = new();
        await using TestWorkspace ws = new(respond: _ =>
        {
            release.Wait(TimeSpan.FromSeconds(30));
            return "done";
        });
        ws.UseScriptedEnvironment();
        ws.Store.SaveWorkflow("""
            name: slow
            steps:
              - id: answer
                type: LlmStep
                userPrompt: "{{input.text}}"
            """);
        SessionDto created = ws.CreateSession("Mi sesión");

        TurnStartedDto started = await ws.Sessions.StartTurnAsync(created.Id, JsonNode.Parse("""{ "text": "hola" }"""));
        Assert.Equal(RunStatuses.Running, ws.Sessions.Get(created.Id).Items.Single().Status);
        await Assert.ThrowsAsync<SessionConflictException>(() => ws.Sessions.StartTurnAsync(created.Id, JsonNode.Parse("{}")));
        await Assert.ThrowsAsync<SessionConflictException>(() => ws.Sessions.DeleteAsync(created.Id, deleteConversation: false));

        release.Set();
        SessionDto done = await ws.Sessions.WaitTurnAsync(created.Id, started.N).WaitAsync(Wait);
        Assert.Equal("done", done.Items.Single().Output!.GetValue<string>());
        Assert.Equal("Mi sesión", done.Title); // A given title is kept.
    }

    [Fact]
    public async Task Tokens_and_cost_are_the_sum_of_the_llm_responses_of_the_turn()
    {
        await using TestWorkspace ws = new(respond: _ => "ok");
        ws.Llm.Usage = (10, 5, 0.25m);
        ws.UseScriptedEnvironment();
        ws.Store.SaveWorkflow("""
            name: two
            steps:
              - id: a
                type: LlmStep
                userPrompt: "uno"
              - id: b
                type: LlmStep
                userPrompt: "dos"
            """);
        SessionDto created = ws.CreateSession();

        TurnDto turn = (await TurnAsync(ws, created.Id, "\"hola\"")).Items.Single();

        Assert.Equal(RunStatuses.Completed, turn.Status);
        Assert.Equal(20, turn.PromptTokens);
        Assert.Equal(10, turn.CompletionTokens);
        Assert.True(turn.DurationMs >= 0);
        Assert.NotNull(turn.FinishedAt);
        Assert.Equal(0.5m, turn.CostUsd);
    }

    [Fact]
    public async Task A_failed_turn_keeps_the_previous_memory_and_records_the_error()
    {
        await using TestWorkspace ws = new();
        ws.Store.SaveWorkflow(MemoYaml);
        SessionDto created = ws.CreateSession();
        await TurnAsync(ws, created.Id, """{ "text": "uno" }""");

        ws.Store.SaveWorkflow("""
            name: memo
            steps:
              - id: boom
                type: ScriptStep
                script: |
                  context.set("note", "overwritten");
                  throw new Error("kaput");
            """);
        ws.Save();
        SessionDto failed = await TurnAsync(ws, created.Id, """{ "text": "dos" }""");

        Assert.Equal(RunStatuses.Failed, failed.Items[1].Status);
        Assert.Contains("kaput", failed.Items[1].Error);
        Assert.Equal("uno", failed.Memory["note"]!.GetValue<string>());
    }

    [Fact]
    public async Task After_a_restart_a_running_turn_fails_and_a_suspended_one_is_still_resumable()
    {
        await using TestWorkspace ws = new();
        ws.Environment.Save(new JsonObject
        {
            ["Providers"] = new JsonObject(),
            ["Profiles"] = new JsonObject(),
            ["Storage"] = JsonNode.Parse("""{ "Context": { "Type": "file", "Directory": "contexts" } }""")
        });
        ws.Store.SaveWorkflow(AskYaml);
        await ws.Store.SaveSchemaAsync("Approval", ApprovalSchema);
        _ = ws.Sessions;
        SessionDto created = ws.CreateSession();
        TurnDto suspended = (await TurnAsync(ws, created.Id, """{ "order": 3 }""")).Items.Single();
        Assert.Equal(RunStatuses.Suspended, suspended.Status);

        // A running turn left by a process that is gone, and one "of this process" that no run backs.
        string path = ws.DataPath("sessions", created.Id + ".json");
        JsonObject file = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        JsonArray items = file["session"]!["items"]!.AsArray();
        items.Add(new JsonObject { ["n"] = 2, ["runId"] = new string('a', 32), ["status"] = "running", ["input"] = "x", ["startedAt"] = DateTimeOffset.UtcNow });
        file["owners"] = new JsonObject { ["2"] = "999999:1" };
        File.WriteAllText(path, file.ToJsonString());
        string orphan = SessionWithRunningTurn(ws, owner: $"{Environment.ProcessId}:{System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks}");

        await using ServiceProvider restarted = new ServiceCollection()
            .AddSingleton(ws.Protector)
            .AddWorkflowDesigner(new WorkflowDesignerOptions { Workspace = ws.Root, ConfigureEngineServices = ws.Options.ConfigureEngineServices })
            .BuildServiceProvider();
        SessionManager sessions = restarted.GetRequiredService<SessionManager>();
        RunManager runs = restarted.GetRequiredService<RunManager>();

        SessionDto after = sessions.Get(created.Id);
        Assert.Equal(RunStatuses.Failed, after.Items[1].Status);
        Assert.Contains("restart", after.Items[1].Error);
        Assert.Equal(RunStatuses.Suspended, after.Items[0].Status);
        Assert.Equal(RunStatuses.Failed, sessions.Get(orphan).Items.Single().Status);

        string resumed = await runs.ResumeAsync(suspended.RunId, JsonNode.Parse("""{ "approved": true }"""));
        await runs.WaitAsync(resumed).WaitAsync(Wait);
        await sessions.WaitWrittenAsync(resumed).WaitAsync(Wait);
        TurnDto turn = sessions.Get(created.Id).Items[0];
        Assert.Equal(RunStatuses.Completed, turn.Status);
        Assert.Equal(suspended.RunId, turn.ResumedFrom);
        Assert.True(turn.Output!["approved"]!.GetValue<bool>());
    }

    [Fact]
    public async Task A_running_turn_of_another_live_process_is_left_alone()
    {
        await using TestWorkspace ws = new();
        ws.Store.SaveWorkflow(MemoYaml);
        using System.Diagnostics.Process other = System.Diagnostics.Process.GetProcessesByName("explorer").FirstOrDefault()
            ?? System.Diagnostics.Process.GetProcesses().First(p => p.Id != Environment.ProcessId && p.Id > 4 && CanReadStart(p));
        string id = SessionWithRunningTurn(ws, owner: $"{other.Id}:{other.StartTime.ToUniversalTime().Ticks}");

        Assert.Equal(RunStatuses.Running, ws.Sessions.Get(id).Items.Single().Status);
        await Assert.ThrowsAsync<SessionConflictException>(() => ws.Sessions.StartTurnAsync(id, JsonNode.Parse("{}")));
    }

    [Fact]
    public async Task A_resume_that_fails_takes_the_turn_back_to_its_suspended_run()
    {
        await using TestWorkspace ws = new();
        ws.Store.SaveWorkflow(AskYaml.Replace("context.set(\"approved\", input.approved);", "throw new Error(\"no\");", StringComparison.Ordinal));
        await ws.Store.SaveSchemaAsync("Approval", ApprovalSchema);
        _ = ws.Sessions;
        SessionDto created = ws.CreateSession();
        TurnDto suspended = (await TurnAsync(ws, created.Id, """{ "order": 3 }""")).Items.Single();

        string resumed = await ws.Runs.ResumeAsync(suspended.RunId, JsonNode.Parse("""{ "approved": true }"""));
        await ws.Runs.WaitAsync(resumed).WaitAsync(Wait);
        await ws.Sessions.WaitWrittenAsync(resumed).WaitAsync(Wait);

        TurnDto turn = ws.Sessions.Get(created.Id).Items.Single();
        Assert.Equal(RunStatuses.Suspended, turn.Status);
        Assert.Equal(suspended.RunId, turn.RunId);
        Assert.Contains(resumed, turn.Error);
        Assert.Equal("ask", turn.Suspension!.StepId);
    }

    [Theory]
    [InlineData("..")]
    [InlineData("a/b")]
    [InlineData("..\\x")]
    [InlineData("CON")]
    [InlineData("nul.json")]
    [InlineData("a b")]
    [InlineData("x.")]
    [InlineData("")]
    public async Task Invalid_session_ids_never_become_paths(string id)
    {
        await using TestWorkspace ws = new();

        Assert.Throws<InvalidWorkspaceNameException>(() => ws.Sessions.Get(id));
        await Assert.ThrowsAsync<InvalidWorkspaceNameException>(() => ws.Sessions.StartTurnAsync(id, null));
        await Assert.ThrowsAsync<InvalidWorkspaceNameException>(() => ws.Sessions.DeleteAsync(id, false));
        Assert.Throws<InvalidWorkspaceNameException>(() => ws.Sessions.Store.Delete(id));
        Assert.Throws<PackageNotFoundException>(() => ws.Sessions.Create(id));
    }

    [Fact]
    public async Task Unknown_sessions_and_workflows_are_not_found()
    {
        await using TestWorkspace ws = new();

        Assert.Throws<KeyNotFoundException>(() => ws.Sessions.Get("nope"));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => ws.Sessions.StartTurnAsync("nope", null));
        Assert.Throws<PackageNotFoundException>(() => ws.Sessions.Create(new string('0', 32)));
    }

    [Fact]
    public async Task Sessions_are_listed_by_activity_and_long_values_are_stored_cut()
    {
        await using TestWorkspace ws = new(configure: o => o.MaxTurnValueChars = 50);
        ws.Store.SaveWorkflow("""
            name: echo
            steps:
              - id: echo
                type: ScriptStep
                script: |
                  return { text: input.text, more: input.text };
            """);
        SessionDto older = ws.CreateSession();
        SessionDto newer = ws.CreateSession();
        string longText = string.Concat(Enumerable.Repeat("palabra ", 20));

        SessionDto turned = await TurnAsync(ws, older.Id, $$"""{ "text": "{{longText}}" }""");

        Assert.Equal([older.Id, newer.Id], ws.Sessions.List(ws.Id).Select(s => s.Id).ToArray());
        Assert.Empty(ws.Sessions.List(new string('f', 32)));
        TurnDto turn = turned.Items.Single();
        Assert.True(turn.InputTruncated);
        Assert.True(turn.OutputTruncated);
        Assert.Equal(50, turn.Input!.GetValue<string>().Length);
        Assert.Equal(SessionStore.TitleLength, turned.Title.Length);
        Assert.EndsWith("…", turned.Title);
        Assert.Equal(newer.Workflow, newer.Title); // No turn yet: the workflow's name.
        Assert.Equal(1, ws.Sessions.List().First(s => s.Id == older.Id).Turns);
    }

    [Fact]
    public void The_default_title_is_the_start_of_the_first_text()
    {
        Assert.Equal("Escribe un cuento", SessionStore.DefaultTitle(JsonNode.Parse("""{ "n": 1, "message": "  Escribe   un\ncuento " }""")));
        Assert.Equal("hola", SessionStore.DefaultTitle(JsonNode.Parse("\"hola\"")));
        Assert.Equal("42", SessionStore.DefaultTitle(JsonNode.Parse("42")));
    }

    [Fact]
    public async Task Deleting_a_session_can_delete_its_conversation_file()
    {
        await using TestWorkspace ws = new(respond: _ => "ok");
        ws.Environment.Save(new JsonObject
        {
            ["DefaultProfile"] = "default",
            ["Providers"] = new JsonObject { ["Fake"] = new JsonObject { ["ServiceType"] = "scripted", ["BaseUrl"] = "http://localhost:1", ["ApiKey"] = "${FAKE_KEY}" } },
            ["Profiles"] = new JsonObject { ["default"] = new JsonObject { ["Provider"] = "Fake", ["Model"] = "fake-model" } },
            ["Storage"] = JsonNode.Parse("""{ "Conversation": { "Type": "file", "Directory": "conversations" } }""")
        });
        ws.Store.SaveWorkflow("""
            name: chat
            steps:
              - id: answer
                type: LlmStep
                userPrompt: "{{input}}"
            """);
        SessionDto keep = ws.CreateSession();
        SessionDto drop = ws.CreateSession();
        await TurnAsync(ws, keep.Id, "\"hola\"");
        await TurnAsync(ws, drop.Id, "\"hola\"");
        string folder = ws.PackageData("conversations");
        Assert.True(File.Exists(Path.Combine(folder, keep.ConversationId + ".json")));
        Assert.True(File.Exists(Path.Combine(folder, drop.ConversationId + ".json")));

        await ws.Sessions.DeleteAsync(keep.Id, deleteConversation: false);
        await ws.Sessions.DeleteAsync(drop.Id, deleteConversation: true);

        Assert.True(File.Exists(Path.Combine(folder, keep.ConversationId + ".json")));
        Assert.False(File.Exists(Path.Combine(folder, drop.ConversationId + ".json")));
        Assert.False(File.Exists(ws.DataPath("sessions", drop.Id + ".json")));
        Assert.Throws<KeyNotFoundException>(() => ws.Sessions.Get(keep.Id));
    }

    [Fact]
    public async Task The_yaml_conversation_file_the_framework_writes_is_the_one_deleted()
    {
        await using TestWorkspace ws = new();
        string folder = ws.PackageData("yaml");
        ws.Environment.Save(new JsonObject
        {
            ["Providers"] = new JsonObject(),
            ["Profiles"] = new JsonObject(),
            ["Storage"] = JsonNode.Parse("""{ "Conversation": { "Type": "yaml", "Directory": "yaml" } }""")
        });
        ws.Save();
        Directory.CreateDirectory(folder);
        AITaskAgent.LLM.Conversation.Storage.YamlFileConversationStorage storage = new(folder);
        await storage.SaveConversationAsync(new AITaskAgent.LLM.Conversation.Context.ConversationContext { ConversationId = "sess-abc" });
        Assert.Single(Directory.GetFiles(folder));

        Assert.True(ws.Runs.DeleteConversation(ws.Id, "sess-abc"));
        Assert.Empty(Directory.GetFiles(folder));
        Assert.False(ws.Runs.DeleteConversation(ws.Id, "sess-abc"));
    }

    private static string SessionWithRunningTurn(TestWorkspace ws, string owner)
    {
        SessionDto created = ws.CreateSession();
        string path = ws.DataPath("sessions", created.Id + ".json");
        JsonObject file = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        file["session"]!["items"] = new JsonArray(new JsonObject
        {
            ["n"] = 1, ["runId"] = Guid.NewGuid().ToString("N"), ["status"] = "running", ["input"] = "x", ["startedAt"] = DateTimeOffset.UtcNow
        });
        file["owners"] = new JsonObject { ["1"] = owner };
        File.WriteAllText(path, file.ToJsonString());
        return created.Id;
    }

    private static bool CanReadStart(System.Diagnostics.Process process)
    {
        try
        {
            _ = process.StartTime;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
