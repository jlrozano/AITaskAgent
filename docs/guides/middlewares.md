# Middlewares

## Overview

Middlewares wrap step execution to add cross-cutting concerns. They follow the ASP.NET Core middleware pattern.

## Middleware Chain

Execution order (outer to inner):

```
User Middlewares → ObservabilityMiddleware → TimeoutMiddleware → RetryMiddleware → Step.ExecuteAsync
```

![The chain as nested layers, with the retry loop inside the terminal one](../assets/images/middleware-chain-and-retry.png)

<!-- Source: docs/assets/diagrams/middleware-chain-and-retry.excalidraw -->

Retry is not a layer of the onion: it calls the step directly instead of `next()`, so the whole
attempt loop lives inside Observability's single call. That is why the timeout is global across
attempts, and why retries have to emit their own `StepStartedEvent`.

## IPipelineMiddleware

```csharp
public interface IPipelineMiddleware
{
    Task<IStepResult> InvokeAsync(
        IStep step,
        IStepResult input,
        PipelineContext context,
        Func<CancellationToken, Task<IStepResult>> next,
        CancellationToken cancellationToken);
}
```

## Internal Middlewares

### ObservabilityMiddleware

Always the first of the internal middlewares (your registered ones wrap it). Runs once per step,
whatever the number of attempts. In order:

1. Opens the span `Step.<name>` (through `Telemetry.StartActivity`) and tags it with `step.name`, `step.type` and
   `correlation.id`.
2. Calls `EnrichActivityBefore`, then builds the `StepStartedEvent` (`AttemptNumber = 1`), calls
   `EnrichStartedEvent`, renders its `Display` text and sends it.
3. Calls `next` (Timeout, then Retry: all the attempts, validation and `FinalizeAsync` happen inside).
4. Tags `step.duration_ms` and `step.success` and sets the span status, calls `EnrichActivityAfter`, records
   `aitaskagent.step.executions`, `aitaskagent.step.duration` and (on error) `aitaskagent.step.errors`.
5. Builds the `StepCompletedEvent` (with the `StepResult`), calls `EnrichCompletedEvent`, renders `Display` and sends it.

The four `Enrich*` calls go to the step's `IEnrichable` implementation; in `StepBase` that is your override, the attached
`Enrichable` and the `enrich*` hooks, in that order (see
[Event System - Enriching events](event-system.md#enriching-events)). If an exception escapes `next`, the middleware tags the
span as failed, records the metrics, sends a failed `StepCompletedEvent` **without** enrichment and rethrows; the pipeline
turns the exception into an error result.

### TimeoutMiddleware

Creates a linked `CancellationToken` from `step.Timeout ?? IPipeline.DefaultStepTimeout`.

A **null** resolved timeout would mean "no timeout" (the step runs with the incoming token
untouched), but `Pipeline` always resolves a non-null `DefaultStepTimeout`: 10 minutes, both through
`AddAITaskAgentCore()`, which `AddAITaskAgent()` calls (`AITaskAgent:Timeouts:DefaultStepTimeout`), and (`PipelineOptions`) when
`Pipeline` is constructed directly. When an `OperationCanceledException` caused by the expiry reaches
it, the middleware emits a `StepTimeoutEvent` carrying `StepName`, `StepPath` and
`ConfiguredTimeout`, and returns an error result (`Step X exceeded its limit of N s`, carrying a `TimeoutException` as
`OriginalException`) instead of throwing.

> [!NOTE]
> `RetryMiddleware`, inside it, catches every exception thrown by the step —
> `OperationCanceledException` included — and turns it into an error result carrying the exception;
> some steps (`ScriptStep`) catch the cancellation and return their own error. So the expiry normally
> reaches `TimeoutMiddleware` as an error result, not as an exception. `TimeoutMiddleware` therefore also
> treats **any error result** as the timeout when its timer fired and the caller's token was not cancelled:
> the step is reported as `Step X exceeded its limit of N s` (`OriginalException` is a `TimeoutException`)
> and the `StepTimeoutEvent` is emitted. A cancellation by the caller (pipeline timeout, user) is left as it
> is.

Because Timeout wraps Retry, the timeout is **global across all retry attempts**, not per attempt.

#### Telling the step before cancelling it (`ITimeoutAware`)

A step that implements `ITimeoutAware` (`AITaskAgent.Core.Abstractions`; every `StepBase` does) is **told that its limit
has expired before it is cancelled**. When the limit expires the middleware calls
`OnTimeoutAsync(context, timeout, cancellationToken)` with the step still running and its token alive, and cancels only
afterwards, depending on the answer:

| The call | What the middleware does |
|----------|--------------------------|
| returns `false` (what `StepBase` answers without a hook) | Cancels the step's token when the call returns. From there everything is as described above: same `StepTimeoutEvent`, same error with a `TimeoutException` |
| returns `true` (the step is going to end by itself) | Cancels nothing. It waits for the step, bounded only by the caller's token, and returns its result as it comes: a success, an error or a suspended result (the pipeline saves and suspends the run as for any other suspension). No `StepTimeoutEvent` |
| throws | Logged as a warning (`The timeout hook of step X failed; the step is cancelled as if it had none`) and handled as `false` |

- It is called **once per expiry**, whatever attempt `RetryMiddleware` is on: the timer belongs to the step, not to the
  attempt.
- The step's limit is put off for as long as the call runs; **the run's is not**. The token the call receives is the
  caller's (the run's: pipeline timeout and the cancellation of whoever started it). When it is cancelled during the call,
  or while the middleware waits for a step that answered `true`, the step is cancelled with it and the outcome is that of
  any cancellation by the caller, not a step timeout.
- If the step ends while the call is still running, its result is returned and nothing is cancelled, whatever the call
  answers. The middleware returns only once the call has returned: the call never outlives the execution of the step.
- With no limit (`null`) or an infinite one there is no timer and no call. A step that does not implement the interface
  is cancelled directly when its limit expires, as before.

In `StepBase` the call goes to the virtual `OnTimeoutAsync`, whose default dispatches the `StepHooks.OnTimeout` hook (see
[Hooks and Validators](hooks-and-validators.md#the-timeout-hook-ontimeout)). `AgentCoordinatorStep` overrides it to close
its flow in a controlled way (see [Agent coordinator](agent-coordinator.md)).

### RetryMiddleware

Terminal middleware that handles retry logic:

1. Executes `step.ExecuteAsync(...)` — emitting a `StepStartedEvent` for every attempt after the first
   (none for the first attempt after a provider fallback, which restarts the count)
2. Runs structural validation (`result.ValidateAsync`)
3. Runs semantic validation (`step.ValidateAsync`, which in `StepBase` runs `step.Validators` in order)
4. If invalid and attempts remain, retries with the error text as feedback, after waiting
   `step.MillisecondsBetweenRetries` (default 100 ms; 0 or less disables it).
   The wait is applied before every attempt after the first, counts against the step timeout and is
   skipped after a fallback switch
5. Calls `step.FinalizeAsync(...)` on completion (in `StepBase`: the virtual `FinalizeAsync`, then the `onFinalize` hook)

A cancellation of the token is finalized wherever it arrives: inside the step, during the wait between attempts, while
a validator runs or while a retry or validation event is sent. The step is finalized once with an error result that
carries the `OperationCanceledException`, and that result is returned.

An exception thrown by a validator (any type except `OperationCanceledException`) is fatal too: the step is finalized
and an error result returned, without retry. Hooks that run inside `step.ExecuteAsync` (`postProcess` and the LLM slots)
throw a `StepHookException`, which is handled like any other exception of the step: fatal, no retry. Where each hook runs and how its errors are handled is in
[Hooks and Validators](hooks-and-validators.md).

When the attempts run out it returns the last attempt's result, whose `Error` holds the last
failure message; `Validation failed after N attempts` is only logged.

Exceptions are **fatal**, not retried. Only error results *without* an `OriginalException` are
retried, on the theory that those are recoverable logic/parsing errors an LLM can self-correct.
On those fatal paths (exception, or error with `OriginalException`) a step that implements
`IFallbackable` is asked to switch provider first; when it does, the attempt counter resets to 1. An
`OperationCanceledException` thrown while the token is cancelled is the exception: it is logged at information level,
finalized and returned as an error result without asking for a fallback.

## Registering Custom Middlewares

Global middlewares are registered once, not passed per execution. `ExecuteAsync` has no
`userMiddlewares` parameter.

<!-- snippet: with logging-mw -->
<!-- snippet: context
IServiceProvider provider = null!;
ILogger<LoggingMiddleware> logger = null!;
IPipelineMiddleware m1 = null!, m2 = null!;
sealed class MetricsMiddleware : IPipelineMiddleware
{
    public Task<IStepResult> InvokeAsync(IStep step, IStepResult input, PipelineContext context, Func<CancellationToken, Task<IStepResult>> next, CancellationToken cancellationToken)
        => next(cancellationToken);
}
-->
```csharp
using AITaskAgent.Core.Execution;

// From the service provider (resolved from DI, or built with ActivatorUtilities)
provider.RegisterPipelineMiddleware<LoggingMiddleware>();
provider.RegisterPipelineMiddlewares(typeof(LoggingMiddleware), typeof(MetricsMiddleware));

// Or directly with an instance
PipelineMiddlewareRegistry.Register(new LoggingMiddleware(logger));
PipelineMiddlewareRegistry.RegisterRange([m1, m2]);
```

The registry is a static, thread-safe list applied to **all** pipeline executions in registration
order, ahead of the internal middlewares. Duplicate instances are ignored.
`PipelineMiddlewareRegistry.Clear()` exists for tests.

## Creating a Custom Middleware

<!-- snippet: name logging-mw -->
```csharp
using System.Diagnostics;
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Models;
using Microsoft.Extensions.Logging;

public class LoggingMiddleware(ILogger<LoggingMiddleware> logger) : IPipelineMiddleware
{
    public async Task<IStepResult> InvokeAsync(
        IStep step,
        IStepResult input,
        PipelineContext context,
        Func<CancellationToken, Task<IStepResult>> next,
        CancellationToken cancellationToken)
    {
        // BEFORE step
        logger.LogInformation("Step {StepName} starting", step.Name);
        var sw = Stopwatch.StartNew();
        
        try
        {
            // Execute next middleware (or step)
            var result = await next(cancellationToken);
            
            // AFTER step (success)
            sw.Stop();
            logger.LogInformation(
                "Step {StepName} completed in {Duration}ms, success: {Success}",
                step.Name, sw.ElapsedMilliseconds, !result.HasError);
            
            return result;
        }
        catch (Exception ex)
        {
            // AFTER step (exception)
            sw.Stop();
            logger.LogError(ex, 
                "Step {StepName} failed after {Duration}ms", 
                step.Name, sw.ElapsedMilliseconds);
            throw;
        }
    }
}
```

## Example: ContextBroadcastMiddleware

From PipelineVisualizer - emits context snapshots after each step. `ContextSnapshotEvent` is a custom event; its definition
and a complete version of this middleware are in [Custom Middleware Example](../examples/custom-middleware.md), and how to
define and send events of your own in [Custom Events](../extensibility/custom-events.md). Excerpt: the helpers
`SerializeStepResults` and `SerializeMetadata` are in the sample (`Samples/PipelineVisualizer/Middleware/ContextBroadcastMiddleware.cs`):

<!-- snippet: skip excerpt of a sample class: ContextSnapshotEvent and the helpers SerializeStepResults / SerializeMetadata live in the sample -->
```csharp
public sealed class ContextBroadcastMiddleware(
    ILogger<ContextBroadcastMiddleware> logger) : IPipelineMiddleware
{
    public async Task<IStepResult> InvokeAsync(
        IStep step,
        IStepResult input,
        PipelineContext context,
        Func<CancellationToken, Task<IStepResult>> next,
        CancellationToken cancellationToken)
    {
        var result = await next(cancellationToken);
        
        try
        {
            var snapshot = new ContextSnapshotEvent
            {
                StepName = step.Name,
                CorrelationId = context.CorrelationId,
                CurrentPath = context.CurrentStepPath,
                StepResults = SerializeStepResults(context),
                Metadata = SerializeMetadata(context)
            };
            
            await context.SendEventAsync(snapshot, cancellationToken);
        }
        catch (Exception ex)
        {
            // Never fail the pipeline due to snapshot errors
            logger.LogWarning(ex, "Failed to emit snapshot");
        }
        
        return result;
    }
}
```

## Best Practices

1. **Call `next()`** - Always invoke the next middleware
2. **Use try/finally** - Ensure cleanup runs
3. **Don't swallow exceptions** - Unless intentional
4. **Keep stateless** - A single instance is shared by every pipeline execution, including
   concurrent ones and parallel branches
5. **Order matters** - Registered middlewares run before the internal ones, in registration order

## See Also

- [Custom Middlewares](../extensibility/custom-middlewares.md)
- [Custom Middleware Example](../examples/custom-middleware.md)
- [Custom Events](../extensibility/custom-events.md)
- [Hooks and Validators](hooks-and-validators.md)
- [Event System](event-system.md) and [OpenTelemetry](opentelemetry.md)
- [Resilience](resilience.md)
