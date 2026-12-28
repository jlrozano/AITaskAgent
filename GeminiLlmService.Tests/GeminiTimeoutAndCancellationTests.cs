using System.Net;
using System.Net.Sockets;
using System.Text;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Models;
using Google.GenAI;
using Google.GenAI.Types;
using Microsoft.Extensions.Logging.Abstractions;

namespace GeminiLlmService.Tests;

/// <summary>
/// Timeouts and cancellation against a local listener through the real SDK: the file manager's wait reports a timeout as
/// a timeout, a cancelled stream start is a cancellation (not a provider failure), and the SDK's HTTP timeout is transient.
/// </summary>
public sealed class GeminiTimeoutAndCancellationTests : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _server;

    public GeminiTimeoutAndCancellationTests()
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

    /// <summary>What every non-streaming request gets; a streaming one gets its headers and then nothing.</summary>
    private string Body { get; set; } = "{}";

    /// <summary>When set, a streaming request gets this event first and then nothing (a stream that stalls after it started).</summary>
    private string? FirstEvent { get; set; }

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
                    ctx.Response.StatusCode = 200;
                    if (ctx.Request.Url!.Query.Contains("alt=sse", StringComparison.Ordinal))
                    {
                        // A stream whose first event never comes: the headers and a blank line go out, then nothing.
                        ctx.Response.ContentType = "text/event-stream";
                        ctx.Response.SendChunked = true;
                        await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(FirstEvent == null ? "\n" : $"data: {FirstEvent}\r\n\r\n"));
                        await ctx.Response.OutputStream.FlushAsync();
                        await Task.Delay(Timeout.Infinite, _stop.Token);
                    }

                    ctx.Response.ContentType = "application/json";
                    await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(Body));
                    ctx.Response.Close();
                }
                catch
                {
                    // The client went away (cancelled) or the test is over.
                }
            });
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

    [Fact]
    public async Task Waiting_for_a_file_that_never_becomes_active_ends_in_a_TimeoutException()
    {
        // The timeout fires during the delay between checks almost every time; it surfaced as a TaskCanceledException.
        Body = """{"name":"files/x","state":"PROCESSING"}""";
        var client = new Client(apiKey: "k", httpOptions: new HttpOptions { BaseUrl = $"http://localhost:{Port}/" });
        var files = new GeminiFileManager(client, NullLogger.Instance);

        await Assert.ThrowsAsync<TimeoutException>(() => files.WaitForProcessingAsync(
            "files/x", timeout: TimeSpan.FromMilliseconds(300), pollInterval: TimeSpan.FromMilliseconds(50)));
    }

    [Fact]
    public async Task Cancelling_the_wait_for_a_file_is_still_a_cancellation()
    {
        Body = """{"name":"files/x","state":"PROCESSING"}""";
        var client = new Client(apiKey: "k", httpOptions: new HttpOptions { BaseUrl = $"http://localhost:{Port}/" });
        var files = new GeminiFileManager(client, NullLogger.Instance);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => files.WaitForProcessingAsync(
            "files/x", timeout: TimeSpan.FromMinutes(1), pollInterval: TimeSpan.FromMilliseconds(50), cancellationToken: cts.Token));
    }

    [Fact]
    public async Task Cancelling_while_a_stream_starts_propagates_the_cancellation()
    {
        // It used to come out as InvalidOperationException("Failed to start Gemini stream"), a provider failure. The SDK only
        // honours the token while it reads the stream, so the fake sends the headers and then waits for the first event.
        var conversation = new ConversationContext();
        conversation.AddUserMessage("hola");
        var request = new LlmRequest
        {
            BaseUrl = $"http://localhost:{Port}/",
            Model = "fake-model",
            ApiKey = "k",
            Conversation = conversation
        };
        var service = new GeminiLlmServiceClass(NullLogger<GeminiLlmServiceClass>.Instance);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        var consume = Task.Run(async () =>
        {
            await foreach (var _ in service.InvokeStreamingAsync(request, cts.Token)) { }
        });

        // Bounded, so a regression fails instead of hanging the run (WaitAsync's TimeoutException is not a cancellation).
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => consume.WaitAsync(TimeSpan.FromSeconds(20)));
    }

    [Fact]
    public async Task Cancelling_a_stream_that_already_started_propagates_the_cancellation()
    {
        // The loop over the remaining chunks never looked at the token and the SDK's iterator does not take it: a stream that
        // stalled after its first chunk kept the cancelled step waiting until the server answered or the connection dropped.
        FirstEvent = """{"candidates":[{"content":{"role":"model","parts":[{"text":"hola"}]}}]}""";
        var conversation = new ConversationContext();
        conversation.AddUserMessage("hola");
        var request = new LlmRequest
        {
            BaseUrl = $"http://localhost:{Port}/",
            Model = "fake-model",
            ApiKey = "k",
            Conversation = conversation
        };
        var service = new GeminiLlmServiceClass(NullLogger<GeminiLlmServiceClass>.Instance);
        using var cts = new CancellationTokenSource();
        var firstChunk = new TaskCompletionSource();

        var consume = Task.Run(async () =>
        {
            await foreach (var _ in service.InvokeStreamingAsync(request, cts.Token))
            {
                firstChunk.TrySetResult();
            }
        });

        await firstChunk.Task.WaitAsync(TimeSpan.FromSeconds(20));
        cts.Cancel();

        // Bounded, so a regression fails instead of hanging the run (WaitAsync's TimeoutException is not a cancellation).
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => consume.WaitAsync(TimeSpan.FromSeconds(20)));
    }

    [Fact]
    public void The_SDKs_HTTP_timeout_is_transient_also_when_wrapped_by_a_failed_stream_start()
    {
        var timeout = new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout",
            new TimeoutException("A task was canceled."));

        Assert.True(GeminiLlmServiceClass.IsTransientError(timeout));
        Assert.True(GeminiLlmServiceClass.IsTransientError(new InvalidOperationException("Failed to start Gemini stream", timeout)));
        Assert.False(GeminiLlmServiceClass.IsTransientError(new TaskCanceledException("cancelled by the caller")));
    }
}
