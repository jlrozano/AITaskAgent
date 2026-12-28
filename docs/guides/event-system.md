# Event System

## Overview

AITaskAgent includes a real-time event system for observability. Events flow through
`IEventChannel` to subscribers, and are **routed by `CorrelationId`** so concurrent pipeline
executions never bleed into each other.

![One singleton channel filters events by correlation id into per-subscriber bounded buffers](../assets/images/event-correlation-routing.png)

<!-- Source: docs/assets/diagrams/event-correlation-routing.excalidraw -->

A subscriber with a `correlationId` sees only that execution; one with `null` is global and sees
every event. That is what makes a single channel safe for a server running many pipelines at once.

## Architecture

### IProgressEvent

Base interface for all events:

```csharp
using System.Diagnostics;   // ActivityContext

public interface IProgressEvent
{
    const string CommonLogFormat = "{EventType} from {StepName} | CorrelationId: {CorrelationId}";

    string StepName { get; }          // Emitting step (for TagStartedEvent and TagCompletedEvent, the LLM step whose response carried the tag)
    string EventType { get; }         // e.g., "step.completed"
    DateTimeOffset Timestamp { get; }
    string? CorrelationId { get; }
    bool SuppressFromUser { get; }    // true = logging/debugging only
    string SchemaVersion { get; }     // "1.0" — schema evolution marker

    // The span current when the event was created (never serialized); null by default
    ActivityContext? TraceContext => null;

    // Default implementation: logs the common fields only
    void WriteLog(ILogger logger, LogLevel level) =>
        logger.Log(level, CommonLogFormat, EventType, StepName, CorrelationId);
}
```

`ProgressEventBase` is the abstract record every framework event derives from; it supplies all of
the above except `EventType` (its `TraceContext` captures `Activity.Current` when the event is created), and redeclares
`WriteLog` as `virtual` so an event can log its own fields (`LlmResponseEvent` overrides it to add its size and tokens, and
its `Content` at `Trace`).

### Automatic logging

`EventChannel.SendAsync` logs every event — including those with `SuppressFromUser = true` —
by calling `evt.WriteLog(logger, EventLogLevel)`, and only when `EventLogLevel != LogLevel.None`.
The channel knows nothing about concrete event types; each event decides what it writes.
`EventChannelOptions.EventLogLevel` defaults to `None`, but the singleton registered by
`AddAITaskAgent` takes its level from `AITaskAgent:Observability:EventLogLevel`
(`ObservabilityOptions`, default `Debug`). The `new EventChannel()` constructor used outside DI
defaults to `Information`.

The default line carries the common fields only:

```
step.started from ChatAgent | CorrelationId: abc-123
```

`LlmResponseEvent` overrides `WriteLog` to add its own fields:

```
llm.response from ChatAgent | CorrelationId: abc-123 | FinishReason: Stop | ContentChars: 512 | Tokens: 840
```

Only a few events override `WriteLog`; every other event writes the common line, so its own fields (a step's `Duration` and
`Success`, a tool's `parameters` and `result`, the usage and cost of a call) are **not** in the log:

| Event | Fields in the log line |
|-------|------------------------|
| `StepStartedEvent`, `StepCompletedEvent`, `StepValidationEvent`, `StepTimeoutEvent`, `StepRoutingEvent`, `StepProgressEvent`, `BranchStartedEvent`, `BranchCompletedEvent`, `LoopExhaustedEvent`, `Pipeline*Event`, `ToolStartedEvent`, `ToolCompletedEvent`, `TagStartedEvent`, `TagCompletedEvent` | Common: type, step name, correlation id |
| `LlmRequestEvent` | Common, plus `Model`, the sizes of the system prompt and the user message in characters (not their text), and the number of tools |
| `LlmResponseEvent` | Common, plus `FinishReason`, the size of the content and `Tokens`. The text (with `IsThinking`) is written only at `Trace`: every streamed chunk is a `Trace` line whatever `EventLogLevel` says (unless it is `None`), and so is the final response when the level is `Trace` |
| Agent events (`AgentStartedEvent`, `AgentCompletedEvent`, `AgentQuestionEvent`...; `AgentEventBase`) | Common, plus the process id and the agent name |
| `CoordinatorQuestionEvent`, `CoordinatorAnsweredEvent`, `CoordinatorQuestionTimedOutEvent` | Common, plus the question id |
| The other coordinator events (`CommandStartedEvent`, `CommandCompletedEvent`, `SkillActivatedEvent`, `AgentCreatedEvent`...; `CoordinatorEventBase`) | Common |

(The `override void WriteLog` exists only in `LlmRequestEvent.cs`, `LlmResponseEvent.cs` and `AgentEvents.cs`; every other
event inherits the default of `ProgressEventBase`, or of `IProgressEvent` for `StepProgressEvent`.)

Because of that, raising `EventLogLevel` to get events into a log backend gives no durations and little usage: those are on
the framework's [spans](opentelemetry.md#who-opens-each-span). To get the fields of the events into OpenTelemetry, use the
[event bridge](opentelemetry.md#bridging-events-to-traces), which turns events into spans (the streamed chunks of `llm.response` make no span of their own; with `IncludeContent` their text is glued onto the span of the final response as `llm.content`).

Set the level in `appsettings.json`; `None` turns the logging off while subscribers keep receiving events:

```json
{
  "AITaskAgent": {
    "Observability": {
      "EventLogLevel": "Debug"
    }
  }
}
```

The lines are written with `ILogger<EventChannel>`, so their category (Serilog's `SourceContext`) is
`AITaskAgent.Observability.EventChannel`. That lets you route them separately, for example with Serilog:

```json
{
  "Serilog": {
    "MinimumLevel": {
      "Default": "Information",
      "Override": {
        "AITaskAgent.Observability.EventChannel": "Debug"
      }
    }
  }
}
```

Because `CorrelationId` is a named property of the message template, a structured sink stores it as a property. With
logging on, filtering by that category and correlation id replays what a user saw during one execution (with
`LlmResponseEvent` the content is logged too). The query depends on your sink; for a SQL sink that maps both
properties to columns it looks like:

```sql
SELECT * FROM Logs
WHERE SourceContext = 'AITaskAgent.Observability.EventChannel'
  AND CorrelationId = 'abc-123'
ORDER BY Timestamp
```

### Events, logs, traces and metrics

| Mechanism | Purpose | Audience |
|-----------|---------|----------|
| `IEventChannel` | Real-time progress, replay through the event log | End users, audit |
| `ILogger` | Debugging; one line per event with the common fields | Developers |
| OpenTelemetry traces | Latency and call structure | Operations |
| Event spans (`EventTelemetryBridge`, opt-in) | The fields of the events (usage, cost, tool results) inside the trace | Operations |
| Metrics | Aggregates and dashboards | Operations, business |

Traces and metrics are covered in [OpenTelemetry](opentelemetry.md).

### IEventChannel

```csharp
public interface IEventChannel
{
    Task SendAsync<TEvent>(TEvent progressEvent, CancellationToken cancellationToken = default)
        where TEvent : IProgressEvent;

    IDisposable Subscribe(
        Func<IProgressEvent, CancellationToken, Task> handler,
        string? correlationId = null);

    IEventSubscription CreateSubscription(
        int capacity = 100,
        string? correlationId = null);
}
```

> [!IMPORTANT]
> The old `Subscribe(int capacity)` overload and the generic `Subscribe<TEvent>(...)` form no
> longer exist. There is one handler-based `Subscribe` and one reader-based `CreateSubscription`.

### Correlation-based routing

`SendAsync` delivers an event to:

- every subscriber whose `correlationId` equals the event's `CorrelationId`, and
- every **global** subscriber (`correlationId` left null), whatever the event's correlation id.

An event with `SuppressFromUser = true` is logged but reaches no subscriber.

This is what makes a single singleton channel safe for a server handling many concurrent
executions: a request handler subscribes with its own correlation id and sees only its own events.

### Sending events

<!-- snippet: context
PipelineContext context = null!;
CancellationToken cancellationToken = default;
sealed record MyEvent : ProgressEventBase
{
    public override string EventType => "my.event";
}
-->
```csharp
await context.SendEventAsync(new MyEvent
{
    StepName = "MyStep",
    CorrelationId = context.CorrelationId,
    // ... custom properties
}, cancellationToken);
```

`PipelineContext.SendEventAsync` is a no-op returning `false` when the context has no channel, and
swallows delivery exceptions so event problems can never fail a pipeline.

> [!IMPORTANT]
> Always copy `context.CorrelationId` into the events you send. `SendEventAsync` does not fill it in, and a
> subscriber filtered by correlation id skips every event whose `CorrelationId` differs from its own, `null`
> included. An event without it reaches only global subscribers, so it never shows up in a per-request SSE stream.

---

## Subscribing

### Handler-based

<!-- snippet: context
IServiceProvider provider = null!;
PipelineContext context = null!;
-->
```csharp
using AITaskAgent.LLM.Constants;          // FinishReason
using AITaskAgent.Observability;          // IEventChannel, IProgressEvent
using AITaskAgent.Observability.Events;   // StepCompletedEvent, LlmResponseEvent
using Microsoft.Extensions.DependencyInjection;

var eventChannel = provider.GetRequiredService<IEventChannel>();

using IDisposable subscription = eventChannel.Subscribe(async (evt, ct) =>
{
    switch (evt)
    {
        case StepCompletedEvent step:
            Console.WriteLine($"Step {step.StepName}: {(step.Success ? "OK" : "FAILED")} " +
                              $"in {step.Duration.TotalMilliseconds}ms");
            break;

        case LlmResponseEvent llm when llm.FinishReason == FinishReason.Streaming:
            Console.Write(llm.Content);        // streaming chunk
            break;

        case LlmResponseEvent llm:
            Console.WriteLine($"\n[{llm.TokensUsed} tokens]");
            break;
    }
}, correlationId: context.CorrelationId);
```

Events are written non-blocking into an internal bounded channel and the handler runs on a
background loop, one event at a time. The handler always receives `CancellationToken.None`; an exception it throws is
logged (`Error executing subscription handler for event ...`) and the loop goes on with the next event.

Disposing the subscription removes it and completes its buffer: no new events are accepted, and the background loop
finishes delivering what was already buffered. `Dispose` does not wait for that; `EventChannel.DisposeAsync` does
(it completes every subscription and awaits all the background loops), which is how late events such as
`step.completed` and `pipeline.completed` are guaranteed to reach a handler before the channel goes away.

### Reader-based (`await foreach`, SSE, WebSockets)

<!-- snippet: context
IEventChannel eventChannel = null!;
PipelineContext context = null!;
CancellationToken cancellationToken = default;
HttpResponse response = null!;
-->
```csharp
using AITaskAgent.Observability;
using Newtonsoft.Json;

await using IEventSubscription subscription =
    eventChannel.CreateSubscription(capacity: 500, correlationId: context.CorrelationId);

await foreach (IProgressEvent evt in subscription.Reader.ReadAllAsync(cancellationToken))
{
    // A projection: some events carry live objects (StepCompletedEvent.StepResult reaches the step
    // and its configuration), which must not be serialized to a client as they are.
    var data = JsonConvert.SerializeObject(new { evt.EventType, evt.StepName, evt.CorrelationId, evt.Timestamp });
    await response.WriteAsync($"data: {data}\n\n");
}
```

`IEventSubscription` is `IAsyncDisposable` and exposes `ChannelReader<IProgressEvent> Reader`. The
channel is bounded with `BoundedChannelFullMode.DropOldest`: once a slow consumer fills
`capacity`, each new event evicts the **oldest** buffered one (with a warning log) rather than
blocking the pipeline. The warning is logged once per episode (further drops are logged at debug level until the
buffer drains to half its capacity). Handler-based `Subscribe` uses the same mode with a capacity of
`EventChannelOptions.ChannelCapacity` (1000 by default; `AITaskAgent:Observability:EventChannelCapacity` for the
channel registered in DI).

> [!NOTE]
> Several writers at once are supported: the branches of a `ParallelStep` share the channel and send concurrently.
> The only way a subscriber loses an event is `DropOldest`, when its consumer falls behind and its buffer is full
> (logged as a warning).

### Per-execution subscribers

`IPipeline.ExecuteAsync` accepts a `subscribers` argument. When no `context` is passed, the
pipeline then creates a **local** `EventChannel` for that run (with an explicit `context` the
argument is ignored and a warning is logged), activates the handlers at start and completes them when execution
finishes, giving full isolation between concurrent runs:

<!-- snippet: context
IPipeline pipeline = null!;
IReadOnlyList<IStep> steps = null!;
string input = "";
-->
```csharp
var result = await pipeline.ExecuteAsync(
    name: "MyPipeline",
    steps: steps,
    input: input,
    subscribers: [async (evt, ct) => Console.WriteLine(evt.EventType)]);
```

`PipelineContextFactory.Create(subscribers)` (or `LlmPipelineContextFactory.Create(conversation, subscribers)` for a context
around an existing conversation) does the same when you build the context yourself.

---

## Event Catalog

| Event | EventType | Emitted By | Description |
|-------|-----------|------------|-------------|
| `PipelineStartedEvent` | `pipeline.started` | Pipeline | Pipeline execution begins |
| `PipelineCompletedEvent` | `pipeline.completed` | Pipeline | Pipeline execution ends |
| `PipelineSuspendedEvent` | `pipeline.suspended` | `Pipeline` | Execution suspended awaiting external input |
| `PipelineResumingEvent` | `pipeline.resuming` | `Pipeline` | A resumed run starts (right after `PipelineStartedEvent`) |
| `PipelineResumedEvent` | `pipeline.resumed` | `Pipeline` | The answer is handed over: the suspended step gets its input, or a pause accepts it (not emitted when a pause rejects it) |
| `StepStartedEvent` | `step.started` | `ObservabilityMiddleware` (first attempt), `RetryMiddleware` (retries) | Before each attempt, except the first one after a provider fallback |
| `StepCompletedEvent` | `step.completed` | `ObservabilityMiddleware` | After step execution |
| `StepRoutingEvent` | `step.routing` | `SwitchStep<T>` (and `RouterStep`, which derives from it) | Route selection; `DeclarativeSwitchStep` (YAML `switch`) emits it too, through the `SwitchStep<T>` it runs |
| `StepValidationEvent` | `step.validation` | `RetryMiddleware` | Structural or semantic validation result |
| `StepTimeoutEvent` | `step.timeout` | `TimeoutMiddleware` | Step exceeded its timeout |
| `BranchStartedEvent` | `branch.started` | `ParallelStep` | A parallel branch starts |
| `BranchCompletedEvent` | `branch.completed` | `ParallelStep` | A parallel branch finishes |
| `LoopExhaustedEvent` | `loop.exhausted` | `LoopStep` | `MaxIterations` reached without a break |
| `LlmRequestEvent` | `llm.request` | `BaseLlmStep` | What the step sends to the model (rendered system prompt and user message, model, tools), once per round (the first attempt of the step, and again after a provider fallback); not on retries, tool iterations or a turn resumed after a suspension |
| `LlmResponseEvent` | `llm.response` | `BaseLlmStep` | LLM response (streaming chunk or final) |
| `ToolStartedEvent` | `tool.started` | `LlmTool`, `McpToolWrapper` | Tool execution begins |
| `ToolCompletedEvent` | `tool.completed` | `LlmTool`, `McpToolWrapper` | Tool execution ends |
| `TagStartedEvent` | `tag.started` | `StreamingTagParser` | An action tag's opening tag was recognised (its body may still be arriving) |
| `TagCompletedEvent` | `tag.completed` | `TagHandlerBase` / `StreamingTagParser` | The tag's handler finished (`Success`), or the tag was never closed (`Success = false`) |

Most string literals are available as constants on `AITaskAgentConstants.EventTypes`; the
exceptions are `branch.started` / `branch.completed` (`BranchStartedEvent.EventTypeName` /
`BranchCompletedEvent.EventTypeName`), `pipeline.resuming` / `pipeline.resumed`
(`PipelineResumingEvent.EventTypeName` / `PipelineResumedEvent.EventTypeName`) and `step.timeout` (a literal
inside `StepTimeoutEvent`).

The agents package adds its own events (namespace `AITaskAgent.Agents.Events`: `agent.*`, `coordinator.*`, `command.*`,
`skill.activated`), each with an `EventTypeName` constant; they are not in this table.

The table gives you the emitter. What it cannot show is *when* each one fires and how they nest,
which is what a progress UI actually has to model:

![Each event placed at its scope: run, step, or inside one step](../assets/images/event-lifecycle-map.png)

<!-- Source: docs/assets/diagrams/event-lifecycle-map.excalidraw -->

Two consequences are worth stating outright, because they break the obvious implementation:
`StepStartedEvent` arrives **more than once** for the same step (one per attempt, from two
different middlewares; the first attempt after a provider fallback sends none), while `StepCompletedEvent` arrives **once** — so pairing them one-to-one
will leak. And a run that suspends still ends with `PipelineCompletedEvent`, but with `Success = false` and `ErrorMessage = "Suspended awaiting input"`.

A step served from the cache (a resumed run replaying finished steps) sends no event of its own; it only shows up in
the debug log.

`StepProgressEvent` is a separate case: it implements `IProgressEvent` directly (not
`ProgressEventBase`) and its `EventType` is a required property set by the sender, so there is no
fixed `step.progress` value. The core pipeline never sends it. Three senders do: a C# step through
`StepCall.Progress` / `ProgressAsync` and a script step through `progress(...)` (both with `EventType = "progress"` by
default, a `Message` and optional `CurrentProgress` / `TotalProgress`), and the `FileTools` tools through
`BaseFileTool.NotifyProgressAsync`, with `EventType = "ToolProgress"` and a `Message`.

### StepPath

Several events carry a `StepPath` in addition to `StepName`: `StepStartedEvent`,
`StepCompletedEvent`, `StepValidationEvent`, `StepTimeoutEvent`,
`BranchStartedEvent`, `BranchCompletedEvent`, `PipelineResumingEvent`, `PipelineResumedEvent`, `ToolStartedEvent`,
`ToolCompletedEvent`, `LlmResponseEvent` (null when the sender did not set it), and the events of the agents package.
`PipelineSuspendedEvent` has no `StepPath`: it carries `TargetStepPath`, `IsBranchSuspension` and
`BranchName`.
The path mirrors `PipelineContext.CurrentStepPath` (`"MyLoop/Iter_2/Inner"`) and is what
lets a UI place an event inside a nested or parallel execution tree.

### Event Details

#### StepCompletedEvent
<!-- snippet: signatures -->
```csharp
public sealed record StepCompletedEvent : ProgressEventBase, IStepCompletedEvent
{
    public string? StepPath { get; init; }
    public bool Success { get; init; }
    public TimeSpan Duration { get; init; }
    public string? ErrorMessage { get; init; }
    public Dictionary<string, object?> AdditionalData { get; init; } = [];
    public IStepResult? StepResult { get; init; }
    public string? Display { get; init; }   // see "Display text" below
}
```

#### LlmResponseEvent
<!-- snippet: signatures -->
```csharp
public sealed record LlmResponseEvent : ProgressEventBase
{
    public string? StepPath { get; init; }
    public required string Content { get; init; }
    public FinishReason FinishReason { get; init; } = FinishReason.Streaming;
    public int ChoiceIndex { get; init; }
    public string? RawFinishReason { get; init; }
    public bool IsThinking { get; init; }     // reasoning/thought chunk
    public int TokensUsed { get; init; }
    // Set only on the final event of the primary choice; null when not reported/priced
    public int? PromptTokens { get; init; }
    public int? CompletionTokens { get; init; }
    public int? CachedPromptTokens { get; init; }
    public decimal? CostUsd { get; init; }
    public string? Model { get; init; }
    public string? Provider { get; init; }
    public List<ToolCall>? ToolCalls { get; init; }

    // Overrides the default log line to add FinishReason, the content size and TokensUsed
    // (chunks, and everything at Trace, are Trace lines with IsThinking and Content instead)
    public override void WriteLog(ILogger logger, LogLevel level) { ... }
}
```

#### ToolCompletedEvent
<!-- snippet: signatures -->
```csharp
public sealed record ToolCompletedEvent : ProgressEventBase
{
    public string? StepPath { get; init; }
    public required string ToolName { get; init; }
    public bool Success { get; init; }
    public TimeSpan Duration { get; init; }
    public string? ErrorMessage { get; init; }
    public Dictionary<string, object>? AdditionalData { get; init; }
    public string? Display { get; init; }   // see "Display text" below
}
```

#### Branch events
<!-- snippet: signatures -->
```csharp
public sealed record BranchStartedEvent : ProgressEventBase
{
    public string? StepPath { get; init; }
    public string BranchName { get; init; } = string.Empty;
    public string BranchId { get; init; } = string.Empty;   // unique per branch execution
}
```

`BranchCompletedEvent` adds `Success`, `Duration` and `ErrorMessage`.

#### LoopExhaustedEvent
<!-- snippet: signatures -->
```csharp
public sealed record LoopExhaustedEvent : ProgressEventBase
{
    public string LoopName { get; init; } = string.Empty;
    public int IterationsCompleted { get; init; }
    public int MaxIterations { get; init; }
}
```

Emitted only when a `LoopStep` runs out of iterations without a `BreakStep` — that is, the loop
never converged. Treat it as a warning signal, not routine telemetry.

#### StepTimeoutEvent
<!-- snippet: signatures -->
```csharp
public sealed record StepTimeoutEvent : ProgressEventBase
{
    public string? StepPath { get; init; }
    public TimeSpan ConfiguredTimeout { get; init; }
}
```

> `pipeline.suspended` belongs to the human-in-the-loop flow, documented in
> [Human in the Loop](human-in-the-loop.md).

---

## Display text

`StepStartedEvent`, `StepCompletedEvent`, `ToolStartedEvent` and `ToolCompletedEvent` have a
`string? Display` property: the text that the step or tool **wants shown** to a person for that moment
(for example "Querying sales for Acme" and "42 rows read"). It is null unless a template was declared;
nothing changes for steps and tools that declare none. The other event types have no `Display`.

### Declaring the templates

| Where | How |
|-------|-----|
| A step (anything that derives from `StepBase`) | properties `DisplayStart` and `DisplayEnd`, settable per instance and `virtual` |
| A tool that derives from `LlmTool` (and `McpToolWrapper`) | properties `DisplayStart` and `DisplayEnd` |
| YAML, per step | `display: { start: "...", end: "..." }` (see [yaml-pipelines](yaml-pipelines.md)) |
| The host, by name | register an `IDisplayTextProvider` in DI; `GetTemplate(DisplayKind kind, string name, DisplayPhase phase)` returns the template of a step (`Step`, `IStep.Name`) or a tool (`Tool`, `ITool.Name`), or null. It is for what the host cannot subclass or declare, for example tools described in a JSON catalog |

The template declared by the step or tool wins over the provider's. A step added at run time through
`NextSteps` gets the same treatment, because the events come from the middlewares and from `LlmTool.ExecuteAsync`.

### Model of the template

Templates use the same engine as prompts and `when` (`{{ x.y }}`, pipes, `?? default`; see
`TemplateEngineExamples.md`) over the same `input` and `context`, so a path that works in a prompt works here.
Lookups ignore case.

| Event | Available |
|-------|-----------|
| Step start | `step` (`name`, `path`, `attempt`), `input` (the step input value, as in prompts), `context` (the `PipelineContext.Metadata`, keys lowercased), `data` (the event's `AdditionalData`) |
| Step end | the same without `step.attempt` (the event is emitted once, after the retries), plus `output` (the result value), `success`, `error`, `durationMs` |
| Tool start | `tool` (the name), `args` (the call arguments: a JSON object or array is parsed, anything else stays text), `context`, `data` |
| Tool end | the same plus `result` (parsed to JSON when it is an object or an array, otherwise text), `success`, `error`, `durationMs` |

`data` is the `AdditionalData` of the event **after** the step's or tool's own enrichment, so what an
enricher adds is visible. A step that fails with an exception renders its end text with `output` absent.
`RetryMiddleware` renders the start text of each retry with its own `step.attempt`.

### Examples

<!-- snippet: context
StepBase step = null!;
BaseLlmStep llmStep = null!;
LlmTool tool = null!;
-->
```csharp
// Deterministic step
step.DisplayStart = "Reading {{ input.fileName }} for {{ context.customer }}";
step.DisplayEnd   = "{{ output.rows }} rows read in {{ durationMs }} ms";

// LLM step: the same properties on BaseLlmStep and derived classes
llmStep.DisplayStart = "Analysing attempt {{ step.attempt }}";
llmStep.DisplayEnd   = "{{ success }}: {{ output.summary ?? no summary }}";

// Tool
tool.DisplayStart = "Querying {{ args.table }}";
tool.DisplayEnd   = "{{ tool }}: {{ result.rows }} rows";
```

<!-- snippet: context
IServiceCollection services = null!;
class MyCatalogProvider : IDisplayTextProvider
{
    public string? GetTemplate(DisplayKind kind, string name, DisplayPhase phase) => null;
}
-->
```csharp
// Host catalog: templates by name, no subclassing
services.AddSingleton<IDisplayTextProvider>(new MyCatalogProvider());
```

```yaml
- id: extract
  type: LlmStep
  userPrompt: "..."
  display:
    start: "Extracting data from {{ input.fileName }}"
    end: "{{ success }}"
```

### Guarantees and limits

- Rendering **never throws and never delays the step**: on any error (a provider that throws, a model that
  cannot be serialized) `Display` is null and a warning is logged under the category `AITaskAgent.Display`
  with the step or tool name and the exception *type*, never the values.
- With no template there is no cost: no model is built. With one, only the parts of the model whose name the
  template mentions (`input`, `output`, `args`, `result`, `context`, `data`) are serialized.
- The text is cut at 500 characters (`DisplayTextRenderer.MaxLength`) and the cut text ends with an ellipsis
  character. A template that renders empty gives null.
- File includes (`{{ include ... }}`, `@[path]`) are refused (null and a warning): a display text must not read files.
- An event with `SuppressFromUser = true` is not rendered.
- A hand-written `ITool` that does not extend `LlmTool` raises no events and therefore has no `Display`; it can
  call `DisplayTextRenderer.ToolStart` and `ToolEnd` itself.
- Not covered: pipeline and model-call events carry no `Display`; an `IStepCompletedEvent` that is not a
  `StepCompletedEvent` is not rendered.

## Enriching Events

The framework builds the `step.started` and `step.completed` events and the `Step.<name>` span itself. You can add
data to them in three ways, and you can send events of your own.

| Way | How | Use it when |
|-----|-----|-------------|
| **Hooks** | `StepHooks.EnrichActivityBefore`, `EnrichActivityAfter`, `EnrichStarted`, `EnrichCompleted` (C#, or YAML `hooks:` with C# or JavaScript) | You want to enrich a step you do not own, or configure it per pipeline |
| **Overrides** | Override the `Enrich*` methods of `StepBase` in your own step, or attach an `IEnrichable` to `StepBase.Enrichable` | The data is intrinsic to the step, or one enricher is shared by many steps |
| **Custom event types** | Derive from `ProgressEventBase` and send it with `context.SendEventAsync` | The information is not part of the start or the end of a step (progress, snapshots, domain events) |

### Order

`ObservabilityMiddleware` calls the four `IEnrichable` methods of the step. In `StepBase` each one runs, in this order:

1. your override, if the step overrides the method (it decides whether and when to call `base`);
2. `base`: the attached `Enrichable`, if any;
3. then the hook of the matching slot, which receives what `Enrichable` returned.

Across the step, the calls happen in this order:

1. `EnrichActivityBefore`, then `EnrichStartedEvent` (the `Display` text is rendered after it), then `step.started` is sent;
2. the attempts run, and `FinalizeAsync` / `onFinalize` run at the end of them;
3. `EnrichActivityAfter` (after `step.duration_ms` and `step.success` are set), then the metrics, then
   `EnrichCompletedEvent`, then `step.completed` is sent.

The complete lifecycle, with the other hooks, is in [Hooks and Validators](hooks-and-validators.md#lifecycle-where-each-hook-runs).

> [!WARNING]
> **Only the first attempt is enriched.** `RetryMiddleware` sends the `step.started` event of every retry itself, without
> calling `EnrichStartedEvent`, and `step.completed` is enriched once, after the last attempt. And when an exception
> escapes the retry loop, neither `EnrichActivityAfter` nor `EnrichCompletedEvent` is called: the failed
> `step.completed` event goes out without enrichment.

### Errors: hooks are forgiving, overrides are not

| Where the exception comes from | Effect |
|--------------------------------|--------|
| A hook (`Hooks.Enrich*`, C# or JavaScript) | Logged as a warning and ignored; the event before the hook is used |
| `Enrichable` or an override of `EnrichActivityBefore` / `EnrichStartedEvent` | Thrown outside the middleware's `try`: the step never runs, no `step.completed` is sent, and the pipeline turns the exception into an error result |
| `Enrichable` or an override of `EnrichActivityAfter` / `EnrichCompletedEvent` | Thrown inside the middleware's `try`: a step that succeeded is reported with a failed `step.completed` (the exception message as `ErrorMessage`), and the pipeline stops with an error result |

Keep overrides and enrichers free of exceptions, or prefer a hook when the enrichment may fail.

### The pattern: copy, `with`, `base`

Events are immutable records. Build a new event with `with`, copy `AdditionalData` before adding to it
(`StepStartedEvent.AdditionalData` may be null), and call `base` so the attached `Enrichable` and the hooks still run.
The first override below is the one `ExecStep` uses; the other two follow the same pattern (`_rowsRead` stands for a
value your step computed):

<!-- snippet: context
using System.Diagnostics;
abstract partial class RowsStep(string name) : StepBase(name, typeof(string), typeof(string))
{
    string Executable = "";
    int _rowsRead;
}
-->
<!-- snippet: in abstract partial class RowsStep : StepBase -->
```csharp
protected override StepStartedEvent EnrichStartedEvent(StepStartedEvent baseEvent, IStepResult input, PipelineContext context)
{
    Dictionary<string, object> data = new(baseEvent.AdditionalData ?? []) { ["executable"] = Executable };
    return base.EnrichStartedEvent(baseEvent with { AdditionalData = data }, input, context);
}

protected override IStepCompletedEvent EnrichCompletedEvent(IStepCompletedEvent baseEvent, IStepResult result, PipelineContext context)
{
    IStepCompletedEvent enriched = baseEvent is StepCompletedEvent completed
        ? completed with { AdditionalData = new(completed.AdditionalData) { ["rows"] = _rowsRead } }
        : baseEvent;
    return base.EnrichCompletedEvent(enriched, result, context);
}

protected override void EnrichActivityAfter(Activity? activity, IStepResult result, PipelineContext context)
{
    activity?.SetTag("app.rows", _rowsRead);
    base.EnrichActivityAfter(activity, result, context);
}
```

`EnrichActivityBefore` and `EnrichActivityAfter` are declared `protected internal` (outside the framework assembly you
override them as `protected override`); `EnrichStartedEvent` and `EnrichCompletedEvent` are `protected`. An override that does not call `base` silently disables `Enrichable` and the
hooks of that method.

### Option A: hooks

<!-- snippet: context
StepBase step = null!;
-->
```csharp
using AITaskAgent.Core.Hooks;
using AITaskAgent.Observability.Events;

step.Hooks = new StepHooks
{
    EnrichActivityBefore = args => args.Activity?.SetTag("app.tenant", args.Context.Metadata.GetValueOrDefault("tenant")),
    EnrichCompleted = args => args.BaseEvent is StepCompletedEvent completed
        ? completed with { AdditionalData = new(completed.AdditionalData) { ["tenant"] = args.Context.Metadata.GetValueOrDefault("tenant") } }
        : args.BaseEvent,
};
```

From YAML, name a registered C# hook or a JavaScript function. A JavaScript `enrich*` hook sees data, not objects: the
span's ids (read-only) with `displayName` and `tags` writable, or the event's fields (read-only) with `additionalData`
and `suppressFromUser` writable.

```yaml
- id: extract
  type: LlmStep
  hooks:
    enrichActivityBefore: js:telemetry.tagTenant
    enrichCompleted: js:telemetry.addLines
```

```javascript
exports.tagTenant = function (args) {
  var tags = args.tags;
  tags['app.tenant'] = args.vars.tenant || 'unknown';
  args.tags = tags;
};
exports.addLines = function (args) {
  var data = args.additionalData || {};
  data.lines = args.result && args.result.lines ? args.result.lines.length : 0;
  args.additionalData = data;
};
```

Registration, the other slots and the JavaScript rules are in [Hooks and Validators](hooks-and-validators.md).

### Option B: an enricher attached to the step

`IEnrichable` (namespace `AITaskAgent.Core.Abstractions`) has default no-op implementations for the two activity
methods; the two event methods must be implemented:

```csharp
using System.Diagnostics;   // Activity

public interface IEnrichable
{
    void EnrichActivityBefore(Activity? activity, IStepResult input, PipelineContext context) { }
    void EnrichActivityAfter(Activity? activity, IStepResult result, PipelineContext context) { }
    StepStartedEvent EnrichStartedEvent(StepStartedEvent baseEvent, IStepResult input, PipelineContext context);
    IStepCompletedEvent EnrichCompletedEvent(IStepCompletedEvent baseEvent, IStepResult result, PipelineContext context);
}
```

```csharp
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Abstractions;      // ILlmStepResult
using AITaskAgent.Observability.Events;
using System.Diagnostics;

// Attach it to any step that derives from StepBase: myStep.Enrichable = new LlmUsageEnricher();

public sealed class LlmUsageEnricher : IEnrichable
{
    public StepStartedEvent EnrichStartedEvent(StepStartedEvent baseEvent, IStepResult input, PipelineContext context)
        => baseEvent;

    public IStepCompletedEvent EnrichCompletedEvent(IStepCompletedEvent baseEvent, IStepResult result, PipelineContext context)
        => result is ILlmStepResult llm && baseEvent is StepCompletedEvent completed
            ? completed with
            {
                AdditionalData = new(completed.AdditionalData)
                {
                    ["tokensUsed"] = llm.TokensUsed,
                    ["model"] = llm.Model,
                    ["costUsd"] = llm.CostUsd,
                }
            }
            : baseEvent;

    public void EnrichActivityAfter(Activity? activity, IStepResult result, PipelineContext context)
    {
        if (result is ILlmStepResult llm)
        {
            activity?.SetTag("app.llm.cost_usd", llm.CostUsd);
        }
    }
}
```

`StepBase` implements `IEnrichable` itself and calls the attached `Enrichable` from its own `Enrich*` methods. A step
that does not derive from `StepBase` can implement `IEnrichable` directly: `ObservabilityMiddleware` calls it on any
`IStep`. `Enrichable` cannot be set from YAML (a live object cannot come from JSON); use hooks there.

### Option C: an event of your own

When the information belongs to neither the start nor the end of a step, send your own event. The four steps (define the
type, send it with the right `CorrelationId`, subscribe and filter, serialize to the front end) are in
[Custom Events](../extensibility/custom-events.md#recipe-create-and-emit-a-new-event).

### Enrichment elsewhere

- **LLM calls.** `BaseLlmStep` opens a child `LLM.Invoke` span (`ActivityKind.Client`) for every provider call and tags it
  with the model, the provider, the tool-loop iteration, the tokens, the cost and the finish reason (see
  [Trace Tags](opentelemetry.md#trace-tags)). There is no hook on that span; tag the step's span instead.
- **Tools.** `LlmTool` has its own four protected `Enrich*` methods, with `AdditionalData["parameters"]` and
  `["result"]` already filled in; see [Tools - Advanced Guide](tools-advanced.md#enrichment-hooks). Any other `ITool` also runs
  inside a `Tool.<name>` span (`Activity.Current`), but sends no events of its own accord; `McpToolWrapper` sends them and has
  no enrichment methods.
- **Tags.** `TagHandlerBase` has a protected virtual `EnrichCompletedEvent(TagCompletedEvent, attributes, content,
  placeholder)` to add handler data to `tag.completed` (`placeholder` is null when the action failed).

---

## Creating Custom Events

Derive from `ProgressEventBase` and override `EventType` (and `WriteLog`, if the automatic log
line should carry more than the common fields). This is the event the `PipelineVisualizer` sample sends after every
step:

```csharp
using AITaskAgent.Observability.Events;

public sealed record ContextSnapshotEvent : ProgressEventBase
{
    public override string EventType => "context.snapshot";
    public required Dictionary<string, object?> StepResults { get; init; }
    public required Dictionary<string, object?> Metadata { get; init; }
    public required string CurrentPath { get; init; }
}
```

See [Custom Events](../extensibility/custom-events.md) for the full walkthrough.

## See Also

- [Hooks and Validators](hooks-and-validators.md)
- [Custom Events](../extensibility/custom-events.md)
- [OpenTelemetry](opentelemetry.md)
- [Middlewares](middlewares.md)
- [Observability namespace](../api-reference/observability-namespace.md)
