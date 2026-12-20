# LLM with Tools Example

## Complete Example

```csharp
using AITaskAgent.Configuration;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Constants;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Results;
using AITaskAgent.LLM.Steps;
using AITaskAgent.LLM.Tools.Abstractions;
using AITaskAgent.Observability;
using AITaskAgent.Observability.Events;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Newtonsoft.Json;

try
{
    // Setup
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(configuration);
    services.AddLogging(b => b.AddConsole());

    // Register every provider implementation as ILlmService.
    // Configuration picks one per provider by matching ServiceType against ILlmService.Name.
    services.AddSingleton<ILlmService, OpenAILLmService.OpenAILlmService>();
    services.AddSingleton<ILlmService, GeminiLlmService.GeminiLlmService>();

    services.AddAITaskAgent();

    var provider = services.BuildServiceProvider();
    provider.UseAITaskAgent();

    var pipeline     = provider.GetRequiredService<IPipeline>();
    var eventChannel = provider.GetRequiredService<IEventChannel>();

    // Profiles come from AITaskAgent:LlmProviders:Profiles; GetAgent() runs the default one as an agent.
    var env   = provider.GetRequiredService<IOptions<LlmEnvironment>>().Value;
    var agent = env.GetAgent();

    // Subscribe to events. One handler, filtering by type.
    using var subscription = eventChannel.Subscribe((evt, ct) =>
    {
        switch (evt)
        {
            case LlmResponseEvent llm when llm.FinishReason == FinishReason.Streaming:
                Console.Write(llm.Content);
                break;

            case ToolCompletedEvent tool:
                Console.WriteLine($"\n[Tool: {tool.ToolName} - {(tool.Success ? "OK" : "FAILED")}]");
                break;
        }
        return Task.CompletedTask;
    });

    // Create the LLM step. The agent's profile carries provider, model and fallbacks.
    var llmStep = new BaseLlmStep<LlmStringStepResult, LlmStringStepResult>(
        name: "Assistant",
        agent: agent,
        prompt: "What's 25 * 4? Also, what's the weather in Paris?")
    {
        Tools = [new CalculatorTool(), new WeatherTool()],
        MaxToolIterations = 5
    };

    var context = PipelineContextFactory.Create();

    // Execute
    var result = await pipeline.ExecuteAsync(
        name: "LlmWithTools",
        steps: [llmStep],
        input: "start",
        context: context);

    if (result is LlmStringStepResult llmResult)
    {
        Console.WriteLine($"\n\nFinal Answer: {llmResult.Content}");
        Console.WriteLine($"Tokens: {llmResult.TokensUsed}");
        Console.WriteLine($"Cost:   {llmResult.CostUsd} USD");
        Console.WriteLine($"Model:  {llmResult.Model}");
    }
}
catch (Exception ex)
{
    Console.WriteLine($"Error: {ex.Message}");
}

// Tool implementations
public class CalculatorTool : ITool
{
    public string Name => "calculator";
    public string Description => "Performs arithmetic: add, subtract, multiply, divide";

    // Pure computation, no side effects: the repeat detector judges it by the read-only rule
    // (cut on the 3rd identical call within the last 10 iterations, consecutive or not).
    public bool IsReadOnly => true;

    // ParametersJsonSchema is a JSON Schema string.
    public ToolDefinition GetDefinition() => new()
    {
        Name = Name,
        Description = Description,
        ParametersJsonSchema = """
        {
            "type": "object",
            "properties": {
                "operation": { "type": "string", "enum": ["add", "subtract", "multiply", "divide"] },
                "a": { "type": "number" },
                "b": { "type": "number" }
            },
            "required": ["operation", "a", "b"]
        }
        """
    };

    public Task<string> ExecuteAsync(
        string argumentsJson,
        PipelineContext context,
        string stepName,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var args = JsonConvert.DeserializeObject<Args>(argumentsJson)!;
            var result = args.Operation switch
            {
                "add"      => args.A + args.B,
                "subtract" => args.A - args.B,
                "multiply" => args.A * args.B,
                "divide"   => args.B != 0 ? args.A / args.B : throw new DivideByZeroException(),
                _ => throw new ArgumentException("Unknown operation")
            };
            return Task.FromResult(result.ToString());
        }
        catch (Exception ex)
        {
            return Task.FromResult($"Error: {ex.Message}");
        }
    }

    record Args(string Operation, double A, double B);
}

public class WeatherTool : ITool
{
    public string Name => "weather";
    public string Description => "Gets weather for a city";
    public bool IsReadOnly => true;

    public ToolDefinition GetDefinition() => new()
    {
        Name = Name,
        Description = Description,
        ParametersJsonSchema = """
        {
            "type": "object",
            "properties": { "city": { "type": "string" } },
            "required": ["city"]
        }
        """
    };

    public Task<string> ExecuteAsync(
        string argumentsJson,
        PipelineContext context,
        string stepName,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        var args = JsonConvert.DeserializeObject<Args>(argumentsJson)!;
        // Simulated response
        return Task.FromResult($"{{\"city\":\"{args.City}\",\"temp\":\"22°C\",\"condition\":\"Sunny\"}}");
    }

    record Args(string City);
}
```

**Output:**
```
[Tool: calculator - OK]
[Tool: weather - OK]

Final Answer: 25 × 4 = 100. The weather in Paris is 22°C and Sunny.
Tokens: 245
Cost:   0.0004 USD
Model:  gpt-4o
```

---

## Notes

**Tools by name.** `TemplateLlmStep` and `IntentionAnalyzerStep` take an `IList<string>` of tool
names and resolve them through `AvailableTools.Instance`, so those tools must be registered before
the step is constructed:

```csharp
AvailableTools.Instance.Register(new CalculatorTool());

var step = new TemplateLlmStep<LlmStringStepResult, LlmStringStepResult>(
    name: "Assistant",
    agent: agent,
    templateProvider: new FileTemplateProvider("./prompts"),
    tools: ["calculator", "weather"]);
```

An agent (`LlmAgent`) can also carry its own `Tools`, which a step that runs as it offers together with the step's.

**Cost.** `LlmStringStepResult.CostUsd` is filled by `BaseLlmStep` from
`LlmProvider.CalculateCost`, using the per-million prices declared in the provider's `Models`
list. Without prices in configuration it stays null.

**Loop bounds.** `MaxToolIterations` (default 5) caps the tool-calling loop. On top of that the
step detects a model repeating the same calls with identical arguments and stops early — a
read-only call is cut when it appears in 3 of the last 10 iterations, a set containing any
non-read-only call when it comes 3 iterations in a row. It does not fail the step and does not call
the model again: the tool calls are dropped and that turn's text (or a message explaining the cut)
becomes the answer, with `ToolLoopStopMessage` set on the result. To change what happens at either
bound (fail, or ask the model once more for an answer without tools), set the step's `OnToolLimit`
hook; see [LLM Steps](../guides/llm-steps.md#hooks).

**Fallbacks.** If the profile declares `Fallbacks` (or the environment declares
`FallbackProviders`), an attempt that failed with a provider error (`LlmProviderException`)
switches to the next model and rewinds the conversation to the bookmark taken before the step ran;
other failures (tool loop, parsing) do not switch.

## See also

- [Tools](../guides/tools.md) and [Tools Advanced](../guides/tools-advanced.md)
- [LLM Steps](../guides/llm-steps.md)
- [Tag Handlers](../guides/tag-handlers.md)
