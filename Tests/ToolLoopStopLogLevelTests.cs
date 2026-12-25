using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.Steps;
using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Constants;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Results;
using AITaskAgent.LLM.Steps;
using AITaskAgent.LLM.Tools.Abstractions;
using Microsoft.Extensions.Logging;

namespace AITaskAgent.Tests;

/// <summary>
/// A tool that ends the tool loop with <see cref="ToolLoopStopRequestedException"/> ends it the same way whether the stop
/// is expected or not; only the log line changes: a warning for an unexpected stop, debug for an expected one (a question).
/// </summary>
public sealed class ToolLoopStopLogLevelTests
{
    private sealed class StopTool(bool expected) : ITool
    {
        public string Name => "stop_tool";
        public string Description => "test tool";
        public bool IsReadOnly => true;
        public ToolDefinition GetDefinition() => new() { Name = Name, Description = Description, ParametersJsonSchema = "{}" };
        public Task<string> ExecuteAsync(string argumentsJson, PipelineContext context, string stepName, ILogger logger, CancellationToken cancellationToken) =>
            throw new ToolLoopStopRequestedException("STOPPED") { IsExpected = expected };
    }

    private sealed class OneCallService : ILlmService
    {
        public int Calls { get; private set; }

        public string Name => "one-call-stub";

        public Task<LlmResult> InvokeAsync(LlmRequest request, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(LlmResult.Success(
                [new LlmResponse
                {
                    Content = "",
                    FinishReason = FinishReason.ToolCalls,
                    ToolCalls = [new ToolCall { Id = "c1", Name = "stop_tool", Arguments = "{}" }]
                }]));
        }

        public IAsyncEnumerable<LlmStreamChunk> InvokeStreamingAsync(LlmRequest request, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException("not exercised by this test");

        public int EstimateTokenCount(string text) => text.Length / 4;
        public int GetMaxContextTokens(string? model = null) => 8192;
    }

    private sealed class CaptureLoggerFactory : ILoggerFactory, IServiceProvider
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public ILogger CreateLogger(string categoryName) => new CaptureLogger(this);
        public void AddProvider(ILoggerProvider provider) { }
        public void Dispose() { }
        public object? GetService(Type serviceType) => serviceType == typeof(ILoggerFactory) ? this : null;

        private sealed class CaptureLogger(CaptureLoggerFactory owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) =>
                owner.Entries.Add((logLevel, formatter(state, exception)));
        }
    }

    private static async Task<(CaptureLoggerFactory Logs, IStepResult Result, int Calls)> RunAsync(bool expected)
    {
        var logs = new CaptureLoggerFactory();
        var service = new OneCallService();
        IStep step = new StatelessTemplateLlmStep<LlmStringStepResult, LlmStringStepResult>(
            "Chat",
            LlmAgent.FromProfile(new LlmProfile
            {
                Provider = new LlmProvider { Service = service },
                Model = "test-model",
                Inference = new LlmInferenceSettings { UseStreaming = false }
            }),
            templateProvider: null,
            promptTemplateString: "{{Input}}")
        {
            Tools = [new StopTool(expected)]
        };

        var result = await step.ExecuteAsync(
            new LlmStringStepResult(new EmptyStep("Seed")) { Content = "go" },
            new LlmPipelineContext(null, logs), attempt: 1, lastStepResult: null, CancellationToken.None);
        return (logs, result, service.Calls);
    }

    [Theory]
    [InlineData(false, LogLevel.Warning)]
    [InlineData(true, LogLevel.Debug)]
    public async Task The_stop_line_is_a_warning_only_when_the_tool_did_not_mark_the_stop_as_expected(bool expected, LogLevel level)
    {
        var (logs, result, calls) = await RunAsync(expected);

        var line = Assert.Single(logs.Entries, e => e.Message.Contains("asked to end the tool loop", StringComparison.Ordinal));
        Assert.Equal(level, line.Level);
        // The loop ends the same way: no second model call, the tool's message is the answer.
        Assert.Equal(1, calls);
        Assert.False(result.HasError);
        Assert.Equal("STOPPED", Assert.IsType<LlmStringStepResult>(result).Content);
    }
}
