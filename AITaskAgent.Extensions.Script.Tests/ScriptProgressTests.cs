using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Observability;
using AITaskAgent.Observability.Events;
using AITaskAgent.Script.Configuration;
using AITaskAgent.Script.Hosting;
using AITaskAgent.Script.Protocol;
using AITaskAgent.Script.Steps;
using AITaskAgent.YAML.Execution;
using AITaskAgent.YAML.Schemas;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using System.Collections.Concurrent;

namespace AITaskAgent.Script.Tests;

/// <summary>
/// <c>progress(message, current?, total?)</c> (protocol 6): a step's script reports progress and the host sends the step's
/// <see cref="StepProgressEvent"/> through the context's event channel. Only a step call has it. No LLM.
/// </summary>
[Collection("ScriptWorker")]
public sealed class ScriptProgressTests
{
    /// <summary>An event channel that keeps what it is sent, in order.</summary>
    private sealed class RecordingChannel : IEventChannel
    {
        public ConcurrentQueue<IProgressEvent> Events { get; } = new();

        public Task SendAsync<TEvent>(TEvent progressEvent, CancellationToken cancellationToken = default)
            where TEvent : IProgressEvent
        {
            Events.Enqueue(progressEvent);
            return Task.CompletedTask;
        }

        public IDisposable Subscribe(Func<IProgressEvent, CancellationToken, Task> handler, string? correlationId = null)
            => throw new NotSupportedException();

        public IEventSubscription CreateSubscription(int capacity = 100, string? correlationId = null)
            => throw new NotSupportedException();
    }

    private static Task<IStepResult> Run(ScriptStep step, PipelineContext context)
        => ((IStep)step).ExecuteAsync(new JsonStepResult(step, JValue.CreateNull()), context, 1, null, CancellationToken.None);

    [Fact]
    public void The_protocol_is_version_6()
        => Assert.Equal(6, ScriptProtocol.Version);

    [Fact]
    public async Task Progress_becomes_the_progress_event_of_the_step_in_the_order_it_was_reported()
    {
        RecordingChannel channel = new();
        PipelineContext context = new(channel, new ServiceCollection().BuildServiceProvider()) { CorrelationId = "run-1" };
        ScriptStep step = new("load")
        {
            Script = """
                progress('reading', 1, 3);
                progress({ phase: 'parse' });
                progress('almost', 2.9, null);
                progress('negative', -1.5, 4e12);
                progress();
                progress('x'.repeat(9000), 3, 3);
                return 'done';
                """,
        };

        IStepResult result = await Run(step, context);

        Assert.False(result.HasError, result.Error?.Message);
        StepProgressEvent[] events = [.. channel.Events.OfType<StepProgressEvent>()];
        Assert.Equal(6, events.Length);
        Assert.All(events, e =>
        {
            Assert.Equal("load", e.StepName);
            Assert.Equal(ScriptStep.ProgressEventType, e.EventType);
            Assert.Equal("run-1", e.CorrelationId);
        });
        Assert.Equal(
            [("reading", 1, 3), ("{\"phase\":\"parse\"}", null, null), ("almost", 2, null), ("negative", -1, int.MaxValue), ("", null, null)],
            events.Take(5).Select(e => (e.Message, e.CurrentProgress, e.TotalProgress)));
        Assert.Equal(new string('x', ScriptLimits.MaxLogLength) + "...[truncated]", events[5].Message);
        Assert.Equal((3, 3), (events[5].CurrentProgress, events[5].TotalProgress));
    }

    [Fact]
    public async Task A_figure_that_is_not_a_number_is_a_type_error_of_the_script()
    {
        RecordingChannel channel = new();
        PipelineContext context = new(channel, new ServiceCollection().BuildServiceProvider());

        IStepResult text = await Run(new ScriptStep("bad") { Script = "progress('x', 'two');" }, context);
        IStepResult nan = await Run(new ScriptStep("bad") { Script = "progress('x', 1, NaN);" }, context);

        Assert.True(text.HasError);
        Assert.Contains("TypeError: progress: current must be a number.", text.Error!.Message);
        Assert.True(nan.HasError);
        Assert.Contains("TypeError: progress: total must be a number.", nan.Error!.Message);
        Assert.Empty(channel.Events.OfType<StepProgressEvent>());
    }

    [Fact]
    public async Task Progress_without_an_event_channel_does_nothing_and_the_step_succeeds()
    {
        PipelineContext context = new(null, new ServiceCollection().BuildServiceProvider());

        IStepResult result = await Run(new ScriptStep("quiet") { Script = "progress('nobody listens', 1, 1); return 7;" }, context);

        Assert.False(result.HasError, result.Error?.Message);
        Assert.Equal(7, (int)(JToken)result.Value!);
    }

    [Fact]
    public async Task A_step_bundled_by_the_run_and_a_library_it_calls_report_progress_and_a_validator_has_no_progress()
    {
        ServiceCollection services = new();
        services.AddScriptExtension();
        services.AddScriptLibrary(new ScriptLibrary("work", """
            exports.each = function (items) { items.forEach(function (item, i) { progress('item ' + item, i + 1, items.length); }); return items.length; };
            exports.onlySteps = function (args) { return typeof progress === 'undefined' && typeof context === 'undefined' ? true : 'progress is defined in a validator'; };
            """));
        await using ServiceProvider provider = services.BuildServiceProvider();
        YamlPipelineFactory factory = new(provider, provider.GetRequiredService<IStepRegistry>(), new SchemaRegistry(), new Pipeline());
        YamlPipeline pipeline = factory.CreateFromYaml("""
            name: p
            steps:
              - id: batch
                type: ScriptStep
                uses: [work]
                validators: [js:work.onlySteps]
                script: |
                  progress('start');
                  return require('work').each(['a', 'b']);
            """);
        RecordingChannel channel = new();
        PipelineContext context = new(channel, provider) { CorrelationId = $"progress-{Guid.NewGuid():N}" };

        IStepResult result = await pipeline.ExecuteAsync(new JObject(), context).WaitAsync(TimeSpan.FromSeconds(90));

        Assert.False(result.HasError, result.Error?.Message);
        Assert.Equal(2, (int)(JToken)result.Value!);
        Assert.Equal(
            [("batch", "start", null, null), ("batch", "item a", 1, 2), ("batch", "item b", 2, 2)],
            channel.Events.OfType<StepProgressEvent>().Select(e => (e.StepName, e.Message, e.CurrentProgress, e.TotalProgress)));
    }
}
