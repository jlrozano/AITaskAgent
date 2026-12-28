# Starting a New Project

How to create a new application on top of AITaskAgent, from an empty folder to a
running pipeline. The commands assume a .NET 10 SDK.

> [!IMPORTANT]
> The framework ships as NuGet packages named `AITaskAgent.*`; there is no package called just `AITaskAgent`.
> Reference `AITaskAgent.Extensions.Llm` for anything with LLM steps (it brings `AITaskAgent.Core` and
> `AITaskAgent.Abstractions`), or `AITaskAgent.Core` alone for pipelines without an LLM. The package of each project is
> listed in [Installation](installation.md#reference-the-framework). To work against the sources instead, use a
> `ProjectReference` to a checkout of this repository (the commented `dotnet add reference` lines below assume it sits
> next to your project folder, `../AITaskAgent`).

## 1. Create the project

```bash
dotnet new console -o MyAgentApp
cd MyAgentApp

# The framework: the LLM extension brings the core; use AITaskAgent.Core instead if you have no LLM steps.
# --prerelease is needed while only preview versions exist.
dotnet add package AITaskAgent.Extensions.Llm --prerelease
# From a sibling checkout instead:
# dotnet add reference ../AITaskAgent/AITaskAgent.Extensions.Llm/AITaskAgent.Extensions.Llm.csproj

# Optional: declarative YAML pipelines and JavaScript steps
# dotnet add package AITaskAgent.Yaml --prerelease
# dotnet add package AITaskAgent.Extensions.Script --prerelease

# One LLM provider per backend you intend to use (skip if you have no LLM steps)
dotnet add package AITaskAgent.Extensions.Llm.OpenAI --prerelease
# dotnet add package AITaskAgent.Extensions.Llm.Gemini --prerelease

# Generic host + configuration. The framework only references the *Abstractions*
# packages, so the host implementation is yours to bring.
dotnet add package Microsoft.Extensions.Hosting
```

Then make `appsettings.json` reach the output folder — without this the file is
never copied and `IConfiguration` sees nothing at runtime:

```xml
<ItemGroup>
  <None Update="appsettings.json">
    <CopyToOutputDirectory>PreserveNewest</CopyToOutputDirectory>
  </None>
  <None Update="appsettings.Development.json">
    <CopyToOutputDirectory>PreserveNewest</CopyToOutputDirectory>
  </None>
</ItemGroup>
```

The framework targets `net10.0`. Your project must target `net10.0` or later.

## 2. Minimal pipeline, no LLM

The smallest thing that runs. `AddAITaskAgent()` works with no `LlmProviders`
section at all — LLM configuration is only validated when it is present.

```csharp
using AITaskAgent.Configuration;
using AITaskAgent.Core.Execution;      // IPipeline
using AITaskAgent.Core.StepResults;    // StepResult<T>
using AITaskAgent.Core.Steps;          // DelegatedStep<,>
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddAITaskAgent();

var host = builder.Build();
host.Services.UseAITaskAgent();        // required, see step 4

var pipeline = host.Services.GetRequiredService<IPipeline>();

var step = new DelegatedStep<StepResult<string>, StepResult<string>>(
    "Greet",
    (s, input, ctx, attempt, last) =>
        Task.FromResult(new StepResult<string>(s, $"Hello, {input.Value}!")));

var result = await pipeline.ExecuteAsync("GreetingPipeline", [step], "World");
Console.WriteLine(result.HasError ? $"ERROR: {result.Error?.Message}" : result.Value);
```

`dotnet run` prints `Hello, World!`, along with the framework's log lines (`Pipeline GreetingPipeline starting
execution ...`).

## 3. Add an LLM provider

Three things have to line up, and the framework enforces all three when `IOptions<LlmEnvironment>` is first
resolved (resolve it at startup to fail early):

| Piece | Where | Rule |
|---|---|---|
| `ILlmService` registration | your `Program.cs` | one `AddSingleton<ILlmService, …>` per backend, **before** `Build()` |
| `ServiceType` | `appsettings.json`, per provider | must match the `ILlmService.Name` of a registered service |
| `Provider` | `appsettings.json`, per profile | must match a key under `Providers` |

Current `ILlmService.Name` values: `openai` (`OpenAILLmService.OpenAILlmService`),
`openai-responses` (`OpenAILLmService.OpenAIResponsesLlmService`), `openrouter` (`OpenAILLmService.OpenRouterLlmService`),
`azure-openai` (`OpenAILLmService.AzureOpenAILlmService`), `azure-openai-responses`
(`OpenAILLmService.AzureOpenAIResponsesLlmService`), `gemini` (`GeminiLlmService.GeminiLlmService`), `ollama`
(`AITaskAgent.Ollama.OllamaLlmService`, project `OllamaLlmService`; see its [README](../../OllamaLlmService/README.md)), `claude-code`
(`AITaskAgent.ClaudeCode.ClaudeCodeLlmService`, project `ClaudeCodeLlmService`, registered with `AddClaudeCodeLlmService()`) and
`copilot-cli` (`AITaskAgent.CopilotCli.CopilotCliLlmService`, project `CopilotCliLlmService`, registered with
`AddCopilotCliLlmService()`). The OpenAI family is described in
[`OpenAILLmService/README.md`](../../OpenAILLmService/README.md).

`appsettings.json`:

```json
{
  "AITaskAgent": {
    "LlmProviders": {
      "Providers": {
        "OpenRouter": {
          "ServiceType": "openai",
          "BaseUrl": "https://openrouter.ai/api/v1/",
          "ApiKey": "${OPENROUTER_API_KEY}"
        }
      },
      "Profiles": {
        "default": { "Provider": "OpenRouter", "Model": "openai/gpt-4o-mini" }
      },
      "DefaultProfile": "default"
    }
  }
}
```

`ServiceType` is what decouples the provider *key* from the service that serves
it. `"OpenRouter"` is a free-form label; without `ServiceType` the framework
uses the key itself. Either way the value is matched against the `Name` of the registered
`ILlmService`s: an exact match (case-insensitive) first; failing that, a service whose `Name`
contains the value is accepted only when exactly one does (with a warning in the log), and
several partial matches throw. No match throws. With only `OpenAILlmService` registered,
`OpenRouter` matches nothing.

`${VAR}` placeholders are expanded from environment variables by the framework
itself (`GetEx`/`BindEx`), for every string value under `LlmProviders`. You do
not need your own substitution pass. Keep real keys out of `appsettings.json`:
either export the variable, or put the literal in `appsettings.Development.json`
and exclude that file in your `.gitignore` (this repository's does).

`Program.cs`:

```csharp
using AITaskAgent.Configuration;
using AITaskAgent.Core.Execution;
using AITaskAgent.LLM.Abstractions;    // ILlmService
using AITaskAgent.LLM.Configuration;   // LlmEnvironment
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

var builder = Host.CreateApplicationBuilder(args);

// Register every backend you need. Registering the same interface twice is fine:
// providers are matched by ServiceType, not by DI order.
builder.Services.AddSingleton<ILlmService, OpenAILLmService.OpenAILlmService>();
builder.Services.AddAITaskAgent();

var host = builder.Build();
host.Services.UseAITaskAgent();

// Profiles are a dictionary on the bound options; LlmEnvironment is also the ILlmAgentResolver the host gets.
var env = host.Services.GetRequiredService<IOptions<LlmEnvironment>>().Value;
var agent = env.GetAgent();   // the default profile, as an agent
```

`agent` is what you hand to a `BaseLlmStep` — see
[Quick Start §2](quick-start.md) for the full LLM pipeline, and
[LLM Steps](../guides/llm-steps.md) for prompts, tools and structured output.

## 4. Two calls you cannot skip

- **`services.AddAITaskAgent()`** — the core (`AddAITaskAgentCore()`: `IPipeline`,
  `PipelineContextFactory`, `IEventChannel`, the context storage, the template renderer and
  the `IStepRegistry`) plus the LLM extension (`AddAITaskAgentLlm()`: `ConfigureLlmEnvironmentOptions`,
  conversation storage, tools and the `LlmPipelineContextFactory`). Full table in
  [Installation](installation.md#basic-setup).
- **`provider.UseAITaskAgent()`** — applies the observability switches, forces creation of those
  singletons and copies every DI-registered `ITool` into `AvailableTools.Instance`. Until something
  has built the `PipelineContextFactory` singleton, the static `PipelineContextFactory.Create()` throws
  `InvalidOperationException: PipelineContextFactory is not initialized.`

The order in which you register `ILlmService` relative to `AddAITaskAgent()` does
not matter — `ConfigureLlmEnvironmentOptions` resolves the services lazily, the
first time `IOptions<LlmEnvironment>` is read. `PipelineVisualizer` registers it
after; `SimpleChatDemo` before. Both work.

> [!NOTE]
> `YamlPipelineDemo` reaches the same static initialization with a bare
> `sp.GetRequiredService<PipelineContextFactory>()` instead of
> `UseAITaskAgent()`. That does publish the static instance (it is assigned in the
> factory's constructor), so `PipelineContextFactory.Create()` works — but it
> skips the `ITool` registration pass. That sample declares no tools, so nothing
> breaks today. Do not copy the shortcut: add one `ITool` and it will be invisible
> to `AvailableTools.Instance`.

## 5. Do not hand-roll the configuration

Every sample now reads `IOptions<LlmEnvironment>` built by `AddAITaskAgent()`,
but some keep leftovers you should not copy: `AdvancedLlmPipeline` and `McpIntegrationDemo`
still expand `${VAR}` with their own regex before the framework sees the file, and
`FileToolsTestApp` falls back to the first provider in the dictionary with a
hard-coded `gpt-4o` model when the requested and default profiles are missing.
Follow `SimpleChatDemo` or `PipelineVisualizer` instead.

What hand-rolling costs you: startup validation (a typo in a profile's `Provider`
silently points at the wrong backend instead of throwing), automatic `${VAR}`
expansion, and matching by `ServiceType` instead of by whatever words happen to
appear in a provider key.

## 6. Startup errors you will actually hit

The first three are thrown by `ConfigureLlmEnvironmentOptions` when
`IOptions<LlmEnvironment>` is first resolved — not at `AddAITaskAgent()`.

| Message | Cause |
|---|---|
| `LLM provider 'X' requests service type 'X', but no matching ILlmService is registered. Registered services: openai.` | missing `ServiceType`, or the named service is not registered |
| `LLM profile 'X' references provider 'Y', which is not configured` | the profile's `Provider` is not a key under `Providers` |
| `Default LLM profile 'X' is not configured` | `DefaultProfile` names a profile that does not exist |
| `PipelineContextFactory is not initialized` | `UseAITaskAgent()` was never called |
| `env.Providers` is empty | `appsettings.json` was not copied to the output folder |

## Next Steps

- [Quick Start](quick-start.md) — the LLM pipeline in full
- [Architecture](architecture.md) — how the pieces fit together
- [Configuration](../guides/configuration.md) — full schema and validation rules
- [Core Concepts](../guides/core-concepts.md) — terminology
- [File tools](../guides/file-tools.md) and [MCP integration](../guides/mcp.md) — tools for your LLM steps
