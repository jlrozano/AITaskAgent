# AITaskAgent.Extensions.CSharp

`CSharpStep` for AITaskAgent: C# written inside a declarative (YAML) pipeline, compiled with Roslyn and run in the host
process with the full API (`PipelineContext`, previous result, `NextSteps`). It is meant for YAML packages and visual
workflow designers; in a C# application, write a custom step instead.

**Not isolated**: the code runs with the host's permissions. Use it for trusted code only; an `ICSharpExecutionPolicy`
registered in DI can deny a step, hook or validator before it runs.

## Install

```shell
dotnet add package AITaskAgent.Extensions.CSharp --prerelease
```

It depends on `AITaskAgent.Core`. To declare the step in YAML, add `AITaskAgent.Yaml` too.

## Minimal example

<!-- snippet: context
IServiceCollection services = null!;
-->
```csharp
using AITaskAgent.Configuration;
using AITaskAgent.CSharp;

services.AddAITaskAgentCore();
services.AddCSharpExtension();   // registers the CSharpStep tag

// The host compiles the bodies of the package's CSharpSteps into one unit and registers it.
var compiler = new CSharpUnitCompiler(new CSharpCompileOptions { CacheDirectory = "csharp-cache" });
UnitCompilation compilation = await compiler.CompileAsync(CSharpUnitSources.Of(
[
    new CSharpStepSource("Normalize", "var name = call.InputAs<string>() ?? \"\"; return call.Ok(name.Trim());")
]));
if (compilation.Success)
    services.AddCSharpUnit(compilation.Unit!, packageName: "my-package");
```

```yaml
- id: Normalize            # matches the StepId compiled above
  type: CSharpStep
  code: |
    var name = call.InputAs<string>() ?? "";
    return call.Ok(name.Trim());
```

## Documentation

- [YAML pipelines](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/yaml-pipelines.md)
- [Hooks and validators](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/hooks-and-validators.md)
- [Full README](https://github.com/jlrozano/AITaskAgent/blob/master/AITaskAgent.Extensions.CSharp/README.md)

License: MIT.
