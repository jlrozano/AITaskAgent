using AITaskAgent.Agents.Events;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Core.Steps;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Results;
using AITaskAgent.LLM.Steps;
using AITaskAgent.Observability;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Diagnostics;

namespace AITaskAgent.Agents.Tests;

/// <summary>
/// An agent has a span per activation, put by the session, and the answer to its question continues the trace of the flow
/// although it arrives in another one (the host's request).
/// </summary>
public sealed class AgentTraceTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    private sealed class Logs : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<(LogLevel Level, string Line)> Lines { get; } = new();
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Lines.Enqueue((logLevel, formatter(state, exception)));
        public void Dispose() { }
    }

    [Fact]
    public async Task Links_say_what_woke_the_principal_and_whose_result_each_one_used()
    {
        ConcurrentQueue<Activity> spans = new();
        using ActivityListener listener = new()
        {
            ShouldListenTo = source => source.Name == "AITaskAgent",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = spans.Enqueue
        };
        ActivitySource.AddActivityListener(listener);

        // alpha; when it ends, beta with alpha's result; when it ends, the principal reads beta's and answers.
        ScriptedLlmService principal = new((request, _) =>
        {
            var last = request.Conversation.History.Messages[^1].Content!;
            return Task.FromResult(
                last == "go" ? ScriptedLlmService.ToolCalls(("agent_alpha", """{"task":"find"}"""))
                : last.Contains("agent 'alpha'") ? ScriptedLlmService.ToolCalls(("agent_beta", """{"task":"write","inputs":["p-1"]}"""))
                : last.Contains("agent 'beta'") ? ScriptedLlmService.ToolCalls((AgentToolNames.ReadResults, """{"processIds":["p-2"]}"""))
                : ScriptedLlmService.Text("ok"));
        });
        AgentCoordinatorStep coordinator = new("Coordinator", LlmStep("Principal", principal),
        [
            new AgentCatalogEntry("alpha", "Finds.", LlmStep("Alpha", new((_, _) => Task.FromResult(ScriptedLlmService.Text("found"))))),
            new AgentCatalogEntry("beta", "Writes.", LlmStep("Beta", new((_, _) => Task.FromResult(ScriptedLlmService.Text("written")))))
        ]);
        LlmPipelineContext context = new(null, new ServiceCollection().AddAgentCoordination().BuildServiceProvider());
        var result = await new Pipeline().ExecuteAsync("flow", [coordinator], new StepResult<string>(new EmptyStep(), "go"), context).WaitAsync(Limit);
        Assert.False(result.HasError, result.Error?.Message);

        Activity[] mine = [.. spans.Where(s => Equals(s.GetTagItem("correlation.id"), context.CorrelationId)).OrderBy(s => s.StartTimeUtc)];
        Activity alpha = Assert.Single(mine, s => s.OperationName == "Agent.alpha");
        Activity beta = Assert.Single(mine, s => s.OperationName == "Agent.beta");
        Activity[] turns = [.. mine.Where(s => s.OperationName == "Agent.principal")];

        static (string?, ActivitySpanId)[] Links(Activity s) => [.. s.Links.Select(l => (l.Tags!.First(t => t.Key == "link.type").Value as string, l.Context.SpanId))];
        Assert.Equal(3, turns.Length);
        Assert.Empty(turns[0].Links);
        Assert.Equal([("finished", alpha.SpanId)], Links(turns[1]));
        Assert.Equal([("finished", beta.SpanId)], Links(turns[2]));
        Assert.Equal([("input", alpha.SpanId)], Links(beta));
        Assert.Equal([("result", beta.SpanId)], Links(Assert.Single(mine, s => s.OperationName == "Tool.read_agent_results")));
        Assert.All(turns, t => Assert.Equal("completed", t.GetTagItem("agent.outcome")));

        // Acyclic: an arrow always points to something that started before.
        Assert.All(mine, s => Assert.All(s.Links, l => Assert.True(mine.Single(o => o.SpanId == l.Context.SpanId).StartTimeUtc < s.StartTimeUtc)));

        // One id for the conversation in every agent; the calls of an agent run on a conversation of its own.
        Assert.All([alpha, beta, .. turns], s => Assert.Equal(context.Conversation.ConversationId, s.GetTagItem("conversation.id")));
    }

    private static TemplateLlmStep<StepResult<string>, LlmStringStepResult> LlmStep(string name, ScriptedLlmService llm) =>
        new(name, LlmAgent.FromProfile(new LlmProfile { Provider = new LlmProvider { Service = llm }, Model = "test-model" }),
            promptTemplateString: "{{ input }}", systemTemplateString: name);

    [Fact]
    public async Task An_agent_that_asks_has_a_span_per_activation_in_the_trace_of_the_flow_and_its_life_in_the_log()
    {
        ConcurrentQueue<Activity> spans = new();
        using ActivityListener listener = new()
        {
            ShouldListenTo = source => source.Name is "AITaskAgent" or "test-host",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = spans.Enqueue
        };
        ActivitySource.AddActivityListener(listener);

        // The principal launches the agent, waits, and ends when it is told the agent finished.
        ScriptedLlmService principal = new((request, _) =>
        {
            var last = request.Conversation.History.Messages[^1].Content!;
            return Task.FromResult(last == "go"
                ? ScriptedLlmService.ToolCalls(("agent_asker", """{"task":"pick a colour"}"""))
                : ScriptedLlmService.Text("done"));
        });
        ScriptedLlmService asker = new((request, _) =>
            Task.FromResult(request.Conversation.History.Messages[^1].Content == "pick a colour"
                ? ScriptedLlmService.ToolCalls((AgentToolNames.AskUser, """{"question": "Which colour?"}"""))
                : ScriptedLlmService.Text("it is the secret blue")));
        AgentCoordinatorStep coordinator = new("Coordinator", LlmStep("Principal", principal),
            [new AgentCatalogEntry("asker", "Asks the user.", LlmStep("Asker", asker))]);

        TaskCompletionSource<AgentQuestionEvent> asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<AgentAnsweredEvent> answered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using EventChannel channel = new();
        using IDisposable subscription = channel.Subscribe((e, _) =>
        {
            if (e is AgentQuestionEvent q) asked.TrySetResult(q);
            if (e is AgentAnsweredEvent a) answered.TrySetResult(a);
            return Task.CompletedTask;
        });

        Logs logs = new();
        IServiceProvider services = new ServiceCollection()
            .AddLogging(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(logs))
            .AddAgentCoordination().BuildServiceProvider();
        LlmPipelineContext context = new(channel, services);
        var run = new Pipeline().ExecuteAsync("flow", [coordinator], new StepResult<string>(new EmptyStep(), "go"), context);
        AgentQuestionEvent question = await asked.Task.WaitAsync(Limit);

        using ActivitySource host = new("test-host");
        ActivityTraceId request;
        Activity? before = Activity.Current;
        Activity.Current = null;
        using (Activity post = host.StartActivity("POST /answer")!)
        {
            request = post.TraceId;
            Assert.True(services.GetRequiredService<AgentFlowRegistry>()
                .AnswerQuestion(context.CorrelationId, question.ProcessId, question.QuestionId, "secret blue"));
        }

        Activity.Current = before;
        var result = await run.WaitAsync(Limit);
        Assert.False(result.HasError, result.Error?.Message);
        Assert.Equal("secret blue", (await answered.Task.WaitAsync(Limit)).Answer);

        string flow = context.CorrelationId;
        Activity pipeline = Assert.Single(spans, s => s.OperationName == "Pipeline.flow" && Equals(s.GetTagItem("correlation.id"), flow));
        Activity[] activations = [.. spans.Where(s => s.OperationName == "Agent.asker" && Equals(s.GetTagItem("correlation.id"), flow)).OrderBy(s => s.StartTimeUtc)];
        Assert.Equal(2, activations.Length);
        Assert.All(activations, s => Assert.Equal(pipeline.TraceId, s.TraceId));
        Assert.All(activations, s => Assert.Equal(activations[0].ParentSpanId, s.ParentSpanId));
        Assert.Equal(["launch", "answer"], activations.Select(s => s.GetTagItem("agent.start_reason")));
        Assert.Equal(["waiting_user", "completed"], activations.Select(s => s.GetTagItem("agent.outcome")));
        Assert.Equal(request, Assert.Single(activations[1].Links).Context.TraceId);
        Assert.Contains(activations[0].Events, e => e.Name == "agent.question");
        Assert.Contains(activations[1].Events, e => e.Name == "agent.answered");

        // The work of the agent hangs from its span, and asking is not a failure.
        Assert.Contains(spans, s => s.ParentSpanId == activations[1].SpanId);
        Activity ask = Assert.Single(spans, s => s.OperationName == "Tool.ask_user" && s.TraceId == pipeline.TraceId);
        Assert.Equal(ActivityStatusCode.Ok, ask.Status);
        Assert.Equal(true, ask.GetTagItem("tool.ended_turn"));

        string[] information = [.. logs.Lines.Where(l => l.Level == LogLevel.Information).Select(l => l.Line)];
        Assert.Single(information, l => l.Contains("agent asker started"));
        Assert.Single(information, l => l.Contains("asks the User question"));
        Assert.Single(information, l => l.Contains("answered by the User"));
        Assert.Single(information, l => l.Contains("agent asker") && l.Contains("ended Completed"));
        Assert.DoesNotContain(logs.Lines, l => l.Level > LogLevel.Trace && l.Line.Contains("secret"));
        Assert.Contains(logs.Lines, l => l.Level == LogLevel.Trace && l.Line.Contains("secret blue"));
    }
}
