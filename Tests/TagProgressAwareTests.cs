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
using AITaskAgent.LLM.Streaming;
using AITaskAgent.LLM.Tools.Abstractions;
using Microsoft.Extensions.Logging;

namespace AITaskAgent.Tests;

/// <summary>
/// The repeat detector counts a turn whose response executed a tag as progress. A handler implementing
/// <see cref="ITagProgressAware"/> can declare one of its runs as adding nothing new (the same note written again): that run is
/// not progress and the detector's repetition count keeps running. A handler that does not implement it keeps counting as before.
/// </summary>
public sealed class TagProgressAwareTests
{
    private sealed class ReadTool : ITool
    {
        public string Name => "read_thing";
        public string Description => "test tool";
        public bool IsReadOnly => true;
        public ToolDefinition GetDefinition() => new() { Name = Name, Description = Description, ParametersJsonSchema = "{}" };
        public Task<string> ExecuteAsync(string argumentsJson, PipelineContext context, string stepName, ILogger logger, CancellationToken cancellationToken) =>
            Task.FromResult("ok");
    }

    private class MarkHandler : ITagHandler
    {
        public int Runs;
        public string TagName => "mark";
        public string GetInstructions() => "<mark>x</mark>";
        public Task<string?> OnCompleteTagAsync(Dictionary<string, string> attributes, string content, PipelineContext context, CancellationToken cancellationToken)
        {
            Runs++;
            return Task.FromResult<string?>("[mark]");
        }
    }

    private sealed class ProbingHandler(Func<bool> counts) : MarkHandler, ITagProgressAware
    {
        public int Probes;
        public bool CountsAsProgress(Dictionary<string, string> attributes, string content, PipelineContext context)
        {
            Probes++;
            return counts();
        }
    }

    /// <summary>The same read-only call, with a tag in the text, on every turn for <paramref name="toolTurns"/> turns; then a final answer.</summary>
    private sealed class LoopingService(int toolTurns) : ILlmService
    {
        public int Requests;
        public string Name => "loop-stub";

        public Task<LlmResult> InvokeAsync(LlmRequest request, CancellationToken cancellationToken = default)
        {
            var index = Requests++;
            var response = index < toolTurns
                ? new LlmResponse
                {
                    Content = "<mark>x</mark>",
                    FinishReason = FinishReason.ToolCalls,
                    ToolCalls = [new ToolCall { Id = $"call_{index}", Name = "read_thing", Arguments = "{\"k\":\"same\"}" }]
                }
                : new LlmResponse { Content = "done", FinishReason = FinishReason.Stop };
            return Task.FromResult(LlmResult.Success([response]));
        }

        public IAsyncEnumerable<LlmStreamChunk> InvokeStreamingAsync(LlmRequest request, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public int EstimateTokenCount(string text) => text.Length / 4;
        public int GetMaxContextTokens(string? model = null) => 8192;
    }

    private static async Task<(string Content, int Requests)> RunAsync(ITagHandler handler)
    {
        var service = new LoopingService(toolTurns: 8);
        IStep step = new StatelessTemplateLlmStep<LlmStringStepResult, LlmStringStepResult>(
            "Looper",
            LlmAgent.FromProfile(new LlmProfile
            {
                Provider = new LlmProvider { Service = service },
                Model = "test-model",
                Inference = new LlmInferenceSettings { UseStreaming = false }
            }),
            templateProvider: null,
            promptTemplateString: "{{Input}}")
        {
            Tools = [new ReadTool()],
            TagHandlers = [handler],
            MaxToolIterations = 50
        };

        var result = await step.ExecuteAsync(
            new LlmStringStepResult(new EmptyStep("Seed")) { Content = "go" },
            new LlmPipelineContext(), attempt: 1, lastStepResult: null, CancellationToken.None);
        return ((result as LlmStringStepResult)?.Content ?? "", service.Requests);
    }

    [Fact]
    public async Task A_plain_tag_handler_still_counts_as_progress_every_turn()
    {
        var (content, requests) = await RunAsync(new MarkHandler());

        Assert.Equal("done", content);
        Assert.Equal(9, requests);
    }

    [Fact]
    public async Task A_handler_that_declares_every_run_as_progress_behaves_like_a_plain_one()
    {
        var handler = new ProbingHandler(() => true);

        var (content, requests) = await RunAsync(handler);

        Assert.Equal("done", content);
        Assert.Equal(9, requests);
        Assert.Equal(8, handler.Probes);
        Assert.Equal(8, handler.Runs);
    }

    [Fact]
    public async Task A_handler_that_declares_its_runs_as_no_progress_lets_the_detector_cut_the_repeated_call()
    {
        var handler = new ProbingHandler(() => false);

        var (content, requests) = await RunAsync(handler);

        // The cut turn wrote text (the tag's placeholder): it is kept as the answer; the cut is recorded in ToolLoopStopMessage.
        Assert.NotEqual("done", content);
        Assert.Equal(3, requests);   // the third identical read-only call inside the window is cut
        Assert.Equal(handler.Probes, handler.Runs);   // the tag still ran each time: only the progress credit changes
    }

    [Fact]
    public async Task The_scanner_separates_executed_tags_from_progress_tags_and_a_failing_probe_counts_as_progress()
    {
        var quiet = new ProbingHandler(() => false);
        var failing = new FailingProbeHandler();
        var scanner = new StreamingTagParser([quiet, failing]);

        var text = await scanner.ProcessChunkAsync("a <mark>1</mark> b <flaky>2</flaky>", new LlmPipelineContext(), CancellationToken.None);

        Assert.Equal("a [mark] b [flaky]", text);
        Assert.True(scanner.ExecutedTags.SetEquals(["mark", "flaky"]));
        Assert.True(scanner.ProgressTags.SetEquals(["flaky"]));
    }

    private sealed class FailingProbeHandler : ITagHandler, ITagProgressAware
    {
        public string TagName => "flaky";
        public string GetInstructions() => "<flaky>x</flaky>";
        public bool CountsAsProgress(Dictionary<string, string> attributes, string content, PipelineContext context) =>
            throw new InvalidOperationException("probe failed");
        public Task<string?> OnCompleteTagAsync(Dictionary<string, string> attributes, string content, PipelineContext context, CancellationToken cancellationToken) =>
            Task.FromResult<string?>("[flaky]");
    }
}
