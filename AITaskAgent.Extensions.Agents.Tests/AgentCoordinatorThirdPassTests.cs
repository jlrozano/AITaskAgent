using AITaskAgent.Configuration;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Core.Steps;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Results;
using AITaskAgent.LLM.Steps;
using AITaskAgent.LLM.Tools.Implementation;
using Microsoft.Extensions.Logging.Abstractions;
using System.Collections.Concurrent;

namespace AITaskAgent.Agents.Tests;

/// <summary>Regression tests of the third review.</summary>
public sealed partial class AgentCoordinatorStepTests
{
    // 1 --------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Once_the_flow_has_decided_to_end_a_late_user_message_is_refused_before_the_session_is_closed()
    {
        var principalLlm = new ScriptedLlmService((_, _) => Task.FromResult(ScriptedLlmService.Text("done")));
        var coordinator = Coordinator(principalLlm, null, ("worker", Immediate("w")));
        var context = new LlmPipelineContext(null, Services());

        // The session driven directly, so the test stands in the window between the end decision and CloseAsync.
        var session = new AgentSession(coordinator, context, new Pipeline(), NullLogger.Instance, CancellationToken.None);
        var result = await session.RunAsync(new StepResult<string>(new EmptyStep(), "go")).WaitAsync(Limit);

        Assert.Equal("done", result.Value);
        Assert.True(session.GetSnapshot().IsClosed);
        Assert.False(session.PostUserMessage("too late"));
        Assert.False(session.AnswerQuestion("p-1", "q-any", "x"));
        await session.CloseAsync();
    }

    // 2 --------------------------------------------------------------------------------------------------------------

    [Fact]
    public void An_agent_with_a_typed_output_is_not_offered_the_question_tools_and_a_text_agent_is()
    {
        var llm = Immediate("x");
        var role = LlmAgent.FromProfile(new LlmProfile { Provider = new LlmProvider { Service = llm }, Model = "test-model" });
        var typed = new TemplateLlmStep<StepResult<string>, LlmStepResult<int>>("Typed", role, promptTemplateString: "{{ input }}", systemTemplateString: "t");
        var text = LlmStep("Text", llm);

        _ = new AgentCoordinatorStep("Coordinator", LlmStep("Principal", llm),
            [new AgentCatalogEntry("typed", "Typed.", typed), new AgentCatalogEntry("text", "Text.", text)]);

        Assert.DoesNotContain(typed.Tools, t => t.Name is AgentToolNames.AskUser or AgentToolNames.AskCoordinator);
        Assert.Contains(text.Tools, t => t.Name == AgentToolNames.AskUser);
        Assert.Contains(text.Tools, t => t.Name == AgentToolNames.AskCoordinator);
    }

    // 4 --------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_turn_that_settles_after_the_principal_cancelled_its_process_but_before_the_token_fires_ends_cancelled()
    {
        var entered = NewSignal();
        var release = NewSignal();
        var inputs = new ConcurrentQueue<string>();
        var principalLlm = PrincipalWith(inputs, [("agent_worker", "work")],
            onInput: content => content.Contains("[Agent processes finished]", StringComparison.Ordinal) ? ScriptedLlmService.Text("told") : null);
        // The worker ignores its token: it finishes normally whatever happens to the process.
        var workerLlm = new ScriptedLlmService(async (_, _) =>
        {
            entered.TrySetResult();
            await release.Task;
            return ScriptedLlmService.Text("finished anyway");
        });
        var coordinator = Coordinator(principalLlm, null, ("worker", workerLlm));

        var context = new LlmPipelineContext(null, Services());
        var run = Run(coordinator, context);
        await entered.Task.WaitAsync(Limit);
        Assert.True(AgentSession.TryGet(context, out var session));

        // The state cancel_agent leaves between its lock and the token's cancellation.
        session.FindProcess("p-1")!.CancelledByPrincipal = true;
        release.SetResult();
        var result = await run.WaitAsync(Limit);

        Assert.False(result.HasError, Error(result));
        Assert.Equal("launched", result.Value);
        var info = Process(session, "p-1");
        Assert.Equal(AgentProcessState.Cancelled, info.State);
        Assert.Equal("cancelled by the coordinator", info.Error);
        Assert.DoesNotContain(inputs, i => i.Contains("[Agent processes finished]", StringComparison.Ordinal));
    }

    // 5 --------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_second_question_in_the_same_batch_gets_an_error_and_only_the_first_one_waits()
    {
        var askerLlm = new ScriptedLlmService((request, _) =>
        {
            var last = request.Conversation.History.Messages[^1].Content;
            return Task.FromResult(last == "ask-task"
                ? ScriptedLlmService.ToolCalls(
                    (AgentToolNames.AskUser, """{"question": "First?"}"""),
                    (AgentToolNames.AskUser, """{"question": "Second?"}"""))
                : ScriptedLlmService.Text($"got:{last}"));
        });
        var askerStep = LlmStep("AskerStep", askerLlm);
        askerStep.ToolResultRetention = ToolResultRetention.Full;   // keeps the turn's tool results to inspect them
        var principalLlm = PrincipalWith(new ConcurrentQueue<string>(), [("agent_asker", "ask-task")],
            onInput: content => content.Contains("[Agent processes finished]", StringComparison.Ordinal) ? ScriptedLlmService.Text("FINAL") : null);
        var coordinator = new AgentCoordinatorStep("Coordinator", LlmStep("Principal", principalLlm), [new AgentCatalogEntry("asker", "Asks.", askerStep)]);

        await using var events = new EventLog();
        var context = new LlmPipelineContext(events.Channel, Services());
        var run = Run(coordinator, context);

        var question = await events.Question("asker");
        Assert.Equal("First?", question.Question);
        Assert.True(AgentSession.TryGet(context, out var session));
        Assert.Equal("First?", Assert.Single(session.GetSnapshot().PendingQuestions).Question);

        Assert.True(session.AnswerQuestion(question.ProcessId, question.QuestionId, "blue"));
        var result = await run.WaitAsync(Limit);

        Assert.False(result.HasError, Error(result));
        var conversation = askerLlm.Conversations.Last();
        Assert.Contains(conversation, m => m.StartsWith($"tool:Question {question.QuestionId} sent", StringComparison.Ordinal));
        Assert.Contains(conversation, m => m.StartsWith("tool:Error: this turn already asked a question", StringComparison.Ordinal));
        Assert.Equal("user:blue", conversation[^1]);
    }

    // 7 and constructor checks -----------------------------------------------------------------------------------------

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void A_user_question_timeout_that_is_not_positive_is_rejected_by_the_constructor(int milliseconds)
    {
        var llm = Immediate("x");
        Assert.Throws<ArgumentOutOfRangeException>(() => Coordinator(llm,
            new AgentCoordinatorOptions { UserQuestionTimeout = TimeSpan.FromMilliseconds(milliseconds) }, ("worker", Immediate("w"))));
    }

    [Fact]
    public void An_agent_step_holding_a_suspend_tool_is_rejected_by_the_constructor()
    {
        var llm = Immediate("x");
        var agentStep = LlmStep("Agent", llm);
        agentStep.Tools = [new RequestUserInputTool()];

        var error = Assert.Throws<ArgumentException>(() =>
            new AgentCoordinatorStep("Coordinator", LlmStep("Principal", llm), [new AgentCatalogEntry("agent", "Agent.", agentStep)]));
        Assert.Contains(AgentToolNames.AskUser, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_principal_that_already_carries_another_coordinators_tools_is_rejected_by_the_constructor()
    {
        var llm = Immediate("x");
        var principal = LlmStep("Principal", llm);
        _ = new AgentCoordinatorStep("First", principal, [new AgentCatalogEntry("a", "A.", LlmStep("A", llm))]);

        var error = Assert.Throws<ArgumentException>(() =>
            new AgentCoordinatorStep("Second", principal, [new AgentCatalogEntry("b", "B.", LlmStep("B", llm))]));
        Assert.Contains("already the principal of another agent coordinator", error.Message, StringComparison.Ordinal);
    }
}
