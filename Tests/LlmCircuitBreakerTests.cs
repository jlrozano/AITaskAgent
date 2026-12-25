using AITaskAgent.Configuration;
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.Steps;
using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Resilience;
using AITaskAgent.LLM.Results;
using AITaskAgent.LLM.Steps;
using AITaskAgent.Resilience;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using System.Net;

namespace AITaskAgent.Tests;

/// <summary>
/// <c>AITaskAgent:CircuitBreaker</c> was bound and never read, and <c>CircuitBreaker</c> was never used: a provider
/// that was down got called by every step and run. Now each configured provider has its breaker; an open one is not
/// called and the step moves straight to its fallback. Client errors, cancellations and refused requests do not count.
/// </summary>
public sealed class LlmCircuitBreakerTests
{
    private sealed class ScriptedService(string name, Func<int, LlmResult> respond) : ILlmService
    {
        public int Calls;

        public string Name => name;

        public Task<LlmResult> InvokeAsync(LlmRequest request, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(respond(Interlocked.Increment(ref Calls)));
        }

        public IAsyncEnumerable<LlmStreamChunk> InvokeStreamingAsync(LlmRequest request, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException("not exercised by these tests");

        public int EstimateTokenCount(string text) => text.Length / 4;
        public int GetMaxContextTokens(string? model = null) => 8192;
    }

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static LlmResult Ok(string content) => LlmResult.Success([new LlmResponse { Content = content }]);

    private static LlmResult Http(HttpStatusCode status) =>
        LlmResult.Failure(new HttpRequestException($"HTTP {(int)status}", null, status), isRetriable: false);

    private static IServiceProvider Services(CircuitBreakerOptions options, TimeProvider? clock = null) =>
        new ServiceCollection()
            .AddSingleton(new LlmCircuitBreakerRegistry(options, null, clock))
            .BuildServiceProvider();

    private static IStep BuildStep(LlmProvider primary, LlmProvider? fallback = null) =>
        new StatelessTemplateLlmStep<LlmStringStepResult, LlmStringStepResult>(
            "Agent",
            LlmAgent.FromProfile(new LlmProfile
            {
                Provider = primary,
                Model = "primary-model",
                Inference = new LlmInferenceSettings { UseStreaming = false },
                Fallbacks = fallback is null ? [] : [new LlmFallback("fallback-model", fallback)]
            }),
            templateProvider: null,
            promptTemplateString: "{{Input}}");

    private static LlmStringStepResult Input => new(new EmptyStep("Seed")) { Content = "hazlo" };

    /// <summary>One step invocation, as RetryMiddleware makes it (no fallback switch).</summary>
    private static Task<IStepResult> InvokeOnceAsync(IStep step, IServiceProvider services, CancellationToken cancellationToken = default) =>
        step.ExecuteAsync(Input, new LlmPipelineContext(null, services), attempt: 1, lastStepResult: null, cancellationToken);

    /// <summary>A whole run through the pipeline, so the fallback switch of RetryMiddleware takes part.</summary>
    private static Task<IStepResult> RunAsync(IStep step, IServiceProvider services) =>
        new Pipeline().ExecuteAsync("breaker", [step], Input, new LlmPipelineContext(null, services));

    [Fact]
    public async Task An_open_circuit_skips_the_provider_and_the_fallback_answers_at_once()
    {
        var primary = new ScriptedService("primary", _ => LlmResult.Failure(new HttpRequestException("503", null, HttpStatusCode.ServiceUnavailable), true));
        var backup = new ScriptedService("backup", _ => Ok("fallback"));
        var step = BuildStep(new LlmProvider { Name = "p1", Service = primary }, new LlmProvider { Name = "p2", Service = backup });
        var services = Services(new CircuitBreakerOptions { FailureThreshold = 2, OpenDurationSeconds = 60 });

        for (var run = 0; run < 2; run++)
        {
            var result = await RunAsync(step, services);
            Assert.False(result.HasError, result.Error?.Message);
        }
        Assert.Equal(2, primary.Calls);

        var third = await RunAsync(step, services);

        Assert.False(third.HasError, third.Error?.Message);
        Assert.Equal("fallback", third.Value);
        Assert.Equal(2, primary.Calls);
        Assert.Equal(3, backup.Calls);
    }

    [Fact]
    public async Task The_open_circuit_failure_is_a_non_retriable_provider_failure_wrapping_the_breaker_exception()
    {
        var primary = new ScriptedService("primary", _ => throw new InvalidOperationException("stream broke"));
        var step = BuildStep(new LlmProvider { Name = "p1", Service = primary }, new LlmProvider { Service = new ScriptedService("b", _ => Ok("x")) });
        var services = Services(new CircuitBreakerOptions { FailureThreshold = 1, OpenDurationSeconds = 60 });

        await InvokeOnceAsync(step, services);
        var refused = await InvokeOnceAsync(step, services);

        var provider = Assert.IsType<LlmProviderException>(refused.Error?.OriginalException);
        Assert.False(provider.IsRetriable);
        Assert.IsType<CircuitBreakerOpenException>(provider.InnerException);
        Assert.Contains("'p1'", provider.Message);
        Assert.Equal(1, primary.Calls);
    }

    [Fact]
    public async Task After_the_open_duration_the_provider_is_called_again_and_a_success_closes_the_circuit()
    {
        var fail = true;
        var primary = new ScriptedService("primary", _ => fail ? LlmResult.Failure(new TimeoutException("slow"), true) : Ok("back"));
        var provider = new LlmProvider { Service = primary };
        var step = BuildStep(provider);
        var clock = new ManualClock();
        var registry = new LlmCircuitBreakerRegistry(new CircuitBreakerOptions { FailureThreshold = 1, OpenDurationSeconds = 30 }, null, clock);
        var services = new ServiceCollection().AddSingleton(registry).BuildServiceProvider();

        await InvokeOnceAsync(step, services);
        await InvokeOnceAsync(step, services);
        Assert.Equal(1, primary.Calls);
        Assert.Equal(CircuitState.Open, registry.GetBreaker(provider)!.State);

        clock.Now += TimeSpan.FromSeconds(31);
        fail = false;
        var result = await InvokeOnceAsync(step, services);

        Assert.False(result.HasError, result.Error?.Message);
        Assert.Equal(2, primary.Calls);
        Assert.Equal(CircuitState.Closed, registry.GetBreaker(provider)!.State);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task Client_errors_do_not_open_the_circuit(HttpStatusCode status)
    {
        var primary = new ScriptedService("primary", _ => Http(status));
        var step = BuildStep(new LlmProvider { Service = primary });
        var services = Services(new CircuitBreakerOptions { FailureThreshold = 1, OpenDurationSeconds = 60 });

        for (var i = 0; i < 3; i++)
        {
            await InvokeOnceAsync(step, services);
        }

        Assert.Equal(3, primary.Calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.RequestTimeout)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task Throttling_timeouts_and_server_errors_open_the_circuit(HttpStatusCode status)
    {
        var primary = new ScriptedService("primary", _ => Http(status));
        var step = BuildStep(new LlmProvider { Service = primary });
        var services = Services(new CircuitBreakerOptions { FailureThreshold = 2, OpenDurationSeconds = 60 });

        for (var i = 0; i < 4; i++)
        {
            await InvokeOnceAsync(step, services);
        }

        Assert.Equal(2, primary.Calls);
    }

    [Fact]
    public async Task A_request_the_service_refused_to_build_does_not_count()
    {
        var primary = new ScriptedService("primary", _ => LlmResult.Failure(new NotSupportedException("pdf over chat"), false));
        var step = BuildStep(new LlmProvider { Service = primary });
        var services = Services(new CircuitBreakerOptions { FailureThreshold = 1, OpenDurationSeconds = 60 });

        await InvokeOnceAsync(step, services);
        await InvokeOnceAsync(step, services);

        Assert.Equal(2, primary.Calls);
    }

    [Fact]
    public async Task A_requested_cancellation_does_not_count()
    {
        var primary = new ScriptedService("primary", _ => Ok("never"));
        var step = BuildStep(new LlmProvider { Service = primary });
        var registry = new LlmCircuitBreakerRegistry(new CircuitBreakerOptions { FailureThreshold = 1, OpenDurationSeconds = 60 });
        var services = new ServiceCollection().AddSingleton(registry).BuildServiceProvider();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => InvokeOnceAsync(step, services, cts.Token));
        var result = await InvokeOnceAsync(step, services);

        Assert.False(result.HasError, result.Error?.Message);
        Assert.Equal(1, primary.Calls);
    }

    [Fact]
    public async Task A_success_resets_the_count()
    {
        var primary = new ScriptedService("primary", n => n % 2 == 1 ? LlmResult.Failure(new TimeoutException("slow"), true) : Ok("ok"));
        var step = BuildStep(new LlmProvider { Service = primary });
        var services = Services(new CircuitBreakerOptions { FailureThreshold = 2, OpenDurationSeconds = 60 });

        for (var i = 0; i < 6; i++)
        {
            await InvokeOnceAsync(step, services);
        }

        Assert.Equal(6, primary.Calls);
    }

    [Fact]
    public async Task A_threshold_of_zero_turns_the_breaker_off_and_a_provider_can_override_the_global_values()
    {
        var off = new ScriptedService("off", _ => LlmResult.Failure(new TimeoutException("slow"), true));
        var strict = new ScriptedService("strict", _ => LlmResult.Failure(new TimeoutException("slow"), true));
        var services = Services(new CircuitBreakerOptions { FailureThreshold = 0, OpenDurationSeconds = 60 });
        var offStep = BuildStep(new LlmProvider { Service = off });
        var strictStep = BuildStep(new LlmProvider { Service = strict, CircuitBreaker = new LlmCircuitBreakerSettings { FailureThreshold = 1 } });

        for (var i = 0; i < 3; i++)
        {
            await InvokeOnceAsync(offStep, services);
            await InvokeOnceAsync(strictStep, services);
        }

        Assert.Equal(3, off.Calls);
        Assert.Equal(1, strict.Calls);
    }

    [Fact]
    public async Task Two_configured_providers_of_the_same_service_type_have_separate_breakers()
    {
        var shared = new ScriptedService("same-type", _ => LlmResult.Failure(new TimeoutException("slow"), true));
        var services = Services(new CircuitBreakerOptions { FailureThreshold = 1, OpenDurationSeconds = 60 });
        var east = BuildStep(new LlmProvider { Name = "east", Service = shared });
        var west = BuildStep(new LlmProvider { Name = "west", Service = shared });

        await InvokeOnceAsync(east, services);
        await InvokeOnceAsync(east, services);
        await InvokeOnceAsync(west, services);

        Assert.Equal(2, shared.Calls);
    }

    [Fact]
    public async Task Without_a_registry_the_provider_is_always_called()
    {
        var primary = new ScriptedService("primary", _ => LlmResult.Failure(new TimeoutException("slow"), true));
        var step = BuildStep(new LlmProvider { Service = primary });
        var services = new ServiceCollection().BuildServiceProvider();

        for (var i = 0; i < 8; i++)
        {
            await InvokeOnceAsync(step, services);
        }

        Assert.Equal(8, primary.Calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, false)]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    [InlineData(HttpStatusCode.TooManyRequests, true)]
    public async Task A_thrown_client_error_is_not_retriable_and_the_rest_still_are(HttpStatusCode status, bool retriable)
    {
        var primary = new ScriptedService("primary", _ => throw new HttpRequestException($"HTTP {(int)status}", null, status));
        var step = BuildStep(new LlmProvider { Service = primary });

        var result = await InvokeOnceAsync(step, new ServiceCollection().BuildServiceProvider());

        var provider = Assert.IsType<LlmProviderException>(result.Error?.OriginalException);
        Assert.Equal(retriable, provider.IsRetriable);
    }

    [Fact]
    public async Task A_request_the_service_refuses_to_build_is_not_retriable()
    {
        // The streaming path of a provider that cannot send an attachment (a PDF over chat completions) throws
        // NotSupportedException before any call: sending the same request again throws the same.
        var primary = new ScriptedService("primary", _ => throw new NotSupportedException("PDF only with the Responses API"));
        var step = BuildStep(new LlmProvider { Service = primary });

        var result = await InvokeOnceAsync(step, new ServiceCollection().BuildServiceProvider());

        var provider = Assert.IsType<LlmProviderException>(result.Error?.OriginalException);
        Assert.False(provider.IsRetriable);
        Assert.Equal(1, primary.Calls);
    }

    [Fact]
    public void The_registry_is_registered_and_takes_the_global_and_per_provider_configuration()
    {
        var values = new Dictionary<string, string?>
        {
            ["AITaskAgent:CircuitBreaker:FailureThreshold"] = "7",
            ["AITaskAgent:CircuitBreaker:OpenDurationSeconds"] = "20",
            ["AITaskAgent:LlmProviders:Providers:P1:BaseUrl"] = "https://example.test",
            ["AITaskAgent:LlmProviders:Providers:P1:ServiceType"] = "stub",
            ["AITaskAgent:LlmProviders:Providers:P1:CircuitBreaker:FailureThreshold"] = "2",
            ["AITaskAgent:LlmProviders:Providers:P2:BaseUrl"] = "https://example.test",
            ["AITaskAgent:LlmProviders:Providers:P2:ServiceType"] = "stub",
            ["AITaskAgent:LlmProviders:Profiles:default:Provider"] = "P1",
            ["AITaskAgent:LlmProviders:Profiles:default:Model"] = "m"
        };
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
        services.AddSingleton<ILlmService>(new ScriptedService("stub", _ => Ok("x")));
        services.AddAITaskAgent();
        using var provider = services.BuildServiceProvider();

        var environment = provider.GetRequiredService<IOptions<LlmEnvironment>>().Value;
        var registry = provider.GetRequiredService<LlmCircuitBreakerRegistry>();
        var p1 = registry.GetBreaker(environment.Providers["P1"])!;
        var p2 = registry.GetBreaker(environment.Providers["P2"])!;

        Assert.Equal("P1", environment.Providers["P1"].Name);
        Assert.Equal(2, p1.FailureThreshold);
        Assert.Equal(TimeSpan.FromSeconds(20), p1.OpenDuration);
        Assert.Equal(7, p2.FailureThreshold);
        Assert.Same(p1, registry.GetBreaker(environment.Profiles["default"].Provider));
    }
}
