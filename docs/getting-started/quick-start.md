# Quick Start

Get a pipeline running in under 5 minutes.

## 1. Simple Pipeline (No LLM)

```csharp
using AITaskAgent.Configuration;
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Core.Steps;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddAITaskAgent();

var host = builder.Build();
host.Services.UseAITaskAgent();   // required: initializes the static factories

// The pipeline is a DI service, not a static class
var pipeline = host.Services.GetRequiredService<IPipeline>();

// Define steps. DelegatedStep receives itself as first argument so it can
// build a result bound to the right step instance.
var step1 = new DelegatedStep<StepResult<string>, StepResult<string>>(
    "GetName",
    (step, input, context, attempt, last) =>
        Task.FromResult(new StepResult<string>(step, "World")));

var step2 = new DelegatedStep<StepResult<string>, StepResult<string>>(
    "Greet",
    (step, input, context, attempt, last) =>
        Task.FromResult(new StepResult<string>(step, $"Hello, {input.Value}!")));

// Execute. `input` may be a raw value: the pipeline wraps it into the
// input type declared by the first step.
var result = await pipeline.ExecuteAsync(
    name: "GreetingPipeline",
    steps: [step1, step2],
    input: string.Empty);

if (result.HasError)
{
    Console.WriteLine($"Pipeline error: {result.Error?.Message}");
}
else
{
    Console.WriteLine(result.Value);   // Hello, World!
}
```

## 2. Pipeline with LLM

An LLM step runs as an **agent** (`LlmAgent`) on a **profile** (`LlmProfile`: provider, model, inference settings,
fallbacks), resolved out of the bound `LlmEnvironment`. Profiles are filled from the `AITaskAgent:LlmProviders` section
of `appsettings.json` into `IOptions<LlmEnvironment>`. Without that section there is no profile and `env.GetAgent()`
throws, so add one first
(the file must be copied to the output folder; see [Starting a New Project §1](new-project.md#1-create-the-project)):

```json
{
  "AITaskAgent": {
    "LlmProviders": {
      "Providers": {
        "OpenAI": { "ServiceType": "openai", "BaseUrl": "https://api.openai.com/v1", "ApiKey": "${OPENAI_API_KEY}" }
      },
      "Profiles": {
        "default": { "Provider": "OpenAI", "Model": "gpt-4o-mini" }
      },
      "DefaultProfile": "default"
    }
  }
}
```

`ServiceType` must match the `Name` of a registered `ILlmService` (`openai` for `OpenAILlmService`); the
startup checks are described in [Starting a New Project §3](new-project.md#3-add-an-llm-provider).

```csharp
using AITaskAgent.Configuration;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Results;
using AITaskAgent.LLM.Steps;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using OpenAILLmService;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddSingleton<ILlmService, OpenAILlmService>();
builder.Services.AddAITaskAgent();

var host = builder.Build();
host.Services.UseAITaskAgent();

var pipeline = host.Services.GetRequiredService<IPipeline>();
var env = host.Services.GetRequiredService<IOptions<LlmEnvironment>>().Value;
var agent = env.GetAgent();   // the default profile, as an agent

// A context carries the conversation, metadata and the step-result cache
var conversation = new ConversationContext();
var context = LlmPipelineContextFactory.Create(conversation);   // an LlmPipelineContext: base context + conversation

var llmStep = new BaseLlmStep<LlmStringStepResult, LlmStringStepResult>(
    name: "AskAI",
    agent: agent,
    prompt: "What is 2 + 2? Answer with just the number.");

var result = await pipeline.ExecuteAsync(
    name: "MathPipeline",
    steps: [llmStep],
    input: "What is 2 + 2? Answer with just the number.",
    context: context);

if (result is LlmStringStepResult llmResult)
{
    Console.WriteLine($"AI says: {llmResult.Content}");
    Console.WriteLine($"Tokens used: {llmResult.TokensUsed}");
    Console.WriteLine($"Cost (USD): {llmResult.CostUsd}");
}
```

`BaseLlmStep` sends its `prompt` as the user message, literally: it does not render templates and does not
look at the pipeline input. `input` is still required by `ExecuteAsync`; here it is wrapped into the step's input
type (`LlmStringStepResult`) and only reaches code that reads it, such as hooks or a subclass. To build the
message from the input, use `TemplateLlmStep` with a template such as `"{{input}}"` (see
[LLM Steps](../guides/llm-steps.md)).

## Expected Output

Illustrative (token count and cost depend on the model and its prices):

```text
AI says: 4
Tokens used: 25
Cost (USD): 0.0000125
```

## Next Steps

- [Architecture](architecture.md) - Understand the framework design
- [Configuration](../guides/configuration.md) - Providers, profiles and inference settings
- [Core Concepts](../guides/core-concepts.md) - Learn key terminology
- [Steps](../guides/steps.md) - Explore step types
- [Tools](../guides/tools.md) - Give a step tools, including [file tools](../guides/file-tools.md) and [MCP servers](../guides/mcp.md)
