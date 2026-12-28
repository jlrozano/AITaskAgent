using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Streaming;
using AITaskAgent.Observability;
using AITaskAgent.Observability.Events;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AITaskAgent.Tests;

/// <summary>
/// Grammar and observability of the one tag scanner, independently of any step or transport.
/// </summary>
public sealed class StreamingTagParserTests
{
    /// <summary>Records every complete tag; derives from the base class so the completed event is emitted.</summary>
    private sealed class RecordingHandler : TagHandlerBase
    {
        public List<(Dictionary<string, string> Attributes, string Body)> Calls { get; } = [];

        public override string TagName => "write_file";

        public override string GetInstructions() => "### Tag: write_file";

        protected override ILogger Logger => NullLogger.Instance;

        protected override Task<string?> InternalOnCompleteTagAsync(
            Dictionary<string, string> attributes, string content, PipelineContext context, CancellationToken cancellationToken)
        {
            Calls.Add((attributes, content));
            return Task.FromResult<string?>($"[write_file: {attributes.GetValueOrDefault("path")}]");
        }
    }

    private static async Task<(string Output, List<IProgressEvent> Events, RecordingHandler Handler)> ScanAsync(
        string text, int chunkSize = int.MaxValue)
    {
        var handler = new RecordingHandler();
        var parser = new StreamingTagParser([handler]);
        var events = new List<IProgressEvent>();
        var channel = new EventChannel();
        var subscription = channel.Subscribe((ev, _) => { lock (events) events.Add(ev); return Task.CompletedTask; });
        var context = new LlmPipelineContext(channel);

        var output = new System.Text.StringBuilder();
        for (var i = 0; i < text.Length; i += chunkSize)
        {
            var slice = text.Substring(i, Math.Min(chunkSize, text.Length - i));
            output.Append(await parser.ProcessChunkAsync(slice, context, CancellationToken.None));
        }
        output.Append(await parser.FlushAsync(context, CancellationToken.None));

        subscription.Dispose();
        await channel.DisposeAsync();

        lock (events) return (output.ToString(), [.. events], handler);
    }

    /// <summary>Fails with a cancellation of its own, as a handler whose HTTP call timed out does.</summary>
    private sealed class OwnTimeoutHandler : ITagHandler
    {
        public string TagName => "write_file";

        public string GetInstructions() => "### Tag: write_file";

        public Task<string?> OnCompleteTagAsync(
            Dictionary<string, string> attributes, string content, PipelineContext context, CancellationToken cancellationToken)
            => throw new TaskCanceledException("the handler's own request timed out");
    }

    /// <summary>Answers every call with the same text.</summary>
    private sealed class FixedAnswerService(string answer) : AITaskAgent.LLM.Abstractions.ILlmService
    {
        public string Name => "fixed";

        public Task<AITaskAgent.LLM.Models.LlmResult> InvokeAsync(AITaskAgent.LLM.Models.LlmRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(AITaskAgent.LLM.Models.LlmResult.Success([new AITaskAgent.LLM.Models.LlmResponse
            {
                Content = answer,
                FinishReason = AITaskAgent.LLM.Constants.FinishReason.Stop
            }]));

        public IAsyncEnumerable<AITaskAgent.LLM.Models.LlmStreamChunk> InvokeStreamingAsync(AITaskAgent.LLM.Models.LlmRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public int EstimateTokenCount(string text) => text.Length / 4;

        public int GetMaxContextTokens(string? model = null) => 8192;
    }

    [Fact]
    public async Task The_tag_events_of_a_step_carry_the_steps_name_also_at_the_top_level()
    {
        // StepName was the path of the enclosing steps (context.CurrentStepPath): empty for a step at the top level, and the
        // container's path, not the step, inside one. The tool events name the step.
        var handler = new RecordingHandler();
        var step = new AITaskAgent.LLM.Steps.StatelessTemplateLlmStep<AITaskAgent.LLM.Results.LlmStringStepResult, AITaskAgent.LLM.Results.LlmStringStepResult>(
            "Writer",
            AITaskAgent.LLM.Configuration.LlmAgent.FromProfile(new AITaskAgent.LLM.Configuration.LlmProfile
            {
                Provider = new AITaskAgent.LLM.Configuration.LlmProvider { Service = new FixedAnswerService("done <write_file path=\"x\">b</write_file>") },
                Model = "m",
                Inference = new AITaskAgent.LLM.Configuration.LlmInferenceSettings { UseStreaming = false }
            }),
            templateProvider: null,
            promptTemplateString: "{{Input}}")
        {
            TagHandlers = [handler]
        };
        var events = new List<IProgressEvent>();
        var channel = new EventChannel();
        var subscription = channel.Subscribe((ev, _) => { lock (events) events.Add(ev); return Task.CompletedTask; });
        var context = new LlmPipelineContext(channel);

        var result = await ((AITaskAgent.Core.Abstractions.IStep)step).ExecuteAsync(
            new AITaskAgent.LLM.Results.LlmStringStepResult(new AITaskAgent.Core.Steps.EmptyStep("Seed")) { Content = "go" }, context, 1, null, CancellationToken.None);
        subscription.Dispose();
        await channel.DisposeAsync();

        Assert.False(result.HasError, result.Error?.Message);
        Assert.Single(handler.Calls);
        lock (events)
        {
            Assert.Equal("Writer", Assert.Single(events.OfType<TagStartedEvent>()).StepName);
            Assert.Equal("Writer", Assert.Single(events.OfType<TagCompletedEvent>()).StepName);
        }
    }

    [Fact]
    public async Task A_cancellation_the_handler_raises_on_its_own_is_a_tag_failure_not_a_cancelled_turn()
    {
        // Before, it escaped the scanner and the LLM call, and the circuit breaker counted it against the provider.
        var parser = new StreamingTagParser([new OwnTimeoutHandler()]);

        var output = await parser.ProcessChunkAsync("a <write_file path=\"x\">b</write_file> c", new LlmPipelineContext(), CancellationToken.None);

        Assert.Equal("a [Error processing tag write_file: the handler's own request timed out] c", output);
    }

    [Fact]
    public async Task The_turn_cancellation_still_propagates_from_a_handler()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var parser = new StreamingTagParser([new OwnTimeoutHandler()]);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => parser.ProcessChunkAsync("<write_file path=\"x\">b</write_file>", new LlmPipelineContext(), cts.Token));
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public async Task The_line_break_after_the_opening_tag_and_before_the_closing_tag_are_syntax_not_body(string nl)
    {
        var (_, _, handler) = await ScanAsync($"<write_file path=\"a.txt\">{nl}line 1{nl}line 2{nl}</write_file>");

        Assert.Equal($"line 1{nl}line 2", Assert.Single(handler.Calls).Body);
    }

    [Fact]
    public async Task Only_one_line_break_is_removed_at_each_end()
    {
        var (_, _, handler) = await ScanAsync("<write_file path=\"a.txt\">\n\nbody\n\n</write_file>");

        Assert.Equal("\nbody\n", Assert.Single(handler.Calls).Body);
    }

    [Fact]
    public async Task An_inline_body_is_kept_verbatim()
    {
        var (output, _, handler) = await ScanAsync("antes <write_file path=\"a.txt\">body</write_file> después");

        Assert.Equal("body", Assert.Single(handler.Calls).Body);
        Assert.Equal("antes [write_file: a.txt] después", output);
    }

    [Theory]
    [InlineData("si x < \"umbral\" entonces y")]
    [InlineData("a <= b y c < d")]
    [InlineData("me gusta <3 mucho")]
    [InlineData("ver </x> literal")]
    public async Task A_less_than_sign_that_cannot_open_a_tag_comes_back_at_once(string text)
    {
        var handler = new RecordingHandler();
        var parser = new StreamingTagParser([handler]);
        var context = new LlmPipelineContext();

        // Fed character by character: the text must come out as it goes in, not after the
        // scanner has buffered several words waiting for a '>' that never comes.
        var output = new System.Text.StringBuilder();
        var maxHeldBack = 0;
        var fed = 0;
        foreach (var ch in text)
        {
            fed++;
            output.Append(await parser.ProcessChunkAsync(ch.ToString(), context, CancellationToken.None));
            maxHeldBack = Math.Max(maxHeldBack, fed - output.Length);
        }
        output.Append(await parser.FlushAsync());

        Assert.Equal(text, output.ToString());
        Assert.Empty(handler.Calls);
        // Only the '<' itself may wait for the next character.
        Assert.True(maxHeldBack <= 1, $"the scanner held back {maxHeldBack} characters on plain text");
    }

    [Fact]
    public async Task Started_event_is_emitted_when_the_opening_tag_is_recognised_and_completed_when_it_closes()
    {
        var (_, events, _) = await ScanAsync("<write_file path=\"a.txt\" summary=\"s\">\nbody\n</write_file>", chunkSize: 3);

        var started = Assert.Single(events.OfType<TagStartedEvent>());
        Assert.Equal("write_file", started.TagName);
        Assert.Equal("a.txt", started.Attributes?["path"]);

        var completed = Assert.Single(events.OfType<TagCompletedEvent>());
        Assert.True(completed.Success);
        Assert.True(events.IndexOf(started) < events.IndexOf(completed));
    }

    [Fact]
    public async Task A_tag_that_never_closes_is_reported_as_a_failed_completion_and_runs_nothing()
    {
        var (output, events, handler) = await ScanAsync("<write_file path=\"a.txt\">\nbody without end", chunkSize: 4);

        Assert.Empty(handler.Calls);
        Assert.Equal("<write_file path=\"a.txt\">\nbody without end", output);
        Assert.Single(events.OfType<TagStartedEvent>());
        var completed = Assert.Single(events.OfType<TagCompletedEvent>());
        Assert.False(completed.Success);
        Assert.Contains("never closed", completed.ErrorMessage);
    }

    [Fact]
    public async Task Unknown_tags_pass_through_without_events()
    {
        var (output, events, handler) = await ScanAsync("<b>bold</b> y <br/> y List<string>");

        Assert.Equal("<b>bold</b> y <br/> y List<string>", output);
        Assert.Empty(handler.Calls);
        Assert.Empty(events.OfType<TagStartedEvent>());
    }

    [Theory]
    [InlineData(int.MaxValue)]
    [InlineData(1)]
    [InlineData(3)]
    public async Task A_literal_opening_or_self_closing_tag_of_the_same_name_inside_the_body_does_not_close_it(int chunkSize)
    {
        var body = "Usa <write_file> o <write_file/> para escribir; y </write_file_x> no cierra.";
        var (output, _, handler) = await ScanAsync($"<write_file path=\"a.md\">\n{body}\n</write_file> fin", chunkSize);

        Assert.Equal(body, Assert.Single(handler.Calls).Body);
        Assert.Equal("[write_file: a.md] fin", output);
    }

    [Theory]
    [InlineData(int.MaxValue)]
    [InlineData(1)]
    public async Task The_opening_and_closing_tag_names_are_compared_ignoring_case(int chunkSize)
    {
        var (output, _, handler) = await ScanAsync("<Write_File path=\"x\">body</write_file>", chunkSize);

        Assert.Equal("body", Assert.Single(handler.Calls).Body);
        Assert.Equal("[write_file: x]", output);
    }
}
