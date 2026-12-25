# Tools

## Overview

Tools are functions that LLMs can call to perform actions or get information. The framework provides two ways to create tools:

1. **`LlmTool` (Recommended)** - Abstract base class with automatic observability
2. **`ITool`** - Interface for full control

![The tool loop and its exits: final answer, iteration cap, repetition cut, tool stop request and suspension for input](../assets/images/tool-invocation-loop.png)

<!-- Source: docs/assets/diagrams/tool-invocation-loop.excalidraw -->

> [!TIP]
> For advanced topics including recursive execution, observability enrichment, and best practices, see the [Tools Advanced Guide](tools-advanced.md).

---

## Quick Start with LlmTool

The recommended way to create tools is by extending `LlmTool`:

<!-- snippet: name weather-tool -->
```csharp
using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Tools.Base;
using Microsoft.Extensions.Logging;
using System.Text.Json;

public class WeatherTool : LlmTool
{
    public override string Name => "get_weather";
    
    public override string Description => 
        "Gets current weather for a location";
    
    protected override BinaryData ParametersSchema => BinaryData.FromString("""
    {
        "type": "object",
        "properties": {
            "location": {
                "type": "string",
                "description": "City name, e.g. 'London'"
            }
        },
        "required": ["location"]
    }
    """);
    
    protected override async Task<string> InternalExecuteAsync(
        string argumentsJson,
        PipelineContext context,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var args = JsonSerializer.Deserialize<WeatherArgs>(argumentsJson,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var weather = await FetchWeatherAsync(args.Location, cancellationToken);
        return JsonSerializer.Serialize(weather);
    }

    // Your weather source goes here.
    private static Task<object> FetchWeatherAsync(string location, CancellationToken cancellationToken) =>
        Task.FromResult<object>(new { location, temperatureC = 18 });
}

record WeatherArgs(string Location);
```

**Benefits of `LlmTool`**:
- ✅ Automatic observability (traces, metrics, events)
- ✅ Template Method pattern for consistency
- ✅ Enrichment hooks for custom telemetry
- ✅ Error handling built-in

---

## Implementing `ITool` Directly

`ITool` also has an optional `UsageGuidelines` property (`string?`, `null` by default): behavioural guidance
on when and how to use the tool, injected into the system prompt. The example below does not override it.

<!-- snippet: name calculator-tool -->
```csharp
using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Tools.Abstractions;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

public class CalculatorTool : ITool
{
    public string Name => "calculator";
    public string Description => "Performs basic arithmetic operations";

    // Pure computation, no side effects — see "Read-only tools" below
    public bool IsReadOnly => true;
    
    public ToolDefinition GetDefinition() => new()
    {
        Name = Name,
        Description = Description,
        // ToolDefinition carries the schema as a JSON string (required)
        ParametersJsonSchema = JsonConvert.SerializeObject(new
        {
            type = "object",
            properties = new
            {
                operation = new { type = "string", @enum = new[] { "add", "subtract", "multiply", "divide" } },
                a = new { type = "number", description = "First operand" },
                b = new { type = "number", description = "Second operand" }
            },
            required = new[] { "operation", "a", "b" }
        })
    };
    
    public async Task<string> ExecuteAsync(
        string argumentsJson,
        PipelineContext context,
        string stepName,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var args = JsonConvert.DeserializeObject<CalculatorArgs>(argumentsJson);
            
            var result = args.Operation switch
            {
                "add" => args.A + args.B,
                "subtract" => args.A - args.B,
                "multiply" => args.A * args.B,
                "divide" => args.B != 0 ? args.A / args.B : throw new DivideByZeroException(),
                _ => throw new ArgumentException($"Unknown operation: {args.Operation}")
            };
            
            logger.LogInformation("Calculator: {A} {Op} {B} = {Result}", 
                args.A, args.Operation, args.B, result);
            
            return result.ToString();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Calculator tool failed");
            return $"Error: {ex.Message}";
        }
    }
    
    private record CalculatorArgs(string Operation, double A, double B);
}
```

## Summary of a result

When a step keeps its tool traffic summarized between turns (`ToolResultRetention.Summarize`, see [Conversation](conversation.md#tool-result-retention)), each consumed result is replaced by `SummarizeResult(argumentsJson, result)`. The default gives the name, the bounded arguments, the size and the start of the result; override it to keep what matters in one line:

<!-- snippet: context
abstract partial class OrdersTool : LlmTool
{
    static int CountOf(string result) => result.Length;
}
-->
<!-- snippet: in abstract partial class OrdersTool : LlmTool -->
```csharp
public override string SummarizeResult(string argumentsJson, string result) => $"read_orders → {CountOf(result)} orders";
```

## Read-only tools

`ITool` declares:

```csharp
bool IsReadOnly => false;   // assume side effects unless the tool says otherwise
```

The tool-calling loop in `BaseLlmStep` uses it to decide how much repetition to tolerate. Calls
are compared by a normalised key (name + arguments):

| Calls | When the loop is cut |
|-------|----------------------|
| A call to an `IsReadOnly = true` tool | Its key appears in 3 of the last 10 iterations (this one included), consecutive or not |
| A batch with any mutating call | The same set of calls repeats on consecutive iterations a 2nd time (1 repeat allowed) |

An iteration whose response executed an action tag counts as progress: read-only occurrences are
only counted from the last such iteration on. When the guard fires, the step does not fail: the
response is turned into a final answer telling the model why it was cut off. A tool can also end
the loop itself by throwing `ToolLoopStopRequestedException`; its message becomes the tool result
and the final answer. `MaxToolIterations` (default 5) is the hard backstop: reaching it returns a
failed result with `ToolIterationLimitExceededException`. To ask the model for a final answer instead
of failing (or of accepting the cut response), set the step's `OnToolLimit` hook; see
[LLM Steps](llm-steps.md#hooks).

Re-reading the same file can be legitimate exploration; repeating a write with identical arguments
cannot. The flag is declared per tool rather than inferred from a list of known names, so the
framework stays independent of any particular tool package.

## Execution timeout

Every `LlmTool` call runs under a time limit. `ExecutionTimeout` (a virtual, settable `TimeSpan?`) sets it
per tool; when it is `null` (the default) the limit is `AITaskAgent:Timeouts:DefaultToolTimeout`, read
from the context's service provider, whose default is `Timeout.InfiniteTimeSpan` (no limit); there is
no limit either when the options are not registered. Zero, a negative
value or `Timeout.InfiniteTimeSpan` means no limit for that tool.

<!-- snippet: with weather-tool -->
```csharp
var weather = new WeatherTool { ExecutionTimeout = TimeSpan.FromSeconds(30) };
```

When the limit fires, the cancellation token passed to `InternalExecuteAsync` is cancelled and the call
fails with a `TimeoutException`. The tool loop returns that error to the model as the call's result,
and the step goes on: the step itself is not cancelled. A tool that does not observe its token is not
cut, so pass the token to every I/O call. Tools that implement `ITool` directly get no limit from the
framework.

## Pausing for a human

`SuspendTool` and its ready-made subclass `RequestUserInputTool` let the model pause the execution and
ask the user something; the run resumes when the answer arrives. See
[Human-in-the-loop](human-in-the-loop.md). For providers that do not run the framework's tools, the
same request exists as a tag (`RequestUserInputTagHandler`); see [Tag Handlers](tag-handlers.md).

## Using Tools in an LLM Step

<!-- snippet: with weather-tool -->
<!-- snippet: context
LlmEnvironment env = null!;
sealed class CalculatorTool : LlmTool
{
    public override string Name => "calculator";
    public override string Description => "Performs arithmetic";
    protected override BinaryData ParametersSchema => BinaryData.FromString("{}");
    protected override Task<string> InternalExecuteAsync(string argumentsJson, PipelineContext context, ILogger logger, CancellationToken cancellationToken) => Task.FromResult("");
}
sealed class WebSearchTool : LlmTool
{
    public override string Name => "web_search";
    public override string Description => "Searches the web";
    protected override BinaryData ParametersSchema => BinaryData.FromString("{}");
    protected override Task<string> InternalExecuteAsync(string argumentsJson, PipelineContext context, ILogger logger, CancellationToken cancellationToken) => Task.FromResult("");
}
-->
```csharp
var step = new BaseLlmStep<LlmStringStepResult, LlmStringStepResult>(
    name: "Assistant",
    agent: env.GetAgent("default"),
    prompt: "{{ input }}")
{
    Tools = [new CalculatorTool(), new WebSearchTool(), new WeatherTool()]
};
```

`Tools` holds the step's own tools; the model is offered `EffectiveTools`: the agent's common tools, the agent's own and
the step's, one per name (the step's win). `TemplateLlmStep` and `IntentionAnalyzerStep` also accept an
`IList<string>` of tool **names** for the step's own, resolved through `AvailableTools.Instance.GetTools(...)`. A name that is not registered is left out and `TemplateLlmStep` logs a
warning naming it on the step's first run.

`YamlLlmStep` resolves its tool names without static state, from the service provider the step was
created with: first the `ITool` services, then the `ITools` registry, then the `ToolAlias` services (a
bare name wins over an alias). A name that is not available throws `InvalidOperationException`, listing
the available ones.

Qualified aliases of the form `Source:name` are not created by the framework: the host (the workflow
designer, in `Samples/WorkflowDesigner.Core/Engine/EngineTools.cs`) registers them as `ToolAlias`
services. The name the model sees is still `ITool.Name`.

Requested calls (duplicates within one response removed) are matched against the turn's tools
(`EffectiveTools`, plus `load_skill` when skills need it) by `Name`, ignoring case, and run one after
another. An unknown name, or an exception thrown by the tool, is reported back to the model as the
tool message (`Error: Tool '...' not found` / `Error executing tool: ...`); it does not fail the step.

## Tool Registry: `ITools` / `AvailableTools`

`IToolRegistry` / `ToolRegistry` are gone. The registry contract is `ITools`, implemented by
`AvailableTools`, which also exposes a process-wide `AvailableTools.Instance`.

```csharp
public interface ITools
{
    void Register(ITool tool);
    ITool? GetTool(string name);
    IReadOnlyList<ITool> GetTools(params string[] names);
    IReadOnlyList<ITool> GetAllTools(string? moduleName = null);
}
```

`AddAITaskAgent()` registers `ITools` as `AvailableTools.Instance`. `UseAITaskAgent()` then walks
every `ITool` registered in DI and calls `Register` on it:

<!-- snippet: with calculator-tool -->
<!-- snippet: context
IServiceCollection services = null!;
sealed class WebSearchTool : LlmTool
{
    public override string Name => "web_search";
    public override string Description => "Searches the web";
    protected override BinaryData ParametersSchema => BinaryData.FromString("{}");
    protected override Task<string> InternalExecuteAsync(string argumentsJson, PipelineContext context, ILogger logger, CancellationToken cancellationToken) => Task.FromResult("");
}
-->
```csharp
// Registration
services.AddSingleton<ITool, CalculatorTool>();
services.AddSingleton<ITool, WebSearchTool>();
services.AddAITaskAgent();

var provider = services.BuildServiceProvider();
provider.UseAITaskAgent();          // pushes both tools into AvailableTools.Instance

// Retrieval
var tools = provider.GetRequiredService<ITools>();
var calculator = tools.GetTool("calculator");
var subset = tools.GetTools("calculator", "web_search");
var all = tools.GetAllTools();
```

## Observability

The step's tool loop runs every tool through `ToolInvoker`, so the metrics and the trace below are
recorded for any `ITool`. The **events** are not: `ToolStartedEvent` / `ToolCompletedEvent` are sent by
`LlmTool.ExecuteAsync` (and by `McpToolWrapper`), so a type that implements `ITool` directly sends no
tool events unless it raises them itself.

### Events

| Event | When | Properties |
|-------|------|------------|
| `ToolStartedEvent` | Before tool execution | StepName, ToolName, CorrelationId, AdditionalData["parameters"] |
| `ToolCompletedEvent` | After execution (success or error) | ToolName, Success, Duration, ErrorMessage, AdditionalData["parameters"] (+ ["result"] on success) |

Both events also have `Display`, the text the tool wants shown, rendered from its `DisplayStart` / `DisplayEnd`
templates (properties of `LlmTool` and `McpToolWrapper`) or from the host's `IDisplayTextProvider` by tool name:

<!-- snippet: context
LlmTool tool = null!;
-->
```csharp
tool.DisplayStart = "Querying {{ args.table }}";                       // args: the call arguments (JSON parsed)
tool.DisplayEnd   = "{{ tool }}: {{ result.rows }} rows ({{ durationMs }} ms)";   // result, success, error, durationMs
```

The model, limits and guarantees (never throws, 500 characters, no includes) are in
[Display text](event-system.md#display-text).

<!-- snippet: context
IEventChannel eventChannel = null!;
-->
```csharp
using var subscription = eventChannel.Subscribe(async (evt, ct) =>
{
    if (evt is ToolCompletedEvent e)
    {
        Console.WriteLine($"Tool {e.ToolName}: {(e.Success ? "OK" : e.ErrorMessage)}");
        Console.WriteLine($"Duration: {e.Duration.TotalMilliseconds}ms");
    }
});
```

### Metrics

These metrics are recorded for every tool an LLM step runs, whatever it derives from:

| Metric | Type | Dimensions |
|--------|------|------------|
| `aitaskagent.tool.executions` | Counter | tool.name, step.success |
| `aitaskagent.tool.duration` | Histogram | tool.name |

### Traces

OpenTelemetry activities are created for each tool execution:

- **Activity Name**: `Tool.{Name}`
- **Tags**: tool.name, step.name, correlation.id, tool.duration_ms, tool.success

See [Tools Advanced Guide](tools-advanced.md#automatic-observability) for enrichment hooks.

---

## Best Practices

1. **Keep tools focused** - One tool, one purpose
2. **Return strings** - LLMs work with text
3. **Handle errors** - Return clear error messages; a thrown exception is caught by the step and sent to the model as `Error executing tool: <message>`
4. **Log execution** - Use the provided logger
5. **Document parameters** - Clear descriptions help LLMs

## See also

- [Tools Advanced](tools-advanced.md)
- [Custom Tools](../extensibility/custom-tools.md)
- [Tag Handlers](tag-handlers.md): in-text actions as an alternative to tools
- [LLM Steps](llm-steps.md)
