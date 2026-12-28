# AITaskAgent.Yaml

Declarative AITaskAgent pipelines in YAML. Each step is a map with an `id` and a `type` (a tag of the step registry); the
other keys are the step's public properties, validated by name and type when the pipeline is built. Inputs and outputs are
JSON validated at run time against JSON Schema files. No C# is generated.

## Install

```shell
dotnet add package AITaskAgent.Yaml --prerelease
```

It depends on `AITaskAgent.Core`. The step types available in YAML are the ones registered by the extensions you add:
`LlmStep` comes from `AITaskAgent.Extensions.Llm`, `ScriptStep` from `AITaskAgent.Extensions.Script`, `CSharpStep` from
`AITaskAgent.Extensions.CSharp`. The example below therefore also needs `AITaskAgent.Extensions.Llm` (`AddAITaskAgent()`,
`LlmStep` and a provider package) and `Microsoft.Extensions.Hosting` (the generic host), which are not dependencies of this
package.

## Minimal example

```yaml
# pipelines/classify.yaml
name: Classify
steps:
  - id: classify
    type: LlmStep
    profileName: default          # LLM profile (or agent); the configured default profile when omitted
    userPrompt: "Classify this document: {{input.content}}"
```

```csharp
using AITaskAgent.Configuration;
using AITaskAgent.YAML.Configuration;
using AITaskAgent.YAML.Execution;
using AITaskAgent.YAML.Schemas;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddAITaskAgent();       // core + LlmStep (AITaskAgent.Extensions.Llm); AddAITaskAgentCore() for core steps only
builder.Services.AddAITaskAgentYaml();   // SchemaRegistry and YamlPipelineFactory
using IHost host = builder.Build();
host.Services.UseAITaskAgent();

await host.Services.GetRequiredService<SchemaRegistry>().LoadFromFolderAsync("schemas");
YamlPipeline pipeline = await host.Services.GetRequiredService<YamlPipelineFactory>().CreateFromFolderAsync("pipelines");
var result = await pipeline.ExecuteAsync(new { content = "Invoice 2024-001 ..." });
```

## Documentation

- [YAML pipelines](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/yaml-pipelines.md)
- [Hooks and validators](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/hooks-and-validators.md)

License: MIT.
