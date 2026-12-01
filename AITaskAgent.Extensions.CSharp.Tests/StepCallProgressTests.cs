using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Models;
using AITaskAgent.CSharp;
using AITaskAgent.Observability;
using AITaskAgent.Observability.Events;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using System.Collections.Concurrent;

namespace AITaskAgent.CSharp.Tests;

/// <summary>What the body of a <c>CSharpStep</c> tells the outside while it runs: <c>call.ProgressAsync</c> (an event) and <c>call.Log</c> (the step's logger).</summary>
public sealed class StepCallProgressTests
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

    /// <summary>A logging provider that keeps every line with its category and level.</summary>
    private sealed class RecordingLogs : ILoggerProvider
    {
        public ConcurrentQueue<(string Category, LogLevel Level, string Text)> Lines { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Category(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class Category(RecordingLogs owner, string name) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => owner.Lines.Enqueue((name, logLevel, formatter(state, exception)));
        }
    }

    [Fact]
    public async Task Progress_and_ProgressAsync_send_the_progress_event_of_the_step_with_its_figures_and_event_type()
    {
        (string yaml, CSharpStepSource source) = UnitHarness.Step("load", """
            await call.ProgressAsync("reading", 1, 3);
            await call.ProgressAsync("no figures");
            await call.ProgressAsync("custom", total: 9, eventType: "import.row");
            call.Progress("sync", 3, 3);
            return call.Ok("done");
            """);
        using UnitHarness harness = await UnitHarness.CreateAsync(CSharpUnitSources.Of([source]));
        RecordingChannel channel = new();
        PipelineContext context = new(channel, harness.Services) { CorrelationId = "run-1" };

        IStepResult result = await harness.RunAsync(UnitHarness.Document(yaml), new JObject(), context);

        Assert.False(result.HasError, result.Error?.Message);
        StepProgressEvent[] events = [.. channel.Events.OfType<StepProgressEvent>()];
        Assert.Equal(
            [
                ("load", "progress", "reading", 1, 3), ("load", "progress", "no figures", null, null), ("load", "import.row", "custom", null, 9),
                ("load", "progress", "sync", 3, 3),
            ],
            events.Select(e => (e.StepName, e.EventType, e.Message, e.CurrentProgress, e.TotalProgress)));
        Assert.All(events, e => Assert.Equal("run-1", e.CorrelationId));
        Assert.Equal("progress", StepCall.ProgressEventType);
    }

    [Fact]
    public async Task ProgressAsync_without_an_event_channel_does_nothing_and_the_step_succeeds()
    {
        (string yaml, CSharpStepSource source) = UnitHarness.Step("quiet", """
            await call.ProgressAsync("nobody listens", 1, 1);
            return call.Ok(7);
            """);
        using UnitHarness harness = await UnitHarness.CreateAsync(CSharpUnitSources.Of([source]));

        IStepResult result = await harness.RunAsync(UnitHarness.Document(yaml));

        Assert.False(result.HasError, result.Error?.Message);
        Assert.Equal(7, (int)(JToken)result.Value!);
    }

    [Fact]
    public async Task Log_writes_under_the_category_of_the_step_with_the_level_given()
    {
        (string yaml, CSharpStepSource source) = UnitHarness.Step("audit", """
            call.Log("plain");
            call.Log("careful", Microsoft.Extensions.Logging.LogLevel.Warning);
            call.Log("detail", Microsoft.Extensions.Logging.LogLevel.Debug);
            return call.Ok();
            """);
        RecordingLogs logs = new();
        using UnitHarness harness = await UnitHarness.CreateAsync(
            CSharpUnitSources.Of([source]), configure: s => s.AddLogging(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Trace)));

        IStepResult result = await harness.RunAsync(UnitHarness.Document(yaml));

        Assert.False(result.HasError, result.Error?.Message);
        Assert.Equal("CSharpStep.audit", StepCall.LogCategory("audit"));
        Assert.Equal(
            [(LogLevel.Information, "plain"), (LogLevel.Warning, "careful"), (LogLevel.Debug, "detail")],
            logs.Lines.Where(l => l.Category == StepCall.LogCategoryPrefix + "audit").Select(l => (l.Level, l.Text)));
    }
}
