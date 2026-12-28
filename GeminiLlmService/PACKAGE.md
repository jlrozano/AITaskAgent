# AITaskAgent.Extensions.Llm.Gemini

AITaskAgent LLM provider for Google Gemini (`ServiceType: "gemini"`), built on the official `Google.GenAI` SDK. Besides
chat, tools and streaming it supports context caching (`GeminiCacheManager`), the Files API, Google Search grounding and
image and PDF attachments.

## Install

```shell
dotnet add package AITaskAgent.Extensions.Llm.Gemini --prerelease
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
services.AddSingleton<ILlmService, GeminiLlmService.GeminiLlmService>();
```

<!-- snippet: skip fragment of appsettings.json -->
```json
"AITaskAgent": { "LlmProviders": {
  "Providers": { "Gemini": { "ServiceType": "gemini", "ApiKey": "${GEMINI_API_KEY}" } },
  "Profiles": { "default": { "Provider": "Gemini", "Model": "gemini-2.5-flash" } }
} }
```

`${GEMINI_API_KEY}` is read from the environment variable. `BaseUrl` is optional.

## Documentation

- [Configuration](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/configuration.md), [LLM steps](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/llm-steps.md), [Attachments](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/attachments.md)
- [Full README](https://github.com/jlrozano/AITaskAgent/blob/master/GeminiLlmService/README.md)

License: MIT.
