using AITaskAgent.Configuration;
using AITaskAgent.Core;
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Base;
using AITaskAgent.Core.Steps;
using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Resilience;
using AITaskAgent.LLM.Results;
using AITaskAgent.LLM.Steps;
using Microsoft.Extensions.DependencyInjection;
using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

namespace AITaskAgent.Tests;

/// <summary>
/// A rejection by an open circuit does not call the provider, yet it went through the same path as a real call and
/// was counted in <c>aitaskagent.llm.requests</c> and <c>aitaskagent.llm.duration</c>. It is no longer recorded.
/// Runs in the telemetry collection: it sets the process-wide metrics switch.
/// </summary>
[Collection(TelemetrySwitchCollection.Name)]
public sealed class LlmCircuitBreakerMetricsTests
{
    private sealed class FailingService(string name) : ILlmService
    {
        public int Calls;

        public string Name => name;

        public Task<LlmResult> InvokeAsync(LlmRequest request, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(LlmResult.Failure(new TimeoutException("slow"), true));
        }

        public IAsyncEnumerable<LlmStreamChunk> InvokeStreamingAsync(LlmRequest request, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException("not exercised by this test");

        public int EstimateTokenCount(string text) => text.Length / 4;
        public int GetMaxContextTokens(string? model = null) => 8192;
    }

    [Fact]
    public async Task A_call_refused_by_the_open_circuit_is_not_counted_as_an_llm_request()
    {
        var model = $"model-{Guid.NewGuid():N}";
        var service = new FailingService("primary");
        IStep step = new StatelessTemplateLlmStep<LlmStringStepResult, LlmStringStepResult>(
            "Agent",
            LlmAgent.FromProfile(new LlmProfile
            {
                Provider = new LlmProvider { Name = "p1", Service = service },
                Model = model,
                Inference = new LlmInferenceSettings { UseStreaming = false }
            }),
            templateProvider: null,
            promptTemplateString: "{{Input}}");
        var services = new ServiceCollection()
            .AddSingleton(new LlmCircuitBreakerRegistry(new CircuitBreakerOptions { FailureThreshold = 1, OpenDurationSeconds = 60 }))
            .BuildServiceProvider();
        var input = new LlmStringStepResult(new EmptyStep("Seed")) { Content = "hazlo" };

        ConcurrentQueue<string> measurements = new();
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
                if (Equals(tag.Value, model))
                {
                    measurements.Enqueue(instrument.Name);
                    return;
                }
            }
        }
        meters.SetMeasurementEventCallback<long>((instrument, _, tags, _) => Record(instrument, tags));
        meters.SetMeasurementEventCallback<double>((instrument, _, tags, _) => Record(instrument, tags));
        meters.Start();

        var oldMetrics = Telemetry.MetricsEnabled;
        try
        {
            Telemetry.MetricsEnabled = true;

            await step.ExecuteAsync(input, new LlmPipelineContext(null, services), attempt: 1, lastStepResult: null, CancellationToken.None);
            var refusedContext = new LlmPipelineContext(null, services);
            var refused = await step.ExecuteAsync(input, refusedContext, attempt: 1, lastStepResult: null, CancellationToken.None);

            Assert.True(refused.HasError);
            Assert.Equal(1, service.Calls);
            Assert.False(refusedContext.Metadata.ContainsKey("TokensUsed"));
            Assert.False(refusedContext.Metadata.ContainsKey("CostUsd"));
        }
        finally
        {
            Telemetry.MetricsEnabled = oldMetrics;
        }

        List<string> recorded = [.. measurements];
        Assert.Equal(1, recorded.Count(n => n == "aitaskagent.llm.requests"));
        Assert.Equal(1, recorded.Count(n => n == "aitaskagent.llm.duration"));
    }
}
