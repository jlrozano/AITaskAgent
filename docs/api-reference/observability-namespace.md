# Observability Namespace

`AITaskAgent.Observability.*`

> Assemblies: the contracts (`IEventChannel`, `IProgressEvent`, `IEventSubscription`, `StepStatus`) and the base events live in
> `AITaskAgent.Abstractions`; `EventChannel` and the obsolete tracers (see [Deprecated types](#deprecated-types)) in `AITaskAgent.Core`; the six LLM events (`LlmRequestEvent`, `LlmResponseEvent`,
> `ToolStartedEvent`, `ToolCompletedEvent`, `TagStartedEvent`, `TagCompletedEvent`) in `AITaskAgent.Extensions.Llm`. The namespace is the
> same everywhere.

## EventChannel

Default implementation of `IEventChannel`. Subscriptions are routed by **`CorrelationId`**: a
subscription created with a correlation id only receives events from that pipeline execution, while
`null` (the default) makes it global.

<!-- snippet: signatures -->
```csharp
public sealed class EventChannel : IEventChannel, IAsyncDisposable
{
    public EventChannel(
        LogLevel eventLogLevel = LogLevel.Information,
        ILogger<EventChannel>? logger = null);

    // Explicit options: log level and per-subscriber capacity (a copy is taken; capacity < 1 throws)
    public EventChannel(EventChannelOptions options, ILogger<EventChannel>? logger = null);

    public Task SendAsync<TEvent>(TEvent progressEvent, CancellationToken cancellationToken = default)
        where TEvent : IProgressEvent;

    public IDisposable Subscribe(
        Func<IProgressEvent, CancellationToken, Task> handler,
        string? correlationId = null);

    public IEventSubscription CreateSubscription(int capacity = 100, string? correlationId = null);
}
```

The old generic `Subscribe<TEvent>(Func<TEvent, Task>)` and the capacity-only
`Subscribe(int capacity)` are gone. Two forms remain:

<!-- snippet: context
IEventChannel eventChannel = null!;
PipelineContext context = null!;
CancellationToken cancellationToken = default;
-->
```csharp
// 1. Callback form — the handler runs on a background loop fed by a bounded channel.
using var subscription = eventChannel.Subscribe(async (evt, ct) =>
{
    if (evt is LlmResponseEvent llm && llm.FinishReason == FinishReason.Streaming)
    {
        Console.Write(llm.Content);
    }
});

// 2. Reader form — for SSE/WebSocket, exposes the ChannelReader directly.
await using var reader = eventChannel.CreateSubscription(capacity: 500, correlationId: context.CorrelationId);
await foreach (var evt in reader.Reader.ReadAllAsync(cancellationToken))
{
    // ...
}
```

Handlers always receive `IProgressEvent`; filter by type yourself. A handler runs on a background loop, receives
`CancellationToken.None`, and an exception it throws is logged and ignored. Events are routed by `CorrelationId`, which
`PipelineContext.SendEventAsync` does not fill in: an event of your own must carry `context.CorrelationId` or subscribers
filtered by execution skip it. Events with
`SuppressFromUser = true` are never delivered to subscribers, but they still go through automatic
logging: before routing, the channel calls `evt.WriteLog(logger, eventLogLevel)` for every event,
unless the level is `LogLevel.None`, in which case nothing is logged.

<!-- snippet: signatures -->
```csharp
public interface IEventSubscription : IAsyncDisposable
{
    ChannelReader<IProgressEvent> Reader { get; }
}
```

The automatic logging level is the `eventLogLevel` constructor argument (default
`LogLevel.Information`); the DI registration passes `AITaskAgentOptions.Observability.EventLogLevel`
(default `LogLevel.Debug`). `EventChannelOptions` (`EventLogLevel`, default `None`;
`ChannelCapacity`, default 1000) is public and is what the second constructor takes. The first constructor
builds its own options from `eventLogLevel`, so its per-subscriber buffer of `Subscribe` is the default, 1000. The DI
registration (`AddAITaskAgentCore`) and the channel `PipelineContextFactory` creates when `subscribers` are passed use the second constructor with
`AITaskAgentOptions.Observability.EventChannelCapacity` (default 1000), so that setting sets the buffer.

**Source:** [EventChannel.cs](../../AITaskAgent.Core/Observability/EventChannel.cs). Guide: [Event System](../guides/event-system.md).

---

## Base Classes

### ProgressEventBase

Base record for all events, implementing `IProgressEvent`.

<!-- snippet: signatures -->
```csharp
public abstract record ProgressEventBase : IProgressEvent
{
    public string StepName { get; init; } = string.Empty;
    public abstract string EventType { get; }
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
    public string? CorrelationId { get; init; }
    public bool SuppressFromUser { get; init; }   // controls UI visibility
    public string SchemaVersion { get; init; } = "1.0";

    // The span current when the event was created; not serialized.
    [JsonIgnore] public ActivityContext? TraceContext { get; init; } = Activity.Current?.Context;

    // Override to log the fields specific to an event type.
    public virtual void WriteLog(ILogger logger, LogLevel level);
}
```

`StepName` is not `required`; it defaults to an empty string. `SchemaVersion` is new and exists so
event payloads can evolve without breaking consumers.

`WriteLog` is how `EventChannel` logs an event: the channel decides whether and at which level, the
event decides which of its fields appear. The base implementation writes only the common fields
with the template `IProgressEvent.CommonLogFormat`
(`"{EventType} from {StepName} | CorrelationId: {CorrelationId}"`), the same thing the default
interface implementation of `IProgressEvent.WriteLog` does for events that do not derive from this
record (such as `StepProgressEvent`). Override it in a derived event to log its own payload;
`LlmRequestEvent` and `LlmResponseEvent` do, and so do the agent events of `AITaskAgent.Extensions.Agents`
(through `AgentEventBase`, `CoordinatorEventBase` and `CoordinatorQuestionEventBase`).

---

## Event Types

### Pipeline Events

#### PipelineStartedEvent

<!-- snippet: signatures -->
```csharp
public sealed record PipelineStartedEvent : ProgressEventBase
{
    public override string EventType => "pipeline.started";
    public required string PipelineName { get; init; }
    public int TotalSteps { get; init; }
}
```

#### PipelineCompletedEvent

<!-- snippet: signatures -->
```csharp
public sealed record PipelineCompletedEvent : ProgressEventBase
{
    public override string EventType => "pipeline.completed";
    public required string PipelineName { get; init; }
    public bool Success { get; init; }
    public TimeSpan Duration { get; init; }
    public string? ErrorMessage { get; init; }
}
```

#### PipelineSuspendedEvent / PipelineResumingEvent / PipelineResumedEvent

<!-- snippet: signatures -->
```csharp
public sealed record PipelineSuspendedEvent : ProgressEventBase
{
    public override string EventType => "pipeline.suspended";
    public required string TargetStepPath { get; init; }
    public bool IsBranchSuspension { get; init; }
    public string? BranchName { get; init; }
}

public sealed record PipelineResumingEvent : ProgressEventBase
{
    public const string EventTypeName = "pipeline.resuming";
    public override string EventType => EventTypeName;
    public string? StepPath { get; init; }
    public string? TargetStepPath { get; init; }
}

public sealed record PipelineResumedEvent : ProgressEventBase
{
    public const string EventTypeName = "pipeline.resumed";
    public override string EventType => EventTypeName;
    public string? StepPath { get; init; }
    public string? TargetStepPath { get; init; }
}
```

`PipelineSuspendedEvent` is emitted by the pipeline when a step returns a result with
`SuspendInfo` set (or when the run pauses between two steps on a pending `SuspensionRequest`).

On a resumed run (the context holds a suspension) the pipeline emits `PipelineResumingEvent` right
after `PipelineStartedEvent`, before any step runs, and `PipelineResumedEvent` when it hands the
answer over:

- **Run suspended at a step:** when the fast-forward reaches that step and gives it the input,
  right before it runs again. The step may still reject the answer and suspend again (a new
  `PipelineSuspendedEvent`).
- **Run paused between two steps:** when the answer matches the paused request's schema. When it
  does not match, the run suspends again and no `PipelineResumedEvent` is emitted.

In both events `StepPath` is the path of the step where the run was suspended (after which it
paused, for a pause) and `StepName` is that step's name. `TargetStepPath` is the step that takes
the input — the suspended step — and is `null` for a pause, where whichever step runs next reads
the answer through `PipelineSuspension.TryGetResponse`. See
[Human in the loop](../guides/human-in-the-loop.md) for the flow itself.

---

### Step Events

#### StepStartedEvent

<!-- snippet: signatures -->
```csharp
public sealed record StepStartedEvent : ProgressEventBase
{
    public override string EventType => "step.started";
    public string? StepPath { get; init; }
    public int AttemptNumber { get; init; } = 1;
    public Dictionary<string, object>? AdditionalData { get; init; }
    public string? Display { get; init; }
}
```

`Display` is the text rendered from the step's `DisplayStart` template (or from an `IDisplayTextProvider`);
null without a template. See [Display text](../guides/event-system.md#display-text).

`RetryMiddleware` emits one of these per retry (attempts 2 and up) because it calls the step
directly rather than going through `ObservabilityMiddleware` again.

#### StepCompletedEvent

<!-- snippet: signatures -->
```csharp
public sealed record StepCompletedEvent : ProgressEventBase, IStepCompletedEvent
{
    public override string EventType => "step.completed";
    public string? StepPath { get; init; }
    public bool Success { get; init; }
    public TimeSpan Duration { get; init; }
    public string? ErrorMessage { get; init; }
    public Dictionary<string, object?> AdditionalData { get; init; } = [];
    public IStepResult? StepResult { get; init; }
    public string? Display { get; init; }
}

public interface IStepCompletedEvent : IProgressEvent
{
    Dictionary<string, object?> AdditionalData => [];
    TimeSpan Duration { get; init; }
    string? ErrorMessage { get; init; }
    IStepResult? StepResult { get; init; }
}
```

#### StepProgressEvent

Implements `IProgressEvent` directly rather than deriving from `ProgressEventBase`, so `EventType`
is a settable `required` property.

<!-- snippet: signatures -->
```csharp
public sealed record StepProgressEvent : IProgressEvent
{
    public required string StepName { get; init; }
    public required string EventType { get; init; }
    public required string Message { get; init; }
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
    public string? CorrelationId { get; init; }
    public string SchemaVersion { get; init; } = "1.0";
    public bool SuppressFromUser { get; init; }
    [JsonIgnore] public ActivityContext? TraceContext { get; init; } = Activity.Current?.Context;
    public int? CurrentProgress { get; init; }
    public int? TotalProgress { get; init; }
    public Dictionary<string, object?>? Metadata { get; init; }
}
```

#### StepRoutingEvent

<!-- snippet: signatures -->
```csharp
public sealed record StepRoutingEvent : ProgressEventBase
{
    public override string EventType => "step.routing";
    public required string SelectedRoute { get; init; }
    public required string RoutingReason { get; init; }
}
```

#### StepValidationEvent

<!-- snippet: signatures -->
```csharp
public sealed record StepValidationEvent : ProgressEventBase
{
    public override string EventType => "step.validation";
    public bool IsValid { get; init; }
    public string? StepPath { get; init; }
    public string? ValidationError { get; init; }
    public string ValidationType { get; init; } = "structural";   // or "semantic"
    public int AttemptNumber { get; init; } = 1;
}
```

The error property is `ValidationError` and the attempt counter is `AttemptNumber`.
`ValidationType` values come from `AITaskAgentConstants.ValidationTypes`.

#### StepTimeoutEvent

<!-- snippet: signatures -->
```csharp
public sealed record StepTimeoutEvent : ProgressEventBase
{
    public override string EventType => "step.timeout";
    public string? StepPath { get; init; }
    public TimeSpan ConfiguredTimeout { get; init; }
}
```

---

### Branch and Loop Events

#### BranchStartedEvent / BranchCompletedEvent

Emitted by `ParallelStep` around each branch, on the branch's cloned context.

<!-- snippet: signatures -->
```csharp
public sealed record BranchStartedEvent : ProgressEventBase
{
    public const string EventTypeName = "branch.started";
    public override string EventType => EventTypeName;
    public string? StepPath { get; init; }
    public string BranchName { get; init; } = string.Empty;
    public string BranchId { get; init; } = string.Empty;
}

public sealed record BranchCompletedEvent : ProgressEventBase
{
    public const string EventTypeName = "branch.completed";
    public override string EventType => EventTypeName;
    public string? StepPath { get; init; }
    public string BranchName { get; init; } = string.Empty;
    public string BranchId { get; init; } = string.Empty;
    public bool Success { get; init; }
    public TimeSpan Duration { get; init; }
    public string? ErrorMessage { get; init; }
}
```

#### LoopExhaustedEvent

Emitted when a `LoopStep` reaches `MaxIterations` without a `BreakStepResult`.

<!-- snippet: signatures -->
```csharp
public sealed record LoopExhaustedEvent : ProgressEventBase
{
    public override string EventType => "loop.exhausted";
    public string LoopName { get; init; } = string.Empty;
    public int IterationsCompleted { get; init; }
    public int MaxIterations { get; init; }
}
```

---

### LLM Events

#### LlmRequestEvent

Emitted by `BaseLlmStep` on the first attempt of an invocation (again after a switch to a fallback, which restarts at
attempt 1), once it has built the request and before calling the model. Retries within a round do not emit it, and neither
does the resumption of a suspended turn.

<!-- snippet: signatures -->
```csharp
public sealed record LlmRequestEvent : ProgressEventBase
{
    public const int MaxTextChars = 16384;
    public override string EventType => "llm.request";
    public string? SystemPrompt { get; init; }
    public string? UserMessage { get; init; }
    public string? Model { get; init; }
    public IReadOnlyList<string> Tools { get; init; } = [];   // names of the tools offered
    public int HistoryMessages { get; init; }                 // messages in the conversation, the user message included
    public bool Truncated { get; init; }

    public static string? Clip(string? text, ref bool truncated);   // cuts to MaxTextChars
    public override void WriteLog(ILogger logger, LogLevel level);  // common fields + Model, text sizes and tool count; never the prompts
}
```

It carries the real prompts, each cut to `MaxTextChars` characters (`Truncated` says so); a consumer decides whether to
forward them.

#### LlmResponseEvent

<!-- snippet: signatures -->
```csharp
public sealed record LlmResponseEvent : ProgressEventBase
{
    public override string EventType => "llm.response";
    public string? StepPath { get; init; }
    public required string Content { get; init; }
    public FinishReason FinishReason { get; init; } = FinishReason.Streaming;
    public int ChoiceIndex { get; init; }
    public string? RawFinishReason { get; init; }
    public bool IsThinking { get; init; }
    public int TokensUsed { get; init; }
    public int? PromptTokens { get; init; }
    public int? CompletionTokens { get; init; }
    public int? CachedPromptTokens { get; init; }
    public decimal? CostUsd { get; init; }
    public string? Model { get; init; }
    public string? Provider { get; init; }
    public List<ToolCall>? ToolCalls { get; init; }

    // A streaming chunk (or level Trace): a trace line with IsThinking, FinishReason, Content and TokensUsed.
    // The final event: a line at the level with FinishReason, the content's length and TokensUsed, not the content.
    public override void WriteLog(ILogger logger, LogLevel level);
}
```

`FinishReason.Streaming` marks an incremental chunk; `IsThinking` marks reasoning traces, and
`ChoiceIndex` identifies the candidate when the model returns several. `PromptTokens`,
`CompletionTokens`, `CachedPromptTokens` and `CostUsd` are only set on the final event of the
primary choice (so summing them over a run counts each call once) and are `null` when the service
reports no split, no cache figure or, for a service that reports no cost of its own, the model has no price in
`LlmProvider.Models`.

---

### Tool Events

#### ToolStartedEvent

<!-- snippet: signatures -->
```csharp
public sealed record ToolStartedEvent : ProgressEventBase
{
    public override string EventType => "tool.started";
    public string? StepPath { get; init; }
    public required string ToolName { get; init; }
    public Dictionary<string, object>? AdditionalData { get; init; }
    public string? Display { get; init; }
}
```

#### ToolCompletedEvent

<!-- snippet: signatures -->
```csharp
public sealed record ToolCompletedEvent : ProgressEventBase
{
    public override string EventType => "tool.completed";
    public string? StepPath { get; init; }
    public required string ToolName { get; init; }
    public bool Success { get; init; }
    public TimeSpan Duration { get; init; }
    public string? ErrorMessage { get; init; }
    public Dictionary<string, object>? AdditionalData { get; init; }
    public string? Display { get; init; }
}
```

#### Display text

`StepStartedEvent`, `StepCompletedEvent`, `ToolStartedEvent` and `ToolCompletedEvent` carry `string? Display`: a short text rendered from a
template, null when there is none or the template fails (a failure is logged as a warning and the event goes without it).

<!-- snippet: signatures -->
```csharp
namespace AITaskAgent.Observability;   // AITaskAgent.Abstractions

public enum DisplayKind  { Step, Tool }
public enum DisplayPhase { Start, End }

public interface IDisplayable                     // implemented by StepBase and LlmTool
{
    string? DisplayStart { get; }
    string? DisplayEnd { get; }
}

// Optional host service, registered in DI: supplies the template by name for steps/tools that declare none of their own
public interface IDisplayTextProvider
{
    string? GetTemplate(DisplayKind kind, string name, DisplayPhase phase);
}
```

A template declared by the step or tool (`DisplayStart` / `DisplayEnd`) wins over the one from `IDisplayTextProvider`. The provider is asked, once
per start and end event, only when there is no declared template. `DisplayTextRenderer` (`AITaskAgent.Core`, static) renders the template (`StepStart`, `StepEnd`, `ToolStart`, `ToolEnd`); a text
longer than `DisplayTextRenderer.MaxLength` (500) is cut with an ellipsis, and file includes are refused. Template models, YAML `display:` and
examples are in [Display text](../guides/event-system.md#display-text).

**Source:** [IDisplayTextProvider.cs](../../AITaskAgent.Abstractions/Observability/IDisplayTextProvider.cs),
[DisplayTextRenderer.cs](../../AITaskAgent.Core/Support/Template/DisplayTextRenderer.cs)

---

### Artifact Generation Events (Tags)

> [!NOTE]
> Unlike standard Tools (`ITool`), Tag Handlers (`ITagHandler`) represent side-effects the model
> triggers by writing an in-text tag (e.g. `<write_file>`) instead of a tool call. The framework
> scans each response for tags with `StreamingTagParser` (the first candidate only, when there are
> several) - streamed or not, content or reasoning channel - and calls `OnCompleteTagAsync` exactly once per closed tag, with its complete body. A
> tag never creates a new turn in the conversation history and is "fire-and-forget" from the
> Agent's cognitive perspective. These events provide observability for those side-effects.

### System Prompt Injection

When a step has `BaseLlmStep.TagHandlers` configured, the Framework automatically enriches the
System Prompt with an `## IN-TEXT ACTION TAGS (NOT TOOLS)` section, listing the available tags and
appending each handler's `GetInstructions()` under `### TAG REFERENCE`. This ensures the model uses
the correct syntax without manual user prompting.

**Injected Instruction Example** (excerpt - see `WriteFileTagHandler.GetInstructions()` in
`FileTools/Streaming/WriteFileTagHandler.cs` for the full text of one handler):
```markdown
## IN-TEXT ACTION TAGS (NOT TOOLS)
Besides your tools you have these action tags: <write_file>.
A tag is executed by TYPING it literally in your reply text, exactly as documented below. It is not a function:
none of these names exists in your tools list, so a tool_call with one of them always fails and wastes a turn.

**How the user sees it:** the text between the opening and closing tag is hidden and replaced by a one-line
reference (e.g. `[write_file: demo.py (1.2 KB) — Prime numbers script]`). So, right after the closing tag, always
add one or two sentences saying what you did - never end your reply on the closing tag.

### TAG REFERENCE
### Tag: write_file
...
```

#### TagStartedEvent

<!-- snippet: signatures -->
```csharp
public sealed record TagStartedEvent : ProgressEventBase
{
    public override string EventType => "tag.started";
    /// <summary>
    /// Name of the artifact being generated (e.g., "write_file", "svg_diagram").
    /// </summary>
    public required string TagName { get; init; }
    public Dictionary<string, string>? Attributes { get; init; }
    public Dictionary<string, object>? AdditionalData { get; init; }
}
```

#### TagCompletedEvent

<!-- snippet: signatures -->
```csharp
public sealed record TagCompletedEvent : ProgressEventBase
{
    public override string EventType => "tag.completed";
    public required string TagName { get; init; }
    public bool Success { get; init; } = true;
    public TimeSpan Duration { get; init; }
    public string? ErrorMessage { get; init; }
    public Dictionary<string, object>? AdditionalData { get; init; }
}
```

`TagHandlerBase` sets `StepName` to the name of the LLM step whose response carried the tag, as the tool events do (a handler
called outside a step's scanner gets `context.CurrentStepPath`, the enclosing path), and lets a handler add its own data to
this event by overriding `protected virtual TagCompletedEvent EnrichCompletedEvent(TagCompletedEvent baseEvent,
Dictionary<string, string> attributes, string content, string? placeholder)` (`placeholder` is null when the action
failed). `WriteFileTagHandler` uses it to report the written file.

---

## Internal Middlewares

Always present, in this order, after any user-registered middleware:

| Middleware | Purpose |
|------------|---------|
| `ObservabilityMiddleware` | Traces, metrics, `step.started` / `step.completed` |
| `TimeoutMiddleware` | Step timeout enforcement, emits `step.timeout` |
| `RetryMiddleware` | Retry loop with structural and semantic validation |

`RetryMiddleware` is **terminal**: it calls `step.ExecuteAsync` directly instead of `next()`, so its
retry loop runs inside the single `next()` call made by the middlewares above it. That is why it
emits its own `StepStartedEvent` for attempts after the first, and why those retry events are not enriched.

`ObservabilityMiddleware` calls the step's `IEnrichable` methods once per step: the "before" ones before the first attempt, the "after"
ones when the retry loop has ended, with the final result. In `StepBase` they run the
override, the attached `Enrichable` and the `enrich*` hooks. See [Middlewares](../guides/middlewares.md),
[Event System - Enriching events](../guides/event-system.md#enriching-events) and
[Hooks and Validators](../guides/hooks-and-validators.md).

---

## Event Type Constants

`AITaskAgent.Core.AITaskAgentConstants.EventTypes` centralises the well-known strings:
`pipeline.started`, `pipeline.completed`, `pipeline.suspended`, `step.started`, `step.completed`,
`step.validation`, `step.routing`, `tool.started`, `tool.completed`, `llm.request`, `llm.response`, `tag.started`,
`tag.completed`, `loop.exhausted`.

`branch.started`, `branch.completed`, `pipeline.resuming`, `pipeline.resumed` and `step.timeout` are declared on
their own event records (as `EventTypeName` where applicable).

---

## Telemetry Tags

<!-- snippet: signatures -->
```csharp
namespace AITaskAgent.Core;   // assembly AITaskAgent.Abstractions

public static partial class AITaskAgentConstants
{
public static class TelemetryTags
{
    public const string PipelineName      = "pipeline.name";
    public const string StepName          = "step.name";
    public const string StepType          = "step.type";
    public const string StepDurationMs    = "step.duration_ms";
    public const string StepSuccess       = "step.success";
    public const string CorrelationId     = "correlation.id";
    public const string Attempt           = "step.attempt";
    public const string MaxRetries        = "step.max_retries";
    public const string LlmModel          = "llm.model";
    public const string LlmProvider       = "llm.provider";
    public const string TokensUsed        = "llm.tokens_used";
    public const string ToolName          = "tool.name";
    public const string ToolCount         = "tool.count";
    public const string PipelineStepCount = "pipeline.step_count";
    public const string PipelineTimeoutMs = "pipeline.timeout_ms";
    public const string ErrorType         = "error.type";
    public const string SkillName         = "skill.name";
    public const string AgentName         = "agent.name";
    public const string AgentProcessId    = "agent.process_id";
    public const string ConversationId    = "conversation.id";
    public const string LinkType          = "link.type";
    public const string EventType         = "event.type";
    public const string EventSchemaVersion = "event.schema_version";

    public const string ActivitySourceName    = "AITaskAgent";
    public const string ActivitySourceVersion = "1.0.0";
    public const string EventsActivitySourceName = "AITaskAgent.Events";
    public const string MeterName             = "AITaskAgent.Pipeline";
    public const string MeterVersion          = "1.0.0";
}
}
```

Note `correlation.id`, not `correlation_id`.

The spans are created on `Telemetry.Source` (`AITaskAgent.Core.Base.Telemetry`) through `Telemetry.StartActivity`, which
returns null while `Telemetry.TracingEnabled` is false (the opt-in event bridge creates its own spans on a separate source,
`AITaskAgent.Events`). The metric instruments live in an `internal` class; hosts add
their own `Meter`. See [OpenTelemetry](../guides/opentelemetry.md).

**Source:** [AITaskAgentConstants.TelemetryTags.cs](../../AITaskAgent.Abstractions/Constants/AITaskAgentConstants.TelemetryTags.cs)

---

## Deprecated types

`IStepTracer`, `NullStepTracer`, `ConsoleStepTracer` and `StepTraceEvent` (namespace `AITaskAgent.Observability`, assembly
`AITaskAgent.Core`) are marked `[Obsolete]`: the framework never calls them. Use `IEventChannel` events or the
`ActivitySource` traces instead. `EventEnrichmentResult<TEvent>` is public but nothing in the framework uses it.

## See Also

- [Event System](../guides/event-system.md)
- [Custom Events](../extensibility/custom-events.md)
- [Hooks and Validators](../guides/hooks-and-validators.md)
- [OpenTelemetry](../guides/opentelemetry.md)
