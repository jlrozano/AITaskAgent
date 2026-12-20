using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Core.Steps;
using AITaskAgent.LLM.Constants;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.Observability;
using Microsoft.Extensions.DependencyInjection;
using System.Collections.Concurrent;

namespace AITaskAgent.Agents.Tests;

/// <summary>
/// Rest: the coordinator step's own timeout, the controlled close of a flow that only waits for the user, its saved
/// state and the resume from a context that went through a real storage.
/// </summary>
public sealed partial class AgentCoordinatorStepTests
{
    private static readonly TimeSpan Idle = TimeSpan.FromMilliseconds(150);

    /// <summary>A file storage in a folder of its own that lets a test wait for the n-th save.</summary>
    private sealed class StorageProbe(IEventChannel channel, IServiceProvider services) : IPipelineContextStorage, IDisposable
    {
        private readonly FilePipelineContextStorage _files = new(
            Path.Combine(Path.GetTempPath(), "agents-rest-" + Guid.NewGuid().ToString("N")[..8]),
            () => new LlmPipelineContext(channel, services));

        private readonly ConcurrentDictionary<int, TaskCompletionSource> _saves = new();
        private int _saved;
        private int _deleted;

        public int Saves => Volatile.Read(ref _saved);

        public int Deletes => Volatile.Read(ref _deleted);

        /// <summary>Completes when the n-th save is on disk.</summary>
        public Task Saved(int n) => Save(n).Task.WaitAsync(Limit);

        public bool Has(string flowId) => File.Exists(_files.GetFilePath(flowId));

        public async Task SaveAsync(string correlationId, PipelineContext context, CancellationToken cancellationToken)
        {
            await _files.SaveAsync(correlationId, context, cancellationToken);
            Save(Interlocked.Increment(ref _saved)).TrySetResult();
        }

        public Task<PipelineContext?> LoadAsync(string correlationId, CancellationToken cancellationToken) => _files.LoadAsync(correlationId, cancellationToken);

        public Task DeleteAsync(string correlationId, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _deleted);
            return _files.DeleteAsync(correlationId, cancellationToken);
        }

        public Task ClearAsync(CancellationToken cancellationToken) => _files.ClearAsync(cancellationToken);

        public void Dispose() => Directory.Delete(_files.Directory, recursive: true);

        private TaskCompletionSource Save(int n) => _saves.GetOrAdd(n, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));
    }

    /// <summary>
    /// Services with a file storage. The channel is registered too: a pipeline disposes, when its run ends, a channel
    /// that is not the registered one, and these flows are listened to across two runs.
    /// </summary>
    private static (IServiceProvider Services, StorageProbe Storage) ServicesWithStorage(IEventChannel channel)
    {
        var services = new ServiceCollection().AddAgentCoordination()
            .AddSingleton(channel)
            .AddSingleton<IPipelineContextStorage>(sp => new StorageProbe(channel, sp))
            .BuildServiceProvider();
        return (services, (StorageProbe)services.GetRequiredService<IPipelineContextStorage>());
    }

    /// <summary>The context of a flow as the storage has it: read from its file, never the object the run used.</summary>
    private static async Task<LlmPipelineContext> Load(StorageProbe storage, LlmPipelineContext original)
    {
        var loaded = Assert.IsType<LlmPipelineContext>(await storage.LoadAsync(original.CorrelationId, CancellationToken.None));
        Assert.NotSame(original, loaded);
        Assert.NotSame(original.Conversation, loaded.Conversation);
        Assert.True(PipelineResume.IsSuspended(loaded));
        Assert.Equal("Coordinator", PipelineResume.GetSuspendedStepPath(loaded));
        return loaded;
    }

    private static Task<IStepResult> Resume<T>(AgentCoordinatorStep coordinator, LlmPipelineContext context, T response) =>
        new Pipeline().ExecuteAsync("flow", [coordinator], new StepResult<T>(new EmptyStep("Host"), response), context).WaitAsync(Limit);

    /// <summary>
    /// A principal that launches <c>agent_worker</c> and asks the user in its first turn, only notes that the worker
    /// finished, reads the worker's result when the user's message arrives and ends with what it read.
    /// </summary>
    private static ScriptedLlmService LaunchesAndAsks(ConcurrentQueue<string> inputs) => new((request, _) =>
    {
        var last = request.Conversation.History.Messages[^1];
        var content = last.Content ?? "";
        if (last.Role == LlmConstants.MessageRoles.Tool)
        {
            return Task.FromResult(ScriptedLlmService.Text("FINAL " + content));
        }

        inputs.Enqueue(content);
        if (content.StartsWith("[User message]", StringComparison.Ordinal))
        {
            return Task.FromResult(ScriptedLlmService.ToolCalls((AgentToolNames.ReadResults, """{"processIds": ["p-1"]}""")));
        }

        return Task.FromResult(content.Contains("[Agent processes finished]", StringComparison.Ordinal)
            ? ScriptedLlmService.Text("noted")
            : ScriptedLlmService.ToolCalls(("agent_worker", """{"task": "work"}"""), (AgentToolNames.AskUser, AskFormat)));
    });

    // a --------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_coordinator_step_has_no_timeout_of_its_own_and_outlasts_the_default_step_timeout()
    {
        var entered = NewSignal();
        var release = NewSignal();
        var principal = LlmStep("Principal", Principal(("agent_slow", "wait")));
        var slow = LlmStep("Slow", Gated("slow-result", entered, release));
        principal.Timeout = slow.Timeout = Limit;
        var coordinator = new AgentCoordinatorStep("Coordinator", principal, [new AgentCatalogEntry("slow", "Takes its time.", slow)]);
        Assert.Equal(Timeout.InfiniteTimeSpan, coordinator.Timeout);

        // Any step without a timeout of its own is cut at 200 ms by this pipeline; the coordinator is not one of them.
        var stepTimeout = TimeSpan.FromMilliseconds(200);
        var run = new Pipeline(defaultStepTimeout: stepTimeout).ExecuteAsync(
            "flow", [coordinator], new StepResult<string>(new EmptyStep(), "go"), new LlmPipelineContext(null, Services()));

        await entered.Task.WaitAsync(Limit);
        await Task.Delay(stepTimeout * 3);
        Assert.False(run.IsCompleted);

        release.TrySetResult();
        var result = await run.WaitAsync(Limit);
        Assert.False(result.HasError, Error(result));
        Assert.Contains("slow-result", Assert.IsType<string>(result.Value), StringComparison.Ordinal);
    }

    // b, c -----------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Runs a flow until the coordinator closes it at rest: the principal launched a worker and asked the user in the
    /// same turn, the worker finished after the question was saved, and then nothing happened for the idle timeout.
    /// </summary>
    private static async Task<(AgentCoordinatorStep Coordinator, LlmPipelineContext Context, IStepResult Result, string QuestionId, ConcurrentQueue<string> Inputs)>
        CloseAtRest(PrincipalQuestionLog log, StorageProbe storage, IServiceProvider services)
    {
        var entered = NewSignal();
        var release = NewSignal();
        var inputs = new ConcurrentQueue<string>();
        var coordinator = Coordinator(LaunchesAndAsks(inputs), new AgentCoordinatorOptions { IdleTimeout = Idle },
            ("worker", Gated("worker-result", entered, release)));
        var context = new LlmPipelineContext(log.Channel, services);
        var run = Run(coordinator, context);

        // The question is saved with the run alive and the worker still working: that save is not the one that stays.
        var asked = await log.Asked;
        await storage.Saved(1);
        await entered.Task.WaitAsync(Limit);
        Assert.True(storage.Has(context.CorrelationId));
        Assert.False(run.IsCompleted);

        release.TrySetResult();
        return (coordinator, context, await run.WaitAsync(Limit), asked.QuestionId, inputs);
    }

    [Fact]
    public async Task An_idle_timeout_with_a_question_of_the_principal_open_ends_the_run_suspended_and_its_save_replaces_the_one_of_the_question()
    {
        await using var log = new PrincipalQuestionLog();
        var (services, storage) = ServicesWithStorage(log.Channel);
        using var _ = storage;

        var (_, context, result, questionId, inputs) = await CloseAtRest(log, storage, services);

        // The run ended suspended by the coordinator itself, with what it waits for.
        Assert.False(result.HasError, Error(result));
        Assert.Equal(AgentCoordinatorStep.RestSuspendMarker, result.SuspendInfo);
        Assert.Equal("Which format?", result.Value);
        var idle = AgentCoordinatorStep.GetRestSnapshot(result);
        Assert.NotNull(idle);
        Assert.True(idle.IsClosed);
        Assert.Equal((questionId, "Which format?"), (idle.PrincipalQuestion?.QuestionId, idle.PrincipalQuestion?.Question));
        Assert.Equal(("p-1", AgentProcessState.Completed), (Assert.Single(idle.Processes).ProcessId, idle.Processes[0].State));

        // The principal was told about the worker and left its question open; nobody answered, so it is not woken again.
        Assert.Equal(2, inputs.Count);
        Assert.False(services.GetRequiredService<AgentFlowRegistry>().TryGetSession(context.CorrelationId, out var _));
        Assert.False(AgentSession.TryGet(context, out var _));

        // Two saves under the flow id: the question's, then the pipeline's. What the storage holds is the second: the
        // worker, which was running when the principal asked, is there as completed, with its result.
        Assert.Equal(2, storage.Saves);
        Assert.Equal(0, storage.Deletes);
        var loaded = await Load(storage, context);
        Assert.Equal(context.CorrelationId, loaded.CorrelationId);
        var state = Assert.Single(loaded.Metadata, m => m.Key.StartsWith("__agent_coordinator_state_", StringComparison.Ordinal)).Value;
        var process = Assert.Single(Assert.IsAssignableFrom<Newtonsoft.Json.Linq.JObject>(state)["processes"]!);
        Assert.Equal(("p-1", "Completed", "worker-result"), ((string?)process["processId"], (string?)process["state"], (string?)process["result"]));

        // And the suspended result of the step, as the storage gives it back, still says what the flow waits for.
        Assert.Equal(questionId, AgentCoordinatorStep.GetRestSnapshot(loaded.StepResults["Coordinator"])?.PrincipalQuestion?.QuestionId);
    }

    [Fact]
    public async Task Resuming_a_flow_closed_at_rest_from_its_stored_context_with_a_user_message_answers_the_principal_and_ends_the_flow()
    {
        await using var log = new PrincipalQuestionLog();
        var (services, storage) = ServicesWithStorage(log.Channel);
        using var _ = storage;

        var (coordinator, context, _, questionId, inputs) = await CloseAtRest(log, storage, services);
        var loaded = await Load(storage, context);

        // A message refused by the closed flow is what a host resumes it with.
        var resumed = await Resume(coordinator, loaded, "Summary");

        // The principal was woken with the message, which closed its question, and read the result of the process that
        // had finished before the close, by its id.
        Assert.False(resumed.HasError, Error(resumed));
        Assert.Null(resumed.SuspendInfo);
        Assert.Equal(3, inputs.Count);
        Assert.Equal("[User message]\nSummary", inputs.Last().ReplaceLineEndings("\n"));
        var answered = await log.Answered;
        Assert.Equal((questionId, "Summary", loaded.CorrelationId), (answered.QuestionId, answered.Answer, answered.CorrelationId));
        var final = Assert.IsType<string>(resumed.Value);
        Assert.StartsWith("FINAL ", final, StringComparison.Ordinal);
        Assert.Contains("\"processId\":\"p-1\"", final, StringComparison.Ordinal);
        Assert.Contains("\"status\":\"completed\"", final, StringComparison.Ordinal);
        Assert.Contains("\"result\":\"worker-result\"", final, StringComparison.Ordinal);

        // A flow that ended is not resumable: nothing is left in the storage, nor of the flow's state in the context.
        Assert.False(storage.Has(loaded.CorrelationId));
        Assert.False(PipelineResume.IsSuspended(loaded));
        Assert.DoesNotContain(loaded.Metadata, m => m.Key.StartsWith("__agent_coordinator_state_", StringComparison.Ordinal));
        Assert.False(services.GetRequiredService<AgentFlowRegistry>().TryGetSession(loaded.CorrelationId, out var _));
    }

    // d --------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_idle_timeout_does_not_close_the_flow_while_a_worker_runs()
    {
        var entered = NewSignal();
        var release = NewSignal();
        var coordinator = Coordinator(LaunchesAndAsks(new()), new AgentCoordinatorOptions { IdleTimeout = Idle },
            ("worker", Gated("worker-result", entered, release)));

        await using var log = new PrincipalQuestionLog();
        var context = new LlmPipelineContext(log.Channel, Services());
        var run = Run(coordinator, context);

        // The principal asked and its turn is over: only the user is missing, but a worker is still working.
        await log.TurnEnded(1);
        await entered.Task.WaitAsync(Limit);
        await Task.Delay(Idle * 4);
        Assert.False(run.IsCompleted);
        Assert.True(AgentSession.TryGet(context, out var session));
        Assert.Equal((false, 1), (session.GetSnapshot().IsClosed, session.GetSnapshot().RunningWorkers));

        // Once it finishes and the principal has been told, the flow is at rest and the clock runs.
        release.TrySetResult();
        var result = await run.WaitAsync(Limit);
        Assert.Equal(AgentCoordinatorStep.RestSuspendMarker, result.SuspendInfo);
    }

    // e --------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_question_of_an_agent_to_the_user_open_at_the_close_is_answered_by_the_resume_and_the_agent_goes_on_with_its_conversation()
    {
        var askerLlm = AsksThenAnswers(AgentToolNames.AskUser);
        var coordinator = Coordinator(Principal(("agent_asker", "ask-task")), new AgentCoordinatorOptions { IdleTimeout = Idle }, ("asker", askerLlm));

        // A storage that keeps the context itself: here the state is restored from the objects it was saved as, not
        // from their text.
        var storage = new InMemoryPipelineContextStorage();
        var services = new ServiceCollection().AddAgentCoordination().AddSingleton<IPipelineContextStorage>(storage).BuildServiceProvider();
        var context = new LlmPipelineContext(null, services);
        Task<LlmPipelineContext> Stored() => Task.FromResult(Assert.IsType<LlmPipelineContext>(storage.LoadAsync(context.CorrelationId, CancellationToken.None).Result));

        var first = await Run(coordinator, context).WaitAsync(Limit);
        Assert.Equal(AgentCoordinatorStep.RestSuspendMarker, first.SuspendInfo);
        var pending = Assert.Single(AgentCoordinatorStep.GetRestSnapshot(first)!.PendingQuestions);
        Assert.Equal(("p-1", AgentQuestionTarget.User, "Which one?"), (pending.ProcessId, pending.Target, pending.Question));
        Assert.Null(AgentCoordinatorStep.GetRestSnapshot(first)!.PrincipalQuestion);

        // An answer to a question nobody asked does not break the restore: the flow is left waiting, and closes again.
        var again = await Resume(coordinator, await Stored(), new AgentQuestionAnswer("p-1", "q-00000000", "blue"));
        Assert.Equal(AgentCoordinatorStep.RestSuspendMarker, again.SuspendInfo);
        Assert.Equal(pending.QuestionId, Assert.Single(AgentCoordinatorStep.GetRestSnapshot(again)!.PendingQuestions).QuestionId);
        Assert.Equal(1, askerLlm.Calls);

        var resumed = await Resume(coordinator, await Stored(), new AgentQuestionAnswer("p-1", pending.QuestionId, "blue"));

        Assert.False(resumed.HasError, Error(resumed));
        Assert.Null(resumed.SuspendInfo);

        // The same process, on the conversation it had before the close: its task, its question, then the answer.
        Assert.Equal(2, askerLlm.Calls);
        var conversation = askerLlm.Conversations.Last();
        Assert.Equal("user:ask-task", conversation[0]);
        Assert.Contains(conversation, m => m.StartsWith("assistant:", StringComparison.Ordinal) && m.Contains("Which one?", StringComparison.Ordinal));
        Assert.Equal("user:blue", conversation[^1]);
        var final = Assert.IsType<string>(resumed.Value);
        Assert.Contains("\"processId\":\"p-1\"", final, StringComparison.Ordinal);
        Assert.Contains("got:blue", final, StringComparison.Ordinal);
        Assert.Null(await storage.LoadAsync(context.CorrelationId, CancellationToken.None));
    }

    // f --------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_flow_saved_at_a_question_with_a_worker_running_is_restored_with_that_process_interrupted_and_the_principal_told()
    {
        var entered = NewSignal();
        var inputs = new ConcurrentQueue<string>();
        var coordinator = Coordinator(LaunchesAndAsks(inputs), null, ("worker", Hanging(entered)));

        await using var log = new PrincipalQuestionLog();
        var (services, storage) = ServicesWithStorage(log.Channel);
        using var _ = storage;
        var context = new LlmPipelineContext(log.Channel, services);
        using var cts = new CancellationTokenSource();
        var run = new Pipeline().ExecuteAsync("flow", [coordinator], new StepResult<string>(new EmptyStep(), "go"), context, cancellationToken: cts.Token);

        // The principal asked: the flow is in the storage and the run goes on, with nothing suspended in its context.
        await storage.Saved(1);
        await entered.Task.WaitAsync(Limit);
        Assert.False(run.IsCompleted);
        Assert.True(storage.Has(context.CorrelationId));
        Assert.False(PipelineResume.IsSuspended(context));
        Assert.True(AgentSession.TryGet(context, out var session));
        Assert.False(session.GetSnapshot().IsClosed);

        // The run is cut with the question still open: its save stays, with the worker as it was then, running.
        await cts.CancelAsync();
        try
        {
            Assert.True((await run.WaitAsync(Limit)).HasError);
        }
        catch (OperationCanceledException)
        {
            // Either way the run is over.
        }

        var resumed = await Resume(coordinator, await Load(storage, context), "Summary");

        // Nothing hangs on the process that was running: it is a failed one, the principal is told with the message
        // that resumed the flow, and reads why.
        Assert.False(resumed.HasError, Error(resumed));
        var woken = inputs.Last();
        Assert.StartsWith("[User message]", woken, StringComparison.Ordinal);
        Assert.Contains("[Agent processes finished]", woken, StringComparison.Ordinal);
        Assert.Contains("Process p-1 (agent 'worker') finished with status 'failed'", woken, StringComparison.Ordinal);
        var final = Assert.IsType<string>(resumed.Value);
        Assert.Contains("\"status\":\"failed\"", final, StringComparison.Ordinal);
        Assert.Contains("interrupted", final, StringComparison.Ordinal);
        Assert.False(storage.Has(context.CorrelationId));
    }

    // g --------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_user_message_that_lands_when_the_idle_timeout_has_expired_but_before_the_close_is_delivered_and_the_flow_is_not_closed()
    {
        var principalLlm = new ScriptedLlmService((request, _) =>
        {
            var input = request.Conversation.History.Messages[^1].Content ?? "";
            return Task.FromResult(input.StartsWith("[User message]", StringComparison.Ordinal)
                ? ScriptedLlmService.Text("FINAL " + input)
                : ScriptedLlmService.ToolCalls((AgentToolNames.AskUser, AskFormat)));
        });
        var coordinator = Coordinator(principalLlm, new AgentCoordinatorOptions { IdleTimeout = Idle }, ("worker", Immediate("never launched")));

        // The timeout has expired and the coordinator is about to close: the message gets to the session's lock first.
        var expired = 0;
        var posted = false;
        coordinator.IdleExpired = session =>
        {
            Interlocked.Increment(ref expired);
            posted = session.PostUserMessage("late");
        };

        var result = await Run(coordinator, new LlmPipelineContext(null, Services())).WaitAsync(Limit);

        Assert.True(posted);
        Assert.Equal(1, expired);
        Assert.False(result.HasError, Error(result));
        Assert.Null(result.SuspendInfo);
        Assert.Equal("FINAL [User message]\nlate", Assert.IsType<string>(result.Value).ReplaceLineEndings("\n"));
    }

    // h --------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Answering_the_question_of_the_principal_with_the_flow_alive_deletes_what_was_saved_when_it_asked()
    {
        StorageProbe? probe = null;
        string? flowId = null;
        bool? savedWhenAnswered = null;
        var principalLlm = new ScriptedLlmService((request, _) =>
        {
            var input = request.Conversation.History.Messages[^1].Content ?? "";
            if (!input.StartsWith("[User message]", StringComparison.Ordinal))
            {
                return Task.FromResult(ScriptedLlmService.ToolCalls((AgentToolNames.AskUser, AskFormat)));
            }

            // The activation that carries the answer starts with the save already gone.
            savedWhenAnswered = probe!.Has(flowId!);
            return Task.FromResult(ScriptedLlmService.Text("FINAL " + input));
        });
        var coordinator = Coordinator(principalLlm, null, ("worker", Immediate("never launched")));

        await using var log = new PrincipalQuestionLog();
        var (services, storage) = ServicesWithStorage(log.Channel);
        using var _ = storage;
        probe = storage;
        var context = new LlmPipelineContext(log.Channel, services);
        flowId = context.CorrelationId;
        var run = Run(coordinator, context);

        await storage.Saved(1);
        Assert.True(storage.Has(flowId));
        Assert.False(run.IsCompleted);
        Assert.True(AgentSession.TryGet(context, out var session));

        Assert.True(session.PostUserMessage("Summary"));
        var result = await run.WaitAsync(Limit);

        Assert.False(result.HasError, Error(result));
        Assert.Null(result.SuspendInfo);
        Assert.False(savedWhenAnswered);
        Assert.False(storage.Has(flowId));
        Assert.Equal((1, 1), (storage.Saves, storage.Deletes));
    }
}
