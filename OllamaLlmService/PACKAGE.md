# AITaskAgent.Extensions.Llm.Ollama

AITaskAgent LLM provider for Ollama's native API (`POST {BaseUrl}/api/chat`, `ServiceType: "ollama"`), not the
OpenAI-compatible `/v1` endpoint. It sends the configured context window (`num_ctx` in `Inference.Options`) with every request, and turns an empty answer
caused by a prompt that did not fit into an `OllamaContextTooSmallException` instead of an empty result. Tools, structured
output, streaming, thinking and images are supported.

## Install

```shell
dotnet add package AITaskAgent.Extensions.Llm.Ollama --prerelease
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
services.AddSingleton<ILlmService, AITaskAgent.Ollama.OllamaLlmService>();
```

<!-- snippet: skip fragment of appsettings.json -->
```json
"AITaskAgent": { "LlmProviders": {
  "Providers": {
    "Local": { "ServiceType": "ollama", "BaseUrl": "http://localhost:11434", "Inference": { "Options": { "num_ctx": 32768 } } }
  },
  "Profiles": { "default": { "Provider": "Local", "Model": "qwen3:14b" } }
} }
```

## Documentation

- [Configuration](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/configuration.md), [LLM steps](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/llm-steps.md), [Open-weight models](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/open-weight-models.md)
- [Full README](https://github.com/jlrozano/AITaskAgent/blob/master/OllamaLlmService/README.md)

License: MIT.
