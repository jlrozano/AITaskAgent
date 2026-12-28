# LLM with Tools Example

## Complete Example

```csharp
using AITaskAgent.Configuration;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Constants;
using AITaskAgent.LLM.Results;
using AITaskAgent.LLM.Steps;
using AITaskAgent.LLM.Tools.Base;
using AITaskAgent.Observability;
using AITaskAgent.Observability.Events;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Newtonsoft.Json;

try
{
    // Setup. appsettings.json holds AITaskAgent:LlmProviders (see Getting started, Installation).
    // Packages: Microsoft.Extensions.Configuration.Json and Microsoft.Extensions.Logging.Console.
    IConfiguration configuration = new ConfigurationBuilder().AddJsonFile("appsettings.json").Build();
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

// Tool implementations. Deriving from LlmTool (not implementing ITool directly) is what makes a tool send the
// ToolStartedEvent / ToolCompletedEvent the subscription above prints.
public class CalculatorTool : LlmTool
{
    public override string Name => "calculator";
    public override string Description => "Performs arithmetic: add, subtract, multiply, divide";

    // Pure computation, no side effects: the repeat detector judges it by the read-only rule
    // (cut on the 3rd identical call within the last 10 iterations, consecutive or not).
    public override bool IsReadOnly => true;

    protected override BinaryData ParametersSchema => BinaryData.FromString("""
        {
            "type": "object",
            "properties": {
                "operation": { "type": "string", "enum": ["add", "subtract", "multiply", "divide"] },
                "a": { "type": "number" },
                "b": { "type": "number" }
            },
            "required": ["operation", "a", "b"]
        }
        """);

    protected override Task<string> InternalExecuteAsync(
        string argumentsJson,
        PipelineContext context,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        // A recoverable problem goes back to the model as text; an exception would be a system failure.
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

public class WeatherTool : LlmTool
{
    public override string Name => "weather";
    public override string Description => "Gets weather for a city";
    public override bool IsReadOnly => true;

    protected override BinaryData ParametersSchema => BinaryData.FromString("""
        {
            "type": "object",
            "properties": { "city": { "type": "string" } },
            "required": ["city"]
        }
        """);

    protected override Task<string> InternalExecuteAsync(
        string argumentsJson,
        PipelineContext context,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var args = JsonConvert.DeserializeObject<Args>(argumentsJson)!;
        // Simulated response
        return Task.FromResult($"{{\"city\":\"{args.City}\",\"temp\":\"22°C\",\"condition\":\"Sunny\"}}");
    }

    record Args(string City);
}
```

**Output** (illustrative: the answer, the token count, the cost and the model depend on the configured profile; the streamed
text is printed only when the profile has `UseStreaming`):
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

<!-- snippet: context
LlmAgent agent = null!;

// The tool of the complete example above.
class CalculatorTool : LlmTool
{
    public override string Name => "calculator";
    public override string Description => "Performs arithmetic: add, subtract, multiply, divide";
    protected override BinaryData ParametersSchema => BinaryData.FromString("{}");

    protected override Task<string> InternalExecuteAsync(
        string argumentsJson, PipelineContext context, ILogger logger, CancellationToken cancellationToken)
        => Task.FromResult("");
}
-->
```csharp
// also: using AITaskAgent.LLM.Tools.Implementation; using AITaskAgent.Support.Template;
AvailableTools.Instance.Register(new CalculatorTool());

var step = new TemplateLlmStep<LlmStringStepResult, LlmStringStepResult>(
    name: "Assistant",
    agent: agent,
    templateProvider: new FileTemplateProvider("./prompts"),
    tools: ["calculator"]);
```

An agent (`LlmAgent`) can also carry its own `Tools`, which a step that runs as it offers together with the step's.

**Cost.** `LlmStringStepResult.CostUsd` is filled by `BaseLlmStep` from
`LlmProvider.CalculateCost`, using the per-million prices declared in the provider's `Models`
list, unless the service reports a cost itself (`claude-code` does). Without either it stays null.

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
