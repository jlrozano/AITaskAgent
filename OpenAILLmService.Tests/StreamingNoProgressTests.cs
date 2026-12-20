using System.Net;
using System.Text;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Models;
using AITaskAgent.Resilience;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace OpenAILLmService.Tests;

/// <summary>
/// No-progress limit of a stream (<c>StreamingNoProgressTimeoutSeconds</c>) and the waits the inactivity limit did not
/// cover. A writer call once hung ten minutes: the inactivity limit restarts with every line, so a provider that keeps
/// the connection alive with keep-alives or <c>response.in_progress</c> events never trips it. The no-progress limit
/// restarts only with a useful event; the error body of a non-2xx answer is read under the inactivity limit; a wait for
/// the call gate longer than its threshold is logged. Both protocols (chat completions and Responses) are covered. The
/// transport is a fake handler, so no request leaves the process.
/// </summary>
public class StreamingNoProgressTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(50);

    // ------------------------------------------------------------------ helpers

    private sealed class CapturingLogger : ILogger
    {
        private readonly Lock _lock = new();
        private readonly List<(LogLevel Level, string Text)> _entries = [];
        public IReadOnlyList<(LogLevel Level, string Text)> Entries { get { lock (_lock) return [.. _entries]; } }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_lock) _entries.Add((logLevel, formatter(state, exception)));
        }
    }

    private static readonly RetryPolicy NoRetry = new()
    {
        MaxAttempts = 1, InitialDelay = TimeSpan.FromMilliseconds(1), MaxDelay = TimeSpan.FromMilliseconds(5)
    };

    private sealed class ChatService(HttpMessageHandler handler, ILogger logger) : OpenAILlmService(logger, NoRetry)
    {
        protected internal override HttpMessageHandler CreateHttpMessageHandler() => handler;
    }

    private sealed class ResponsesService(HttpMessageHandler handler, ILogger logger) : OpenAIResponsesLlmService(logger, NoRetry)
    {
        protected internal override HttpMessageHandler CreateHttpMessageHandler() => handler;
    }

    /// <summary>Answers every call with a fresh response from <paramref name="respond"/>.</summary>
    private sealed class Handler(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond());
    }

    /// <summary>
    /// A body written by a script: segment n is <c>next(n)</c>, handed out after its delay. A null segment ends the body;
    /// a null text stalls it until the read is cancelled.
    /// </summary>
    private sealed class ScriptStream(Func<int, (TimeSpan Delay, string? Text)?> next) : Stream
    {
        private int _index;
        private byte[] _pending = [];
        private int _offset;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_offset >= _pending.Length)
            {
                if (next(_index++) is not { } segment) return 0;
                if (segment.Delay > TimeSpan.Zero) await Task.Delay(segment.Delay, cancellationToken);
                if (segment.Text == null) await Task.Delay(Timeout.Infinite, cancellationToken);
                _pending = Encoding.UTF8.GetBytes(segment.Text!);
                _offset = 0;
            }

            var count = Math.Min(buffer.Length, _pending.Length - _offset);
            _pending.AsMemory(_offset, count).CopyTo(buffer);
            _offset += count;
            return count;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static Func<HttpResponseMessage> Body(Func<int, (TimeSpan Delay, string? Text)?> script,
        HttpStatusCode status = HttpStatusCode.OK) =>
        () => new HttpResponseMessage(status) { Content = new StreamContent(new ScriptStream(script)) };

    private static LlmRequest Request(int? noProgress, int inactivity = 5) => new()
    {
        BaseUrl = "https://fake.invalid/v1",
        Model = "fake-model",
        ApiKey = "k",
        Conversation = new ConversationContext(),
        UseStreaming = true,
        StreamingInactivityTimeoutSeconds = inactivity,
        Options = noProgress is { } s ? new JObject { [OpenAILlmService.StreamingNoProgressTimeoutSecondsKey] = s } : []
    };

    private static async Task<List<LlmStreamChunk>> CollectAsync(OpenAILlmService service, LlmRequest request)
    {
        var chunks = new List<LlmStreamChunk>();
        async Task Run()
        {
            await foreach (var chunk in service.InvokeStreamingAsync(request)) chunks.Add(chunk);
        }
        await Run().WaitAsync(Guard);
        return chunks;
    }

    private static OpenAILlmService Service(bool responses, Func<HttpResponseMessage> respond, ILogger logger)
    {
        OpenAILlmService service = responses
            ? new ResponsesService(new Handler(respond), logger)
            : new ChatService(new Handler(respond), logger);
        service.Gates = new LlmCallGateRegistry();
        return service;
    }

    // Keep-alives of each protocol: an SSE comment, then a line that is an event without progress.
    private static string KeepAlive(bool responses, int n) => (n % 2, responses) switch
    {
        (0, _) => ": keepalive\n\n",
        (_, true) => "event: response.in_progress\ndata: {\"type\":\"response.in_progress\",\"response\":{\"status\":\"in_progress\"}}\n\n",
        (_, false) => "data: {\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\"}}]}\n\n"
    };

    private static string Delta(bool responses, string text) => responses
        ? $"data: {{\"type\":\"response.output_text.delta\",\"delta\":\"{text}\"}}\n\n"
        : $"data: {{\"choices\":[{{\"index\":0,\"delta\":{{\"content\":\"{text}\"}}}}]}}\n\n";

    private static string End(bool responses) => responses
        ? "data: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"output\":[]}}\n\n"
        : "data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n";

    // ------------------------------------------------------------------ settings

    [Fact]
    public void Without_the_option_the_no_progress_limit_is_five_minutes_and_zero_removes_it()
    {
        Assert.Equal(TimeSpan.FromMinutes(5), OpenAILlmService.StreamingNoProgressTimeoutOf(Request(noProgress: null)));
        Assert.Equal(TimeSpan.FromSeconds(30), OpenAILlmService.StreamingNoProgressTimeoutOf(Request(noProgress: 30)));
        Assert.Null(OpenAILlmService.StreamingNoProgressTimeoutOf(Request(noProgress: 0)));
        Assert.Null(OpenAILlmService.StreamingNoProgressTimeoutOf(Request(noProgress: -1)));
    }

    [Fact]
    public void The_no_progress_option_is_not_sent_to_the_provider()
    {
        Assert.Null(OpenAILlmService.BuildRequestBody(Request(noProgress: 7))[OpenAILlmService.StreamingNoProgressTimeoutSecondsKey]);
        Assert.Null(OpenAIResponsesLlmService.BuildResponsesRequestBody(Request(noProgress: 7), stream: true)
            [OpenAILlmService.StreamingNoProgressTimeoutSecondsKey]);
    }

    [Theory]
    [InlineData("response.output_text.delta", true)]
    [InlineData("response.reasoning_summary_text.delta", true)]
    [InlineData("response.function_call_arguments.delta", true)]
    [InlineData("response.output_item.added", true)]
    [InlineData("response.output_item.done", true)]
    [InlineData("response.content_part.added", true)]
    [InlineData("response.output_text.done", true)]
    [InlineData("response.completed", true)]
    [InlineData("response.incomplete", true)]
    [InlineData("response.failed", true)]
    [InlineData("error", true)]
    [InlineData("response.created", false)]
    [InlineData("response.queued", false)]
    [InlineData("response.in_progress", false)]
    [InlineData("something.new", false)]
    [InlineData(null, false)]
    public void Responses_events_are_progress_only_when_they_write_something(string? type, bool progress) =>
        Assert.Equal(progress, OpenAIResponsesLlmService.IsResponsesProgressEvent(type));

    [Theory]
    [InlineData("""{"choices":[{"index":0,"delta":{"content":"x"}}]}""", true)]
    [InlineData("""{"choices":[{"index":0,"delta":{"reasoning_content":"x"}}]}""", true)]
    [InlineData("""{"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"function":{"arguments":"{"}}]}}]}""", true)]
    [InlineData("""{"choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}""", true)]
    [InlineData("""{"choices":[],"usage":{"total_tokens":3}}""", true)]
    [InlineData("""{"choices":[{"index":0,"delta":{"role":"assistant"}}],"usage":null}""", false)]
    [InlineData("""{"choices":[{"index":0,"delta":{"content":""}}]}""", false)]
    [InlineData("""{"choices":[]}""", false)]
    public void Chat_chunks_are_progress_only_when_they_write_something(string json, bool progress)
    {
        var chunk = JObject.Parse(json);
        Assert.Equal(progress, OpenAILlmService.IsChatCompletionsProgress(chunk, chunk["usage"] as JObject));
    }

    // ------------------------------------------------------------------ streaming

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Keep_alives_alone_trip_the_no_progress_limit_although_the_inactivity_one_never_fires(bool responses)
    {
        var logger = new CapturingLogger();
        // Una línea cada 50 ms, para siempre: la inactividad (5 s) nunca salta; la falta de progreso (1 s) sí.
        var service = Service(responses, Body(n => (Tick, KeepAlive(responses, n))), logger);
        var started = DateTime.UtcNow;

        var error = await Assert.ThrowsAsync<TimeoutException>(() => CollectAsync(service, Request(noProgress: 1)));

        Assert.StartsWith("The stream from model 'fake-model' made no progress for 1 s:", error.Message);
        Assert.Contains("(StreamingNoProgressTimeoutSeconds); raise it or set 0 to remove it.", error.Message);
        Assert.InRange(DateTime.UtcNow - started, TimeSpan.FromSeconds(0.9), TimeSpan.FromSeconds(4));
        var summary = Assert.Single(logger.Entries, e => e.Text.StartsWith("Stream from model fake-model timed out", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Information, summary.Level);
        Assert.Contains("without useful events; last useful event never", summary.Text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Useful_deltas_restart_the_no_progress_limit_for_longer_than_it(bool responses)
    {
        var logger = new CapturingLogger();
        // 2 s de stream con un límite de 1 s: un delta cada 300 ms entre keep-alives a 50 ms.
        const int Lines = 40;
        var service = Service(responses, Body(n => n switch
        {
            < Lines when n % 6 == 5 => (Tick, Delta(responses, "x")),
            < Lines => (Tick, KeepAlive(responses, n)),
            Lines => (TimeSpan.Zero, End(responses)),
            _ => null
        }), logger);

        var chunks = await CollectAsync(service, Request(noProgress: 1));

        Assert.Equal(new string('x', Lines / 6), string.Concat(chunks.Where(c => !c.IsThinking).Select(c => c.Delta)));
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Information
            && e.Text.StartsWith("Stream from model fake-model completed", StringComparison.Ordinal));
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Information
            && e.Text.StartsWith("Stream from model fake-model: HTTP 200 headers after", StringComparison.Ordinal));
        // With every level enabled the start goes out with the body (Debug/Trace); at Information it goes out without it.
        Assert.Contains(logger.Entries, e =>
            e.Text.Contains("(streaming)", StringComparison.Ordinal) && e.Text.StartsWith("Invoking fake-model", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Zero_disables_the_no_progress_limit(bool responses)
    {
        // 1,3 s de keep-alives con el límite desactivado: el stream acaba bien.
        var service = Service(responses, Body(n => n switch
        {
            < 26 => (Tick, KeepAlive(responses, n)),
            26 => (TimeSpan.Zero, Delta(responses, "fin") + End(responses)),
            _ => null
        }), new CapturingLogger());

        var chunks = await CollectAsync(service, Request(noProgress: 0));

        Assert.Equal("fin", string.Concat(chunks.Select(c => c.Delta)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_silent_stream_still_fails_with_the_inactivity_message_when_it_is_the_shorter_limit(bool responses)
    {
        var service = Service(responses, Body(n => n == 0 ? (TimeSpan.Zero, KeepAlive(responses, 0)) : (TimeSpan.Zero, null)),
            new CapturingLogger());

        var error = await Assert.ThrowsAsync<TimeoutException>(() => CollectAsync(service, Request(noProgress: 3, inactivity: 1)));

        Assert.Equal(
            "The stream from model 'fake-model' sent nothing for 1 s while waiting for the next chunk " +
            "(StreamingInactivityTimeoutSeconds); raise it or set 0 to remove it.",
            error.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_error_body_that_never_ends_is_cut_by_the_inactivity_limit_and_keeps_its_status(bool responses)
    {
        var service = Service(responses,
            Body(n => n == 0 ? (TimeSpan.Zero, "{\"error\":{\"message\":\"overlo") : (TimeSpan.Zero, null), HttpStatusCode.ServiceUnavailable),
            new CapturingLogger());

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => CollectAsync(service, Request(noProgress: 3, inactivity: 1)));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, error.StatusCode);
        Assert.Contains("the error body did not arrive within 1 s", error.Message);
    }

    // ------------------------------------------------------------------ call gate

    [Fact]
    public async Task A_long_wait_for_the_call_gate_is_logged_as_a_warning()
    {
        var logger = new CapturingLogger();
        var service = Service(false, Body(n => n == 0 ? (TimeSpan.Zero, Delta(false, "ok") + End(false)) : null), logger);
        service.GateWaitWarningAfter = TimeSpan.FromMilliseconds(100);
        var request = Request(noProgress: 5) with { Options = new JObject { [OpenAILlmService.MaxConcurrentRequestsKey] = 1 } };

        var held = await service.GateOf(request).EnterAsync(CancellationToken.None);
        var call = CollectAsync(service, request);
        await Task.Delay(400);
        Assert.False(call.IsCompleted);
        held.Dispose();
        var chunks = await call;

        Assert.Equal("ok", string.Concat(chunks.Select(c => c.Delta)));
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning
            && e.Text.StartsWith("Call to model fake-model still waiting for its gate after", StringComparison.Ordinal));
    }
}
