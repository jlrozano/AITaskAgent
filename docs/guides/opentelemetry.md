# OpenTelemetry Integration

<!-- snippet-context: host
WebApplicationBuilder builder = null!;
StepBase step = null!;
-->

## Overview

AITaskAgent has built-in OpenTelemetry support. The framework emits traces via `System.Diagnostics.Activity` which are automatically captured by OpenTelemetry.

## Built-in Telemetry

![Traces and metrics leave through the OpenTelemetry SDK by name; events leave as log lines and, with the bridge, as spans](../assets/images/telemetry-fanout.png)

<!-- Source: docs/assets/diagrams/telemetry-fanout.excalidraw -->

Traces and metrics reach the SDK by name, so adding the source and the meter is all the wiring
there is. Events take two other paths. Every event is written through `ILogger` (a log line with the common fields
only: type, step and correlation id, plus the few fields some events add), which an OpenTelemetry logging provider exports
as a log record. And the built-in [event bridge](#bridging-events-to-traces), off by default, turns events into spans with
their own fields. The whole event, as an object, goes only to the subscribers inside the process.

The framework already emits:

| Source | Name | What's Tracked |
|--------|------|----------------|
| `Telemetry.Source` (`ActivitySource`) | `AITaskAgent` (`AITaskAgentConstants.TelemetryTags.ActivitySourceName`), version `1.0.0` | Activities `Pipeline.<name>`, `Step.<name>`, `LLM.Invoke` (one per LLM call), `Tool.<name>` (one per tool call) and `Agent.<name>` (one per activation of an agent of the coordinator) |
| Framework `Meter` | `AITaskAgent.Pipeline` (`AITaskAgentConstants.TelemetryTags.MeterName`), version `1.0.0` | Counters and histograms for pipelines, steps, LLM calls, tokens, cost and tools |
| `EventTelemetryBridge` (opt-in) | `AITaskAgent.Events` (`AITaskAgentConstants.TelemetryTags.EventsActivitySourceName`), version `1.0.0` | One span `Event.<event type>` per event (see [Bridging events to traces](#bridging-events-to-traces)) |
| `EventChannel` | - | Real-time events to in-process subscribers, and one log line per event (see [Events as log records](#events-as-log-records)) |

The class that owns the meter (`Metrics`) is `internal`: you cannot record on the framework's instruments, only read
them. Your own instruments go on your own `Meter` (see [Adding your own metrics](#adding-your-own-metrics)).

### Who opens each span

The spans come from what **executes** something, not from the base class of what is executed, so an implementation of your own
is covered without writing telemetry:

| Span | Opened by | Covers |
|------|-----------|--------|
| `Pipeline.<name>` | `Pipeline` | The run |
| `Step.<name>` | `ObservabilityMiddleware` | Any `IStep`, once per step (not per attempt) |
| `LLM.Invoke` | `BaseLlmStep` | Each provider call, the final answer asked after a tool limit included (`llm.final_answer`) |
| `Tool.<name>` | `ToolInvoker` (the step's tool loop, and the MCP server of the Claude Code provider) | Any `ITool`: `LlmTool`, a direct implementation, MCP tools, the coordinator's tools. One per call, decorators included |
| `Agent.<name>` | The agent coordinator | An activation of an agent, from its launch (or the answer that wakes it) until it ends or asks. `Agent.principal` is a turn of the principal |

A skill has no span: it is instructions a step loads, not something that runs. The step's span gets a `skill.activated` span
event for each skill in use, and the call that loads one is a `Tool.<name>` span with `skill.name`.

A tool or an agent that ends by asking the user is not a failure: `Tool.ask_user` ends `Ok` with `tool.ended_turn`, and
`Agent.<name>` with `agent.outcome = waiting_user`. The answer starts a new `Agent.<name>` span in the **same trace**, even
though it arrives in another request of the host; that request, if it is traced, is linked. A flow restored in another process
continues in the trace of the run that restores it.

### The run as a graph

The parent of a span says who **launched** it, which makes a tree. What it **used** can come from several places, so it goes in
span links, and the two together make the run a directed acyclic graph: the turns of an agent are different nodes, one per
activation, and a link always points to something that started earlier. Each link says why it is there in `link.type`:

| `link.type` | On | Points to |
|-------------|----|-----------|
| `input` | `Agent.<name>`, first activation | Each agent whose result was handed over with the launch (`inputs`), steps of a plan included |
| `result` | `Tool.read_agent_results`, `Tool.present_result` | The agents whose result the principal reads or presents |
| `finished` | `Agent.principal` | The agents whose end woke this turn |
| `question` | `Agent.principal` | The agent whose question to the coordinator woke this turn |
| `request` | `Agent.<name>` | The span of another trace it was started from (the request that brought an answer) |

The links of the coordinator also carry `agent.name` and `agent.process_id`, except `request`, which only has `link.type`. A plan has no span of its own: a link to a plan
goes to the agents of its steps. A result of an **earlier flow**, or of a process restored from a saved state, has no span to
link to: its id is still in `agent.inputs` or `agent.results`. `conversation.id` joins the traces of the flows of one
conversation. A question and its answer share `question.id`.

The Aspire Dashboard lists the links of a span in its details, not as arrows. A trace can also be sampled or expire, so it is a
way to understand a run, not a record of it: for that, keep the events.

### Spans and logs

A span is a stretch of work with a start and an end; the spans of a run form its trace. A log line is a point in time, and
the logging provider of OpenTelemetry stamps it with the span that was current, so a backend shows it on that span (the dots
on the bars of the Aspire Dashboard). What each level carries:

| Level | What the framework writes |
|-------|---------------------------|
| `Information` | What happened: a summary per model call (model, duration, tokens, cost), each tool called, agents started, asked, answered and ended, plans, skills loaded |
| `Debug` | How: sizes, iterations, the events of the channel. Without the text of the conversation |
| `Trace` | The content: prompts, answers, streamed chunks, tool arguments and results, request bodies |

In normal operation content is therefore in the logs only at `Trace`, and in the spans only with
`AITaskAgent:Observability:IncludeContent` (default `false`), each value cut at `MaxContentChars` (8192). Error paths are the
exception: what fails to be read is quoted at higher levels (the FileTools log the arguments they cannot parse at `Warning`,
and the OpenAI-compatible provider logs rejected or unreadable response bodies and cut tool calls at `Warning` or `Error`).
Treat spans and logs at any level as able to hold customer data.

## Basic Setup

### 1. Install Packages

```bash
# Core OpenTelemetry
dotnet add package OpenTelemetry
dotnet add package OpenTelemetry.Extensions.Hosting

# Exporters (pick what you need)
dotnet add package OpenTelemetry.Exporter.Console
dotnet add package OpenTelemetry.Exporter.OpenTelemetryProtocol

# For Application Insights
dotnet add package Azure.Monitor.OpenTelemetry.Exporter

# For Seq
dotnet add package OpenTelemetry.Exporter.OpenTelemetryProtocol
```

### 2. Configure OpenTelemetry

```csharp
using AITaskAgent.Configuration;
using AITaskAgent.Core;          // AITaskAgentConstants
using Microsoft.Extensions.Hosting;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using OpenTelemetry.Metrics;

var builder = Host.CreateApplicationBuilder(args);

// Add AITaskAgent
builder.Services.AddAITaskAgent();

// Configure OpenTelemetry to capture AITaskAgent traces
builder.Services.AddOpenTelemetry()
    .ConfigureResource(resource => resource
        .AddService("MyAIAgent")
        .AddAttributes(new Dictionary<string, object>
        {
            ["deployment.environment"] = builder.Environment.EnvironmentName
        }))
    .WithTracing(tracing => tracing
        // Capture AITaskAgent traces
        .AddSource(AITaskAgentConstants.TelemetryTags.ActivitySourceName)
        .AddConsoleExporter())
    .WithMetrics(metrics => metrics
        // Capture AITaskAgent metrics
        .AddMeter(AITaskAgentConstants.TelemetryTags.MeterName)
        .AddConsoleExporter());

var host = builder.Build();
```

> [!WARNING]
> Inside an ASP.NET Core request, the default parent-based sampler drops the framework's spans when the request's activity is
> not sampled, which is the case when nobody listens to the ASP.NET Core source: the logs carry a trace id and the backend
> shows no trace (observed in `Samples/KitsDemo`, whose flows start inside the request that posts the first message). Either
> sample the request's activity (the ASP.NET Core instrumentation) or call `.SetSampler(new AlwaysOnSampler())` on the tracing
> builder, as the demo does.

---

## Aspire Dashboard

The Aspire Dashboard runs standalone in a container, shows traces, metrics and structured logs, and needs no code beyond the
exporter. It keeps nothing after a restart, and the setting below turns authentication off: use it on a development machine only.

```bash
docker run --rm -d --name aspire-dashboard -p 18888:18888 -p 4317:18889 \
  -e DOTNET_DASHBOARD_UNSECURED_ALLOW_ANONYMOUS=true mcr.microsoft.com/dotnet/aspire-dashboard:latest
```

The UI is on `http://localhost:18888` and the OTLP/gRPC endpoint on `http://localhost:4317` (the container also lists an
OTLP/HTTP port, 18890, in its start-up banner; the .NET exporter speaks gRPC by default). With
`OpenTelemetry.Extensions.Hosting` and `OpenTelemetry.Exporter.OpenTelemetryProtocol`:

<!-- snippet: with host -->
```csharp
using AITaskAgent.Core;          // AITaskAgentConstants
using OpenTelemetry;             // WithLogging, UseOtlpExporter
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

builder.Services.AddOpenTelemetry()
    .ConfigureResource(resource => resource.AddService("MyAIAgent"))
    .WithTracing(tracing => tracing
        .AddSource(AITaskAgentConstants.TelemetryTags.ActivitySourceName))
    .WithMetrics(metrics => metrics.AddMeter(AITaskAgentConstants.TelemetryTags.MeterName))
    .WithLogging()
    .UseOtlpExporter();   // endpoint from OTEL_EXPORTER_OTLP_ENDPOINT=http://localhost:4317
```

`Samples/KitsDemo` does the same when `OTEL_EXPORTER_OTLP_ENDPOINT` is set (`DemoTelemetry.cs`), plus the
`AlwaysOnSampler`, the `AITaskAgent.Events` source of the event bridge and scopes in the exported logs. In the trace of a run
the spans nest as `Pipeline > Step > LLM.Invoke` and `Step > Tool.<name>`, and an agent as `Tool.agent_<name> > Agent.<name> >
Step`. With the [event bridge](#bridging-events-to-traces) on, each event adds an `Event.*` span below. Starting the app with `dotnet run` while the variable is set also sends the .NET CLI's own telemetry,
which shows up as a `dotnet-cli` resource; run the built DLL to avoid it.

---

## Application Insights

### Configuration

<!-- snippet: with host -->
```csharp
using Azure.Monitor.OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

builder.Services.AddOpenTelemetry()
    .ConfigureResource(resource => resource.AddService("MyAIAgent"))
    .WithTracing(tracing => tracing
        .AddSource(AITaskAgentConstants.TelemetryTags.ActivitySourceName)
        .AddAzureMonitorTraceExporter(options =>
        {
            options.ConnectionString = builder.Configuration["ApplicationInsights:ConnectionString"];
        }))
    .WithMetrics(metrics => metrics
        .AddMeter(AITaskAgentConstants.TelemetryTags.MeterName)
        .AddAzureMonitorMetricExporter(options =>
        {
            options.ConnectionString = builder.Configuration["ApplicationInsights:ConnectionString"];
        }));
```

### appsettings.json

```json
{
  "ApplicationInsights": {
    "ConnectionString": "InstrumentationKey=xxx;IngestionEndpoint=https://xxx.in.applicationinsights.azure.com/"
  }
}
```

### Query in Application Insights

```kusto
// View pipeline spans (internal spans land in the dependencies table)
dependencies
| where customDimensions["pipeline.name"] != ""
| project timestamp, operation_Name, customDimensions

// LLM performance
customMetrics
| where name == "aitaskagent.llm.tokens"
| summarize sum(value) by bin(timestamp, 1h)
```

---

## Seq

Seq supports OTLP ingestion natively.

### Configuration

<!-- snippet: with host -->
```csharp
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

builder.Services.AddOpenTelemetry()
    .ConfigureResource(resource => resource.AddService("MyAIAgent"))
    .WithTracing(tracing => tracing
        .AddSource(AITaskAgentConstants.TelemetryTags.ActivitySourceName)
        .AddOtlpExporter(options =>
        {
            // Seq OTLP endpoint
            options.Endpoint = new Uri("http://localhost:5341/ingest/otlp/v1/traces");
            options.Protocol = OtlpExportProtocol.HttpProtobuf;
        }))
    .WithMetrics(metrics => metrics
        .AddMeter(AITaskAgentConstants.TelemetryTags.MeterName)
        .AddOtlpExporter(options =>
        {
            options.Endpoint = new Uri("http://localhost:5341/ingest/otlp/v1/metrics");
            options.Protocol = OtlpExportProtocol.HttpProtobuf;
        }));
```

### Docker Compose for Seq

```yaml
services:
  seq:
    image: datalust/seq:latest
    ports:
      - "5341:5341"  # Ingestion (OTLP)
      - "5342:80"    # UI
    environment:
      - ACCEPT_EULA=Y
```

---

## Jaeger

<!-- snippet: with host -->
```csharp
using OpenTelemetry.Trace;

builder.Services.AddOpenTelemetry()
    .WithTracing(tracing => tracing
        .AddSource(AITaskAgentConstants.TelemetryTags.ActivitySourceName)
        .AddOtlpExporter(options =>
        {
            options.Endpoint = new Uri("http://localhost:4317");
        }));
```

### Docker Compose for Jaeger

```yaml
services:
  jaeger:
    image: jaegertracing/all-in-one:latest
    ports:
      - "4317:4317"  # OTLP gRPC
      - "16686:16686" # UI
```

## Metrics (Counters & Histograms)

AITaskAgent emits the following metrics via `System.Diagnostics.Metrics`.

> [!NOTE]
> Metrics include dimensions (tags) allowing filtering by pipeline, step, LLM model, etc.

> [!NOTE]
> `step.name` is the name of the step. A host that creates steps with a name of their own per run (the agent coordinator
> names the steps of a plan `p-1.1`, `p-1.2`... after their process ids) makes the dimension grow with every run; drop or
> aggregate it with an OpenTelemetry view if the backend charges by series.

### Counters

| Metric Name | Dimensions | Description |
|-------------|------------|-------------|
| `aitaskagent.pipeline.executions` | `pipeline.name` | Total pipeline executions |
| `aitaskagent.step.executions` | `step.name`, `step.success` | Total step executions |
| `aitaskagent.step.errors` | `step.name` | Total step errors |
| `aitaskagent.step.retries` | `step.name` | Total step retries |
| `aitaskagent.llm.requests` | `llm.model`, `llm.provider` | Total LLM API requests |
| `aitaskagent.llm.tokens` | `llm.model`, `llm.provider` | Total tokens used |
| `aitaskagent.llm.cost` | `llm.model`, `llm.provider` | Total LLM cost (USD) |
| `aitaskagent.tool.executions` | `tool.name`, `step.success` | Total tool executions, any `ITool` |

### Histograms

| Metric Name | Dimensions | Description |
|-------------|------------|-------------|
| `aitaskagent.step.duration` | `step.name` | Step execution duration (ms) |
| `aitaskagent.llm.duration` | `llm.model`, `llm.provider` | LLM call duration (ms) |
| `aitaskagent.pipeline.duration` | `pipeline.name`, `step.success` | Pipeline execution duration (ms) |
| `aitaskagent.tool.duration` | `tool.name` | Tool execution duration (ms), any `ITool` |

### Query Examples

```kusto
// Tokens by model (Application Insights)
customMetrics
| where name == "aitaskagent.llm.tokens"
| extend model = tostring(customDimensions["llm.model"])
| summarize sum(value) by model, bin(timestamp, 1h)

// Step errors by name
customMetrics
| where name == "aitaskagent.step.errors"
| extend stepName = tostring(customDimensions["step.name"])
| summarize count() by stepName

// P95 step duration
customMetrics
| where name == "aitaskagent.step.duration"
| summarize percentile(value, 95) by tostring(customDimensions["step.name"])
```

---

## Trace Tags

AITaskAgent adds these tags to traces:

| Tag | Span | Description |
|-----|------|-------------|
| `pipeline.name` | `Pipeline.<name>` | Pipeline identifier |
| `pipeline.step_count` | `Pipeline.<name>` | Number of steps |
| `pipeline.timeout_ms` | `Pipeline.<name>` | Pipeline timeout |
| `step.name` | `Step.<name>`, `LLM.Invoke`, `Tool.<name>` | Step identifier |
| `step.type` | `Step.<name>` | Step class name |
| `step.success` | `Step.<name>` | Execution success |
| `step.duration_ms` | `Step.<name>` | Execution time |
| `correlation.id` | All | Request correlation (the flow id in `Agent.<name>`) |
| `conversation.id` | `Agent.<name>`, `LLM.Invoke` | The conversation. In `Agent.<name>`, the principal's; in `LLM.Invoke`, the one the call sends, which for an agent is its own |
| `error.type` | `LLM.Invoke`, `Tool.<name>`, `Agent.<name>` | Type of the exception, on failure |
| `llm.model` | `LLM.Invoke` | LLM model used |
| `llm.provider` | `LLM.Invoke` | Provider name |
| `llm.tokens_used` | `LLM.Invoke` | Total tokens |
| `llm.prompt_tokens`, `llm.completion_tokens`, `llm.cached_prompt_tokens`, `llm.reasoning_tokens` | `LLM.Invoke` | Tokens by kind, when the provider reports them |
| `llm.cost_usd` | `LLM.Invoke` | Cost of the call, when known |
| `llm.iteration` | `LLM.Invoke` | Tool-calling round trip index |
| `llm.final_answer` | `LLM.Invoke` | `true` for the answer asked without tools after a tool limit (no iteration) |
| `llm.fallback_index` | `LLM.Invoke` | Which fallback answered; absent for the main profile |
| `llm.circuit_open` | `LLM.Invoke` | `true` when the circuit breaker rejected the call |
| `llm.cancelled` | `LLM.Invoke` | `true` when the call was cancelled on request (the span is then not marked as an error) |
| `llm.system_prompt`, `llm.messages`, `llm.content`, `llm.tool_calls` | `LLM.Invoke` | Only with `IncludeContent` |
| `llm.has_tools` | `LLM.Invoke` | Whether the request offered tools |
| `llm.finish_reason` | `LLM.Invoke` | Normalized finish reason |
| `tool.name` | `Tool.<name>` | Tool identifier |
| `tool.duration_ms` | `Tool.<name>` | Tool execution time |
| `tool.success` | `Tool.<name>` | Tool execution success |
| `tool.ended_turn` | `Tool.<name>` | `true` when the tool ended the turn on purpose (`ask_user`, `run_plan`) |
| `tool.arguments`, `tool.result` | `Tool.<name>` | Only with `IncludeContent` |
| `mcp.server` | `Tool.<name>` | Server of an MCP tool |
| `skill.name`, `skill.file` | `Tool.<name>` | Skill (and file of it) the call loads |
| `agent.name`, `agent.process_id` | `Agent.<name>` | Agent and process |
| `agent.plan_id`, `agent.plan_step_id` | `Agent.<name>` | Step of a plan it runs, if any |
| `agent.start_reason` | `Agent.<name>` | `launch`, `answer`, `question_timed_out` or `message` |
| `agent.inputs`, `agent.results` | `Agent.<name>`; `Tool.read_agent_results`, `Tool.present_result` | Ids of the processes whose result is handed over, or read (see [The run as a graph](#the-run-as-a-graph)) |
| `agent.activation` | `Agent.<name>` | Activations of the process so far |
| `agent.outcome` | `Agent.<name>` | `completed`, `failed`, `cancelled`, `waiting_user`, `waiting_coordinator`... |
| `agent.task`, `agent.result` | `Agent.<name>` | Only with `IncludeContent` |

Span events: `skill.activated` (`skill.name`) on the step, and `agent.question` (`question.id`, `question.target`) /
`agent.answered` (`question.id`, `question.answered_by`), with the text in `content` with `IncludeContent`, on `Agent.<name>`.

Not every tag has a constant in `AITaskAgentConstants.TelemetryTags`; the names in this table are the contract.

`AITaskAgentConstants.TelemetryTags` also declares `tool.count` (`ToolCount`), `step.attempt` (`Attempt`) and
`step.max_retries` (`MaxRetries`), but no span of the `AITaskAgent` source sets them (the event bridge's spans carry
`step.attempt`, read from the events' `AttemptNumber`).

> [!NOTE]
> `AITaskAgent:Observability:EnableTracing` and `EnableMetrics` (default `true`) switch the
> framework's spans and metric recordings off for the whole process: `UseAITaskAgentCore()` copies
> them into `Telemetry.TracingEnabled` / `Telemetry.MetricsEnabled`, which a host without DI can
> set directly. The framework creates its spans with `Telemetry.StartActivity`, which returns
> `null` while tracing is off; spans you create yourself on `Telemetry.Source` are not affected.
> Filtering on the OpenTelemetry side (`AddSource` / `AddMeter`) still works as usual.

---

## Enriching Traces, Metrics and Logs

### Adding tags to the framework's spans

The `Step.<name>` span can be enriched per step, with the same three mechanisms that enrich the step events:

- a hook: `StepHooks.EnrichActivityBefore` / `EnrichActivityAfter` (`args.Activity`, null when nobody listens or
  tracing is off), from C# or from YAML (C# or JavaScript; a JavaScript hook writes `args.tags` and `args.displayName`);
- an override of `EnrichActivityBefore` / `EnrichActivityAfter` in your own step, or an `IEnrichable` attached to
  `StepBase.Enrichable`;
- for tools, the protected `EnrichActivityBefore` / `EnrichActivityAfter` of `LlmTool` on the `Tool.<name>` span (any other
  `ITool` can tag `Activity.Current`, which is that span while it runs).

<!-- snippet: with host -->
```csharp
using AITaskAgent.Core.Hooks;
using System.Diagnostics;

step.Hooks = new StepHooks
{
    EnrichActivityBefore = args => args.Activity?.SetTag("app.tenant", args.Context.Metadata.GetValueOrDefault("tenant")),
    EnrichActivityAfter = args => args.Activity?.AddEvent(new ActivityEvent("step.result.ready")),
};
```

The order, the error rules (a hook that throws is logged and ignored; an override or `Enrichable` that throws fails the
step) and the fact that only the first attempt is enriched are explained in
[Event System - Enriching events](event-system.md#enriching-events). `LLM.Invoke` has no enrichment point.

### Adding your own spans

Inside a step, a tool or a hook, open spans with `Telemetry.StartActivity` (`AITaskAgent.Core.Base`). It uses the
framework's `ActivitySource`, so `AddSource("AITaskAgent")` already exports it, the current span (the step's) becomes its
parent, and it returns `null` when `EnableTracing` is off:

<!-- snippet: context
string customerId = "";
CancellationToken cancellationToken = default;
OrdersRepository repository = null!;

class OrdersRepository
{
    public Task<List<string>> FindAsync(string customerId, CancellationToken cancellationToken) => throw new NotImplementedException();
}
-->
```csharp
using AITaskAgent.Core.Base;
using System.Diagnostics;

using Activity? activity = Telemetry.StartActivity("Orders.Lookup", ActivityKind.Client);
activity?.SetTag("orders.customer", customerId);
var orders = await repository.FindAsync(customerId, cancellationToken);
activity?.SetTag("orders.count", orders.Count);
```

`Telemetry.Source.StartActivity(...)` also works, but ignores `EnableTracing`. Spans from an `ActivitySource` of your own
need their own `AddSource(...)`.

### Adding your own metrics

Create a `Meter` of your own and add it to the OpenTelemetry metrics pipeline next to the framework's; record from a
step, a hook or a middleware:

<!-- snippet: with host -->
```csharp
using AITaskAgent.Core;          // AITaskAgentConstants
using AITaskAgent.Core.Hooks;    // StepHooks
using OpenTelemetry.Metrics;
using System.Diagnostics.Metrics;

// A hook that counts the successful runs of a step.
step.Hooks = new StepHooks
{
    OnFinalize = args =>
    {
        if (!args.Result.HasError)
        {
            OrderMetrics.Processed.Add(1, new KeyValuePair<string, object?>("step.name", args.Step.Name));
        }

        return Task.CompletedTask;
    },
};

builder.Services.AddOpenTelemetry()
    .WithMetrics(metrics => metrics
        .AddMeter(AITaskAgentConstants.TelemetryTags.MeterName)
        .AddMeter("MyApp.Orders"));

public static class OrderMetrics
{
    public static readonly Meter Meter = new("MyApp.Orders", "1.0.0");
    public static readonly Counter<long> Processed = Meter.CreateCounter<long>("myapp.orders.processed");
}
```

`AITaskAgent:Observability:EnableMetrics` (`Telemetry.MetricsEnabled`) only switches off the framework's recordings, not
those of your meter.

### Bridging events to traces

The spans above already tell a run: the bridge is an extra, for a host that wants its own events (or those of tags,
validation or plans) in the trace too.

`EventTelemetryBridge` is a subscriber of the `IEventChannel` that turns events into spans on the `AITaskAgent.Events`
`ActivitySource`. It uses only `System.Diagnostics`: the framework references no OpenTelemetry package, so the host adds the
exporter and `AddSource("AITaskAgent.Events")`. It is off by default; either of these turns it on (`UseAITaskAgent` starts it):

<!-- snippet: with host -->
```csharp
builder.Services.AddAITaskAgentEventTelemetry(options => options.IncludeContent = false);
```

```json
{ "AITaskAgent": { "Observability": { "EventTelemetry": { "Enabled": true, "IncludeContent": false, "MaxContentChars": 2048 } } } }
```

What it does:

| Aspect | Behaviour |
|--------|-----------|
| Which events | Every event except the start markers (`*.started`, `*_started`, `pipeline.resuming`: the completion event carries the duration), the streaming chunks of `llm.response` (`FinishReason = Streaming`; the final response carries tokens and cost and, with `IncludeContent`, the answer glued from the chunks) and `StepProgressEvent` (free-form progress, one per file or line) |
| Span name and kind | `Event.<event type>`, `Internal` |
| Parent | The span that was current when the event was created (`IProgressEvent.TraceContext`, captured by the event itself): `Step.<name>`, `Tool.<name>` or `LLM.Invoke`. Events created outside any span start their own trace |
| Time | An event with a `Duration` becomes a span that ends at the event's timestamp and starts `Duration` earlier. It is a reconstruction of the work, not a second measurement: the work's own span (`Step.<name>`, `Tool.<name>`) is the measured one |
| Status | `Error` when the event says `Success = false`, `IsValid = false` or is a `step.timeout`. A `pipeline.completed` of a run suspended for input is not an error |
| Tags | `event.type`, `step.name`, `correlation.id`, `event.schema_version`, and the event's properties read **by name**: `event.success`, `step.path`, `step.attempt`, `pipeline.name`, `tool.name`, `llm.model`, `llm.provider`, `llm.tokens_used`, `llm.prompt_tokens`, `llm.completion_tokens`, `llm.cached_prompt_tokens`, `llm.cost_usd`, `llm.finish_reason`, `llm.tools`, `agent.name`, `agent.process_id`, `event.status`, `question.id`... A custom event with those property names is covered without code |
| Content | `llm.content`, `llm.system_prompt`, `llm.user_message`, `event.display`, `event.data` (a tool's `parameters` and `result`), `validation.error`, `event.question`, `event.answer`, `command.arguments`, `event.message`, `agent.task`: only with `IncludeContent`, each cut at `MaxContentChars` with `...`. The `llm.content` of a streamed answer is the text of the chunks glued together: the chunks make no span, the bridge keeps their text (up to `MaxContentChars` per call, thinking chunks left out) and puts it on the span of the final `llm.response`, which has no content of its own; a final event that does carry `Content` keeps it. With `IncludeContent` off nothing is kept |
| Cost | With nobody listening to `AITaskAgent.Events` the handler returns before touching the event. It never throws into the channel |

Limits:

- Events sent with `SuppressFromUser = true` never reach subscribers, so they never reach the bridge (the log still receives them).
- A run created with its own channel (`ExecuteAsync(..., subscribers: [...])`) does not feed the singleton channel the bridge listens to.
- The handler runs on a background loop with a bounded buffer (`EventChannelCapacity`): a slow consumer loses the oldest events (`DropOldest`).
- The span of an event duplicates the work's own span (`Event.step.completed` next to `Step.<name>`): the extra is the fields the event carries (usage and cost per call, tool parameters and result). Filter with a processor or a backend rule if the duplication gets in the way.
- Properties are read by name: a renamed property on an event type silently drops its tag. The tests of the bridge pin the names above.

### Events as log records

Every event goes through `ILogger<EventChannel>` at `AITaskAgent:Observability:EventLogLevel` (default `Debug`; the host's
minimum level still applies, `Information` unless configured), so an OpenTelemetry logging provider exports it with no bridge.
What the line carries depends on the event: see [the table in the event guide](event-system.md#automatic-logging). Two
consequences for OpenTelemetry: the common line holds only type, step and correlation id (no duration, success or usage), and
the text of `llm.response` is written only at `Trace`, one line per streamed chunk. For the usage, the durations and the
errors of a run use the spans.

### Writing your own bridge

If the built-in tags are not what you need, there are two manual ways to get events into a trace:

- **On the step's span, from a hook.** Inside `enrichActivityAfter` the step span is still open: add an
  `ActivityEvent` (as in the example above) or tags with what you would have put in an event.
- **From a subscriber.** A global subscriber can turn events into spans of your own `ActivitySource`. The handler runs on a
  background loop, so `Activity.Current` is not the step's span: parent the span on `evt.TraceContext` (the span current
  when the event was created) or correlate through the `correlation.id` tag, which the framework also puts on its pipeline
  and step spans.

<!-- snippet: context
IEventChannel eventChannel = null!;
-->
```csharp
using AITaskAgent.Core;            // AITaskAgentConstants
using AITaskAgent.Observability;   // IEventChannel
using System.Diagnostics;

var eventSource = new ActivitySource("MyApp.Events");

using IDisposable bridge = eventChannel.Subscribe((evt, ct) =>
{
    using Activity? activity = eventSource.StartActivity(
        $"event {evt.EventType}", ActivityKind.Internal, parentContext: evt.TraceContext ?? default, startTime: evt.Timestamp);
    activity?.SetTag(AITaskAgentConstants.TelemetryTags.CorrelationId, evt.CorrelationId);
    activity?.SetTag(AITaskAgentConstants.TelemetryTags.StepName, evt.StepName);
    return Task.CompletedTask;
});

// and: tracing.AddSource("MyApp.Events")
```

Events sent with `SuppressFromUser = true` never reach subscribers, so they cannot be bridged this way.

---

## Structured Logging & Scopes

### Automatic step scope

`Pipeline` opens a logging scope around every step it executes:

<!-- snippet: context
ILogger logger = null!;
PipelineContext context = null!;
StepBase step = null!;
-->
```csharp
logger.BeginScope(new { Path = context.CurrentStepPath, Step = step.Name, context.CorrelationId });
```

- **`Step`**: name of the step.
- **`Path`**: `PipelineContext.CurrentStepPath` when the step starts (the same value its events carry as `StepPath`).
- **`CorrelationId`**: the execution's correlation id.

Scopes are ambient for every logger created by the same `ILoggerFactory`, so logs written by your services and
middlewares while a step runs are inside it, provided the logging provider records scopes (for the console provider,
`IncludeScopes = true`).

> [!WARNING]
> The scope state is an **anonymous object**, not a list of key/value pairs. Providers that only turn key/value scopes
> into separate properties (for example `Serilog.Extensions.Logging`, which keeps any other scope as text in its
> `Scope` property) do not expose `Step`, `Path` and `CorrelationId` as properties you can filter on. Check what your
> provider does before relying on them.

### Filterable step properties with a middleware

To get properties every provider understands, open your own scope with a dictionary in a middleware. Registered
middlewares wrap the whole step, retries included:

<!-- snippet: context
IServiceProvider provider = null!;
-->
```csharp
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Execution;   // RegisterPipelineMiddleware
using AITaskAgent.Core.Models;
using Microsoft.Extensions.Logging;

// After building the provider (see Middlewares):
provider.RegisterPipelineMiddleware<StepLogScopeMiddleware>();

public sealed class StepLogScopeMiddleware(ILogger<StepLogScopeMiddleware> logger) : IPipelineMiddleware
{
    public async Task<IStepResult> InvokeAsync(
        IStep step,
        IStepResult input,
        PipelineContext context,
        Func<CancellationToken, Task<IStepResult>> next,
        CancellationToken cancellationToken)
    {
        using (logger.BeginScope(new Dictionary<string, object?>
        {
            ["StepName"] = step.Name,
            ["StepPath"] = context.CurrentStepPath,
            ["CorrelationId"] = context.CorrelationId,
        }))
        {
            return await next(cancellationToken);
        }
    }
}
```

With Serilog (`Serilog.Extensions.Logging` turns a dictionary scope into properties), keep only the logs of one step:

```csharp
using Serilog;
using Serilog.Filters;

Log.Logger = new LoggerConfiguration()
    .WriteTo.Console()
    .Filter.ByIncludingOnly(Matching.WithProperty<string>("StepName", name => name == "SchemaValidator"))
    .CreateLogger();
```

The events channel writes its own log lines (category `AITaskAgent.Observability.EventChannel`); see
[Event System - Automatic logging](event-system.md#automatic-logging).

---

## Full Example

```csharp
using AITaskAgent.Configuration;
using AITaskAgent.Core;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.Steps;
using AITaskAgent.Core.StepResults;
using Azure.Monitor.OpenTelemetry.Exporter;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using OpenTelemetry.Metrics;

try
{
    var builder = Host.CreateApplicationBuilder(args);
    
    // AITaskAgent
    builder.Services.AddAITaskAgent();
    
    // OpenTelemetry with multiple exporters
    builder.Services.AddOpenTelemetry()
        .ConfigureResource(r => r.AddService("MyAIAgent"))
        .WithTracing(t => t
            .AddSource(AITaskAgentConstants.TelemetryTags.ActivitySourceName)
            .AddConsoleExporter()
            .AddAzureMonitorTraceExporter(o => 
                o.ConnectionString = builder.Configuration["ApplicationInsights:ConnectionString"]))
        .WithMetrics(m => m
            .AddMeter(AITaskAgentConstants.TelemetryTags.MeterName)
            .AddConsoleExporter());
    
    var host = builder.Build();
    host.Services.UseAITaskAgent();

    var pipeline = host.Services.GetRequiredService<IPipeline>();

    // Execute pipeline - traces will be sent automatically
    var result = await pipeline.ExecuteAsync(
        name: "TracedPipeline",
        steps: [
            new DelegatedStep<StepResult<string>, StepResult<string>>(
                "Step1",
                (self, input, ctx, attempt, last) =>
                    Task.FromResult(new StepResult<string>(self, "Hello")))
        ],
        input: string.Empty
    );

    Console.WriteLine($"Result: {result.Value}");
    
    // Allow time for export
    await Task.Delay(2000);
}
catch (Exception ex)
{
    Console.WriteLine($"Error: {ex.Message}");
}
```

## See Also

- [Event System](event-system.md) - events, subscribers and enrichment
- [Hooks and Validators](hooks-and-validators.md) - every hook point, including the enrichment slots
- [Middlewares](middlewares.md) - where `ObservabilityMiddleware` sits in the chain
- [Tools - Advanced Guide](tools-advanced.md#enrichment-hooks) - enrichment of `LlmTool`
- [Observability namespace](../api-reference/observability-namespace.md)
