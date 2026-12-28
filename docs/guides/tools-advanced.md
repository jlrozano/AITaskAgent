# Tools - Advanced Guide

<!-- snippet-context: common
using System.Diagnostics;
using System.Text.Json;
abstract partial class EnrichedTool : LlmTool
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    HttpClient httpClient = null!;
    string url = "";
    string[] items = [];
    bool invalidInput, notFound;
}
-->
<!-- snippet-context: step-inputs
LlmAgent agent = null!;
string prompt = "";
-->

## Overview

This guide covers advanced topics for creating and using tools in AITaskAgent Framework, including the `LlmTool` base class, recursive execution, observability, and best practices.

## LlmTool vs ITool

You have two options when creating tools:

| Approach | When to Use | Observability | Complexity |
|----------|-------------|---------------|------------|
| **Implement `ITool`** | Simple tools, full control | Span and metrics from the tool loop; events manual | Low |
| **Extend `LlmTool`** | Most cases, automatic observability | Automatic | Medium |

### Recommendation

**Use `LlmTool` for 99% of cases** - it provides automatic observability (traces, metrics, events) and follows the Template Method pattern for consistency.

---

## LlmTool Base Class

`LlmTool` is an abstract base class that implements `ITool` with built-in observability and the Template Method pattern.

![The fixed LlmTool flow, with InternalExecuteAsync as the only part you write](../assets/images/llm-tool-template-method.png)

<!-- Source: docs/assets/diagrams/llm-tool-template-method.excalidraw -->

The tail runs in a `finally`, so a tool that throws still records its metrics and still emits
`ToolCompletedEvent` with `Success = false` before the exception reaches the step.

### Template Method Pattern

The `ExecuteAsync()` method is **non-virtual** (you cannot override it). It controls the execution flow and calls your implementation at the right time (simplified outline, not the real body):

<!-- snippet: signatures -->
```csharp
public abstract class LlmTool : ITool, IDisplayable
{
    // ❌ NON-VIRTUAL - You cannot override this
    public Task<string> ExecuteAsync(
        string argumentsJson,
        PipelineContext context,
        string stepName,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        // 1. Join the Tool.{Name} span ToolInvoker opened (or open one: span, basic tags, metrics)
        // 2. HOOK: EnrichActivityBefore()
        // 3. HOOK: EnrichStartedEvent(), then render DisplayStart
        // 4. Send ToolStartedEvent
        // 5. ⚡ YOUR CODE: InternalExecuteAsync()   (under ExecutionTimeout, if any)
        // 6. HOOK: EnrichActivityAfter()   (finally block from here on)
        // 7. HOOK: EnrichCompletedEvent(), then render DisplayEnd
        // 8. Send ToolCompletedEvent
        // 9. ToolInvoker records the metrics and closes the span
    }

    // ✅ ABSTRACT - You MUST implement this
    protected abstract Task<string> InternalExecuteAsync(
        string argumentsJson,
        PipelineContext context,
        ILogger logger,
        CancellationToken cancellationToken);
}
```

### Required Implementation

You must implement these abstract members:

<!-- snippet: name weather-tool -->
```csharp
using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Tools.Base;
using Microsoft.Extensions.Logging;
using System.Text.Json;

public class WeatherTool : LlmTool
{
    // Models send camelCase names ("location"); the records below use PascalCase.
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // 1. Tool name (unique identifier)
    public override string Name => "get_weather";
    
    // 2. Description for LLM
    public override string Description => 
        "Gets current weather for a location";
    
    // 3. JSON Schema for parameters
    protected override BinaryData ParametersSchema => BinaryData.FromString("""
    {
        "type": "object",
        "properties": {
            "location": {
                "type": "string",
                "description": "City name"
            },
            "unit": {
                "type": "string",
                "enum": ["celsius", "fahrenheit"]
            }
        },
        "required": ["location"]
    }
    """);
    
    // 4. Your tool logic
    protected override async Task<string> InternalExecuteAsync(
        string argumentsJson,
        PipelineContext context,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var args = JsonSerializer.Deserialize<WeatherArgs>(argumentsJson, Json)!;
        var weather = await FetchWeatherAsync(args.Location, args.Unit, cancellationToken);
        return JsonSerializer.Serialize(weather);
    }

    // Your weather source goes here.
    private static Task<WeatherResult> FetchWeatherAsync(string location, string? unit, CancellationToken cancellationToken) =>
        Task.FromResult(new WeatherResult(18, "sunny"));
}

record WeatherResult(double Temp, string Condition);

record WeatherArgs(string Location, string? Unit = "celsius");
```

### Optional overrides

| Member | Default | Why override |
|--------|---------|--------------|
| `IsReadOnly` | `false` | Set `true` for observation-only tools; the loop is then cut only when the same call appears in 3 of the last 10 iterations, instead of on the 2nd consecutive repeat of a mutating batch |
| `UsageGuidelines` | `null` | Behavioural guidance injected into the **system prompt** (falls back to `Description` there when `null`) |
| `GetDefinition()` | built from `Name`/`Description`/`ParametersSchema` | Full control over the emitted `ToolDefinition` |
| `ExecutionTimeout` | `null` (`AITaskAgent:Timeouts:DefaultToolTimeout`, no limit by default) | Limit of one call; when it fires the call fails with `TimeoutException` and the model gets the error. Zero, negative or `Timeout.InfiniteTimeSpan`: no limit. See [Tools](tools.md#execution-timeout) |

---

## Automatic Observability

`LlmTool` automatically emits observability data **without any extra code**:

The same three outputs appear at every level — see
[the telemetry diagram](../assets/images/telemetry-fanout.png) in [OpenTelemetry](opentelemetry.md).

The span, the metrics and the log lines come from what executes the tool (`ToolInvoker`), so a tool that implements `ITool`
directly has them too. The events and the enrichment hooks live in `LlmTool`: a direct implementation that wants
`tool.started` / `tool.completed` sends them itself. A host that runs tools outside an LLM step calls
`ToolInvoker.InvokeAsync(tool, ...)` instead of `tool.ExecuteAsync(...)` to get the same telemetry.

### What Gets Emitted

| Type | Name | Description |
|------|------|-------------|
| **Trace** | `Tool.{Name}` | OpenTelemetry activity |
| **Event** | `ToolStartedEvent` | Before execution |
| **Event** | `ToolCompletedEvent` | After execution (success/error) |
| **Metric** | `aitaskagent.tool.executions` | Counter with dimensions |
| **Metric** | `aitaskagent.tool.duration` | Histogram in milliseconds |

### Trace Tags

Automatically added to every tool execution:

- `tool.name` - Tool identifier
- `step.name` - Step that invoked the tool
- `correlation.id` - Request correlation ID
- `tool.duration_ms` - Execution time
- `tool.success` - Boolean success flag

---

## Enrichment Hooks

Customize observability data by overriding virtual hooks:

### EnrichActivityBefore()

Add custom tags **before** your tool executes:

<!-- snippet: with common weather-tool -->
<!-- snippet: in abstract partial class EnrichedTool : LlmTool -->
```csharp
protected override void EnrichActivityBefore(
    Activity? activity,
    string argumentsJson,
    PipelineContext context)
{
    var args = JsonSerializer.Deserialize<WeatherArgs>(argumentsJson, Json)!;
    activity?.SetTag("weather.location", args.Location);
    activity?.SetTag("weather.unit", args.Unit ?? "celsius");
}
```

### EnrichActivityAfter()

Add result-specific tags **after** execution:

<!-- snippet: with common weather-tool -->
<!-- snippet: in abstract partial class EnrichedTool : LlmTool -->
```csharp
protected override void EnrichActivityAfter(
    Activity? activity,
    string result,
    PipelineContext context)
{
    if (string.IsNullOrEmpty(result)) return;   // the call failed: result is empty
    var weather = JsonSerializer.Deserialize<WeatherResult>(result, Json)!;
    activity?.SetTag("weather.temperature", weather.Temp);
    activity?.SetTag("weather.condition", weather.Condition);
}
```

### EnrichStartedEvent()

Add custom data to the started event:

<!-- snippet: with common weather-tool -->
<!-- snippet: in abstract partial class EnrichedTool : LlmTool -->
```csharp
protected override ToolStartedEvent EnrichStartedEvent(
    ToolStartedEvent baseEvent,
    string argumentsJson,
    PipelineContext context)
{
    // Copy what LlmTool already put there ("parameters") and add to it.
    var data = baseEvent.AdditionalData is { } existing
        ? new Dictionary<string, object>(existing)
        : new Dictionary<string, object>();
    data["argument_length"] = argumentsJson.Length;

    return baseEvent with { AdditionalData = data };
}
```

> `LlmTool` already fills `AdditionalData` with `"parameters"` (and, on success in the completed
> event, `"result"`). Assigning a new dictionary that does not include them drops those keys, and a
> UI that shows what a call received and returned relies on them: copy the existing entries first, as
> above.

### EnrichCompletedEvent()

Add custom data to the completed event:

<!-- snippet: with common weather-tool -->
<!-- snippet: in abstract partial class EnrichedTool : LlmTool -->
```csharp
protected override ToolCompletedEvent EnrichCompletedEvent(
    ToolCompletedEvent baseEvent,
    string result,
    PipelineContext context)
{
    var data = baseEvent.AdditionalData is { } existing
        ? new Dictionary<string, object>(existing)        // keeps "parameters" and "result"
        : new Dictionary<string, object>();
    data["result_length"] = result.Length;              // result is empty when the call failed

    return baseEvent with { AdditionalData = data };
}
```

---

## Recursive Tool Execution

Tools are executed **recursively** until the LLM returns a final response without tool calls.

See [the tool loop diagram](../assets/images/tool-invocation-loop.png) in [Tools](tools.md) for the
full loop, its guards and the ways out of it.

Two independent brakes: `MaxToolIterations` is the hard ceiling and fails the LLM call, while the
repetition check cuts the loop early and gracefully when the model keeps asking for the same calls.
A tool can also end the loop itself by throwing `ToolLoopStopRequestedException`: its message is
the tool result, the rest of the batch still runs, and the step returns that message as the final
answer without another LLM call (unless an `onToolLimit` hook asks for a final answer). Set `IsExpected = true` on it when ending the turn is the tool's
normal outcome (a question to the user): the step then logs the stop at debug level instead of as a
warning. An `LlmTool` reports an expected stop as a successful call (`ToolCompletedEvent` with
`Success = true` and the message as its result, logged at debug level); any other exception from
`InternalExecuteAsync`, an unexpected stop included, is a failed call (`Success = false` and an error
log line).

### Execution Flow

1. **User sends message** → LLM
2. **LLM returns ToolCalls** (e.g., `["calculator", "weather"]`)
3. **Execute tools** sequentially, in the order the model requested them
4. **Add results to conversation**
5. **Recursive call** → LLM again with tool results
6. **LLM processes results** and either:
   - Returns more ToolCalls → Go to step 3
   - Returns final response → Done

### Example Conversation Flow

```
Iteration 0:
  User: "What's 25 * 4? Also, what's the weather in Paris?"
  LLM: [ToolCall: calculator(25, 4), ToolCall: weather("Paris")]

Iteration 1:
  Tool Results: calculator → "100", weather → "{temp: 22°C, sunny}"
  LLM: [Final Response: "25 × 4 = 100. Paris is 22°C and sunny."]
```

### MaxToolIterations

Prevent infinite loops by limiting iterations:

<!-- snippet: with step-inputs -->
```csharp
var llmStep = new BaseLlmStep<LlmStringStepResult, LlmStringStepResult>("Agent", agent, prompt)
{
    MaxToolIterations = 5  // Default: 5
};
```

If the limit is reached, the LLM call returns a failed, non-retriable result carrying (not throwing)
a `ToolIterationLimitExceededException` (derives from `InvalidOperationException`; exposes
`StepName` and `MaxToolIterations`). It is not a provider failure, so the default fallback does not
switch engines on it; a derived step can recognise it in its own `SwitchToNextFallback`:
```
ToolIterationLimitExceededException: Maximum tool iterations (5) exceeded without a final answer
```

---

## Protection Mechanisms

### 1. Loop Detection (repeat tolerance depends on `IsReadOnly`)

Tool calls are compared by a normalised key (name + arguments) against a window of the last 10
iterations. The rule depends on whether the tool mutates anything:

| Calls | When the loop is cut |
|-------|----------------------|
| A call whose tool declares `IsReadOnly = true` | Its key appears in 3 of the last 10 iterations (this one included), consecutive or not |
| A batch with any call whose tool mutates state (`IsReadOnly = false`, the default) | The same set of calls on consecutive iterations, at the 2nd repetition |

```csharp
// Read-only: re-reading the same file twice can be legitimate exploration
// Iteration 1: ["read_file(a)"]
// Iteration 2: ["list_dir(x)"]
// Iteration 3: ["read_file(a)"]
// Iteration 4: ["read_file(a)"]  → 3rd occurrence in the window: loop cut, final response forced

// Mutating: repeating a write with identical arguments cannot be progress
// Iteration 1: ["write_file"]
// Iteration 2: ["write_file"]   (1st repetition, tolerated)
// Iteration 3: ["write_file"]  → loop cut
```

An iteration whose response executed an action tag (a note, a file write...) counts as progress:
read-only occurrences are only counted from the last such iteration on.

`MaxToolIterations` still bounds the loop, but waiting for it wastes round-trips and tells the
model nothing; cutting on repetition ends the loop as soon as progress stops.

**Log messages:**
```
Debug:   Step {StepName} repeated the same tool calls ({Count} consecutive)
Warning: Step {StepName} stopped: tool calls [{Tools}] repeated {Count} times without progress
```

The `Debug` line is logged when the calls repeat but the loop is not cut yet; the `Warning` one when it stops.

Declare `IsReadOnly => true` on any tool that only observes state — it directly buys the model
more room to explore.

### 2. Deduplication

Removes duplicate tool calls **within the same batch**:

```csharp
// LLM returns:
// - calculator(50, 50)
// - weather("Paris")
// - calculator(50, 50)  ← Duplicate!

// Only execute:
// - calculator(50, 50) once
// - weather("Paris")

// The duplicate is dropped before the assistant message is stored, so the
// conversation holds one call and one result per unique call
```

**Log message:**
```
Deduplicated 1 duplicate tool calls from batch of 3
```

### 3. Tool Not Found Handling

If the requested tool is not among the turn's tools (`EffectiveTools`: the agent's common tools, the agent's and the step's, plus `load_skill` when skills need it):

```csharp
// LLM requests: unknown_tool()
// → Error message added to conversation: "Error: Tool 'unknown_tool' not found"
// → No ToolCompletedEvent: the tool never ran
```

The lookup is by `Name`, ignoring case. If the name matches a registered **tag handler**
instead, the message restates that tag's instructions (or, if the tag already ran in the same
response, tells the model the action is done). On a step that offers no tools at all, such as one
with only tags, the result of any call is `Error: No tools available`.

---

## Complete Example with Enrichment

<!-- snippet: name db-tool -->
```csharp
using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Tools.Base;
using AITaskAgent.Observability.Events;
using Microsoft.Extensions.Logging;
using System.Diagnostics;
using System.Text.Json;

// Your data access; any query API will do.
public interface IQueryRunner
{
    Task<IReadOnlyList<object>> QueryAsync(string sql, CancellationToken cancellationToken);
}

public class DatabaseQueryTool : LlmTool
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly IQueryRunner _db;
    
    public DatabaseQueryTool(IQueryRunner db)
    {
        _db = db;
    }

    public override bool IsReadOnly => true;   // SELECT only
    
    public override string Name => "query_database";
    
    public override string Description => 
        "Executes SQL SELECT queries on the database";
    
    protected override BinaryData ParametersSchema => BinaryData.FromString("""
    {
        "type": "object",
        "properties": {
            "query": {
                "type": "string",
                "description": "SQL SELECT query to execute"
            },
            "limit": {
                "type": "integer",
                "description": "Maximum rows to return",
                "default": 100
            }
        },
        "required": ["query"]
    }
    """);
    
    protected override async Task<string> InternalExecuteAsync(
        string argumentsJson,
        PipelineContext context,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var args = JsonSerializer.Deserialize<QueryArgs>(argumentsJson, Json)!;
        
        // Validate query is SELECT only
        if (!args.Query.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Only SELECT queries are allowed");
        }
        
        // Execute query
        var results = await _db.QueryAsync(args.Query, cancellationToken);
        var limited = results.Take(args.Limit ?? 100).ToList();
        
        return JsonSerializer.Serialize(new
        {
            rows = limited,
            count = limited.Count,
            truncated = results.Count > limited.Count
        });
    }
    
    // ENRICHMENT: Add query details to trace
    protected override void EnrichActivityBefore(
        Activity? activity,
        string argumentsJson,
        PipelineContext context)
    {
        var args = JsonSerializer.Deserialize<QueryArgs>(argumentsJson, Json)!;
        activity?.SetTag("db.query", args.Query);
        activity?.SetTag("db.limit", args.Limit ?? 100);
    }
    
    // ENRICHMENT: Add result stats to trace
    protected override void EnrichActivityAfter(
        Activity? activity,
        string result,
        PipelineContext context)
    {
        if (string.IsNullOrEmpty(result)) return;   // the call failed
        var resultObj = JsonSerializer.Deserialize<QueryResult>(result, Json)!;
        activity?.SetTag("db.rows_returned", resultObj.Count);
        activity?.SetTag("db.truncated", resultObj.Truncated);
    }
    
    // ENRICHMENT: Add query to started event
    protected override ToolStartedEvent EnrichStartedEvent(
        ToolStartedEvent baseEvent,
        string argumentsJson,
        PipelineContext context)
    {
        var args = JsonSerializer.Deserialize<QueryArgs>(argumentsJson, Json)!;
        // Keep "parameters", which LlmTool already put there
        var data = baseEvent.AdditionalData is { } existing
            ? new Dictionary<string, object>(existing)
            : new Dictionary<string, object>();
        data["query"] = args.Query;
        data["limit"] = args.Limit ?? 100;
        return baseEvent with { AdditionalData = data };
    }
}

record QueryArgs(string Query, int? Limit = 100);
record QueryResult(List<object> Rows, int Count, bool Truncated);
```

---

## Error Handling

### In InternalExecuteAsync

**Option 1: Throw exceptions** (recommended for system errors):

<!-- snippet: with common -->
<!-- snippet: in abstract partial class EnrichedTool : LlmTool -->
```csharp
protected override async Task<string> InternalExecuteAsync(
    string argumentsJson,
    PipelineContext context,
    ILogger logger,
    CancellationToken cancellationToken)
{
    // LlmTool catches the exception, logs it, sends the error event and re-throws
    if (invalidInput)
        throw new ArgumentException("Invalid input");

    return "ok";
}
```

**Option 2: Return error messages** (for recoverable errors):

<!-- snippet: with common -->
<!-- snippet: in abstract partial class EnrichedTool : LlmTool -->
```csharp
protected override async Task<string> InternalExecuteAsync(
    string argumentsJson,
    PipelineContext context,
    ILogger logger,
    CancellationToken cancellationToken)
{
    if (notFound)
        return "Error: Resource not found";

    // LLM can see the error and potentially retry or adjust
    return "ok";
}
```

### What Happens on Exception

1. Exception is caught by `LlmTool.ExecuteAsync()`
2. Logged once: as an error with its stack trace, or as a warning without it for a `ToolErrorException`
   (an expected failure); a cancellation of the caller is logged at information level
3. Activity status set to `Error` (by `ToolInvoker`)
4. `ToolCompletedEvent` sent with `Success=false`, `ErrorMessage=ex.Message`
5. Metrics recorded: `aitaskagent.tool.executions` (`step.success=false`) and `aitaskagent.tool.duration`
6. Exception is **re-thrown** to caller — `BaseLlmStep` catches it and sends
   `Error executing tool: <message>` to the model as the tool result; the step does not fail
   (except `ToolLoopStopRequestedException`, which ends the tool loop)

When the call outlives its `ExecutionTimeout`, the cancellation is turned into a `TimeoutException`
("Tool '<name>' did not finish within its limit of N s and was cancelled.") and follows the same path:
the model receives it as the call's error. A cancellation of the step itself is not converted and
propagates.

---

## Best Practices

### 1. Keep Tools Focused

❌ **Bad**: One tool does everything
<!-- snippet: skip class shells: the abstract members of LlmTool are elided on purpose -->
```csharp
public class MegaTool : LlmTool
{
    // Handles weather, calculator, database, email, etc.
}
```

✅ **Good**: One tool, one purpose
<!-- snippet: skip class shells: the abstract members of LlmTool are elided on purpose -->
```csharp
public class WeatherTool : LlmTool { }
public class CalculatorTool : LlmTool { }
public class EmailTool : LlmTool { }
```

### 2. Return Structured Data

✅ **Good**: Return JSON for complex data
<!-- snippet: context
using System.Text.Json;
-->
<!-- snippet: in class ToolBody -->
<!-- snippet: in string Result() -->
```csharp
return JsonSerializer.Serialize(new
{
    temperature = 22,
    condition = "sunny",
    humidity = 65
});
```

❌ **Bad**: Return plain text that's hard to parse
<!-- snippet: in class ToolBody -->
<!-- snippet: in string Result() -->
```csharp
return "It's 22 degrees and sunny with 65% humidity";
```

### 3. Validate Input

<!-- snippet: with common db-tool -->
<!-- snippet: in abstract partial class EnrichedTool : LlmTool -->
```csharp
protected override async Task<string> InternalExecuteAsync(
    string argumentsJson,
    PipelineContext context,
    ILogger logger,
    CancellationToken cancellationToken)
{
    QueryArgs? args;
    try
    {
        args = JsonSerializer.Deserialize<QueryArgs>(argumentsJson, Json);
    }
    catch (JsonException ex)
    {
        throw new ArgumentException($"Invalid JSON: {ex.Message}");
    }
    
    ArgumentNullException.ThrowIfNull(args);
    ArgumentException.ThrowIfNullOrWhiteSpace(args.Query);
    
    return "{}";   // ... rest of logic
}
```

### 4. Use Descriptive Schemas

✅ **Good**: Clear descriptions help the LLM
```json
{
    "location": {
        "type": "string",
        "description": "City name, e.g., 'London', 'New York', 'Tokyo'"
    }
}
```

❌ **Bad**: No description
```json
{
    "location": { "type": "string" }
}
```

### 5. Handle Cancellation

<!-- snippet: with common -->
<!-- snippet: in abstract partial class EnrichedTool : LlmTool -->
```csharp
protected override async Task<string> InternalExecuteAsync(
    string argumentsJson,
    PipelineContext context,
    ILogger logger,
    CancellationToken cancellationToken)
{
    // Pass cancellation token to async operations
    var result = await httpClient.GetAsync(url, cancellationToken);
    
    // Check for cancellation in loops
    foreach (var item in items)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // ... process item
    }

    return "done";
}
```

---

## Troubleshooting

### Tool Not Being Called

**Symptoms**: LLM doesn't use your tool even though it should

**Possible causes**:
1. Tool not registered in `AvailableTools` (`ITools`)
2. Tool not assigned to the step's `Tools` collection
3. Tool name/description unclear to LLM
4. JSON schema too complex

**Solutions**:
<!-- snippet: context
IServiceProvider provider = null!;
LlmAgent agent = null!;
string prompt = "";
LlmTool myTool = null!;
-->
```csharp
// 1. Verify registration
var tools = provider.GetRequiredService<ITools>();
if (tools.GetTool("my_tool") is null)
    throw new InvalidOperationException("Tool not registered!");

// 2. Verify assigned to the step
var step = new BaseLlmStep<LlmStringStepResult, LlmStringStepResult>("Agent", agent, prompt)
{
    Tools = [myTool]
};
```

<!-- snippet: with common -->
<!-- snippet: in abstract partial class EnrichedTool : LlmTool -->
```csharp
// 3. Improve description, and add behavioural guidance
public override string Description =>
    "Gets current weather for ANY city in the world.";

public override string? UsageGuidelines =>
    "Use this whenever the user asks about temperature, conditions, or forecast.";
```

`UsageGuidelines` is an optional `ITool` member injected into the **system prompt** (unlike
`Description`, which goes into the `ToolDefinition`; when `UsageGuidelines` is `null` the system
prompt repeats `Description`), so it is the right place for "when should I reach for this" guidance.

### Infinite Loop / Max Iterations Exceeded

**Symptoms**: `ToolIterationLimitExceededException: Maximum tool iterations (5) exceeded`

**Possible causes**:
1. Tool returns incomplete/invalid data
2. LLM doesn't understand tool result format
3. Tool has a bug and always fails

**Solutions**:
<!-- snippet: context
using System.Text.Json;
-->
<!-- snippet: in class ToolBody -->
<!-- snippet: in string Result(object actualData, bool success, string result, string errorMessage, LlmAgent agent, string prompt) -->
```csharp
// 1. Return complete, structured data
return JsonSerializer.Serialize(new
{
    success = true,
    data = actualData,
    message = "Operation completed successfully"
});

// 2. Add clear success indicators
if (success)
    return $"SUCCESS: {result}";
else
    return $"ERROR: {errorMessage}";

// 3. Increase limit temporarily for debugging
var step = new BaseLlmStep<LlmStringStepResult, LlmStringStepResult>("Agent", agent, prompt)
{
    MaxToolIterations = 10
};
```

To end with an answer instead of an exception, set the step's `OnToolLimit` hook and return
`ToolLimitDecision.FinalAnswer(prompt)`: the step asks the model once more, without tools. See
[LLM Steps](llm-steps.md#hooks).

### Tool Called Multiple Times with Same Arguments

**Symptoms**: Logs show "Deduplicated X duplicate tool calls"

**Cause**: LLM is requesting the same tool multiple times in one response

**This is normal** - the framework handles it automatically by dropping the duplicate calls
(same normalised name + arguments) before running the batch and before storing the assistant
message, so each unique call runs once and gets one result.

**No action needed** unless it happens excessively (indicates LLM confusion).

---

## See Also

- [Tools Guide](tools.md) - Basic tool usage
- [Custom Tools](../extensibility/custom-tools.md) - Creating custom tools
- [Event System](event-system.md) - Observability events
- [OpenTelemetry](opentelemetry.md) - Metrics and traces
- [LLM Steps](llm-steps.md#hooks) - `OnToolLimit` and the other step hooks
- [Tag Handlers](tag-handlers.md) - In-text actions and how they count as progress for the repeat detector
