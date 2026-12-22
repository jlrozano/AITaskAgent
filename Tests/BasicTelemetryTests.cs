using AITaskAgent.Core;
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Base;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Core.Steps;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Constants;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Results;
using AITaskAgent.LLM.Steps;
using AITaskAgent.LLM.Tools.Abstractions;
using AITaskAgent.LLM.Tools.Base;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace AITaskAgent.Tests;

/// <summary>
/// The basic telemetry is put by what executes (the tool invoker, the LLM step), not by the base class of what is executed,
/// and the content of the conversation is in it only when asked for. Alone, because the switches are process-wide.
/// </summary>
[Collection(TelemetrySwitchCollection.Name)]
public sealed class BasicTelemetryTests : IDisposable
{
    private readonly string _tool = $"tool_{Guid.NewGuid():N}";
    private readonly ConcurrentQueue<Activity> _spans = new();
    private readonly ConcurrentQueue<string> _toolRuns = new();
    private readonly ActivityListener _listener;
    private readonly MeterListener _meters = new();
    private readonly (bool Tracing, bool Metrics, bool Content, int Chars) _before =
        (Telemetry.TracingEnabled, Telemetry.MetricsEnabled, Telemetry.IncludeContent, Telemetry.MaxContentChars);

    public BasicTelemetryTests()
    {
        (Telemetry.TracingEnabled, Telemetry.MetricsEnabled, Telemetry.IncludeContent) = (true, true, false);
        _listener = new()
        {
            ShouldListenTo = source => source.Name == AITaskAgentConstants.TelemetryTags.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = _spans.Enqueue
        };
        ActivitySource.AddActivityListener(_listener);
        _meters.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Name == "aitaskagent.tool.executions")
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        _meters.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (Equals(tag.Value, _tool))
                {
                    _toolRuns.Enqueue(_tool);
                }
            }
        });
        _meters.Start();
    }

    public void Dispose()
    {
        _listener.Dispose();
        _meters.Dispose();
        (Telemetry.TracingEnabled, Telemetry.MetricsEnabled, Telemetry.IncludeContent, Telemetry.MaxContentChars) = _before;
    }

    private sealed class ListLogger : ILogger
    {
        public ConcurrentQueue<(LogLevel Level, string Line)> Lines { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Lines.Enqueue((logLevel, formatter(state, exception)));
    }

    private sealed class PlainTool(string name, Func<string> run) : ITool
    {
        public string Name => name;
        public string Description => "test";
        public bool IsReadOnly => true;
        public ToolDefinition GetDefinition() => new() { Name = Name, Description = Description, ParametersJsonSchema = "{}" };
        public Task<string> ExecuteAsync(string argumentsJson, PipelineContext context, string stepName, ILogger logger, CancellationToken cancellationToken) =>
            Task.FromResult(run());
    }

    private sealed class DerivedTool(string name) : LlmTool
    {
        public override string Name => name;
        public override string Description => "test";
        protected override BinaryData ParametersSchema => BinaryData.FromString("{}");
        protected override void EnrichActivityBefore(Activity? activity, string argumentsJson, PipelineContext context) => activity?.SetTag("mine", true);
        protected override Task<string> InternalExecuteAsync(string argumentsJson, PipelineContext context, ILogger logger, CancellationToken cancellationToken) =>
            Task.FromResult("result-text");
    }

    private sealed class Decorator(ITool inner) : ITool
    {
        public string Name => inner.Name;
        public string Description => inner.Description;
        public bool IsReadOnly => true;
        public ToolDefinition GetDefinition() => inner.GetDefinition();
        public Task<string> ExecuteAsync(string argumentsJson, PipelineContext context, string stepName, ILogger logger, CancellationToken cancellationToken) =>
            inner.ExecuteAsync(argumentsJson, context, stepName, logger, cancellationToken);
    }

    private static PipelineContext Context() => new(null, new ServiceCollection().BuildServiceProvider());

    private Activity Span() => Assert.Single(_spans, s => s.OperationName == $"Tool.{_tool}");

    [Theory]
    [InlineData("plain")]
    [InlineData("derived")]
    [InlineData("decorated")]
    [InlineData("direct")]
    public async Task Any_tool_gets_one_span_and_one_metric_per_call(string kind)
    {
        ListLogger logger = new();
        ITool tool = kind switch
        {
            "plain" => new PlainTool(_tool, () => "result-text"),
            "decorated" => new Decorator(new DerivedTool(_tool)),
            _ => new DerivedTool(_tool)
        };

        string result = kind == "direct"
            ? await tool.ExecuteAsync("{\"secret\":1}", Context(), "Ask", logger)
            : await ToolInvoker.InvokeAsync(tool, "{\"secret\":1}", Context(), "Ask", logger);

        Assert.Equal("result-text", result);
        Activity span = Span();
        Assert.Equal(ActivityStatusCode.Ok, span.Status);
        Assert.Equal(true, span.GetTagItem("tool.success"));
        Assert.Equal(kind == "plain" ? null : true, span.GetTagItem("mine"));
        Assert.Null(span.GetTagItem("tool.arguments"));
        Assert.Single(_toolRuns);

        // Arguments and result are content: at trace level and nowhere else.
        Assert.Contains(logger.Lines, l => l.Level == LogLevel.Information && l.Line.Contains(_tool));
        Assert.Contains(logger.Lines, l => l.Line.Contains("secret"));
        Assert.DoesNotContain(logger.Lines, l => l.Level > LogLevel.Trace && (l.Line.Contains("secret") || l.Line.Contains("result-text")));
    }

    [Fact]
    public async Task A_tool_that_fails_marks_its_span_as_an_error()
    {
        PlainTool tool = new(_tool, () => throw new InvalidOperationException("boom"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => ToolInvoker.InvokeAsync(tool, "{}", Context(), "Ask", new ListLogger()));

        Activity span = Span();
        Assert.Equal(ActivityStatusCode.Error, span.Status);
        Assert.Equal("boom", span.StatusDescription);
        Assert.Equal(typeof(InvalidOperationException).FullName, span.GetTagItem("error.type"));
        Assert.Equal(false, span.GetTagItem("tool.success"));
    }

    [Fact]
    public async Task With_IncludeContent_the_span_of_a_tool_carries_its_arguments_and_its_result_cut_to_the_limit()
    {
        Telemetry.IncludeContent = true;
        Telemetry.MaxContentChars = 6;

        await ToolInvoker.InvokeAsync(new PlainTool(_tool, () => "result-text"), "{}", Context(), "Ask", new ListLogger());

        Assert.Equal("{}", Span().GetTagItem("tool.arguments"));
        Assert.Equal("result...", Span().GetTagItem("tool.result"));
    }

    private async Task<Activity> InvokeLlmAsync(Func<int, LlmResponse> respond)
    {
        string model = $"model-{Guid.NewGuid():N}";
        LlmAgent agent = LlmAgent.FromProfile(new LlmProfile { Provider = new LlmProvider { Service = new ToolScriptLlm(respond) }, Model = model });
        BaseLlmStep<IStepResult, LlmStringStepResult> step = new("Ask", agent, "the question");
        await new Pipeline().ExecuteAsync("run", [step], new StepResult<string>(new EmptyStep(), "x"), new LlmPipelineContext());
        return _spans.First(s => s.OperationName == "LLM.Invoke" && Equals(s.GetTagItem("llm.model"), model));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_span_of_a_model_call_carries_the_conversation_only_with_IncludeContent(bool include)
    {
        Telemetry.IncludeContent = include;

        Activity span = await InvokeLlmAsync(_ => new LlmResponse { Content = "the answer", FinishReason = FinishReason.Stop });

        Assert.Equal(include ? "the answer" : null, span.GetTagItem("llm.content"));
        Assert.Equal(include, span.GetTagItem("llm.messages") is string messages && messages.Contains("the question"));
    }

    [Fact]
    public async Task A_model_call_that_throws_marks_its_span_as_an_error()
    {
        Activity span = await InvokeLlmAsync(_ => throw new InvalidOperationException("provider down"));

        Assert.Equal(ActivityStatusCode.Error, span.Status);
        Assert.Equal("provider down", span.StatusDescription);
    }
}
