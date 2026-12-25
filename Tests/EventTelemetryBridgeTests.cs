using AITaskAgent.Configuration;
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Core.Steps;
using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Constants;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Results;
using AITaskAgent.LLM.Steps;
using AITaskAgent.Observability;
using AITaskAgent.Observability.Events;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using System.Diagnostics;
using SystemJson = System.Text.Json.JsonSerializer;

namespace AITaskAgent.Tests;

/// <summary>
/// The event bridge turns the events of the channel into spans on <c>AITaskAgent.Events</c>: which events, with what
/// tags, under which parent, and with what left out unless the host asks for content. The listener is process-wide, so
/// every test finds its own spans by a correlation id of its own.
/// </summary>
public sealed class EventTelemetryBridgeTests
{
    /// <summary>Records every stopped span of the framework's two sources.</summary>
    private sealed class SpanLog : IDisposable
    {
        private readonly ActivityListener _listener;
        private readonly List<Activity> _all = [];

        public SpanLog()
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name is "AITaskAgent" or "AITaskAgent.Events",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                SampleUsingParentId = (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = activity => { lock (_all) { _all.Add(activity); } }
            };
            ActivitySource.AddActivityListener(_listener);
        }

        public List<Activity> All()
        {
            lock (_all)
            {
                return [.. _all];
            }
        }

        /// <summary>The event spans of one run (by correlation id), after the sentinel event proved the handler caught up.</summary>
        public async Task<List<Activity>> EventSpansAsync(IEventChannel channel, string correlationId)
        {
            // The subscriber handles events in order, so once the sentinel has its span, everything sent before it has too.
            await channel.SendAsync(new PipelineCompletedEvent { StepName = "sentinel", PipelineName = "sentinel", CorrelationId = correlationId });
            await WaitUntilAsync(
                () => All().Any(a => a.OperationName == "Event.pipeline.completed" && Correlation(a) == correlationId && Equals(a.GetTagItem("pipeline.name"), "sentinel")),
                () => string.Join(", ", All().Where(a => Correlation(a) == correlationId).Select(a => a.OperationName)));
            return [.. All().Where(a => a.Source.Name == "AITaskAgent.Events" && Correlation(a) == correlationId && !Equals(a.GetTagItem("pipeline.name"), "sentinel"))];
        }

        public void Dispose() => _listener.Dispose();
    }

    private static string? Correlation(Activity a) => a.GetTagItem("correlation.id") as string;

    private static async Task WaitUntilAsync(Func<bool> condition, Func<string>? describe = null)
    {
        DateTime limit = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < limit, "timed out waiting for the event handler; spans of the run: " + describe?.Invoke());
            await Task.Delay(10);
        }
    }

    private static string NewId() => "bridge-" + Guid.NewGuid().ToString("N");

    private static (EventChannel Channel, EventTelemetryBridge Bridge) Wire(EventTelemetryOptions? options = null)
    {
        var channel = new EventChannel();
        return (channel, new EventTelemetryBridge(channel, options));
    }

    [Fact]
    public async Task A_streaming_chunk_makes_no_span_and_the_final_response_carries_the_usage()
    {
        using var spans = new SpanLog();
        (EventChannel channel, EventTelemetryBridge bridge) = Wire();
        using (bridge)
        {
            string id = NewId();
            await channel.SendAsync(new LlmResponseEvent { StepName = "Writer", CorrelationId = id, Content = "ho", FinishReason = FinishReason.Streaming });
            await channel.SendAsync(new LlmResponseEvent { StepName = "Writer", CorrelationId = id, Content = "", FinishReason = FinishReason.Streaming, IsThinking = true });
            await channel.SendAsync(new LlmResponseEvent
            {
                StepName = "Writer", CorrelationId = id, Content = "hola", FinishReason = FinishReason.Stop,
                TokensUsed = 10, PromptTokens = 6, CompletionTokens = 4, CachedPromptTokens = 2, CostUsd = 0.0123m,
                Model = "gpt-test", Provider = "azure"
            });

            Activity span = Assert.Single(await spans.EventSpansAsync(channel, id));

            Assert.Equal("Event.llm.response", span.OperationName);
            Assert.Equal("llm.response", span.GetTagItem("event.type"));
            Assert.Equal("Writer", span.GetTagItem("step.name"));
            Assert.Equal(10, span.GetTagItem("llm.tokens_used"));
            Assert.Equal(6, span.GetTagItem("llm.prompt_tokens"));
            Assert.Equal(4, span.GetTagItem("llm.completion_tokens"));
            Assert.Equal(2, span.GetTagItem("llm.cached_prompt_tokens"));
            Assert.Equal(0.0123, span.GetTagItem("llm.cost_usd"));
            Assert.Equal("gpt-test", span.GetTagItem("llm.model"));
            Assert.Equal("azure", span.GetTagItem("llm.provider"));
            Assert.Equal("Stop", span.GetTagItem("llm.finish_reason"));
        }
    }

    [Fact]
    public async Task Content_stays_out_of_the_spans_by_default()
    {
        using var spans = new SpanLog();
        (EventChannel channel, EventTelemetryBridge bridge) = Wire();
        using (bridge)
        {
            string id = NewId();
            await channel.SendAsync(new LlmResponseEvent { StepName = "Writer", CorrelationId = id, Content = "the secret answer", FinishReason = FinishReason.Stop });
            await channel.SendAsync(new LlmRequestEvent { StepName = "Writer", CorrelationId = id, SystemPrompt = "secret system", UserMessage = "secret user", Model = "m", Tools = ["echo", "search"], HistoryMessages = 3 });
            await channel.SendAsync(new ToolCompletedEvent
            {
                StepName = "Writer", CorrelationId = id, ToolName = "echo", Success = true, Duration = TimeSpan.FromMilliseconds(5),
                Display = "echo secret", AdditionalData = new Dictionary<string, object> { ["parameters"] = "{\"q\":\"secret\"}", ["result"] = "secret result" }
            });

            List<Activity> found = await spans.EventSpansAsync(channel, id);

            Assert.Equal(3, found.Count);
            foreach (Activity span in found)
            {
                Assert.DoesNotContain(span.TagObjects, t => t.Value?.ToString()?.Contains("secret", StringComparison.Ordinal) == true);
                Assert.DoesNotContain(span.TagObjects, t => t.Key is "llm.content" or "llm.system_prompt" or "llm.user_message" or "event.display" or "event.data");
            }

            // What is not content still goes: the sizes and names an operator needs.
            Activity request = found.Single(a => a.OperationName == "Event.llm.request");
            Assert.Equal(3, request.GetTagItem("llm.history_messages"));
            Assert.Equal(["echo", "search"], Assert.IsType<string[]>(request.GetTagItem("llm.tools")));
            Assert.Equal("echo", found.Single(a => a.OperationName == "Event.tool.completed").GetTagItem("tool.name"));
        }
    }

    [Fact]
    public async Task With_IncludeContent_the_spans_carry_the_content_cut_at_the_limit()
    {
        using var spans = new SpanLog();
        (EventChannel channel, EventTelemetryBridge bridge) = Wire(new EventTelemetryOptions { IncludeContent = true, MaxContentChars = 20 });
        using (bridge)
        {
            string id = NewId();
            await channel.SendAsync(new LlmResponseEvent { StepName = "Writer", CorrelationId = id, Content = new string('x', 50), FinishReason = FinishReason.Stop });
            await channel.SendAsync(new ToolCompletedEvent
            {
                StepName = "Writer", CorrelationId = id, ToolName = "echo", Success = true,
                AdditionalData = new Dictionary<string, object> { ["result"] = "ok" }
            });

            List<Activity> found = await spans.EventSpansAsync(channel, id);

            Assert.Equal(new string('x', 20) + "...", found.Single(a => a.OperationName == "Event.llm.response").GetTagItem("llm.content"));
            Assert.Contains("\"result\":\"ok\"", (string?)found.Single(a => a.OperationName == "Event.tool.completed").GetTagItem("event.data"));
        }
    }

    private static Task Chunk(EventChannel channel, string id, string text, string step = "Writer", string? path = null, bool thinking = false, int choice = 0) =>
        channel.SendAsync(new LlmResponseEvent { StepName = step, StepPath = path, CorrelationId = id, Content = text, FinishReason = FinishReason.Streaming, IsThinking = thinking, ChoiceIndex = choice });

    private static Task Final(EventChannel channel, string id, string content = "", string step = "Writer", string? path = null, int choice = 0) =>
        channel.SendAsync(new LlmResponseEvent { StepName = step, StepPath = path, CorrelationId = id, Content = content, FinishReason = FinishReason.Stop, ChoiceIndex = choice, TokensUsed = 7, Model = "m" });

    [Fact]
    public async Task With_IncludeContent_the_final_response_span_carries_the_answer_glued_from_its_chunks()
    {
        using var spans = new SpanLog();
        (EventChannel channel, EventTelemetryBridge bridge) = Wire(new EventTelemetryOptions { IncludeContent = true });
        using (bridge)
        {
            string id = NewId();
            await Chunk(channel, id, "Hello, ");
            await Chunk(channel, id, "wor");
            await Chunk(channel, id, "ld");
            await Final(channel, id);

            Activity span = Assert.Single(await spans.EventSpansAsync(channel, id));

            Assert.Equal("Hello, world", span.GetTagItem("llm.content"));
            Assert.Equal(7, span.GetTagItem("llm.tokens_used"));
            Assert.Equal(0, bridge.PendingStreams);
        }
    }

    [Fact]
    public async Task Without_IncludeContent_nothing_is_accumulated_and_the_span_has_no_content()
    {
        using var spans = new SpanLog();
        (EventChannel channel, EventTelemetryBridge bridge) = Wire();
        using (bridge)
        {
            string id = NewId();
            await Chunk(channel, id, "secret ");
            await Chunk(channel, id, "answer");
            await spans.EventSpansAsync(channel, id + "-other"); // the handler has seen both chunks
            Assert.Equal(0, bridge.PendingStreams);
            await Final(channel, id);

            Activity span = Assert.Single(await spans.EventSpansAsync(channel, id));

            Assert.DoesNotContain(span.TagObjects, t => t.Key == "llm.content");
            Assert.DoesNotContain(span.TagObjects, t => t.Value?.ToString()?.Contains("secret", StringComparison.Ordinal) == true);
        }
    }

    [Fact]
    public async Task The_assembled_answer_is_cut_at_MaxContentChars_and_marked()
    {
        using var spans = new SpanLog();
        (EventChannel channel, EventTelemetryBridge bridge) = Wire(new EventTelemetryOptions { IncludeContent = true, MaxContentChars = 10 });
        using (bridge)
        {
            string id = NewId();
            await Chunk(channel, id, "0123456");
            await Chunk(channel, id, "789ABCDEF");
            await Chunk(channel, id, "more and more");
            await Final(channel, id);

            Activity span = Assert.Single(await spans.EventSpansAsync(channel, id));

            Assert.Equal("0123456789...", span.GetTagItem("llm.content"));
        }
    }

    [Fact]
    public async Task Interleaved_runs_and_steps_do_not_mix_their_answers()
    {
        using var spans = new SpanLog();
        (EventChannel channel, EventTelemetryBridge bridge) = Wire(new EventTelemetryOptions { IncludeContent = true });
        using (bridge)
        {
            string a = NewId();
            string b = NewId();
            await Chunk(channel, a, "A1 ");
            await Chunk(channel, b, "B1 ");
            await Chunk(channel, a, "A2", path: "Coordinator/x/p-1.1/1");
            await Chunk(channel, a, "same step, other path", path: "Coordinator/x/p-1.2/1");
            await Chunk(channel, b, "B2");
            await Chunk(channel, a, "second choice", choice: 1);
            await Final(channel, b);
            await Final(channel, a);
            await Final(channel, a, path: "Coordinator/x/p-1.1/1");
            await Final(channel, a, path: "Coordinator/x/p-1.2/1");
            await Final(channel, a, choice: 1);

            List<Activity> forA = await spans.EventSpansAsync(channel, a);
            List<Activity> forB = await spans.EventSpansAsync(channel, b);

            Assert.Equal("B1 B2", Assert.Single(forB).GetTagItem("llm.content"));
            Assert.Equal(
                ["A1 ", "A2", "same step, other path", "second choice"],
                forA.Select(x => (string)x.GetTagItem("llm.content")!).Order().ToArray());
            Assert.Equal(0, bridge.PendingStreams);
        }
    }

    [Fact]
    public async Task The_chunks_of_a_run_that_never_got_a_final_event_are_dropped_when_the_pipeline_completes()
    {
        using var spans = new SpanLog();
        (EventChannel channel, EventTelemetryBridge bridge) = Wire(new EventTelemetryOptions { IncludeContent = true });
        using (bridge)
        {
            string id = NewId();
            string other = NewId();
            await Chunk(channel, id, "orphan");
            await Chunk(channel, other, "alive");
            await channel.SendAsync(new PipelineCompletedEvent { StepName = "p", PipelineName = "p", CorrelationId = id });
            await spans.EventSpansAsync(channel, other + "-sync");
            Assert.Equal(1, bridge.PendingStreams);

            await Final(channel, id);
            await Final(channel, other);

            Activity late = Assert.Single(await spans.EventSpansAsync(channel, id), a => a.OperationName == "Event.llm.response");
            Assert.Equal(string.Empty, late.GetTagItem("llm.content"));
            Assert.Equal("alive", Assert.Single(await spans.EventSpansAsync(channel, other)).GetTagItem("llm.content"));
            Assert.Equal(0, bridge.PendingStreams);
        }
    }

    [Fact]
    public async Task Thinking_chunks_stay_out_of_the_answer()
    {
        using var spans = new SpanLog();
        (EventChannel channel, EventTelemetryBridge bridge) = Wire(new EventTelemetryOptions { IncludeContent = true });
        using (bridge)
        {
            string id = NewId();
            await Chunk(channel, id, "let me think about it", thinking: true);
            await Chunk(channel, id, "42");
            await Final(channel, id);

            Activity span = Assert.Single(await spans.EventSpansAsync(channel, id));

            Assert.Equal("42", span.GetTagItem("llm.content"));
        }
    }

    [Fact]
    public async Task A_final_response_with_its_own_content_keeps_it()
    {
        using var spans = new SpanLog();
        (EventChannel channel, EventTelemetryBridge bridge) = Wire(new EventTelemetryOptions { IncludeContent = true });
        using (bridge)
        {
            string id = NewId();
            await Chunk(channel, id, "from the chunks");
            await Final(channel, id, content: "from the final event");

            Activity span = Assert.Single(await spans.EventSpansAsync(channel, id));

            Assert.Equal("from the final event", span.GetTagItem("llm.content"));
            Assert.Equal(0, bridge.PendingStreams);
        }
    }

    [Fact]
    public async Task Calls_that_never_end_are_bounded_and_disposing_the_bridge_drops_them()
    {
        using var spans = new SpanLog();
        (EventChannel channel, EventTelemetryBridge bridge) = Wire(new EventTelemetryOptions { IncludeContent = true });
        string id = NewId();
        for (int i = 0; i < StreamedContentAssembler.MaxLiveEntries + 40; i++)
        {
            await Chunk(channel, id, "x", path: "p/" + i);
        }

        await spans.EventSpansAsync(channel, id + "-sync");
        Assert.Equal(StreamedContentAssembler.MaxLiveEntries, bridge.PendingStreams);

        bridge.Dispose();
        Assert.Equal(0, bridge.PendingStreams);
    }

    [Fact]
    public async Task A_completion_event_becomes_a_span_that_ends_at_its_timestamp_and_lasts_its_duration()
    {
        using var spans = new SpanLog();
        (EventChannel channel, EventTelemetryBridge bridge) = Wire();
        using (bridge)
        {
            string id = NewId();
            DateTimeOffset end = DateTimeOffset.UtcNow.AddSeconds(-30);
            await channel.SendAsync(new StepCompletedEvent
            {
                StepName = "Slow", CorrelationId = id, Success = true, Duration = TimeSpan.FromMilliseconds(250), Timestamp = end
            });

            Activity span = Assert.Single(await spans.EventSpansAsync(channel, id));

            Assert.Equal(end.UtcDateTime, span.StartTimeUtc + span.Duration);
            Assert.Equal(250, span.Duration.TotalMilliseconds, precision: 0);
            Assert.Equal(end.UtcDateTime.AddMilliseconds(-250), span.StartTimeUtc);
        }
    }

    [Fact]
    public async Task Start_markers_and_free_form_progress_make_no_span()
    {
        using var spans = new SpanLog();
        (EventChannel channel, EventTelemetryBridge bridge) = Wire();
        using (bridge)
        {
            string id = NewId();
            await channel.SendAsync(new StepStartedEvent { StepName = "A", CorrelationId = id });
            await channel.SendAsync(new ToolStartedEvent { StepName = "A", CorrelationId = id, ToolName = "echo" });
            await channel.SendAsync(new TagStartedEvent { StepName = "A", CorrelationId = id, TagName = "t" });
            await channel.SendAsync(new BranchStartedEvent { StepName = "A", CorrelationId = id });
            await channel.SendAsync(new PipelineStartedEvent { StepName = "A", PipelineName = "P", CorrelationId = id });
            await channel.SendAsync(new PipelineResumingEvent { StepName = "A", CorrelationId = id });
            await channel.SendAsync(new StepProgressEvent { StepName = "A", CorrelationId = id, EventType = "file.read", Message = "m" });
            await channel.SendAsync(new StepCompletedEvent { StepName = "A", CorrelationId = id, Success = true });

            Activity only = Assert.Single(await spans.EventSpansAsync(channel, id));

            Assert.Equal("Event.step.completed", only.OperationName);
        }
    }

    [Fact]
    public async Task A_failed_step_marks_its_span_as_an_error_but_a_suspended_run_is_not_one()
    {
        using var spans = new SpanLog();
        (EventChannel channel, EventTelemetryBridge bridge) = Wire();
        using (bridge)
        {
            string id = NewId();
            await channel.SendAsync(new StepCompletedEvent { StepName = "Bad", CorrelationId = id, Success = false, ErrorMessage = "boom" });
            await channel.SendAsync(new PipelineCompletedEvent { StepName = "P", PipelineName = "P", CorrelationId = id, Success = false, ErrorMessage = "Suspended awaiting input" });
            await channel.SendAsync(new StepTimeoutEvent { StepName = "Slow", CorrelationId = id, ConfiguredTimeout = TimeSpan.FromSeconds(1) });

            List<Activity> found = await spans.EventSpansAsync(channel, id);

            Activity failed = found.Single(a => a.OperationName == "Event.step.completed");
            Assert.Equal(ActivityStatusCode.Error, failed.Status);
            Assert.Equal("boom", failed.StatusDescription);
            Assert.Equal(ActivityStatusCode.Unset, found.Single(a => a.OperationName == "Event.pipeline.completed").Status);
            Assert.Equal(ActivityStatusCode.Error, found.Single(a => a.OperationName == "Event.step.timeout").Status);
        }
    }

    [Fact]
    public async Task An_event_marked_SuppressFromUser_never_reaches_the_bridge()
    {
        using var spans = new SpanLog();
        (EventChannel channel, EventTelemetryBridge bridge) = Wire();
        using (bridge)
        {
            string id = NewId();
            await channel.SendAsync(new StepCompletedEvent { StepName = "Quiet", CorrelationId = id, Success = true, SuppressFromUser = true });
            await channel.SendAsync(new StepCompletedEvent { StepName = "Loud", CorrelationId = id, Success = true });

            Activity only = Assert.Single(await spans.EventSpansAsync(channel, id));

            Assert.Equal("Loud", only.GetTagItem("step.name"));
        }
    }

    [Fact]
    public async Task Without_the_bridge_no_event_span_exists()
    {
        using var spans = new SpanLog();
        var channel = new EventChannel();
        string id = NewId();

        await channel.SendAsync(new StepCompletedEvent { StepName = "A", CorrelationId = id, Success = true });
        await Task.Delay(200);

        Assert.DoesNotContain(spans.All(), a => a.Source.Name == "AITaskAgent.Events" && Correlation(a) == id);
    }

    [Fact]
    public async Task Without_a_listener_the_bridge_does_nothing_and_does_not_throw()
    {
        // No SpanLog here: nobody listens to AITaskAgent.Events from this test (another test's listener may exist, so
        // the assertion is only that sending and disposing are safe).
        (EventChannel channel, EventTelemetryBridge bridge) = Wire();

        await channel.SendAsync(new StepCompletedEvent { StepName = "A", CorrelationId = NewId(), Success = true });
        bridge.Dispose();
        await channel.DisposeAsync();
    }

    private static ServiceProvider BuildHost(Dictionary<string, string?> settings, Action<IServiceCollection>? more = null)
    {
        IConfiguration config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddSingleton(config);
        services.AddLogging();
        services.AddAITaskAgentCore();
        more?.Invoke(services);
        ServiceProvider provider = services.BuildServiceProvider();
        provider.UseAITaskAgentCore();
        return provider;
    }

    [Fact]
    public async Task The_bridge_is_off_unless_the_configuration_or_the_extension_turns_it_on()
    {
        using var spans = new SpanLog();

        await using (ServiceProvider off = BuildHost([]))
        {
            string id = NewId();
            var channel = off.GetRequiredService<IEventChannel>();
            await channel.SendAsync(new StepCompletedEvent { StepName = "A", CorrelationId = id, Success = true });
            await Task.Delay(200);
            Assert.DoesNotContain(spans.All(), a => a.Source.Name == "AITaskAgent.Events" && Correlation(a) == id);
        }

        await using (ServiceProvider byConfig = BuildHost(new() { ["AITaskAgent:Observability:EventTelemetry:Enabled"] = "true" }))
        {
            string id = NewId();
            var channel = byConfig.GetRequiredService<IEventChannel>();
            await channel.SendAsync(new StepCompletedEvent { StepName = "A", CorrelationId = id, Success = true });
            Assert.Single(await spans.EventSpansAsync(channel, id));
        }

        await using (ServiceProvider byExtension = BuildHost([], s => s.AddAITaskAgentEventTelemetry(o => o.IncludeContent = true)))
        {
            string id = NewId();
            var channel = byExtension.GetRequiredService<IEventChannel>();
            await channel.SendAsync(new LlmResponseEvent { StepName = "A", CorrelationId = id, Content = "visible", FinishReason = FinishReason.Stop });
            Activity span = Assert.Single(await spans.EventSpansAsync(channel, id));
            Assert.Equal("visible", span.GetTagItem("llm.content"));
        }
    }

    private sealed class WorkStep(string name) : StepBase(name, typeof(IStepResult), typeof(StepResult<string>))
    {
        protected override Task<IStepResult> ExecuteAsync(
            IStepResult input, PipelineContext context, int attempt, IStepResult? lastStepResult, CancellationToken cancellationToken)
            => Task.FromResult<IStepResult>(new StepResult<string>(this, Name));
    }

    [Fact]
    public async Task The_event_spans_of_a_real_run_hang_under_the_span_of_the_step_that_raised_them()
    {
        using var spans = new SpanLog();
        (EventChannel channel, EventTelemetryBridge bridge) = Wire();
        using (bridge)
        {
            // The channel is the one the provider holds, as in a host: a pipeline disposes any other channel when the run ends.
            using ServiceProvider provider = new ServiceCollection().AddSingleton<IEventChannel>(channel).BuildServiceProvider();
            var context = new PipelineContext(channel, provider);
            await new Pipeline().ExecuteAsync("Nest", [new WorkStep("Work")], new StepResult<string>(new EmptyStep("Seed"), "seed"), context);
            string id = context.CorrelationId;

            List<Activity> events = await spans.EventSpansAsync(channel, id);
            Activity stepEvent = events.Single(a => a.OperationName == "Event.step.completed");
            Activity pipelineEvent = events.Single(a => a.OperationName == "Event.pipeline.completed");
            Activity stepSpan = spans.All().Single(a => a.OperationName == "Step.Work" && Correlation(a) == id);
            Activity pipelineSpan = spans.All().Single(a => a.OperationName == "Pipeline.Nest" && Correlation(a) == id);

            Assert.Equal(stepSpan.TraceId, stepEvent.TraceId);
            Assert.Equal(stepSpan.SpanId, stepEvent.ParentSpanId);
            Assert.Equal(pipelineSpan.TraceId, pipelineEvent.TraceId);
            Assert.Equal(pipelineSpan.SpanId, pipelineEvent.ParentSpanId);
            // And the step hangs under the pipeline: Pipeline > Step > Event.
            Assert.Equal(pipelineSpan.SpanId, stepSpan.ParentSpanId);
        }
    }

    private sealed class OneAnswerService : ILlmService
    {
        public string Name => "stub";

        public Task<LlmResult> InvokeAsync(LlmRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(LlmResult.Success(
                [new LlmResponse { Content = "hola", FinishReason = FinishReason.Stop }],
                tokensUsed: 30, promptTokens: 20, completionTokens: 10, model: "stub-model"));

        public async IAsyncEnumerable<LlmStreamChunk> InvokeStreamingAsync(LlmRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new LlmStreamChunk { Delta = "ho" };
            yield return new LlmStreamChunk { Delta = "la" };
            yield return new LlmStreamChunk
            {
                Delta = "", IsComplete = true, FinishReason = FinishReason.Stop, TokensUsed = 30, PromptTokens = 20, CompletionTokens = 10
            };
        }

        public int EstimateTokenCount(string text) => text.Length / 4;
        public int GetMaxContextTokens(string? model = null) => 8192;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_final_response_event_hangs_under_the_LLM_call_it_reports(bool streaming)
    {
        using var spans = new SpanLog();
        (EventChannel channel, EventTelemetryBridge bridge) = Wire();
        using (bridge)
        {
            var provider = new LlmProvider { Service = new OneAnswerService(), Models = [] };
            IStep step = new StatelessTemplateLlmStep<LlmStringStepResult, LlmStringStepResult>(
                "Ask",
                LlmAgent.FromProfile(new LlmProfile { Provider = provider, Model = "stub", Inference = new LlmInferenceSettings { UseStreaming = streaming } }),
                templateProvider: null,
                promptTemplateString: "{{Input}}");
            var context = new LlmPipelineContext(channel);

            await step.ExecuteAsync(new LlmStringStepResult(new EmptyStep("Seed")) { Content = "hi" }, context, attempt: 1, lastStepResult: null, CancellationToken.None);

            List<Activity> events = await spans.EventSpansAsync(channel, context.CorrelationId);
            Activity final = events.Single(a => a.OperationName == "Event.llm.response");
            Activity call = spans.All().Single(a => a.OperationName == "LLM.Invoke" && a.SpanId == final.ParentSpanId);

            Assert.Equal(call.TraceId, final.TraceId);
            Assert.Equal(30, final.GetTagItem("llm.tokens_used"));
            Assert.Single(events, a => a.OperationName == "Event.llm.request");
        }
    }

    [Fact]
    public void The_trace_context_never_reaches_the_json_of_an_event()
    {
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "AITaskAgent.Tests.TraceContext",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
        };
        ActivitySource.AddActivityListener(listener);
        using var source = new ActivitySource("AITaskAgent.Tests.TraceContext");
        using Activity? current = source.StartActivity("producer");
        Assert.NotNull(current);

        var captured = new StepCompletedEvent { StepName = "A", CorrelationId = "c", Success = true, Duration = TimeSpan.FromSeconds(1) };
        Assert.Equal(current.Context, captured.TraceContext);
        var bare = captured with { TraceContext = null };

        Assert.Equal(JsonConvert.SerializeObject(bare), JsonConvert.SerializeObject(captured));
        Assert.Equal(SystemJson.Serialize(bare), SystemJson.Serialize(captured));
        Assert.DoesNotContain("TraceContext", JsonConvert.SerializeObject(captured), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("TraceContext", SystemJson.Serialize(captured), StringComparison.OrdinalIgnoreCase);

        var progress = new StepProgressEvent { StepName = "A", EventType = "x", Message = "m" };
        Assert.Equal(current.Context, progress.TraceContext);
        Assert.DoesNotContain("TraceContext", JsonConvert.SerializeObject(progress), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("TraceContext", SystemJson.Serialize(progress), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void An_event_created_outside_any_span_has_no_trace_context()
    {
        Activity.Current = null;

        Assert.Null(new StepCompletedEvent { StepName = "A" }.TraceContext);
    }

    [Fact]
    public void A_copy_of_an_event_keeps_the_span_of_the_original()
    {
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "AITaskAgent.Tests.TraceContextCopy",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
        };
        ActivitySource.AddActivityListener(listener);
        using var source = new ActivitySource("AITaskAgent.Tests.TraceContextCopy");
        StepCompletedEvent original;
        ActivityContext? producer;
        using (Activity? span = source.StartActivity("producer"))
        {
            producer = span?.Context;
            original = new StepCompletedEvent { StepName = "A" };
        }

        // Enrichment hooks rebuild events with `with`, outside the producer's span.
        StepCompletedEvent enriched = original with { Display = "shown" };

        Assert.NotNull(producer);
        Assert.Equal(producer, enriched.TraceContext);
    }
}
