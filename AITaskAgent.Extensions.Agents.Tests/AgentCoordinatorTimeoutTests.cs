using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Core.Steps;
using AITaskAgent.LLM.Conversation.Context;
using Newtonsoft.Json.Linq;
using System.Collections.Concurrent;

namespace AITaskAgent.Agents.Tests;

/// <summary>
/// The coordinator step with a finite timeout: when it expires the step is not cut. The flow drains (what is running
/// finishes, nothing new starts), is closed keeping its state and the run ends suspended and resumable.
/// </summary>
public sealed partial class AgentCoordinatorStepTests
{
    private static readonly TimeSpan StepLimit = TimeSpan.FromMilliseconds(300);

    /// <summary>Gives the coordinator a finite timeout; the task completes, with the session, when its drain has started.</summary>
    private static Task<AgentSession> Draining(AgentCoordinatorStep coordinator)
    {
        var draining = new TaskCompletionSource<AgentSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        coordinator.Timeout = StepLimit;
        coordinator.TimeoutExpired = session => draining.TrySetResult(session);
        return draining.Task.WaitAsync(Limit);
    }

    private static JObject SavedState(LlmPipelineContext loaded) => Assert.IsAssignableFrom<JObject>(
        Assert.Single(loaded.Metadata, m => m.Key.StartsWith("__agent_coordinator_state_", StringComparison.Ordinal)).Value);

    /// <summary>
    /// Runs a flow whose step runs out of time while a worker is working: the principal launched it and ended its
    /// turn, the timeout expired, and only then the worker finished.
    /// </summary>
    private static async Task<(AgentCoordinatorStep Coordinator, LlmPipelineContext Context, IStepResult Result, ConcurrentQueue<string> Inputs)>
        CloseOnTimeout(IServiceProvider services)
    {
        var entered = NewSignal();
        var release = NewSignal();
        var inputs = new ConcurrentQueue<string>();
        var principal = PrincipalWith(inputs, [("agent_worker", "work")],
            onInput: content => content.Contains("[Agent processes finished]", StringComparison.Ordinal)
                ? ScriptedLlmService.ToolCalls((AgentToolNames.ReadResults, """{"processIds": ["p-1"]}"""))
                : null);
        var coordinator = Coordinator(principal, null, ("worker", Gated("worker-result", entered, release)));
        var draining = Draining(coordinator);
        var context = new LlmPipelineContext(null, services);
        var run = Run(coordinator, context);

        // The time is up with the worker in the middle of its turn: the step is still running, and so is the worker.
        await entered.Task.WaitAsync(Limit);
        var session = await draining;
        Assert.False(run.IsCompleted);
        Assert.Equal((false, 1), (session.GetSnapshot().IsClosed, session.GetSnapshot().RunningWorkers));

        // Nothing would read a message in this run: it is refused, for the host to resume the flow with it.
        Assert.False(session.PostUserMessage("late"));

        release.TrySetResult();
        return (coordinator, context, await run.WaitAsync(Limit), inputs);
    }

    // a --------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_step_timeout_with_a_worker_running_lets_it_finish_and_ends_the_run_suspended_with_its_completion_pending()
    {
        await using var channel = new AITaskAgent.Observability.EventChannel();
        var (services, storage) = ServicesWithStorage(channel);
        using var _ = storage;

        var (_, context, result, inputs) = await CloseOnTimeout(services);

        // Not a timeout error: the step returned by itself, suspended, and says why it was closed.
        Assert.False(result.HasError, Error(result));
        Assert.Equal(AgentCoordinatorStep.RestSuspendMarker, result.SuspendInfo);
        var closed = AgentCoordinatorStep.GetRestSnapshot(result);
        Assert.NotNull(closed);
        Assert.Equal((true, AgentCloseReason.StepTimeout), (closed.IsClosed, closed.CloseReason));
        Assert.Null(closed.PrincipalQuestion);
        Assert.Empty(closed.PendingQuestions);

        // The worker was not cut: it finished its turn. The principal was not woken with it: its time was up.
        Assert.Equal(("p-1", AgentProcessState.Completed), (Assert.Single(closed.Processes).ProcessId, closed.Processes[0].State));
        Assert.Single(inputs);
        Assert.False(AgentSession.TryGet(context, out var _));

        // What the storage holds: the process with its result, and its completion still pending for the principal.
        Assert.Equal((1, 0), (storage.Saves, storage.Deletes));
        var state = SavedState(await Load(storage, context));
        Assert.Equal("timeout", (string?)state["reason"]);
        var process = Assert.Single(state["processes"]!);
        Assert.Equal(("p-1", "Completed", "worker-result"), ((string?)process["processId"], (string?)process["state"], (string?)process["result"]));
        Assert.Equal(["p-1"], state["pendingFinished"]!.Values<string>());
    }

    // b --------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Resuming_a_flow_closed_by_the_step_timeout_with_no_message_wakes_the_principal_with_what_was_pending_and_ends_the_flow()
    {
        await using var channel = new AITaskAgent.Observability.EventChannel();
        var (services, storage) = ServicesWithStorage(channel);
        using var _ = storage;

        var (coordinator, context, _, inputs) = await CloseOnTimeout(services);
        var loaded = await Load(storage, context);

        // Resumed just to go on: there is no question to answer and the host has no message.
        coordinator.Timeout = Limit;
        var resumed = await Resume<string?>(coordinator, loaded, null);

        // The principal was woken with the completion that was pending, read the result by the same process id and ended.
        Assert.False(resumed.HasError, Error(resumed));
        Assert.Null(resumed.SuspendInfo);
        Assert.Equal(2, inputs.Count);
        var woken = inputs.Last();
        Assert.StartsWith("[Agent processes finished]", woken, StringComparison.Ordinal);
        Assert.Contains("Process p-1 (agent 'worker') finished with status 'completed'", woken, StringComparison.Ordinal);
        var final = Assert.IsType<string>(resumed.Value);
        Assert.Contains("\"processId\":\"p-1\"", final, StringComparison.Ordinal);
        Assert.Contains("\"result\":\"worker-result\"", final, StringComparison.Ordinal);

        // A flow that ended is not resumable.
        Assert.False(storage.Has(loaded.CorrelationId));
        Assert.False(PipelineResume.IsSuspended(loaded));
    }

    // c --------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_step_timeout_in_the_middle_of_an_activation_of_the_principal_waits_for_it_and_keeps_what_it_did()
    {
        var entered = NewSignal();
        var release = NewSignal();
        var principalLlm = new ScriptedLlmService(async (_, ct) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
            return ScriptedLlmService.ToolCalls((AgentToolNames.AskUser, AskFormat));
        });
        var coordinator = Coordinator(principalLlm, null, ("worker", Immediate("never launched")));
        var draining = Draining(coordinator);
        var run = Run(coordinator, new LlmPipelineContext(null, Services()));

        // The time is up while the principal is in its turn: the turn is not cut, and the step waits for it.
        await entered.Task.WaitAsync(Limit);
        var session = await draining;
        Assert.False(run.IsCompleted);
        Assert.False(session.GetSnapshot().IsClosed);

        release.TrySetResult();
        var result = await run.WaitAsync(Limit);

        // The turn ended as it wanted, asking the user, and the flow was closed with that question open.
        Assert.False(result.HasError, Error(result));
        Assert.Equal(AgentCoordinatorStep.RestSuspendMarker, result.SuspendInfo);
        Assert.Equal("Which format?", result.Value);
        var closed = AgentCoordinatorStep.GetRestSnapshot(result)!;
        Assert.Equal(AgentCloseReason.StepTimeout, closed.CloseReason);
        Assert.Equal("Which format?", closed.PrincipalQuestion?.Question);
        Assert.Equal((1, 1), (principalLlm.Calls, closed.PrincipalActivations));
    }

    // d --------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_step_timeout_of_a_flow_at_rest_with_a_question_open_closes_it_as_the_idle_timeout_does()
    {
        var principalLlm = new ScriptedLlmService((request, _) =>
        {
            var input = request.Conversation.History.Messages[^1].Content ?? "";
            return Task.FromResult(input.StartsWith("[User message]", StringComparison.Ordinal)
                ? ScriptedLlmService.Text("FINAL " + input)
                : ScriptedLlmService.ToolCalls((AgentToolNames.AskUser, AskFormat)));
        });

        // No idle timeout: only the step's own limit closes this flow.
        var coordinator = Coordinator(principalLlm, null, ("worker", Immediate("never launched")));
        var draining = Draining(coordinator);

        await using var log = new PrincipalQuestionLog();
        var (services, storage) = ServicesWithStorage(log.Channel);
        using var _ = storage;
        var context = new LlmPipelineContext(log.Channel, services);

        var result = await Run(coordinator, context).WaitAsync(Limit);
        var asked = await log.Asked;
        var session = await draining;

        // Suspended with the question, as at rest; the save of the run replaced the one made when the principal asked.
        Assert.False(result.HasError, Error(result));
        Assert.Equal(AgentCoordinatorStep.RestSuspendMarker, result.SuspendInfo);
        Assert.Equal("Which format?", result.Value);
        var closed = AgentCoordinatorStep.GetRestSnapshot(result)!;
        Assert.Equal((true, AgentCloseReason.StepTimeout), (closed.IsClosed, closed.CloseReason));
        Assert.Equal(asked.QuestionId, closed.PrincipalQuestion?.QuestionId);
        Assert.Equal((2, 0), (storage.Saves, storage.Deletes));
        Assert.False(session.PostUserMessage("Summary"));

        // And it is resumed in the same way: the refused message answers the question.
        coordinator.Timeout = Limit;
        var resumed = await Resume(coordinator, await Load(storage, context), "Summary");

        Assert.False(resumed.HasError, Error(resumed));
        Assert.Equal("FINAL [User message]\nSummary", Assert.IsType<string>(resumed.Value).ReplaceLineEndings("\n"));
        Assert.Equal((asked.QuestionId, "Summary"), ((await log.Answered).QuestionId, (await log.Answered).Answer));
        Assert.False(storage.Has(context.CorrelationId));
    }

    // e --------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_run_being_cut_while_the_step_drains_cuts_everything_and_leaves_what_the_storage_already_had()
    {
        var entered = NewSignal();
        var coordinator = Coordinator(LaunchesAndAsks(new()), null, ("worker", Hanging(entered)));
        var draining = Draining(coordinator);

        await using var log = new PrincipalQuestionLog();
        var (services, storage) = ServicesWithStorage(log.Channel);
        using var _ = storage;
        var context = new LlmPipelineContext(log.Channel, services);

        // The run's token is one for the step, whether the run times out or its caller cancels it.
        using var cts = new CancellationTokenSource();
        var run = new Pipeline().ExecuteAsync("flow", [coordinator], new StepResult<string>(new EmptyStep(), "go"), context, cancellationToken: cts.Token);

        // The principal asked (its question is saved) and the step's time is up with a worker that will not finish.
        await storage.Saved(1);
        await entered.Task.WaitAsync(Limit);
        var session = await draining;
        Assert.False(run.IsCompleted);
        Assert.Equal((false, 1), (session.GetSnapshot().IsClosed, session.GetSnapshot().RunningWorkers));

        await cts.CancelAsync();
        try
        {
            Assert.True((await run.WaitAsync(Limit)).HasError);
        }
        catch (OperationCanceledException)
        {
            // Either way the run is over.
        }

        // A hard cut, as without the drain: the worker was cancelled and nothing was closed keeping its state.
        var snapshot = session.GetSnapshot();
        Assert.Equal((true, 0, null), (snapshot.IsClosed, snapshot.RunningWorkers, snapshot.CloseReason));
        Assert.Equal(AgentProcessState.Cancelled, Assert.Single(snapshot.Processes).State);
        Assert.False(AgentSession.TryGet(context, out var _));

        // The save made when the principal asked is still there, and it is the only one.
        Assert.Equal((1, 0), (storage.Saves, storage.Deletes));
        Assert.Equal("question", (string?)SavedState(await Load(storage, context))["reason"]);
    }
}
