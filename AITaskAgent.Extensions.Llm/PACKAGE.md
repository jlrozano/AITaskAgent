# AITaskAgent.Extensions.Llm

LLM support for AITaskAgent: LLM steps (`BaseLlmStep`, `TemplateLlmStep`, the YAML `LlmStep`), the provider and profile
configuration, conversations, tools, tag handlers and skills. A step never names a model or an endpoint: it runs
as an **agent** on a **profile**, and the profile names a **provider**, so changing vendor or model is configuration.
The former configuration keys `Roles`, `DefaultRole` and `RoleDefaults` are read as `Profiles`, `DefaultProfile` and
`ProfileDefaults` until 1.0, with a warning; `LlmEnvironmentMigrator.Migrate` rewrites an environment (a `JsonObject`) in
place with the new keys.

This package has no provider of its own: add one (`AITaskAgent.Extensions.Llm.OpenAI`, `.Gemini`, `.Ollama`, `.ClaudeCode`,
`.CopilotCli`) or register your own `ILlmService`.

## Install

```shell
dotnet add package AITaskAgent.Extensions.Llm --prerelease
```

It depends on `AITaskAgent.Core`. The example below also uses the OpenAI provider
(`AITaskAgent.Extensions.Llm.OpenAI`) and the generic host (`Microsoft.Extensions.Hosting`), which are not dependencies of
this package: add both.

## Minimal example

```json
{ "AITaskAgent": { "LlmProviders": {
  "Providers": { "OpenAI": { "ServiceType": "openai", "BaseUrl": "https://api.openai.com/v1", "ApiKey": "${OPENAI_API_KEY}" } },
  "DefaultProfile": "default",
  "Profiles": { "default": { "Provider": "OpenAI", "Model": "gpt-4o-mini" } }
} } }
```

```csharp
using AITaskAgent.Configuration;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Core.Steps;
using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Results;
using AITaskAgent.LLM.Steps;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddAITaskAgent();   // core + LLM services
builder.Services.AddSingleton<ILlmService, OpenAILLmService.OpenAILlmService>();   // the service of ServiceType "openai"
using IHost host = builder.Build();
host.Services.UseAITaskAgent();

LlmEnvironment env = host.Services.GetRequiredService<IOptions<LlmEnvironment>>().Value;
var summarise = new BaseLlmStep<StepResult<string>, LlmStringStepResult>(
    name: "Summarise",
    agent: env.GetAgent("default"),
    prompt: "Explain in one sentence what an LLM pipeline is.");

var result = await host.Services.GetRequiredService<IPipeline>()
    .ExecuteAsync("Summary", [summarise], new StepResult<string>(new EmptyStep("Seed"), ""));
Console.WriteLine(result.Value);
```

## Documentation

- [LLM steps](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/llm-steps.md), [Configuration](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/configuration.md), [Tools](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/tools.md)
- [Conversation](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/conversation.md), [Commands and skills](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/commands-and-skills.md), [Human-in-the-loop](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/human-in-the-loop.md)
- [Custom LLM providers](https://github.com/jlrozano/AITaskAgent/blob/master/docs/extensibility/custom-llm-providers.md)

License: MIT.
