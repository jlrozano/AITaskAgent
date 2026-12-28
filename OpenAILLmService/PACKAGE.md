# AITaskAgent.Extensions.Llm.OpenAI

AITaskAgent LLM providers for OpenAI and every API that speaks the OpenAI protocol, over plain HTTP (no OpenAI SDK). One
package, five services, each selected by the `ServiceType` of a configured provider:

| `ServiceType` | Class (namespace `OpenAILLmService`) | API |
|---|---|---|
| `openai` | `OpenAILlmService` | Chat Completions: OpenAI and compatible servers |
| `openai-responses` | `OpenAIResponsesLlmService` | OpenAI Responses API |
| `openrouter` | `OpenRouterLlmService` | OpenRouter |
| `azure-openai` | `AzureOpenAILlmService` | Azure OpenAI Chat Completions |
| `azure-openai-responses` | `AzureOpenAIResponsesLlmService` | Azure OpenAI Responses API |

## Install

```shell
dotnet add package AITaskAgent.Extensions.Llm.OpenAI --prerelease
```

It depends on `AITaskAgent.Extensions.Llm`.

## Minimal example

<!-- snippet: context
IServiceCollection services = null!;
-->
```csharp
using AITaskAgent.Configuration;
using AITaskAgent.LLM.Abstractions;

services.AddAITaskAgent();
services.AddSingleton<ILlmService, OpenAILLmService.OpenAILlmService>();   // one registration per service you configure
```

<!-- snippet: skip fragment of appsettings.json -->
```json
"AITaskAgent": { "LlmProviders": {
  "Providers": { "OpenAI": { "ServiceType": "openai", "BaseUrl": "https://api.openai.com/v1", "ApiKey": "${OPENAI_API_KEY}" } },
  "Profiles": { "default": { "Provider": "OpenAI", "Model": "gpt-4o-mini" } }
} }
```

`${OPENAI_API_KEY}` is read from the environment variable. `BaseUrl` is required by `openai` (Chat Completions has no
default endpoint): OpenAI's own above, or the URL of a third-party compatible server.

## Documentation

- [Configuration](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/configuration.md), [LLM steps](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/llm-steps.md)
- [Open-weight models](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/open-weight-models.md), [Attachments](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/attachments.md)
- [Full README](https://github.com/jlrozano/AITaskAgent/blob/master/OpenAILLmService/README.md)

License: MIT.
