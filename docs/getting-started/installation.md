# Installation

## Requirements

- **.NET 10.0** (`net10.0`) or later
- An IDE with .NET 10 support: Visual Studio 2026, VS Code with the C# extension, or JetBrains Rider

## Reference the framework

The framework ships as NuGet packages named `AITaskAgent.*` (the full list is in [Releasing](../RELEASING.md#what-is-published)).
While only preview versions exist, `dotnet add package` needs `--prerelease`:

```bash
dotnet add package AITaskAgent.Extensions.Llm --prerelease
```

From a checkout of this repository, reference the projects instead:

```bash
dotnet add reference ../AITaskAgent/AITaskAgent.Extensions.Llm/AITaskAgent.Extensions.Llm.csproj
```

Or in your `.csproj`:

```xml
<ProjectReference Include="..\AITaskAgent\AITaskAgent.Extensions.Llm\AITaskAgent.Extensions.Llm.csproj" />
```

The framework is split into packages, one per project (the script worker travels inside `AITaskAgent.Extensions.Script`); the
package id equals the project name except for the providers and tools below. `AITaskAgent.Extensions.Llm` brings `AITaskAgent.Core` and `AITaskAgent.Abstractions` with it and is what any
application with LLM steps references; a pipeline without LLM steps can reference `AITaskAgent.Core` alone and use
`AddAITaskAgentCore()` / `UseAITaskAgentCore()`. Add `AITaskAgent.Yaml` for declarative pipelines,
`AITaskAgent.Extensions.Script` for JavaScript steps (it brings `AITaskAgent.Extensions.Script.Worker`, the process that runs
them) and `AITaskAgent.Extensions.CSharp` for `CSharpStep` (references Core). `AITaskAgent.NugetLoader` (NuGet resolver and
plugin loader) references `AITaskAgent.Abstractions` only. The tools and the providers reference the LLM extension:

| Project | Package |
|---------|---------|
| `FileTools` | `AITaskAgent.Extensions.Llm.FileTools` |
| `McpIntegration` | `AITaskAgent.Extensions.Llm.Mcp` |
| `OpenAILLmService` | `AITaskAgent.Extensions.Llm.OpenAI` |
| `GeminiLlmService` | `AITaskAgent.Extensions.Llm.Gemini` |
| `OllamaLlmService` | `AITaskAgent.Extensions.Llm.Ollama` |
| `ClaudeCodeLlmService` | `AITaskAgent.Extensions.Llm.ClaudeCode` |
| `CopilotCliLlmService` | `AITaskAgent.Extensions.Llm.CopilotCli` |

See [File tools](../guides/file-tools.md) and [MCP integration](../guides/mcp.md) for the two tool packages.

For the full walkthrough from an empty folder, see
[Starting a New Project](new-project.md).

## Basic Setup

Setup has **two** steps: register the services, then initialize the framework on the built
`IServiceProvider`.

```csharp
using AITaskAgent.Configuration;
using AITaskAgent.LLM.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;    // package Microsoft.Extensions.Hosting
using OpenAILLmService;                // project OpenAILLmService/OpenAILLmService.csproj

var builder = Host.CreateApplicationBuilder(args);

// 1. Register your LLM service implementations BEFORE building the provider.
//    They are matched against the "ServiceType" of each configured provider.
builder.Services.AddSingleton<ILlmService, OpenAILlmService>();

// 2. Register the framework services
builder.Services.AddAITaskAgent();

var host = builder.Build();

// 3. Initialize the static factories (PipelineContextFactory, AvailableTools)
host.Services.UseAITaskAgent();

await host.RunAsync();
```

> [!IMPORTANT]
> `UseAITaskAgent()` is **not optional**. It applies the process-wide observability switches
> (`EnableTracing`, `EnableMetrics`, `IncludeContent`, `MaxContentChars`), forces creation of the `IPipeline` and
> `PipelineContextFactory` singletons, starts the event bridge when it is enabled, builds the conversation storage (so a
> wrong `Storage:Conversation` fails at startup) and registers every DI-registered `ITool` into
> `AvailableTools.Instance`. Until something has built the `PipelineContextFactory` singleton, the static
> `PipelineContextFactory.Create()` throws `InvalidOperationException: PipelineContextFactory is not initialized.`

`AddAITaskAgent()` (core plus LLM extension) registers, among others:

| Service | Lifetime | Notes |
|---------|----------|-------|
| `IPipeline` → `Pipeline` | Singleton | Built from `PipelineOptions` |
| `PipelineContextFactory` | Singleton | Replaced by `LlmPipelineContextFactory` (so the default context is an `LlmPipelineContext`); also sets the static instance used by `PipelineContextFactory.Create()` |
| `IStepRegistry` | Singleton (instance) | Core steps plus those the extensions register (`LlmStep`, ...) |
| `IEventChannel` → `EventChannel` | Singleton | Log level and capacity from `Observability.EventLogLevel` and `EventChannelCapacity` |
| `IPipelineContextStorage` → `InMemoryPipelineContextStorage` | Singleton | Default of `Storage:Context:Type` (`memory`); `file` gives `FilePipelineContextStorage` |
| `ITemplateRendered` → `TinyTemplateRendered` | Singleton | |
| `ITools` → `AvailableTools.Instance` | Singleton | |
| `IConversationStorage` → `InMemoryConversationStorage` | Singleton | Default of `Storage:Conversation:Type` (`memory`); also `file` and `yaml` |
| `ILlmAgentResolver` | Transient | The current `LlmEnvironment` |
| `ConversationContext` | Transient | Pre-configured with `Conversation.MaxTokens` |

## Configuration (appsettings.json)

Everything lives under the single `AITaskAgent` root section — **including** `LlmProviders`.

```json
{
  "AITaskAgent": {
    "Timeouts": {
      "DefaultPipelineTimeout": "01:00:00",
      "DefaultStepTimeout": "00:10:00"
    },
    "Conversation": {
      "MaxTokens": 8192
    },
    "Observability": {
      "EventLogLevel": "Debug",
      "EventChannelCapacity": 100
    },
    "LlmProviders": {
      "Providers": {
        "OpenRouter": {
          "ServiceType": "openai",
          "BaseUrl": "https://openrouter.ai/api/v1/",
          "ApiKey": "${OPENROUTER_API_KEY}"
        }
      },
      "Profiles": {
        "default": {
          "Provider": "OpenRouter",
          "Model": "openai/gpt-4o-mini",
          "Inference": { "Temperature": 0.7 }
        }
      },
      "DefaultProfile": "default"
    }
  }
}
```

See [Configuration](../guides/configuration.md) for the full schema and the startup validation rules.

## Verify Installation

A complete program that runs one step without any LLM configuration:

```csharp
using AITaskAgent.Configuration;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Core.Steps;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddAITaskAgent();
var host = builder.Build();
host.Services.UseAITaskAgent();

var pipeline = host.Services.GetRequiredService<IPipeline>();

// EmptyStep cannot be a first step: its input type is void, so no input can be wrapped for it.
var echo = new DelegatedStep<StepResult<string>, StepResult<string>>(
    "Echo",
    (self, input, context, attempt, last) => Task.FromResult(new StepResult<string>(self, input.Value)));

var result = await pipeline.ExecuteAsync(
    name: "TestPipeline",
    steps: [echo],
    input: "ping");

Console.WriteLine($"Pipeline executed successfully: {!result.HasError}");
```

## Troubleshooting

### Common Issues

| Problem | Solution |
|---------|----------|
| `PipelineContextFactory is not initialized` | Call `provider.UseAITaskAgent()` after building the provider |
| `LLM provider 'X' requests service type 'Y', but no matching ILlmService is registered` | Register the `ILlmService` whose `Name` matches `ServiceType`, or fix `ServiceType` |
| `LLM profile 'X' references provider 'Y', which is not configured` | Fix the `Provider` key in the profile; it must match a key under `Providers` |
| `Default LLM profile 'default' is not configured` | Add the profile named by `DefaultProfile`, or change `DefaultProfile` |
| `Pipeline timeout` | Increase `Timeouts.DefaultPipelineTimeout` |

### Enable Debug Logging

<!-- snippet: context
WebApplicationBuilder builder = null!;
-->
```csharp
using Microsoft.Extensions.Logging;

builder.Logging.AddFilter("AITaskAgent", LogLevel.Debug);
```
