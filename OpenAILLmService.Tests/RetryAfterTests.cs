using System.Net;
using System.Net.Http.Headers;

namespace OpenAILLmService.Tests;

/// <summary>
/// The retry wait honours the provider's hint: <c>retry-after-ms</c> (Azure OpenAI) or <c>Retry-After</c> in seconds or as
/// an HTTP date, capped at the policy's maximum delay; without a hint it is the exponential backoff.
/// </summary>
public class RetryAfterTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 29, 10, 0, 0, TimeSpan.Zero);

    private static HttpResponseMessage TooManyRequests(Action<HttpResponseHeaders>? headers = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        headers?.Invoke(response.Headers);
        return response;
    }

    [Fact]
    public void Retry_after_in_seconds_is_read()
    {
        using var response = TooManyRequests(h => h.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(7)));

        Assert.Equal(TimeSpan.FromSeconds(7), OpenAILlmService.RetryAfterOf(response, Now));
    }

    [Fact]
    public void Retry_after_as_a_date_is_relative_to_now_and_never_negative()
    {
        using var later = TooManyRequests(h => h.RetryAfter = new RetryConditionHeaderValue(Now.AddSeconds(12)));
        using var past = TooManyRequests(h => h.RetryAfter = new RetryConditionHeaderValue(Now.AddSeconds(-5)));

        Assert.Equal(TimeSpan.FromSeconds(12), OpenAILlmService.RetryAfterOf(later, Now));
        Assert.Equal(TimeSpan.Zero, OpenAILlmService.RetryAfterOf(past, Now));
    }

    [Fact]
    public void Azure_retry_after_ms_wins_over_retry_after()
    {
        using var response = TooManyRequests(h =>
        {
            h.TryAddWithoutValidation("retry-after-ms", "1500");
            h.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(2));
        });

        Assert.Equal(TimeSpan.FromMilliseconds(1500), OpenAILlmService.RetryAfterOf(response, Now));
    }

    [Fact]
    public void Without_a_hint_or_with_an_unreadable_one_there_is_none()
    {
        using var none = TooManyRequests();
        using var garbage = TooManyRequests(h => h.TryAddWithoutValidation("retry-after-ms", "pronto"));

        Assert.Null(OpenAILlmService.RetryAfterOf(none, Now));
        Assert.Null(OpenAILlmService.RetryAfterOf(garbage, Now));
    }

    [Theory]
    [InlineData(2_000, null, 60_000, 2_000)]    // sin pista: el backoff
    [InlineData(2_000, 0, 60_000, 2_000)]       // «ahora mismo»: el backoff
    [InlineData(2_000, 9_000, 60_000, 9_000)]   // la pista, aunque sea mayor que el backoff
    [InlineData(4_000, 1_000, 60_000, 1_000)]   // y aunque sea menor
    [InlineData(2_000, 120_000, 60_000, 60_000)] // acotada al máximo de la política
    public void The_next_wait_is_the_hint_capped_or_the_backoff(int backoffMs, int? retryAfterMs, int maxMs, int expectedMs)
    {
        var wait = OpenAILlmService.NextRetryDelay(
            TimeSpan.FromMilliseconds(backoffMs),
            retryAfterMs is { } ms ? TimeSpan.FromMilliseconds(ms) : null,
            TimeSpan.FromMilliseconds(maxMs));

        Assert.Equal(TimeSpan.FromMilliseconds(expectedMs), wait);
    }

    [Theory]
    [InlineData(1, null, 5_000, 60_000, 5_000)]     // sin pista: el suelo
    [InlineData(2, null, 5_000, 60_000, 10_000)]    // exponencial
    [InlineData(4, null, 5_000, 60_000, 40_000)]
    [InlineData(5, null, 5_000, 60_000, 60_000)]    // tope
    [InlineData(1, 1_000, 5_000, 60_000, 5_000)]    // pista corta: gana el suelo
    [InlineData(1, 20_000, 5_000, 60_000, 20_000)]  // pista larga: gana la pista
    [InlineData(1, 300_000, 5_000, 60_000, 60_000)] // acotada
    public void A_throttled_wait_is_the_larger_of_the_hint_and_a_floored_exponential_backoff(
        int attempt, int? retryAfterMs, int floorMs, int maxMs, int expectedMs)
    {
        var wait = OpenAILlmService.ThrottleRetryDelay(
            attempt,
            retryAfterMs is { } ms ? TimeSpan.FromMilliseconds(ms) : null,
            TimeSpan.FromMilliseconds(floorMs),
            TimeSpan.FromMilliseconds(maxMs));

        Assert.Equal(TimeSpan.FromMilliseconds(expectedMs), wait);
    }

    [Fact]
    public void Retry_settings_come_from_the_request_options_and_default_to_the_service_policy()
    {
        using var service = new OpenAILlmService(Microsoft.Extensions.Logging.Abstractions.NullLogger<OpenAILlmService>.Instance);
        var plain = new AITaskAgent.LLM.Models.LlmRequest { Model = "m", Conversation = new AITaskAgent.LLM.Conversation.Context.ConversationContext() };
        var (attempts, initial, max) = service.RetrySettingsOf(plain);
        Assert.Equal(OpenAILlmService.DefaultRetryMaxAttempts, attempts);
        Assert.Equal(OpenAILlmService.DefaultRetryInitialDelay, initial);
        Assert.Equal(OpenAILlmService.DefaultRetryMaxDelay, max);

        var tuned = new AITaskAgent.LLM.Models.LlmRequest
        {
            Model = "m",
            Conversation = new AITaskAgent.LLM.Conversation.Context.ConversationContext(),
            Options = new Newtonsoft.Json.Linq.JObject
            {
                [OpenAILlmService.RetryMaxAttemptsKey] = 9,
                [OpenAILlmService.RetryInitialDelaySecondsKey] = 8,
                [OpenAILlmService.RetryMaxDelaySecondsKey] = 90
            }
        };
        (attempts, initial, max) = service.RetrySettingsOf(tuned);
        Assert.Equal(9, attempts);
        Assert.Equal(TimeSpan.FromSeconds(8), initial);
        Assert.Equal(TimeSpan.FromSeconds(90), max);

        var body = OpenAILlmService.BuildRequestBody(tuned);
        Assert.Null(body[OpenAILlmService.RetryMaxAttemptsKey]);
    }
}
