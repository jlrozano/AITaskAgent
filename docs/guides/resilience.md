# Resilience

## Overview

AITaskAgent includes built-in resilience patterns to handle transient failures and protect external services.

## Components

| Component | Pattern | Purpose |
|-----------|---------|---------|
| `RetryMiddleware` | Retry | Automatic retries with validation feedback |
| `IFallbackable` | Fallback | Switch a step to its next provider/model |
| `TimeoutMiddleware` | Timeout | Step execution time limits |
| `CircuitBreaker` | Circuit Breaker | Prevent cascading failures |
| `RateLimiter` | Token Bucket | Rate limit API calls |
| `RetryPolicy` | Retry with backoff | Attempt count and delays of the transport-level retry inside the LLM providers (constructor argument); also usable on its own |

> [!NOTE]
> LLM steps already go through one `CircuitBreaker` per configured provider (see
> [LLM with Circuit Breaker](#llm-with-circuit-breaker)). Outside them, `CircuitBreaker` and
> `RateLimiter` are standalone classes: instantiate them yourself, or register them in your own
> composition root.

---

## CircuitBreaker

Prevents cascading failures by tracking consecutive errors.

### States

![The three circuit states, and why the way out of Open is lazy rather than timed](../assets/images/circuit-breaker-states.png)

<!-- Source: docs/assets/diagrams/circuit-breaker-states.excalidraw -->

### Usage

<!-- snippet: in class Fallback -->
<!-- snippet: in async Task<object> FetchAsync(HttpClient httpClient, Func<string> GetCachedData) -->
```csharp
using AITaskAgent.Resilience;

var circuitBreaker = new CircuitBreaker(
    failureThreshold: 5,        // Open after 5 failures
    openDuration: TimeSpan.FromMinutes(1)
);

try
{
    var result = await circuitBreaker.ExecuteAsync(async () =>
    {
        return await httpClient.GetAsync("https://api.example.com/data");
    });
    return result;
}
catch (CircuitBreakerOpenException)
{
    // Circuit is open, use fallback
    return GetCachedData();
}
```

### Properties

| Property | Type | Description |
|----------|------|-------------|
| `State` | `CircuitState` | Current state (Closed, Open, HalfOpen) |
| `FailureThreshold` | `int` | Consecutive failures that open the circuit |
| `OpenDuration` | `TimeSpan` | How long it stays open before letting calls through again |

### Methods

| Method | Description |
|--------|-------------|
| `ExecuteAsync<T>()` | Execute action through circuit (every exception counts, except a cancellation that is not a timeout) |
| `AllowRequest()` | False while open; moves to HalfOpen once `OpenDuration` has passed |
| `RecordSuccess()` / `RecordFailure()` | Report the outcome yourself, when you decide what counts as a failure |
| `Reset()` | Manually reset to Closed |

A second constructor takes a `TimeProvider`, for tests that drive the clock. In HalfOpen every call
that arrives before the first result goes through, not a single probe.

---

## RateLimiter

Token bucket algorithm for rate limiting.

### How It Works

A bucket holds up to `maxTokens`. Each call consumes one; `tokensPerRefill` are added back every
`refillInterval`. `WaitAsync` blocks until one is available, `TryAcquire` returns false instead.

Like `CircuitBreaker`, it is a standalone class, and the framework registers none. The only framework class that takes one is
`GeminiLlmService` (optional `RateLimiter?` constructor argument), which waits on it before each call when one is given.

### Usage

<!-- snippet: context
CancellationToken cancellationToken = default;
Func<Task> CallExternalApi = () => Task.CompletedTask;
-->
```csharp
using AITaskAgent.Resilience;

using var rateLimiter = new RateLimiter(   // IDisposable: release it when done
    maxTokens: 10,
    refillInterval: TimeSpan.FromSeconds(1),
    tokensPerRefill: 10
);

// Wait until token available
await rateLimiter.WaitAsync(cancellationToken);
await CallExternalApi();

// Or try without waiting
if (rateLimiter.TryAcquire())
{
    await CallExternalApi();
}
else
{
    // No tokens available, return cached or throttle
}
```

### Properties

| Property | Type | Description |
|----------|------|-------------|
| `AvailableTokens` | `int` | Current available tokens |

---

## RetryMiddleware

Built-in middleware for automatic retries with validation.

### Behavior

1. Executes the step (emitting a `StepStartedEvent` for every attempt after the first; none for the first
   attempt after a provider fallback, which restarts the count)
2. If it **throws** → the exception is fatal. No retry: the step is finalized and an error result
   is returned. A fallback switch is attempted first if the step implements `IFallbackable`, except for an
   `OperationCanceledException` thrown while the token is cancelled, which never asks for a fallback
3. If the result has an error **carrying an `OriginalException`** → same treatment as an exception
4. If the result has an error **without** an exception → recoverable (invalid JSON, bad option
   name…). Retry so the model can self-correct
5. Runs structural validation (`result.ValidateAsync`) → retry if failed
6. Runs semantic validation (`step.ValidateAsync`, which in `StepBase` runs `step.Validators`) → retry if failed
7. Attempts exhausted → return the last attempt's result, whose `Error` carries the last failure
   message (`Validation failed after N attempts` is only logged)

Before every attempt after the first, `RetryMiddleware` waits `IStep.MillisecondsBetweenRetries`
(default 100 ms; a value of 0 or less disables the wait). The wait counts
against the step timeout, because `TimeoutMiddleware` wraps retry, and a fallback switch resets the
attempt counter to 1, so it never waits. It is a fixed pause, not an exponential backoff: the feedback
loop is what is expected to fix the failure. If the token is cancelled during that wait, the step is still finalized
(`FinalizeAsync`, then `onFinalize`) with an error result that carries the `OperationCanceledException`.

Any exception thrown by a validator (structural or semantic), other than an `OperationCanceledException`, is fatal: the
step is finalized and an error result is returned, with no retry.

### Configuration

Retries are configured per step. `MaxRetries` is a plain settable property on `StepBase`
(default `3`), not a virtual member:

```csharp
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.Steps;

public class MyStep : StepBase
{
    public MyStep() : base("MyStep", typeof(IStepResult), typeof(IStepResult))
    {
        MaxRetries = 3;
    }

    protected override Task<IStepResult> ExecuteAsync(IStepResult input, PipelineContext context, int attempt,
        IStepResult? lastStepResult, CancellationToken cancellationToken) => Task.FromResult(input);
}

// or from the outside
var step = new MyStep { MaxRetries = 1 };
```

### Hooks and validators that throw

The retry loop only re-runs a step for a recoverable error or a failed validation. A hook or a validator bound by name that throws ends the step
at once, whatever `MaxRetries` says; an `enrich*` hook that throws is logged and ignored. See
[Hooks and validators](hooks-and-validators.md).

---

## RetryPolicy

`RetryPolicy` (`AITaskAgent.Resilience`, assembly `AITaskAgent.Core`) is an exponential-backoff retry for **calls**, independent of the step retry
loop above. Its options are init-only:

| Property | Default | Meaning |
|---|---|---|
| `MaxAttempts` | `3` | Total attempts; 0 or less counts as 1. |
| `InitialDelay` | 1 s | Wait before the second attempt. |
| `MaxDelay` | 30 s | Ceiling of the wait, before jitter. |
| `BackoffMultiplier` | `2.0` | Factor applied to the wait after each failure. |
| `UseJitter` | `true` | Multiplies every wait after the first by a random 85-115 %, after the `MaxDelay` cap (so a wait can exceed it by up to 15 %). |
| `ShouldRetry` | `null` | Predicate over the exception; `null` retries `HttpRequestException`, `TimeoutException` and `TaskCanceledException`. |

Presets: `RetryPolicy.Default` (the defaults above), `RetryPolicy.Aggressive` (5 attempts, 500 ms, ×1.5) and `RetryPolicy.Conservative`
(2 attempts, 2 s, ×3).

<!-- snippet: context
HttpClient http = null!;
string url = "";
ILogger logger = null!;
CancellationToken ct = default;
-->
```csharp
using AITaskAgent.Resilience;

RetryPolicy policy = new() { MaxAttempts = 4, InitialDelay = TimeSpan.FromMilliseconds(500), ShouldRetry = ex => ex is HttpRequestException };
string body = await policy.ExecuteAsync(attempt => http.GetStringAsync(url, ct), logger, ct);
```

`ExecuteAsync(Func<int, Task<T>> action, ILogger? logger = null, CancellationToken cancellationToken = default)` passes the attempt number (from 1) to the action,
retries while `attempt < MaxAttempts` and the predicate accepts the exception, and rethrows the last exception.

**Where it applies.** The framework does not call `RetryPolicy.ExecuteAsync` itself. The LLM providers take a `RetryPolicy?` as an optional
constructor argument (`OpenAILlmService`, `OpenAIResponsesLlmService`, `AzureOpenAILlmService`, `AzureOpenAIResponsesLlmService`,
`OpenRouterLlmService`, `OllamaLlmService`, `GeminiLlmService`) and read only some of its values for their own HTTP retry loop:

| Provider | Values read | Defaults without a policy |
|---|---|---|
| OpenAI family (OpenAI, Responses, Azure, OpenRouter) | `MaxAttempts`, `InitialDelay`, `MaxDelay` | 7 attempts, 5 s, 60 s |
| `OllamaLlmService` | `MaxAttempts`, `InitialDelay`, `MaxDelay` | 3 attempts, 2 s, 60 s |
| `GeminiLlmService` | `MaxAttempts`, `InitialDelay`, `MaxDelay`, `BackoffMultiplier` | 7 attempts, 5 s, 60 s, ×2 |

`UseJitter` and `ShouldRetry` have no effect on the providers. In the OpenAI family and `GeminiLlmService` the
`RetryMaxAttempts`, `RetryInitialDelaySeconds` and `RetryMaxDelaySeconds` options (the provider's or profile's `Inference`)
override those values per call. Because the parameter is optional, registering a `RetryPolicy` singleton in DI changes
it for every provider that DI constructs:

<!-- snippet: context
IServiceCollection services = null!;
-->
```csharp
services.AddSingleton(new RetryPolicy { MaxAttempts = 3, InitialDelay = TimeSpan.FromSeconds(2), MaxDelay = TimeSpan.FromSeconds(30) });
```

---

## IFallbackable

```csharp
public interface IFallbackable
{
    bool SwitchToNextFallback(IStepResult error, PipelineContext context, int attempt);
}
```

`StepBase` implements it (returning `false`), and `BaseLlmStep` gives it meaning: when the error's
`OriginalException` is an `LlmProviderException` it advances through the profile's `Fallbacks` (or the global
`FallbackProviders` list), so `GetLlmService(context)`, `GetModel(context)`, `GetProvider(context)`
and `GetInference(context)` all point at the next entry. Other failures never switch.

![The fallback chain: each hop reassigns the provider, resets the attempt counter and rewinds the conversation](../assets/images/llm-fallback-chain.png)

<!-- Source: docs/assets/diagrams/llm-fallback-chain.excalidraw -->

The important detail is in `RetryMiddleware`: **when a fallback switch succeeds, the attempt
counter resets to 1**. A fresh provider therefore gets its full retry budget instead of inheriting
the exhausted one from the provider that just failed.

A second detail is easy to miss: the switch also calls `RestoreBookmark` on the conversation, so
the new provider starts from the same clean history the first one saw rather than inheriting a
transcript of someone else's failure.

```json
{
  "Profiles": {
    "default": {
      "Provider": "Gemini",
      "Model": "gemini-2.5-flash",
      "Fallbacks": [
        { "Provider": "OpenRouter", "Model": "openai/gpt-4o-mini" },
        { "Provider": "Groq",       "Model": "qwen/qwen3-32b" }
      ]
    }
  }
}
```

A profile with no `Fallbacks` inherits the environment-level `FallbackProviders` list. Both are
validated when `IOptions<LlmEnvironment>` is first built (an unknown provider or a missing model
throws) — see [Configuration](configuration.md).

---

## TimeoutMiddleware

Enforces execution time limits per step. Because Timeout wraps Retry in the chain, the limit is
**global across all retry attempts**, not per attempt.

### Configuration

<!-- snippet: context
class SlowStep : StepBase
{
    public SlowStep() : base("slow", typeof(string), typeof(string)) { }
    protected override Task<IStepResult> ExecuteAsync(IStepResult input, PipelineContext context, int attempt, IStepResult? lastStepResult, CancellationToken cancellationToken) => throw new NotImplementedException();
}
-->
```csharp
// StepBase.Timeout is a virtual get/set property
var step = new SlowStep { Timeout = TimeSpan.FromSeconds(30) };
```

Resolution order is `step.Timeout ?? IPipeline.DefaultStepTimeout`. A null result would mean no
timeout, but `Pipeline` always resolves a non-null `DefaultStepTimeout` (10 minutes, both through
`AddAITaskAgentCore()`, which `AddAITaskAgent()` calls, and when `Pipeline` is constructed directly), so in practice every step
is timed.

When the expiry's `OperationCanceledException` reaches it, the middleware emits a
`StepTimeoutEvent` and returns an error result (`Step X exceeded its limit of N s`, with a `TimeoutException`
as its `OriginalException`; an error result returned by the step after the timer fired counts too):

```csharp
public sealed record StepTimeoutEvent : ProgressEventBase
{
    public override string EventType => "step.timeout";
    public string? StepPath { get; init; }
    public TimeSpan ConfiguredTimeout { get; init; }
}
```

Because `RetryMiddleware` catches every exception thrown by the step (`OperationCanceledException`
included) and turns it into an error result carrying it, a timeout that fires inside step code
usually reaches `TimeoutMiddleware` as that error result. With its timer fired and the caller's token not cancelled,
the middleware treats any error result as the timeout: it emits the `StepTimeoutEvent` and returns the
`Step X exceeded its limit of N s` error. A step that implements `ITimeoutAware` (every `StepBase`) is told before it is
cancelled; see [Middlewares](middlewares.md#telling-the-step-before-cancelling-it-itimeoutaware).

Pipeline-level timeout:

<!-- snippet: context
IServiceProvider provider = null!;
IStep step1 = null!;
IStep step2 = null!;
-->
```csharp
var pipeline = provider.GetRequiredService<IPipeline>();

await pipeline.ExecuteAsync(
    name: "TimedPipeline",
    steps: [step1, step2],
    input: "start",
    pipelineTimeout: TimeSpan.FromMinutes(5)
);
```

Defaults come from `PipelineOptions` (`DefaultPipelineTimeout`, `DefaultStepTimeout`), seeded from
`AITaskAgent:Timeouts` (defaults 60 minutes and 10 minutes, the same as a `Pipeline` constructed directly).

---

## Integration with LLM

### LLM with Circuit Breaker

Built in: `BaseLlmStep` sends every provider call through the breaker of the current provider,
kept by `LlmCircuitBreakerRegistry` (registered by `AddAITaskAgent()` and resolved from
`PipelineContext.ServiceProvider`; when it is not registered there is no breaker). There is one
breaker per configured provider — per `LlmProvider` instance, so two providers with the same
`ServiceType` do not share one.

- **Counted:** what reaches the step after the provider's own retries — an exception from the
  service or a failed `LlmResult`.
- **Not counted:** a cancellation requested by the caller; 4xx answers other than 408 and 429, when
  the service puts the status in `HttpRequestException.StatusCode` (OpenAI, OpenAI Responses,
  Ollama and Gemini do; Gemini copies it from its SDK's `ClientError`); a
  `NotSupportedException` for a request the service never sent; the tool-iteration limit; failures
  of the step's own logic. A success resets the count.
- **Open:** the provider is not called. The step fails with a non-retriable
  `LlmProviderException` wrapping `CircuitBreakerOpenException`, so `SwitchToNextFallback` moves to
  the profile's next provider at once.
- **Settings:** `AITaskAgent:CircuitBreaker` is the default; a provider overrides it in its own
  `CircuitBreaker` section (`LlmCircuitBreakerSettings`, see [Configuration](configuration.md)).
  `FailureThreshold` 0 or less turns it off.

A provider exception that is a 4xx other than 408/429 (a bad key, a malformed request), or a
`NotSupportedException` (a streaming service that cannot send an attachment, such as a PDF over
OpenAI chat completions or native Ollama, refuses before calling), is also reported as
non-retriable (`LlmProviderException.IsRetriable = false`): the same request would fail the same way.

### LLM with Rate Limiting

```csharp
using System.Runtime.CompilerServices;
using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Models;
using AITaskAgent.Resilience;

public sealed class RateLimitedLlmService(ILlmService inner, RateLimiter rateLimiter) : ILlmService
{
    public string Name => inner.Name;

    public async Task<LlmResult> InvokeAsync(LlmRequest request, CancellationToken ct = default)
    {
        await rateLimiter.WaitAsync(ct);
        return await inner.InvokeAsync(request, ct);
    }

    public async IAsyncEnumerable<LlmStreamChunk> InvokeStreamingAsync(
        LlmRequest request, [EnumeratorCancellation] CancellationToken ct = default)
    {
        await rateLimiter.WaitAsync(ct);
        await foreach (LlmStreamChunk chunk in inner.InvokeStreamingAsync(request, ct))
        {
            yield return chunk;
        }
    }

    public int EstimateTokenCount(string text) => inner.EstimateTokenCount(text);

    public int GetMaxContextTokens(string? model = null) => inner.GetMaxContextTokens(model);
}
```

`GeminiLlmService` already takes an optional `RateLimiter` in its constructor and waits on it before each call.

---

## Wiring the resilience primitives

`AddAITaskAgent()` reads the `CircuitBreaker` and `RateLimit` configuration sections into
`AITaskAgentOptions`. The LLM steps use `CircuitBreaker` through `LlmCircuitBreakerRegistry`; for
your own calls, and for `RateLimiter`, register the primitives yourself from those options:

<!-- snippet: context
IServiceCollection services = null!;
-->
```csharp
using AITaskAgent.Configuration;
using AITaskAgent.Resilience;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

services.AddSingleton(sp =>
{
    var o = sp.GetRequiredService<IOptions<AITaskAgentOptions>>().Value.CircuitBreaker;
    return new CircuitBreaker(
        failureThreshold: o.FailureThreshold,
        openDuration: TimeSpan.FromSeconds(o.OpenDurationSeconds),
        logger: sp.GetService<ILogger<CircuitBreaker>>());
});

services.AddSingleton(sp =>
{
    var o = sp.GetRequiredService<IOptions<AITaskAgentOptions>>().Value.RateLimit;
    return new RateLimiter(
        maxTokens: o.MaxTokens,
        refillInterval: TimeSpan.FromMilliseconds(o.RefillIntervalMs),
        tokensPerRefill: o.TokensPerRefill,
        logger: sp.GetService<ILogger<RateLimiter>>());
});
```

### appsettings.json

```json
{
  "AITaskAgent": {
    "CircuitBreaker": {
      "FailureThreshold": 5,
      "OpenDurationSeconds": 60
    },
    "RateLimit": {
      "MaxTokens": 100,
      "RefillIntervalMs": 1000,
      "TokensPerRefill": 10
    }
  }
}
```

> [!WARNING]
> The section is `RateLimit`, not `RateLimiter`, and the interval key is `RefillIntervalMs`
> (milliseconds).
