using AITaskAgent.Agents.Events;
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Core.Steps;
using AITaskAgent.LLM.Constants;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Steps;
using AITaskAgent.LLM.Tools.Implementation;
using System.Collections.Concurrent;

namespace AITaskAgent.Agents.Tests;

/// <summary>Regression tests of the second review: one per defect or addition.</summary>
public sealed partial class AgentCoordinatorStepTests
{
    // B.1 ------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_question_to_the_coordinator_the_principal_never_answers_is_offered_again_and_the_flow_ends_at_the_activation_limit()
    {
        var inputs = new ConcurrentQueue<string>();
        var principalLlm = PrincipalWith(inputs, [("agent_asker", "ask-task")],
            onInput: content => content.Contains("[Questions from agents]", StringComparison.Ordinal) ? ScriptedLlmService.Text("later") : null);
        var askerLlm = AsksThenAnswers(AgentToolNames.AskCoordinator);
        var coordinator = Coordinator(principalLlm, new AgentCoordinatorOptions { MaxPrincipalActivations = 4 }, ("asker", askerLlm));

        await using var events = new EventLog();
        var context = new LlmPipelineContext(events.Channel, Services());
        var result = await Run(coordinator, context).WaitAsync(Limit);

        Assert.False(result.HasError, Error(result));
        Assert.Equal("later", result.Value);
        // Offered in activations 2, 3 and 4: the first time as new, then as still unanswered.
        Assert.Equal(3, inputs.Count(i => i.Contains("[Questions from agents]", StringComparison.Ordinal)));
        Assert.Contains(inputs, i => i.Contains("still unanswered", StringComparison.Ordinal));
        Assert.Equal(AgentProcessState.Cancelled, (await events.Completed("asker")).Status);
        Assert.Equal(1, askerLlm.Calls);
    }

    // B.2 ------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task An_agent_that_asks_the_user_after_the_principal_was_stopped_is_cancelled_and_the_flow_ends()
    {
        var entered = NewSignal();
        var release = NewSignal();
        var asks = 0;
        var askerLlm = new ScriptedLlmService(async (_, ct) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
            Interlocked.Increment(ref asks);
            return ScriptedLlmService.ToolCalls((AgentToolNames.AskUser, """{"question": "Which one?"}"""));
        });
        var principalLlm = PrincipalWith(new ConcurrentQueue<string>(), [("agent_alpha", "A"), ("agent_asker", "ask-task")]);
        var coordinator = Coordinator(principalLlm, new AgentCoordinatorOptions { MaxPrincipalActivations = 1 },
            ("alpha", Immediate("a")), ("asker", askerLlm));

        await using var events = new EventLog();
        var context = new LlmPipelineContext(events.Channel, Services());
        var run = Run(coordinator, context);

        await entered.Task.WaitAsync(Limit);
        Assert.True(AgentSession.TryGet(context, out var session));
        // alpha's completion reaches the activation limit: the principal is stopped while asker still runs.
        await events.Completed("alpha");
        release.SetResult();
        var result = await run.WaitAsync(Limit);

        Assert.False(result.HasError, Error(result));
        Assert.Equal("launched", result.Value);
        Assert.Equal(1, Volatile.Read(ref asks));
        Assert.Equal(AgentProcessState.Cancelled, Process(session, "p-2").State);
        Assert.Empty(session.GetSnapshot().PendingQuestions);
    }

    // B.3 ------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Running_the_same_context_again_after_a_failure_executes_everything_again_instead_of_returning_cached_activations()
    {
        var run = 1;
        var principalLlm = PrincipalWith(new ConcurrentQueue<string>(), [("agent_worker", "work")],
            onInput: content => !content.Contains("[Agent processes finished]", StringComparison.Ordinal) ? null
                : Volatile.Read(ref run) == 1
                    ? LlmResult.Failure(new InvalidOperationException("principal down"), isRetriable: false)
                    : ScriptedLlmService.Text("FINAL-2"));
        var workerLlm = Immediate("done");
        var coordinator = Coordinator(principalLlm, null, ("worker", workerLlm));
        var context = new LlmPipelineContext(null, Services());

        var first = await Run(coordinator, context).WaitAsync(Limit);
        Assert.True(first.HasError);

        Volatile.Write(ref run, 2);
        var second = await Run(coordinator, context).WaitAsync(Limit);

        Assert.False(second.HasError, Error(second));
        Assert.Equal("FINAL-2", second.Value);
        Assert.Equal(2, workerLlm.Calls);
    }

    [Fact]
    public async Task A_native_suspension_of_the_principal_with_nothing_running_is_resumed_on_its_saved_turn()
    {
        var principalLlm = new ScriptedLlmService((request, _) =>
        {
            var last = request.Conversation.History.Messages[^1];
            return Task.FromResult(last.Role == LlmConstants.MessageRoles.User && last.Content == "go"
                ? ScriptedLlmService.ToolCalls((UserInputRequest.Name, """{"question": "Which colour?"}"""))
                : ScriptedLlmService.Text($"FINAL {last.Content}"));
        });
        var principal = LlmStep("Principal", principalLlm);
        principal.Tools = [new RequestUserInputTool()];
        var coordinator = new AgentCoordinatorStep("Coordinator", principal, [new AgentCatalogEntry("worker", "Works.", LlmStep("Worker", Immediate("w")))]);
        var context = new LlmPipelineContext(null, Services());

        var first = await Run(coordinator, context).WaitAsync(Limit);
        Assert.Equal(UserInputRequest.Marker, first.SuspendInfo);
        Assert.StartsWith("Coordinator/", PipelineResume.GetSuspendedStepPath(context), StringComparison.Ordinal);

        var resumed = await new Pipeline().ExecuteAsync("flow", [coordinator], new StepResult<object>(new EmptyStep("Human"), "blue"), context)
            .WaitAsync(Limit);

        Assert.False(resumed.HasError, Error(resumed));
        Assert.Equal("FINAL blue", resumed.Value);
        // The resumed call continued the suspended turn: the question's tool call and result come before the answer.
        var conversation = principalLlm.Conversations.Last();
        Assert.Equal("user:go", conversation[0]);
        Assert.Contains(conversation, m => m.StartsWith("tool:", StringComparison.Ordinal));
        Assert.Equal("user:blue", conversation[^1]);
    }

    // B.4 ------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_question_whose_turn_ends_with_another_answer_is_dropped_and_the_agent_completes_with_that_answer()
    {
        var askerLlm = new ScriptedLlmService((request, _) =>
        {
            var last = request.Conversation.History.Messages[^1].Content;
            return Task.FromResult(last == "ask-task"
                ? ScriptedLlmService.ToolCalls((AgentToolNames.AskUser, """{"question": "Which one?"}"""))
                : ScriptedLlmService.Text("decided myself"));
        });
        var askerStep = LlmStep("AskerStep", askerLlm);
        // The loop cut by ask_user is turned into a final answer by the hook: the turn did not end with the question.
        askerStep.Hooks = new LlmStepHooks { OnToolLimit = _ => Task.FromResult(ToolLimitDecision.FinalAnswer("Give your final answer now.")) };
        var principalLlm = PrincipalWith(new ConcurrentQueue<string>(), [("agent_asker", "ask-task")],
            onInput: content => content.Contains("[Agent processes finished]", StringComparison.Ordinal) ? ScriptedLlmService.Text("FINAL " + content) : null);
        var coordinator = new AgentCoordinatorStep("Coordinator", LlmStep("Principal", principalLlm),
            [new AgentCatalogEntry("asker", "Asks.", askerStep)], new AgentCoordinatorOptions { ResultDelivery = AgentResultDelivery.Inline });

        var context = new LlmPipelineContext(null, Services());
        var result = await Run(coordinator, context).WaitAsync(Limit);

        Assert.False(result.HasError, Error(result));
        Assert.Contains("decided myself", Assert.IsType<string>(result.Value), StringComparison.Ordinal);
        Assert.Equal(2, askerLlm.Calls);
    }

    // B.5 ------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_message_appended_to_a_tool_result_in_the_batch_that_ends_the_turn_is_delivered_again_with_the_next_input()
    {
        var entered = NewSignal();
        var release = NewSignal();
        var sent = NewSignal();
        var workerLlm = new ScriptedLlmService((request, _) =>
        {
            var last = request.Conversation.History.Messages[^1];
            return Task.FromResult(last.Content == "work"
                ? ScriptedLlmService.ToolCalls(("probe", "{}"), (AgentToolNames.AskUser, """{"question": "Which one?"}"""))
                : ScriptedLlmService.Text("worker-end"));
        });
        var workerStep = LlmStep("WorkerStep", workerLlm);
        workerStep.Tools = [new ProbeTool(entered, release)];
        var coordinator = new AgentCoordinatorStep(
            "Coordinator", LlmStep("Principal", SenderPrincipal(new ConcurrentQueue<string>(), sent)),
            [new AgentCatalogEntry("worker", "Does work.", workerStep)]);

        await using var events = new EventLog();
        var context = new LlmPipelineContext(events.Channel, Services());
        var run = Run(coordinator, context);

        await entered.Task.WaitAsync(Limit);
        Assert.True(AgentSession.TryGet(context, out var session));
        Assert.True(session.PostUserMessage("tell the worker"));
        await sent.Task.WaitAsync(Limit);
        release.SetResult();

        var question = await events.Question("worker");
        Assert.True(session.AnswerQuestion(question.ProcessId, question.QuestionId, "blue"));
        var result = await run.WaitAsync(Limit);

        Assert.False(result.HasError, Error(result));
        Assert.Equal(2, workerLlm.Calls);
        var input = workerLlm.Conversations.Last()[^1];
        Assert.StartsWith("user:blue", input, StringComparison.Ordinal);
        Assert.Contains("- use blue", input, StringComparison.Ordinal);
    }

    // B.10 -----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task An_answer_while_all_worker_slots_are_busy_queues_the_reactivation_until_a_slot_is_free()
    {
        var runnerEntered = NewSignal();
        var runnerRelease = NewSignal();
        var order = new ConcurrentQueue<string>();
        var askerLlm = new ScriptedLlmService((request, _) =>
        {
            var last = request.Conversation.History.Messages[^1].Content;
            if (last == "ask-task")
            {
                return Task.FromResult(ScriptedLlmService.ToolCalls((AgentToolNames.AskUser, """{"question": "Which one?"}""")));
            }

            order.Enqueue("asker-resumed");
            return Task.FromResult(ScriptedLlmService.Text($"got:{last}"));
        });
        var runnerLlm = new ScriptedLlmService(async (_, ct) =>
        {
            runnerEntered.TrySetResult();
            await runnerRelease.Task.WaitAsync(ct);
            order.Enqueue("runner-done");
            return ScriptedLlmService.Text("ran");
        });
        var principalLlm = PrincipalWith(new ConcurrentQueue<string>(), [("agent_asker", "ask-task")],
            onInput: content =>
                content.Contains("[User message", StringComparison.Ordinal) ? Launches(("agent_runner", "run"))
                : content.Contains("[Agent processes finished]", StringComparison.Ordinal) ? ScriptedLlmService.Text("noted")
                : null);
        var coordinator = Coordinator(principalLlm, new AgentCoordinatorOptions { MaxConcurrentAgents = 1 },
            ("asker", askerLlm), ("runner", runnerLlm));

        await using var events = new EventLog();
        var context = new LlmPipelineContext(events.Channel, Services());
        var run = Run(coordinator, context);

        var question = await events.Question("asker");
        Assert.True(AgentSession.TryGet(context, out var session));
        // The asker waits, so its slot is free: the principal launches the runner, which takes it.
        Assert.True(session.PostUserMessage("launch the runner"));
        await runnerEntered.Task.WaitAsync(Limit);

        Assert.True(session.AnswerQuestion(question.ProcessId, question.QuestionId, "blue"));
        Assert.Equal(AgentProcessState.Queued, Process(session, question.ProcessId).State);
        Assert.Equal(1, askerLlm.Calls);

        runnerRelease.SetResult();
        var result = await run.WaitAsync(Limit);

        Assert.False(result.HasError, Error(result));
        Assert.Equal(["runner-done", "asker-resumed"], order.ToArray());
        Assert.All(session.GetSnapshot().Processes, p => Assert.Equal(AgentProcessState.Completed, p.State));
    }

    // C.1 ------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_message_to_a_completed_agent_reactivates_it_on_its_conversation_and_the_principal_is_told_again()
    {
        var finishedSeen = 0;
        var principalLlm = PrincipalWith(new ConcurrentQueue<string>(), [("agent_worker", "first task")],
            onInput: content =>
            {
                if (!content.Contains("[Agent processes finished]", StringComparison.Ordinal)) return null;
                return Interlocked.Increment(ref finishedSeen) == 1
                    ? CallTool(AgentToolNames.SendMessage, ("processId", "p-1"), ("message", "one more thing"))
                    : ScriptedLlmService.Text("FINAL " + content);
            },
            onTool: (_, content) => content.Contains("had completed", StringComparison.Ordinal) ? ScriptedLlmService.Text("sent") : null);
        var workerLlm = new ScriptedLlmService((request, _) =>
            Task.FromResult(ScriptedLlmService.Text("r:" + request.Conversation.History.Messages[^1].Content)));
        var coordinator = Coordinator(principalLlm, new AgentCoordinatorOptions { ResultDelivery = AgentResultDelivery.Inline }, ("worker", workerLlm));

        var result = await Run(coordinator, new LlmPipelineContext(null, Services())).WaitAsync(Limit);

        Assert.False(result.HasError, Error(result));
        Assert.Equal(2, workerLlm.Calls);
        var conversation = workerLlm.Conversations.Last();
        Assert.Equal("user:first task", conversation[0]);
        Assert.Equal("user:[Message from the coordinator]\none more thing", conversation[^1]);
        Assert.Contains("r:[Message from the coordinator]", Assert.IsType<string>(result.Value), StringComparison.Ordinal);
        Assert.Equal(2, Volatile.Read(ref finishedSeen));
    }

    // C.2 ------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_user_question_not_answered_in_time_is_withdrawn_and_the_agent_continues_without_it()
    {
        var timedOut = new TaskCompletionSource<AgentQuestionTimedOutEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var principalLlm = PrincipalWith(new ConcurrentQueue<string>(), [("agent_asker", "ask-task")],
            onInput: content => content.Contains("[Agent processes finished]", StringComparison.Ordinal) ? ScriptedLlmService.Text("FINAL " + content) : null);
        var askerLlm = AsksThenAnswers(AgentToolNames.AskUser);
        var coordinator = Coordinator(principalLlm,
            new AgentCoordinatorOptions { UserQuestionTimeout = TimeSpan.FromMilliseconds(200), ResultDelivery = AgentResultDelivery.Inline },
            ("asker", askerLlm));

        await using var events = new EventLog();
        using var subscription = events.Channel.Subscribe((e, _) =>
        {
            if (e is AgentQuestionTimedOutEvent t) timedOut.TrySetResult(t);
            return Task.CompletedTask;
        });
        var context = new LlmPipelineContext(events.Channel, Services());
        var run = Run(coordinator, context);

        var question = await events.Question("asker");
        var expired = await timedOut.Task.WaitAsync(Limit);
        var result = await run.WaitAsync(Limit);

        Assert.Equal(question.QuestionId, expired.QuestionId);
        Assert.False(result.HasError, Error(result));
        Assert.Equal(2, askerLlm.Calls);
        Assert.StartsWith("user:No answer to your question arrived in time", askerLlm.Conversations.Last()[^1], StringComparison.Ordinal);
        Assert.Contains("got:No answer", Assert.IsType<string>(result.Value), StringComparison.Ordinal);
    }
}
