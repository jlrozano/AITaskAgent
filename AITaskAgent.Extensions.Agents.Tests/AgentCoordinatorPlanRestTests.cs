using AITaskAgent.Agents.Events;
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.Observability.Events;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using System.Collections.Concurrent;

namespace AITaskAgent.Agents.Tests;

/// <summary>
/// A plan whose flow rests while a parallel block is in flight: one branch waits for the user, the other has finished
/// a step and is moving on to the next. The restored flow runs the plan again on the engine; these tests pin that this
/// never repeats an agent's work (no LLM call, no process launched twice), whichever side of the close the next step
/// fell on.
/// </summary>
public sealed partial class AgentCoordinatorStepTests
{
    /// <summary>
    /// Holds one step of one flow, before it runs, until the flow has been closed at rest: it opens, on purpose, the
    /// window in which a branch moves between two steps while the coordinator closes. The registry of middlewares is
    /// process-wide and has no unregister, so it lets everything else through and does nothing once used.
    /// </summary>
    private sealed class HoldStepUntilClosed(string flowId, string stepName, AgentFlowRegistry registry) : IPipelineMiddleware
    {
        private int _used;

        /// <summary>True once the step was held and the flow was seen closed before letting it go on.</summary>
        public bool HeldAcrossTheClose { get; private set; }

        public async Task<IStepResult> InvokeAsync(
            IStep step, IStepResult input, PipelineContext context, Func<CancellationToken, Task<IStepResult>> next, CancellationToken cancellationToken)
        {
            if (context.CorrelationId == flowId && step.Name == stepName && Interlocked.Exchange(ref _used, 1) == 0
                && registry.TryGetSession(flowId, out var session))
            {
                DateTime deadline = DateTime.UtcNow + Limit;
                while (DateTime.UtcNow < deadline && session.GetSnapshot().CloseReason == null)
                {
                    await Task.Delay(10, CancellationToken.None);
                }

                HeldAcrossTheClose = session.GetSnapshot().CloseReason != null;
            }

            return await next(cancellationToken);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_plan_resumed_after_a_rest_in_the_middle_of_a_parallel_block_runs_each_agent_step_once(bool closeBetweenSteps)
    {
        // asker = p-1.1 (one branch), alpha = p-1.2 then beta = p-1.3 (the other branch, in sequence), writer = p-1.4.
        var plan = PlanOf(
            Parallel(Agent("asker", "ask-task"), new JObject { ["type"] = "GroupStep", ["steps"] = new JArray(Agent("alpha", "first"), Agent("beta", "second")) }),
            Agent("writer", "write it"));
        var asker = AsksThenAnswers(AgentToolNames.AskUser);
        var alpha = Immediate("ALPHA-RESULT");
        var beta = Echo("beta");
        var writer = Echo("report");
        var coordinator = Coordinator(Planner(plan, new ConcurrentQueue<string>()),
            new AgentCoordinatorOptions { IdleTimeout = Idle, PlanConfirmation = PlanConfirmation.Never },
            ("asker", asker), ("alpha", alpha), ("beta", beta), ("writer", writer));

        await using var recorder = new Recorder();
        var (services, storage) = ServicesWithStorage(recorder.Channel);
        using var _ = storage;
        var context = new LlmPipelineContext(recorder.Channel, services);
        HoldStepUntilClosed? hold = null;
        if (closeBetweenSteps)
        {
            hold = new HoldStepUntilClosed(context.CorrelationId, "p-1.3", services.GetRequiredService<AgentFlowRegistry>());
            PipelineMiddlewareRegistry.Register(hold);
        }

        var first = await Run(coordinator, context).WaitAsync(Limit);
        Assert.Equal(AgentCoordinatorStep.RestSuspendMarker, first.SuspendInfo);
        var snapshot = AgentCoordinatorStep.GetRestSnapshot(first)!;
        var pending = Assert.Single(snapshot.PendingQuestions);
        Assert.Equal("p-1.1", pending.ProcessId);
        Assert.Equal(AgentProcessState.Completed, snapshot.Processes.Single(p => p.ProcessId == "p-1.2").State);
        Assert.Equal((1, 0), (alpha.Calls, writer.Calls));
        if (closeBetweenSteps)
        {
            // The flow closed while the branch moved from alpha to beta: beta had not started and does not start here.
            Assert.True(hold!.HeldAcrossTheClose, "the close did not happen while the step was held");
            Assert.DoesNotContain(snapshot.Processes, p => p.ProcessId == "p-1.3");
            Assert.Equal(0, beta.Calls);
        }

        var resumed = await Resume(coordinator, await Load(storage, context), new AgentQuestionAnswer("p-1.1", pending.QuestionId, "blue"));

        Assert.False(resumed.HasError, Error(resumed));
        Assert.Null(resumed.SuspendInfo);

        // Every agent ran its work once across both runs: the asker twice (its question and the answer), each other once.
        Assert.Equal((2, 1, 1, 1), (asker.Calls, alpha.Calls, beta.Calls, writer.Calls));
        await recorder.SettleAsync();
        var activations = recorder.Of<AgentStartedEvent>().GroupBy(e => e.ProcessId).ToDictionary(g => g.Key, g => g.Select(e => e.Activation).ToList());
        Assert.Equal([1, 2], activations["p-1.1"]);
        Assert.Equal([1], activations["p-1.2"]);
        Assert.Equal([1], activations["p-1.3"]);
        Assert.Equal([1], activations["p-1.4"]);
        Assert.Equal([1], activations["p-1"]);

        // The restored engine did enter alpha's step again, and found its process finished: it reused its result.
        Assert.Equal(2, recorder.Of<StepStartedEvent>().Count(e => e.StepName == "p-1.2"));
        Assert.Contains("ALPHA-RESULT", beta.Conversations.Single()[^1], StringComparison.Ordinal);
        var writerInput = writer.Conversations.Single()[^1];
        Assert.Contains("got:blue", writerInput, StringComparison.Ordinal);
        Assert.Contains("beta<", writerInput, StringComparison.Ordinal);
        Assert.Contains("report<", Assert.IsType<string>(resumed.Value), StringComparison.Ordinal);
    }
}
