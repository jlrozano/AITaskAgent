# Custom Events

<!-- snippet-context: common
IEventChannel eventChannel = null!;
PipelineContext context = null!;
CancellationToken cancellationToken = default;
string correlationId = "";
string Name = "MyStep";
var order = new { Id = "A-1", Total = 10m };
-->

## Overview

Custom events extend the observability stream with information of your own: progress inside a long step, a domain
fact ("order approved"), a snapshot for a debugging UI. They travel through the same `IEventChannel` as the framework's
events, are logged by it, and reach the same subscribers (SSE streams, WebSockets, handlers).

Use a custom event when the information does not belong to the start or the end of a step. To add data to the
framework's own `step.started` / `step.completed` events instead, enrich them (hooks or overrides; see
[Event System - Enriching events](../guides/event-system.md#enriching-events)).

## Recipe: create and emit a new event

### 1. Define the type

Derive a record from `ProgressEventBase` and give it a unique `EventType`:

<!-- snippet: name order-event -->
```csharp
using AITaskAgent.Observability;
using AITaskAgent.Observability.Events;

public sealed record OrderApprovedEvent : ProgressEventBase
{
    public override string EventType => "order.approved";

    public required string OrderId { get; init; }
    public decimal Total { get; init; }
}
```

- Use dot notation (`domain.action`) and do not reuse a value of `AITaskAgentConstants.EventTypes` (`step.started`,
  `tool.completed`...): consumers dispatch on `EventType`.
- `SchemaVersion` defaults to `"1.0"`; raise it when the payload changes, so consumers can cope.
- Keep the payload small and serializable; send identifiers, not large objects.

### 2. Send it with the context's correlation id

Send it through `PipelineContext.SendEventAsync`, copying `CorrelationId` and `StepName` from where you are:

<!-- snippet: with common order-event -->
```csharp
await context.SendEventAsync(new OrderApprovedEvent
{
    StepName = Name,                        // in a step; args.Step.Name in a hook, step.Name in a middleware
    CorrelationId = context.CorrelationId,  // required for per-execution subscribers
    OrderId = order.Id,
    Total = order.Total,
}, cancellationToken);
```

`CorrelationId` is what routes the event: `EventChannel` delivers it to the subscribers whose `correlationId` equals the
event's and to the global ones (`correlationId: null`). `SendEventAsync` does **not** fill it in, so an event sent
without it is skipped by every subscriber filtered by execution, which is what a per-request SSE endpoint uses.
`SendEventAsync` never throws: without a channel it returns `false`, and delivery errors are swallowed.

### 3. Subscribe and filter

Handlers receive every event as `IProgressEvent`; filter by type. Pass the execution's correlation id to receive only
that execution:

<!-- snippet: with common order-event -->
```csharp
using IDisposable subscription = eventChannel.Subscribe((evt, ct) =>
{
    if (evt is OrderApprovedEvent approved)
    {
        Console.WriteLine($"Order {approved.OrderId} approved ({approved.Total})");
    }

    return Task.CompletedTask;
}, correlationId: context.CorrelationId);
```

Or hand the subscribers to the run itself (`IPipeline.ExecuteAsync(..., subscribers: [...])`), which creates a channel for
that run alone when no context is passed; see [Event System - Per-execution subscribers](../guides/event-system.md#per-execution-subscribers).

### 4. Serialize it to the front end

For SSE or WebSockets use the reader form and serialize the event object; `JsonConvert.SerializeObject(object)` writes
the runtime type, so your properties and `EventType` are included:

<!-- snippet: with common -->
<!-- snippet: context
using Newtonsoft.Json;
HttpResponse Response = null!;
-->
```csharp
Response.ContentType = "text/event-stream";

await using IEventSubscription subscription =
    eventChannel.CreateSubscription(capacity: 500, correlationId: correlationId);

await foreach (IProgressEvent evt in subscription.Reader.ReadAllAsync(cancellationToken))
{
    string json = JsonConvert.SerializeObject(evt);
    await Response.WriteAsync($"event: {evt.EventType}\ndata: {json}\n\n", cancellationToken);
    await Response.Body.FlushAsync(cancellationToken);
}
```

The front end then switches on `EventType` (or the SSE `event:` name). The `PipelineVisualizer` sample wraps every
event in `{ type, eventType, stepName, correlationId, timestamp, data }` before writing it
(`Samples/PipelineVisualizer/Services/SseEventBroadcaster.cs`).

## Base Class Reference

<!-- snippet: signatures -->
```csharp
public abstract record ProgressEventBase : IProgressEvent
{
    public string StepName { get; init; } = string.Empty;
    public abstract string EventType { get; }
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
    public string? CorrelationId { get; init; }
    public bool SuppressFromUser { get; init; }
    public string SchemaVersion { get; init; } = "1.0";

    // The span current when the event was created ([JsonIgnore] for Newtonsoft and System.Text.Json: never serialized)
    public ActivityContext? TraceContext { get; init; } = Activity.Current?.Context;

    public virtual void WriteLog(ILogger logger, LogLevel level);   // common fields only
}
```

(Abridged reference of `AITaskAgent.Observability.Events.ProgressEventBase`; the body of `WriteLog` is left out.)

`SuppressFromUser = true` means the event is logged but never routed to subscribers: use it for diagnostics you do not
want surfacing in a UI.

### Custom log line (optional)

`EventChannel` logs every event by calling `evt.WriteLog(logger, level)`, unless its log level is
`LogLevel.None`. The default writes only the common fields, using
`IProgressEvent.CommonLogFormat` (`"{EventType} from {StepName} | CorrelationId: {CorrelationId}"`).
Override it to add your own fields; the channel still decides whether and at which level:

```csharp
public sealed record DataProcessedEvent : ProgressEventBase
{
    public override string EventType => "data.processed";
    public required int RecordsProcessed { get; init; }

    public override void WriteLog(ILogger logger, LogLevel level) =>
        logger.Log(level,
            IProgressEvent.CommonLogFormat + " | Records: {RecordsProcessed}",
            EventType, StepName, CorrelationId, RecordsProcessed);
}
```

An event that implements `IProgressEvent` directly instead of deriving from `ProgressEventBase` gets
the same common-fields line from the interface's default implementation.

## Emitting Events from Steps

<!-- snippet: name data-step -->
```csharp
using AITaskAgent.Core.Models;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Core.Steps;
using AITaskAgent.Observability.Events;
using System.Diagnostics;

public sealed record DataRecord(string Category);

public sealed record DataProcessedEvent : ProgressEventBase
{
    public override string EventType => "data.processed";
    public required int RecordsProcessed { get; init; }
    public required TimeSpan ProcessingTime { get; init; }
    public Dictionary<string, int>? CategoryCounts { get; init; }
}

public sealed class DataProcessingStep() : TypedStep<StepResult<List<DataRecord>>, StepResult<int>>("DataProcessing")
{
    protected override async Task<StepResult<int>> ExecuteAsync(
        StepResult<List<DataRecord>> input,
        PipelineContext context,
        int attempt,
        StepResult<int>? lastStepResult,
        CancellationToken cancellationToken)
    {
        List<DataRecord> records = input.Value ?? [];
        Stopwatch sw = Stopwatch.StartNew();
        await ProcessAsync(records, cancellationToken);
        sw.Stop();

        await context.SendEventAsync(new DataProcessedEvent
        {
            StepName = Name,
            CorrelationId = context.CorrelationId,
            RecordsProcessed = records.Count,
            ProcessingTime = sw.Elapsed,
            CategoryCounts = records.GroupBy(r => r.Category).ToDictionary(g => g.Key, g => g.Count()),
        }, cancellationToken);

        return new StepResult<int>(this, records.Count);
    }

    private static Task ProcessAsync(List<DataRecord> records, CancellationToken cancellationToken) => Task.CompletedTask;
}
```

## Emitting Events from Hooks

A hook can send events too, without subclassing the step. `args.Context` is the run's context:

<!-- snippet: with order-event -->
<!-- snippet: context
StepBase step = null!;
-->
```csharp
step.Hooks = new StepHooks
{
    OnFinalize = args => args.Context.SendEventAsync(new OrderApprovedEvent
    {
        StepName = args.Step.Name,
        CorrelationId = args.Context.CorrelationId,
        OrderId = args.Context.Metadata.GetValueOrDefault("orderId")?.ToString() ?? "",
    }, args.CancellationToken),
};
```

`SendEventAsync` returns `Task<bool>`, which is assignable to the slot's `Func<FinalizeArgs, Task>`. See
[Hooks and Validators](../guides/hooks-and-validators.md) for the slots and when each runs.

## Emitting Events from Middlewares

A registered middleware sees every step of every pipeline (see [Middlewares](../guides/middlewares.md)):

```csharp
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Models;
using AITaskAgent.Observability.Events;

public sealed record AuditEvent : ProgressEventBase
{
    public override string EventType => "audit.step";
    public required string Action { get; init; }
    public string? User { get; init; }
}

public sealed class AuditMiddleware : IPipelineMiddleware
{
    public async Task<IStepResult> InvokeAsync(
        IStep step,
        IStepResult input,
        PipelineContext context,
        Func<CancellationToken, Task<IStepResult>> next,
        CancellationToken cancellationToken)
    {
        string? user = context.Metadata.GetValueOrDefault("userId")?.ToString();

        await context.SendEventAsync(new AuditEvent
        {
            StepName = step.Name,
            CorrelationId = context.CorrelationId,
            Action = "started",
            User = user,
        }, cancellationToken);

        IStepResult result = await next(cancellationToken);

        await context.SendEventAsync(new AuditEvent
        {
            StepName = step.Name,
            CorrelationId = context.CorrelationId,
            Action = result.HasError ? "failed" : "completed",
            User = user,
        }, cancellationToken);

        return result;
    }
}
```

Another complete example, `ContextSnapshotEvent` sent by a middleware after each step, is in
[Custom Middleware Example](../examples/custom-middleware.md).

## Subscribing to Custom Events

There is no generic `Subscribe<TEvent>`. The handler receives every event as `IProgressEvent` and filters by type; an
optional `correlationId` narrows the subscription to one pipeline execution.

<!-- snippet: with data-step -->
<!-- snippet: context
IServiceProvider services = null!;
AnalyticsClient analytics = null!;

class AnalyticsClient
{
    public Task TrackAsync(string name, object data) => Task.CompletedTask;
}
-->
```csharp
var eventChannel = services.GetRequiredService<IEventChannel>();

using var subscription = eventChannel.Subscribe(async (evt, ct) =>
{
    if (evt is not DataProcessedEvent e) return;

    Console.WriteLine($"Processed {e.RecordsProcessed} records in {e.ProcessingTime.TotalMilliseconds} ms");

    // Forward to an external system of your own
    await analytics.TrackAsync("data_processed", new
    {
        records = e.RecordsProcessed,
        duration_ms = e.ProcessingTime.TotalMilliseconds,
        correlation_id = e.CorrelationId
    });
});
```

`Subscribe` returns an `IDisposable`. Each subscription has its own bounded channel (1000 items by default,
drop-oldest), so a slow handler never blocks the pipeline: it loses the oldest events instead. Disposing it removes the
subscription and lets the background loop deliver what was already buffered; only `EventChannel.DisposeAsync` waits for
that. The handler gets `CancellationToken.None`, and an exception it throws is logged and ignored.

### Per-execution subscribers

`IPipeline.ExecuteAsync` also accepts a `subscribers` argument. When no `context` is passed, those handlers get an
`EventChannel` created for that run alone, which is the cleanest way to isolate concurrent executions:

<!-- snippet: context
IPipeline pipeline = null!;
IReadOnlyList<IStep> steps = [];
string input = "";
-->
```csharp
await pipeline.ExecuteAsync(
    name: "MyPipeline",
    steps: steps,
    input: input,
    subscribers: [(evt, ct) => { Console.WriteLine(evt.EventType); return Task.CompletedTask; }]);
```

## Event for Streaming Updates

<!-- snippet: with common -->
<!-- snippet: context
List<string> items = [];
Task ProcessItemAsync(string item, CancellationToken ct) => Task.CompletedTask;
-->
```csharp
public sealed record ProgressUpdateEvent : ProgressEventBase
{
    public override string EventType => "progress.update";

    public required int Current { get; init; }
    public required int Total { get; init; }
    public string? Message { get; init; }

    public double PercentComplete => Total > 0 ? (double)Current / Total * 100 : 0;
}

// In the step
for (int i = 0; i < items.Count; i++)
{
    await ProcessItemAsync(items[i], cancellationToken);

    if (i % 10 == 0)  // every 10 items
    {
        await context.SendEventAsync(new ProgressUpdateEvent
        {
            StepName = Name,
            CorrelationId = context.CorrelationId,
            Current = i + 1,
            Total = items.Count,
            Message = $"Processing item {i + 1}"
        }, cancellationToken);
    }
}
```

The framework also has a generic `StepProgressEvent` (`Message`, `CurrentProgress`, `TotalProgress`, with an
`EventType` set by the sender), which is what `FileTools` and the `progress(...)` function of `ScriptStep` send.

## Display text

`StepStartedEvent`, `StepCompletedEvent`, `ToolStartedEvent` and `ToolCompletedEvent` have a `string? Display` property: the text a step or tool
wants shown to a person for that moment. It is null unless a template was declared (or an enricher set it), and the other event types have no `Display`.

- **Where the template comes from.** `StepBase.DisplayStart` / `DisplayEnd` for steps, `LlmTool.DisplayStart` / `DisplayEnd` for tools, YAML
  `display: { start: ..., end: ... }`, or the host's `IDisplayTextProvider` (by name, for what it cannot subclass). The template the step or tool
  declares wins over the provider's.
- **Rendering.** `DisplayTextRenderer` renders it with the step's input, the context and the event's data. A text longer than 500 characters is
  cut and ends with an ellipsis, and a template that uses a file include is rejected (a warning is logged and the event goes without text).
- **Enriching.** `ObservabilityMiddleware` and `LlmTool` render the text only when `Display` is still null after the `Enrich*Event` hook (and the
  event is not `SuppressFromUser`), so an
  enricher that sets `Display` keeps its text and nothing is rendered over it. `RetryMiddleware` also sets it on the `StepStartedEvent` it emits
  for each retry.

The full model of the template is in [Event system](../guides/event-system.md#display-text) and the template syntax examples in
`AITaskAgent.Core/Support/Template/TemplateEngineExamples.md`.

## Best Practices

1. **Unique `EventType`**: dot notation (`domain.action`), never a framework value.
2. **Always set `CorrelationId`** from `context.CorrelationId`: it routes the event to per-execution subscribers.
3. **Keep events small**: send identifiers and figures, not large payloads; subscribers buffer them.
4. **Handle nulls** in subscribers: optional properties may be missing, and handler exceptions are only logged.
5. **Keep sending cheap**: `SendEventAsync` never waits for a subscriber, but the event is logged on the step's thread before it
   is written into the in-memory buffers, and building the payload (serializing a snapshot, for example) runs there too.

## See Also

- [Event System](../guides/event-system.md)
- [Hooks and Validators](../guides/hooks-and-validators.md)
- [Middlewares](../guides/middlewares.md) and [Custom Middlewares](custom-middlewares.md)
- [Custom Middleware Example](../examples/custom-middleware.md)
- [OpenTelemetry](../guides/opentelemetry.md#bridging-events-to-traces) - bridging events to traces
