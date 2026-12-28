# Plugins

A **plugin** is an [extension](custom-extensions.md) that the application does not reference at compile time: a NuGet package or a folder of DLLs that
the host installs and loads while it runs. The framework itself never loads assemblies; `AITaskAgent.NugetLoader` is the optional library a host
uses for that. This guide covers the contract a plugin author writes against, how a host loads plugins with `PluginLoader`, what the host still has
to wire by hand, and what a step needs so that a designer that does not know it can list and configure it.

Use a plain extension (`services.AddExtension(...)`) when the application references the assembly; use a plugin when the set of extensions is
decided after deployment (a workflow designer, a tool that lets users add steps).

## The entry point: `IExtension`

A plugin is driven by one public, concrete class that implements `IExtension` (namespace `AITaskAgent.Core.Abstractions`, assembly
`AITaskAgent.Abstractions`) and has a public parameterless constructor. It is the same interface an in-process extension implements:

| Member | Default | Purpose |
|---|---|---|
| `string Name` | required | Unique name; a second extension with the same name in a service collection is ignored. |
| `void Register(IExtensionBuilder builder)` | required | Registers services, steps, hooks, response types, tools, templates. |
| `ExtensionInfo Info()` | `ExtensionInfo.Empty` | Declaration of what `Register` will register. Information only. |
| `Type? ConfigurationType` | `null` | The options class whose public properties are the extension's settings. |
| `JsonSchema? ConfigurationModel()` | schema of `ConfigurationType` | JSON Schema of the settings (`TypeSchemaBuilder`, configuration flavour). |
| `IReadOnlyDictionary<string, string?> ConfigurationDefaults(PluginContext)` | empty | Default values as flat keys relative to the extension's section. |
| `IReadOnlyList<string> RootSections` | empty | Top-level sections the host lifts from the extension's section to the configuration root. Never `AITaskAgent` or a path with `:` (`PluginConfigurationRules.Problem`). |

`ConfigurationDefaults` and `RootSections` are only read by a host that gives the extension a configuration section of its own; a plain
`AddExtension` ignores them.

### What the builder accepts

`IExtensionBuilder` has required members (`Services`, `Steps`, the two `AddStep` overloads and `AddStepsFromAssembly`) and several members with a default body.
What they do depends on the builder that runs `Register`:

| Member | `services.AddExtension(...)` (plain host) | `PluginLoader` / `PluginExtensionRunner` |
|---|---|---|
| `AddStep`, `AddStepsFromAssembly` | registered in the collection's `IStepRegistry` | captured; `PluginLoader` then registers them in its registry, a host that uses the runner registers `Capture.CapturedSteps` itself |
| `AddHook`, `AddHooksFromAssembly` | added to the collection's `HookRegistry` (source `di`, via `GetOrAddHookRegistry`) | captured; returned in `LoadedPlugin.Hooks` |
| `AddResponseType`, `AddResponseTypesFromAssembly` | a `RegisteredResponseType` service, **not consumed by the framework** (see [Pitfalls](#pitfalls)) | captured; returned in `LoadedPlugin.ResponseTypes` |
| `AddToolType`, `AddToolInstance`, `AddToolSourceInstance` | DI singletons under `ITool` / `IToolSource` | captured |
| `AddTemplateSourceInstance` | DI singleton `ITemplateSource` | captured |
| `AddScriptObject` | `RegisteredScriptObject` service (read by the JavaScript extension) | captured |
| `Plugin` | `null` | the plugin's `PluginContext` (id, version, folder, section) |

In a custom builder that does not implement them, the default bodies of `AddHook`, `AddResponseType`, `AddToolType`, `AddToolInstance`,
`AddToolSourceInstance` and `AddTemplateSourceInstance` throw `NotSupportedException` (the two `*FromAssembly` methods call `AddHook` /
`AddResponseType`); the default body of `AddScriptObject` adds a `RegisteredScriptObject` to `Services`, which every builder has.

### Declaring with `Info()`

`Info()` returns an `ExtensionInfo`: a list of `ExtensionEntry(Kind, Name, Type, Description)` with kinds from `ExtensionKinds` (`step`, `tool`,
`toolSource`, `hook`, `validator`, `resultValidator`, `responseType`, `templateSource`, `configuration`, `rootSection`, `scriptObject`, and
`scriptLibrary`, which hosts list for a plugin's `js/*.js` files but which no registration ever reports). A loader
compares it with what `Register` really registered (`ExtensionInfo.Difference`); a mismatch is the warning `info-mismatch`, not an error.
`ExtensionDiscovery.Describe(assembly)` builds the declaration of what `AddStepsFromAssembly`, `AddHooksFromAssembly` and
`AddResponseTypesFromAssembly` would register.

## A minimal plugin

This is `Samples/ExamplePlugin`: one step and one options class.

```csharp
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Attributes;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Core.Steps;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using System.ComponentModel;

public sealed class ExampleExtension : IExtension
{
    public string Name => "Example";

    public Type? ConfigurationType => typeof(ExampleOptions);

    public void Register(IExtensionBuilder builder)
        => builder.AddStepsFromAssembly(typeof(ExampleExtension).Assembly);

    public ExtensionInfo Info() => ExtensionDiscovery.Describe(typeof(ExampleExtension).Assembly)
        .With(ExtensionEntry.For(ExtensionKinds.Configuration, typeof(ExampleOptions)));
}

public sealed class ExampleOptions
{
    [Description("Text appended to the upper-cased text.")]
    public string Suffix { get; set; } = string.Empty;
}

[StepTag("ExampleUppercase")]
[Description("Upper-cases the text (or the previous result's text) and appends the configured suffix.")]
public sealed class UppercaseStep : StepBase
{
    public const string SuffixKey = "AITaskAgent:Plugins:Example:Suffix";

    public UppercaseStep() : base("ExampleUppercase", typeof(IStepResult), typeof(JsonStepResult)) => MaxRetries = 1;

    [Description("Text to transform; empty means the previous step's result.")]
    public string? Text { get; set; }

    protected override Task<IStepResult> ExecuteAsync(
        IStepResult input, PipelineContext context, int attempt, IStepResult? lastStepResult, CancellationToken cancellationToken)
    {
        string source = !string.IsNullOrEmpty(Text)
            ? Text
            : (input.Value as JToken)?.ToString() ?? input.Value?.ToString() ?? string.Empty;
        string suffix = context.ServiceProvider.GetService<IConfiguration>()?[SuffixKey] ?? string.Empty;
        return Task.FromResult<IStepResult>(new JsonStepResult(this, new JValue(source.ToUpperInvariant() + suffix)));
    }
}
```

The `AITaskAgent:Plugins:<id>` section is where the sample workflow designer exposes a plugin's settings; another host may choose another place.

The project references the framework with `<Private>false</Private>` and `<ExcludeAssets>runtime</ExcludeAssets>`: the framework assemblies
(`AITaskAgent.*`, `Microsoft.Extensions.*`, …) always come from the host, never from the plugin folder. A folder plugin carries a `plugin.json`:

```json
{
  "id": "Example",
  "version": "1.0.0",
  "contract": 1,
  "assemblies": [ "ExamplePlugin.dll" ],
  "description": "Minimal example plugin: the ExampleUppercase step and the Plugins.Example section."
}
```

`id` is checked as a NuGet id; `contract` must not be higher than `PluginFolder.SupportedContract` (1); `assemblies` are the only DLLs scanned for
contributions; `"extension": "Full.Type.Name"` names the `IExtension` when the plugin has several. Without a manifest the main DLL is
`<folder>.dll` or the only DLL, and the id is the folder name. A legacy `extension.json` is still read, with the warning `legacy-manifest`.
A folder on a network or device path is refused (`invalid-plugin`).

A NuGet plugin is a regular package: its own assemblies are the `lib/<tfm>` DLLs of the package (never those of its dependencies). A package that
contains `plugin/plugin.json` is read as a folder plugin inside the package.

### Plugins without `IExtension`

A plugin with no `IExtension` class is loaded by type discovery over its own assemblies:

- `IStep` classes that are public, concrete and non-generic; the tag is `[StepTag]`, else `Type.FullName` (`RegisteredStep.Tagged` is `false`).
  This differs from `IStepRegistry.Add`, whose fallback is the short class name.
- `ITool` classes with a public parameterless constructor, and `IToolSource` classes.
- `public static` methods with `[Hook]`, `[Validator]` or `[ResultValidator]` (name `[Hook(Name = …)]`, else `Class.Method`).
- Classes with `[ResponseType]` / `[ResponseType("Name")]`.
- `ITemplateSource` classes, and at most one `IPluginConfiguration` (two is `multiple-configurations`). Like the `IToolSource` classes, they must be
  public and concrete with a public parameterless constructor.

Prefer an `IExtension`: discovery cannot register services, and the declaration in `Info()` is what a trust dialog shows.

## Loading plugins with `PluginLoader`

<!-- snippet: with allow-list-trust -->
<!-- snippet: context
WebApplication app = null!;
string localRepositoryFolder = "";
string dataDir = "";
string pluginFolder = "";
ILogger logger = null!;
void Log(LoadReport report) { }
-->
```csharp
using AITaskAgent.Core.Abstractions;
using AITaskAgent.NugetLoader;
using Microsoft.Extensions.DependencyInjection;

// Fragment: app, localRepositoryFolder, dataDir, pluginFolder, logger and Log belong to the host.
IStepRegistry registry = app.Services.GetRequiredService<IStepRegistry>();
PluginLoader plugins = new(new PluginLoaderOptions
{
    Sources = [localRepositoryFolder, "https://api.nuget.org/v3/index.json"],  // folders or URLs
    AllowNetwork = true,                         // default false: only the cache and existing locks
    CacheDirectory = Path.Combine(dataDir, "nuget"),
    InstallDirectory = dataDir,                  // plugins.json and plugin-locks/
    Accept = plugin => [],                       // the host's last veto; return problems to refuse
}, registry, new AllowListTrust(new HashSet<string> { "Acme.Steps" }), logger);

foreach (LoadReport report in await plugins.LoadInstalledAsync())   // at start: never reads a source
    Log(report);

LoadReport nuget = await plugins.InstallAsync("Acme.Steps", "1.2.0");      // exact version or range, never floating
LoadReport folder = await plugins.InstallFolderAsync(pluginFolder);       // used in place, nothing is copied
```

| Option | Default | Meaning |
|---|---|---|
| `Sources` | empty | NuGet sources (folders or URLs). |
| `CacheDirectory`, `InstallDirectory` | required | Package cache; where `plugins.json` and the locks are written. |
| `AllowNetwork` | `false` | Resolve against the sources. Without it only the cache and locks already written are used. |
| `AllowRemote` | `true` | `false` reads local folder sources only: URLs and UNC or device paths are left out. |
| `TargetFramework` | `net10.0` | Framework of the `lib/` folder used. |
| `MaxFolderFiles` | 20 000 | Most files a folder plugin may have (all are hashed); more is `invalid-plugin`. |
| `MaxExtractedEntryBytes`, `MaxExtractedPackageBytes` | 256 MiB, 1 GiB | Decompression limits. |
| `LegacyStepPackagesDirectory`, `SourcesOptionName` | `null` | Migration of an older store; the option name quoted when no source is configured. |
| `Accept` | `null` | Called after approval and loading, before registration: returned problems refuse the whole plugin. |

Lifecycle of an install:

1. The package is resolved and locked (NuGet) or the folder is hashed (folder). The contributions are read **from metadata**, without loading anything.
   Collisions are checked here: a step tag another plugin or the host has, or a hook or response type name another plugin has (see
   [Pitfalls](#pitfalls)).
2. `ITrustPolicy.ApproveAsync(TrustRequest)` is asked. Nothing is loaded before it says yes.
3. The plugin's assemblies are loaded into an isolated load context. If it has an `IExtension`, it is created there, `Info()` is called and
   `Register` runs against a capturing builder; otherwise the discovery rules apply. Collisions are checked again.
4. `Accept` runs; then the steps are registered in the loader's `IStepRegistry` and the plugin is recorded in `plugins.json` with the approved hash.
   `PluginsChanged` is raised.

Install and reload methods report problems in the `LoadReport` instead of throwing (an I/O failure of the install folder becomes the problem
`store-failed`); they do throw on cancellation, on an exception of the trust policy or of `Accept`, and on a blank folder (`ArgumentException`). Check `Approved`, `Recorded`, `Registered`, `Skipped`, `Problems` (`LoadProblem(Code, Message)`) and `RestartRequired`.
The codes are listed in the XML documentation of `LoadProblem`; the ones a plugin author meets most are `collision`, `multiple-extensions`,
`extension-not-found`, `invalid-extension`, `extension-failed` (`Register` threw), and the warnings `info-mismatch` and `info-failed`.

Other members: `Installed` and `Loaded` (snapshots), `RemoveAsync(id)` (removes the record; the types stay loaded until the process restarts),
the static `PluginLoader.InspectFolder(folder)` (manifest, tree hash and contributions without loading or recording anything, for a "pending approval" list) and
`ContentConflict(id, version, sha512)`.

### Trust policy

<!-- snippet: name allow-list-trust -->
```csharp
using AITaskAgent.NugetLoader;

public sealed class AllowListTrust(IReadOnlySet<string> allowedIds) : ITrustPolicy
{
    public ValueTask<bool> ApproveAsync(TrustRequest request, CancellationToken cancellationToken)
        => ValueTask.FromResult(allowedIds.Contains(request.Id) && request.NativeLibraries.Count == 0);
}
```

`TrustRequest` carries the exact content to approve: `Id`, `Version`, `Sha512` (of the locked `.nupkg`, or of the whole folder tree),
`Dependencies` (the rest of the NuGet closure), `Assemblies`, `NativeLibraries`, `Origin`, `Folder`, `Kind` (`Install`, `Update`, `Changed`) and
`Contributions` (read from metadata). The approved hash is remembered: a reload with the same content asks nothing; changed content asks again
with `Kind = Changed`. `AlwaysTrust.Instance` approves everything (tests, automation that decided elsewhere); `NeverTrust.Instance` loads only what
was already approved.

### Wiring what the loader does not

The loader registers **steps only**. Everything else in a `LoadedPlugin` is for the host:

<!-- snippet: context
WebApplicationBuilder builder = null!;
WebApplication app = null!;
PluginLoader plugins = null!;
-->
```csharp
// Fragment. using AITaskAgent.Configuration; AITaskAgent.Core.Execution; AITaskAgent.Core.Hooks; AITaskAgent.NugetLoader; AITaskAgent.YAML.Schemas;
// Before building the provider: keep the hook registry instance the YAML engine will use.
HookRegistry hooks = builder.Services.GetOrAddHookRegistry();
// ...
foreach (LoadedPlugin p in plugins.Loaded)
{
    PluginRegistration.AddHooks(hooks, p);   // source "plugin:<id>"; throws on a name already registered

    SchemaRegistry schemas = app.Services.GetRequiredService<SchemaRegistry>();
    foreach (PluginResponseType r in p.ResponseTypes)
        if (ResponseSchemaBuilder.Build(r.Type) is { } schema)
            schemas.Add(r.Name, schema);

    // p.Tools (parameterless ITool types), p.ToolSources, p.TemplateSources, p.Configuration,
    // and for an IExtension-driven plugin p.Extension (instances and the IServiceCollection it registered into).
}
```

`PluginExtensionRunner.Run(extension, pluginContext, registry, problems)` runs an `IExtension` the same way the loader does (Info, Register against
an `ExtensionCapture`, comparison) for a host that references the plugin directly.

### Plugin settings: `IPluginConfiguration` and `PluginContext`

`PluginContext(Id, Version, Folder, Section)` is what a plugin receives when the host builds its contributions: `IExtensionBuilder.Plugin` during
`Register`, `IToolSource.Create(PluginContext)`, `ConfigurationDefaults(PluginContext)`. `Section` is the plugin's own `IConfiguration`
section (empty when it has none). While `PluginLoader` runs `Register` it is always empty: the loader does not compose configuration.

A plugin without `IExtension` declares its settings with at most one `IPluginConfiguration` class (public parameterless constructor):
`OptionsType`, `Schema()` (by default `TypeSchemaBuilder.Build(OptionsType, configuration: true)`), `Defaults(PluginContext)` and `RootSections`.
A plugin with `IExtension` uses `ConfigurationType`, `ConfigurationModel()`, `ConfigurationDefaults` and `RootSections` instead. In both cases
the plugin only describes its configuration; composing it is the host's decision, and the host's values win over the defaults.
The configuration flavour of the schema describes nested classes, lists and string-keyed dictionaries, marks as required only `[Required]` or C#
`required` members, and gives a string with `[PasswordPropertyText]` or `[DataType(DataType.Password)]` the format `password`.

## Making a step configurable by a designer that does not know it

A host that lists and edits steps it has never seen (the sample workflow designer does this in `StepCatalog`) only uses framework contracts:

1. `IStepRegistry.GetRegisteredTypes()` for the tags.
2. `IStepRegistry.Describe(tag)` → `StepDescription` with `TagName`, `StepType`, `Description` (the class's `[Description]`, looked up through
   the base classes) and `Parameters`, a JSON Schema of the step's settings built by `TypeSchemaBuilder.Build(type)` (flat flavour).
3. The container properties, found by type: a public settable property of type `List<IStep>` (or an interface it implements) or
   `Dictionary<string, List<IStep>>` is a nested list or map of steps, not a setting.
4. Whether the step accepts `inputSchema`/`outputSchema`: it implements `IJsonSchemaStep`.
5. For a `StepBase` subclass, its hook slots (`HookSlots.For(type)`) and the `hooks`, `validators` and `resultValidators` keys.

Plugin-level settings are a different contract: `IExtension.ConfigurationType` / `IPluginConfiguration` above.

What the step author must do:

- **Register it under a stable tag**: `[StepTag("MyStep")]` (the assembly scan skips classes without it).
- **Expose each setting as a public property with a public `set` or `init`.** That is what both the schema and the YAML population
  (`StepRegistry.Create` populates the instance from the JSON) use. Mark with Newtonsoft's `[JsonIgnore]` what must not be configurable;
  `[JsonProperty("name")]` changes the key, otherwise it is the camelCase property name.
- **Describe it**: `[Description]` on the class and on each property (`System.ComponentModel`).
- **Use types the schema understands**: `string`, `int`/`long` (integer), `double`/`float`/`decimal` (number), `bool`, `DateTime` (string,
  `date-time`), enums (string with the enum values), arrays/lists (typed items only for primitives) and string-keyed dictionaries (object). Any
  other type (`TimeSpan`, a class) is left untyped.
- **Make optional settings nullable.** In the flat flavour a property is required when it has `[Required]` **or is not nullable**: `string Suffix`
  and `int Count` are listed as required, `string? Suffix` and `int? Count` are not.
- **Implement `IJsonSchemaStep`** (`InputJsonSchema`, `OutputJsonSchema`, both `[JsonIgnore]`) if the step takes schemas; a step without it rejects
  the `inputSchema`/`outputSchema` keys.
- **Type nested steps as `List<IStep>` / `Dictionary<string, List<IStep>>`** so they are built recursively and shown as containers.

Notes:

- There is no attribute for default values: the property initializer applies at run time, but it is not part of the schema. Say it in the
  `[Description]` text.
- Public settable properties of the base class are part of the schema too: for `StepBase` that is `maxRetries` (an `int`, therefore listed as required)
  and `timeout` (`TimeSpan?`, untyped). `Hooks`, `Enrichable`, `DisplayStart` and `DisplayEnd` are `[JsonIgnore]`.
- `StepBase.Schema` is a different thing: the `protected` JSON Schema of the step's **output value** (used by LLM steps for the response format); it is
  not read by `Describe`.
- Editor hints such as the code editor shown for `ScriptStep.script` are internal to the sample designer and keyed on its own categories; they are
  not a contract a plugin can use.

## Code-carrying steps: `ScriptStep` and `CSharpStep`

`ScriptStep` (JavaScript, `AITaskAgent.Extensions.Script`) and `CSharpStep` (C#, `AITaskAgent.Extensions.CSharp`) are **declarative** steps: their
code is written in a YAML package and edited in a designer, not in a C# project. What a plugin can contribute to them:

- **JavaScript libraries**: the `js/*.js` files of the plugin folder (`plugin/js/` inside a `.nupkg`), read by `ScriptLibraryFolder.Load(folder, owner)`
  and registered by the host as `ScriptLibrary` entries; a `ScriptStep` opens one with `uses:` and `require('name')`, a validator or hook names
  `js:<library>.<function>`.
- **Script objects**: `builder.AddScriptObject(name, type, ...)` offers the public instance methods of a .NET class to scripts as
  `host.<name>.<method>(args)`.
- **Hooks, validators and response types**: the `[Hook]`, `[Validator]`, `[ResultValidator]` and `[ResponseType]` attributes
  (`AITaskAgent.Core.Hooks`, assembly `AITaskAgent.Abstractions`) are the same for a plugin and for the `csharp/shared.cs` of a C# unit.

The C# extension compiles a package's C# into one in-process unit; a host decides whether it may run with `ICSharpExecutionPolicy`. See the
[ScriptStep README](../../AITaskAgent.Extensions.Script/README.md) and the [CSharpStep README](../../AITaskAgent.Extensions.CSharp/README.md).

## Pitfalls

- **`AddResponseType` in a plain host registers nothing usable.** `services.AddExtension(...)` stores a `RegisteredResponseType` service and no code
  of the framework reads it: `SchemaRegistry` does not know the name until the host adds it
  (`schemas.Add(r.Name, schema)` for each `RegisteredResponseType` whose `ResponseSchemaBuilder.Build(r.Type)` is not null), as in the wiring example above.
- **Adding is live; removing and updating are not.** Load contexts are not collectible and `IStepRegistry` has no removal: `RemoveAsync` and a new
  version take effect after a restart (`restart-required`).
- **No sandbox.** A plugin runs in the host process with its permissions; the trust policy is the only barrier.
- **All or nothing.** A plugin that collides on a step tag (with another plugin or the host), or on a hook or response type name (with another
  plugin), is not registered at all. The host's own hook and response type names are not checked: check them in `Accept`, or
  `PluginRegistration.AddHooks` throws later.
- **Different tag fallbacks.** An untagged step is registered by the loader under its full name, by `IStepRegistry.Add` under its short name.
- A host without `AITaskAgent.Core` makes a plugin built on `StepBase` load its own private copy of Core.

## See also

- [Custom extensions](custom-extensions.md): the `IExtension` contract in a host that references its extensions.
- [Custom steps](custom-steps.md): writing the step itself.
- [Hooks and validators](../guides/hooks-and-validators.md): slots, `[Hook]` registration, `HookRegistry`.
- [YAML pipelines](../guides/yaml-pipelines.md): how registered steps are declared.
- [AITaskAgent.NugetLoader README](../../AITaskAgent.NugetLoader/README.md): resolver, local `.nupkg` repository and limits.
