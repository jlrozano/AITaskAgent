using System.Net;
using System.Net.Sockets;
using System.Text;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;

namespace GeminiLlmService.Tests;

/// <summary>
/// A 429 (and a 503) is retried inside the service, with a maximum, waiting what the server asks for: the
/// <c>RetryInfo.retryDelay</c> of the error's details, never below the floored backoff. The waits are recorded through
/// <c>DelayAsync</c> instead of slept. A local listener answers through the real SDK, so what is parsed is what the SDK
/// actually puts in its exception.
/// </summary>
public sealed class GeminiThrottleRetryTests : IDisposable
{
    private const string Success =
        """{"candidates":[{"content":{"parts":[{"text":"hola"}],"role":"model"},"finishReason":"STOP","index":0}],"usageMetadata":{"promptTokenCount":1,"candidatesTokenCount":1,"totalTokenCount":2}}""";

    private static string Error(int code, string status, string message = "refused by the fake", string? retryDelay = null) =>
        $$$"""{"error":{"code":{{{code}}},"message":"{{{message}}}","status":"{{{status}}}","details":[{"@type":"type.googleapis.com/google.rpc.QuotaFailure","violations":[{"quotaMetric":"m"}]}{{{(retryDelay is null ? "" : $$""",{"@type":"type.googleapis.com/google.rpc.RetryInfo","retryDelay":"{{retryDelay}}"}""")}}}]}}""";

    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly List<(int Status, string Body)> _script = [];
    private readonly Task _server;
    private int _requests;

    public GeminiThrottleRetryTests()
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

    private int Requests => Volatile.Read(ref _requests);

    /// <summary>Answers each request with the next scripted response; the last one repeats.</summary>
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

            var index = Interlocked.Increment(ref _requests) - 1;
            (int status, string body) = _script[Math.Min(index, _script.Count - 1)];
            var streaming = ctx.Request.Url!.Query.Contains("alt=sse", StringComparison.Ordinal);
            var payload = status == 200 && streaming ? $"data: {body}\r\n\r\n" : body;
            ctx.Response.StatusCode = status;
            ctx.Response.ContentType = status == 200 && streaming ? "text/event-stream" : "application/json";
            await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(payload));
            ctx.Response.Close();
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
        _server.Wait(TimeSpan.FromSeconds(5));
        _listener.Close();
        _stop.Dispose();
    }

    private (GeminiLlmServiceClass Service, List<TimeSpan> Waits) NewService()
    {
        var waits = new List<TimeSpan>();
        var service = new GeminiLlmServiceClass(NullLogger<GeminiLlmServiceClass>.Instance)
        {
            DelayAsync = (wait, _) =>
            {
                waits.Add(wait);
                return Task.CompletedTask;
            }
        };
        return (service, waits);
    }

    private LlmRequest Request(int attempts = 3, double floorSeconds = 1, double maxSeconds = 60)
    {
        var conversation = new ConversationContext();
        conversation.AddUserMessage("hola");
        return new LlmRequest
        {
            BaseUrl = $"http://localhost:{Port}/",
            Model = "fake-model",
            ApiKey = "k",
            Conversation = conversation,
            Options = new JObject
            {
                [GeminiLlmServiceClass.RetryMaxAttemptsKey] = attempts,
                [GeminiLlmServiceClass.RetryInitialDelaySecondsKey] = floorSeconds,
                [GeminiLlmServiceClass.RetryMaxDelaySecondsKey] = maxSeconds
            }
        };
    }

    [Fact]
    public async Task A_429_waits_the_servers_retry_delay_and_retries()
    {
        _script.Add((429, Error(429, "RESOURCE_EXHAUSTED", retryDelay: "17s")));
        _script.Add((200, Success));
        var (service, waits) = NewService();

        var result = await service.InvokeAsync(Request());

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal("hola", result.Content);
        Assert.Equal(2, Requests);
        Assert.Equal([TimeSpan.FromSeconds(17)], waits);
    }

    [Fact]
    public async Task A_429_without_a_hint_waits_the_floored_backoff_and_a_short_hint_does_not_undercut_it()
    {
        _script.Add((429, Error(429, "RESOURCE_EXHAUSTED")));
        _script.Add((429, Error(429, "RESOURCE_EXHAUSTED", retryDelay: "0.5s")));
        _script.Add((200, Success));
        var (service, waits) = NewService();

        var result = await service.InvokeAsync(Request(attempts: 5, floorSeconds: 5));

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(3, Requests);
        Assert.Equal([TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)], waits);
    }

    [Fact]
    public async Task A_hint_beyond_the_ceiling_is_capped()
    {
        _script.Add((429, Error(429, "RESOURCE_EXHAUSTED", retryDelay: "300s")));
        _script.Add((200, Success));
        var (service, waits) = NewService();

        var result = await service.InvokeAsync(Request(maxSeconds: 30));

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal([TimeSpan.FromSeconds(30)], waits);
    }

    [Fact]
    public async Task A_429_that_never_clears_gives_up_after_the_maximum_and_stays_retriable()
    {
        _script.Add((429, Error(429, "RESOURCE_EXHAUSTED", retryDelay: "2s")));
        var (service, waits) = NewService();

        var result = await service.InvokeAsync(Request(attempts: 4));

        Assert.False(result.IsSuccess);
        Assert.True(result.IsRetriable);
        Assert.Equal(4, Requests);
        Assert.Equal(3, waits.Count);
        Assert.Equal(HttpStatusCode.TooManyRequests, Assert.IsType<HttpRequestException>(result.Error!.InnerException).StatusCode);
    }

    [Fact]
    public async Task A_zero_quota_fails_at_once_and_is_not_retriable()
    {
        _script.Add((429, Error(429, "RESOURCE_EXHAUSTED",
            "You exceeded your current quota. Quota exceeded for metric: generativelanguage.googleapis.com/generate_content_free_tier_requests, limit: 0, model: gemini-2.5-pro",
            retryDelay: "17s")));
        var (service, waits) = NewService();

        var result = await service.InvokeAsync(Request());

        Assert.False(result.IsSuccess);
        Assert.False(result.IsRetriable);
        Assert.Equal(1, Requests);
        Assert.Empty(waits);
    }

    [Fact]
    public async Task A_non_zero_quota_429_is_still_retried()
    {
        _script.Add((429, Error(429, "RESOURCE_EXHAUSTED",
            "Quota exceeded for metric: generativelanguage.googleapis.com/generate_content_free_tier_requests, limit: 10, model: gemini-2.5-pro",
            retryDelay: "3s")));
        _script.Add((200, Success));
        var (service, waits) = NewService();

        var result = await service.InvokeAsync(Request());

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal([TimeSpan.FromSeconds(3)], waits);
    }

    [Fact]
    public async Task A_503_is_retried_with_the_throttle_floor()
    {
        _script.Add((503, Error(503, "UNAVAILABLE")));
        _script.Add((200, Success));
        var (service, waits) = NewService();

        var result = await service.InvokeAsync(Request(floorSeconds: 4));

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(2, Requests);
        Assert.Equal([TimeSpan.FromSeconds(4)], waits);
    }

    [Fact]
    public async Task A_401_is_sent_once()
    {
        _script.Add((401, Error(401, "UNAUTHENTICATED")));
        var (service, waits) = NewService();

        var result = await service.InvokeAsync(Request());

        Assert.False(result.IsSuccess);
        Assert.False(result.IsRetriable);
        Assert.Equal(1, Requests);
        Assert.Empty(waits);
    }

    [Theory]
    [InlineData(429, "RESOURCE_EXHAUSTED", "12s", 12)]
    [InlineData(503, "UNAVAILABLE", null, 1)]
    public async Task The_stream_start_is_retried_on_a_throttle(int status, string statusName, string? retryDelay, int expectedWaitSeconds)
    {
        _script.Add((status, Error(status, statusName, retryDelay: retryDelay)));
        _script.Add((200, Success));
        var (service, waits) = NewService();

        var text = new StringBuilder();
        await foreach (var chunk in service.InvokeStreamingAsync(Request()))
        {
            text.Append(chunk.Delta);
        }

        Assert.Equal("hola", text.ToString());
        Assert.Equal(2, Requests);
        Assert.Equal([TimeSpan.FromSeconds(expectedWaitSeconds)], waits);
    }

    [Fact]
    public async Task The_stream_start_gives_up_after_the_maximum_and_a_401_is_sent_once()
    {
        _script.Add((429, Error(429, "RESOURCE_EXHAUSTED")));
        var (service, waits) = NewService();

        var throttled = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in service.InvokeStreamingAsync(Request(attempts: 3))) { }
        });
        Assert.Equal(3, Requests);
        Assert.Equal(2, waits.Count);
        Assert.Equal(HttpStatusCode.TooManyRequests, Assert.IsType<HttpRequestException>(throttled.InnerException).StatusCode);

        _script.Clear();
        _script.Add((401, Error(401, "UNAUTHENTICATED")));
        Interlocked.Exchange(ref _requests, 0);
        waits.Clear();

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in service.InvokeStreamingAsync(Request())) { }
        });
        Assert.Equal(1, Requests);
        Assert.Empty(waits);
    }

    [Fact]
    public void Retry_settings_come_from_the_request_options_and_default_to_the_service_policy()
    {
        var service = new GeminiLlmServiceClass(NullLogger<GeminiLlmServiceClass>.Instance);
        var plain = new LlmRequest { Model = "m", Conversation = new ConversationContext() };

        var (attempts, initial, max) = service.RetrySettingsOf(plain);

        Assert.Equal(GeminiLlmServiceClass.DefaultRetryMaxAttempts, attempts);
        Assert.Equal(GeminiLlmServiceClass.DefaultRetryInitialDelay, initial);
        Assert.Equal(GeminiLlmServiceClass.DefaultRetryMaxDelay, max);
        Assert.Equal((9, TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(90)), service.RetrySettingsOf(Request(9, 8, 90)));
    }
}
