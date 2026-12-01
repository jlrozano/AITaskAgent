using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Core.Steps;
using AITaskAgent.Observability;
using AITaskAgent.Observability.Events;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;

namespace AITaskAgent.Tests;

/// <summary>
/// <see cref="PipelineResumingEvent"/> and <see cref="PipelineResumedEvent"/> existed but nothing emitted them, so a
/// host could not tell a resumed run from a fresh one in the event stream. Resuming opens a resumed run; Resumed marks
/// the moment the answer is handed over, and is absent when a paused run rejects the answer and suspends again.
/// </summary>
public sealed class PipelineResumeEventsTests
{
    /// <summary>Optionally leaves a suspension request in the context; returns "{name}-out".</summary>
    private sealed class AskingStep(string name, SuspensionRequest? request = null) : StepBase(name, typeof(IStepResult), typeof(IStepResult))
    {
        protected override Task<IStepResult> ExecuteAsync(IStepResult input, PipelineContext context, int attempt, IStepResult? lastStepResult, CancellationToken cancellationToken)
        {
            if (request != null)
            {
                PipelineSuspension.Request(context, request);
            }

            return Task.FromResult<IStepResult>(new StepResult<string>(this, $"{Name}-out"));
        }
    }

    private static readonly IServiceProvider Services = new ServiceCollection().BuildServiceProvider();

    private static IStepResult Start => new StepResult<string>(new EmptyStep(), "start");

    private static IStepResult Answer(object value) => new StepResult<object>(new EmptyStep("Human"), value);

    private static List<IProgressEvent> Since(CapturingChannel channel, int count) => [.. channel.Events.Skip(count)];

    [Fact]
    public async Task A_run_suspended_at_a_step_emits_resuming_then_resumed_when_the_step_gets_its_input()
    {
        var channel = new CapturingChannel();
        var context = new PipelineContext(channel, Services);
        IStep[] steps = [new AskingStep("before"), new GroupStep("grp", [new SuspendStep("ask")]), new AskingStep("after")];

        var first = await new Pipeline().ExecuteAsync("resume", steps, Start, context);
        Assert.NotNull(first.SuspendInfo);
        Assert.DoesNotContain(channel.Events, e => e is PipelineResumingEvent or PipelineResumedEvent);
        var mark = channel.Events.Count;

        var resumed = await new Pipeline().ExecuteAsync("resume", steps, Answer(new JObject { ["ok"] = true }), context);

        Assert.Null(resumed.SuspendInfo);
        var events = Since(channel, mark);
        var started = events.FindIndex(e => e is PipelineStartedEvent);
        var resumingIndex = events.FindIndex(e => e is PipelineResumingEvent);
        var resumedIndex = events.FindIndex(e => e is PipelineResumedEvent);
        Assert.True(started >= 0 && started < resumingIndex && resumingIndex < resumedIndex);

        var resuming = (PipelineResumingEvent)events[resumingIndex];
        Assert.Equal("grp/ask", resuming.StepPath);
        Assert.Equal("grp/ask", resuming.TargetStepPath);
        Assert.Equal("ask", resuming.StepName);
        Assert.Equal(context.CorrelationId, resuming.CorrelationId);

        var resumedEvent = (PipelineResumedEvent)events[resumedIndex];
        Assert.Equal("grp/ask", resumedEvent.StepPath);
        Assert.Equal("grp/ask", resumedEvent.TargetStepPath);
        Assert.Equal("ask", resumedEvent.StepName);
        Assert.Equal(context.CorrelationId, resumedEvent.CorrelationId);
        Assert.Single(events, e => e is PipelineResumedEvent);

        // Resumed comes before the step completes again.
        var askCompleted = events.FindIndex(e => e is StepCompletedEvent { StepName: "ask" });
        Assert.True(resumedIndex < askCompleted);
    }

    [Fact]
    public async Task A_run_paused_between_steps_emits_resumed_when_the_answer_is_accepted()
    {
        var channel = new CapturingChannel();
        var context = new PipelineContext(channel, Services);
        IStep[] steps = [new AskingStep("A", new SuspensionRequest { Message = "Go on?" }), new AskingStep("B")];

        await new Pipeline().ExecuteAsync("pause", steps, Start, context);
        var mark = channel.Events.Count;

        var resumed = await new Pipeline().ExecuteAsync("pause", steps, Answer("yes"), context);

        Assert.Null(resumed.SuspendInfo);
        var events = Since(channel, mark);
        var resuming = Assert.Single(events.OfType<PipelineResumingEvent>());
        Assert.Equal("A", resuming.StepPath);
        Assert.Null(resuming.TargetStepPath);
        var resumedEvent = Assert.Single(events.OfType<PipelineResumedEvent>());
        Assert.Equal("A", resumedEvent.StepPath);
        Assert.Equal("A", resumedEvent.StepName);
        Assert.Null(resumedEvent.TargetStepPath);
        Assert.True(events.IndexOf(resuming) < events.IndexOf(resumedEvent));
        Assert.True(events.IndexOf(resumedEvent) < events.FindIndex(e => e is StepStartedEvent { StepName: "B" }));
    }

    [Fact]
    public async Task A_rejected_answer_to_a_pause_emits_resuming_but_not_resumed()
    {
        var channel = new CapturingChannel();
        var context = new PipelineContext(channel, Services);
        IStep[] steps =
        [
            new AskingStep("A", new SuspensionRequest
            {
                Message = "Approve?",
                ResponseSchema = """{ "type": "object", "properties": { "approved": { "type": "boolean" } }, "required": ["approved"] }"""
            }),
            new AskingStep("B")
        ];

        await new Pipeline().ExecuteAsync("pause", steps, Start, context);
        var mark = channel.Events.Count;

        var rejected = await new Pipeline().ExecuteAsync("pause", steps, Answer("sure"), context);

        Assert.IsType<AwaitingInputResult>(rejected);
        var events = Since(channel, mark);
        Assert.Single(events.OfType<PipelineResumingEvent>());
        Assert.DoesNotContain(events, e => e is PipelineResumedEvent);
        Assert.Single(events.OfType<PipelineSuspendedEvent>());
    }

    [Fact]
    public async Task A_fresh_run_emits_neither()
    {
        var channel = new CapturingChannel();
        await new Pipeline().ExecuteAsync("fresh", [new AskingStep("A")], Start, new PipelineContext(channel, Services));

        Assert.DoesNotContain(channel.Events, e => e is PipelineResumingEvent or PipelineResumedEvent);
    }
}
