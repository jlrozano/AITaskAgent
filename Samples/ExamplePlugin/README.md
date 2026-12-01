# ExamplePlugin

The smallest folder plugin of the workflow designer: one step, `ExampleUppercase`, and the `ExampleExtension : IExtension` that drives it. How plugins work in the framework (manifest, `IExtension`, `Info()`, trust by hash) is described in [Plugins](../../docs/extensibility/plugins.md).

- `ExamplePlugin.cs`: `UppercaseStep` (`[StepTag("ExampleUppercase")]`, a public `StepBase` over `IStepResult` → `JsonStepResult`), which the loader
  registers through `ExampleExtension` (`Register` = `AddStepsFromAssembly`; `ConfigurationType` = `ExampleOptions`, so the designer shows `Suffix` as the
  schema of the section; `Info()` = the same by discovery). The step upper-cases `text` (or the previous result) and appends `Suffix`, read from
  `IConfiguration` at `AITaskAgent:Plugins:Example:Suffix`, which is where the `Plugins.Example` section of a package's `config.json` arrives.
- `plugin.json`: the manifest of the folder (`id` = `Example`, integer `contract` = 1, `assemblies` = `["ExamplePlugin.dll"]`, the only assembly
  scanned; optional `version`, `description`).

Before approval the loader only reads the assembly's metadata (the trust dialog shows the step and the entry point `ExamplePlugin.ExampleExtension`);
after approval it calls `Info()` and runs `Register`, compares them (`info-mismatch` if they differ) and the engine wires what was registered.

## Try it

```powershell
dotnet publish Samples/ExamplePlugin -c Release -o <workspace>/plugins/Example
dotnet run --project Samples/WorkflowDesigner.Cli -- plugin verify <workspace>/plugins/Example
dotnet run --project Samples/WorkflowDesigner.Cli -- plugin trust <workspace>/plugins/Example --workspace <workspace>
dotnet run --project Samples/WorkflowDesigner.Cli -- list-steps --data <workspace>/data
```

`plugin trust` records the folder in `<workspace>/data/plugins/plugins.json`; `list-steps` loads what is recorded there (the `--data` of a workspace
is `<workspace>/data`). The designer finds the same folder under `<workspace>/plugins` and lists it as pending until it is approved in
its installed-plugins panel («Plugins instalados»; the designer's UI is in Spanish).

The folder must hold `plugin.json` and `ExamplePlugin.dll`; publishing also leaves `ExamplePlugin.deps.json`. The framework DLLs (`AITaskAgent.*`,
Newtonsoft.Json, …) are never loaded from the folder, the host supplies them (the project references the core with `Private=false` for that reason).
The folder is approved by its tree hash: any change to a file of the folder asks for approval again (and loading the new content needs a restart).

A plugin runs in the host's process with its permissions. Only approve what you would run.

The test projects of the designer (`WorkflowDesigner.Core.Tests`, `WorkflowDesigner.Cli.Tests`, `WorkflowDesignerWeb.Tests`) reference this project so
its DLL sits beside the test assembly; the tests copy it into temporary folders with a manifest of their own and compile variants with Roslyn
(`Samples/TestShared/PluginTestFixture.cs`).

## See also

- [Plugins](../../docs/extensibility/plugins.md)
- [`Samples/WorkflowDesigner.Cli`](../WorkflowDesigner.Cli/README.md) — the `plugin` commands
