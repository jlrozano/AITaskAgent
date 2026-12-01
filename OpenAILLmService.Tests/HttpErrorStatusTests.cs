using System.Net;
using System.Text;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace OpenAILLmService.Tests;

/// <summary>
/// The failure of a non-streaming chat call with an HTTP error carried the status only in its message, so
/// <c>BaseLlmStep</c> could not tell a 401 from a 503 when deciding what counts for the circuit breaker. The
/// <see cref="HttpRequestException"/> now carries <see cref="HttpRequestException.StatusCode"/>.
/// </summary>
public class HttpErrorStatusTests
{
    private sealed class StatusHandler(HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("""{"error":"nope"}""", Encoding.UTF8, "application/json") });
    }

    private sealed class FakeTransportService(HttpStatusCode status) : OpenAILlmService(NullLogger.Instance)
    {
        protected internal override HttpMessageHandler CreateHttpMessageHandler() => new StatusHandler(status);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.BadRequest)]
    public async Task A_client_error_keeps_its_status_code(HttpStatusCode status)
    {
        using var service = new FakeTransportService(status);

        var result = await service.InvokeAsync(new LlmRequest
        {
            BaseUrl = "https://fake.invalid/v1",
            Model = "fake-model",
            ApiKey = "k",
            Conversation = new ConversationContext()
        });

        Assert.False(result.IsSuccess);
        var error = Assert.IsType<HttpRequestException>(result.Error);
        Assert.Equal(status, error.StatusCode);
        Assert.False(result.IsRetriable);
    }
}
