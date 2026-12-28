# AITaskAgent.Extensions.CSharp

Optional extension: `type: CSharpStep` runs C# written in a declarative pipeline, **in the host process**, with the full API (`PipelineContext`,
previous result, `NextSteps`). It is meant for YAML packages and visual workflow designers, where the code lives in the package rather than in a
C# project; in a C# application, write a [custom step](../docs/extensibility/custom-steps.md) instead. Roslyn and
`NJsonSchema.CodeGeneration.CSharp` live only here; the framework and the YAML engine do not reference them.

<!-- snippet: context
IServiceCollection services = null!;
-->
```csharp
services.AddAITaskAgentCore().AddAITaskAgentYaml();
services.AddCSharpExtension();          // registers the CSharpStep tag (idempotent)
```

```yaml
- id: Normalize
  type: CSharpStep
  code: |
    var name = call.InputAs<string>() ?? "";
    return call.Ok(new { name = Strings.Title(name) });   // Strings: a class of csharp/shared.cs
```

- The host compiles all `CSharpStep` bodies of a package, plus the shared declarations (`csharp/shared.cs`) and one class per package
  schema, into **one assembly**: `new CSharpUnitCompiler(options).CompileAsync(sources)` with `CSharpUnitSources` (one `CSharpStepSource(StepId, Code,
  FirstLine)` per step, the shared text and the schemas) returns a `UnitCompilation` (`Success`, `Unit`, `Diagnostics`). The host registers the unit
  with `services.AddCSharpUnit(compilation.Unit, packageName)`; each `CSharpStep` looks up the method compiled for its `Name` (the YAML `id`). Without a
  registered unit, with a unit that has no method for that id, or with one whose method was compiled from another body of the step
  (another version of the package; line endings and trailing white space aside), the step returns an error result instead of
  running the old code: compile and register the unit again when the code changes.
- **One unit per service collection: call `AddCSharpUnit` once.** A second call replaces the compiled steps (`RemoveAll<ICSharpUnit>`) but
  not the hook registry the first one wrapped: hooks with the same names in both units make resolving `IHookRegistry` fail («defined more
  than once»), and otherwise the first unit's hooks stay. The service provider disposes the unit with itself once a `CSharpStep` has resolved it.
- `[Hook]`, `[Validator]`, `[ResultValidator]` on public static methods of `shared.cs` are registered in `IHookRegistry` as
  `Class.Method` (`[Hook(Name = "…")]` sets another name), source `unit:<package>`. The registry is decorated, not replaced; a name that
  another source also registers is an error («defined more than once») when the provider first resolves `IHookRegistry`. What is
  decorated is the registry registered when `AddCSharpUnit` is called, so call it after every other hook registration
  (`AddAITaskAgentYaml`, `AddExtension` of an extension with hooks, `GetOrAddHookRegistry`): a registry registered later can take its
  place, and then the unit's hooks are not found. `[ResponseType("Name")]` on a class makes the unit compute its schema
  (`CSharpUnit.ResponseTypes`), but `AddCSharpUnit` does **not** add it to `SchemaRegistry`: the host adds the schemas it wants
  (`schemas.Add(t.Name, t.Schema)` for each entry with a schema).
  The four attributes live in `AITaskAgent.Abstractions` (namespace `AITaskAgent.Core.Hooks`, a global using of the unit); plugins use the same
  attributes (see [Plugins](../docs/extensibility/plugins.md)).
- What a body tells the outside while it runs: `call.Log(message, level = Information)` writes to the `ILogger` of category
  `CSharpStep.<step id>` of the run's `ILoggerFactory` (`StepCall.LogCategoryPrefix`, `StepCall.LogCategory(stepName)`: a host routes the
  log of each step by that category); `call.Progress(message, current = null, total = null)` and
  `Task call.ProgressAsync(message, current = null, total = null, eventType = "progress")` send a `StepProgressEvent` named after the step
  through the context's event channel (`PipelineContext.SendEventAsync`; `StepCall.ProgressEventType` is the default `EventType`).
  `Progress` is `ProgressAsync` waited for (the framework's channel hands the event over without waiting). Neither fails the step:
  without a logger factory or an event channel nothing is written or sent.
- Diagnostics are mapped through `#line` to the YAML line and to the line inside the body (`CSharpDiagnostic`).
- Cache: SHA-256 of the sources, emitted DLL/PDB in memory and, with `CSharpCompileOptions.CacheDirectory`, on disk. Each call returns a
  new `CSharpUnit` over its own collectible `AssemblyLoadContext`; dispose it (a service provider does) to unload.
- Cost, measured on one development machine with a small unit: first compile in a process about 0.9 s, the same sources again in the
  process about 20 ms (load only), a new process with the disk cache about 100 ms.

**Not isolated.** The code runs with the host's permissions; cancellation is cooperative (`call.CancellationToken`). A package
that carries C# must be trusted before it runs (`ICSharpExecutionPolicy`, `string? Deny(CSharpExecution request)`; the request carries
`Kind` (`Step`, `Hook`, `Validator`, `ResultValidator`), `Name` (step id, or `Class.Method`) and `Package`). Every kind of unit code asks it:
`CSharpStep` when it executes (a denial is the step's error), and the unit's `[Hook]`, `[Validator]` and `[ResultValidator]` methods when the
YAML binds them (a denial makes the pipeline fail to build with the reason; hooks of other sources are not affected). The policy is resolved
from the provider when asked, so it may be registered before or after `AddCSharpUnit`. Loading a unit runs
none of the author's code: a `[ModuleInitializer]` is a compile error (`WFCS009`) and an assembly that has one is refused before it is
loaded (`WFCS007`). The reference set is an allowlist (no `System.Diagnostics.Process`, no
`System.Net.*` but `System.Net.Primitives`, no `System.Console`): it stops mistakes, not malice.

## The `StepCall` API

| Member | What it does |
|---|---|
| `Input`, `InputAs<T>()` | The previous result, and its value converted to `T`. |
| `Context`, `Get<T>(key)`, `Set(key, value)` | The `PipelineContext` and its `Metadata` (values stored as JSON). |
| `Attempt`, `LastResult`, `Services`, `CancellationToken` | Attempt number, previous attempt's result, run services, cooperative cancellation. |
| `Ok(value)`, `Ok(value, nextSteps)`, `Fail(message, exception?)` | Results (`JsonStepResult` or an error result). |
| `CreateStep(tag, id, config?)` | Builds a registered step, for `NextSteps`. |
| `Log`, `Progress`, `ProgressAsync` | Logging and progress events, described above. |

`CSharpStep` sets `MaxRetries = 1`: a failing body is deterministic, so it is not retried. An exception thrown by the body becomes an error result
whose message names the YAML line (`workflow.yaml, line N`) thanks to the `#line` mapping.

## See also

- [Plugins](../docs/extensibility/plugins.md): the attributes shared with plugins and the code-carrying steps.
- [Hooks and validators](../docs/guides/hooks-and-validators.md): what `[Hook]`, `[Validator]` and `[ResultValidator]` methods may look like.
- [YAML pipelines](../docs/guides/yaml-pipelines.md).
