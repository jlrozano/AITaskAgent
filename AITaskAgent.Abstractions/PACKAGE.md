# AITaskAgent.Abstractions

Contracts of the AITaskAgent framework, shared by the engine, its extensions and plugins: steps and results (`IStep`,
`IStepResult`), the step registry (`IStepRegistry`), extensions (`IExtension`, `IExtensionBuilder`), the pipeline
(`IPipeline`), validators and middlewares (`IStepValidator`, `IPipelineMiddleware`) and the attributes a step or a plugin
uses (`[StepTag]`, `[Hook]`). It contains no engine: the engine is `AITaskAgent.Core`.

## Install

```shell
dotnet add package AITaskAgent.Abstractions --prerelease
```

## Minimal example

An extension is the entry point a host or a plugin loader uses to register steps:

<!-- snippet: context
abstract class NormaliseStep(string name) : AITaskAgent.Core.Steps.StepBase(name, typeof(string), typeof(string));
-->
```csharp
using AITaskAgent.Core.Abstractions;

public sealed class MyStepsExtension : IExtension
{
    public string Name => "MyCompany.Steps";

    // NormaliseStep is a step of yours (an IStep), usually tagged [StepTag("Normalise")] so YAML can declare it.
    public void Register(IExtensionBuilder builder) => builder.AddStep<NormaliseStep>();
}
```

A host adds it with `services.AddExtension(new MyStepsExtension())` (in `AITaskAgent.Core`), or loads it as a plugin with
`AITaskAgent.NugetLoader`.

## Documentation

- [Core concepts](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/core-concepts.md)
- [Steps](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/steps.md)
- [Custom extensions](https://github.com/jlrozano/AITaskAgent/blob/master/docs/extensibility/custom-extensions.md)
- [Plugins](https://github.com/jlrozano/AITaskAgent/blob/master/docs/extensibility/plugins.md)

License: MIT.
