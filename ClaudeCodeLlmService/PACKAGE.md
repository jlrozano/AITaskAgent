# AITaskAgent.Extensions.Llm.ClaudeCode

AITaskAgent LLM provider (`ServiceType: "claude-code"`) that runs the Claude Code CLI as the model: each call starts the
`claude` program and reads its JSON output, instead of calling an HTTP API. It is meant for running profiles on a Claude Code
subscription without an API key.

The `claude` CLI must be installed and logged in on the machine that runs the host. The provider uses the CLI's own login
and never handles keys. The process inherits the host's permissions; read the full README before using it in a server.

## Install

```shell
dotnet add package AITaskAgent.Extensions.Llm.ClaudeCode --prerelease
```

It depends on `AITaskAgent.Extensions.Llm`.

## Minimal example

<!-- snippet: context
IServiceCollection services = null!;
-->
```csharp
using AITaskAgent.ClaudeCode;
using AITaskAgent.Configuration;

services.AddAITaskAgent();
services.AddClaudeCodeLlmService();   // registers the "claude-code" ILlmService
```

<!-- snippet: skip fragment of appsettings.json -->
```json
"AITaskAgent": { "LlmProviders": {
  "Providers": { "ClaudeCode": { "ServiceType": "claude-code" } },
  "DefaultProfile": "writer",
  "Profiles": { "writer": { "Provider": "ClaudeCode", "Model": "sonnet" } }
} }
```

Without `BaseUrl`, `claude` is looked up in `PATH`; `BaseUrl` can be set to the path of the executable. The model list is
the aliases `haiku`, `opus` and `sonnet`.

## Documentation

- [Configuration](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/configuration.md), [LLM steps](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/llm-steps.md)
- [Full README](https://github.com/jlrozano/AITaskAgent/blob/master/ClaudeCodeLlmService/README.md) (tool modes, sessions, isolation, quota, options)

License: MIT.
