using AITaskAgent.Agents.Events;
using AITaskAgent.Agents.Tools;
using AITaskAgent.Core.StepResults;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Constants;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Results;
using AITaskAgent.LLM.Steps;
using AITaskAgent.Observability;
using AITaskAgent.Observability.Events;
using Microsoft.Extensions.DependencyInjection;
using System.Collections.Concurrent;

namespace AITaskAgent.Agents.Tests;

/// <summary>
/// The question the principal asks the user with its own <c>ask_user</c>: nothing is suspended, the flow waits while it
/// is open and the next user message answers it.
/// </summary>
public sealed partial class AgentCoordinatorStepTests
{
    private const string AskFormat = """{"question": "Which format?", "options": ["Report", "Summary"]}""";

    private static readonly string[] FormatOptions = ["Report", "Summary"];

    /// <summary>Records the events of the principal's question and the end of each activation of the principal.</summary>
    private sealed class PrincipalQuestionLog : IAsyncDisposable
    {
        private readonly IDisposable _subscription;
        private readonly TaskCompletionSource<CoordinatorQuestionEvent> _asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<CoordinatorAnsweredEvent> _answered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<CoordinatorQuestionTimedOutEvent> _timedOut = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ConcurrentDictionary<int, TaskCompletionSource> _turns = new();
        private int _ended;

        public PrincipalQuestionLog()
        {
            _subscription = Channel.Subscribe((e, _) =>
            {
                switch (e)
                {
                    case CoordinatorQuestionEvent q:
                        _asked.TrySetResult(q);
                        break;
                    case CoordinatorAnsweredEvent a:
                        _answered.TrySetResult(a);
                        break;
                    case CoordinatorQuestionTimedOutEvent t:
                        _timedOut.TrySetResult(t);
                        break;
                    case StepCompletedEvent { StepName: "Principal" }:
                        Turn(Interlocked.Increment(ref _ended)).TrySetResult();
                        break;
                }

                return Task.CompletedTask;
            });
        }

        public EventChannel Channel { get; } = new();

        /// <summary>The first question the principal asked.</summary>
        public Task<CoordinatorQuestionEvent> Asked => _asked.Task.WaitAsync(Limit);

        /// <summary>The first answer to a question of the principal.</summary>
        public Task<CoordinatorAnsweredEvent> Answered => _answered.Task.WaitAsync(Limit);

        public Task<CoordinatorQuestionTimedOutEvent> TimedOut => _timedOut.Task.WaitAsync(Limit);

        /// <summary>Completes when the n-th activation of the principal has ended.</summary>
        public Task TurnEnded(int activation) => Turn(activation).Task.WaitAsync(Limit);

        private TaskCompletionSource Turn(int activation) =>
            _turns.GetOrAdd(activation, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));

        public async ValueTask DisposeAsync()
        {
            _subscription.Dispose();
            await Channel.DisposeAsync();
        }
    }

    // a --------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_question_of_the_principal_keeps_the_flow_waiting_with_nothing_running_until_the_next_user_message_answers_it()
    {
        var principalLlm = new ScriptedLlmService((request, _) =>
        {
            var input = request.Conversation.History.Messages[^1].Content ?? "";
            return Task.FromResult(input.StartsWith("[User message]", StringComparison.Ordinal)
                ? ScriptedLlmService.Text("FINAL " + input)
                : ScriptedLlmService.ToolCalls((AgentToolNames.AskUser, AskFormat)));
        });
        var coordinator = Coordinator(principalLlm, null, ("worker", Immediate("never launched")));

        await using var log = new PrincipalQuestionLog();
        var services = Services();
        var registry = services.GetRequiredService<AgentFlowRegistry>();
        var context = new LlmPipelineContext(log.Channel, services);
        var run = Run(coordinator, context);

        var asked = await log.Asked;
        await log.TurnEnded(1);

        Assert.Equal(context.CorrelationId, asked.CorrelationId);
        Assert.Equal("Coordinator", asked.StepName);
        Assert.Matches("^q-[0-9a-f]{8}$", asked.QuestionId);
        Assert.Equal("Which format?", asked.Question);
        Assert.Equal(FormatOptions, asked.Options);

        // The turn that asked is over and nothing runs, is queued or waits: the flow is alive only for the question.
        Assert.True(registry.TryGetSession(context.CorrelationId, out var session));
        var snapshot = session.GetSnapshot();
        Assert.False(snapshot.IsClosed);
        Assert.Empty(snapshot.Processes);
        Assert.Empty(snapshot.PendingQuestions);
        Assert.NotNull(snapshot.PrincipalQuestion);
        Assert.Equal((asked.QuestionId, "Which format?"), (snapshot.PrincipalQuestion.QuestionId, snapshot.PrincipalQuestion.Question));
        Assert.Equal(FormatOptions, snapshot.PrincipalQuestion.Options);
        Assert.False(run.IsCompleted);

        // It has no answer API: the one of the processes does not take it. The next user message does.
        Assert.False(session.AnswerQuestion("p-1", asked.QuestionId, "Summary"));
        Assert.True(session.PostUserMessage("Summary"));
        Assert.Null(session.GetSnapshot().PrincipalQuestion);

        var result = await run.WaitAsync(Limit);
        var answered = await log.Answered;

        Assert.False(result.HasError, Error(result));
        Assert.Equal((asked.QuestionId, "Summary"), (answered.QuestionId, answered.Answer));
        var answer = Assert.IsType<string>(result.Value);
        Assert.StartsWith("FINAL [User message]", answer, StringComparison.Ordinal);
        Assert.EndsWith("Summary", answer, StringComparison.Ordinal);

        // One call per activation (the tool ended the first turn), and the question stayed in the principal's conversation.
        Assert.Equal(2, principalLlm.Calls);
        Assert.Equal(2, session.GetSnapshot().PrincipalActivations);
        var resumed = principalLlm.Conversations.Last();
        Assert.Equal("user:go", resumed[0]);
        Assert.Contains("assistant:" + CoordinatorAskUserTool.Render(asked.QuestionId, "Which format?", FormatOptions), resumed);
        Assert.StartsWith("user:[User message]", resumed[^1], StringComparison.Ordinal);
    }

    // b --------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_worker_that_finishes_while_the_question_of_the_principal_is_open_wakes_it_without_answering_the_question()
    {
        var entered = NewSignal();
        var release = NewSignal();
        var inputs = new ConcurrentQueue<string>();
        var principalLlm = PrincipalWith(inputs, [("agent_worker", "work")],
            onInput: content =>
                content.StartsWith("[User message]", StringComparison.Ordinal) ? ScriptedLlmService.Text("FINAL " + content)
                : content.StartsWith("[Agent processes finished]", StringComparison.Ordinal) ? ScriptedLlmService.Text("noted")
                : null,
            // The agent is launched: the question goes in that same activation.
            onTool: (_, content) => content.Contains("\"status\":\"running\"", StringComparison.Ordinal)
                ? ScriptedLlmService.ToolCalls((AgentToolNames.AskUser, AskFormat))
                : null);
        var coordinator = Coordinator(principalLlm, null, ("worker", Gated("done", entered, release)));

        await using var log = new PrincipalQuestionLog();
        var context = new LlmPipelineContext(log.Channel, Services());
        var run = Run(coordinator, context);

        var asked = await log.Asked;
        await entered.Task.WaitAsync(Limit);
        await log.TurnEnded(1);
        Assert.True(AgentSession.TryGet(context, out var session));

        // The worker ends: the principal is woken for it, and its question is still open when that turn is over.
        release.SetResult();
        await log.TurnEnded(2);
        var snapshot = session.GetSnapshot();
        Assert.Equal(asked.QuestionId, snapshot.PrincipalQuestion?.QuestionId);
        Assert.Equal(AgentProcessState.Completed, Assert.Single(snapshot.Processes).State);
        Assert.Equal(0, snapshot.RunningWorkers);
        Assert.False(snapshot.IsClosed);
        Assert.False(run.IsCompleted);

        Assert.True(session.PostUserMessage("Summary"));
        var result = await run.WaitAsync(Limit);
        var answered = await log.Answered;

        Assert.False(result.HasError, Error(result));
        Assert.Equal((asked.QuestionId, "Summary"), (answered.QuestionId, answered.Answer));
        Assert.StartsWith("FINAL [User message]", Assert.IsType<string>(result.Value), StringComparison.Ordinal);
        Assert.Equal(3, inputs.Count);
        Assert.StartsWith("[Agent processes finished]", inputs.ElementAt(1), StringComparison.Ordinal);
        Assert.DoesNotContain("[User message]", inputs.ElementAt(1), StringComparison.Ordinal);
        Assert.Equal(3, session.GetSnapshot().PrincipalActivations);
        Assert.Null(session.GetSnapshot().PrincipalQuestion);
    }

    // c --------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_question_of_the_principal_not_answered_in_time_is_withdrawn_and_the_principal_is_told_and_concludes()
    {
        var principalLlm = new ScriptedLlmService((request, _) =>
        {
            var input = request.Conversation.History.Messages[^1].Content ?? "";
            return Task.FromResult(input.StartsWith("[Question to the user timed out]", StringComparison.Ordinal)
                ? ScriptedLlmService.Text("FINAL " + input)
                : ScriptedLlmService.ToolCalls((AgentToolNames.AskUser, AskFormat)));
        });
        var timeout = TimeSpan.FromMilliseconds(200);
        var coordinator = Coordinator(principalLlm, new AgentCoordinatorOptions { UserQuestionTimeout = timeout }, ("worker", Immediate("never launched")));

        await using var log = new PrincipalQuestionLog();
        var context = new LlmPipelineContext(log.Channel, Services());
        var run = Run(coordinator, context);

        var asked = await log.Asked;
        var expired = await log.TimedOut;
        var result = await run.WaitAsync(Limit);

        Assert.Equal(context.CorrelationId, expired.CorrelationId);
        Assert.Equal((asked.QuestionId, timeout), (expired.QuestionId, expired.Timeout));
        Assert.False(result.HasError, Error(result));
        var answer = Assert.IsType<string>(result.Value);
        Assert.StartsWith("FINAL [Question to the user timed out]", answer, StringComparison.Ordinal);
        Assert.Contains($"No answer to your question {asked.QuestionId} arrived in time: Which format?", answer, StringComparison.Ordinal);
        Assert.Contains("Continue with your best judgement", answer, StringComparison.Ordinal);
        Assert.Equal(2, principalLlm.Calls);
        Assert.False(log.Answered.IsCompletedSuccessfully);
    }

    // d --------------------------------------------------------------------------------------------------------------

    [Fact]
    public void A_principal_with_a_typed_output_is_not_offered_ask_user_and_a_text_principal_is()
    {
        var llm = Immediate("x");
        var role = LlmAgent.FromProfile(new LlmProfile { Provider = new LlmProvider { Service = llm }, Model = "test-model" });
        var typed = new TemplateLlmStep<StepResult<string>, LlmStepResult<int>>("Typed", role, promptTemplateString: "{{ input }}", systemTemplateString: "t");
        var text = LlmStep("Text", llm);

        _ = new AgentCoordinatorStep("TypedCoordinator", typed, [new AgentCatalogEntry("worker", "Works.", LlmStep("WorkerA", llm))]);
        _ = new AgentCoordinatorStep("TextCoordinator", text, [new AgentCatalogEntry("worker", "Works.", LlmStep("WorkerB", llm))]);

        Assert.DoesNotContain(typed.Tools, t => t.Name == AgentToolNames.AskUser);
        Assert.Contains(typed.Tools, t => t.Name == AgentToolNames.ReadResults);
        Assert.IsType<CoordinatorAskUserTool>(Assert.Single(text.Tools, t => t.Name == AgentToolNames.AskUser));
    }

    // e --------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_user_message_accepted_before_the_principal_asks_does_not_answer_its_question()
    {
        var entered = NewSignal();
        var release = NewSignal();
        var inputs = new ConcurrentQueue<string>();
        var principalLlm = new ScriptedLlmService((request, _) =>
        {
            var last = request.Conversation.History.Messages[^1];
            var content = last.Content ?? "";
            if (last.Role == LlmConstants.MessageRoles.Tool)
            {
                // The probe returned: now it asks.
                return Task.FromResult(ScriptedLlmService.ToolCalls((AgentToolNames.AskUser, AskFormat)));
            }

            inputs.Enqueue(content);
            return Task.FromResult(content == "go" ? ScriptedLlmService.ToolCalls(("probe", "{}"))
                : content.EndsWith("Summary", StringComparison.Ordinal) ? ScriptedLlmService.Text("FINAL " + content)
                : ScriptedLlmService.Text("noted"));
        });
        var principal = LlmStep("Principal", principalLlm);
        principal.Tools = [new ProbeTool(entered, release)];
        var coordinator = new AgentCoordinatorStep("Coordinator", principal,
            [new AgentCatalogEntry("worker", "Does worker.", LlmStep("workerStep", Immediate("never launched")))]);

        await using var log = new PrincipalQuestionLog();
        var context = new LlmPipelineContext(log.Channel, Services());
        var run = Run(coordinator, context);

        // The principal is in the middle of its first turn and has not asked yet.
        await entered.Task.WaitAsync(Limit);
        Assert.True(AgentSession.TryGet(context, out var session));
        Assert.True(session.PostUserMessage("early"));
        release.SetResult();
        var asked = await log.Asked;

        // The early message wakes the principal as any other, and the question is still open after that turn.
        await log.TurnEnded(2);
        Assert.Equal(asked.QuestionId, session.GetSnapshot().PrincipalQuestion?.QuestionId);
        Assert.False(session.GetSnapshot().IsClosed);

        Assert.True(session.PostUserMessage("Summary"));
        var result = await run.WaitAsync(Limit);
        var answered = await log.Answered;

        Assert.False(result.HasError, Error(result));
        Assert.Equal((asked.QuestionId, "Summary"), (answered.QuestionId, answered.Answer));
        Assert.Equal(3, inputs.Count);
        Assert.EndsWith("early", inputs.ElementAt(1), StringComparison.Ordinal);
        Assert.StartsWith("FINAL [User message]", Assert.IsType<string>(result.Value), StringComparison.Ordinal);
    }
}
