using AITaskAgent.Core.Abstractions;
using AITaskAgent.Agents.Events;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Core.Steps;
using AITaskAgent.LLM.Constants;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Tools.Base;
using AITaskAgent.Observability;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace AITaskAgent.Agents.Tests;

/// <summary>Secondary paths of <see cref="AgentCoordinatorStep"/>: questions, messages, limits, policies, cancellation, failures, host API.</summary>
public sealed partial class AgentCoordinatorStepTests
{
    // ---------------------------------------------------------------- helpers

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [GeneratedRegex(@"question id (q-[0-9a-f]+)")]
    private static partial Regex QuestionId();

    private static Task<IStepResult> Run(AgentCoordinatorStep coordinator, LlmPipelineContext context, string input = "go") =>
        new Pipeline().ExecuteAsync("flow", [coordinator], new StepResult<string>(new EmptyStep(), input), context);

    private static string Error(IStepResult result) => result.Error?.OriginalException?.ToString() ?? result.Error?.Message ?? "";

    private static LlmResult CallTool(string tool, params (string Key, string Value)[] args)
    {
        var json = new JObject();
        foreach (var (key, value) in args) json[key] = value;
        return ScriptedLlmService.ToolCalls((tool, json.ToString()));
    }

    private static LlmResult Launches(params (string Tool, string Task)[] launches) =>
        ScriptedLlmService.ToolCalls([.. launches.Select(l => (l.Tool, new JObject { ["task"] = l.Task }.ToString()))]);

    /// <summary>
    /// A principal that launches the given agents on its first input, ends its turn after the launch results, and
    /// otherwise lets the test decide: <paramref name="onInput"/> sees each non-tool input (null = launch), and
    /// <paramref name="onTool"/> each tool result (null = a plain text answer).
    /// </summary>
    private static ScriptedLlmService PrincipalWith(
        ConcurrentQueue<string> inputs,
        (string Tool, string Task)[] launches,
        Func<string, LlmResult?>? onInput = null,
        Func<LlmRequest, string, LlmResult?>? onTool = null) => new((request, _) =>
    {
        var last = request.Conversation.History.Messages[^1];
        var content = last.Content ?? "";
        if (last.Role == LlmConstants.MessageRoles.Tool)
        {
            var custom = onTool?.Invoke(request, content);
            return Task.FromResult(custom ?? (content.Contains("\"status\":\"running\"", StringComparison.Ordinal)
                ? ScriptedLlmService.Text("launched")
                : ScriptedLlmService.Text("tool: " + content)));
        }

        inputs.Enqueue(content);
        return Task.FromResult(onInput?.Invoke(content) ?? Launches(launches));
    });

    private static ScriptedLlmService Immediate(string text) => new((_, _) => Task.FromResult(ScriptedLlmService.Text(text)));

    private static ScriptedLlmService Gated(string text, TaskCompletionSource entered, TaskCompletionSource release) => new(async (_, ct) =>
    {
        entered.TrySetResult();
        await release.Task.WaitAsync(ct);
        return ScriptedLlmService.Text(text);
    });

    private static ScriptedLlmService Hanging(TaskCompletionSource entered) => new(async (_, ct) =>
    {
        entered.TrySetResult();
        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        return ScriptedLlmService.Text("never");
    });

    private static ScriptedLlmService AsksThenAnswers(string tool) => new((request, _) =>
    {
        var last = request.Conversation.History.Messages[^1].Content;
        return Task.FromResult(last == "ask-task"
            ? ScriptedLlmService.ToolCalls((tool, """{"question": "Which one?"}"""))
            : ScriptedLlmService.Text($"got:{last}"));
    });

    private static AgentCoordinatorStep Coordinator(
        ScriptedLlmService principal, AgentCoordinatorOptions? options, params (string Name, ScriptedLlmService Llm)[] agents) =>
        new("Coordinator", LlmStep("Principal", principal),
            [.. agents.Select(a => new AgentCatalogEntry(a.Name, $"Does {a.Name}.", LlmStep(a.Name + "Step", a.Llm)))], options);

    private static AgentProcessInfo Process(AgentSession session, string processId) =>
        session.GetSnapshot().Processes.Single(p => p.ProcessId == processId);

    /// <summary>Records the agent events of a run and lets a test wait for a given one.</summary>
    private sealed class EventLog : IAsyncDisposable
    {
        private readonly IDisposable _subscription;
        private readonly ConcurrentDictionary<string, TaskCompletionSource<AgentQuestionEvent>> _questions = new();
        private readonly ConcurrentDictionary<string, TaskCompletionSource<AgentCompletedEvent>> _completed = new();

        public EventLog()
        {
            _subscription = Channel.Subscribe((e, _) =>
            {
                if (e is AgentQuestionEvent q) QuestionOf(q.AgentName).TrySetResult(q);
                if (e is AgentCompletedEvent c) CompletedOf(c.AgentName).TrySetResult(c);
                return Task.CompletedTask;
            });
        }

        public EventChannel Channel { get; } = new();

        public Task<AgentQuestionEvent> Question(string agent) => QuestionOf(agent).Task.WaitAsync(Limit);

        public Task<AgentCompletedEvent> Completed(string agent) => CompletedOf(agent).Task.WaitAsync(Limit);

        private TaskCompletionSource<AgentQuestionEvent> QuestionOf(string agent) =>
            _questions.GetOrAdd(agent, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));

        private TaskCompletionSource<AgentCompletedEvent> CompletedOf(string agent) =>
            _completed.GetOrAdd(agent, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));

        public async ValueTask DisposeAsync()
        {
            _subscription.Dispose();
            await Channel.DisposeAsync();
        }
    }

    /// <summary>A tool that blocks until the test releases it.</summary>
    private sealed class ProbeTool(TaskCompletionSource entered, TaskCompletionSource release) : LlmTool
    {
        public override string Name => "probe";

        public override string Description => "Blocks until released.";

        protected override BinaryData ParametersSchema => BinaryData.FromString("""{ "type": "object", "properties": {} }""");

        protected override async Task<string> InternalExecuteAsync(string argumentsJson, PipelineContext context, ILogger logger, CancellationToken cancellationToken)
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
            return "probe-done";
        }
    }

    // ------------------------------------------------------------ 1. ask_coordinator

    [Fact]
    public async Task A_sub_agent_that_asks_the_coordinator_is_answered_by_the_principal_through_answer_agent_question_and_finishes()
    {
        var inputs = new ConcurrentQueue<string>();
        LlmPipelineContext? context = null;
        AgentSession? session = null;
        var principalLlm = PrincipalWith(inputs, [("agent_asker", "ask-task")], onInput: content =>
        {
            if (content.Contains("[Questions from agents]", StringComparison.Ordinal))
            {
                // The session is taken here, with the principal running: nothing holds this flow, which ends on its own
                // once the question is answered, so after the question's event it may already be gone.
                AgentSession.TryGet(context!, out session);
                return CallTool(AgentToolNames.AnswerQuestion,
                    ("processId", ProcessId().Match(content).Groups[1].Value),
                    ("questionId", QuestionId().Match(content).Groups[1].Value),
                    ("answer", "use blue"));
            }

            return content.Contains("[Agent processes finished]", StringComparison.Ordinal) ? ScriptedLlmService.Text("FINAL " + content) : null;
        });
        var askerLlm = AsksThenAnswers(AgentToolNames.AskCoordinator);
        var coordinator = Coordinator(principalLlm, new AgentCoordinatorOptions { ResultDelivery = AgentResultDelivery.Inline }, ("asker", askerLlm));

        await using var events = new EventLog();
        context = new LlmPipelineContext(events.Channel, Services());
        var run = Run(coordinator, context);

        var question = await events.Question("asker");
        Assert.Equal(AgentQuestionTarget.Coordinator, question.Target);

        var result = await run.WaitAsync(Limit);

        Assert.False(result.HasError, Error(result));
        // The principal was woken by the question and saw it, with the ids it needed to answer.
        Assert.Contains(inputs, i => i.Contains("[Questions from agents]", StringComparison.Ordinal) && i.Contains("Which one?", StringComparison.Ordinal));
        // The agent was re-invoked on its own conversation with the principal's answer and its result reached the principal.
        Assert.Equal(2, askerLlm.Calls);
        Assert.Equal("user:use blue", askerLlm.Conversations.Last()[^1]);
        Assert.Contains("got:use blue", Assert.IsType<string>(result.Value), StringComparison.Ordinal);
        Assert.NotNull(session);
        var info = Process(session, "p-1");
        Assert.Equal(AgentProcessState.Completed, info.State);
        Assert.Equal(2, info.Activations);
    }

    // ------------------------------------------------------------ 2 and 3. send_agent_message

    private static ScriptedLlmService SenderPrincipal(ConcurrentQueue<string> inputs, TaskCompletionSource sent) => PrincipalWith(
        inputs, [("agent_worker", "work")],
        onInput: content =>
            content.Contains("[User message", StringComparison.Ordinal) ? CallTool(AgentToolNames.SendMessage, ("processId", "p-1"), ("message", "use blue"))
            : content.Contains("[Agent processes finished]", StringComparison.Ordinal) ? ScriptedLlmService.Text("FINAL " + content)
            : null,
        onTool: (_, content) =>
        {
            if (!content.Contains("Message queued", StringComparison.Ordinal)) return null;
            sent.TrySetResult();
            return ScriptedLlmService.Text("sent");
        });

    [Fact]
    public async Task A_message_sent_to_a_running_agent_is_appended_to_its_next_tool_result()
    {
        var entered = NewSignal();
        var release = NewSignal();
        var sent = NewSignal();
        var toolResult = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var workerLlm = new ScriptedLlmService((request, _) =>
        {
            var last = request.Conversation.History.Messages[^1];
            if (last.Role == LlmConstants.MessageRoles.Tool)
            {
                toolResult.TrySetResult(last.Content!);
                return Task.FromResult(ScriptedLlmService.Text("worker-end"));
            }

            return Task.FromResult(ScriptedLlmService.ToolCalls(("probe", "{}")));
        });
        var workerStep = LlmStep("WorkerStep", workerLlm);
        workerStep.Tools = [new ProbeTool(entered, release)];
        var coordinator = new AgentCoordinatorStep(
            "Coordinator", LlmStep("Principal", SenderPrincipal(new ConcurrentQueue<string>(), sent)),
            [new AgentCatalogEntry("worker", "Does work.", workerStep)]);

        var context = new LlmPipelineContext(null, Services());
        var run = Run(coordinator, context);

        await entered.Task.WaitAsync(Limit);
        Assert.True(AgentSession.TryGet(context, out var session));
        Assert.True(session.PostUserMessage("tell the worker"));
        await sent.Task.WaitAsync(Limit);
        release.SetResult();
        var result = await run.WaitAsync(Limit);

        Assert.False(result.HasError, Error(result));
        var delivered = await toolResult.Task.WaitAsync(Limit);
        Assert.StartsWith("probe-done", delivered, StringComparison.Ordinal);
        Assert.Contains("[Messages from the coordinator, received while you work]", delivered, StringComparison.Ordinal);
        Assert.Contains("- use blue", delivered, StringComparison.Ordinal);
        Assert.Equal(2, workerLlm.Calls);
    }

    [Fact]
    public async Task A_message_sent_to_an_agent_that_ends_its_turn_without_a_tool_re_invokes_it_with_that_message()
    {
        var entered = NewSignal();
        var release = NewSignal();
        var sent = NewSignal();
        var calls = 0;
        var workerLlm = new ScriptedLlmService(async (request, ct) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
                return ScriptedLlmService.Text("first");
            }

            return ScriptedLlmService.Text("second:" + request.Conversation.History.Messages[^1].Content);
        });
        var coordinator = Coordinator(
            SenderPrincipal(new ConcurrentQueue<string>(), sent),
            new AgentCoordinatorOptions { ResultDelivery = AgentResultDelivery.Inline },
            ("worker", workerLlm));

        var context = new LlmPipelineContext(null, Services());
        var run = Run(coordinator, context);

        await entered.Task.WaitAsync(Limit);
        Assert.True(AgentSession.TryGet(context, out var session));
        Assert.True(session.PostUserMessage("tell the worker"));
        await sent.Task.WaitAsync(Limit);
        release.SetResult();
        var result = await run.WaitAsync(Limit);

        Assert.False(result.HasError, Error(result));
        Assert.Equal(2, workerLlm.Calls);
        var reinvoked = workerLlm.Conversations.Last()[^1];
        Assert.StartsWith("user:[Messages from the coordinator, received while you worked]", reinvoked, StringComparison.Ordinal);
        Assert.Contains("- use blue", reinvoked, StringComparison.Ordinal);
        // The process ended with the result of the second turn, not the first.
        var answer = Assert.IsType<string>(result.Value);
        Assert.Contains("second:", answer, StringComparison.Ordinal);
        Assert.DoesNotContain("first", answer, StringComparison.Ordinal);
        Assert.Equal(2, Process(session, "p-1").Activations);
    }

    // ------------------------------------------------------------ 4. result delivery

    private static async Task<string> FinishedInput(AgentResultDelivery delivery)
    {
        var inputs = new ConcurrentQueue<string>();
        var principalLlm = PrincipalWith(inputs, [("agent_worker", "work")],
            onInput: content => content.Contains("[Agent processes finished]", StringComparison.Ordinal) ? ScriptedLlmService.Text("FINAL") : null);
        var coordinator = Coordinator(principalLlm, new AgentCoordinatorOptions { ResultDelivery = delivery }, ("worker", Immediate("the-secret-result")));

        var result = await Run(coordinator, new LlmPipelineContext(null, Services())).WaitAsync(Limit);
        Assert.False(result.HasError, Error(result));
        return Assert.Single(inputs, i => i.Contains("[Agent processes finished]", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Inline_delivery_puts_the_result_text_in_the_completion_message()
    {
        var input = await FinishedInput(AgentResultDelivery.Inline);

        Assert.Contains("Result:", input, StringComparison.Ordinal);
        Assert.Contains("the-secret-result", input, StringComparison.Ordinal);
        Assert.DoesNotContain(AgentToolNames.ReadResults, input, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reference_delivery_names_the_process_and_leaves_the_result_to_read_agent_results()
    {
        var input = await FinishedInput(AgentResultDelivery.Reference);

        Assert.Contains("Process p-1", input, StringComparison.Ordinal);
        Assert.Contains(AgentToolNames.ReadResults, input, StringComparison.Ordinal);
        Assert.DoesNotContain("the-secret-result", input, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------ 5. wake policy

    private static (AgentCoordinatorStep Coordinator, ConcurrentQueue<string> Finished, SemaphoreSlim Woken, TaskCompletionSource[] Entered, TaskCompletionSource[] Release)
        TwoGatedAgents(AgentWakePolicy policy)
    {
        TaskCompletionSource[] entered = [NewSignal(), NewSignal()];
        TaskCompletionSource[] release = [NewSignal(), NewSignal()];
        var finished = new ConcurrentQueue<string>();
        var woken = new SemaphoreSlim(0);
        var principalLlm = PrincipalWith(new ConcurrentQueue<string>(), [("agent_alpha", "task A"), ("agent_beta", "task B")],
            onInput: content =>
            {
                if (!content.Contains("[Agent processes finished]", StringComparison.Ordinal)) return null;
                finished.Enqueue(content);
                woken.Release();
                return ScriptedLlmService.Text("FINAL " + content);
            });
        var coordinator = Coordinator(principalLlm, new AgentCoordinatorOptions { WakePolicy = policy },
            ("alpha", Gated("result-a", entered[0], release[0])), ("beta", Gated("result-b", entered[1], release[1])));
        return (coordinator, finished, woken, entered, release);
    }

    [Fact]
    public async Task AllCompleted_activates_the_principal_once_for_two_agents_that_finish_at_different_times()
    {
        var (coordinator, finished, _, entered, release) = TwoGatedAgents(AgentWakePolicy.AllCompleted);
        await using var events = new EventLog();
        var context = new LlmPipelineContext(events.Channel, Services());
        var run = Run(coordinator, context);

        await Task.WhenAll(entered[0].Task, entered[1].Task).WaitAsync(Limit);
        Assert.True(AgentSession.TryGet(context, out var session));
        release[0].SetResult();
        await events.Completed("alpha");
        release[1].SetResult();
        var result = await run.WaitAsync(Limit);

        Assert.False(result.HasError, Error(result));
        var only = Assert.Single(finished);
        Assert.Contains("agent 'alpha'", only, StringComparison.Ordinal);
        Assert.Contains("agent 'beta'", only, StringComparison.Ordinal);
        Assert.Equal(2, session.GetSnapshot().PrincipalActivations);
    }

    [Fact]
    public async Task EachCompletion_activates_the_principal_once_per_agent_when_the_second_finishes_after_the_first_was_handled()
    {
        var (coordinator, finished, woken, entered, release) = TwoGatedAgents(AgentWakePolicy.EachCompletion);
        var context = new LlmPipelineContext(null, Services());
        var run = Run(coordinator, context);

        await Task.WhenAll(entered[0].Task, entered[1].Task).WaitAsync(Limit);
        Assert.True(AgentSession.TryGet(context, out var session));
        release[0].SetResult();
        await woken.WaitAsync(Limit);
        release[1].SetResult();
        var result = await run.WaitAsync(Limit);

        Assert.False(result.HasError, Error(result));
        Assert.Equal(2, finished.Count);
        var first = finished.First();
        var second = finished.Last();
        Assert.Contains("agent 'alpha'", first, StringComparison.Ordinal);
        Assert.DoesNotContain("agent 'beta'", first, StringComparison.Ordinal);
        Assert.Contains("agent 'beta'", second, StringComparison.Ordinal);
        Assert.DoesNotContain("agent 'alpha'", second, StringComparison.Ordinal);
        Assert.Equal(3, session.GetSnapshot().PrincipalActivations);
    }

    // ------------------------------------------------------------ 6. launch limits

    private static async Task<(List<string> ToolResults, AgentSession Session, ScriptedLlmService Worker)> TwoLaunches(
        AgentCoordinatorOptions options, bool gateWorker)
    {
        var entered = NewSignal();
        var release = NewSignal();
        var seen = NewSignal();
        var toolResults = new List<string>();
        var principalLlm = PrincipalWith(new ConcurrentQueue<string>(), [("agent_worker", "one"), ("agent_worker", "two")],
            onInput: content => content.Contains("[Agent processes finished]", StringComparison.Ordinal) ? ScriptedLlmService.Text("FINAL") : null,
            onTool: (request, _) =>
            {
                toolResults.AddRange(request.Conversation.History.Messages.Where(m => m.Role == LlmConstants.MessageRoles.Tool).Select(m => m.Content!));
                seen.TrySetResult();
                return ScriptedLlmService.Text("launched");
            });
        var worker = gateWorker ? Gated("done", entered, release) : Immediate("done");
        var coordinator = Coordinator(principalLlm, options, ("worker", worker));

        var context = new LlmPipelineContext(null, Services());
        var run = Run(coordinator, context);

        await seen.Task.WaitAsync(Limit);
        Assert.True(AgentSession.TryGet(context, out var session));
        release.TrySetResult();
        var result = await run.WaitAsync(Limit);
        Assert.False(result.HasError, Error(result));
        return (toolResults, session, worker);
    }

    [Fact]
    public async Task MaxConcurrentAgents_makes_the_launch_tool_answer_with_an_error_and_starts_nothing()
    {
        var (toolResults, session, worker) = await TwoLaunches(new AgentCoordinatorOptions { MaxConcurrentAgents = 1 }, gateWorker: true);

        Assert.Equal(2, toolResults.Count);
        Assert.Single(toolResults, r => r.Contains("\"status\":\"running\"", StringComparison.Ordinal));
        Assert.Single(toolResults, r => r.StartsWith("Error: at most 1 agents can run at once", StringComparison.Ordinal));
        Assert.Equal(1, worker.Calls);
        Assert.Single(session.GetSnapshot().Processes);
    }

    [Fact]
    public async Task MaxTotalAgents_makes_the_launch_tool_answer_with_an_error_and_starts_nothing()
    {
        var (toolResults, session, worker) = await TwoLaunches(new AgentCoordinatorOptions { MaxTotalAgents = 1 }, gateWorker: false);

        Assert.Equal(2, toolResults.Count);
        Assert.Single(toolResults, r => r.Contains("\"status\":\"running\"", StringComparison.Ordinal));
        Assert.Single(toolResults, r => r.StartsWith("Error: this flow already launched 1 agents", StringComparison.Ordinal));
        Assert.Equal(1, worker.Calls);
        Assert.Single(session.GetSnapshot().Processes);
    }

    // ------------------------------------------------------------ 7. activation limit

    [Fact]
    public async Task MaxPrincipalActivations_reached_ends_the_flow_with_the_last_principal_result_without_throwing()
    {
        TaskCompletionSource[] entered = [NewSignal(), NewSignal()];
        TaskCompletionSource[] release = [NewSignal(), NewSignal()];
        var woken = new SemaphoreSlim(0);
        var finishedInputs = 0;
        var principalLlm = PrincipalWith(new ConcurrentQueue<string>(), [("agent_alpha", "task A"), ("agent_beta", "task B")],
            onInput: content =>
            {
                if (!content.Contains("[Agent processes finished]", StringComparison.Ordinal)) return null;
                var n = Interlocked.Increment(ref finishedInputs);
                woken.Release();
                return ScriptedLlmService.Text($"ACT-{n}");
            });
        var coordinator = Coordinator(principalLlm, new AgentCoordinatorOptions { MaxPrincipalActivations = 2 },
            ("alpha", Gated("result-a", entered[0], release[0])), ("beta", Gated("result-b", entered[1], release[1])));

        var context = new LlmPipelineContext(null, Services());
        var run = Run(coordinator, context);

        await Task.WhenAll(entered[0].Task, entered[1].Task).WaitAsync(Limit);
        Assert.True(AgentSession.TryGet(context, out var session));
        release[0].SetResult();
        await woken.WaitAsync(Limit);
        release[1].SetResult();
        var result = await run.WaitAsync(Limit);

        Assert.False(result.HasError, Error(result));
        Assert.Equal("ACT-1", result.Value);
        Assert.Equal(1, Volatile.Read(ref finishedInputs));
        var snapshot = session.GetSnapshot();
        Assert.Equal(2, snapshot.PrincipalActivations);
        // The flow waited for the worker that finished after the limit.
        Assert.All(snapshot.Processes, p => Assert.Equal(AgentProcessState.Completed, p.State));
    }

    // ------------------------------------------------------------ 8. cancel_agent

    [Fact]
    public async Task cancel_agent_on_a_running_agent_marks_it_cancelled_and_the_flow_ends_without_waking_the_principal()
    {
        var entered = NewSignal();
        var inputs = new ConcurrentQueue<string>();
        var principalLlm = PrincipalWith(inputs, [("agent_worker", "hang")],
            onInput: content => content.Contains("[User message", StringComparison.Ordinal) ? CallTool(AgentToolNames.Cancel, ("processId", "p-1")) : null,
            onTool: (_, content) => content.Contains("cancelled", StringComparison.Ordinal) ? ScriptedLlmService.Text("cancelled it") : null);
        var coordinator = Coordinator(principalLlm, null, ("worker", Hanging(entered)));

        var context = new LlmPipelineContext(null, Services());
        var run = Run(coordinator, context);

        await entered.Task.WaitAsync(Limit);
        Assert.True(AgentSession.TryGet(context, out var session));
        Assert.True(session.PostUserMessage("stop it"));
        var result = await run.WaitAsync(Limit);

        Assert.False(result.HasError, Error(result));
        Assert.Equal("cancelled it", result.Value);
        var info = Process(session, "p-1");
        Assert.Equal(AgentProcessState.Cancelled, info.State);
        Assert.Equal("cancelled by the coordinator", info.Error);
        Assert.DoesNotContain(inputs, i => i.Contains("[Agent processes finished]", StringComparison.Ordinal));
        Assert.Equal(0, session.GetSnapshot().RunningWorkers);
    }

    [Fact]
    public async Task cancel_agent_on_an_agent_waiting_for_an_answer_marks_it_cancelled_and_the_flow_ends()
    {
        var inputs = new ConcurrentQueue<string>();
        var principalLlm = PrincipalWith(inputs, [("agent_asker", "ask-task")],
            onInput: content => content.Contains("[User message", StringComparison.Ordinal) ? CallTool(AgentToolNames.Cancel, ("processId", "p-1")) : null,
            onTool: (_, content) => content.Contains("cancelled", StringComparison.Ordinal) ? ScriptedLlmService.Text("cancelled it") : null);
        var askerLlm = AsksThenAnswers(AgentToolNames.AskUser);
        var coordinator = Coordinator(principalLlm, null, ("asker", askerLlm));

        await using var events = new EventLog();
        var context = new LlmPipelineContext(events.Channel, Services());
        var run = Run(coordinator, context);

        await events.Question("asker");
        Assert.True(AgentSession.TryGet(context, out var session));
        Assert.Equal(AgentProcessState.WaitingUser, Process(session, "p-1").State);
        Assert.True(session.PostUserMessage("forget it"));
        var result = await run.WaitAsync(Limit);

        Assert.False(result.HasError, Error(result));
        Assert.Equal("cancelled it", result.Value);
        var snapshot = session.GetSnapshot();
        Assert.Equal(AgentProcessState.Cancelled, Assert.Single(snapshot.Processes).State);
        Assert.Empty(snapshot.PendingQuestions);
        Assert.Equal(1, askerLlm.Calls);
    }

    // ------------------------------------------------------------ 9. failing agent

    [Fact]
    public async Task An_agent_whose_llm_call_fails_is_reported_to_the_principal_and_does_not_fail_the_coordinator()
    {
        var failing = new ScriptedLlmService((_, _) =>
            Task.FromResult(LlmResult.Failure(new InvalidOperationException("boom from the provider"), isRetriable: false)));
        var inputs = new ConcurrentQueue<string>();
        var principalLlm = PrincipalWith(inputs, [("agent_worker", "work")],
            onInput: content => content.Contains("[Agent processes finished]", StringComparison.Ordinal) ? ScriptedLlmService.Text("FINAL") : null);
        var coordinator = Coordinator(principalLlm, new AgentCoordinatorOptions { ResultDelivery = AgentResultDelivery.Inline }, ("worker", failing));

        var context = new LlmPipelineContext(null, Services());
        var run = Run(coordinator, context);
        var result = await run.WaitAsync(Limit);

        Assert.False(result.HasError, Error(result));
        Assert.Equal("FINAL", result.Value);
        var notice = Assert.Single(inputs, i => i.Contains("[Agent processes finished]", StringComparison.Ordinal));
        Assert.Contains("status 'failed'", notice, StringComparison.Ordinal);
        Assert.Contains("Error:", notice, StringComparison.Ordinal);
        Assert.Contains("boom from the provider", notice, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------ 10. AnswerQuestion refusals

    [Fact]
    public async Task AnswerQuestion_with_a_wrong_question_id_or_an_unknown_process_returns_false_and_changes_nothing()
    {
        var principalLlm = PrincipalWith(new ConcurrentQueue<string>(), [("agent_asker", "ask-task")],
            onInput: content => content.Contains("[Agent processes finished]", StringComparison.Ordinal) ? ScriptedLlmService.Text("FINAL") : null);
        var askerLlm = AsksThenAnswers(AgentToolNames.AskUser);
        var coordinator = Coordinator(principalLlm, null, ("asker", askerLlm));

        await using var events = new EventLog();
        var context = new LlmPipelineContext(events.Channel, Services());
        var run = Run(coordinator, context);

        var question = await events.Question("asker");
        Assert.True(AgentSession.TryGet(context, out var session));
        var before = session.GetSnapshot();

        Assert.False(session.AnswerQuestion("p-1", "q-wrong", "x"));
        Assert.False(session.AnswerQuestion("p-99", question.QuestionId, "x"));

        var after = session.GetSnapshot();
        Assert.Equal(AgentProcessState.WaitingUser, Assert.Single(after.Processes).State);
        Assert.Equal(before.Processes[0].Activations, after.Processes[0].Activations);
        Assert.Equal(question.QuestionId, Assert.Single(after.PendingQuestions).QuestionId);
        Assert.Equal(1, askerLlm.Calls);

        // The right answer still works afterwards, so the refusals did not consume the question.
        Assert.True(session.AnswerQuestion("p-1", question.QuestionId, "blue"));
        var result = await run.WaitAsync(Limit);
        Assert.False(result.HasError, Error(result));
        Assert.Equal(2, askerLlm.Calls);
    }

    [Fact]
    public async Task AnswerQuestion_for_a_process_that_is_not_waiting_returns_false_and_changes_nothing()
    {
        var entered = NewSignal();
        var release = NewSignal();
        var principalLlm = PrincipalWith(new ConcurrentQueue<string>(), [("agent_worker", "work")],
            onInput: content => content.Contains("[Agent processes finished]", StringComparison.Ordinal) ? ScriptedLlmService.Text("FINAL") : null);
        var workerLlm = Gated("done", entered, release);
        var coordinator = Coordinator(principalLlm, null, ("worker", workerLlm));

        var context = new LlmPipelineContext(null, Services());
        var run = Run(coordinator, context);

        await entered.Task.WaitAsync(Limit);
        Assert.True(AgentSession.TryGet(context, out var session));
        Assert.False(session.AnswerQuestion("p-1", "q-whatever", "x"));
        var info = Process(session, "p-1");
        Assert.Equal(AgentProcessState.Running, info.State);
        Assert.Equal(1, info.Activations);
        Assert.Equal(1, workerLlm.Calls);

        release.SetResult();
        var result = await run.WaitAsync(Limit);
        Assert.False(result.HasError, Error(result));
        Assert.Equal(1, workerLlm.Calls);
    }

    [Fact]
    public async Task AnswerQuestion_from_the_host_is_refused_for_a_question_addressed_to_the_coordinator()
    {
        // The principal holds its answer until the test has checked the refusal; the first time it sees the question
        // it puts it off, and answers when the coordinator offers it again (still unanswered).
        var hold = NewSignal();
        var offers = 0;
        var principalLlm = PrincipalWith(new ConcurrentQueue<string>(), [("agent_asker", "ask-task")],
            onInput: content =>
            {
                if (content.Contains("[Questions from agents]", StringComparison.Ordinal))
                {
                    hold.Task.Wait(Limit);
                    return Interlocked.Increment(ref offers) == 1
                        ? ScriptedLlmService.Text("later")
                        : CallTool(AgentToolNames.AnswerQuestion,
                            ("processId", ProcessId().Match(content).Groups[1].Value),
                            ("questionId", QuestionId().Match(content).Groups[1].Value),
                            ("answer", "blue"));
                }

                return content.Contains("[Agent processes finished]", StringComparison.Ordinal) ? ScriptedLlmService.Text("FINAL") : null;
            });
        var askerLlm = AsksThenAnswers(AgentToolNames.AskCoordinator);
        var coordinator = Coordinator(principalLlm, null, ("asker", askerLlm));

        await using var events = new EventLog();
        var context = new LlmPipelineContext(events.Channel, Services());
        var run = Run(coordinator, context);

        var question = await events.Question("asker");
        Assert.True(AgentSession.TryGet(context, out var session));

        Assert.False(session.AnswerQuestion("p-1", question.QuestionId, "x"));
        Assert.Equal(AgentProcessState.WaitingCoordinator, Process(session, "p-1").State);
        Assert.Equal(1, askerLlm.Calls);

        // Only the principal can answer it; the flow then ends normally.
        hold.SetResult();
        var result = await run.WaitAsync(Limit);
        Assert.False(result.HasError, Error(result));
        Assert.Equal(2, askerLlm.Calls);
        Assert.Equal(2, Volatile.Read(ref offers));
        Assert.Equal("user:blue", askerLlm.Conversations.Last()[^1]);
    }

    // ------------------------------------------------------------ 11. user message

    [Fact]
    public async Task A_user_message_posted_while_agents_run_activates_the_principal_with_the_user_text()
    {
        var entered = NewSignal();
        var release = NewSignal();
        var userInput = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var principalLlm = PrincipalWith(new ConcurrentQueue<string>(), [("agent_worker", "work")],
            onInput: content =>
            {
                if (content.Contains("[User message", StringComparison.Ordinal))
                {
                    userInput.TrySetResult(content);
                    return ScriptedLlmService.Text("noted");
                }

                return content.Contains("[Agent processes finished]", StringComparison.Ordinal) ? ScriptedLlmService.Text("FINAL") : null;
            });
        var coordinator = Coordinator(principalLlm, null, ("worker", Gated("done", entered, release)));

        var context = new LlmPipelineContext(null, Services());
        var run = Run(coordinator, context);

        await entered.Task.WaitAsync(Limit);
        Assert.True(AgentSession.TryGet(context, out var session));
        Assert.True(session.PostUserMessage("please hurry up"));
        var input = await userInput.Task.WaitAsync(Limit);

        Assert.StartsWith("[User message]", input, StringComparison.Ordinal);
        Assert.Contains("please hurry up", input, StringComparison.Ordinal);
        Assert.Equal(AgentProcessState.Running, Process(session, "p-1").State);

        release.SetResult();
        var result = await run.WaitAsync(Limit);
        Assert.False(result.HasError, Error(result));
        Assert.Equal(3, session.GetSnapshot().PrincipalActivations);
    }

    // ------------------------------------------------------------ 12. registry

    [Fact]
    public async Task The_flow_is_visible_in_the_registry_by_correlation_id_while_it_runs_and_gone_when_the_step_returns()
    {
        var entered = NewSignal();
        var release = NewSignal();
        var principalLlm = PrincipalWith(new ConcurrentQueue<string>(), [("agent_runner", "run"), ("agent_asker", "ask-task")],
            onInput: content => content.Contains("[Agent processes finished]", StringComparison.Ordinal) ? ScriptedLlmService.Text("FINAL") : null);
        var coordinator = Coordinator(principalLlm, null,
            ("runner", Gated("ran", entered, release)), ("asker", AsksThenAnswers(AgentToolNames.AskUser)));

        await using var events = new EventLog();
        var services = Services();
        var registry = services.GetRequiredService<AgentFlowRegistry>();
        var context = new LlmPipelineContext(events.Channel, services);
        Assert.Empty(registry.ActiveFlowIds);
        var run = Run(coordinator, context);

        var question = await events.Question("asker");
        await entered.Task.WaitAsync(Limit);

        Assert.Contains(context.CorrelationId, registry.ActiveFlowIds);
        Assert.True(registry.TryGetSession(context.CorrelationId, out _));
        var snapshot = registry.GetSnapshot(context.CorrelationId);
        Assert.NotNull(snapshot);
        Assert.Equal(context.CorrelationId, snapshot.FlowId);
        Assert.False(snapshot.IsClosed);
        Assert.Equal(["asker", "runner"], snapshot.Processes.Select(p => p.AgentName).Order().ToArray());
        Assert.Equal(AgentProcessState.WaitingUser, snapshot.Processes.Single(p => p.AgentName == "asker").State);
        Assert.Equal(AgentProcessState.Running, snapshot.Processes.Single(p => p.AgentName == "runner").State);
        var pending = Assert.Single(snapshot.PendingQuestions);
        Assert.Equal(question.QuestionId, pending.QuestionId);
        Assert.Equal("asker", pending.AgentName);
        Assert.Equal(AgentQuestionTarget.User, pending.Target);
        Assert.Equal("Which one?", pending.Question);

        Assert.True(registry.AnswerQuestion(context.CorrelationId, pending.ProcessId, pending.QuestionId, "blue"));
        release.SetResult();
        var result = await run.WaitAsync(Limit);

        Assert.False(result.HasError, Error(result));
        Assert.Empty(registry.ActiveFlowIds);
        Assert.Null(registry.GetSnapshot(context.CorrelationId));
        Assert.False(registry.TryGetSession(context.CorrelationId, out _));
        Assert.False(registry.PostUserMessage(context.CorrelationId, "too late"));
    }

    // ------------------------------------------------------------ stress: end-of-flow races

    private static async Task RunManyAsync(int iterations, Func<Task<IStepResult>> runOnce, Action<IStepResult> check)
    {
        for (var i = 0; i < iterations; i++)
        {
            IStepResult result;
            try
            {
                result = await runOnce().WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (TimeoutException)
            {
                Assert.Fail($"The flow did not end (iteration {i + 1} of {iterations}).");
                return;
            }

            check(result);
        }
    }

    [Fact]
    public async Task Stress_AllCompleted_with_two_instant_agents_always_ends()
    {
        await RunManyAsync(150, () =>
        {
            var principalLlm = PrincipalWith(new ConcurrentQueue<string>(), [("agent_alpha", "A"), ("agent_beta", "B")],
                onInput: content => content.Contains("[Agent processes finished]", StringComparison.Ordinal) ? ScriptedLlmService.Text("FINAL") : null);
            var coordinator = Coordinator(principalLlm, new AgentCoordinatorOptions { WakePolicy = AgentWakePolicy.AllCompleted },
                ("alpha", Immediate("a")), ("beta", Immediate("b")));
            return Run(coordinator, new LlmPipelineContext(null, Services()));
        }, result =>
        {
            Assert.False(result.HasError, Error(result));
            Assert.Equal("FINAL", result.Value);
        });
    }

    [Fact]
    public async Task Stress_a_completion_after_the_activation_limit_always_ends_the_flow()
    {
        await RunManyAsync(150, () =>
        {
            var principalLlm = PrincipalWith(new ConcurrentQueue<string>(), [("agent_alpha", "A")],
                onInput: content => content.Contains("[Agent processes finished]", StringComparison.Ordinal) ? ScriptedLlmService.Text("late") : null);
            var coordinator = Coordinator(principalLlm, new AgentCoordinatorOptions { MaxPrincipalActivations = 1 }, ("alpha", Immediate("a")));
            return Run(coordinator, new LlmPipelineContext(null, Services()));
        }, result =>
        {
            Assert.False(result.HasError, Error(result));
            Assert.Equal("launched", result.Value);
        });
    }
}
