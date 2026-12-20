# Custom Tools

## Overview

Create tools that LLMs can invoke to perform actions. You can use `LlmTool` (recommended) for automatic observability or implement `ITool` directly for full control.

---

## Using LlmTool (Recommended)

`LlmTool` provides automatic observability and the Template Method pattern.

### Basic Example

```csharp
using AITaskAgent.LLM.Tools.Base;
using System.Text.Json;

public class WeatherTool : LlmTool
{
    public override string Name => "get_weather";
    public override string Description => "Gets current weather for a location";
    
    protected override BinaryData ParametersSchema => BinaryData.FromString("""
    {
        "type": "object",
        "properties": {
            "location": { 
                "type": "string", 
                "description": "City name, e.g., 'London'" 
            },
            "units": { 
                "type": "string", 
                "enum": ["celsius", "fahrenheit"],
                "description": "Temperature units"
            }
        },
        "required": ["location"]
    }
    """);
    
    // A tool that only reads state should say so - see "Read-only tools" below.
    public override bool IsReadOnly => true;
    
    protected override async Task<string> InternalExecuteAsync(
        string argumentsJson,
        PipelineContext context,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var args = JsonSerializer.Deserialize<WeatherArgs>(argumentsJson);
        
        // Call weather API
        var weather = await FetchWeatherAsync(args.Location, args.Units, cancellationToken);
        
        return JsonSerializer.Serialize(weather);
    }
    
    private record WeatherArgs(string Location, string? Units = "celsius");
}
```

`LlmTool.ExecuteAsync` is the Template Method: it opens the OpenTelemetry activity, emits
`tool.started` / `tool.completed`, records metrics, and calls `InternalExecuteAsync` in between.
Exceptions thrown from `InternalExecuteAsync` are logged and re-thrown, after the completed event
has been emitted with `Success = false`.

---

## Read-only tools

`ITool.IsReadOnly` defaults to `false`: assume a tool has side effects unless it declares
otherwise. Declaring it matters because the tool-calling loop uses it to decide how much repetition
to tolerate.

`BaseLlmStep` watches the tool calls (name plus normalized arguments) of the last 10 iterations
and cuts the loop with one of two rules:

| Calls | Cut when |
|---|---|
| A read-only call | The same call appears in 3 of the last 10 iterations (this one included), consecutive or not |
| A set with at least one non-read-only call | The same set is requested 3 iterations in a row (second repetition) |

An iteration whose response executed an in-text tag (a note, a file write...) counts as progress:
read-only occurrences only count from the last such iteration on. Re-reading the same file can be
legitimate exploration; repeating a write with identical arguments means the model is stuck. When a
rule fires the step does not fail and does not call the model again: the tool calls are dropped and
that turn becomes the final answer, keeping its text or, if it had none, a message explaining the
cut. The candidate is marked with `LlmResponse.ToolLoopStopMessage` (and the step result with
`LlmStepResult.ToolLoopStopMessage`) so a derived step can tell the cut from a real answer. A tool
can also end the loop itself by throwing `ToolLoopStopRequestedException`.

```csharp
public class ReadFileTool : LlmTool
{
    public override string Name => "read_file";
    public override string Description => "Reads a text file";
    public override bool IsReadOnly => true;    // cut on the 3rd identical read within 10 iterations
    // ...
}

public class WriteFileTool : LlmTool
{
    public override string Name => "write_file";
    public override string Description => "Writes a text file";
    // IsReadOnly stays false: cut when the same call set comes 3 iterations in a row
}
```

The decision is per tool, not per name list, so the framework stays independent of any particular
tool package.

### UsageGuidelines

`ITool.UsageGuidelines` is optional behavioural guidance injected into the **system prompt**, as
opposed to `Description`, which travels in the `ToolDefinition` handed to the model.

```csharp
public override string? UsageGuidelines =>
    "Call read_file before proposing an edit. Never guess file contents.";
```

### With Observability Enrichment

Add custom telemetry data using enrichment hooks:

```csharp
public class WeatherTool : LlmTool
{
    // ... Name, Description, ParametersSchema, InternalExecuteAsync ...
    
    // Add custom tags BEFORE execution
    protected override void EnrichActivityBefore(
        Activity? activity,
        string argumentsJson,
        PipelineContext context)
    {
        var args = JsonSerializer.Deserialize<WeatherArgs>(argumentsJson);
        activity?.SetTag("weather.location", args.Location);
        activity?.SetTag("weather.unit", args.Units ?? "celsius");
    }
    
    // Add custom tags AFTER execution
    protected override void EnrichActivityAfter(
        Activity? activity,
        string result,
        PipelineContext context)
    {
        if (string.IsNullOrEmpty(result)) return;   // the call failed: result is empty
        var weather = JsonSerializer.Deserialize<WeatherResult>(result);
        activity?.SetTag("weather.temperature", weather.Temp);
        activity?.SetTag("weather.condition", weather.Condition);
    }
    
    // Enrich started event
    protected override ToolStartedEvent EnrichStartedEvent(
        ToolStartedEvent baseEvent,
        string argumentsJson,
        PipelineContext context)
    {
        // Keep "parameters", which LlmTool already put there, and add to it.
        var data = baseEvent.AdditionalData is { } existing
            ? new Dictionary<string, object>(existing)
            : new Dictionary<string, object>();
        data["location"] = JsonSerializer.Deserialize<WeatherArgs>(argumentsJson).Location;
        return baseEvent with { AdditionalData = data };
    }
}
```

`EnrichActivityAfter` and `EnrichCompletedEvent` also run when the call failed, with an empty `result`:
an enrichment that parses the result must check for that, or its own exception replaces the tool's.

### Time limit

Each call of an `LlmTool` is limited by `ExecutionTimeout` (or, when it is `null`, by
`AITaskAgent:Timeouts:DefaultToolTimeout`, which defaults to no limit). When the limit fires, the token
passed to `InternalExecuteAsync` is cancelled and the call fails with a `TimeoutException` that the model
receives as the call's error. Pass the token to every I/O call, or the limit cannot cut the tool. See
[Tools](../guides/tools.md#execution-timeout).

---

## Implementing ITool

```csharp
using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Tools.Abstractions;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

public class WeatherTool : ITool
{
    public string Name => "get_weather";
    public string Description => "Gets current weather for a location";
    public bool IsReadOnly => true;
    
    // ParametersJsonSchema is a JSON Schema *string*, not an object graph.
    public ToolDefinition GetDefinition() => new()
    {
        Name = Name,
        Description = Description,
        ParametersJsonSchema = """
        {
            "type": "object",
            "properties": {
                "location": { "type": "string", "description": "City name, e.g., 'London'" },
                "units": {
                    "type": "string",
                    "enum": ["celsius", "fahrenheit"],
                    "description": "Temperature units"
                }
            },
            "required": ["location"]
        }
        """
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
            var args = JsonConvert.DeserializeObject<WeatherArgs>(argumentsJson);
            
            logger.LogInformation("Fetching weather for {Location}", args.Location);
            
            // Call weather API
            var weather = await FetchWeatherAsync(args.Location, args.Units, cancellationToken);
            
            return JsonConvert.SerializeObject(weather);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Weather fetch failed");
            return $"Error: {ex.Message}";
        }
    }
    
    private record WeatherArgs(string Location, string? Units = "celsius");
}
```

## Tool with Dependencies

Use constructor injection:

```csharp
public class DatabaseTool(IDbConnection db, ILogger<DatabaseTool> logger) : ITool
{
    public string Name => "query_database";
    public string Description => "Executes SQL SELECT queries";
    
    public bool IsReadOnly => true;   // SELECT only, enforced below
    
    public ToolDefinition GetDefinition() => new()
    {
        Name = Name,
        Description = Description,
        ParametersJsonSchema = """
        {
            "type": "object",
            "properties": {
                "query": { "type": "string", "description": "SQL SELECT query" }
            },
            "required": ["query"]
        }
        """
    };
    
    public async Task<string> ExecuteAsync(
        string argumentsJson,
        PipelineContext context,
        string stepName,
        ILogger _,
        CancellationToken cancellationToken = default)
    {
        var args = JsonConvert.DeserializeObject<QueryArgs>(argumentsJson);
        
        // Validate query is SELECT only
        if (!args.Query.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
        {
            return "Error: Only SELECT queries allowed";
        }
        
        var results = await db.QueryAsync(args.Query, cancellationToken);
        return JsonConvert.SerializeObject(results);
    }
    
    private record QueryArgs(string Query);
}
```

## Registration

### Manual

Any `BaseLlmStep` exposes a settable `Tools` collection:

```csharp
var step = new BaseLlmStep<LlmStringStepResult, LlmStringStepResult>("Assistant", agent, prompt)
{
    Tools = [new WeatherTool(), new DatabaseTool(db, logger)]
};
```

An `LlmAgent` can also carry `Tools`: a step that runs as that agent offers them together with its own
(`BaseLlmStep.EffectiveTools`; by name, the step's win).

### Via the registry

`IToolRegistry`/`ToolRegistry` were replaced by `ITools`/`AvailableTools`. `AvailableTools` is
registered as `ITools` by `AddAITaskAgent()`, using the process-wide `AvailableTools.Instance`, and
`UseAITaskAgent()` registers into it every `ITool` resolvable from DI.

```csharp
services.AddSingleton<ITool, WeatherTool>();
services.AddSingleton<ITool, DatabaseTool>();
services.AddAITaskAgent();

var provider = services.BuildServiceProvider();
provider.UseAITaskAgent();     // copies the ITool registrations into AvailableTools.Instance
```

Or register directly:

```csharp
AvailableTools.Instance.Register(new WeatherTool());
```

Reading back:

```csharp
var tools = serviceProvider.GetRequiredService<ITools>();

ITool? one           = tools.GetTool("get_weather");         // case-insensitive
IReadOnlyList<ITool> some = tools.GetTools("get_weather", "query_database");
IReadOnlyList<ITool> all  = tools.GetAllTools();
IReadOnlyList<ITool> mine = tools.GetAllTools("MyApp.Tools"); // filter by declaring assembly
```

`GetAllTools(moduleName)` matches the assembly name of the tool's own type, which is how tool packs
such as `FileTools` or `McpIntegration` are selected as a group.

`ITools` also has `Register(ITool tool)`, which `AvailableTools` implements.

Steps that take tool **names** resolve them in two different ways:

- `TemplateLlmStep` (and `IntentionAnalyzerStep`, which derives from it) reads the static
  `AvailableTools.Instance` in its constructor, so those tools must be registered before the step is constructed. A
  name the registry does not have is left out, with a warning logged on the step's first run.
- `YamlLlmStep` (`type: LlmStep` with `tools:`) does not read the static registry. `ResolveTools()` looks each name up,
  ignoring case, in the provider the step was created with: first the `ITool` services, then the `ITools` registry, then the
  `ToolAlias` services. The first match wins, so a bare tool name beats an alias of the same name.
  A name nobody provides fails with an error that lists the available ones.

`ToolAlias(string Name, ITool Tool)` is a record that makes an existing tool reachable under another name. The framework only
resolves them; the qualified `Source:name` aliases are created by the workflow designer
(`Samples/WorkflowDesigner.Core/Engine/EngineTools.cs`), not by the framework.

### From an extension

An `IExtension` registers tools on its `IExtensionBuilder` with the typed helpers of
`ExtensionBuilderToolExtensions`: `AddTool<TTool>()` (a class with a public parameterless constructor, one instance per
engine), `AddTool(ITool)` (a shared instance), `AddToolSource(IToolSource)` and `AddToolsFromAssembly(Assembly)` (every public
`ITool` class with a parameterless constructor and every public `IToolSource` of the assembly). An `IToolSource` is
`IEnumerable<ITool> Create(PluginContext context)`: the host calls it once per engine with the plugin's folder and
configuration section.

## Testing Tools

```csharp
[Fact]
public async Task WeatherTool_ReturnsWeather()
{
    // Arrange
    var tool = new WeatherTool();
    var context = new PipelineContext();
    var logger = NullLogger.Instance;
    
    // Act
    var result = await tool.ExecuteAsync(
        "{\"location\":\"London\"}",
        context,
        "TestStep",
        logger,
        CancellationToken.None);
    
    // Assert
    Assert.Contains("temperature", result);
}
```

`ExecuteAsync` sends `ToolStartedEvent` / `ToolCompletedEvent` through the context and reads the default
tool timeout from `context.ServiceProvider`. A bare `PipelineContext` like the one above has an empty
service provider, so only the tool's own `ExecutionTimeout` applies.

## See also

- [Tools](../guides/tools.md) and [Tools Advanced](../guides/tools-advanced.md)
- [Tag Handlers](../guides/tag-handlers.md): in-text actions as an alternative to tools
- [Human-in-the-loop](../guides/human-in-the-loop.md): `SuspendTool` and `RequestUserInputTool`
