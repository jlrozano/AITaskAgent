using AITaskAgent.Core.Models;
using AITaskAgent.Core.Steps;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Constants;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Results;
using AITaskAgent.LLM.Steps;
using AITaskAgent.Observability;
using AITaskAgent.Observability.Events;
using Newtonsoft.Json.Linq;

namespace AITaskAgent.ClaudeCode.Tests;

/// <summary>
/// <c>InvokeStreamingAsync</c> with the fake <c>claude</c>, which prints <c>stream_event</c> lines when it receives <c>--include-partial-messages</c> (the
/// shapes of 2.1.325, recorded on 2026-11-16 in <c>Fixtures/real-2.1.325-stream-partial-call1.jsonl</c>). The rule every test checks: the deltas that are
/// not thinking add up to the content <c>InvokeAsync</c> returns for the same call.
/// </summary>
public sealed class StreamingTests : IDisposable
{
    private readonly Harness _h = new();

    public void Dispose() => _h.Dispose();

    private static readonly ToolDefinition Echo = new()
    {
        Name = "echo",
        Description = "Returns the text it is given.",
        ParametersJsonSchema = """{"type":"object","properties":{"text":{"type":"string"}},"required":["text"]}"""
    };

    private static readonly ToolDefinition Lookup = new()
    {
        Name = "lookup_code",
        Description = "Returns the code of a key.",
        ParametersJsonSchema = """{"type":"object","properties":{"key":{"type":"string"}},"required":["key"]}"""
    };

    private async Task<List<LlmStreamChunk>> StreamAsync(LlmRequest request, CancellationToken cancellationToken = default)
    {
        var chunks = new List<LlmStreamChunk>();
        await foreach (var chunk in _h.Service.InvokeStreamingAsync(request, cancellationToken))
            chunks.Add(chunk);
        return chunks;
    }

    private static string Content(IEnumerable<LlmStreamChunk> chunks) => string.Concat(chunks.Where(c => !c.IsThinking).Select(c => c.Delta));

    private static List<LlmStreamChunk> BeforeFinal(List<LlmStreamChunk> chunks) => chunks.Take(chunks.Count - 1).ToList();

    [Fact]
    public async Task Plain_text_streams_in_several_chunks_that_add_up_to_the_content_of_InvokeAsync()
    {
        const string prompt = "x [[fake:text:Uno dos tres cuatro cinco seis siete ocho nueve diez once doce]]";
        var expected = (await _h.Service.InvokeAsync(_h.Request(prompt, new { Tools = "" }))).Content;

        var chunks = await StreamAsync(_h.Request(prompt, new { Tools = "" }));

        Assert.Equal(expected, Content(chunks));
        var live = BeforeFinal(chunks);
        Assert.True(live.Count >= 5, $"{live.Count} chunks before the final one");
        Assert.All(live, c => Assert.False(c.IsComplete || c.IsThinking));
        Assert.Equal(expected, Content(live)); // all of it arrived live: the final chunk only closes
        var last = chunks[^1];
        Assert.True(last.IsComplete);
        Assert.Equal("", last.Delta);
        Assert.Equal(FinishReason.Stop, last.FinishReason);
        Assert.True(last.PromptTokens > 0);
        var calls = _h.Calls();
        Assert.DoesNotContain(ClaudeCodeCommand.PartialMessagesFlag, Harness.Args(calls[0]));
        Assert.Contains(ClaudeCodeCommand.PartialMessagesFlag, Harness.Args(calls[1]));
    }

    [Fact]
    public async Task In_tags_mode_a_tag_split_between_two_chunks_never_streams_as_text_and_the_call_arrives_in_the_final_chunk()
    {
        // The fake cuts the text in pieces of 7 characters: "ta.\n<to" and "ol name" split the opening of the tag.
        LlmRequest Request() => _h.Request("di hola [[fake:toolloop]]", new { ToolMode = "tags" }) with { Tools = [Echo] };
        var expected = await _h.Service.InvokeAsync(Request());

        var chunks = await StreamAsync(Request());

        Assert.Equal(expected.Content, Content(chunks));
        var live = BeforeFinal(chunks);
        Assert.True(live.Count >= 3, $"{live.Count} chunks before the final one");
        Assert.Equal("Voy a llamar a la herramienta.", Content(live));
        Assert.DoesNotContain(chunks, c => c.Delta.Contains('<'));
        var update = Assert.Single(chunks[^1].ToolCallUpdates!);
        Assert.Equal("echo", update.FunctionName);
        Assert.Equal("hola", JObject.Parse(update.FunctionArgumentsUpdate!)["text"]!.Value<string>());
        Assert.Equal(FinishReason.ToolCalls, chunks[^1].FinishReason);
    }

    [Fact]
    public void The_tag_holdback_lets_through_only_the_text_before_the_first_tag()
    {
        var holdback = new ClaudeCodeTagHoldback();
        var emitted = string.Concat(new[] { "  Hola ", "<to", "dos <b>x</b> ", "y <toolbox> z ", "<TOOL", " name=\"a\">{}</tool> fin" }.Select(holdback.Push));

        Assert.Equal("Hola <todos <b>x</b> y <toolbox> z", emitted);
        Assert.True(holdback.Stopped);
    }

    [Fact]
    public async Task In_process_the_text_of_each_invocation_streams_live_and_the_calls_and_the_end_close_it()
    {
        LlmRequest Request() =>
            _h.Request("dime el código de alfa", JObject.FromObject(new { ToolMode = "InProcess" }), system: "SISTEMA [[fake:ip-call]]") with { Tools = [Lookup] };
        var expected = await _h.RunTurnAsync(Request(), c => "VALOR-" + c.Name);

        var request = Request();
        var first = await StreamAsync(request);
        var calls = first[^1].ToolCallUpdates!;
        request.Conversation.AddAssistantMessageWithToolCalls(
            [.. calls.Select(u => new ToolCall { Id = u.ToolCallId!, Name = u.FunctionName!, Arguments = u.FunctionArgumentsUpdate! })], Content(first));
        foreach (var update in calls)
            request.Conversation.AddToolMessage(update.ToolCallId!, "VALOR-" + update.FunctionName);
        var second = await StreamAsync(request);

        Assert.Equal(2, expected.Count);
        Assert.Equal(expected[0].Content, Content(first));
        Assert.Equal("PRE alfa", Content(BeforeFinal(first)));
        Assert.Equal(FinishReason.ToolCalls, first[^1].FinishReason);
        Assert.Equal("lookup_code", Assert.Single(calls).FunctionName);
        Assert.Equal(expected[1].Content, Content(second));
        Assert.Equal(expected[1].Content, Content(BeforeFinal(second)));
        Assert.True(second.Count > 3);
        Assert.Equal(FinishReason.Stop, second[^1].FinishReason);
        _h.AssertNoFakeAlive();
    }

    [Fact]
    public async Task The_narration_before_a_call_of_a_Claude_Code_tool_streams_as_thinking_and_the_answer_comes_at_the_end()
    {
        // Default Tools (Read, Grep, Glob): Claude Code runs its own loop, so the text goes by message.
        const string prompt = "x [[fake:narrate:La respuesta final]]";
        var expected = (await _h.Service.InvokeAsync(_h.Request(prompt))).Content;

        var chunks = await StreamAsync(_h.Request(prompt));

        Assert.Equal("La respuesta final", expected);
        Assert.Equal(expected, Content(chunks));
        var thinking = Assert.Single(chunks, c => c.IsThinking);
        Assert.Equal("Voy a mirar el fichero.", thinking.Delta);
        Assert.Equal(expected, chunks[^1].Delta);
        Assert.Equal(2, chunks.Count);
    }

    [Fact]
    public async Task A_failure_before_any_text_went_out_is_retried_inside_the_provider()
    {
        var chunks = await StreamAsync(_h.Request("x [[fake:transient-once]]", new { Tools = "", RetryMaxAttempts = 2 }));

        Assert.Equal("FAKE-OK-AFTER-RETRY", Content(chunks));
        Assert.Equal(2, _h.Calls().Count);
    }

    [Fact]
    public async Task A_failure_after_text_went_out_is_not_retried_and_surfaces_as_the_typed_exception()
    {
        var seen = new List<LlmStreamChunk>();
        var ex = await Assert.ThrowsAsync<LlmProviderException>(async () =>
        {
            await foreach (var chunk in _h.Service.InvokeStreamingAsync(_h.Request("x [[fake:partial-fail]]", new { Tools = "", RetryMaxAttempts = 3 })))
                seen.Add(chunk);
        });

        Assert.True(ex.IsRetriable); // a 529: the framework may run the step again; the provider does not repeat the text
        Assert.Equal("Transient", ex.Data["ClaudeCodeErrorKind"]);
        Assert.StartsWith("Texto que empieza", Content(seen));
        Assert.DoesNotContain(seen, c => c.IsComplete);
        Assert.Single(_h.Calls());

        // Without streaming nothing went out, so the same failure is retried up to RetryMaxAttempts.
        var result = await _h.Service.InvokeAsync(_h.Request("x [[fake:partial-fail]]", new { Tools = "", RetryMaxAttempts = 3 }));
        Assert.False(result.IsSuccess);
        Assert.Equal(4, _h.Calls().Count);
    }

    [Fact]
    public async Task A_quota_failure_while_streaming_is_not_retriable()
    {
        var ex = await Assert.ThrowsAsync<LlmProviderException>(() => StreamAsync(_h.Request("x [[fake:quota]]", new { Tools = "" })));

        Assert.False(ex.IsRetriable);
        Assert.Equal("QuotaExhausted", ex.Data["ClaudeCodeErrorKind"]);
    }

    [Fact]
    public async Task Cancelling_half_way_kills_the_process()
    {
        using var cts = new CancellationTokenSource();
        var seen = new List<LlmStreamChunk>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var chunk in _h.Service.InvokeStreamingAsync(_h.Request("x [[fake:drip:60:100]]", new { Tools = "" }), cts.Token))
            {
                seen.Add(chunk);
                if (seen.Count == 2)
                    await cts.CancelAsync();
            }
        });

        Assert.Equal(2, seen.Count);
        Assert.Equal(1, _h.FakeStarts());
        _h.AssertNoFakeAlive();
    }

    [Fact]
    public async Task Leaving_the_enumeration_early_also_kills_the_process()
    {
        await foreach (var _ in _h.Service.InvokeStreamingAsync(_h.Request("x [[fake:drip:60:100]]", new { Tools = "" })))
            break;

        _h.AssertNoFakeAlive();
    }

    [Fact]
    public async Task With_OutputMode_Json_the_answer_is_one_chunk_and_a_warning()
    {
        var chunks = await StreamAsync(_h.Request("x [[fake:text:Todo de una vez]]", new { Tools = "", OutputMode = "Json" }));

        var only = Assert.Single(chunks);
        Assert.True(only.IsComplete);
        Assert.Equal("Todo de una vez", only.Delta);
        Assert.Contains("OutputMode is Json", _h.Logger.All);
        Assert.DoesNotContain(ClaudeCodeCommand.PartialMessagesFlag, Harness.Args(Assert.Single(_h.Calls())));
    }

    [Fact]
    public void The_recorded_stream_of_a_real_call_with_a_tool_gives_its_narration_as_thinking_and_nothing_as_content()
    {
        var lines = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Fixtures", "real-2.1.325-stream-partial-call1.jsonl")).Where(l => l.Length > 0).ToList();
        var settings = new ClaudeCodeSettings { Tools = ["Read"] };
        var channel = System.Threading.Channels.Channel.CreateUnbounded<LlmStreamChunk>();
        var sink = new ClaudeCodeStreamSink(channel.Writer, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        sink.Begin(ClaudeCodeLlmService.StreamPlan(settings, hasAttachments: false, tagsWithTools: false, refusing: false));
        var monitor = new ClaudeCodeStreamMonitor(settings) { Stream = sink };
        foreach (var line in lines)
            Assert.False(monitor.OnLine(line));
        channel.Writer.Complete();

        var chunks = new List<LlmStreamChunk>();
        while (channel.Reader.TryRead(out var chunk))
            chunks.Add(chunk);

        var thinking = Assert.Single(chunks);
        Assert.True(thinking.IsThinking);
        Assert.Equal("Voy a leer el archivo nota.txt.", thinking.Delta);
        Assert.False(sink.HasEmittedContent);
        // The answer the final chunk will carry is the result, which is exactly the text deltas of the last message.
        var reply = ClaudeCodeReply.Parse(monitor.ResultLine!);
        var lastMessage = lines.Select(JObject.Parse)
            .SkipWhile(o => o["event"]?["message"]?["id"]?.Value<string>() != "msg_011Ch77mdPH2KiR4s3LM46Cz")
            .Where(o => o["event"]?["delta"]?["type"]?.Value<string>() == "text_delta")
            .Select(o => o["event"]!["delta"]!["text"]!.Value<string>());
        Assert.Equal(reply.Text, string.Concat(lastMessage));
        Assert.Equal(2, monitor.AssistantMessages);
    }

    // ───────────────────────── the framework's real streaming path ─────────────────────────

    private sealed class EventRecorder : IEventChannel
    {
        public List<IProgressEvent> Events { get; } = [];

        public Task SendAsync<TEvent>(TEvent progressEvent, CancellationToken cancellationToken = default) where TEvent : IProgressEvent
        {
            lock (Events)
                Events.Add(progressEvent);
            return Task.CompletedTask;
        }

        public IDisposable Subscribe(Func<IProgressEvent, CancellationToken, Task> handler, string? correlationId = null) => throw new NotSupportedException();

        public IEventSubscription CreateSubscription(int capacity = 100, string? correlationId = null) => throw new NotSupportedException();
    }

    private sealed class EchoTool : AITaskAgent.LLM.Tools.Base.LlmTool
    {
        public int Calls { get; private set; }

        public override string Name => "echo";

        public override string Description => "Returns the text it is given.";

        protected override BinaryData ParametersSchema => BinaryData.FromString("""{"type":"object","properties":{"text":{"type":"string"}},"required":["text"]}""");

        protected override Task<string> InternalExecuteAsync(string argumentsJson, PipelineContext context, Microsoft.Extensions.Logging.ILogger logger, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult("ECO:" + JObject.Parse(argumentsJson)["text"]);
        }
    }

    private async Task<(string Content, List<LlmResponseEvent> Responses, int ToolCalls)> RunStepAsync(bool streaming, string input, object options, bool withTool)
    {
        var tool = new EchoTool();
        var step = new StatelessTemplateLlmStep<LlmStringStepResult, LlmStringStepResult>("Agent",
            LlmAgent.FromProfile(new LlmProfile
            {
                Provider = new LlmProvider { Service = _h.Service, BaseUrl = Harness.FakeExe, Inference = new LlmInferenceSettings { Options = _h.Options(options) } },
                Model = "sonnet",
                Inference = new LlmInferenceSettings { UseStreaming = streaming }
            }),
            templateProvider: null,
            promptTemplateString: "{{Input}}");
        if (withTool)
            step.Tools = [tool];
        var events = new EventRecorder();

        var result = await ((AITaskAgent.Core.Abstractions.IStep)step).ExecuteAsync(
            new LlmStringStepResult(new EmptyStep("Seed")) { Content = input }, new LlmPipelineContext(events), attempt: 1, lastStepResult: null, CancellationToken.None);

        Assert.False(result.HasError, result.Error?.Message + "\n" + _h.Logger.All);
        lock (events.Events)
            return (((LlmStringStepResult)result).Content ?? "", [.. events.Events.OfType<LlmResponseEvent>()], tool.Calls);
    }

    [Fact]
    public async Task A_step_with_UseStreaming_gets_the_same_result_as_without_and_publishes_partial_text_events()
    {
        const string input = "x [[fake:text:Primera parte, segunda parte y una tercera parte bastante larga]]";
        var plain = await RunStepAsync(streaming: false, input, new { Tools = "" }, withTool: false);
        var streamed = await RunStepAsync(streaming: true, input, new { Tools = "" }, withTool: false);

        Assert.Equal(plain.Content, streamed.Content);
        var partials = streamed.Responses.Where(r => r.FinishReason == FinishReason.Streaming && !r.IsThinking).ToList();
        Assert.True(partials.Count >= 5, $"{partials.Count} partial text events");
        Assert.Equal(plain.Content, string.Concat(partials.Select(r => r.Content)));
        Assert.DoesNotContain(plain.Responses, r => r.FinishReason == FinishReason.Streaming);
    }

    [Fact]
    public async Task A_step_with_UseStreaming_in_tags_mode_runs_the_framework_tool_and_ends_as_without_streaming()
    {
        var plain = await RunStepAsync(streaming: false, "di hola [[fake:toolloop]]", new { ToolMode = "tags" }, withTool: true);
        var streamed = await RunStepAsync(streaming: true, "di hola [[fake:toolloop]]", new { ToolMode = "tags" }, withTool: true);

        Assert.Equal("TOOL-LOOP-DONE ECO:hola", plain.Content);
        Assert.Equal(plain.Content, streamed.Content);
        Assert.Equal(1, streamed.ToolCalls);
        Assert.DoesNotContain(streamed.Responses, r => r.Content.Contains("<tool", StringComparison.Ordinal));
        Assert.Contains(streamed.Responses, r => r.FinishReason == FinishReason.Streaming && r.Content.Length > 0);
    }
}
