# AITaskAgent.Extensions.Script

`ScriptStep` for AITaskAgent: JavaScript declared in a YAML pipeline (`type: ScriptStep`), run on V8. All the scripts of a
run are compiled once in one worker process per pipeline run; every call runs in a fresh V8 context with time, heap and
stack limits, and the host never loads V8. Host functions and libraries are closed by default: a step declares what it
uses and the host grants it.

The package also carries the script worker process (`AITaskAgent.Extensions.Script.Worker`), which it copies to the
application's output and publish folders. V8's native files come for `win-x64` and `linux-x64` only.

## Install

```shell
dotnet add package AITaskAgent.Extensions.Script --prerelease
```

It depends on `AITaskAgent.Core`. To declare the step in YAML, add `AITaskAgent.Yaml` too.

## Minimal example

<!-- snippet: context
IServiceCollection services = null!;
-->
```csharp
using AITaskAgent.Configuration;
using AITaskAgent.Script.Configuration;

services.AddAITaskAgentCore().AddScriptExtension();
```

```yaml
- id: totals
  type: ScriptStep
  timeoutMs: 2000      # 5000 by default
  script: |
    return { total: input.lines.reduce((s, l) => s + l.qty * l.unitPrice, 0) };
```

The text of `script` is the body of `function (input, context)`; the value it returns is the step's result.

## Documentation

- [YAML pipelines, ScriptStep](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/yaml-pipelines.md#scriptstep-javascript-declarable)
- [Hooks and validators](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/hooks-and-validators.md)
- [Full README](https://github.com/jlrozano/AITaskAgent/blob/master/AITaskAgent.Extensions.Script/README.md)

License: MIT.
