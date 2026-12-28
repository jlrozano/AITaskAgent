# Custom Tools

## Overview

Create tools that LLMs can invoke to perform actions. You can use `LlmTool` (recommended) for automatic observability or implement `ITool` directly for full control.

---

## Using LlmTool (Recommended)

`LlmTool` provides automatic observability and the Template Method pattern.

### Basic Example

<!-- snippet: name llm-weather-tool -->
```csharp
using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Tools.Base;
using Microsoft.Extensions.Logging;
using System.Text.Json;

public partial class WeatherTool : LlmTool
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
        // JsonSerializerOptions.Web: the model sends "location", and System.Text.Json is case-sensitive by default.
        var args = JsonSerializer.Deserialize<WeatherArgs>(argumentsJson, JsonSerializerOptions.Web)!;
        
        // Call weather API
        var weather = await FetchWeatherAsync(args.Location, args.Units, cancellationToken);
        
        return JsonSerializer.Serialize(weather, JsonSerializerOptions.Web);
    }
    
    private record WeatherArgs(string Location, string? Units = "celsius");
    private record WeatherResult(string Location, double Temp, string Condition);

    // Placeholder for your weather API client.
    private static Task<WeatherResult> FetchWeatherAsync(string location, string? units, CancellationToken cancellationToken)
        => Task.FromResult(new WeatherResult(location, 21.5, "sunny"));
}
```

`LlmTool.ExecuteAsync` is the Template Method: through `ToolInvoker` it opens the OpenTelemetry activity (or joins
the one the caller already opened for the call) and records metrics, emits `tool.started` / `tool.completed`, and calls
`InternalExecuteAsync` in between.
Exceptions thrown from `InternalExecuteAsync` are logged and re-thrown, after the completed event
has been emitted with `Success = false`; a `ToolLoopStopRequestedException` with `IsExpected = true` is
re-thrown too, but reported as a successful call with its message as the result.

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
rule fires the step does not fail and does not call the model again (unless an `onToolLimit` hook asks for one last
answer): the tool calls are dropped and
that turn becomes the final answer, keeping its text or, if it had none, a message explaining the
cut. The candidate is marked with `LlmResponse.ToolLoopStopMessage` (and the step result with
`LlmStepResult.ToolLoopStopMessage`) so a derived step can tell the cut from a real answer. A tool
can also end the loop itself by throwing `ToolLoopStopRequestedException`.

```csharp
public abstract class ReadFileTool : LlmTool
{
    public override string Name => "read_file";
    public override string Description => "Reads a text file";
    public override bool IsReadOnly => true;    // cut on the 3rd identical read within 10 iterations
    // ParametersSchema and InternalExecuteAsync left out (hence abstract)
}

public abstract class WriteFileTool : LlmTool
{
    public override string Name => "write_file";
    public override string Description => "Writes a text file";
    // IsReadOnly stays false: cut when the same call set comes 3 iterations in a row
    // ParametersSchema and InternalExecuteAsync left out (hence abstract)
}
```

The decision is per tool, not per name list, so the framework stays independent of any particular
tool package.

### UsageGuidelines

`ITool.UsageGuidelines` is optional behavioural guidance injected into the **system prompt**, as
opposed to `Description`, which travels in the `ToolDefinition` handed to the model. When a step offers tools,
`BaseLlmStep` adds one line per tool to the system prompt (`- **name**: ...`) with its `UsageGuidelines`, or its
`Description` when it has none.

<!-- snippet: in abstract class X : LlmTool -->
```csharp
public override string? UsageGuidelines =>
    "Call read_file before proposing an edit. Never guess file contents.";
```

### With Observability Enrichment

Add custom telemetry data using enrichment hooks:

<!-- snippet: with llm-weather-tool -->
```csharp
using AITaskAgent.Observability.Events;   // ToolStartedEvent
using System.Diagnostics;                  // Activity

public partial class WeatherTool : LlmTool
{
    // ... Name, Description, ParametersSchema, InternalExecuteAsync, WeatherArgs, WeatherResult as above ...
    
    // Add custom tags BEFORE execution
    protected override void EnrichActivityBefore(
        Activity? activity,
        string argumentsJson,
        PipelineContext context)
    {
        var args = JsonSerializer.Deserialize<WeatherArgs>(argumentsJson, JsonSerializerOptions.Web)!;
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
        var weather = JsonSerializer.Deserialize<WeatherResult>(result, JsonSerializerOptions.Web)!;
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
        data["location"] = JsonSerializer.Deserialize<WeatherArgs>(argumentsJson, JsonSerializerOptions.Web)!.Location;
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

<!-- snippet: name weather-tool -->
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
            var args = JsonConvert.DeserializeObject<WeatherArgs>(argumentsJson)!;
            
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

    // Placeholder for your weather API client.
    private static Task<object> FetchWeatherAsync(string location, string? units, CancellationToken cancellationToken)
        => Task.FromResult<object>(new { location, temperature = 21.5, units });
}
```

## Tool with Dependencies

Use constructor injection:

<!-- snippet: name database-tool -->
<!-- snippet: with weather-tool -->
<!-- snippet: context
// Stands for the data access library of your choice (Dapper, EF Core, ...).
static class DbConnectionExtensions
{
    public static Task<IEnumerable<object>> QueryAsync(this IDbConnection db, string sql, CancellationToken cancellationToken) =>
        Task.FromResult<IEnumerable<object>>([]);
}
-->
```csharp
using System.Data;   // plus the usings of the previous example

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
        var args = JsonConvert.DeserializeObject<QueryArgs>(argumentsJson)!;
        
        // Validate query is SELECT only
        if (!args.Query.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
        {
            return "Error: Only SELECT queries allowed";
        }
        
        // Illustrative: IDbConnection has no QueryAsync; use your data access library (Dapper, EF Core, ...) here.
        var results = await db.QueryAsync(args.Query, cancellationToken);
        return JsonConvert.SerializeObject(results);
    }
    
    private record QueryArgs(string Query);
}
```

## Registration

### Manual

Any `BaseLlmStep` exposes a settable `Tools` collection:

<!-- snippet: with database-tool -->
<!-- snippet: context
LlmAgent agent = null!;
string prompt = "";
IDbConnection db = null!;
ILogger<DatabaseTool> logger = null!;
-->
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

<!-- snippet: with database-tool -->
<!-- snippet: context
IServiceCollection services = new ServiceCollection();
IDbConnection db = null!;
-->
```csharp
// A bare ServiceCollection has neither configuration nor logging; a host builder registers both.
services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddJsonFile("appsettings.json").Build());
services.AddLogging();
services.AddSingleton<IDbConnection>(db);   // your connection: DatabaseTool asks for it

services.AddSingleton<ITool, WeatherTool>();
services.AddSingleton<ITool, DatabaseTool>();
services.AddAITaskAgent();

var provider = services.BuildServiceProvider();
provider.UseAITaskAgent();     // copies the ITool registrations into AvailableTools.Instance
```

Or register directly:

<!-- snippet: with weather-tool -->
```csharp
AvailableTools.Instance.Register(new WeatherTool());
```

Reading back:

<!-- snippet: context
IServiceProvider serviceProvider = null!;
-->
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
- `YamlLlmStep` (`type: LlmStep` with `tools:`) resolves through the service provider the step was created with: `ResolveTools()`
  looks each name up, ignoring case, first in the `ITool` services, then in the `ITools` registry (the one `AddAITaskAgent()`
  registers is `AvailableTools.Instance`), then in the `ToolAlias` services. The first match wins, so a bare tool name beats an alias of the same name.
  A name nobody provides fails with an error that lists the available ones.

`ToolAlias(string Name, ITool Tool)` is a record that makes an existing tool reachable under another name. The framework only
resolves them; the qualified `Source:name` aliases are created by the workflow designer
(`Samples/WorkflowDesigner.Core/Engine/EngineTools.cs` and, for plugin tools, `Plugins/PluginWiring.cs`), not by the
framework.

### From an extension

An `IExtension` registers tools on its `IExtensionBuilder` with the typed helpers of
`ExtensionBuilderToolExtensions`: `AddTool<TTool>()` (a class with a public parameterless constructor, one instance per
engine), `AddTool(ITool)` (a shared instance), `AddToolSource(IToolSource)` and `AddToolsFromAssembly(Assembly)` (every public
concrete `ITool` class with a public parameterless constructor, one instance per engine, and every public `IToolSource`
with one, created once at registration). An `IToolSource` is
`IEnumerable<ITool> Create(PluginContext context)`. The framework registers the source but never calls `Create`: the
application does, once per engine, with the plugin's folder and configuration section, and registers the tools it returns
(the sample workflow designer does this). A source nobody calls contributes no tool.

## Testing Tools

<!-- snippet: with weather-tool -->
```csharp
using AITaskAgent.Core.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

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
    Assert.Contains("London", result);
}
```

This `WeatherTool` is the plain `ITool` one, so the call runs its `ExecuteAsync` and nothing else. On an `LlmTool`,
`ExecuteAsync` also sends `ToolStartedEvent` / `ToolCompletedEvent` through the context and reads the default tool
timeout from `context.ServiceProvider`; a bare `PipelineContext` like the one above has an empty service provider, so
only the tool's own `ExecutionTimeout` applies.

## See also

- [Tools](../guides/tools.md) and [Tools Advanced](../guides/tools-advanced.md)
- [Tag Handlers](../guides/tag-handlers.md): in-text actions as an alternative to tools
- [Human-in-the-loop](../guides/human-in-the-loop.md): `SuspendTool` and `RequestUserInputTool`
