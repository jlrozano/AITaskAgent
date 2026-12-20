using AITaskAgent.LLM.Conversation.Context;
using System.Collections.Concurrent;

namespace AITaskAgent.Agents.Tests;

/// <summary><c>cancel_agent</c> by the name of the agent: stopped, not found, already finished, ambiguous.</summary>
public sealed partial class AgentCoordinatorStepTests
{
    private static async Task WaitUntil(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(Limit);
        while (!condition())
        {
            await Task.Delay(10, timeout.Token);
        }
    }

    [Fact]
    public async Task cancel_agent_by_agent_name_stops_its_process_with_the_reason_and_the_same_cancelled_event_as_cancel()
    {
        var entered = NewSignal();
        var inputs = new ConcurrentQueue<string>();
        var principalLlm = PrincipalWith(inputs, [("agent_worker", "hang")],
            onInput: content => content.Contains("[User message", StringComparison.Ordinal)
                ? CallTool(AgentToolNames.Cancel, ("agent", "Worker"), ("reason", "the user asked"))
                : null);
        var coordinator = Coordinator(principalLlm, null, ("worker", Hanging(entered)));

        await using var events = new EventLog();
        var context = new LlmPipelineContext(events.Channel, Services());
        var run = Run(coordinator, context);

        await entered.Task.WaitAsync(Limit);
        Assert.True(AgentSession.TryGet(context, out var session));
        Assert.True(session.PostUserMessage("stop the worker"));
        var completed = await events.Completed("worker");
        var result = await run.WaitAsync(Limit);

        Assert.False(result.HasError, Error(result));
        Assert.StartsWith("tool: Process p-1 is being cancelled", (string)result.Value!, StringComparison.Ordinal);
        Assert.Equal(("p-1", AgentProcessState.Cancelled), (completed.ProcessId, completed.Status));
        Assert.Equal("cancelled by the coordinator: the user asked", completed.ErrorMessage);
        var info = Process(session, "p-1");
        Assert.Equal((AgentProcessState.Cancelled, "cancelled by the coordinator: the user asked"), (info.State, info.Error));
        Assert.DoesNotContain(inputs, i => i.Contains("[Agent processes finished]", StringComparison.Ordinal));
    }

    [Fact]
    public async Task cancel_agent_answers_ambiguous_not_found_and_already_finished_and_resolves_a_name_once_it_is_unique()
    {
        var principalLlm = PrincipalWith(new ConcurrentQueue<string>(), [("agent_worker", "one"), ("agent_worker", "two")]);
        var coordinator = Coordinator(principalLlm, null, ("worker", Hanging(NewSignal())));

        await using var events = new EventLog();
        var context = new LlmPipelineContext(events.Channel, Services());
        var run = Run(coordinator, context);

        AgentSession? session = null;
        await WaitUntil(() => AgentSession.TryGet(context, out session) && session.GetSnapshot().RunningWorkers == 2);

        // Two live processes of the agent: the candidates, to choose by id.
        var ambiguous = await session!.CancelAsync(null, "worker");
        Assert.StartsWith("Error: the agent 'worker' has 2 live processes", ambiguous, StringComparison.Ordinal);
        Assert.Contains("p-1 (worker, running, task: one)", ambiguous, StringComparison.Ordinal);
        Assert.Contains("p-2 (worker, running, task: two)", ambiguous, StringComparison.Ordinal);

        // No such agent, no such process: nothing is stopped, and the live ones are listed.
        var unknownAgent = await session.CancelAsync(null, "nobody");
        Assert.StartsWith("Error: no process of an agent named 'nobody' in this flow. The live processes are: p-1", unknownAgent, StringComparison.Ordinal);
        Assert.Equal("Error: unknown process id 'p-9'.", await session.CancelAsync("p-9"));
        Assert.StartsWith("Error: name the process to stop", await session.CancelAsync(null, " "), StringComparison.Ordinal);
        Assert.Equal(2, session.GetSnapshot().RunningWorkers);

        Assert.StartsWith("Process p-1 is being cancelled", await session.CancelAsync("p-1"), StringComparison.Ordinal);
        Assert.Equal("p-1", (await events.Completed("worker")).ProcessId);
        Assert.Equal("Process p-1 already finished (cancelled); there is nothing to stop.", await session.CancelAsync("p-1"));

        // One live process left: the name is enough (and its launch tool too, ignoring case).
        Assert.StartsWith("Process p-2 is being cancelled", await session.CancelAsync(null, "AGENT_WORKER"), StringComparison.Ordinal);
        await WaitUntil(() => Process(session, "p-2").State == AgentProcessState.Cancelled);
        var finished = await session.CancelAsync(null, "worker");
        Assert.StartsWith("The agent 'worker' has no live process in this flow; there is nothing to stop.", finished, StringComparison.Ordinal);
        Assert.Contains("p-2 (worker, cancelled", finished, StringComparison.Ordinal);

        var result = await run.WaitAsync(Limit);
        Assert.False(result.HasError, Error(result));
    }

    [Fact]
    public async Task cancel_agent_without_a_process_or_an_agent_is_an_error_for_the_model()
    {
        var inputs = new ConcurrentQueue<string>();
        var principalLlm = PrincipalWith(inputs, [],
            onInput: _ => CallTool(AgentToolNames.Cancel, ("reason", "no target")));
        var coordinator = Coordinator(principalLlm, null, ("worker", Immediate("done")));

        var result = await Run(coordinator, new LlmPipelineContext(null, Services())).WaitAsync(Limit);

        Assert.False(result.HasError, Error(result));
        Assert.Equal("tool: Error: 'processId' or 'agent' is required.", result.Value);
    }
}
