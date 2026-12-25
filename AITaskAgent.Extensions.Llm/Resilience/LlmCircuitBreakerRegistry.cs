using AITaskAgent.Configuration;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.Resilience;
using Microsoft.Extensions.Logging;
using System.Runtime.CompilerServices;

namespace AITaskAgent.LLM.Resilience;

/// <summary>
/// One <see cref="CircuitBreaker"/> per configured LLM provider, shared by every step and run of the process.
/// Registered as a singleton by <c>AddAITaskAgentLlm</c>; <c>BaseLlmStep</c> resolves it through
/// <c>PipelineContext.ServiceProvider</c> and, when it is not registered, calls the provider without a breaker.
/// </summary>
/// <remarks>
/// The breaker is kept per <see cref="LlmProvider"/> instance: that is what a configured provider is (every role and
/// fallback naming it share the instance), whereas <c>ILlmService.Name</c> is the service type and two providers of
/// the same type (two Azure deployments, say) share it. The settings are the global <see cref="CircuitBreakerOptions"/>
/// with the provider's <see cref="LlmProvider.CircuitBreaker"/> values on top; a failure threshold of 0 or less turns
/// the breaker off for that provider.
/// </remarks>
public sealed class LlmCircuitBreakerRegistry
{
    private sealed class Slot(CircuitBreaker? breaker)
    {
        public CircuitBreaker? Breaker { get; } = breaker;
    }

    private readonly ConditionalWeakTable<LlmProvider, Slot> _slots = new();
    private readonly CircuitBreakerOptions _defaults;
    private readonly ILoggerFactory? _loggerFactory;
    private readonly TimeProvider _timeProvider;

    /// <param name="defaults">Global settings (<c>AITaskAgent:CircuitBreaker</c>); null takes the defaults of <see cref="CircuitBreakerOptions"/>.</param>
    /// <param name="loggerFactory">For the breakers' state changes; optional.</param>
    /// <param name="timeProvider">Clock of the breakers; null is the system clock.</param>
    public LlmCircuitBreakerRegistry(
        CircuitBreakerOptions? defaults = null,
        ILoggerFactory? loggerFactory = null,
        TimeProvider? timeProvider = null)
    {
        _defaults = defaults ?? new CircuitBreakerOptions();
        _loggerFactory = loggerFactory;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>The breaker of <paramref name="provider"/>, or null when the breaker is off for it.</summary>
    public CircuitBreaker? GetBreaker(LlmProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        return _slots.GetValue(provider, Create).Breaker;
    }

    private Slot Create(LlmProvider provider)
    {
        var threshold = provider.CircuitBreaker?.FailureThreshold ?? _defaults.FailureThreshold;
        if (threshold <= 0)
        {
            return new Slot(null);
        }

        var seconds = provider.CircuitBreaker?.OpenDurationSeconds ?? _defaults.OpenDurationSeconds;
        var logger = _loggerFactory?.CreateLogger($"{typeof(CircuitBreaker).FullName}[{provider.Name ?? provider.Service.Name}]");
        return new Slot(new CircuitBreaker(threshold, TimeSpan.FromSeconds(Math.Max(0, seconds)), logger, _timeProvider));
    }
}

/// <summary>How a provider failure is treated by the circuit breaker and by the retry flag.</summary>
internal static class LlmProviderFailure
{
    /// <summary>The HTTP status of the failure, when an <see cref="HttpRequestException"/> in its chain carries one.</summary>
    internal static int? StatusCodeOf(Exception? exception)
    {
        for (var current = exception; current != null; current = current.InnerException)
        {
            if (current is HttpRequestException { StatusCode: { } status })
            {
                return (int)status;
            }
        }

        return null;
    }

    /// <summary>A 4xx answer other than 408 (timeout) and 429 (throttling): the request is wrong, the provider is not down.</summary>
    internal static bool IsClientError(Exception? exception) =>
        StatusCodeOf(exception) is >= 400 and < 500 and not 408 and not 429;

    /// <summary>
    /// Whether a thrown failure may succeed if the same request is sent again: not a client error, and not a
    /// <see cref="NotSupportedException"/> (the service refused to build the request, so it refuses again).
    /// </summary>
    internal static bool IsWorthRetrying(Exception? exception) =>
        exception is not NotSupportedException && !IsClientError(exception);

    /// <summary>
    /// Whether the failure says something about the provider's health. Client errors do not, and neither does a
    /// <see cref="NotSupportedException"/>: the service refused to build the request and never called the provider.
    /// </summary>
    internal static bool CountsForCircuit(Exception? exception) =>
        exception is not NotSupportedException && !IsClientError(exception);
}
