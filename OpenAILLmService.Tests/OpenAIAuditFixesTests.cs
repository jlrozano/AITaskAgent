using System.Net;
using System.Text;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace OpenAILLmService.Tests;

/// <summary>
/// Findings of the 2026-11-15 audit for the OpenAI services: an Azure configuration error returned as a failed
/// result, one reasoning-model guess for chat and Responses, the HTTP response disposed and one client per key.
/// </summary>
public class OpenAIAuditFixesTests
{
    private static LlmRequest Request(string model = "gpt-4o", string? baseUrl = "https://fake.invalid/v1", string? apiVersion = null) => new()
    {
        BaseUrl = baseUrl,
        Model = model,
        ApiKey = "k",
        ApiVersion = apiVersion,
        Conversation = new ConversationContext()
    };

    // ── Azure configuration errors ───────────────────────────────────────────

    [Fact]
    public async Task Azure_without_ApiVersion_is_a_failed_result_that_is_not_retried()
    {
        using var service = new AzureOpenAILlmService(NullLogger<AzureOpenAILlmService>.Instance);

        var result = await service.InvokeAsync(Request(baseUrl: "https://my-resource.openai.azure.com"));

        Assert.False(result.IsSuccess);
        Assert.False(result.IsRetriable);
        Assert.Contains("ApiVersion", result.Error!.Message);
    }

    [Fact]
    public async Task Azure_Responses_without_a_deployment_is_a_failed_result_that_is_not_retried()
    {
        using var service = new AzureOpenAIResponsesLlmService(NullLogger<AzureOpenAIResponsesLlmService>.Instance);

        var result = await service.InvokeAsync(Request(model: "", baseUrl: "https://my-resource.openai.azure.com"));

        Assert.False(result.IsSuccess);
        Assert.False(result.IsRetriable);
        Assert.Contains("deployment", result.Error!.Message);
    }

    // ── Reasoning-model guess ────────────────────────────────────────────────

    [Theory]
    [InlineData("o1-preview", true)]
    [InlineData("o3-mini", true)]
    [InlineData("o4-mini", true)]
    [InlineData("openai/o3", true)]
    [InlineData("gpt-5-mini", true)]
    [InlineData("gpt-6", true)]
    [InlineData("my-gpt-5-deployment", true)]
    [InlineData("gpt-4o", false)]
    [InlineData("gpt-4o-2024-08-06", false)]
    [InlineData("gpt-4.1-mini", false)]
    public void Chat_and_Responses_take_the_same_model_for_a_reasoning_one(string model, bool reasoning)
    {
        var request = Request(model) with { MaxTokens = 100, Temperature = 0.2f };

        var chat = OpenAILlmService.BuildRequestBody(request);

        Assert.Equal(reasoning, chat.ContainsKey("max_completion_tokens"));
        Assert.Equal(!reasoning, chat.ContainsKey("max_tokens"));
        Assert.Equal(!reasoning, OpenAIResponsesLlmService.AcceptsSampling(request));
    }

    // ── HTTP response disposal ───────────────────────────────────────────────

    private sealed class TrackedContent(string body, string mediaType) : StringContent(body, Encoding.UTF8, mediaType)
    {
        public bool Disposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class OneAnswerHandler(TrackedContent content) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
    }

    private sealed class FakeService(HttpMessageHandler handler) : OpenAILlmService(NullLogger.Instance)
    {
        protected internal override HttpMessageHandler CreateHttpMessageHandler() => handler;
    }

    [Fact]
    public async Task The_response_of_a_call_is_disposed()
    {
        var content = new TrackedContent(
            """{"choices":[{"index":0,"message":{"role":"assistant","content":"hola"},"finish_reason":"stop"}]}""", "application/json");
        using var service = new FakeService(new OneAnswerHandler(content));

        var result = await service.InvokeAsync(Request());

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.True(content.Disposed);
    }

    [Fact]
    public async Task The_response_of_a_stream_is_disposed()
    {
        var content = new TrackedContent(
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"hola\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", "text/event-stream");
        using var service = new FakeService(new OneAnswerHandler(content));

        var text = new StringBuilder();
        await foreach (var chunk in service.InvokeStreamingAsync(Request()))
            text.Append(chunk.Delta);

        Assert.Equal("hola", text.ToString());
        Assert.True(content.Disposed);
    }

    // ── One client per key ───────────────────────────────────────────────────

    private sealed class SlowHandlerService : OpenAILlmService
    {
        private int _handlers;

        public SlowHandlerService() : base(NullLogger.Instance) { }

        public int Handlers => Volatile.Read(ref _handlers);

        protected internal override HttpMessageHandler CreateHttpMessageHandler()
        {
            Interlocked.Increment(ref _handlers);
            Thread.Sleep(200); // keeps the first creation in progress while the second call arrives
            return new SocketsHttpHandler();
        }
    }

    [Fact]
    public async Task Two_first_calls_for_the_same_key_share_one_client()
    {
        using var service = new SlowHandlerService();
        var request = Request();
        using var start = new ManualResetEventSlim();

        var first = Task.Run(() => { start.Wait(); return service.GetOrCreateClient(request); });
        var second = Task.Run(() => { start.Wait(); return service.GetOrCreateClient(request); });
        start.Set();
        var clients = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Same(clients[0], clients[1]);
        Assert.Equal(1, service.Handlers);
    }
}
