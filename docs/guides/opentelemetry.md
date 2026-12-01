# OpenTelemetry Integration

## Overview

AITaskAgent has built-in OpenTelemetry support. The framework emits traces via `System.Diagnostics.Activity` which are automatically captured by OpenTelemetry.

## Built-in Telemetry

![Traces and metrics leave through the OpenTelemetry SDK; events stay in the process](../assets/images/telemetry-fanout.png)

<!-- Source: docs/assets/diagrams/telemetry-fanout.excalidraw -->

Traces and metrics reach the SDK by name, so adding the source and the meter is all the wiring
there is. Events are a separate, in-process path: nothing forwards them to OpenTelemetry unless you
write that bridge yourself.

The framework already emits:

| Source | Name | What's Tracked |
|--------|------|----------------|
| `Telemetry.Source` (`ActivitySource`) | `AITaskAgent` (`AITaskAgentConstants.TelemetryTags.ActivitySourceName`), version `1.0.0` | Activities `Pipeline.<name>`, `Step.<name>`, `LLM.Invoke` (one per LLM call) and `Tool.<name>` (`LlmTool` only) |
| Framework `Meter` | `AITaskAgent.Pipeline` (`AITaskAgentConstants.TelemetryTags.MeterName`), version `1.0.0` | Counters and histograms for pipelines, steps, LLM calls, tokens, cost and tools |
| `EventChannel` | - | Real-time events, in process only (see [Bridging events to traces](#bridging-events-to-traces)) |

The class that owns the meter (`Metrics`) is `internal`: you cannot record on the framework's instruments, only read
them. Your own instruments go on your own `Meter` (see [Adding your own metrics](#adding-your-own-metrics)).

> [!NOTE]
> MCP tools are not covered by spans or metrics. `McpToolWrapper` sends `tool.started` / `tool.completed` events, but it
> does not derive from `LlmTool`, opens no `Tool.<name>` span and records no `aitaskagent.tool.*` metric.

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

---

## Application Insights

### Configuration

```csharp
using Azure.Monitor.OpenTelemetry.Exporter;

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
// View pipeline traces
traces
| where customDimensions.["pipeline.name"] != ""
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

```csharp
using OpenTelemetry.Exporter;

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

```csharp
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
| `aitaskagent.tool.executions` | `tool.name`, `step.success` | Total tool executions (`LlmTool` only) |

### Histograms

| Metric Name | Dimensions | Description |
|-------------|------------|-------------|
| `aitaskagent.step.duration` | `step.name` | Step execution duration (ms) |
| `aitaskagent.llm.duration` | `llm.model`, `llm.provider` | LLM call duration (ms) |
| `aitaskagent.pipeline.duration` | `pipeline.name`, `step.success` | Pipeline execution duration (ms) |
| `aitaskagent.tool.duration` | `tool.name` | Tool execution duration (ms) (`LlmTool` only) |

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
| `step.name` | `Step.<name>`, `Tool.<name>` | Step identifier |
| `step.type` | `Step.<name>` | Step class name |
| `step.success` | `Step.<name>` | Execution success |
| `step.duration_ms` | `Step.<name>` | Execution time |
| `correlation.id` | `Pipeline.<name>`, `Step.<name>`, `Tool.<name>` | Request correlation |
| `llm.model` | `LLM.Invoke` | LLM model used |
| `llm.provider` | `LLM.Invoke` | Provider name |
| `llm.tokens_used` | `LLM.Invoke` | Total tokens |
| `llm.iteration` | `LLM.Invoke` | Tool-calling round trip index |
| `llm.has_tools` | `LLM.Invoke` | Whether the request offered tools |
| `llm.finish_reason` | `LLM.Invoke` | Normalized finish reason |
| `tool.name` | `Tool.<name>` | Tool identifier |
| `tool.duration_ms` | `Tool.<name>` | Tool execution time |
| `tool.success` | `Tool.<name>` | Tool execution success |

`llm.iteration`, `llm.has_tools`, `llm.finish_reason`, `tool.duration_ms` and `tool.success` are string literals in the
code; the others have a constant in `AITaskAgentConstants.TelemetryTags`.

`AITaskAgentConstants.TelemetryTags` also declares `tool.count`, `step.attempt` and
`step.max_retries`, but no activity currently sets them.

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
- for tools, the protected `EnrichActivityBefore` / `EnrichActivityAfter` of `LlmTool` on the `Tool.<name>` span.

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

```csharp
using System.Diagnostics.Metrics;

public static class OrderMetrics
{
    public static readonly Meter Meter = new("MyApp.Orders", "1.0.0");
    public static readonly Counter<long> Processed = Meter.CreateCounter<long>("myapp.orders.processed");
}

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
```

`AITaskAgent:Observability:EnableMetrics` (`Telemetry.MetricsEnabled`) only switches off the framework's recordings, not
those of your meter.

### Bridging events to traces

Events are not exported by OpenTelemetry. Two ways to get them there:

- **On the step's span, from a hook.** Inside `enrichActivityAfter` the step span is still open: add an
  `ActivityEvent` (as in the example above) or tags with what you would have put in an event.
- **From a subscriber.** A global subscriber can turn events into spans of your own `ActivitySource`. The handler runs on a
  background loop, so `Activity.Current` is not the step's span: correlate through the `correlation.id` tag, which the
  framework also puts on its pipeline and step spans.

```csharp
var eventSource = new ActivitySource("MyApp.Events");

using IDisposable bridge = eventChannel.Subscribe((evt, ct) =>
{
    using Activity? activity = eventSource.StartActivity(
        $"event {evt.EventType}", ActivityKind.Internal, parentContext: default, startTime: evt.Timestamp);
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

```csharp
logger.BeginScope(new { Path = context.CurrentStepPath, Step = step.Name, context.CorrelationId })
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

```csharp
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Models;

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

// After building the provider (see Middlewares):
provider.RegisterPipelineMiddleware<StepLogScopeMiddleware>();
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
                o.ConnectionString = builder.Configuration["AppInsights:ConnectionString"]))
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
