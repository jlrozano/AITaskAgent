using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Models;
using Google.GenAI.Types;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using STJ = System.Text.Json;

namespace GeminiLlmService.Tests;

/// <summary>
/// Medium findings of the 2026-11-15 audit for the Gemini service: the function name of a tool result, nested tool
/// arguments sent again, the thinking and cached tokens, a blocked prompt, cancellation of a call the SDK cannot cancel
/// and the warning about framework options it does not use.
/// </summary>
public sealed class GeminiAuditFixesTests : IDisposable
{
    private const string Success =
        """{"candidates":[{"content":{"parts":[{"text":"hola"}],"role":"model"},"finishReason":"STOP","index":0}],"usageMetadata":{"promptTokenCount":1,"candidatesTokenCount":1,"totalTokenCount":2}}""";

    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _server;
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>What the server answers; null holds every request until the test ends.</summary>
    private string? _body = Success;

    public GeminiAuditFixesTests()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        Port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        _listener.Prefixes.Add($"http://localhost:{Port}/");
        _listener.Start();
        _server = Task.Run(ServeAsync);
    }

    private int Port { get; }

    private async Task ServeAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await _listener.GetContextAsync();
            }
            catch (Exception) when (_stop.IsCancellationRequested)
            {
                return;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    if (_body == null)
                    {
                        await _release.Task;
                    }

                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentType = "application/json";
                    await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(_body ?? Success));
                    ctx.Response.Close();
                }
                catch (Exception)
                {
                    // the listener was stopped under a held request
                }
            });
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _release.TrySetResult();
        _listener.Stop();
        _server.Wait(TimeSpan.FromSeconds(5));
        _listener.Close();
        _stop.Dispose();
    }

    private LlmRequest Request(Action<ConversationContext>? history = null, JObject? options = null)
    {
        var conversation = new ConversationContext();
        conversation.AddUserMessage("hola");
        history?.Invoke(conversation);
        var request = new LlmRequest
        {
            BaseUrl = $"http://localhost:{Port}/",
            Model = "fake-model",
            ApiKey = "k",
            Conversation = conversation,
            Options = new JObject { [GeminiLlmServiceClass.RetryMaxAttemptsKey] = 1 }
        };
        if (options != null)
        {
            request.Options.Merge(options);
        }
        return request;
    }

    private sealed class WarningLogger : ILogger<GeminiLlmServiceClass>
    {
        public ConcurrentQueue<string> Warnings { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Enqueue(formatter(state, exception));
            }
        }
    }

    // ── Tool results and tool arguments sent again ───────────────────────────

    private static List<Message> ToolTurn() =>
    [
        new() { Role = "user", Content = "go" },
        new()
        {
            Role = "assistant",
            Content = "",
            ToolCalls = [new ToolCall { Id = "call_abc", Name = "list_dir", Arguments = """{"paths":["a","b"],"opt":{"k":1,"deep":[{"x":true}]},"n":null}""" }]
        },
        new() { Role = "tool", ToolCallId = "call_abc", Content = "listing" }
    ];

    [Fact]
    public void A_tool_result_is_sent_with_the_name_of_the_function_it_answers()
    {
        var contents = GeminiTypeConverters.ToGeminiContents(ToolTurn());

        Assert.Equal("list_dir", contents[2].Parts![0].FunctionResponse!.Name);
    }

    [Fact]
    public void Nested_tool_arguments_survive_the_sdks_serialization()
    {
        var contents = GeminiTypeConverters.ToGeminiContents(ToolTurn());

        var args = STJ.JsonSerializer.Serialize(contents[1].Parts![0].FunctionCall!.Args);

        Assert.True(JToken.DeepEquals(
            JToken.Parse("""{"paths":["a","b"],"opt":{"k":1,"deep":[{"x":true}]},"n":null}"""),
            JToken.Parse(args)), args);
    }

    // ── Usage ────────────────────────────────────────────────────────────────

    private static GenerateContentResponseUsageMetadata ThinkingUsage() => new()
    {
        PromptTokenCount = 100,
        ToolUsePromptTokenCount = 5,
        CandidatesTokenCount = 20,
        ThoughtsTokenCount = 30,
        CachedContentTokenCount = 40,
        TotalTokenCount = 155
    };

    [Fact]
    public void Thinking_and_tool_use_tokens_are_counted_and_the_cached_ones_reported()
    {
        Assert.Equal((105, 50, 30, 40), GeminiLlmServiceClass.UsageOf(ThinkingUsage()));
    }

    [Fact]
    public void A_streamed_closing_chunk_carries_the_reasoning_and_cached_tokens()
    {
        var service = new GeminiLlmServiceClass(new WarningLogger());
        var response = new GenerateContentResponse
        {
            Candidates = [new Candidate { FinishReason = FinishReason.STOP }],
            UsageMetadata = ThinkingUsage()
        };

        var chunk = Assert.Single(service.ProcessStreamChunk(response, []));

        Assert.Equal(155, chunk.TokensUsed);
        Assert.Equal(105, chunk.PromptTokens);
        Assert.Equal(50, chunk.CompletionTokens);
        Assert.Equal(30, chunk.ReasoningTokens);
        Assert.Equal(40, chunk.CachedPromptTokens);
    }

    // ── Blocked prompt ───────────────────────────────────────────────────────

    private const string Blocked =
        """{"promptFeedback":{"blockReason":"SAFETY","blockReasonMessage":"nope"},"usageMetadata":{"promptTokenCount":3,"totalTokenCount":3}}""";

    [Fact]
    public async Task A_blocked_prompt_is_a_failure_that_is_not_retried()
    {
        _body = Blocked;
        var service = new GeminiLlmServiceClass(new WarningLogger());

        var result = await service.InvokeAsync(Request()).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.False(result.IsSuccess);
        Assert.False(result.IsRetriable);
        Assert.Contains("SAFETY", result.Error!.Message);
    }

    [Fact]
    public void A_blocked_prompt_in_a_stream_fails_the_stream()
    {
        var service = new GeminiLlmServiceClass(new WarningLogger());
        var response = new GenerateContentResponse
        {
            PromptFeedback = new GenerateContentResponsePromptFeedback { BlockReason = BlockedReason.SAFETY }
        };

        var ex = Assert.Throws<InvalidOperationException>(() => service.ProcessStreamChunk(response, []).ToList());

        Assert.Contains("SAFETY", ex.Message);
    }

    // ── Cancellation ─────────────────────────────────────────────────────────

    [Fact]
    public async Task Cancelling_a_call_that_has_no_answer_yet_returns_at_once()
    {
        _body = null;
        var service = new GeminiLlmServiceClass(new WarningLogger());
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => service.InvokeAsync(Request(), cts.Token).WaitAsync(TimeSpan.FromSeconds(15)));
    }

    // ── Options ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Framework_options_and_ChoiceCount_are_not_reported_as_unrecognized()
    {
        var logger = new WarningLogger();
        var service = new GeminiLlmServiceClass(logger);
        var request = Request(options: new JObject
        {
            ["ChoiceCount"] = 1,
            ["RequestTimeoutSeconds"] = 60,
            ["StreamingInactivityTimeoutSeconds"] = 60,
            ["MaxConcurrentRequests"] = 2
        }) with { UseMaxCompletionTokens = false };

        var result = await service.InvokeAsync(request).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.DoesNotContain(logger.Warnings, w => w.Contains("unrecognized"));
    }
}
