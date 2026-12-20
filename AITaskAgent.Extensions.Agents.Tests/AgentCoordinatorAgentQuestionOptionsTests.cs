using AITaskAgent.LLM.Constants;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.Observability;
using Newtonsoft.Json.Linq;

namespace AITaskAgent.Agents.Tests;

/// <summary>
/// The options of the question a sub-agent asks the user with <c>ask_user</c>: they travel with the question (event,
/// snapshot, saved state) and stay in the agent's conversation; the answer is free text.
/// </summary>
public sealed partial class AgentCoordinatorStepTests
{
    private static readonly string[] ToneOptions = ["Formal", "Friendly"];

    /// <summary>An agent that asks the user its tone with two options and then answers with what it was told.</summary>
    private static ScriptedLlmService AsksTheToneWithOptions() => new((request, _) =>
    {
        var last = request.Conversation.History.Messages[^1].Content;
        return Task.FromResult(last == "ask-task"
            ? ScriptedLlmService.ToolCalls((AgentToolNames.AskUser, """{"question": "Which tone?", "options": ["Formal", "Friendly"]}"""))
            : ScriptedLlmService.Text($"got:{last}"));
    });

    [Fact]
    public async Task A_question_of_an_agent_to_the_user_with_options_carries_them_in_its_event_and_in_the_snapshot_and_the_agent_goes_on_with_the_answer()
    {
        var askerLlm = AsksTheToneWithOptions();
        var coordinator = Coordinator(Principal(("agent_asker", "ask-task")), null, ("asker", askerLlm));

        await using var events = new EventLog();
        var context = new LlmPipelineContext(events.Channel, Services());
        var run = Run(coordinator, context);

        var question = await events.Question("asker");
        Assert.Equal(("Which tone?", AgentQuestionTarget.User), (question.Question, question.Target));
        Assert.Equal(ToneOptions, question.Options);

        Assert.True(AgentSession.TryGet(context, out var session));
        var pending = Assert.Single(session.GetSnapshot().PendingQuestions);
        Assert.Equal((question.QuestionId, "Which tone?"), (pending.QuestionId, pending.Question));
        Assert.Equal(ToneOptions, pending.Options);

        // The answer is free text: it is not checked against what was offered.
        Assert.True(session.AnswerQuestion(question.ProcessId, question.QuestionId, "neither: a neutral one"));
        var result = await run.WaitAsync(Limit);

        Assert.False(result.HasError, Error(result));
        Assert.Contains("got:neither: a neutral one", Assert.IsType<string>(result.Value), StringComparison.Ordinal);

        // The turn that asked ended with the question and what it offered, listed as the principal's question lists
        // them, and the answer follows it in the same conversation.
        var conversation = askerLlm.Conversations.Last();
        Assert.Equal("user:ask-task", conversation[0]);
        Assert.Contains(
            $"assistant:Question {question.QuestionId} sent to the user: Which tone?\nOptions:\n- Formal\n- Friendly\n" +
            "This turn ends here; the answer will arrive as the next message.",
            conversation);
        Assert.Equal("user:neither: a neutral one", conversation[^1]);
    }

    [Fact]
    public async Task Options_of_an_agent_question_with_one_or_five_alternatives_or_an_empty_one_get_an_error_text_and_the_turn_goes_on()
    {
        string[] attempts =
        [
            """{"question": "Which tone?", "options": ["Formal"]}""",
            """{"question": "Which tone?", "options": ["A", "B", "C", "D", "E"]}""",
            """{"question": "Which tone?", "options": ["Formal", " "]}""",
        ];

        // One attempt per call of the same turn: each call sees the error text of the previous attempts as tool results.
        var askerLlm = new ScriptedLlmService((request, _) =>
        {
            int made = request.Conversation.History.Messages.Count(m => m.Role == LlmConstants.MessageRoles.Tool);
            return Task.FromResult(made < attempts.Length
                ? ScriptedLlmService.ToolCalls((AgentToolNames.AskUser, attempts[made]))
                : ScriptedLlmService.Text("done without asking"));
        });
        var coordinator = Coordinator(Principal(("agent_asker", "ask-task")), null, ("asker", askerLlm));

        var result = await Run(coordinator, new LlmPipelineContext(null, Services())).WaitAsync(Limit);

        // No question was recorded: nothing cut the turn, which went on to its fourth call and completed the process
        // with what the agent wrote, with nobody answering anything.
        Assert.False(result.HasError, Error(result));
        Assert.Contains("done without asking", Assert.IsType<string>(result.Value), StringComparison.Ordinal);
        Assert.Equal(4, askerLlm.Calls);
        Assert.Equal(
            [
                "tool:Error: 'options' takes 2 to 4 alternatives (1 given). Leave it out for an open question.",
                "tool:Error: 'options' takes 2 to 4 alternatives (5 given). Leave it out for an open question.",
                "tool:Error: 'options' must be an array of non-empty strings, or be left out.",
            ],
            askerLlm.Conversations.Last().Where(m => m.StartsWith("tool:", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task The_options_of_an_agent_question_survive_the_save_and_the_restore_and_a_state_saved_without_them_restores_as_an_open_question()
    {
        var askerLlm = AsksTheToneWithOptions();
        var coordinator = Coordinator(Principal(("agent_asker", "ask-task")), new AgentCoordinatorOptions { IdleTimeout = Idle }, ("asker", askerLlm));

        await using var channel = new EventChannel();
        var (services, storage) = ServicesWithStorage(channel);
        using var _ = storage;
        var context = new LlmPipelineContext(channel, services);

        static JObject SavedQuestion(LlmPipelineContext stored) => Assert.IsAssignableFrom<JObject>(Assert.IsAssignableFrom<JObject>(
            Assert.Single(stored.Metadata, m => m.Key.StartsWith("__agent_coordinator_state_", StringComparison.Ordinal)).Value)["processes"]![0]!["question"]);

        var first = await Run(coordinator, context).WaitAsync(Limit);
        Assert.Equal(AgentCoordinatorStep.RestSuspendMarker, first.SuspendInfo);
        var pending = Assert.Single(AgentCoordinatorStep.GetRestSnapshot(first)!.PendingQuestions);
        Assert.Equal(ToneOptions, pending.Options);

        // What the storage holds, read from its file: the options are in the saved state and in the snapshot of the
        // suspended result.
        var loaded = await Load(storage, context);
        Assert.Equal(AgentSession.StateVersion, (int)Assert.IsAssignableFrom<JObject>(
            Assert.Single(loaded.Metadata, m => m.Key.StartsWith("__agent_coordinator_state_", StringComparison.Ordinal)).Value)["version"]!);
        Assert.Equal(ToneOptions, SavedQuestion(loaded)["options"]!.ToObject<string[]>());
        Assert.Equal(ToneOptions, Assert.Single(AgentCoordinatorStep.GetRestSnapshot(loaded.StepResults["Coordinator"])!.PendingQuestions).Options);

        // A session restored from that text still has them: an answer that fits nothing leaves the flow waiting, and it
        // closes again with the question as it was.
        var again = await Resume(coordinator, loaded, new AgentQuestionAnswer("p-1", "q-00000000", "Formal"));
        Assert.Equal(AgentCoordinatorStep.RestSuspendMarker, again.SuspendInfo);
        var restored = Assert.Single(AgentCoordinatorStep.GetRestSnapshot(again)!.PendingQuestions);
        Assert.Equal((pending.QuestionId, "Which tone?"), (restored.QuestionId, restored.Question));
        Assert.Equal(ToneOptions, restored.Options);

        // A state written before the questions of the processes carried options has no such field: same version,
        // restored as an open question.
        var older = await Load(storage, context);
        Assert.True(SavedQuestion(older).Remove("options"));
        var open = await Resume(coordinator, older, new AgentQuestionAnswer("p-1", "q-00000000", "Formal"));
        Assert.Equal(AgentCoordinatorStep.RestSuspendMarker, open.SuspendInfo);
        Assert.Empty(Assert.Single(AgentCoordinatorStep.GetRestSnapshot(open)!.PendingQuestions).Options);
        Assert.Equal(1, askerLlm.Calls);

        // And the answer still re-activates the same process on its conversation.
        var resumed = await Resume(coordinator, await Load(storage, context), new AgentQuestionAnswer("p-1", pending.QuestionId, "Formal"));
        Assert.False(resumed.HasError, Error(resumed));
        Assert.Null(resumed.SuspendInfo);
        Assert.Equal(2, askerLlm.Calls);
        Assert.Contains("got:Formal", Assert.IsType<string>(resumed.Value), StringComparison.Ordinal);
    }
}
