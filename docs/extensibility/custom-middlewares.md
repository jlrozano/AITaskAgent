# Custom Middlewares

## Overview

Create middlewares to add cross-cutting concerns to pipeline execution.

## Implementing IPipelineMiddleware

<!-- snippet: name performance-middleware -->
```csharp
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Models;
using Microsoft.Extensions.Logging;
using System.Diagnostics;

public class PerformanceMiddleware(ILogger<PerformanceMiddleware> logger) : IPipelineMiddleware
{
    public async Task<IStepResult> InvokeAsync(
        IStep step,
        IStepResult input,
        PipelineContext context,
        Func<CancellationToken, Task<IStepResult>> next,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        
        try
        {
            // Execute the pipeline chain
            var result = await next(cancellationToken);
            
            sw.Stop();
            logger.LogInformation(
                "Step {Step} completed in {Ms}ms, success: {Success}",
                step.Name, sw.ElapsedMilliseconds, !result.HasError);
            
            return result;
        }
        catch (Exception ex)
        {
            sw.Stop();
            logger.LogError(ex, 
                "Step {Step} failed after {Ms}ms", 
                step.Name, sw.ElapsedMilliseconds);
            throw;
        }
    }
}
```

## Example: Metrics Middleware

The framework already records step metrics on the `AITaskAgent.Pipeline` meter. For metrics of your own, record them on a
`Meter` you create (and add it to OpenTelemetry with `AddMeter`; see
[OpenTelemetry - Adding your own metrics](../guides/opentelemetry.md#adding-your-own-metrics)):

<!-- snippet: name outcome-middleware -->
```csharp
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Models;
using System.Diagnostics;
using System.Diagnostics.Metrics;

public sealed class StepOutcomeMiddleware : IPipelineMiddleware
{
    private static readonly Meter Meter = new("MyApp.Pipelines", "1.0.0");
    private static readonly Counter<long> Outcomes = Meter.CreateCounter<long>("myapp.step.outcomes");
    private static readonly Histogram<double> Duration = Meter.CreateHistogram<double>("myapp.step.duration", unit: "ms");

    public async Task<IStepResult> InvokeAsync(
        IStep step,
        IStepResult input,
        PipelineContext context,
        Func<CancellationToken, Task<IStepResult>> next,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        string outcome = "exception";
        try
        {
            IStepResult result = await next(cancellationToken);
            outcome = result.HasError ? "error" : "success";
            return result;
        }
        finally
        {
            Outcomes.Add(1,
                new KeyValuePair<string, object?>("step.name", step.Name),
                new KeyValuePair<string, object?>("outcome", outcome));
            Duration.Record(sw.Elapsed.TotalMilliseconds, new KeyValuePair<string, object?>("step.name", step.Name));
        }
    }
}
```

The meter and its instruments are static: a middleware instance is shared by every pipeline execution.

## Example: Context Snapshot Middleware

From [PipelineVisualizer](../../Samples/PipelineVisualizer/Middleware/ContextBroadcastMiddleware.cs)
— emits context state after each step. `ContextSnapshotEvent` is a custom event (its definition is in
[Custom Middleware Example](../examples/custom-middleware.md)); always copy `context.CorrelationId` into it, or
per-execution subscribers never see it (see [Custom Events](custom-events.md)):

<!-- snippet: context
// The event is defined in the Custom Middleware Example.
public sealed record ContextSnapshotEvent : ProgressEventBase
{
    public override string EventType => "context.snapshot";

    public required string CurrentPath { get; init; }
    public required Dictionary<string, object?> StepResults { get; init; }
    public required Dictionary<string, object?> Metadata { get; init; }
}
-->
```csharp
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Models;
using Microsoft.Extensions.Logging;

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
            // Build snapshot
            var snapshot = new ContextSnapshotEvent
            {
                StepName = step.Name,
                CorrelationId = context.CorrelationId,
                CurrentPath = context.CurrentStepPath,
                StepResults = context.StepResults
                    .ToDictionary(k => k.Key, v => (object?)v.Value.Value),
                Metadata = context.Metadata
                    .ToDictionary(k => k.Key, v => v.Value)
            };
            
            await context.SendEventAsync(snapshot, cancellationToken);
        }
        catch (Exception ex)
        {
            // Never fail pipeline due to snapshot
            logger.LogWarning(ex, "Snapshot failed for {Step}", step.Name);
        }
        
        return result;
    }
}
```

## Registering Custom Middlewares

`ExecuteAsync` no longer takes a `userMiddlewares` argument. Middlewares are registered once on the
built service provider and apply to **every** pipeline execution in the process, in registration
order.

<!-- snippet: with performance-middleware outcome-middleware -->
<!-- snippet: context
IServiceCollection services = new ServiceCollection();
-->
```csharp
using AITaskAgent.Configuration;      // UseAITaskAgent
using AITaskAgent.Core.Execution;     // RegisterPipelineMiddleware(s), PipelineMiddlewareRegistry

var provider = services.BuildServiceProvider();
provider.UseAITaskAgent();

provider.RegisterPipelineMiddleware<PerformanceMiddleware>();
provider.RegisterPipelineMiddleware<StepOutcomeMiddleware>();

// or, by type:
provider.RegisterPipelineMiddlewares(typeof(PerformanceMiddleware), typeof(StepOutcomeMiddleware));
```

The middleware is resolved from DI when registered there, and otherwise constructed with
`ActivatorUtilities`, so constructor injection works either way. Registrations land in the static
`PipelineMiddlewareRegistry`; duplicate instances are ignored, and `PipelineMiddlewareRegistry.Clear()`
exists for tests.

## Middleware Order

```
[Your Middlewares] → Observability → Timeout → Retry → Step
```

Your middlewares see:
- Raw input before any processing
- Result after all internal middleware processing

Because `TimeoutMiddleware` wraps `RetryMiddleware`, the step timeout is global across all retry
attempts, not per attempt.

### RetryMiddleware is terminal

`RetryMiddleware` does **not** call `next()`. It calls `step.ExecuteAsync` directly, in a loop, and
runs structural and semantic validation between attempts. Two consequences:

1. Nothing can be chained after it — it is always the innermost middleware.
2. Its whole retry loop happens **inside** the single `next()` call made by the middlewares above
   it. A middleware wrapping `next` sees one invocation covering all attempts, not one per attempt.

Between attempts it waits `IStep.MillisecondsBetweenRetries` (100 ms by default),
and that wait counts against the step timeout.

A middleware also cannot see inside the step: to change what one step does at a fixed point (post-process its result,
adjust an LLM request, validate an attempt) use a hook or a validator on that step instead; see
[Hooks and Validators](../guides/hooks-and-validators.md).

If your middleware needs per-attempt visibility, subscribe to the `step.started` events instead:
`RetryMiddleware` emits one for every attempt after the first, with `AttemptNumber` set, precisely
because `ObservabilityMiddleware` cannot see them. A switch to a fallback engine restarts the count at 1, so the first
attempt on the fallback emits none.

<!-- snippet: context
IEventChannel eventChannel = null!;
ILogger logger = null!;
-->
```csharp
eventChannel.Subscribe(async (evt, ct) =>
{
    if (evt is StepStartedEvent started && started.AttemptNumber > 1)
    {
        logger.LogWarning("Retry {N} of {Step}", started.AttemptNumber, started.StepName);
    }
});
```

## Best Practices

1. **Always call `next()`** - Unless intentionally short-circuiting
2. **Use try/finally** - Ensure cleanup
3. **Keep stateless** - Middlewares are singletons shared across every step and every pipeline
4. **Don't swallow exceptions** - Unless intentional
5. **Handle cancellation** - `next` takes a `CancellationToken`; pass yours through so downstream
   middlewares can replace it (this is how `TimeoutMiddleware` imposes the step timeout)

## See Also

- [Middlewares](../guides/middlewares.md) - the built-in chain
- [Custom Events](custom-events.md)
- [Custom Middleware Example](../examples/custom-middleware.md)
- [Hooks and Validators](../guides/hooks-and-validators.md)
- [OpenTelemetry](../guides/opentelemetry.md)
