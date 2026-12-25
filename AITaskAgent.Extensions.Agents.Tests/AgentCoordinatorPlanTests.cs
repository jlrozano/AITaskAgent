using AITaskAgent.Agents.Events;
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Execution;
using AITaskAgent.LLM.Constants;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Models;
using AITaskAgent.Observability;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using System.Collections.Concurrent;

namespace AITaskAgent.Agents.Tests;

/// <summary>
/// Plans of the principal (<c>run_plan</c>) and workflows of a folder: validation, the data between steps, parallel
/// blocks, failure, confirmation by the user, cancel, rest and resume with a plan in flight.
/// </summary>
public sealed partial class AgentCoordinatorStepTests
{
    private static readonly AgentCoordinatorOptions NoConfirmation = new() { PlanConfirmation = PlanConfirmation.Never };

    private static JObject Agent(string agent, string task) => new() { ["agent"] = agent, ["task"] = task };

    private static JObject Parallel(params JObject[] branches) => new() { ["type"] = "ParallelStep", ["branches"] = new JArray(branches) };

    private static LlmResult RunPlan(JObject arguments) => ScriptedLlmService.ToolCalls((AgentToolNames.RunPlan, arguments.ToString()));

    private static JObject PlanOf(params JObject[] steps) => new() { ["title"] = "the plan", ["steps"] = new JArray(steps) };

    /// <summary>
    /// A principal that runs <paramref name="plan"/> on its first input, ends its turn when the plan runs (or was
    /// proposed), reads the processes it is told have finished and ends with what it read (or with a refusal).
    /// </summary>
    private static ScriptedLlmService Planner(JObject plan, ConcurrentQueue<string> inputs, Func<string, LlmResult?>? onInput = null) => new((request, _) =>
    {
        var last = request.Conversation.History.Messages[^1];
        var content = last.Content ?? "";
        if (last.Role == LlmConstants.MessageRoles.Tool)
        {
            return Task.FromResult(content.Contains("\"status\":\"running\"", StringComparison.Ordinal)
                ? ScriptedLlmService.Text("launched")
                : ScriptedLlmService.Text("FINAL " + content));
        }

        inputs.Enqueue(content);
        if (onInput?.Invoke(content) is { } custom)
        {
            return Task.FromResult(custom);
        }

        if (content.Contains("[Agent processes finished]", StringComparison.Ordinal))
        {
            var ids = ProcessId().Matches(content).Select(m => m.Groups[1].Value).Distinct();
            return Task.FromResult(ScriptedLlmService.ToolCalls(
                (AgentToolNames.ReadResults, new JObject { ["processIds"] = new JArray(ids) }.ToString())));
        }

        return Task.FromResult(RunPlan(plan));
    });

    /// <summary>An agent that answers with its tag and the input it received.</summary>
    private static ScriptedLlmService Echo(string tag) => new((request, _) =>
        Task.FromResult(ScriptedLlmService.Text($"{tag}<{request.Conversation.History.Messages[^1].Content}>")));

    private static ScriptedLlmService Failing(TaskCompletionSource? after = null) => new(async (_, ct) =>
    {
        if (after != null)
        {
            await after.Task.WaitAsync(ct);
        }

        return LlmResult.Failure(new InvalidOperationException("boom"), isRetriable: false);
    });

    // a --------------------------------------------------------------------------------------------------------------

    public static TheoryData<string, string> NotValidPlans => new()
    {
        { """{"title": "t", "steps": [{"type": "ExecStep", "command": "rm"}]}""", "type 'ExecStep' is not allowed in a plan" },
        { """{"title": "t", "steps": [{"type": "ParallelStep", "branches": [{"agent": "alpha", "task": "a"}, {"type": "ScriptStep", "script": "x"}]}]}""", "type 'ScriptStep' is not allowed in a plan" },
        { """{"title": "t", "steps": [{"agent": "alpha", "task": "a", "command": "rm"}]}""", "'command'" },
        { """{"title": "t", "steps": [{"agent": "nobody", "task": "a"}]}""", "the plan names agents that cannot run: 'nobody'" }
    };

    [Theory]
    [MemberData(nameof(NotValidPlans))]
    public async Task A_plan_with_a_step_that_is_not_an_agent_a_group_or_a_parallel_block_is_refused_and_nothing_starts(string plan, string error)
    {
        var inputs = new ConcurrentQueue<string>();
        var alpha = Immediate("never");
        var coordinator = Coordinator(Planner(JObject.Parse(plan), inputs), NoConfirmation, ("alpha", alpha));

        var result = await Run(coordinator, new LlmPipelineContext(null, Services())).WaitAsync(Limit);

        Assert.False(result.HasError, Error(result));
        var answer = Assert.IsType<string>(result.Value);
        Assert.StartsWith("FINAL Error:", answer, StringComparison.Ordinal);
        Assert.Contains(error, answer, StringComparison.Ordinal);
        Assert.Contains("Nothing was started", answer, StringComparison.Ordinal);
        Assert.Equal(0, alpha.Calls);
    }

    // b --------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_plan_runs_its_steps_in_order_and_each_step_gets_the_result_of_the_one_before_as_its_input()
    {
        var inputs = new ConcurrentQueue<string>();
        var principalLlm = Planner(PlanOf(Agent("alpha", "research"), Agent("beta", "write")), inputs);
        var alpha = Immediate("result-a");
        var beta = Echo("written");
        var coordinator = Coordinator(principalLlm, NoConfirmation, ("alpha", alpha), ("beta", beta));
        await using var recorder = new Recorder();

        var result = await Run(coordinator, new LlmPipelineContext(recorder.Channel, Services())).WaitAsync(Limit);

        Assert.False(result.HasError, Error(result));
        var answer = Assert.IsType<string>(result.Value);
        Assert.StartsWith("FINAL ", answer, StringComparison.Ordinal);

        // beta started after alpha ended, with alpha's result in its input; the plan's result is beta's.
        Assert.Contains("result-a", beta.Conversations.Single()[^1], StringComparison.Ordinal);
        Assert.Contains("written<", answer, StringComparison.Ordinal);

        // One process for the plan and one per step, the steps under it; only the plan's end woke the principal.
        await recorder.SettleAsync();
        var started = recorder.Of<AgentStartedEvent>().ToList();
        Assert.Equal(["p-1.1:alpha:p-1", "p-1.2:beta:p-1", "p-1:plan:"],
            started.Select(s => $"{s.ProcessId}:{s.AgentName}:{s.PlanId}").Order(StringComparer.Ordinal));
        var plan = Assert.Single(recorder.Of<AgentPlanStartedEvent>());
        Assert.Equal(("p-1", false), (plan.ProcessId, plan.Confirmed));
        Assert.Equal(["p-1.1", "p-1.2"], plan.Plan.Root.AgentSteps().Select(s => s.ProcessId));
        Assert.Equal(AgentProcessState.Completed, recorder.Of<AgentCompletedEvent>().Single(c => c.ProcessId == "p-1").Status);
        Assert.Equal(2, inputs.Count);
        Assert.Contains("- Process p-1 (agent 'plan') finished", inputs.Last(), StringComparison.Ordinal);
    }

    // c --------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_branches_of_a_parallel_block_run_at_once_and_the_next_step_gets_all_their_results_in_plan_order()
    {
        var prosEntered = NewSignal();
        var consEntered = NewSignal();
        var release = NewSignal();
        var inputs = new ConcurrentQueue<string>();
        var plan = PlanOf(Parallel(Agent("pros", "the pros"), Agent("cons", "the cons")), Agent("writer", "write it"));
        var writer = Echo("report");
        var coordinator = Coordinator(Planner(plan, inputs), NoConfirmation,
            ("pros", Gated("PRO-RESULT", prosEntered, release)), ("cons", Gated("CON-RESULT", consEntered, release)), ("writer", writer));

        var run = Run(coordinator, new LlmPipelineContext(null, Services()));

        // Both branches are running before either has finished.
        await Task.WhenAll(prosEntered.Task, consEntered.Task).WaitAsync(Limit);
        Assert.Equal(0, writer.Calls);
        release.TrySetResult();

        var result = await run.WaitAsync(Limit);
        Assert.False(result.HasError, Error(result));
        var writerInput = writer.Conversations.Single()[^1];
        int pro = writerInput.IndexOf("PRO-RESULT", StringComparison.Ordinal);
        int con = writerInput.IndexOf("CON-RESULT", StringComparison.Ordinal);
        Assert.True(pro >= 0 && con > pro, writerInput);
        Assert.Contains("report<", Assert.IsType<string>(result.Value), StringComparison.Ordinal);
    }

    // d --------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_step_that_fails_cancels_the_rest_of_the_plan_with_the_reason_and_the_plan_fails_naming_it()
    {
        var slowEntered = NewSignal();
        var inputs = new ConcurrentQueue<string>();
        var plan = PlanOf(Parallel(Agent("failing", "fail"), Agent("slow", "wait")), Agent("writer", "write it"));
        var writer = Immediate("never");
        var coordinator = Coordinator(Planner(plan, inputs), NoConfirmation,
            ("failing", Failing(after: slowEntered)), ("slow", Hanging(slowEntered)), ("writer", writer));
        await using var recorder = new Recorder();

        var result = await Run(coordinator, new LlmPipelineContext(recorder.Channel, Services())).WaitAsync(Limit);

        Assert.False(result.HasError, Error(result));
        Assert.Equal(0, writer.Calls);
        await recorder.SettleAsync();
        var completed = recorder.Of<AgentCompletedEvent>().ToDictionary(c => c.ProcessId);
        Assert.Equal(AgentProcessState.Failed, completed["p-1.1"].Status);
        Assert.Equal(AgentProcessState.Cancelled, completed["p-1.2"].Status);
        Assert.Contains("plan p-1 stopped because step 'failing' did not complete", completed["p-1.2"].ErrorMessage, StringComparison.Ordinal);
        Assert.False(completed.ContainsKey("p-1.3"));
        Assert.Equal(AgentProcessState.Failed, completed["p-1"].Status);
        Assert.Contains("step 'failing' (process p-1.1) did not complete", completed["p-1"].ErrorMessage, StringComparison.Ordinal);

        // The principal is told once, of the plan, and reads why it failed.
        Assert.Contains("step 'failing'", Assert.IsType<string>(result.Value), StringComparison.Ordinal);
    }

    // e --------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_plan_of_several_steps_is_proposed_to_the_user_and_the_run_option_starts_it_without_waking_the_principal()
    {
        var inputs = new ConcurrentQueue<string>();
        var principalLlm = Planner(PlanOf(Agent("alpha", "research"), Agent("beta", "write")), inputs);
        var alpha = Immediate("result-a");
        var beta = Echo("written");
        var coordinator = Coordinator(principalLlm, null, ("alpha", alpha), ("beta", beta));

        await using var log = new PrincipalQuestionLog();
        var planStarted = new ConcurrentQueue<AgentPlanStartedEvent>();
        using var subscription = log.Channel.Subscribe((e, _) =>
        {
            if (e is AgentPlanStartedEvent p) planStarted.Enqueue(p);
            return Task.CompletedTask;
        });
        var services = Services();
        var context = new LlmPipelineContext(log.Channel, services);
        var run = Run(coordinator, context);

        var asked = await log.Asked;
        await log.TurnEnded(1);
        Assert.NotNull(asked.Plan);
        Assert.Equal("p-1", asked.Plan.ProcessId);
        Assert.Equal(["Run", "Change…"], asked.Options);
        Assert.Contains("1. alpha: research", asked.Question, StringComparison.Ordinal);
        Assert.Contains("2. beta: write", asked.Question, StringComparison.Ordinal);
        Assert.Equal(0, alpha.Calls);

        Assert.True(services.GetRequiredService<AgentFlowRegistry>().TryGetSession(context.CorrelationId, out var session));
        Assert.Equal("p-1", session.GetSnapshot().PrincipalQuestion?.Plan?.ProcessId);
        Assert.True(session.PostUserMessage("run"));

        var result = await run.WaitAsync(Limit);
        var answered = await log.Answered;
        Assert.False(result.HasError, Error(result));
        Assert.Equal((asked.QuestionId, "run"), (answered.QuestionId, answered.Answer));
        Assert.True(Assert.Single(planStarted).Confirmed);
        Assert.Contains("written<", Assert.IsType<string>(result.Value), StringComparison.Ordinal);

        // The answer did not wake the principal: it was woken by the end of the plan, with a note of the approval.
        Assert.Equal(2, inputs.Count);
        Assert.DoesNotContain(inputs, i => i.StartsWith("[User message]", StringComparison.Ordinal));
        Assert.Contains("The user approved plan p-1", inputs.Last(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Any_other_answer_to_a_proposed_plan_goes_to_the_principal_with_a_note_and_the_plan_does_not_start()
    {
        var inputs = new ConcurrentQueue<string>();
        var principalLlm = Planner(PlanOf(Agent("alpha", "research"), Agent("beta", "write")), inputs,
            onInput: input => input.Contains("[User message]", StringComparison.Ordinal) ? ScriptedLlmService.Text("FINAL " + input) : null);
        var alpha = Immediate("never");
        var coordinator = Coordinator(principalLlm, null, ("alpha", alpha), ("beta", Immediate("never")));

        await using var log = new PrincipalQuestionLog();
        var services = Services();
        var context = new LlmPipelineContext(log.Channel, services);
        var run = Run(coordinator, context);

        await log.Asked;
        await log.TurnEnded(1);
        Assert.True(services.GetRequiredService<AgentFlowRegistry>().TryGetSession(context.CorrelationId, out var session));
        Assert.True(session.PostUserMessage("only alpha, please"));

        var result = await run.WaitAsync(Limit);
        Assert.False(result.HasError, Error(result));
        var answer = Assert.IsType<string>(result.Value);
        Assert.Contains("did not approve plan p-1", answer, StringComparison.Ordinal);
        Assert.Contains("only alpha, please", answer, StringComparison.Ordinal);
        Assert.Equal(0, alpha.Calls);
    }

    [Fact]
    public async Task A_plan_of_one_step_is_not_proposed_by_default_but_always_is_with_the_option_always()
    {
        var inputs = new ConcurrentQueue<string>();
        var one = PlanOf(Agent("alpha", "research"));
        var alpha = Immediate("result-a");
        var result = await Run(Coordinator(Planner(one, inputs), null, ("alpha", alpha)), new LlmPipelineContext(null, Services())).WaitAsync(Limit);
        Assert.False(result.HasError, Error(result));
        Assert.Equal(1, alpha.Calls);

        await using var log = new PrincipalQuestionLog();
        var always = Coordinator(Planner(one, new()), new AgentCoordinatorOptions { PlanConfirmation = PlanConfirmation.Always }, ("alpha", Immediate("x")));
        var services = Services();
        var context = new LlmPipelineContext(log.Channel, services);
        var run = Run(always, context);
        Assert.NotNull((await log.Asked).Plan);
        Assert.True(services.GetRequiredService<AgentFlowRegistry>().TryGetSession(context.CorrelationId, out var session));
        Assert.True(session.PostUserMessage("Run."));
        Assert.False((await run.WaitAsync(Limit)).HasError);
    }

    // f --------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Cancelling_a_plan_cancels_its_running_step_and_the_steps_after_it_never_start()
    {
        var entered = NewSignal();
        var inputs = new ConcurrentQueue<string>();
        var beta = Immediate("never");
        var coordinator = Coordinator(Planner(PlanOf(Agent("alpha", "research"), Agent("beta", "write")), inputs), NoConfirmation,
            ("alpha", Hanging(entered)), ("beta", beta));
        await using var recorder = new Recorder();
        var services = Services();
        var context = new LlmPipelineContext(recorder.Channel, services);
        var run = Run(coordinator, context);

        await entered.Task.WaitAsync(Limit);
        Assert.True(services.GetRequiredService<AgentFlowRegistry>().TryGetSession(context.CorrelationId, out var session));
        Assert.Equal("p-1", Process(session, "p-1.1").PlanId);
        Assert.NotNull(Process(session, "p-1").Plan);
        Assert.True(session.CancelProcess("p-1"));

        var result = await run.WaitAsync(Limit);
        Assert.False(result.HasError, Error(result));
        Assert.Equal(0, beta.Calls);
        await recorder.SettleAsync();
        var completed = recorder.Of<AgentCompletedEvent>().ToDictionary(c => c.ProcessId);
        Assert.Equal(AgentProcessState.Cancelled, completed["p-1.1"].Status);
        Assert.Contains("plan p-1 was cancelled", completed["p-1.1"].ErrorMessage, StringComparison.Ordinal);
        Assert.Equal((AgentProcessState.Cancelled, "cancelled by the user"), (completed["p-1"].Status, completed["p-1"].ErrorMessage));
    }

    // g --------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_flow_closed_at_rest_with_a_plan_waiting_for_the_user_resumes_the_plan_where_it_was()
    {
        var inputs = new ConcurrentQueue<string>();
        var askerLlm = AsksThenAnswers(AgentToolNames.AskUser);
        var beta = Echo("written");
        var coordinator = Coordinator(Planner(PlanOf(Agent("asker", "ask-task"), Agent("beta", "write")), inputs),
            new AgentCoordinatorOptions { IdleTimeout = Idle, PlanConfirmation = PlanConfirmation.Never }, ("asker", askerLlm), ("beta", beta));

        var storage = new InMemoryPipelineContextStorage();
        var services = new ServiceCollection().AddAgentCoordination().AddSingleton<IPipelineContextStorage>(storage).BuildServiceProvider();
        var context = new LlmPipelineContext(null, services);
        Task<LlmPipelineContext> Stored() => Task.FromResult(Assert.IsType<LlmPipelineContext>(storage.LoadAsync(context.CorrelationId, CancellationToken.None).Result));

        var first = await Run(coordinator, context).WaitAsync(Limit);
        Assert.Equal(AgentCoordinatorStep.RestSuspendMarker, first.SuspendInfo);
        var snapshot = AgentCoordinatorStep.GetRestSnapshot(first)!;
        var pending = Assert.Single(snapshot.PendingQuestions);
        Assert.Equal("p-1.1", pending.ProcessId);
        Assert.Equal(AgentProcessState.Running, snapshot.Processes.Single(p => p.ProcessId == "p-1").State);
        Assert.Equal(0, beta.Calls);

        var resumed = await Resume(coordinator, await Stored(), new AgentQuestionAnswer("p-1.1", pending.QuestionId, "blue"));

        Assert.False(resumed.HasError, Error(resumed));
        Assert.Null(resumed.SuspendInfo);
        Assert.Equal(2, askerLlm.Calls);
        Assert.Contains("got:blue", beta.Conversations.Single()[^1], StringComparison.Ordinal);
        Assert.Contains("written<", Assert.IsType<string>(resumed.Value), StringComparison.Ordinal);
    }

    // h --------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_workflows_of_a_folder_are_listed_and_run_by_name_and_a_file_with_another_step_type_is_left_out()
    {
        var folder = Path.Combine(Path.GetTempPath(), "agents-workflows-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(folder, "research.yaml"), """
                name: research
                description: Research both sides, then write.
                steps:
                  - type: ParallelStep
                    branches:
                      - agent: alpha
                        task: the pros
                      - agent: beta
                        task: the cons
                  - agent: writer
                    task: write it
                """);
            await File.WriteAllTextAsync(Path.Combine(folder, "bad.yml"), """
                steps:
                  - type: ExecStep
                    command: rm -rf /
                """);

            List<string> warnings = [];
            var workflow = Assert.Single(AgentWorkflowLoader.Load(folder, warnings.Add));
            Assert.Equal(("research", "Research both sides, then write."), (workflow.Name, workflow.Description));
            Assert.Contains(warnings, w => w.Contains("bad.yml", StringComparison.Ordinal) && w.Contains("'ExecStep' is not allowed", StringComparison.Ordinal));

            var inputs = new ConcurrentQueue<string>();
            var writer = Echo("report");
            var principalLlm = Planner(new JObject { ["workflow"] = "research" }, inputs,
                onInput: input => input == "list" ? ScriptedLlmService.ToolCalls((AgentToolNames.ListAgents, "{}")) : null);
            var options = new AgentCoordinatorOptions { WorkflowsDirectory = folder, PlanConfirmation = PlanConfirmation.Never };
            var coordinator = Coordinator(principalLlm, options, ("alpha", Immediate("A")), ("beta", Immediate("B")), ("writer", writer));

            var listed = await Run(coordinator, new LlmPipelineContext(null, Services()), "list").WaitAsync(Limit);
            var list = Assert.IsType<string>(listed.Value);
            Assert.Contains("\"research\"", list, StringComparison.Ordinal);
            Assert.Contains("Research both sides, then write.", list, StringComparison.Ordinal);
            Assert.DoesNotContain("bad", list, StringComparison.Ordinal);

            var result = await Run(coordinator, new LlmPipelineContext(null, Services())).WaitAsync(Limit);
            Assert.False(result.HasError, Error(result));
            Assert.Contains("report<", Assert.IsType<string>(result.Value), StringComparison.Ordinal);
            Assert.Contains("A", writer.Conversations.Single()[^1], StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
