using System.Net;
using System.Net.Sockets;
using System.Text;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Models;
using AITaskAgent.Resilience;
using Microsoft.Extensions.Logging.Abstractions;

namespace GeminiLlmService.Tests;

/// <summary>
/// The SDK's <c>ClientError</c>/<c>ServerError</c> are <see cref="HttpRequestException"/>s whose base
/// <see cref="HttpRequestException.StatusCode"/> stays null (the status lives in their own <c>int StatusCode</c>), so
/// <c>BaseLlmStep</c>'s circuit breaker, which reads the base property along the chain, counted a 401 from Gemini as a
/// provider outage. The failure now carries an <see cref="HttpRequestException"/> with the status.
/// </summary>
public class GeminiHttpStatusTests
{
    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    /// <summary>The first <see cref="HttpRequestException"/> of the chain that carries a status, as the breaker reads it.</summary>
    private static HttpStatusCode? StatusOf(Exception? exception)
    {
        for (var current = exception; current != null; current = current.InnerException)
        {
            if (current is HttpRequestException { StatusCode: { } status })
            {
                return status;
            }
        }

        return null;
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "UNAUTHENTICATED")]
    [InlineData(HttpStatusCode.BadRequest, "INVALID_ARGUMENT")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "UNAVAILABLE")]
    public async Task An_api_error_keeps_its_http_status_for_the_circuit_breaker(HttpStatusCode status, string statusName)
    {
        var port = FreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://localhost:{port}/");
        listener.Start();
        var server = Task.Run(async () =>
        {
            var ctx = await listener.GetContextAsync();
            var body = Encoding.UTF8.GetBytes(
                $$$"""{"error":{"code":{{{(int)status}}},"message":"refused by the fake","status":"{{{statusName}}}"}}""");
            ctx.Response.StatusCode = (int)status;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.OutputStream.WriteAsync(body);
            ctx.Response.Close();
        });

        var service = new GeminiLlmServiceClass(
            NullLogger<GeminiLlmServiceClass>.Instance,
            retryPolicy: new RetryPolicy { MaxAttempts = 1 });
        var conversation = new ConversationContext();
        conversation.AddUserMessage("hola");

        var result = await service.InvokeAsync(new LlmRequest
        {
            BaseUrl = $"http://localhost:{port}/",
            Model = "fake-model",
            ApiKey = "k",
            Conversation = conversation
        });
        await server;

        Assert.False(result.IsSuccess);
        Assert.IsType<InvalidOperationException>(result.Error);
        Assert.Equal(status, StatusOf(result.Error));
        var sdkError = Assert.IsAssignableFrom<HttpRequestException>(result.Error!.InnerException!.InnerException);
        Assert.StartsWith("Google.GenAI.", sdkError.GetType().FullName);
    }

    /// <summary>
    /// The SDK errors are <see cref="HttpRequestException"/>s, so the transient check took every one of them as transient:
    /// a 401 or a 400 was sent again up to <c>MaxAttempts</c> times and reported as retriable. A 4xx other than 408
    /// is now final (one request, not retriable); 429 is a throttle and is retried like 408 and 5xx, and still
    /// reported as retriable once the attempts run out.
    /// </summary>
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "UNAUTHENTICATED", 1, false)]
    [InlineData(HttpStatusCode.BadRequest, "INVALID_ARGUMENT", 1, false)]
    [InlineData(HttpStatusCode.TooManyRequests, "RESOURCE_EXHAUSTED", 3, true)]
    [InlineData(HttpStatusCode.RequestTimeout, "DEADLINE_EXCEEDED", 3, true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "UNAVAILABLE", 3, true)]
    public async Task Only_transient_statuses_are_retried(
        HttpStatusCode status, string statusName, int expectedRequests, bool expectedRetriable)
    {
        var port = FreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://localhost:{port}/");
        listener.Start();
        var requests = 0;
        using var stop = new CancellationTokenSource();
        var server = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await listener.GetContextAsync();
                }
                catch (Exception) when (stop.IsCancellationRequested)
                {
                    return;
                }

                Interlocked.Increment(ref requests);
                var body = Encoding.UTF8.GetBytes(
                    $$$"""{"error":{"code":{{{(int)status}}},"message":"refused by the fake","status":"{{{statusName}}}"}}""");
                ctx.Response.StatusCode = (int)status;
                ctx.Response.ContentType = "application/json";
                await ctx.Response.OutputStream.WriteAsync(body);
                ctx.Response.Close();
            }
        });

        var service = new GeminiLlmServiceClass(
            NullLogger<GeminiLlmServiceClass>.Instance,
            retryPolicy: new RetryPolicy { MaxAttempts = 3, InitialDelay = TimeSpan.FromMilliseconds(10) });
        var conversation = new ConversationContext();
        conversation.AddUserMessage("hola");

        var result = await service.InvokeAsync(new LlmRequest
        {
            BaseUrl = $"http://localhost:{port}/",
            Model = "fake-model",
            ApiKey = "k",
            Conversation = conversation
        });
        stop.Cancel();
        listener.Stop();
        await server;

        Assert.False(result.IsSuccess);
        Assert.Equal(expectedRetriable, result.IsRetriable);
        Assert.Equal(expectedRequests, Volatile.Read(ref requests));
    }
}
