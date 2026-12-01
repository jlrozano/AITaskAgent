using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.StepResults;
using Newtonsoft.Json.Linq;

namespace OddAgent.Tests;

/// <summary>
/// Continuity of a conversation across turns (only the workflow's JSON keys travel, never the model's history): a turn that ends in
/// <c>awaiting_user</c> leaves <c>context.pendingQuestion</c>; the next message is the reply and is stored in <c>context.userAnswers</c>
/// while <c>context.userMessage</c> stays the original request; <c>authorize</c> decides with <c>isNewRequest</c> whether the message
/// was really another request; a turn that ends in <c>done</c> clears the questions and answers.
/// </summary>
[Collection("OddFakePath")]
public sealed class OddConversationContinuityTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(3);

    private static JObject Out(IStepResult result)
    {
        Assert.False(result.HasError, result.Error?.Message);
        return (JObject)(result.Value as JToken ?? JToken.FromObject(result.Value!));
    }

    private static async Task<(OddHarness H, JObject First)> Start(OddScenario scenario, string message)
    {
        OddHarness h = new(scenario);
        await h.PrepareAsync();
        return (h, Out(await h.RunAsync(new JObject { ["message"] = message }).WaitAsync(Limit)));
    }

    private static async Task<JObject> Reply(OddHarness h, string message)
    {
        h.NextTurn();
        return Out(await h.RunAsync(new JObject { ["message"] = message }).WaitAsync(Limit));
    }

    private static JArray Answers(OddHarness h) => (JArray)(h.Meta("userAnswers") ?? new JArray());

    [Fact]
    public async Task An_awaiting_user_turn_leaves_the_pending_question_and_the_original_request()
    {
        (OddHarness h, JObject first) = await Start(new OddScenario { Intent = "ambiguous", NeedsFanOut = false }, "mejora esto");
        using (h)
        {
            Assert.Equal("awaiting_user", (string?)first["status"]);
            Assert.Equal(OddScenario.AmbiguousQuestion, (string?)h.Meta("pendingQuestion"));
            Assert.Equal("mejora esto", (string?)h.Meta("userMessage"));
            Assert.Empty(Answers(h));
        }
    }

    [Fact]
    public async Task The_reply_is_stored_with_its_question_and_the_original_request_is_kept()
    {
        (OddHarness h, _) = await Start(new OddScenario { Intent = "ambiguous", FollowUpIntent = "readonly", NeedsFanOut = false }, "mejora esto");
        using (h)
        {
            JObject second = await Reply(h, "solo explícamelo");

            Assert.Equal("done", (string?)second["status"]);
            string authorize = h.Llm.Of(OddCall.Authorize)[1].User;
            Assert.Contains("mejora esto", authorize, StringComparison.Ordinal);
            Assert.Contains(OddScenario.AmbiguousQuestion, authorize, StringComparison.Ordinal);
            Assert.Contains("solo explícamelo", authorize, StringComparison.Ordinal);
            // The readonly answerer sees the same information.
            string answer = h.Llm.Of(OddCall.AnswerReadonly)[0].User;
            Assert.Contains("mejora esto", answer, StringComparison.Ordinal);
            Assert.Contains(OddScenario.AmbiguousQuestion, answer, StringComparison.Ordinal);
            Assert.Contains("solo explícamelo", answer, StringComparison.Ordinal);
            Assert.Equal("mejora esto", (string?)h.Meta("userMessage"));
        }
    }

    [Fact]
    public async Task Every_prompt_that_reads_the_request_also_reads_the_answers()
    {
        // Reply turn that goes all the way through exploration, framing and planning.
        (OddHarness h, _) = await Start(new OddScenario { Intent = "ambiguous", FollowUpIntent = "change", NeedsFanOut = true }, "mejora esto");
        using (h)
        {
            Assert.Equal("done", (string?)(await Reply(h, "el validador de pedidos"))["status"]);
            foreach (OddCall kind in new[] { OddCall.Scout, OddCall.ExploreDocs, OddCall.ExploreCode, OddCall.ExploreTests, OddCall.Frame, OddCall.Plan })
            {
                string user = h.Llm.Of(kind)[0].User;
                Assert.Contains("el validador de pedidos", user, StringComparison.Ordinal);
                Assert.Contains(OddScenario.AmbiguousQuestion, user, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public async Task A_second_question_accumulates_answers_in_order()
    {
        (OddHarness h, _) = await Start(new OddScenario { Intent = "ambiguous", NeedsFanOut = false }, "mejora esto");
        using (h)
        {
            Assert.Equal("awaiting_user", (string?)(await Reply(h, "lo de los pedidos"))["status"]);
            Assert.Equal("awaiting_user", (string?)(await Reply(h, "el validador"))["status"]);

            JArray answers = Answers(h);
            Assert.Equal(["lo de los pedidos", "el validador"], answers.Select(a => (string)a["answer"]!));
            Assert.All(answers, a => Assert.Equal(OddScenario.AmbiguousQuestion, (string?)a["question"]));
            Assert.Equal("mejora esto", (string?)h.Meta("userMessage"));
            Assert.Equal(OddScenario.AmbiguousQuestion, (string?)h.Meta("pendingQuestion"));
            // The third classification sees both answers.
            Assert.Contains("lo de los pedidos", h.Llm.Of(OddCall.Authorize)[2].User, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_reply_flagged_as_a_new_request_drops_the_old_one_and_recalls_memory_for_the_new_one()
    {
        (OddHarness h, _) = await Start(new OddScenario { Intent = "ambiguous", FollowUpIntent = "readonly", FollowUpIsNewRequest = true, NeedsFanOut = false }, "mejora esto");
        using (h)
        {
            JObject second = await Reply(h, "¿cómo funciona el validador?");

            Assert.Equal("done", (string?)second["status"]);
            Assert.Equal("¿cómo funciona el validador?", (string?)h.Meta("userMessage"));
            Assert.Empty(Answers(h));
            Assert.Equal(3, h.Llm.Of(OddCall.Recall).Count);
            Assert.Contains("¿cómo funciona el validador?", h.Llm.Of(OddCall.Recall)[2].User, StringComparison.Ordinal);
            string answer = h.Llm.Of(OddCall.AnswerReadonly)[0].User;
            Assert.DoesNotContain("mejora esto", answer, StringComparison.Ordinal);
            Assert.DoesNotContain(OddScenario.AmbiguousQuestion, answer, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task The_flag_is_ignored_when_there_was_no_question()
    {
        // First message of a conversation: nothing to discard, no second recall, whatever the classifier says.
        (OddHarness h, JObject first) = await Start(new OddScenario { Intent = "readonly", FollowUpIsNewRequest = true, NeedsFanOut = false }, "¿cómo funciona?");
        using (h)
        {
            Assert.Equal("done", (string?)first["status"]);
            Assert.Single(h.Llm.Of(OddCall.Recall));

            // After a finished turn the next message is a new request, not a reply.
            Assert.Equal("done", (string?)(await Reply(h, "otra pregunta"))["status"]);
            Assert.Equal(2, h.Llm.Of(OddCall.Recall).Count);
            Assert.Equal("otra pregunta", (string?)h.Meta("userMessage"));
            Assert.Empty(Answers(h));
        }
    }

    [Fact]
    public async Task A_done_turn_clears_questions_and_answers_so_the_next_request_starts_clean()
    {
        (OddHarness h, _) = await Start(new OddScenario { Intent = "ambiguous", FollowUpIntent = "readonly", NeedsFanOut = false }, "mejora esto");
        using (h)
        {
            Assert.Equal("done", (string?)(await Reply(h, "solo explícamelo"))["status"]);
            Assert.Empty(Answers(h));
            Assert.True(h.Meta("pendingQuestion") is null or { Type: JTokenType.Null });

            // Next message: a plain new request (the scripted classifier keeps answering readonly).
            Assert.Equal("done", (string?)(await Reply(h, "otra cosa distinta"))["status"]);
            Assert.Equal("otra cosa distinta", (string?)h.Meta("userMessage"));
            string authorize = h.Llm.Of(OddCall.Authorize)[2].User;
            Assert.DoesNotContain("mejora esto", authorize, StringComparison.Ordinal);
            Assert.DoesNotContain("solo explícamelo", authorize, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task The_task_document_still_starts_with_the_literal_original_request_after_a_reply()
    {
        // large change after a question: check_doc demands L1 == the original request, not the user's answer.
        OddScenario scenario = new() { Message = "mejora esto", Intent = "ambiguous", FollowUpIntent = "change", Size = "large", Risk = "high", Tasks = 2, NeedsFanOut = false };
        (OddHarness h, _) = await Start(scenario, scenario.Message);
        using (h)
        {
            JObject second = await Reply(h, "el validador de pedidos");

            Assert.Equal("done", (string?)second["status"]);
            string taskDoc = (string)h.Meta("taskDoc")!;
            Assert.Contains("L1: mejora esto", File.ReadAllText(taskDoc), StringComparison.Ordinal);
            Assert.Equal("mejora esto", (string?)h.Meta("userMessage"));
            Assert.Equal(2, ((JArray)h.Meta("done")!).Count);
        }
    }

    [Fact]
    public async Task The_answer_to_a_decision_stays_visible_across_the_turns_that_follow()
    {
        // ask_decision is a SuspendStep; absorb_decision stores the answer in context.decision, and it travels with the other keys.
        OddScenario scenario = new() { Size = "large", Risk = "high", NeedsDecision = true, Tasks = 2, NeedsFanOut = false };
        OddHarness h = new(scenario);
        await h.PrepareAsync();
        using (h)
        {
            IStepResult suspended = await h.RunAsync().WaitAsync(Limit);
            Assert.IsType<AwaitingInputResult>(suspended);

            IStepResult resumed = await h.RunAsync(new JObject { ["choice"] = "Abono", ["comment"] = "" }).WaitAsync(Limit);
            Assert.Equal("done", (string?)Out(resumed)["status"]);
            Assert.Equal("Abono", (string?)h.Meta("decision")!["choice"]);

            h.NextTurn();
            Assert.Equal("Abono", (string?)h.Meta("decision")!["choice"]);
        }
    }
}
