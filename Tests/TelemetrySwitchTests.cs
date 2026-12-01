using AITaskAgent.Configuration;
using AITaskAgent.Core;
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Base;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Core.Steps;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace AITaskAgent.Tests;

/// <summary>
/// The switches are process-wide and other tests call <c>UseAITaskAgent</c>, which sets them: these tests run alone.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class TelemetrySwitchCollection
{
    public const string Name = "Telemetry switches";
}

/// <summary>
/// <c>AITaskAgent:Observability:EnableMetrics</c> and <c>EnableTracing</c> were bound and never read: the framework
/// always created spans and recorded metrics. They now switch both off, process-wide, from <c>UseAITaskAgentCore</c>.
/// </summary>
[Collection(TelemetrySwitchCollection.Name)]
public sealed class TelemetrySwitchTests
{
    private sealed class OkStep(string name) : StepBase(name, typeof(IStepResult), typeof(IStepResult))
    {
        protected override Task<IStepResult> ExecuteAsync(IStepResult input, PipelineContext context, int attempt, IStepResult? lastStepResult, CancellationToken cancellationToken) =>
            Task.FromResult<IStepResult>(new StepResult<string>(this, "ok"));
    }

    /// <summary>Runs one pipeline and returns the spans and measurements that carry its unique names.</summary>
    private static async Task<(List<string> Spans, List<string> Measurements)> RunObservedAsync()
    {
        var pipelineName = $"telemetry-{Guid.NewGuid():N}";
        var stepName = $"step-{Guid.NewGuid():N}";
        ConcurrentQueue<string> spans = new();
        ConcurrentQueue<string> measurements = new();

        using ActivityListener activities = new()
        {
            ShouldListenTo = source => source.Name == AITaskAgentConstants.TelemetryTags.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = activity =>
            {
                if (activity.OperationName.Contains(pipelineName) || activity.OperationName.Contains(stepName))
                {
                    spans.Enqueue(activity.OperationName);
                }
            }
        };
        ActivitySource.AddActivityListener(activities);

        using MeterListener meters = new();
        meters.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == AITaskAgentConstants.TelemetryTags.MeterName)
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        void Record(Instrument instrument, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            foreach (var tag in tags)
            {
                if (Equals(tag.Value, pipelineName) || Equals(tag.Value, stepName))
                {
                    measurements.Enqueue(instrument.Name);
                    return;
                }
            }
        }
        meters.SetMeasurementEventCallback<long>((instrument, _, tags, _) => Record(instrument, tags));
        meters.SetMeasurementEventCallback<double>((instrument, _, tags, _) => Record(instrument, tags));
        meters.Start();

        var result = await new Pipeline().ExecuteAsync(
            pipelineName, [new OkStep(stepName)], new StepResult<string>(new EmptyStep(), "in"),
            new PipelineContext(null, new ServiceCollection().BuildServiceProvider()));
        Assert.False(result.HasError, result.Error?.Message);

        return ([.. spans], [.. measurements]);
    }

    private static async Task WithSwitchesAsync(bool tracing, bool metrics, Func<Task> body)
    {
        var (oldTracing, oldMetrics) = (Telemetry.TracingEnabled, Telemetry.MetricsEnabled);
        try
        {
            Telemetry.TracingEnabled = tracing;
            Telemetry.MetricsEnabled = metrics;
            await body();
        }
        finally
        {
            Telemetry.TracingEnabled = oldTracing;
            Telemetry.MetricsEnabled = oldMetrics;
        }
    }

    [Fact]
    public Task With_both_switches_on_a_run_creates_spans_and_records_metrics() =>
        WithSwitchesAsync(true, true, async () =>
        {
            var (spans, measurements) = await RunObservedAsync();

            Assert.Contains(spans, s => s.StartsWith("Pipeline."));
            Assert.Contains(spans, s => s.StartsWith("Step."));
            Assert.Contains("aitaskagent.pipeline.executions", measurements);
            Assert.Contains("aitaskagent.step.executions", measurements);
        });

    [Fact]
    public Task With_both_switches_off_a_run_creates_no_span_and_records_no_metric() =>
        WithSwitchesAsync(false, false, async () =>
        {
            var (spans, measurements) = await RunObservedAsync();

            Assert.Empty(spans);
            Assert.Empty(measurements);
        });

    [Fact]
    public Task Each_switch_acts_on_its_own() =>
        WithSwitchesAsync(false, true, async () =>
        {
            var (spans, measurements) = await RunObservedAsync();

            Assert.Empty(spans);
            Assert.NotEmpty(measurements);
        });

    [Fact]
    public Task UseAITaskAgentCore_applies_the_configured_switches() =>
        WithSwitchesAsync(true, true, async () =>
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AITaskAgent:Observability:EnableTracing"] = "false",
                ["AITaskAgent:Observability:EnableMetrics"] = "false"
            }).Build();
            var services = new ServiceCollection();
            services.AddSingleton<IConfiguration>(configuration);
            services.AddLogging();
            services.AddAITaskAgentCore();
            await using var provider = services.BuildServiceProvider();

            provider.UseAITaskAgentCore();

            Assert.False(Telemetry.TracingEnabled);
            Assert.False(Telemetry.MetricsEnabled);
        });
}
