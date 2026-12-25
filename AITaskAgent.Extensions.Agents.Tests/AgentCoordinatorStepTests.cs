using AITaskAgent.Agents.Events;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Core.Steps;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Constants;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Results;
using AITaskAgent.LLM.Steps;
using AITaskAgent.Observability;
using AITaskAgent.Observability.Events;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace AITaskAgent.Agents.Tests;

/// <summary>Smoke tests of <see cref="AgentCoordinatorStep"/> with scripted LLM services.</summary>
public sealed partial class AgentCoordinatorStepTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    private static TemplateLlmStep<StepResult<string>, LlmStringStepResult> LlmStep(string name, ScriptedLlmService llm) =>
        new(name, LlmAgent.FromProfile(new LlmProfile { Provider = new LlmProvider { Service = llm }, Model = "test-model" }),
            promptTemplateString: "{{ input }}", systemTemplateString: name);

    /// <summary>
    /// The principal: on its first turn it launches the agents given; after a tool result that says "running" it ends
    /// the turn; on a message about finished processes it reads them all; after reading, it answers with what it read.
    /// </summary>
    private static ScriptedLlmService Principal(params (string Tool, string Task)[] launches) => new((request, _) =>
    {
        var messages = request.Conversation.History.Messages;
        var last = messages[^1];
        if (last.Role == LlmConstants.MessageRoles.Tool)
        {
            return Task.FromResult(last.Content!.Contains("\"status\":\"running\"", StringComparison.Ordinal)
                ? ScriptedLlmService.Text("launched")
                : ScriptedLlmService.Text("FINAL " + last.Content));
        }

        if (last.Content!.Contains("[Agent processes finished]", StringComparison.Ordinal))
        {
            var ids = ProcessId().Matches(last.Content).Select(m => m.Groups[1].Value).Distinct();
            return Task.FromResult(ScriptedLlmService.ToolCalls(
                (AgentToolNames.ReadResults, new JObject { ["processIds"] = new JArray(ids) }.ToString())));
        }

        return Task.FromResult(ScriptedLlmService.ToolCalls(
            [.. launches.Select(l => (l.Tool, new JObject { ["task"] = l.Task }.ToString()))]));
    });

    [GeneratedRegex(@"Process (p-\d+)")]
    private static partial Regex ProcessId();

    private static IServiceProvider Services() => new ServiceCollection().AddAgentCoordination().BuildServiceProvider();

    [Fact]
    public async Task The_principal_launches_two_agents_is_woken_when_they_finish_reads_their_results_and_ends_with_its_answer()
    {
        var principalLlm = Principal(("agent_alpha", "task A"), ("agent_beta", "task B"));
        var alphaLlm = new ScriptedLlmService((_, _) => Task.FromResult(ScriptedLlmService.Text("result-a")));
        var betaLlm = new ScriptedLlmService((_, _) => Task.FromResult(ScriptedLlmService.Text("result-b")));

        var coordinator = new AgentCoordinatorStep(
            "Coordinator",
            LlmStep("Principal", principalLlm),
            [
                new AgentCatalogEntry("alpha", "Does A.", LlmStep("Alpha", alphaLlm)),
                new AgentCatalogEntry("beta", "Does B.", LlmStep("Beta", betaLlm))
            ],
            new AgentCoordinatorOptions { WakePolicy = AgentWakePolicy.AllCompleted });

        var context = new LlmPipelineContext(null, Services());
        var result = await new Pipeline().ExecuteAsync("flow", [coordinator], new StepResult<string>(new EmptyStep(), "do A and B"), context)
            .WaitAsync(Limit);

        Assert.False(result.HasError, result.Error?.OriginalException?.ToString() ?? result.Error?.Message);
        var answer = Assert.IsType<string>(result.Value);
        Assert.StartsWith("FINAL ", answer, StringComparison.Ordinal);
        Assert.Contains("result-a", answer, StringComparison.Ordinal);
        Assert.Contains("result-b", answer, StringComparison.Ordinal);

        // Two principal activations of two calls each (tool calls, then text), one call per agent.
        Assert.Equal(4, principalLlm.Calls);
        Assert.Equal(1, alphaLlm.Calls);
        Assert.Equal(1, betaLlm.Calls);

        // Each worker had a conversation of its own, not a clone of the principal's.
        Assert.Equal(["user:task A"], alphaLlm.Conversations.Single());
        Assert.False(AgentSession.TryGet(context, out _));
    }

    [Fact]
    public async Task A_sub_agent_that_asks_the_user_is_resumed_on_the_same_conversation_with_the_answer_posted_through_the_registry()
    {
        var principalLlm = Principal(("agent_asker", "pick a colour"));
        var askerLlm = new ScriptedLlmService((request, _) =>
        {
            var last = request.Conversation.History.Messages[^1];
            return Task.FromResult(last.Content == "pick a colour"
                ? ScriptedLlmService.ToolCalls((AgentToolNames.AskUser, """{"question": "Which colour?"}"""))
                : ScriptedLlmService.Text($"Colour: {last.Content}"));
        });

        var coordinator = new AgentCoordinatorStep(
            "Coordinator",
            LlmStep("Principal", principalLlm),
            [new AgentCatalogEntry("asker", "Asks the user.", LlmStep("Asker", askerLlm))]);

        var questions = new TaskCompletionSource<AgentQuestionEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var answered = new ConcurrentQueue<AgentAnsweredEvent>();
        await using var channel = new EventChannel();
        using var subscription = channel.Subscribe((e, _) =>
        {
            if (e is AgentQuestionEvent q) questions.TrySetResult(q);
            if (e is AgentAnsweredEvent a) answered.Enqueue(a);
            return Task.CompletedTask;
        });

        var services = Services();
        var registry = services.GetRequiredService<AgentFlowRegistry>();
        var context = new LlmPipelineContext(channel, services);
        var run = new Pipeline().ExecuteAsync("flow", [coordinator], new StepResult<string>(new EmptyStep(), "go"), context);

        var question = await questions.Task.WaitAsync(Limit);
        Assert.Equal(context.CorrelationId, question.CorrelationId);
        Assert.Equal("asker", question.AgentName);
        Assert.Equal("Which colour?", question.Question);
        Assert.Equal(AgentQuestionTarget.User, question.Target);

        var snapshot = registry.GetSnapshot(context.CorrelationId);
        Assert.NotNull(snapshot);
        var pending = Assert.Single(snapshot.PendingQuestions);
        Assert.Equal(question.QuestionId, pending.QuestionId);
        Assert.Equal(AgentProcessState.WaitingUser, Assert.Single(snapshot.Processes).State);

        // An answer to a question the process is not waiting for is refused, not queued.
        Assert.False(registry.AnswerQuestion(context.CorrelationId, question.ProcessId, "q-unknown", "red"));
        Assert.True(registry.AnswerQuestion(context.CorrelationId, question.ProcessId, question.QuestionId, "blue"));
        Assert.False(registry.AnswerQuestion(context.CorrelationId, question.ProcessId, question.QuestionId, "green"));

        var result = await run.WaitAsync(Limit);

        Assert.False(result.HasError, result.Error?.OriginalException?.ToString() ?? result.Error?.Message);
        Assert.Contains("Colour: blue", Assert.IsType<string>(result.Value), StringComparison.Ordinal);
        Assert.Equal(2, askerLlm.Calls);

        // The second activation continued the first one's conversation: the task, the question, then the answer.
        var resumed = askerLlm.Conversations.Last();
        Assert.Equal("user:pick a colour", resumed[0]);
        Assert.Contains(resumed, m => m.StartsWith("assistant:", StringComparison.Ordinal) && m.Contains("Which colour?", StringComparison.Ordinal));
        Assert.Equal("user:blue", resumed[^1]);
        Assert.Contains(answered, a => a.QuestionId == question.QuestionId);
        Assert.Empty(registry.ActiveFlowIds);
    }

    [Fact]
    public async Task Cancelling_the_run_cancels_and_awaits_every_worker()
    {
        var principalLlm = Principal(("agent_slow", "wait 1"), ("agent_slow", "wait 2"));
        var slowLlm = new ScriptedLlmService(async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return ScriptedLlmService.Text("never");
        });

        var coordinator = new AgentCoordinatorStep(
            "Coordinator",
            LlmStep("Principal", principalLlm),
            [new AgentCatalogEntry("slow", "Never finishes.", LlmStep("Slow", slowLlm))]);

        var started = 0;
        var bothStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var channel = new EventChannel();
        using var subscription = channel.Subscribe((e, _) =>
        {
            if (e is AgentStartedEvent && Interlocked.Increment(ref started) == 2) bothStarted.TrySetResult();
            return Task.CompletedTask;
        });

        using var cts = new CancellationTokenSource();
        var context = new LlmPipelineContext(channel, Services());
        var run = new Pipeline().ExecuteAsync("flow", [coordinator], new StepResult<string>(new EmptyStep(), "go"), context,
            cancellationToken: cts.Token);

        await bothStarted.Task.WaitAsync(Limit);
        Assert.True(AgentSession.TryGet(context, out var session));
        Assert.Equal(2, session.GetSnapshot().RunningWorkers);

        await cts.CancelAsync();
        try
        {
            var result = await run.WaitAsync(Limit);
            Assert.True(result.HasError);
        }
        catch (OperationCanceledException)
        {
            // Either way the run ended: what matters is what it left behind.
        }

        var snapshot = session.GetSnapshot();
        Assert.True(snapshot.IsClosed);
        Assert.Equal(0, snapshot.RunningWorkers);
        Assert.Equal(2, snapshot.Processes.Count);
        Assert.All(snapshot.Processes, p => Assert.Equal(AgentProcessState.Cancelled, p.State));
        Assert.False(AgentSession.TryGet(context, out _));
    }
}
