using AITaskAgent.Configuration;
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.Steps;
using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Constants;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Results;
using AITaskAgent.LLM.Steps;
using AITaskAgent.LLM.Tools.Base;
using AITaskAgent.Observability.Events;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AITaskAgent.Tests;

/// <summary>
/// <c>AITaskAgent:Timeouts:DefaultToolTimeout</c> was bound and never read. It is now an opt-in limit (default: none)
/// for tools derived from <see cref="LlmTool"/>, which a tool can override with <see cref="LlmTool.ExecutionTimeout"/>:
/// when it fires the call ends as a tool error for the model and the step goes on; the caller's cancellation still
/// propagates.
/// </summary>
public sealed class LlmToolTimeoutTests
{
    /// <summary>Waits <see cref="Delay"/> on the token it is given, then answers "done".</summary>
    private sealed class SlowTool : LlmTool
    {
        public TimeSpan Delay { get; init; } = Timeout.InfiniteTimeSpan;
        public override string Name => "slow_tool";
        public override string Description => "test";
        protected override BinaryData ParametersSchema => BinaryData.FromString("{}");

        protected override async Task<string> InternalExecuteAsync(string argumentsJson, PipelineContext context, ILogger logger, CancellationToken cancellationToken)
        {
            await Task.Delay(Delay, cancellationToken);
            return "done";
        }
    }

    private static IServiceProvider WithToolTimeout(TimeSpan timeout) =>
        new ServiceCollection()
            .AddSingleton(Options.Create(new AITaskAgentOptions { Timeouts = new TimeoutOptions { DefaultToolTimeout = timeout } }))
            .BuildServiceProvider();

    private static readonly IServiceProvider NoServices = new ServiceCollection().BuildServiceProvider();

    private sealed class AskingTool(bool expected) : LlmTool
    {
        public override string Name => "asking_tool";
        public override string Description => "test";
        protected override BinaryData ParametersSchema => BinaryData.FromString("{}");

        protected override Task<string> InternalExecuteAsync(string argumentsJson, PipelineContext context, ILogger logger, CancellationToken cancellationToken)
            => throw new ToolLoopStopRequestedException("waiting for the user") { IsExpected = expected };
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_expected_loop_stop_is_reported_as_a_successful_call_and_an_unexpected_one_as_a_failure(bool expected)
    {
        var channel = new CapturingChannel();

        await Assert.ThrowsAsync<ToolLoopStopRequestedException>(() =>
            new AskingTool(expected).ExecuteAsync("{}", new PipelineContext(channel, NoServices), "Agent", NullLogger.Instance));

        var completed = Assert.Single(channel.Events.OfType<ToolCompletedEvent>());
        Assert.Equal(expected, completed.Success);
        Assert.Equal(expected ? null : "waiting for the user", completed.ErrorMessage);
    }

    [Fact]
    public void The_default_is_no_limit()
    {
        Assert.Equal(Timeout.InfiniteTimeSpan, new TimeoutOptions().DefaultToolTimeout);
    }

    [Fact]
    public async Task The_tool_limit_ends_the_call_with_a_timeout_naming_the_tool_and_reports_it_in_the_event()
    {
        var channel = new CapturingChannel();
        var tool = new SlowTool { ExecutionTimeout = TimeSpan.FromMilliseconds(50) };

        var error = await Assert.ThrowsAsync<TimeoutException>(() =>
            tool.ExecuteAsync("{}", new PipelineContext(channel, NoServices), "Agent", NullLogger.Instance));

        Assert.Contains("slow_tool", error.Message);
        var completed = Assert.Single(channel.Events.OfType<ToolCompletedEvent>());
        Assert.False(completed.Success);
        Assert.Equal(error.Message, completed.ErrorMessage);
    }

    [Fact]
    public async Task The_configured_default_applies_to_a_tool_without_its_own_limit()
    {
        var tool = new SlowTool();

        await Assert.ThrowsAsync<TimeoutException>(() =>
            tool.ExecuteAsync("{}", new PipelineContext(null, WithToolTimeout(TimeSpan.FromMilliseconds(50))), "Agent", NullLogger.Instance));
    }

    [Fact]
    public async Task A_tool_can_lift_the_configured_default()
    {
        var tool = new SlowTool { Delay = TimeSpan.FromMilliseconds(150), ExecutionTimeout = Timeout.InfiniteTimeSpan };

        var result = await tool.ExecuteAsync("{}", new PipelineContext(null, WithToolTimeout(TimeSpan.FromMilliseconds(20))), "Agent", NullLogger.Instance);

        Assert.Equal("done", result);
    }

    [Fact]
    public async Task Without_a_limit_a_slow_tool_finishes()
    {
        var tool = new SlowTool { Delay = TimeSpan.FromMilliseconds(150) };

        Assert.Equal("done", await tool.ExecuteAsync("{}", new PipelineContext(null, NoServices), "Agent", NullLogger.Instance));
        Assert.Equal("done", await tool.ExecuteAsync("{}", new PipelineContext(null, WithToolTimeout(Timeout.InfiniteTimeSpan)), "Agent", NullLogger.Instance));
    }

    [Fact]
    public async Task The_caller_cancellation_still_propagates_as_a_cancellation()
    {
        var tool = new SlowTool { ExecutionTimeout = TimeSpan.FromSeconds(30) };
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            tool.ExecuteAsync("{}", new PipelineContext(null, NoServices), "Agent", NullLogger.Instance, cts.Token));

        Assert.IsNotType<TimeoutException>(error);
    }

    /// <summary>First call asks for the slow tool, the second answers with the tool message it received.</summary>
    private sealed class ToolCallingService : ILlmService
    {
        private int _calls;

        public string Name => "tool-calling";

        public Task<LlmResult> InvokeAsync(LlmRequest request, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                return Task.FromResult(LlmResult.Success([new LlmResponse
                {
                    Content = "",
                    FinishReason = FinishReason.ToolCalls,
                    ToolCalls = [new ToolCall { Id = "c1", Name = "slow_tool", Arguments = "{}" }]
                }]));
            }

            var toolMessage = request.Conversation.History.Messages.Last(m => m.Role == "tool");
            return Task.FromResult(LlmResult.Success([new LlmResponse { Content = toolMessage.Content ?? "" }]));
        }

        public IAsyncEnumerable<LlmStreamChunk> InvokeStreamingAsync(LlmRequest request, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException("not exercised by these tests");

        public int EstimateTokenCount(string text) => text.Length / 4;
        public int GetMaxContextTokens(string? model = null) => 8192;
    }

    [Fact]
    public async Task In_the_step_tool_loop_the_timeout_is_returned_to_the_model_and_the_step_goes_on()
    {
        IStep step = new StatelessTemplateLlmStep<LlmStringStepResult, LlmStringStepResult>(
            "Agent",
            LlmAgent.FromProfile(new LlmProfile
            {
                Provider = new LlmProvider { Service = new ToolCallingService() },
                Model = "m",
                Inference = new LlmInferenceSettings { UseStreaming = false }
            }),
            templateProvider: null,
            promptTemplateString: "{{Input}}")
        {
            Tools = [new SlowTool()]
        };
        var context = new LlmPipelineContext(null, WithToolTimeout(TimeSpan.FromMilliseconds(50)));

        var result = await step.ExecuteAsync(
            new LlmStringStepResult(new EmptyStep("Seed")) { Content = "go" }, context, attempt: 1, lastStepResult: null, CancellationToken.None);

        Assert.False(result.HasError, result.Error?.Message);
        var answer = Assert.IsType<LlmStringStepResult>(result).Content;
        Assert.Contains("slow_tool", answer);
        Assert.Contains("did not finish", answer);
    }
    [Fact]
    public async Task In_the_step_tool_loop_a_cancellation_of_the_caller_cancels_the_step_instead_of_becoming_a_tool_error()
    {
        // The tool propagated the cancellation, and the loop turned it into "Error executing tool: ..." for the model and asked
        // the provider again (a provider that ignores the token then answered as if nothing had happened).
        IStep step = new StatelessTemplateLlmStep<LlmStringStepResult, LlmStringStepResult>(
            "Agent",
            LlmAgent.FromProfile(new LlmProfile
            {
                Provider = new LlmProvider { Service = new ToolCallingService() },
                Model = "m",
                Inference = new LlmInferenceSettings { UseStreaming = false }
            }),
            templateProvider: null,
            promptTemplateString: "{{Input}}")
        {
            Tools = [new SlowTool()]
        };
        var context = new LlmPipelineContext(null, NoServices);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => step.ExecuteAsync(
            new LlmStringStepResult(new EmptyStep("Seed")) { Content = "go" }, context, attempt: 1, lastStepResult: null, cts.Token));
    }
}
