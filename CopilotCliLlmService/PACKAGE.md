# AITaskAgent.Extensions.Llm.CopilotCli

AITaskAgent LLM provider (`ServiceType: "copilot-cli"`) backed by the GitHub Copilot CLI: each call runs the `copilot`
program (`copilot -p`) in a fresh empty working folder, with every tool kind denied, and reads the answer from its JSON
output and the usage from the usage file the CLI writes.

The `copilot` CLI must be installed and logged in on the machine that runs the host: the provider has no API key and uses
the CLI's stored login.

## Install

```shell
dotnet add package AITaskAgent.Extensions.Llm.CopilotCli --prerelease
```

It depends on `AITaskAgent.Extensions.Llm`.

## Minimal example

<!-- snippet: context
IServiceCollection services = null!;
-->
```csharp
using AITaskAgent.Configuration;
using AITaskAgent.CopilotCli;

services.AddAITaskAgent();
services.AddCopilotCliLlmService();   // registers the "copilot-cli" ILlmService
```

<!-- snippet: skip fragment of appsettings.json -->
```json
"AITaskAgent": { "LlmProviders": {
  "Providers": { "Copilot": { "ServiceType": "copilot-cli", "BaseUrl": "<absolute path of the native copilot executable>" } },
  "Profiles": { "default": { "Provider": "Copilot", "Model": "<model id>" } }
} }
```

`BaseUrl` is required and must be the absolute path of the native `copilot` executable, not a URL and not a
`.cmd`/`.bat`/`.ps1`/`.sh` shim. The provider cannot list models; the profile's `Model` (required, as in every profile) is passed to the CLI as `--model`. Attachments are not sent (text only); the service logs a warning when a request carries them.

## Documentation

- [Configuration](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/configuration.md), [LLM steps](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/llm-steps.md)
- [Full README](https://github.com/jlrozano/AITaskAgent/blob/master/CopilotCliLlmService/README.md) (the CLI contract the provider relies on)

License: MIT.
