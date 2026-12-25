# WorkflowDesigner.Core: API for Web and CLI

Summary of what `Samples/WorkflowDesigner.Core` exposes for anyone building `WorkflowDesignerWeb` and
`WorkflowDesigner.Cli` on top of it. The general contract is in `architecture.md`; this file describes what the Core
actually does, with signatures, exceptions and formats. Reference tests: `Samples/WorkflowDesigner.Core.Tests`.

Each workflow is a `.zip` **package** with its own configuration (`config.json`, which has the shape the older flat-workspace
`environment.json` had); the package API is in **§9**. Where the sections below say `environment.json`, read the package's
`config.json`. Portable encryption (`enc:v2:`, master password), the configuration library and step templates: **§10**.

Blocks marked «API summary» list signatures only: they are not compilable code.

## 1. Registration

```csharp
using Microsoft.Extensions.DependencyInjection;
using WorkflowDesigner.Core;

var services = new ServiceCollection();
services.AddWorkflowDesigner(new WorkflowDesignerOptions
{
    Workspace = "workspace",          // default <AppContext.BaseDirectory>/workspace; holds workflows/<n>.zip and library/
    DataDirectory = null,             // run data (§9.1); null = <Workspace>/data
    SuspendedRunRetention = null,     // null = suspended-run records never expire; a TimeSpan purges them when the RunManager is created
    MaxConcurrentRuns = 1,            // one more => RunLimitExceededException
    MaxRetainedRuns = 20,             // finished runs remembered (status, result, events)
    MaxEventsPerRun = 20_000,         // cap of each run's event log
    RunTimeout = null,                // null = the framework's default pipeline timeout
    ConfigureEngineServices = s => { /* plugins, tools, logging, your own ILlmService... */ }
});
```

Other options (`WorkflowDesignerOptions.cs`): `MasterKey` and `RequireMasterKeyForNewSecrets` (§10.1), `NuGetSources` and
`NuGetCacheDirectory` (NuGet per package), `ScriptFileRoots` and `ScriptGrantableFunctions` (JavaScript of a package),
`PluginDirectories`, `MaxPluginUploadBytes` (100 MiB) and `AutoDiscoverPlugins` (true) (Plugins), `MaxSessionMemoryBytes` (256 KiB)
and `MaxTurnValueChars` (32,000) (§8).

`AddWorkflowDesigner` registers as singletons (`WorkflowDesignerServiceCollectionExtensions.cs:176-239`): `WorkflowDesignerOptions`,
`StepCatalog`, `YamlReader`, `ISecretProtector` (with `TryAdd`: if the host or a test registers its own first, that one is used; by
default `SecretProtectors.ForCurrentUser()`, which only reads `enc:v1:` values and encrypts when no master password is unlocked),
`MasterKeyProvider` (`TryAdd`, §10.1), `PackageStore` (it is `IDisposable`: disposing the container releases the locks and leaves
working copies with changes so they can be recovered), `LibraryStore` and `SecretsManager` (§10), `ToolCatalog`, `HookCatalog`,
`CodeCompletion`, `PackageNuget`, `ProviderModelCatalog` (`TryAdd`, §11), `WorkflowValidator`, `RunManager` (`IAsyncDisposable`:
disposing the container cancels and waits for runs in progress), `SessionManager` and `WorkspaceMigration`. There is no
workspace-wide workspace or configuration store: each package has its own (`PackageSession.Workspace` and `.Config`, §9.3).
`YamlEmitter` is static. `services.AddPlugins(options, trust, logger?)` and `provider.LoadPluginsAsync()` add the plugin service
(see Plugins).

The host does **not** need `AddAITaskAgent`: the Core builds its own engine collection for the catalog, for each validation and
for each run (`Engine/EngineServices.cs:78-183`): `AddAITaskAgent`, `AddScriptExtension`, `AddCSharpExtension`,
`AddAITaskAgentYaml` and the package's configuration, then the loaded plugins' contributions, the designer's tool set,
`ConfigureEngineServices`, the plugins' step types, the package's C# unit and JavaScript libraries and, last, the `ExecStep` and C#
execution policies (so the host cannot replace them).

A host that has to **change workspace while it runs** (the web backend, architecture §13.5) does not call `AddWorkflowDesigner`
itself: it creates a `WorkspaceHost` (§12) and asks it for the services.

Serialization: the DTOs carry explicit `[JsonPropertyName]` (camelCase) and use `System.Text.Json`
(`JsonObject`/`JsonNode` for JSON values). `WorkflowJson.Options` (Web defaults, nulls omitted) serves the
CLI; the minimal APIs can use their default options.

### What must be in the output directory

Nothing to copy by hand. The Core's csproj references `AITaskAgent.Extensions.Script`, which in turn references the
worker: `AITaskAgent.Extensions.Script.Worker.dll` (+ `.runtimeconfig.json`, `.deps.json` and ClearScript) arrives on its own in the
`bin` of any project that references the Core. If it is published with a different layout, the environment variable
`AITASKAGENT_SCRIPT_WORKER` points to the worker dll (`AITaskAgent.Extensions.Script/Isolation/ScriptWorkerLocator.cs:14`).

## 2. Catalog — `StepCatalog`

- `CatalogDto Catalog { get; }` → `{ steps: StepTypeDto[], plugins: PluginDto[], llm?, timeouts?, pluginProblems? }` (`plugins` = the
  loaded plugins, architecture §25.9).
- `StepTypeDto`: `tag` (the registry one, not renamed: `GroupStep`, `LoopStep`, `ParallelStep`, `BreakStep`, `SwitchStep`, `LlmStep`,
  `ScriptStep`, `CSharpStep`, `ExecStep`...), `description`, `category`, `parameters` (JSON Schema from `IStepRegistry.Describe`
  **without** containers nor the structural keys; `required` cleaned the same way), `containers`, `structural`, `hookSlots`
  (architecture §14), `plugin?` and `help?` (the help topic of a `ScriptStep` or `CSharpStep`).
- `category` (`Catalog/StepCatalog.cs:265-274`), per defining assembly: `flow` (framework core steps), `llm`, `script`, `csharp`,
  `other`; `system` for the steps that act on the host machine, a rule per type (today only `ExecStep`).
- `structural`: `dependsOn` always; `inputSchema`/`outputSchema` only if the type implements `IJsonSchemaStep`; `hooks`, `validators`
  and `resultValidators` if it derives from `StepBase` (`Catalog/StepCatalog.cs:210-219`).
- `ContainerDto`: `name`, `kind` (`list` | `map`), `description?`, `execution` (`parallel` for ParallelStep's `branches`, `sequential`
  the rest). Real containers: Group/Loop `steps` (list), Parallel `branches` (**list**: each element is a branch), Switch `cases`
  (map) and `default` (list).
- `x-editor` hint inside `parameters.properties` (`Catalog/StepCatalog.cs:280-305`): `code:javascript` on `ScriptStep.script`,
  `script-libraries` / `script-host` on its `uses` / `allow`, `code:csharp` on `CSharpStep.code`, `template` on
  `LlmStep.userPrompt`/`systemPrompt`, `tools` on `LlmStep.tools`, and `seconds` on every step's `timeout` (§11).
- `ExecStep` (architecture §13.4): the catalog adds `enum` and `default` to `inheritEnvironment`, `type: array` with `items` to `args`
  (string) and `okExitCodes` (integer), and `x-literal: true` to `executable` (no templates) (`Catalog/StepCatalog.cs:312-339`).
- Plugins: `StepTypeDto.plugin { id, version, origin }` names the owner of a step the engine does not own; a plugin's steps are
  category `other`.
- Also: `StepCatalog.Create(options)`, `FromRegistry(registry, plugins?)`, `Find(tag?)`/`TryGet(tag, out info)` →
  `StepTypeInfo(Tag, Type, Containers, ParameterTypes)`, `TagOf(Type)`, `Refresh()`, `Snapshot()`, `Revision`, `StructuralKeys`.

## 3. Document and YAML

DTO from §4 of the architecture: `WorkflowDocument { Name, Steps }`, `StepNode { Id, Type?, DependsOn?, InputSchema?,
OutputSchema?, Hooks?, Validators?, ResultValidators?, Properties: JsonObject, Containers?: OrderedDictionary<string, StepContainer> }`
(`Documents/WorkflowDocument.cs:12-75`). `StepContainer` is `Steps` (list) **or** `Map` (`OrderedDictionary<string, List<StepNode>>`);
in JSON it is an array or an object (custom converter). `Type == null` = implicit GroupStep.

- `YamlReader.Read(string yaml) → WorkflowReadResult(Document, LineMap, Warnings?, Yaml?)`. Throws `WorkflowYamlException`
  (`FormatException`) with `Errors: WorkflowError[]` (1-based line and column): malformed YAML, a root that is not a
  mapping, root keys other than `name`/`steps`, steps without `id`, `dependsOn`/schemas with a wrong shape, `!X` tags.
  Scalars follow the engine's rules (YAML 1.2 core). A plain number or boolean in a property that the step
  declares as text is stored as text (`script: 1.10` → `"1.10"`), which is what the engine would pass to it. Several
  documents (`---`) are merged as in the factory. Comments are not preserved.
  A step's `timeout` is read as whole seconds (`StepTimeout`): from a duration (`hh:mm:ss`, `d.hh:mm:ss`) or from an integer, which also
  adds a warning to `Warnings` and is rewritten in place in `Yaml` (the text to compile; `YamlFor(original)` returns it or the original).
  A value that is neither stays as read for the validator. `YamlEmitter` writes seconds as `TimeSpan.ToString("c")`. See architecture §13.3.
- `YamlEmitter.Emit(doc) → string` and `EmitWithMap(doc) → EmittedYaml(Yaml, LineMap)`. Key order (`Documents/YamlEmitter.cs:133-185`):
  `id`, `type`, `dependsOn`, `inputSchema`, `outputSchema`, `hooks`, `validators`, `resultValidators`, properties (document order),
  containers. Multiline as a `|`/`|-`/`|+` block when it fits exactly; otherwise double quotes with escapes. Scalar lists inline if they
  fit in 100 columns. Guarantees (with tests, including 400 random texts in `DocumentRoundTripTests`): `Read(Emit(doc)) == doc` and
  `Emit(Read(Emit(doc))) == Emit(doc)`.
- `YamlLineMap`: `StepAt(line) → stepId?` (the innermost step), `LineOf(stepId, key?)`, `LineOf(StepNode, key?)`, `Spans`.
- `WorkflowError(Message, Line?, Column?, StepId?, Code?, File?, CodeLine?)` → `{ message, line?, column?, stepId?, code?, file?,
  codeLine? }` (`Documents/WorkflowError.cs:13-20`): `code` is a stable failure code when there is one, `file` another file than the
  YAML (`csharp/shared.cs`), `codeLine` the line inside a C# step's code.

## 4. Validation — `WorkflowValidator`

Validation is always done **against a package** (its schemas, prompts and configuration); signatures in §9.4.

- `Task<ValidationResult> ValidateAsync(IPackageFolder | string packageId, WorkflowDocument)`: lines refer to the YAML from
  `YamlEmitter.Emit(doc)`.
- `Task<ValidationResult> ValidateYamlAsync(IPackageFolder | string packageId, string yaml)`: lines of the text itself (for the CLI).
  Unreadable YAML comes back as a result with errors, not as an exception.
- `ValidationResult(Ok, Errors, Warnings)` → `{ ok, errors, warnings }`. It does not throw for workflow errors; it does throw for I/O.
- `Warnings` (`WorkflowWarning(Message, StepId?)` → `{ message, stepId? }`) is additive and never changes `ok` or `errors`:
  there is one warning for each step with a non-empty `dependsOn` («dependsOn puede reordenar la ejecución respecto al orden
  escrito (p. ej. A, B(dependsOn A), C se ejecuta A, C, B).», Spanish message text: "dependsOn may reorder execution relative to the
  written order", `Validation/WorkflowValidator.cs:103-104`), also when there are errors. `dependsOn` is optional and inherited: the
  designer writes linear workflows (YAML order) and the Core keeps reading, emitting, round-tripping and validating it. Mixing steps
  with and without `dependsOn` reorders execution (`A, B(dependsOn A), C` runs `A, C, B`; pinned by `DependsOnOrderTests`).

Order (`Validation/WorkflowValidator.cs:162-266`): JavaScript and NuGet checks of the package; the configuration as a run would get it
(a key that does not decrypt is an error); the package's C# unit is compiled (its errors stop here); then the Core's own checks,
returned all together, and then **no** compilation: empty, repeated or `/`-containing ids; `inputSchema`/`outputSchema` not found
among the package's schemas (or the unit's and plugins' response types); the `LlmStep` profile (`profileName` or the
`DefaultProfile`) not present in the configuration and, if there is any LlmStep, the configuration's errors; unknown tools; hook and
validator names; steps of a plugin that is not loaded. Finally, compilation with the real `YamlPipelineFactory` in a disposable
`ServiceProvider`, with the package's schemas and configuration; the LLM services are stand-ins with the `Name` of each `ServiceType`
that fail if called (an LLM is never called). The factory stops at the first error: one error per round. The `stepId` comes from the
line map; if the message carries no line, from the first `Step 'x'` in the message (and that step's line, or its `dependsOn`'s line
for dependency errors).

## 5. Package folder — `WorkspaceStore` and `ConfigStore`

`WorkspaceStore(root, readOnly = false, createFolders = true)` is the view of **a folder with the structure of an extracted package**
(a working copy, or the folder where a package was extracted to run it): `Root`, `WorkflowPath`, `LayoutPath`, `ConfigPath`,
`SchemasDirectory`, `PromptsDirectory`, `ScriptsDirectory`, `SharedCSharpPath`, `NugetLockPath`, `ReadOnly`. It knows nothing about
zips (that is `PackageStore`, §9). With `ReadOnly`, every write throws `PackageReadOnlyException`.

| Method | Notes |
|---|---|
| `WorkflowExists()`, `ReadWorkflow() → string` | `workflow.yaml`; `FileNotFoundException` if it does not exist |
| `ReadLayout() → WorkflowLayout?` | `layout.json`; null if missing or not valid JSON |
| `SaveWorkflow(yaml, layout?)` | layout null = the existing one is not touched |
| `ListSchemas`, `ReadSchema`, `SaveSchemaAsync(name, json)`, `DeleteSchema` | `SaveSchemaAsync` requires a JSON object that NJsonSchema accepts; otherwise `ArgumentException` |
| `ListPrompts`, `ReadPrompt`, `SavePrompt(name, text)`, `DeletePrompt` | **`.md`** files |
| `ListScripts`, `ReadScript`, `SaveScript`, `DeleteScript` | `scripts/<name>.js` (JavaScript of a package) |
| `ReadSharedCSharp`, `SaveSharedCSharp`, `DeleteSharedCSharp` | `csharp/shared.cs` (C# unit) |
| `ReadNugetLock`, `SaveNugetLock`, `DeleteNugetLock` | `nuget.lock.json` (NuGet per package) |
| `static IsValidName`, `static ValidateName` | |

Names: `[A-Za-z0-9._-]+`, max. 100, no `..`, no trailing `.`, no Windows device names (`CON`,
`NUL.txt`, `COM1`, `LPT9.x`...), and the final path must stay inside its folder. Otherwise:
`InvalidWorkspaceNameException` (`ArgumentException`, 400). Atomic writes (temporary file + `File.Move`), UTF-8 without BOM
(`Workspace/WorkspaceStore.cs:118-156`, `378-393`).
`WorkflowLayout { version, positions: { id: {x,y} }, viewport: {x,y,zoom}, collapsed: [], direction? }`.

`ConfigStore(workspace, protector, keys, requireMasterKey)` (also `ConfigStore(workspace, protector)` and `ConfigStore(workspace)`, the
latter with the current user's protector) reads and writes the `config.json` of the folder. `EnvironmentStore` remains as an
`[Obsolete]` class that inherits from `ConfigStore` (`Workspace/ConfigStore.cs:634-635`). Statics: `ConfigStore.DefaultConfig()` (no
providers or profiles, `DefaultProfile: "default"`) and `ConfigStore.Migrate(config)`, which brings a configuration written with former
keys to the current ones in place (`Extensions.<Name>` → `Plugins.<id>`; `Roles`/`DefaultRole`/`RoleDefaults` →
`Profiles`/`DefaultProfile`/`ProfileDefaults` through `LlmEnvironmentMigrator`); every reader of a `config.json` goes through it. The
**`Secrets`** section (master password verifier, §10.1) is preserved as is on save: `Save` ignores the one sent by the client and keeps
the stored one; `Read` returns it and the engine does not see it (`EnvironmentSections.Names` includes it).

- Format: **PascalCase**, the exact shape of the `AITaskAgent:LlmProviders` section
  (`Providers`, `Profiles`, `DefaultProfile`, `FallbackProviders`, `ProfileDefaults`; inside: `ServiceType`, `BaseUrl`, `ApiKey`,
  `ApiVersion`, `Models[{Name, ...}]`, `Inference`, `Provider`, `Model`, `Fallbacks`). The Core passes it to the engine
  as that section, so the framework expands `${VAR}`. Keys are looked up case-insensitively.
- `JsonObject Read()`: every stored secret (encrypted or plain text written by hand) is replaced by `ConfigStore.Mask`
  (`"********"`); `${VAR}` values and empty ones are not. It decrypts nothing. No file: `{ Providers: {}, Profiles: {}, DefaultProfile:
  "default" }`. Broken JSON: `InvalidDataException` (with line and position, without quoting file text).
- `void Save(JsonObject)` / `ConfigSaveResult SaveWithReport(JsonObject)`: per provider, `ApiKey == Mask` keeps the stored value of the
  provider with the same name; `${VAR}` is written as is; an encrypted value is kept if it decrypts; any other text is encrypted
  (§10.1 says whether as `enc:v1:` or `enc:v2:`). It validates and writes atomically (readable UTF-8, accents not escaped).
  `EnvironmentValidationException` (`ArgumentException`, with `Errors: string[]`) if (`Workspace/ConfigStore.cs:198-211`, `382-469`): a
  provider lacks a property its service requires (§11; `BaseUrl` for the services without a default one), `ProfileDefaults` has the
  wrong shape, a profile without `Provider`/`Model`, a profile or fallback naming a non-existent provider, a model the provider does not
  list (only if it lists `Models`), a non-existent `DefaultProfile` when there are profiles, a masked key without a stored key with that
  name (a renamed provider: the message asks to re-enter it), an `ApiKey` that is not text, or an `enc:v1:` that does not decrypt.
- `Storage`, `FileTools` and `Mcp` sections (architecture §10.1, detail in §7): `Save` validates them
  (`EnvironmentSections.Validate`) and treats the values of `Mcp[].Headers` and `Mcp[].EnvironmentVariables`, and the secret settings
  of a plugin's section (`Plugins.<id>`, those its schema marks `x-secret` and any value already encrypted), like `ApiKey` (encrypted,
  `Read` returns `********`, `********` keeps the stored value of the same server or plugin and key —if there is none, 422 asking to
  re-enter it—, `${VAR}` and empty stay as they are) (`Workspace/ConfigStore.cs:724-813`). A configuration without those sections is
  still valid: in-memory stores, FileTools enabled over the working directory, no MCP. The engine receives in
  `AITaskAgent:LlmProviders` the configuration **without** the designer's own sections.
- `internal ReadForEngine(bool includeMcpSecrets = true)`: the configuration with the secrets decrypted, **in memory only**, for the
  engine of a validation or a run (`WorkflowValidator` and `RunManager` use it through `WorkflowCompiler.EngineEnvironment`). A key that
  does not decrypt throws `ApiKeyDecryptionException` (clear message, without the value), which only matters if the workflow has LLM
  steps: validation returns it as an error and `RunManager.StartAsync` as `WorkflowValidationException` (§10.1 lists the exceptions).
- Statics: `Validate(env) → string[]`, `DefaultProfile(env)`, `ProfileNames(env)`, `IsVariable(value)`,
  `EncryptLiteralKeys(env, protector)` (encrypts in place the plain-text keys of a copy).

Encryption (`Workspace/SecretProtection.cs`): `ISecretProtector { byte[] Protect(byte[]); byte[] Unprotect(byte[]); }`;
`DpapiSecretProtector` (Windows, `CurrentUser`, the application's own entropy); `AesGcmSecretProtector` (AES-256-GCM,
`nonce(12)|tag(16)|ciphertext`, random nonce per value; `FromKeyFile(path)` creates the 256-bit key on first use, folder and file
readable by the user only where the OS supports Unix permissions); `SecretProtectors.ForCurrentUser()` picks DPAPI on Windows and
otherwise `AesGcmSecretProtector.FromKeyFile(SecretProtectors.DefaultKeyFile)` (`<ApplicationData>/WorkflowDesigner/secret.key`, that
is `~/.config/WorkflowDesigner/secret.key` on Linux); `ApiKeySecrets.Encrypt/Decrypt/IsEncrypted` and `Prefix = "enc:v1:"`. What it
protects: the file on disk, workspace copies, the repository and API responses. What it does not: a process running as the same OS
user can decrypt (DPAPI and the key file belong to that user), and in memory the key is in clear text during the run.

## 6. Execution — `RunManager`

<!-- snippet: signatures RunManager -->
```csharp
// API summary (signatures only; not compilable).
Task<string> StartAsync(RunRequest request, CancellationToken ct = default); // §9.5
Task<string> ResumeAsync(string runId, JsonNode? response, CancellationToken ct = default, bool execTrusted = false); // new run (§7)
IReadOnlyList<SuspendedRunDto> ListSuspended();  // from disk, newest first
bool DiscardSuspended(string runId);             // false if there is no suspended run with that id; SuspendedRunConflictException (409) if it is running
int PurgeSuspended(TimeSpan olderThan);          // §7
RunInfo? GetRun(string runId);                   // null = unknown or already forgotten
bool HasActiveRuns();                            // §12
IReadOnlyList<RunInfo> ListRuns();               // newest first
RunEventLog? GetEvents(string runId);
bool Cancel(string runId);                       // false if it does not exist or already finished
Task<RunInfo> WaitAsync(string runId, CancellationToken ct = default); // KeyNotFoundException if it does not exist
```

`StartAsync` compiles **before** returning the `runId` and throws (`Execution/RunManager.cs:144-156`): `ArgumentException` (not exactly
one of package/zip/folder given, or an invalid `context`), `PackageNotFoundException` (404), `PackageNotOpenException` (404, `Working`
of a package without an edit session), `InvalidPackageException` (422; `PackageTooLargeException` 413), `WorkflowYamlException`
(unreadable workflow YAML), `WorkflowValidationException` (`InvalidOperationException` with located `Errors`, the same checks as
validation) and `RunLimitExceededException` (`InvalidOperationException`, 409). Suggested mapping:
400 / 404 / 404 / 422-413 / 422 / 422 / 409. Which copy of the package each `RunRequest` executes: §9.5.

`RunInfo` → `{ runId, workflow?, packageId?, status: running|completed|failed|cancelled|suspended, startedAt, finishedAt?, result?,
error?, errorType?, suspension?, resumedFrom? }` (`workflow` is the package's visible name when the run started). `Cancel` on a
suspended run discards it (record and context) and returns true. `result` is the value of the last step as JSON (an LlmStep without
`outputSchema` gives a string). The `inputSchema` of the first step is validated against `input`; if it does not match, the run ends
`failed` without executing anything.

Each run (with the configuration, schemas and prompts **of its package**) gets its own `ServiceProvider` with the LLM services of the
configuration's `ServiceType`s that the Core knows (`openai`, `openrouter`, `azure-openai`, `gemini`, `claude-code`;
`Engine/EngineServices.cs:68-76`), with the same matching rule as the framework: equal, or a known name that contains it; any other is
added through `ConfigureEngineServices`. `FileTemplateProvider` over `<package>/prompts` without cache (a `systemPrompt: greeter` loads
`greeter.md`; what happens with a name that does not exist is decided by the framework's `PromptTemplateResolver`, not the Core). The
package's schemas are loaded into its `SchemaRegistry`. The `LlmPipelineContext` is created by the Core with the run's channel (the
static `PipelineContextFactory` is not used).

### Events — `RunEventLog`

- `Subscribe(long after = 0) → (IReadOnlyList<RunEventDto> Replay, RunEventReader Live)`: what is stored with `seq > after` and a
  `ChannelReader` with what arrives later; no gaps or duplicates between both. With the run finished, `Live.Reader` is already
  completed. `Dispose()` of the reader to unsubscribe.
- `Snapshot(after)`, `LastSeq`, `IsCompleted`, `Usage`. If `MaxEventsPerRun` was exceeded and the client asks for dropped events,
  the replay starts with a `log` event of level `warning` with `data.droppedUpToSeq` (its `seq` is the last dropped one).
- SSE: `id:` = `seq`, `event: run`, `data:` = the serialized DTO; `Last-Event-ID` or `after` → `Subscribe(after)`.

`RunEventDto` → `{ seq, runId, ts, type, stepId?, stepPath?, level?, message?, data? }`; `data` values are scalars, except
`dataToReview` of `run.suspended`. Mapping in `Execution/RunEventMapper.cs:28-158`:

| type | origin | data |
|---|---|---|
| `run.started` | the Core, at start (seq 1) | `workflow`, `name` |
| `run.completed` / `run.failed` / `run.cancelled` | the Core, last event | `success`, `durationMs`, `error`, `errorType` (`run.failed`) |
| `step.started` | `StepStartedEvent` attempt 1 | — |
| `step.retry` | `StepStartedEvent` attempt > 1 | `attempt` |
| `step.completed` | `StepCompletedEvent` (level `error` if it fails) | `success`, `durationMs`, `error`, `errorType` (if it fails); if LLM `model`, `tokens`, `costUsd` |
| `step.timeout` | `StepTimeoutEvent` | `configuredTimeoutMs`, `errorType` (`Timeout`) |
| `step.progress` | `StepProgressEvent`: a script's `progress(message, current?, total?)`, a `CSharpStep`'s `call.Progress(...)` / `call.ProgressAsync(...)`, or any step's own event | `eventType`, `current`, `total` |
| `branch.started` / `branch.completed` | ParallelStep events | `parallelId`; on finish `success`, `durationMs`, `error` |
| `llm.response` | final `LlmResponseEvent` (streaming chunks are discarded) | `model`, `provider`, `finishReason`, `tokens`, `promptTokens`, `completionTokens`, `costUsd`, `toolCalls`, `contentLength` |
| `tool.started` / `tool.completed` | tool events | `tool`; on finish `success`, `durationMs`, `error` |
| `log` | `log()`/`console.*` of a ScriptStep (`data.source = "script"`), `call.Log(...)` of a CSharpStep (`data.source = "csharp"`), `StepValidationEvent`, `LoopExhaustedEvent` and any other framework event (`data.eventType`) | |

`PipelineStarted/CompletedEvent` are discarded (the `run.*` events replace them). No event copies the value of a
result.

The `log` lines of the steps' code come through `RunLogForwarder` (internal, the logging provider `RunManager` adds to the engine
collection of each run, `Execution/RunEventChannel.cs:47-75`): it forwards the `ScriptStep` logger category and the
`CSharpStep.<step id>` categories (`StepCall.LogCategoryPrefix`), Information and above, with `stepId` = the step, and nothing else
(architecture §14.8).

### Actual format of `StepPath`

The `StepPath` of the framework's step events is the path of the **parent**, not of the step: `""` at the first level,
`group` inside a group, `loop/Iter_2` inside the second iteration, `fan/left` inside branch `left` of
`fan`; the step id is `StepName`. That is why the Core gives `stepId = StepName` and `stepPath = parent + "/" + id`
(`prepare/totals`, `loop/Iter_1/count`, `fan/left/left`: the branch repeats its id because the framework adds
`{parallel}/{branch}` and then runs the branch step inside). `branch.*` carry `stepId` = the branch and
`stepPath` = `fan/left`. `llm.response` and `tool.*` carry no path (`stepPath` absent), only `stepId`.

Other events: `run.suspended` (last event of the run; `data`: `stepId`, `stepPath`, `marker`, `message`,
`dataToReview`, `rejectionReason`, `durationMs`; the SSE closes after it) and `run.resumed` (second event of a
resumed run; `data`: `resumedFrom`, `stepId`). Tool warnings (an MCP server that did not respond, an omitted folder, a
repeated name) arrive as `log` events of level `warning` with `data.source = "tools"`; remarks from reading the YAML (a numeric
`timeout`) with `data.source = "workflow"`; a failure to save the conversation, with `data.source = "conversation"`.

## 7. Extended environment, tools and suspension (architecture §10)

### Configuration sections (`EnvironmentSections`, `Engine/EngineSettings.cs`)

`EnvironmentSections.Names` = `Storage`, `FileTools`, `Mcp`, `Timeouts`, `Secrets`, `Plugins`, `Extensions` (legacy), `Script`
(`Workspace/EnvironmentSections.cs:53`).

- `Storage.Context.Type` ∈ `memory|file`, `Storage.Conversation.Type` ∈ `memory|file|yaml` (case-insensitive); `file`/`yaml` require
  `Directory`. A relative directory resolves against **`<data>/packages/<id>/`**; `${VAR}` is expanded. With
  `memory`, the Core uses its **own stores, shared by all runs of the process** (each run has its own
  `ServiceProvider` and the framework's `InMemory*` would die with it): contexts are saved as documents of
  `PipelineContextSerializer` and restored onto the context of the run that resumes. With `file`, the Core passes the
  section to the framework as `AITaskAgent:Storage` with absolute paths.
- `FileTools`: `Enabled` (default true), `RootDirectory` (empty = the process working directory; relative = against that
  directory), `AdditionalAllowedDirectories` (absolute after expansion; a relative one or one with an undefined variable is omitted
  with a warning). `${HOME}` falls back to the user profile if `HOME` is not defined (Windows) (`Workspace/EnvironmentSections.cs:318-346`).
- `Mcp[]`: `Name` (unique, case-insensitive), `TransportType` ∈ `Stdio|StreamableHttp|Sse` (case-insensitive), `Command` (Stdio) or
  `Url` (HTTP), `Arguments`, `WorkingDirectory`, `EnvironmentVariables`, `Headers`, `TimeoutSeconds` (1-600, default 30). All texts
  expand `${VAR}`; a server with an undefined variable is not started (warning). Undefined variables are not an error on save: they
  depend on the machine that runs it.

### Hooks — `HookCatalog`

`HookCatalog(options).List()` returns the named hooks and validators a step can bind (`IHookRegistry` entries plus `IStepValidator`
services) as `HookInfoDto` (`name`, `kind` = `hook` | `stepValidator` | `resultValidator`, `signature`, `description`, `source`), sorted
by name; a host fills the registry in `WorkflowDesignerOptions.ConfigureEngineServices`. `ListForAsync(package)` returns
`PackageHooksDto { hooks, diagnostics, responseTypes, scriptFunctions, scriptProblems }` (`Engine/HookCatalog.cs:29-41`), where
`scriptFunctions` = `[ { name: "js:<lib>.<fn>", library, function, source: "package" | "plugin:<id>" | "host" } ]` and `scriptProblems`
come from `PackageScripts.FunctionsAsync` (the worker lists what each library of a run of the package exports; cached by the
libraries' text) (architecture §18.7). `StepNode` carries `hooks`, `validators` and `resultValidators` (reader, emitter and templates
keep them); `WorkflowValidator` reports unknown names, wrong kinds and unknown slots all at once and warns about a validator on
`ExecStep`/`ScriptStep` with `maxRetries` > 1. See `architecture.md` §14. A slot may name `js:<lib>.<fn>` (architecture §18.8): the
same `scriptFunctions` are offered for the slots that take JavaScript (`HookSlotDto.languages`), and the validation reports
`js_hook_name`, `js_hook_library_unknown`, `js_hook_slot` (C#-only slot) and `js_hook_function` on the line of `hooks:`. Of the
framework's slots, only `onConversationCreated` is C#-only (`AITaskAgent.Extensions.Script/Validators/JsHooks.cs:19-22`); `LlmStep`
has the slot `selectConversation` (`Func<SelectConversationArgs, Task>`, help topic `hook.selectConversation`) (architecture §14.3,
§18.8).

### Tools — `ToolCatalog`

- `new ToolCatalog(ILoggerFactory? loggerFactory = null, WorkflowDesignerOptions? options = null)`;
  `Task<ToolListing> ListAsync(ConfigStore config, ct)` → `ToolListing(Tools: ToolInfoDto[], Problems: string[])`.
  `GET /api/packages/{id}/tools` (trusted packages only) returns `Tools` (`{ name, description, source: 'FileTools' | 'Mcp:<server>'
  | 'Plugin:<id>' | 'Host', parameters, qualifiedName }`) and logs `Problems` (`WorkflowDesignerWeb/Api/PackageEndpoints.cs:453-461`).
  Every tool also answers to `qualifiedName` = `<source>:<name>` in `tools: [...]` (architecture §10.2, §25.9); a tool another one
  shadows by bare name is an extra entry whose `name` is its qualified name. In the framework the alias is a `ToolAlias(Name, Tool)`
  service read by `YamlLlmStep.ResolveTools`.
- Each MCP server connects through its own `McpToolProvider`, so **every server takes effect**. A server's listing is cached for
  60 s (`ToolCatalog.ListingTtl`) keyed by a hash of its configuration; a run always connects its own and disconnects them when it
  finishes.
- Only a workflow whose `LlmStep` has `tools` builds tools. Validation: stand-ins with the definition (never executed); run: the live
  tools. Both are registered in the engine collection as `ITool` and with an `ITools` of its own in that collection (it replaces the
  static `AvailableTools.Instance`). The step resolves the names against that provider (framework: `YamlLlmStep.ResolveTools`).
- Validation: every name in `tools` must exist (case-insensitive); the error lists the available ones and the reason for the missing
  ones (a server that did not respond). Repeated names across sources: the first wins and a `warning` is emitted.
- **FileTools concurrency limit**: `FileToolsConfiguration` is static in the framework. Each run that uses tools applies its root and
  folders when it starts (`FileToolsScope.Apply`, under a lock: clears the additional ones and sets root and folders). Two simultaneous
  runs share the last applied: with `MaxConcurrentRuns > 1` and two packages with different folders, the first would start using the
  second's roots. With the default value (1) this does not happen. It affects the whole process.

### What access FileTools and MCP grant

- FileTools reads, searches and **writes** (`write_to_file`, `replace_file_content`, `multi_replace_file_content`) inside the root
  and the additional folders, with the permissions of the process user. It rejects with `UnauthorizedAccessException`
  (covered by `ToolsTests`): relative `..` that escape, absolute paths outside, the sibling folder with the same prefix
  (`root2`), writing or listing outside, and a junction inside the root that points outside.
- Known framework gaps: checking and access are not atomic (a link changed between them, TOCTOU); a **hard link** inside the root to a
  file outside is not detected; path comparison ignores case also on file systems that distinguish it (Linux). A broad additional folder
  (the entire drive, `${HOME}`) gives access to everything it contains.
- MCP `Stdio` **starts a process** (`Command` + `Arguments`) with the user of the backend or the CLI, without the confinement of
  FileTools. An HTTP server receives the tool calls and the configured headers. They are only started or called when listing tools
  (`GET /api/packages/{id}/tools`), validating or running a workflow that names tools.

### Initial context, suspension and resume — `RunManager`

- `RunRequest.Context: RunContextRequest { Metadata: JsonObject?, ConversationId: string? }`. `conversationId` is a workspace name
  (`[A-Za-z0-9._-]+`, no `..`); otherwise `ArgumentException` (400). Metadata keys that are empty or start with `__` (reserved by the
  framework) fail the same way. The conversation is loaded with `LlmPipelineContextFactory.CreateForConversationAsync` and saved when
  the run ends in any state except `cancelled`.
- Suspension: a result with `SuspendInfo` leaves the run `suspended`; the context is saved with the run's `IPipelineContextStorage`
  (key `CorrelationId`) and the record in `<data>/runs/suspended/<runId>.json` (atomic write; `runId` = 32 lowercase hex, any other id
  never becomes a file name, `Execution/SuspendedRuns.cs:166-252`). The record (version 2) stores the YAML snapshot, the suspension,
  the `CorrelationId`, the type and the folder of the context store (resume looks for it **where it was saved**, even if the
  configuration has changed), the `conversationId`, `packageId` and `packageName`; next to it goes `<runId>.package.zip`, the snapshot
  of the package that ran. A context that cannot be serialized leaves the run `failed` with the reason.
- Resume uses from the snapshot the YAML, schemas and prompts, and the **current configuration** of the package by `id`, or the
  snapshot's if the package no longer exists. A record without a snapshot (migrated) uses the package's saved schemas and prompts with
  the record's YAML. A version 1 record without `packageId` (unmigrated workspace) comes out with `resumable: false`, and resuming it is
  a `SuspendedRunConflictException` asking to migrate. `SuspendedRunDto` adds `packageId`, `packageName` (current name) and
  `packageMissing`. `RunManager.PurgeSuspended(TimeSpan olderThan) → int` deletes the record, snapshot and context of the older ones
  (also when creating the manager with `SuspendedRunRetention`).
- `ResumeAsync`: `KeyNotFoundException` (404) if there is no record; `SuspendedRunConflictException` (409) if the context is gone
  (memory after a restart), it is already resuming, or the record has no package; compiles the snapshot with the current configuration
  (`WorkflowValidationException`, 422). On completion it deletes the previous record and the context; if it suspends again (a response
  that does not meet the `outputSchema`, with `rejectionReason`) it deletes the previous record and writes its own; if it fails or is
  cancelled, the previous record is kept and it can be resumed again.
- Tests: `SuspendResumeTests`, `ToolsTests`, `EnvironmentSectionsTests` and the `ask-and-continue` one in
  `AdvancedStoryWorkspaceTests`.

## 8. Sessions — `SessionManager` and `SessionStore` (architecture §11)

<!-- snippet: signatures SessionManager -->
```csharp
// API summary (signatures only; not compilable).
SessionDto Create(string packageId, string? title = null);         // PackageNotFoundException (404) / DuplicatePackageIdException (409)
IReadOnlyList<SessionSummaryDto> List(string? packageId = null);    // most recent first (updatedAt); orphaned = the package no longer exists
SessionDto Get(string id);                                          // KeyNotFoundException; resolves orphaned turns
Task DeleteAsync(string id, bool deleteConversation, CancellationToken ct = default); // SessionConflictException if a turn is in progress
Task<TurnStartedDto> StartTurnAsync(string id, JsonNode? input, CancellationToken ct = default, bool execTrusted = false); // { n, runId }
Task<SessionDto> WaitTurnAsync(string id, int n, CancellationToken ct = default);  // until the turn leaves `running` and is written
Task WaitWrittenAsync(string runId, CancellationToken ct = default);               // until the turn of that run is written
```

Registered as a singleton by `AddWorkflowDesigner`. **The host must resolve it at startup** (the backend does it in
`Program.cs`; the CLI in `resume` and `suspended`): it subscribes to internal `RunManager` events (`Resumed`,
`Discarded`) so that a resume or discard done through `/runs` or the CLI updates the turn. Session ids and names:
`WorkspaceStore.ValidateName` (`InvalidWorkspaceNameException`, 400). `SessionConflictException`
(`InvalidOperationException`) is 409.

- **Turn** = `RunManager.StartAsync(new RunRequest { PackageId, Source = Saved, Input, Context = { ConversationId = "sess-<id>", Metadata =
  memory } })`: the package is extracted from the **saved** zip at that moment (not from the working copy); new context on each turn.
  `SessionDto` and `SessionSummaryDto` carry `packageId` and `orphaned` (`workflow` is the package's current visible name; a deleted
  package leaves orphaned sessions, which can be read but do not accept turns: `PackageNotFoundException`). Whatever `StartAsync` throws
  (422, 404, 409 from `MaxConcurrentRuns`) leaves no turn. Its own 409 if the last turn is `running` or `suspended`.
- **End of turn on the server**: a task per run waits on `RunManager.WaitOutcomeAsync` (internal) and writes `status`,
  `output` (the run's `result`), `error`, `finishedAt`, `durationMs` (execution time of all attempts; the
  wait while suspended does not count), `promptTokens`, `completionTokens` and `costUsd` (sum of the `llm.response` events of all
  attempts; `RunEventLog.Usage` counts them on arrival, also when the event cap discards them) and, only if
  `completed`, the memory. Failed or cancelled: the memory does not change. The conversation is saved by `RunManager` as in
  any run with a `conversationId` (except `cancelled`).
- **Memory** (`SessionMemory.Extract`): the keys of the final context's `Metadata` except those starting with `__`
  (suspension state of `PipelineResume`), `TokensUsed` and `CostUsd` (written by `BaseLlmStep.UpdateContextMetrics`
  on each call), and values that are not JSON or are `null` (`context.set("k", null)` removes the key). The
  `StepResults` (the fast-forward cache) are another dictionary and never enter. Cap `MaxSessionMemoryBytes`
  (256 KiB, UTF-8 of the JSON): if exceeded, the largest keys go first and the turn says so in `warnings`.
- **Suspension**: turn `suspended` with `suspension` (the one from `RunInfo`). When its run is resumed (by any route), the turn
  goes back to `running` with the new `runId` and `resumedFrom`; on completion it completes as usual. If the resumed attempt fails or
  is cancelled and the suspended run remains (the `RunManager` keeps it), the turn returns to `suspended` over it with the failure
  in `error`. Discarding it (`DELETE /runs/suspended`, `cancel`, `suspended --discard`) leaves the turn `cancelled`. Deleting
  the session discards its suspended run.
- **Recovery** (on read): a `running` turn whose owning process (`pid` + start time, saved in the file) no longer
  exists becomes `failed` («Interrupted by a restart: the process that ran this turn ended before it finished.»,
  `Sessions/SessionManager.cs:505`); one from another live process (the CLI while the backend reads) is not touched. A `suspended` one
  whose run is no longer suspended becomes `cancelled`; one with a record stays resumable after a restart if `Storage.Context` is `file`.
- **Deleting the conversation** (`RunManager.DeleteConversation`, internal): in the store that **currently** says
  `Storage.Conversation`: `memory` (the Core's own store, `SharedConversationStore`, which can delete), `file`
  (`<dir>/<id>.json`) or `yaml` (`<dir>/session-<id>.yaml`), with the file names of `FileConversationStorage` and
  `YamlFileConversationStorage` replicated (the framework's `IConversationStorage` has no delete).

`SessionStore(dataDirectory)`: `<data>/sessions/<id>.json` with atomic writes (`WorkspaceStore.WriteAtomic`); the file
wraps the `SessionDto` with `version`, `autoTitle` and `owners` (these are not exposed by the API). Statics: `DefaultTitle(input)` (the
first text of the input, spaces collapsed, cut to at most 60 characters ending in «…», `Sessions/SessionStore.cs:97-101`),
`Truncate(value, maxChars)` (`MaxTurnValueChars`, 32,000 by default: the stored value becomes cut text and
`inputTruncated`/`outputTruncated` = true), `Summary`.

Known limits: writes are serialized per session within the process; two processes writing the same session at the same
time = the last one wins. A turn is only completed by the process that started it: if that process dies, the turn is `failed` when read.
Tests: `SessionTests`, `AdvancedStoryWorkspaceTests` (two turns of the story machine), `SessionEndpointTests`
(Web) and `SessionCommandTests` (CLI).

## 9. Packages

Namespace `WorkflowDesigner.Core.Packages`. Everything in this section is registered by `AddWorkflowDesigner`
(§1); reference tests: `PackageArchiveTests`, `PackageStoreTests`, `PackageSaveEntriesTests`, `PackageRunTests`,
`WorkspaceMigrationTests`.

### 9.1 Where each thing lives

```
<Workspace>/workflows/<name>.zip              the packages; the file name (without .zip) is the visible name
<Workspace>/workflows/.<name>.zip.lock        lock of an open package
<Workspace>/library/configs/<name>.zip        configuration library (§10.2); `migrate` creates default.zip
<Workspace>/library/templates/<name>.zip      step templates (§10.3)
<data>/                                       WorkflowDesignerOptions.DataDirectory, by default <Workspace>/data
  packages/index.json                         index cache (rebuilt by walking workflows/*.zip)
  packages/<id>/                              target of a relative `Storage` directory (contexts/, conversations/...)
  sessions/<sessionId>.json                   sessions (with packageId)
  runs/suspended/<runId>.json + .package.zip  suspended-run records + snapshot of the package
  work/<editId>/ + work/<editId>.json         working copies and their record (who holds it, from which zip)
  work/run-<runId>/                           extraction of a package for a run; deleted when it ends
```

The package `id` is `manifest.id` (32 lowercase hex). Renaming or moving the zip does not change it. The path of a
working copy never leaves the API (`PackageSession.WorkDirectory` is `internal`).

### 9.2 `PackageArchive`, `PackageContents`, `PackageManifest`

<!-- snippet: signatures -->
```csharp
// API summary (signatures only; not compilable).
static class PackageArchive {
  PackageContents Read(string path, YamlReader? reader = null, PackageLimits? limits = null);   // also Read(Stream zip, ...) and Read(byte[] zip, ...)
  PackageContents Read(Stream zip, YamlReader? reader = null, PackageLimits? limits = null);
  PackageContents Read(byte[] zip, YamlReader? reader = null, PackageLimits? limits = null);
  byte[] Write(PackageContents contents, YamlReader? reader = null, PackageLimits? limits = null);          // deterministic
  void WriteFile(string path, PackageContents contents, YamlReader? reader = null, PackageLimits? limits = null, Action<string>? afterValidated = null); // atomic
  void Validate(PackageContents contents, YamlReader? reader = null, PackageLimits? limits = null);
  void ExtractTo(PackageContents contents, string directory);   // checks every path; never ExtractToDirectory
  PackageContents FromDirectory(string directory);              // a working copy or `package unpack` → contents
  string Sha256Of(string path);                                 // lowercase hex; also Sha256Of(byte[] bytes)
  string Sha256Of(byte[] bytes);
}
sealed class PackageContents {
  PackageContents(PackageManifest manifest);
  PackageManifest Manifest { get; }
  IReadOnlyDictionary<string, byte[]> Entries { get; }
  IReadOnlyList<string> SchemaNames { get; }
  IReadOnlyList<string> PromptNames { get; }
  void Set(string name, byte[] bytes);
  void SetText(string name, string text);
  bool Remove(string name);
  bool Has(string name);
  byte[]? TryGet(string name);
  string? TryGetText(string name);
  void SetManifest(PackageManifest manifest);
  Dictionary<string, string> Fingerprint();
  bool SameAs(PackageContents other);
}
sealed record PackageLimits { long MaxZipBytes; long MaxTotalBytes; int MaxEntries; long MaxEntryBytes; int MaxRatio; long RatioFromBytes; }   // 20 MiB, 50 MiB, 500, 5 MiB, 100, 64 KiB
sealed class PackageManifest {
  string Format { get; set; }  int FormatVersion { get; set; }  string Kind { get; set; }  string Id { get; set; }  string Name { get; set; }
  string? Description { get; set; }  DateTimeOffset CreatedAt { get; set; }  DateTimeOffset UpdatedAt { get; set; }  string? Generator { get; set; }
  ManifestCSharp? CSharp { get; set; }  List<ManifestScript>? Scripts { get; set; }  ManifestRequires? Requires { get; set; }
  JsonArray? Templates { get; set; }  Dictionary<string, JsonElement>? Extra { get; set; }
  static PackageManifest Create(string name, string kind = "workflow", string? description = null);
  byte[] ToBytes();  static PackageManifest Parse(string json);  PackageManifest Clone();
}
static class PackageFormat {
  const string Format; const int CurrentVersion;   // 1
  const string KindWorkflow, KindConfig, KindTemplate;   // plus the entry names
  static string NewId();  static bool IsValidId(string? id);
}
```

- Entries accepted according to `manifest.kind` (`Packages/PackageArchive.cs:496-538`): `workflow`: `manifest.json`, `workflow.yaml`,
  `layout.json?`, `config.json`, `schemas/<n>.json`, `prompts/<n>.md`, `README.md?`, `csharp/shared.cs?`, `nuget.lock.json?`,
  `scripts/<n>.js`; `config`: manifest and `config.json`; `template`: `template.yaml`, `layout.json?`, schemas, prompts, README. Schema,
  prompt and script names with `WorkspaceStore.ValidateName`; lowercase extension. Empty folder entries `schemas/` and `prompts/` are
  tolerated.
- `Read` counts the bytes **actually** decompressed and stops when the limit is passed; the compression ratio (100:1) is checked
  only from 64 KiB decompressed. With `reader`, `workflow.yaml` must be read with the Core's `YamlReader`; without it, it is only
  required to exist. `config.json` must be a JSON object and each schema a JSON object.
- `Write`: entries in a fixed order (manifest, workflow or template, layout, config, schemas, prompts, README, `csharp/shared.cs`,
  `nuget.lock.json`, scripts; each group by ordinal name), time 1980-01-01, optimal Deflate, file attributes 0644 and «version made by»
  = Unix in all records (so the zip does not depend on the operating system), each entry's bytes as they are. Same content → same bytes.
- `WriteFile` writes `.<name>.<guid>.tmp` next to the target, rereads and validates it, calls `afterValidated` (test hooks) and
  moves it with `File.Replace`/`File.Move`; a failure leaves the previous zip intact and no temporaries. While another process
  holds the old zip open (an antivirus or the indexer, on Windows), the replace is retried for up to 2 seconds before it fails.

Errors (all in `WorkflowDesigner.Core.Packages`, `Packages/PackageExceptions.cs`; suggested HTTP mapping):

| Exception | HTTP | When |
|---|---|---|
| `InvalidPackageException` (`Code`, `Entry`) | 422 | Invalid content or format: codes `not-a-zip`, `entry-name`, `entry-not-allowed`, `duplicate-entry`, `symlink`, `encrypted-entry`, `compression-ratio`, `missing-manifest` (the message suggests `migrate` if there is a loose `.yaml`), `invalid-manifest`, `newer-version`, `wrong-kind`, `missing-entry`, `invalid-workflow`, `invalid-config`, `invalid-entry`. The message names the entry and never contains data from the zip. |
| `PackageTooLargeException` (inherits from the above) | 413 | Size limits: `zip-size`, `too-many-entries`, `entry-size`, `total-size` |
| `PackageNotFoundException` (`FileNotFoundException`) | 404 | no package with that id |
| `PackageNotOpenException` | 404 | the operation needs an edit session and there is none |
| `DuplicatePackageIdException` (`Files`) | 409 | two zips with the same id; resolved with `AssignNewId` |
| `PackageNameConflictException` | 409 | a package with that name already exists (create, import, save as, rename) |
| `PackageConflictException` (`Conflict` = `modified`\|`deleted`, `SavedAt`) | 409 | saving with the zip changed or deleted from outside; `force` overwrites it |
| `PackageHasChangesException` | 409 | closing with changes without `discard` |
| `PackageOpenException` | 409 | an operation that needs the package closed (`AssignNewId`, `Rekey`) on an open package |
| `PackageReadOnlyException` (`LockedBy`) | 423 | read-only session (another process holds the lock) or package locked when renaming/deleting |
| `InvalidWorkspaceNameException` | 400 | invalid package, schema or prompt name |

### 9.3 `PackageStore`

<!-- snippet: signatures PackageStore -->
```csharp
// API summary (signatures only; not compilable).
string WorkspaceDirectory, WorkflowsDirectory, DataDirectory, IndexPath;   string DataDirectoryOf(string packageId);

IReadOnlyList<PackageSummary> List();                    // walks workflows/*.zip; only rereads the zips that changed
PackageSummary Get(string packageId);  bool Exists(string packageId);
PackageSummary Create(string name, string? description = null, JsonObject? config = null);
PackageSummary Import(Stream zip, string? name = null);  // validates everything before writing; new id if its own already exists
ExportedPackage Export(string packageId);                // (FileName, Content): the saved zip; overload with secrets in §10.1

OpenResult Open(string packageId, RecoveryChoice recovery = RecoveryChoice.Ask);   // → Session | Recoverable
PackageSession? GetOpen(string packageId);  PackageSession RequireOpen(string packageId);
PackageSession? GetByEditId(string editId);  IReadOnlyList<PackageSession> OpenSessions();
bool HasChanges(PackageSession session);                 // working copy ≠ zip (not counting manifest.updatedAt)
SaveResult Save(PackageSession session, bool force = false);        // → (Package, Changed, Warnings?)
SaveResult SaveEntries(PackageSession session, IReadOnlyCollection<string> entries, bool force = false);
SaveResult SaveEntries(PackageSession session, IReadOnlyCollection<string> entries,
                       IReadOnlyCollection<string>? delete, bool force = false);  // partial save: only those entries
PackageSummary SaveAs(PackageSession session, string name);         // new id; the session switches to editing the new one
void Close(PackageSession session, bool discard = false);
PackageSummary Rename(string packageId, string newName);            // file and manifest.name; the id does not change
bool Delete(string packageId);                                      // closes and discards the session; false if it does not exist
PackageSummary AssignNewId(string name);                            // by file name (the id is ambiguous)

PackageContents ReadSaved(string packageId);
ExtractedPackage ExtractSaved(string packageId, string directory);  // IDisposable: deletes the folder
ExtractedPackage ExtractFile(string zipPath, string directory);     // any zip (CLI); validated
ExtractedPackage OpenFolder(string directory);                      // folder with the package structure; not deleted
```

- **`PackageSummary`** (`GET /packages`): `{ id?, name, file, updatedAt, description?, hasSecrets, open, readOnly?, problems[] }`.
  A zip that is not a package comes out with `id` null and `problems: ["invalid: <reason>"]`; two with the same id, `duplicate-id` on both;
  one locked by another process, `locked: <holder>`. `file` is the file name, never a path.
- **`PackageSession`** (implements `IPackageFolder`): `EditId`, `PackageId`, `PackageName`, `Workspace` (`WorkspaceStore`),
  `Config` (`ConfigStore`), `Manifest`, `ReadOnly`, `LockedBy`, `Recovered`, `OriginSha256`, `SavedAt`. Opening the same package twice
  returns the same session. After `SaveAs`, `PackageId` and `PackageName` change on the same object; after `Rename`, `PackageName`.
- **`OpenResult`**: `{ Session?, Recoverable, Recovered }`. With an orphaned working copy of the same zip (same `id` and same
  origin sha256, and with unsaved changes), `Open(id)` returns `Recoverable = true` **without opening anything**; the UI offers
  recovering it (`Open(id, Recover)` → `Session.Recovered`) or discarding it (`Open(id, Discard)`). A copy without changes is deleted by
  itself. Through the web API: `POST /api/packages/{id}/open` → `{ editId, readOnly, lockedBy?, recovered?, recoverable?, dirty?, trust? }`
  (without `editId` if `recoverable`; `WorkflowDesignerWeb/Api/Dtos.cs:68-69`).
- **Locks**: `Open` takes `.<name>.zip.lock` (`pid:start`, host, store instance; `Packages/PackageLock.cs:59-76`). If a live process (or
  one on another host) holds it, the session is read-only (`ReadOnly`, `LockedBy`) and every write —`WorkspaceStore`, `ConfigStore`,
  `Save`, `Rename`— throws `PackageReadOnlyException`: **Web must return 423 and the UI must warn**. A lock from a dead process
  is ignored and replaced. `PackageStore.Dispose()` releases the locks.
- **`Save`**: if the zip's sha256 is no longer the session's → `PackageConflictException`; without changes it does not write (the zip and its
  `updatedAt` stay identical, `Changed = false`); with changes it sets `manifest.updatedAt`, packs and rereads. A
  `workflow.yaml` that the `YamlReader` does not read (does not happen if it was saved with `YamlEmitter`) is an `InvalidPackageException`
  and the zip stays as it was. Saving when encryption is needed and the secrets are locked: see §10.1 (`RequireMasterKeyForNewSecrets`,
  423 `secrets_locked`); `Save` re-encrypts the secrets before packing and returns `SaveResult.Warnings`.
- **`SaveEntries`**: writes into the zip only the named entries (e.g. `config.json`, `workflow.yaml`, `schemas/<n>.json`),
  taking them from the working copy (absent there = removed; `delete` forces removals) and every other entry from the zip on disk. Same
  guarantees as `Save` (atomic write, validation, determinism, `PackageConflictException` against the base sha256, `PackageReadOnlyException`,
  resealing of `config.json` with `Warnings`, `manifest.updatedAt`); no write when the entries are already equal (`Changed = false`). The
  session's base sha256, `SavedAt` and the fingerprint of those entries are refreshed, so `HasChanges` keeps reporting what is still
  unsaved. The manifest cannot be named (`ArgumentException`). The Web calls it after each config, workflow, schema and prompt write.
- **`Import`**: reads the whole zip before touching `workflows/`; `kind` must be `workflow` (otherwise `wrong-kind`); the name comes from
  `name` or the manifest.
- **`Rename`/`Delete`/`AssignNewId`** take the zip's lock while they work. Deleting a package does not delete its sessions or its
  data: the sessions become `orphaned`.
- When the store is created, `work/run-*` extractions older than 24 h and orphaned copies older than 30 days are deleted
  (`Packages/PackageStore.cs:29-30`).

### 9.4 Validation and tools per package

<!-- snippet: signatures -->
```csharp
// API summary (signatures only; not compilable).
interface IPackageFolder { string PackageId { get; } string PackageName { get; } WorkspaceStore Workspace { get; } ConfigStore Config { get; } PackageManifest Manifest { get; } }  // PackageSession and ExtractedPackage

class WorkflowValidator {
  Task<ValidationResult> ValidateAsync(string packageId, WorkflowDocument document);       // the package must be open
  Task<ValidationResult> ValidateYamlAsync(string packageId, string yaml);
  Task<ValidationResult> ValidateAsync(IPackageFolder package, WorkflowDocument document);
  Task<ValidationResult> ValidateYamlAsync(IPackageFolder package, string yaml);
  Task<ValidationResult> ValidatePackageAsync(IPackageFolder package);                     // its own workflow.yaml (CLI validate)
}
class ToolCatalog {
  ToolCatalog(ILoggerFactory? loggerFactory = null, WorkflowDesignerOptions? options = null);
  Task<ToolListing> ListAsync(ConfigStore environment, CancellationToken cancellationToken = default);
}
```

Schemas, profiles and tools are checked against **the package**. `warnings` adds (additive, does not change `ok`) a
warning for each schema or prompt of the package that no step uses («huérfano», Spanish message text: "orphan"); a prompt counts as
used if the `systemPrompt` or `userPrompt` of some step is exactly its name (`Validation/WorkflowValidator.cs:110-142`).

### 9.5 Executions per package

<!-- snippet: signatures -->
```csharp
// API summary (signatures only; not compilable).
record RunRequest {
  string? PackageId { get; init; }  PackageSource Source { get; init; }  // Working by default
  string? PackageFile { get; init; }  string? PackageDirectory { get; init; }
  WorkflowDocument? Document { get; init; }  JsonNode? Input { get; init; }  RunContextRequest? Context { get; init; }
  bool ExecTrusted { get; init; }   // false by default
}   // JSON: package, source, document, input, context (PackageFile, PackageDirectory and ExecTrusted are [JsonIgnore])
enum PackageSource { Working, Saved }                                                           // JSON "working" | "saved"
```

**Exactly one** of `PackageId`, `PackageFile` and `PackageDirectory` is given:

| Input | What runs |
|---|---|
| `PackageId` + `Working` | the session's working copy, open (with unsaved edits); `PackageNotOpenException` if it is not open |
| `PackageId` + `Saved` | the saved zip, extracted to `<data>/work/run-<runId>/` and deleted when it finishes (also if it fails, is cancelled, expires or suspends, or if startup throws) |
| `PackageFile` | any zip (CLI `run x.zip`): validated and extracted the same way; no sessions or index |
| `PackageDirectory` | a folder with the package structure (`--source-dir`), as is and not deleted |

`Document` replaces `workflow.yaml` (unsaved edits), with the package's schemas, prompts and configuration. The
relative `Storage` in `config.json` goes to `<data>/packages/<id>/` with the manifest's `id`, also with `PackageFile`.
`RunInfo` and the `run.started` events carry the package name in `workflow` and `RunInfo.packageId`. Session turns
run `Saved`. `FileTools` has no root of its own per run: the `MaxConcurrentRuns > 1` warning of §7 applies.

**External commands (`ExecStep`, architecture §13.4).** `RunRequest.ExecTrusted` (never read from JSON, false by default), the optional
`execTrusted` of `RunManager.ResumeAsync(runId, response, ct, execTrusted)` and of `SessionManager.StartTurnAsync(id, input, ct, execTrusted)`
say that whoever started the run confirmed that the package may run external programs. Every run registers `Engine/DesignerExecPolicy` as
its `IExecStepPolicy` (after `ConfigureEngineServices`): without that flag it denies every command (`ExecStepException`, `errorType`
`Exception:ExecStepException`), and it confines `workingDirectory` to `FileTools.RootDirectory` (empty = the process's directory) and
`AdditionalAllowedDirectories` (an unset directory runs in the root; outside is denied; links are not resolved). The web host sets the
flag after its trust check, the CLI always. `Catalog/ExecCommands.Find(document, catalog)` lists a workflow's `ExecStep`s (nested
ones included) as `ExecCommand { StepId, Executable, Args[{ Text, Dynamic }], WorkingDirectory?, WorkingDirectoryDynamic, EnvNames,
InheritsAllEnvironment }`: names of the variables, never their values, and no `stdin`. `PackageTrust` (Web) and the CLI both use it.

### 9.6 `WorkspaceMigration`

Converts a workspace of the older flat layout (loose `workflows/*.yaml` and `environment.json`) into packages.

<!-- snippet: signatures WorkspaceMigration -->
```csharp
// API summary (signatures only; not compilable).
bool IsLegacy();                              // there is an environment.json or workflows/*.yaml
MigrationReport Run(bool dryRun = false);     // idempotent
record MigrationReport { bool DryRun; bool Needed; string? LegacyDirectory; IReadOnlyList<MigratedPackage> Packages; string? ConfigLibrary;
                         int Sessions; int SuspendedRuns; bool EncryptedKeysPending; IReadOnlyList<string> Warnings; IReadOnlyList<string> Errors; }
record MigratedPackage { string Name; string? Id; string File; bool Created; IReadOnlyList<string> Schemas; IReadOnlyList<string> Prompts;
                         IReadOnlyList<string> MissingSchemas; }
```

- Validates and builds everything in memory before writing (`dryRun` stops there). For each `workflows/<n>.yaml`: `workflows/<n>.zip`
  with a new id, the YAML, `<n>.layout.json` as `layout.json`, a copy of `environment.json` as `config.json` (or the empty one) and
  the schemas and prompts it references (schemas via `inputSchema`/`outputSchema`; prompts when `systemPrompt`/`userPrompt` is
  exactly the name of a `.md`). References to non-existent schemas: `missingSchemas` and a warning, without blocking. If a zip with that
  name already exists it is not touched (warning).
- `environment.json` → `library/configs/default.zip` (`kind: config`). The `enc:v1:` keys are copied as they are
  (`EncryptedKeysPending`) and, if there is an unlocked master password, they are re-encrypted to `enc:v2:`.
- A relative `Storage.*.Directory` changes meaning (workspace → package data folder): the old folder is **copied** to
  `<data>/packages/<id>/<dir>` (the original is not touched) and there is a warning.
- Sessions and suspended-run records receive `packageId` by the name of their workflow and move to `<data>/sessions` and
  `<data>/runs/suspended` (the records, upgraded to version 2 without snapshot); a session of a workflow without a package is orphaned
  with a warning.
- The originals (`.yaml`, `.layout.json`, `environment.json`, `schemas/`, `prompts/`, sessions, records) are **moved** to
  `legacy/<yyyyMMdd-HHmmss>/` with their relative path. If a workflow cannot be converted (unreadable YAML) it goes to `Errors`, the
  others are converted, and what depends on all of them (sessions, suspended runs, `environment.json`, `schemas/`, `prompts/`) stays
  where it is until the migration is repeated. An `environment.json` that is not JSON blocks everything. A second run with nothing
  pending returns `Needed = false` and touches nothing.
- Web (`POST /api/workspace/migrate { dryRun }`; a missing `dryRun` counts as true) and CLI (`migrate --workspace <dir> [--dry-run]
  [--json]`) only call this; the CLI needs its own `WorkflowDesignerOptions` with `Workspace` = that folder.

## 10. Portable encryption, library and templates

Reference tests: `SecretsV2Tests`, `LibraryConfigTests` and `TemplateTests`.

### 10.1 Master password and `enc:v2:` (`Workspace/`)

<!-- snippet: signatures -->
```csharp
// API summary (signatures only; not compilable).
// Registration: AddWorkflowDesigner adds MasterKeyProvider with TryAdd (it takes WorkflowDesignerOptions.MasterKey or WORKFLOW_DESIGNER_KEY),
// and always LibraryStore and SecretsManager. ISecretProtector stays the user's protector (it only reads enc:v1).
class WorkflowDesignerOptions { string? MasterKey { get; set; } bool RequireMasterKeyForNewSecrets { get; set; } }   // the second, false by default

sealed class MasterKeyProvider {
  const string EnvironmentVariable = "WORKFLOW_DESIGNER_KEY";
  const string FromEnvironment = "environment", FromConfiguration = "configuration", FromSession = "session";
  MasterKeyProvider(string? configuredPassword = null);   // configuration > environment variable; locked if there is neither
  static MasterKeyProvider ForPassword(string password);   // unlocked, source "session" (rekey, tests)
  bool IsUnlocked { get; }  string? Source { get; }  int Iterations { get; }   // Iterations = 600 000 (not user-configurable)
  void Unlock(string password, IEnumerable<string>? verifiers = null);  // checks against the verifiers; WrongMasterKeyException if it opens none; without verifiers it accepts any
  void Lock();                                              // forgets the password and the derived keys, wherever they came from
}
sealed class SecretsManager(MasterKeyProvider keys, PackageStore packages, LibraryStore library) {   // what /api/secrets/* uses
  SecretsStatus Status();            // { unlocked, source, hasEncryptedSecrets, firstTime }  (firstTime = no verifier in packages or library)
  void Unlock(string password);      // keys.Unlock(password, KnownVerifiers())
  void Lock();
  IReadOnlyList<string> KnownVerifiers();   // Secrets.Verifier of the saved zips (index) and of the library configurations
}
sealed class PasswordSecretProtector : ISecretProtector {
  const int DefaultIterations = 600_000, MinIterations = 1_000, MaxIterations = 10_000_000, SaltSize = 16;
  PasswordSecretProtector(MasterKeyProvider keys, byte[] salt, int iterations);
  static byte[] NewSalt();
  string Format(byte[] payload);
}
static class ApiKeySecrets {
  const string Prefix = "enc:v1:", PrefixV2 = "enc:v2:";
  static bool IsEncrypted(string? value);   // v1 or v2
  static bool IsV1(string? value);
  static bool IsV2(string? value);
  static string Encrypt(ISecretProtector protector, string plaintext);   // v1
  static string EncryptV2(PasswordSecretProtector protector, string plaintext);
  static string Decrypt(ISecretProtector protector, string provider, string value);
  static string Decrypt(ISecretProtector legacy, MasterKeyProvider? keys, string provider, string value);   // dispatches by prefix
  static string DecryptV2(MasterKeyProvider? keys, string provider, string subject, string value);
  static bool TryParseV2(string? value, out byte[] salt, out int iterations, out byte[] payload);
}
static class ConfigSecrets {   // Secrets.Verifier section
  static string? GetVerifier(JsonObject? config);
  static void SetVerifier(JsonObject config, string verifier);
  static void Remove(JsonObject config);
}
```

- **Format**: `enc:v2:<saltB64url>.<iterations>.<base64(nonce[12] | tag[16] | ciphertext)>`, AES-256-GCM, key PBKDF2-HMAC-SHA256 with
  16 bytes of salt, associated data `WorkflowDesigner.Secret.v2` (`Workspace/MasterKeyProvider.cs:13-33`). One salt per configuration:
  the one in `Secrets.Verifier` (encryption of `workflow-designer-verifier`), created when the first v2 value is written.
  `MasterKeyProvider` caches the derived key by (salt, iterations) until `Lock()`. When reading, iterations outside 1,000..10,000,000
  count as a malformed value (a foreign folder cannot impose minutes of derivation).
- **`ConfigStore`** (`PackageSession.Config`, `ExtractedPackage.Config`): `Save(JsonObject)`;
  `SaveWithReport(JsonObject) → ConfigSaveResult(Warnings, Changed)` is the same with warnings. With the master password unlocked, new
  values are written `enc:v2:`, `enc:v1:` values that decrypt move to v2, and v2 values with another salt are re-encrypted to the
  package's; without the password, the new value is encrypted `enc:v1:` (for this user) and a warning is raised, except with
  `RequireMasterKeyForNewSecrets` (then `SecretsLockedException`). The stored verifier takes precedence: with a different unlocked
  password, saving something that must be encrypted throws `WrongMasterKeyException` and writes nothing. `Reseal() → ConfigSaveResult`
  brings the stored content up to date (it never blocks: a value that does not decrypt is left and a warning is raised);
  `PackageStore.Save` calls it before packing, and `SaveResult.Warnings` carries its warnings. `Mcp[].Headers`,
  `Mcp[].EnvironmentVariables` and plugin secrets behave the same as `ApiKey`. `Read()` keeps returning `********` for secrets and the
  `Secrets` section as is (the verifier is not a key).
- **Errors** (all derive from `ApiKeyDecryptionException`, with `Provider`, `Reason: SecretFailure` and `Code`; no message carries
  the value, its ciphertext or the password; the v2 ones are in Spanish, `Workspace/SecretProtection.cs:193-250`):

| Exception | `Code` | Expected HTTP | When |
|---|---|---|---|
| `SecretsLockedException` | `secrets_locked` | 423 | an `enc:v2:` is needed and there is no password. Validation: returns it as an error («Claves bloqueadas: …», Spanish message text: "Keys locked"); `RunManager.StartAsync` **propagates** it typed (and `SessionManager` with it) |
| `WrongMasterKeyException` | `wrong_master_key` | 422 | the package's verifier does not decrypt with the unlocked password; also `Unlock` if it opens no known verifier |
| `ApiKeyDecryptionException` (`Reason = Tampered`) | `secret_tampered` | 422 | the verifier opens but the value does not: «El valor de el proveedor 'X' está alterado o se cifró con otra contraseña.» (Spanish message text: "the value of provider 'X' was altered or encrypted with another password"). Validation: error; `StartAsync`: `WorkflowValidationException` (422) |
| `ApiKeyDecryptionException` (`Reason = Undecryptable`) | `secret_undecryptable` | 422 | an `enc:v1:` from another user or machine (message in English) |
| `EnvironmentValidationException` | — | 422 `errors[]` | invalid configuration (§5); also carries decryption failures on save |

  A workflow without LLM steps (and therefore without tools) reads the configuration without decrypting provider keys: it needs no
  password and pays no derivation cost.
- **Export without keys and rekey** (`Packages/PackageSecrets.cs`):

<!-- snippet: signatures -->
```csharp
// API summary (signatures only; not compilable).
class PackageStore {
  ExportedPackage Export(string packageId, SecretsExportMode secrets, StripStyle style = StripStyle.Variables);   // ExportedPackage(FileName, Content, RequiredVariables?, Blanked?)
  // Keep = the saved zip as is. Strip: every secret (literal or encrypted) → ${WD_<SERVER>_<KEY>} (uppercase, non-alphanumerics to '_';
  // provider: WD_<PROVIDER>_APIKEY; MCP: WD_<SERVER>_<HEADER|VARIABLE>; clashes → suffix _2, _3) or "" with StripStyle.Empty (Blanked lists what was emptied).
  // ${VAR} and empty values are not touched; the Secrets section is removed. RequiredVariables sorted, no repeats.
  RekeyReport Rekey(string packageId, RekeyRequest request);   // RekeyReport(Changed, Rekeyed, Failed[]); saved zip; PackageOpenException if open here; PackageReadOnlyException if another process holds it
}
static class PackageSecrets {
  static StripResult Strip(PackageContents contents, StripStyle style = StripStyle.Variables);       // StripResult(RequiredVariables, Blanked, Replaced); in place on the contents (CLI strip-secrets)
  static StripResult StripConfig(JsonObject config, StripStyle style = StripStyle.Variables);        // on a config.json (library)
  static RekeyReport RekeyFile(string zipPath, RekeyRequest request, ISecretProtector legacy, YamlReader? reader = null);   // any zip (CLI package rekey)
}
record RekeyRequest { string? OldPassword { get; init; } required string NewPassword { get; init; } }   // OldPassword null = the v2 values already use NewPassword (--from-v1)
```

  `Rekey` reads the v1 values with the user's protector, the v2 ones with the old password, encrypts everything with the new one and a
  new salt, and writes a new verifier; what does not decrypt (v1 from another user) is left as is and appears in `Failed`
  (`Provider 'X'`). With v2 and an old password that does not open the verifier: `WrongMasterKeyException` without changing anything.
- **v1 migration of the workspace**: `WorkspaceMigration` re-encrypts to v2 when converting if there is an unlocked password (otherwise
  `EncryptedKeysPending`).
- **Where the password is hooked in**: Web, `WorkflowDesigner:MasterKey` → `WorkflowDesignerOptions.MasterKey`
  (`WorkflowDesignerWeb/Program.cs:62`); CLI, in `CliHost`: `options.MasterKey = key?.Reveal()` before `AddWorkflowDesigner` (it wins
  over `WORKFLOW_DESIGNER_KEY`; `--key > --key-file > variable` is already resolved by `MasterKey.Resolve`;
  `WorkflowDesigner.Cli/CliHost.cs:25-27`). A host that wants its own `MasterKeyProvider` registers it first (`TryAdd`).

### 10.2 Library (`Library/LibraryStore`)

`library/configs/<n>.zip` (entries `manifest.json` and `config.json`, `kind: config`) and `library/templates/<n>.zip` (`kind: template`),
with the package reader and writer. Names per `WorkspaceStore.ValidateName`. `LibraryKind { Config, Template }`
(`kind.Segment()` = `configs`|`templates` for the path; `LibraryKinds.TryParse`).

<!-- snippet: signatures LibraryStore -->
```csharp
// API summary (signatures only; not compilable).
IReadOnlyList<LibraryItemSummary> List(LibraryKind kind);  LibraryItemSummary Get(LibraryKind kind, string name);  bool Exists(LibraryKind kind, string name);
ExportedPackage Export(LibraryKind kind, string name);                                  // GET /library/{kind}/{n}/export
LibraryItemSummary Import(LibraryKind kind, Stream zip, string? name = null);    // validates everything before writing; other kind → InvalidPackageException("wrong-kind"); invalid template → "invalid-template"; id repeated in the folder → new id
LibraryItemSummary Rename(LibraryKind kind, string name, string newName);  bool Delete(LibraryKind kind, string name);   // touch no package
// Configurations
LibraryItemSummary SaveConfigFromPackage(string name, IPackageFolder package, SecretsExportMode secrets, StripStyle style = StripStyle.Variables, string? description = null, bool overwrite = false);
JsonObject ReadConfig(string name);                                  // masked, like a package's
ConfigSaveResult SaveConfig(string name, JsonObject config);         // the same rules as ConfigStore.SaveWithReport (mask, encryption, validation)
ConfigApplyResult ApplyConfig(string name, PackageSession package, ApplyMode mode = ApplyMode.Replace, IEnumerable<string>? sections = null);   // → { mode, conflicts[{kind,name}], reenter[], warnings[] }
PackageSummary CreatePackage(string packageName, string configName, string? description = null);  // POST /packages { name, fromConfig }
// Library secrets (for SecretsManager)
IReadOnlyList<string> KnownVerifiers();  bool HasEncryptedSecrets();
```

- **Save from package** starts from the working copy (what the user sees). `Keep` re-encrypts it to v2 in memory if there is a password
  (it does not touch the copy); `Strip` applies the same stripping as the export. Name taken → `LibraryNameConflictException` unless
  `overwrite` (which keeps the `id`).
- **Apply**: writes the working copy's `config.json` as is (without blocking on validation: the result's problems come out in
  `warnings`) and leaves it unsaved. `Replace`: the package's becomes the library's (with its `Secrets`). `Merge`: adds providers,
  profiles, fallbacks and MCP servers that are missing (case-insensitive); what both have is kept from the package and listed in
  `conflicts` (if identical it is not a conflict); `Storage` and `FileTools` only if the package does not have the section;
  `DefaultProfile` if the package has none or had no profiles (a source written with the former keys `Roles`/`DefaultRole`/`RoleDefaults`
  is read with the current ones). `reenter`: what was copied and does not decrypt (v1 from another user; v2 if there is a password and
  it does not open the library's verifier or the value does not decrypt); with the password locked the v2 values cannot be checked and
  this is said in `warnings`. v2 values with the library's salt are re-encrypted to the package's on save (if it is the same password).
  `sections` restricts the import to some sections (see NuGet per package, last paragraph).
- Errors: `LibraryItemNotFoundException` (404 `library_item_not_found`), `LibraryNameConflictException` (409 `library_name_conflict`),
  `InvalidPackageException` / `PackageTooLargeException` (422 / 413, as for packages), `InvalidWorkspaceNameException` (400),
  `PackageReadOnlyException` (423 `read_only`), `EnvironmentValidationException` (422 `errors[]`).
- `LibraryItemSummary` (JSON camelCase): `{ kind, name, file, id?, description?, updatedAt, hasSecrets, steps?, parameters?[], requires?, sha256?, problems[] }`;
  templates carry `steps` (with nested ones), `parameters` (names), `requires` and `sha256`; an unreadable zip comes out with `id` null
  and `problems: ["invalid: <reason>"]`.

### 10.3 Templates (`Library/LibraryStore`, `Library/TemplateEngine`)

`template.yaml`: `template`, `description`, `parameters` (JSON Schema), `steps`. Reader `YamlReader.ReadTemplate(yaml) → TemplateReadResult(Template, LineMap)`
(`name:` is an unknown key; in a workflow `template:` is too) and writer `YamlEmitter.EmitTemplate(TemplateDocument)` /
`EmitTemplateWithMap`, with the same round-trip guarantees as workflows. `TemplateDocument { Name, Description?, Parameters?, Steps }`
(JSON camelCase).

<!-- snippet: signatures LibraryStore -->
```csharp
// API summary (signatures only; not compilable).
Task<TemplateDetail> GetTemplateAsync(string name);                   // { manifest, template, layout?, parameters?, requires, schemas[], prompts[], sha256, warnings[] }
Task<LibraryItemSummary> CreateTemplateAsync(string name, TemplateContent content);   // from scratch; LibraryNameConflictException if it exists
Task<LibraryItemSummary> SaveTemplateAsync(string name, TemplateContent content);     // PUT /library/templates/{n}: metadata and content; keeps id and createdAt
class TemplateContent { string? Description; JsonObject? Parameters; List<StepNode> Steps; WorkflowLayout? Layout; Dictionary<string,string>? Schemas; Dictionary<string,string>? Prompts; }  // replaces the whole content
TemplateSelectionInfo SuggestTemplateParameters(PackageSession session, IReadOnlyList<string> stepIds, WorkflowDocument? document = null);   // → { stepIds[], candidates[], schemas[], prompts[], warnings[] }
Task<LibraryItemSummary> CreateTemplateFromSelectionAsync(PackageSession session, CreateTemplateRequest request);   // { name, description?, stepIds[], parameters[{key,name,description?}], document?, overwrite }
Task<InstantiateResult> InstantiateAsync(string templateName, PackageSession target, InstantiateRequest request, IReadOnlyCollection<string>? availableTools = null);
IReadOnlyList<TemplateOrigin> TemplateOrigins(PackageManifest manifest);   // { template, templateId?, sha256?, insertedAt?, stepIds[], status: unchanged|changed|missing }
```

- **Validation** (on save, on import and before inserting; `InvalidTemplateException` with `Errors[]`): ids non-empty, without `/` and
  unique; no `dependsOn`; id and `type` are not parameters; parameter names `[A-Za-z_][A-Za-z0-9_]*` and different from `id`, `type` and
  `steps`; `parameters` an `object` schema that NJsonSchema reads, with `required` ⊆ declared; every `${{ params.x }}` in steps,
  container map keys and prompts names a declared parameter; any other `${{` is an error; `$${{` is the literal text. Warnings: unused
  parameters and schemas that are named but not included. At least one step.
- **Derived requirements** (`TemplateRequirements { profiles, profileParameters, schemas, prompts, tools }`,
  `Library/TemplateEngine.cs:13-40`): literal `profileName`s; parameters with `x-editor: profile` (or the former `x-editor: role`);
  literal `inputSchema`/`outputSchema`; `systemPrompt`/`userPrompt` equal to a `.md` of the template; literal `tools`.
- **Insert** (`InstantiateRequest { params?, prefix?, existingIds?, x?, y? }` → `InstantiateResult { steps[], stepIds[], layout,
  resources { schemas[], prompts[], reused[], renamed{} }, warnings[] }`): validates the values with NJsonSchema after filling in the
  `default`s (an unknown parameter is always an error) → `TemplateParameterException { Errors[{parameter,message}] }` (422
  `invalid_parameters`); substitutes in the tree (a value that is exactly one reference → JSON value with its type, and if the optional
  one has neither value nor default the property disappears; inside a text → invariant text, compact JSON for lists and objects, and an
  absent optional gives empty text with a warning); remaps ids (`prefix_id`, then the lowest free `_n ≥ 2` against `existingIds` ∪ the
  ids of the working copy's `workflow.yaml`); copies or reuses only the schemas and prompts that the steps name and the template carries
  (same name and same content: reuse; other content: `name_2`, `_3`… first free one or one with the same content; references are
  rewritten; `renamed` uses keys `schemas/<old>` and `prompts/<old>`); writes those resources and an entry in `manifest.templates`
  (`{ template, templateId, sha256, insertedAt, stepIds }`) in the working copy, and returns the steps so the frontend can insert them
  (a single undo step there). `layout`: the template's positions with the new ids, the top-left corner at `(x, y)` (0, 0 by default).
  Warnings (non-blocking): a profile the package does not have (listing the ones it has), a tool not in `availableTools` (if given), an
  unknown step type, a schema that does not exist. An invalid value or a broken template writes nothing. `PackageReadOnlyException`
  (423) if the session is read-only; an invalid prefix → `ArgumentException` (400).
- **Save selection**: `SuggestTemplateParameters` resolves the selection (one step, and goes up with its subtree; or several consecutive
  siblings in a list; otherwise `InvalidTemplateSelectionException`, 422 `invalid_selection`) and proposes candidates
  `{ key, kind, stepId?, property?, value, suggestedName, selected }`: `profile` (`profileName`, `selected: true`), `prompt`
  (`systemPrompt`/`userPrompt` that are a `.md` of the package), `maxIterations` and `contextKey` (literal keys of
  `context.set("…")`/`context.get("…")` in `script`, by regular expression: a computed key is not found).
  `CreateTemplateFromSelectionAsync` copies the steps (without `dependsOn`, with literal `${{` escaped to `$${{`), replaces each chosen
  candidate with `${{ params.name }}` and declares it with its current value as `default` (`x-editor: profile|prompt`, `integer` with
  `minimum: 1` for `maxIterations`), copies the referenced schemas and prompts from the package, saves the layout relative to the
  top-left corner and validates the result. Inserting without values reproduces the original selection.
- **Origin**: `TemplateOrigins` compares `manifest.templates` with the library by `templateId` (and otherwise by name). The `sha256` is
  a hash of the content (not of the zip): all entries except `manifest.json`, with `template.yaml` normalized (without the name,
  canonical emission), so renaming does not count as a change, but editing description, steps, parameters, layout, schemas or prompts
  does. It is informative: nothing reads it to run.
- Errors: `InvalidTemplateException` (422 `invalid_template`, `errors[]`), `TemplateParameterException` (422 `invalid_parameters`,
  `errors[]`), `InvalidTemplateSelectionException` (an `ArgumentException`; the web backend maps it to 422 `invalid_selection`,
  `WorkflowDesignerWeb/Api/ApiPipeline.cs:319-322`), plus those of §10.2.

## 11. Time limits, error types and provider models (architecture §13.2)

- **`Engine/TimeoutSettings`** (internal): `From(environment)` reads `Timeouts` (`DefaultWorkflowTimeout`, `DefaultStepTimeout`,
  `DefaultToolTimeout`, `Steps`, whole seconds; defaults 1800, 300 and no tool limit — `DefaultWorkflowSeconds`, `DefaultStepSeconds`,
  `MaxSeconds = 86400`, `Engine/TimeoutSettings.cs:26-35`); `Apply(steps, catalog)` sets `StepBase.Timeout` on the compiled steps that
  have none (`Steps[tag]`; container types with no entry get the workflow limit; a YAML `timeout` wins). `EngineServices` passes the
  workflow and step limits (and the tool limit, when set) to the framework as `AITaskAgent:Timeouts` (`DefaultPipelineTimeout`,
  `DefaultStepTimeout`, `DefaultToolTimeout`; `Engine/EngineServices.cs:232-242`). `EnvironmentSections.ValidateTimeouts` validates the
  section (`Timeouts` is one of `EnvironmentSections.Names`). `StepCatalog.TagOf(Type)` gives the tag a step class is registered under.
- **`RunManager`** owns the workflow limit: `min(DefaultWorkflowTimeout, WorkflowDesignerOptions.RunTimeout)` with its own
  `CancellationTokenSource`; when it has fired the failed run reports `WorkflowTimeout`.
- **`Execution/ErrorTypes`**: `Of(IStepError?)` / `Of(Exception)` → `Timeout`, `WorkflowTimeout`, `Cancelled`, `LlmHttp<status>`,
  `LlmProvider`, `ToolIterationLimit`, `Validation`, `Exception:<TypeName>`. Used by `RunInfo.ErrorType`, `TurnDto.ErrorType` and
  `data.errorType` of `step.completed` (on failure), `step.timeout` and `run.failed`.
- **`CatalogDto`** carries `Llm` (`LlmCatalogDto { ServiceTypes: ServiceTypeDto { Name, ListsModels, AllowsCustomModel, Schema }[] }`,
  `Catalog/CatalogDto.cs:22-43`; `Schema` is the JSON Schema each service publishes through `ILlmService.Describe()`) and `Timeouts`
  (`TimeoutDefaultsDto { DefaultWorkflowSeconds, DefaultStepSeconds, MaxSeconds, ContainerTags }`).
- **`Engine/ProviderModelCatalog`** (public, registered with `TryAddSingleton`; tests pass an `HttpMessageHandler`):
  `ListAsync(ConfigStore, providerName)` → `ProviderModelsResult { Models: [ProviderModelDto { Name, DisplayName?, ContextWindow?,
  InputPricePerMillion?, OutputPricePerMillion?, CachedInputPricePerMillion? }], Source: api|cache|builtin }` (`builtin`: a fixed list
  of the service, such as `haiku`/`opus`/`sonnet` of `claude-code`); `ProviderModelsException.Code` ∈ `models_not_supported`,
  `models_no_key`, `models_bad_config`, `models_unauthorized`, `models_unreachable`, `models_failed`; `Supports(serviceType)` (the known
  service says `CanListModels`). It finds the provider in the saved configuration, expands its variables, decrypts the key, caches `api`
  answers for a minute and delegates to `ILlmService.ListModelsAsync` (the service does the HTTP); it hands the service only the
  properties the service's schema declares. It never returns, logs or quotes the key. Web route:
  `POST /api/packages/{id}/providers/{name}/models` (trusted packages only).
- **`Engine/LlmServiceDescriptions`** (internal): one instance per service of `EngineServices.KnownLlmServices` (`openai`, `openrouter`,
  `azure-openai`, `gemini`, `claude-code`), created on first use with a null logger; `Find(serviceType)`, `Describe(serviceType)` (a
  service type the Core does not know gets `LlmProviderDescription.Generic`: `BaseUrl` required, no listing). `openai-responses`,
  `azure-openai-responses` and `ollama` are not in `KnownLlmServices`, so the designer holds them to the generic schema.
- **`Workspace/LlmConfigValidation`** (internal): `MissingOfProvider` (required provider properties by the service's schema:
  `Provider 'X' has no <path> (required by service type 'Y').`; a required property that has a `default` is not demanded) and
  `ValidateProfileDefaults` (shape of `ProfileDefaults`: an object with only `Inference`, typed properties of the right JSON type,
  `Options` an object). `ConfigStore.Validate` runs both on save, so `azure-openai` without `ApiVersion` is refused (422) and a provider
  of a service with a default `BaseUrl` can be saved without one. `ProfileDefaults` is a section of the `profiles` group of the library
  (`Library/ConfigSections.cs:17-18`).

## 12. Workspace host and user settings (architecture §13.5)

- **`WorkspaceHost(template, protector, keys, configure?)`** (`WorkspaceHost.cs`, `IAsyncDisposable`): the Core of the open workspace as a
  replaceable child container. `await host.OpenAsync(workspace, dataDirectory?)` builds the container (`AddWorkflowDesigner` over
  `template.CloneFor(workspace, dataDirectory)`, with the shared `protector` and `keys` pre-registered and `configure` applied first, for
  the host's own services), resolves `PackageStore` and `SessionManager` (so it follows resumes), swaps and disposes the previous
  container; when building fails nothing changes. `Services` / `Get<T>()` read the current one (`InvalidOperationException` before the
  first open), `IsOpen`, `Options` and `Workspace` describe it, `Keys` is the shared `MasterKeyProvider`, and `PluginTrust` /
  `PluginLogger` set up the plugins of each workspace (see Plugins). It does not check that nothing is running: use
  `RunManager.HasActiveRuns()` (true while a run is starting or executing; suspended runs do not count) and
  `PackageStore.OpenSessions()` / `HasChanges(session)` before switching.
- **`WorkflowDesignerOptions.CloneFor(workspace, dataDirectory)`**: a copy with the two paths replaced, its lists copied and no plugin
  service attached (`WorkflowDesignerOptions.cs:43-53`).
- **`UserSettingsStore(path)`** (`Workspace/UserSettings.cs`): `Load()` (empty on a missing or unreadable file; relative paths are
  dropped), `RecordOpened(path)` (last + recent, at most `MaxRecent` = 10, no duplicates by file-system comparison; false when it could
  not write), `SaveNuGet(settings)`, `DefaultPath()` (`%LOCALAPPDATA%\WorkflowDesigner\settings.json`;
  `~/.local/share/WorkflowDesigner/settings.json` on Linux and macOS), `SamePath`, `Normalize`.
- **`WorkspaceLocations`** (`Workspace/WorkspaceLocations.cs`): `DefaultWorkspace()` (`%USERPROFILE%\WorkflowDesigner\workspaces\default`),
  `Resolve(explicit, settings, default)` → `WorkspaceResolution(Path, Source)` (`Explicit` > `LastOpened` if the folder exists >
  `Default`), `FindGitRepository(path)` (a `.git` directory or file at or above it), `ValidateOpen(path, current, create)` (returns the
  normalized path or throws `WorkspaceOpenException` with `Code` `invalid_path`, `nested_workspace`, `not_a_workspace` or `not_empty`; it
  never writes) and `IsInside`.

## C# unit (architecture §15)

`PackageFormat.SharedCSharpEntry` (`csharp/shared.cs`), `WorkspaceStore.ReadSharedCSharp/SaveSharedCSharp/DeleteSharedCSharp`,
`PackageManifest.CSharp`. `CSharpCode.Find(document, catalog, shared)` returns the `PackageCSharp` (steps' code, shared file, line counts,
SHA-256) used by trust and the CLI. `WorkflowValidator` and `RunManager` compile the unit first (`PackageUnits`, internal; cache
`<data>/csharp-cache`): errors become `WorkflowError` with `line`, `column`, `stepId`, `codeLine` or `file`; the unit's hooks and
`[ResponseType]` names are known to the checks, and the run registers the unit (hooks `unit:<package>`, response-type schemas) in its
engine collection, whose provider disposes it. `HookCatalog.ListForAsync(package)` returns `PackageHooksDto { hooks, diagnostics,
responseTypes, ... }`. `RunRequest.ExecTrusted` also gates the unit's code, `CSharpStep`s and the hooks and validators the workflow
binds (`DesignerCSharpPolicy`, an `ICSharpExecutionPolicy`).

## Code editor (architecture §8.1)

`CodeCompletion` (`WorkflowDesigner.Core.Engine`, singleton of the Core and one of the web backend's `WorkspaceServices.Bound`):
`CompleteCSharpAsync(package?, CSharpCompletionRequest, ct)` completes C# at the caret through `PackageUnits.CompleteAsync`, which builds
the compiler exactly as the unit's compilation does (host references `UnitHostReferences`, the package's locked NuGet packages with
`allowNetwork: false`, `SharedAssemblySet.HostWins`) and calls the framework's `CSharpUnitCompiler.CompleteAsync` with the package's
`csharp/shared.cs` and schemas; without a package, or when its NuGet packages cannot be materialized, only the host references. Nothing
is emitted or cached. `CodeCompletion.Snippets()` returns the validator skeletons as `CodeSnippetDto { name, kind, description, header,
code, language, members?, help }`. `HookSlotDto.header` (catalog) is the comment block a C# method for the slot starts with and
`HookSlotDto.jsHeader` the one of a JavaScript function; they and the snippets' headers come from `HookDocs` (internal, the single
source: the structure of `args` only, C# by reflection, JavaScript from the framework's `HookData`). The C# completion items carry the
documentation of their symbol: `CompleteCSharpAsync` replaces it with the short Spanish meaning of `HookDocs.Meanings` for the members
of a hook's or validator's arguments (`CSharpCompletionItem.Container` names the declaring type) and of `StepCodeDocs.CSharpMeanings`
for the members of the `call` of a `CSharpStep` (`StepCall`, `Progress`/`ProgressAsync` included). `HelpTopics` (public, static)
lists and reads the embedded help (`Help/*.md`, architecture §14.7).

**`POST /api/code/complete`** — body `{ "language": "csharp", "text": string, "caret": int, "packageId"?: string|null, "stepId"?: string|null }`
(read with the global body cap). With `stepId`, `text` is the body of that `CSharpStep` (a method that receives `StepCall call`);
without it, `text` is `csharp/shared.cs` (it replaces the package's). Answer 200 `{ "from": int, "to": int, "items": [ { "label",
"kind", "detail"?, "boost"?, "info"? } ] }` (`info`: what the symbol is, in one line: the Spanish meaning of a hook argument member or
the summary of its XML documentation): `from`..`to` is the identifier being typed (offsets of the request's text, CRLF included);
`kind` ∈ `variable`, `property`, `method`, `class`, `interface`, `enum`, `type`, `namespace`, `constant`; `boost` 3 locals/parameters,
2 members of the containing type, 1 members after a dot, 0 types, -1 namespaces (absent = 0); overloads are one item (`detail` = first
signature + ` (+N overloads)`); at most 300 items (`CSharpCompletion.MaxCompletionItems`); symbols only (keywords and snippets are
the client's). With nothing typed only locals, parameters and members of the containing type come. Errors: `language` other than
`csharp` → 400 `unsupported_language` (JavaScript, JSON and YAML complete in the client); `text` missing or `caret` outside
`[0, text.length]` → 400; `text` over 256 Ki characters → 413; `packageId` not open or unknown → the usual 404 `package_not_open` /
`package_not_found`. Timeout 5 s (`WorkflowDesigner:CodeCompletionTimeoutMilliseconds`), at most 2 completions at once (waiting
counts against the timeout): past it → 200 `{ "from": caret, "to": caret, "items": [], "timedOut": true }`
(`WorkflowDesignerWeb/Api/CodeEndpoints.cs:66-141`).

**`GET /api/code/snippets`** — `{ "snippets": [ { "name": "validator", "kind": "stepValidator", "description", "header", "code" },
{ "name": "resultValidator", "kind": "resultValidator", ... } ] }`. `code` is a whole method to paste in a public static class of
`csharp/shared.cs` (unindented): `header`, `[Validator(Description = "...")]` or `[ResultValidator(...)]`,
`public static Task<(bool IsValid, string? Error)> Nombre(ValidateArgs args)` (or `ResultValidateArgs`) and a body that compiles;
`Nombre` is the placeholder name (`CodeCompletion.PlaceholderName`). Every snippet carries `language` (`csharp` for those two) and two
more come with `language: "javascript"` (architecture §18.7): `jsValidator` (kind `stepValidator`) and `jsResultValidator` (kind
`resultValidator`), whose `code` is `header` + `exports.Nombre = function (args) {\n  return true;\n};` for a library, and whose
`members: [ { path, type, access, meaning, resultValidator } ]` describe `args.result`, `args.step`, `args.step.name`, `args.vars`
(source `HookDocs.JsMembers` over the framework's data view; `meaning` is one line). Every snippet has `help` (`validator` /
`resultValidator`).

**Header format**: only the structure; Spanish access words, `//` lines joined with `\n`, no trailing newline. C#:
`// args: <ArgsType>` then one line per public member `//   <Member>: <type> — solo lectura|lectura/escritura|método` («read-only»,
«read/write», «method»; read-only = no public setter or `init`; a method as `As<T>(): T?`). JavaScript: `// args` then
`//   <member>: <type> — solo lectura|lectura/escritura` (`JSON`, `string`, `number`, `boolean`, `string | null`, an object as
`{ name: string }`) and last `//   vars: objeto — lectura/escritura`. Nothing else: the meaning of each member is in the completion
popup and the detailed help in `GET /api/help/{topic}`.

**`POST /api/packages/{id}/code/check`** (the «Comprobar» — "Check" — button of the hook and validator dialogs, architecture §14.7) — body
`{ "language": "csharp" | "javascript", "text": string, "library"?: string, "function"?: string }` (read with the global body cap). It
checks the editor's text **without saving it**: nothing is written to the package, the working copy or the compile cache, and none of
the author's code runs in the backend process.
- `csharp`: `text` is compiled as the package's `csharp/shared.cs` together with its schemas and locked NuGet packages (never
  downloaded), by the same Roslyn compilation a run uses, through the framework method `CSharpUnitCompiler.CheckAsync(sources, ct)`
  (`AITaskAgent.Extensions.CSharp`): it emits into memory and drops the bytes, so it never loads the assembly and never caches it in
  memory or on disk. Step bodies (`CSharpStep`) are not part of the check.
- `javascript`: `text` is the library `library` (an existing one, which it replaces for the check, or a new one), joined with the other
  libraries of the run's catalog in one bundle and compiled in a **script worker** (never in this process); the worker then lists what
  the library exports by loading it in a throwaway context with the run's limits (`ScriptSyntax.CheckAsync`, the listing validation
  already used). Another library that does not compile is a warning with its `file`, and the checked one is listed again without it.
  With `function`, a library that does not export it is an error (`js_function`).

Answer 200 `{ "ok": bool, "diagnostics": [ { "severity": "error"|"warning", "message", "line"?, "column"?, "file"?, "code"? } ], "exports"?: [string] }`:
`line`/`column` (1-based) are positions **in the checked text**; a problem elsewhere carries `file` instead (`schema:<name>`,
`scripts/<other>.js`) and no position; `code` is the compiler id (`CS0103`, `WFCS001`…), `script_syntax`, `js_load` (the library threw
while loading) or `js_function`; `ok` ignores warnings; `exports` (JavaScript only) is the sorted list of exported functions when the
library loaded. Errors: package not open or unknown → the usual 404; `text` missing → 400; `language` other than those two → 400
`unsupported_language`; `javascript` without a valid `library` name → 400 `invalid_script_name`; `text` over 256 Ki characters → 413;
a cross-site request → 403 (the same guards as every `/api` route). At most 2 checks at once (apart from completions); timeout 20 s
(`WorkflowDesigner:CodeCheckTimeoutMilliseconds`): past it → 200 `{ "timedOut": true }`. It needs no trust (compiling and the
sandboxed listing run none of the author's code in the host, as validation). Core: `CodeCompletion.CheckCSharpAsync(package, text, ct)`
and `CheckJavaScriptAsync(package, library, text, function?, ct)` → `CodeCheckResult { Ok, Diagnostics: CodeCheckDiagnostic[], Exports? }`
(`Engine/CodeCheck.cs`, public).

**`POST /api/packages/{id}/code/check-step`** (the «Comprobar» of the code dialog of a `ScriptStep` or a `CSharpStep`, architecture
§14.8) — body `{ "language": "javascript" | "csharp", "stepType"?: "ScriptStep" | "CSharpStep", "stepId": string, "text": string,
"uses"?: [string], "allow"?: [string] }`. It checks the code of one step without saving it, with the same guarantees, guards, gate,
timeout and answer as `code/check` (`{ ok, diagnostics[] }`, or `{ timedOut: true }`; no `exports`).
- `javascript`: `text` is the function of the step `stepId` in the bundle a run compiles, with the libraries of the run's catalog,
  compiled in a script worker and not run. `line`/`column` are those of `text`. Another library that does not compile is a warning
  with its `file`. With `uses` (the step's; `allow` too) the validation's static hints are added (`script_library_unknown`,
  `script_host_function_unknown` errors; `script_require_not_declared`, `script_host_call_not_allowed`,
  `script_host_function_not_granted` warnings). An empty `text` is the error `script_empty`.
- `csharp`: `text` is the body of the step's method, compiled over the package's unit (the saved `csharp/shared.cs`, schemas, locked
  NuGet packages). `line`/`column` are those of `text`; a problem of the shared file or a schema carries `file`, no position, and its
  line in the message; a missing `return` has no line.

Errors: `text` or `stepId` missing → 400; `language` other than those two → 400 `unsupported_language`; a `stepType` that does not match
the language → 400 `unsupported_step_type`; over 256 Ki characters → 413; package not open → the usual 404; cross-site → 403. Core:
`CodeCompletion.CheckJavaScriptStepAsync(package, stepId, script, uses?, allow?, ct)` and `CheckCSharpStepAsync(package, stepId, code, ct)`
→ `CodeCheckResult`.

**`GET /api/help`** — `{ "topics": [ "hook.buildSystemMessage", …, "hooks", "resultValidator", "step.CSharpStep", "step.ScriptStep", "validator" ] }`
(sorted; `step.*` is the help of the code of a `ScriptStep` and a `CSharpStep`, `HelpTopics.ScriptStep` / `.CSharpStep` /
`.ForStep(tag)`; the catalog names them in `StepTypeDto.help`, present only on those two step types). **`GET /api/help/{topic}`** —
`{ "topic", "markdown" }` (Spanish Markdown, the embedded `Help/<topic>.md`), or 404 `help_topic_not_found` for any other name (a path
is never a topic).

## Plugins (architecture §25)

`WorkflowDesigner.Core.Plugins`. A plugin is a NuGet package or a folder of DLLs (`plugin.json` + a `dotnet publish` output) that
brings steps, tools, hooks, templates and settings; the framework contracts it implements are in architecture §25.1 and the loader is
`AITaskAgent.NugetLoader` (`PluginLoader`). A plugin is driven by one `IExtension` (§25.3a): its `Register` registers everything, its
`Info()` declares it, nothing of it runs before approval, and the loader compares the declaration with the real registration
(`info-mismatch`); a plugin without an `IExtension` loads by type discovery.

- **`PluginService`**: one mutable service per workspace options object. `PluginService.Create(options, trust, logger?)` (a second call
  on the same options throws; internal `options.Plugins`, reset by `CloneFor`), `PluginService.Of(options)` (null = no plugins),
  `RepositoryDirectory(options)` (`<data>/nuget-repo`). Hosts: `services.AddPlugins(options, trust, logger?)` +
  `await provider.LoadPluginsAsync()`, or `WorkspaceHost.PluginTrust` (`Func<WorkflowDesignerOptions, ITrustPolicy>`) / `PluginLogger`
  for a host that switches workspaces (`OpenAsync` awaits the load before building the container). The `StepCatalog` attaches itself
  (`PluginsChanged` → `Refresh()`).
- **Operations** (problems are reported, not thrown): `LoadAsync` (reloads `plugins.json` from folders and cache, never a source, then
  rescans), `RescanAsync` (folders of the roots that `plugins.json` does not record go through the trust policy: pending, nothing
  loaded), `InstallAsync(id, version, PluginApproval?)` (NuGet), `InstallFolderAsync(folder, id?, PluginApproval?)`, `RemoveAsync(id)`,
  `ListAsync()` / `Describe()` → `PluginListDto`, `FindLoaded(id)`, `FindInstalled(id)`, `ScopeOf(folder)`, `Installed`, `Loaded`,
  `StoreProblems`, `Revision`, `ResponseTypeNames`, `event PluginsChanged`. `PluginInstallResult(Report, Pending, Installed)`;
  `PluginApproval(Sha512, Closure?)`; `ApprovalTrustPolicy(TimeProvider?)` is the two-step policy of the web backend (a request is
  shown, then approved by its hash within 30 minutes, `ApprovalTrustPolicy.ShownLifetime`), `PluginTrust.ClosureOf(request)` its digest.
- **Local repository** (`<data>/nuget-repo`, a NuGet source of the plugins only; adding registers and loads nothing):
  `AddNupkgAsync(Stream)`, `AddNupkgFileAsync(path)`, `AddNupkgFolderAsync(folder)`, `ListRepository()`, `RemoveFromRepository(id, version)`;
  errors are `NupkgException.Code` (`invalid_nupkg`, `package_conflict`, `too_large`, `invalid_path`).
- **Roots** (`PluginRootDto { path, origin: explicit|workspace|install, exists }`, in this order): `WorkflowDesignerOptions.PluginDirectories`
  (`WORKFLOW_DESIGNER_PLUGINS` merged by `PluginDirectoryConfig.Resolve`), then, unless `AutoDiscoverPlugins = false`,
  `<Workspace>/plugins`, `<Workspace>/extensions` (legacy: `extension.json` is read as `plugin.json`, warning `legacy-manifest`) and
  `<install dir>/plugins`. `MaxPluginUploadBytes` caps a `.nupkg` for the repository.
- **States** (`PluginStates`): `loaded`, `pending-trust`, `restart-required`, `error`. `PluginDto` carries steps, tools, hooks, response
  types, `hasTemplates`, `configurationSchema` (secret fields flagged `x-secret`), `rootSections`, warnings and notes; `CatalogDto.plugins`
  lists the loaded ones, `pluginProblems` the problems; `StepTypeDto.plugin { id, version, origin }` names the owner of a step.
- **Engine wiring** (`PluginWiring`, `EngineServices.Create`): the configuration is composed (`Plugins.<id>` of `config.json` as
  `AITaskAgent:Plugins:<id>`; the plugin's `Defaults` below it, its `RootSections` lifted to the root above it), hooks are registered with
  source `plugin:<id>`, templates chain after the package's `prompts/`, tools are listed as `Plugin:<id>` (`ToolCatalog`; a plugin tool
  with the name of a FileTools tool wins with an informative problem, with the name of an MCP tool of the package it is
  `tool_ambiguous`), response types reach the schema compiler, and the plugins' step types are added after `ConfigureEngineServices`.
  `services.AddPlugin(assembly, id, folder?)` (`PluginServiceCollectionExtensions`) wires a plugin project that a host or a test
  references directly (an assembly with one `IExtension` is driven by it). `PluginParts.From(LoadedPlugin)` is the one seam: it reads
  `LoadedPlugin.Extension` (instances handed to the capturing builder, the services it added, its configuration as
  `ExtensionConfiguration`) or, without an extension, the discovered types. `PluginDto.extension` (`PluginExtensionDto { type, declared,
  registered, missing, extra }`) shows the declaration and any difference; `info-mismatch`, `info-failed` and `ignored-extension` are
  warning codes.
- **Plugin prompts** (read-only): `PluginPrompts.List(LoadedPlugin)` → names of `<plugin folder>/templates/*.md`;
  `PluginPrompts.Read(LoadedPlugin, name)` → text (`InvalidWorkspaceNameException` 400, `FileNotFoundException` 404). Only for a plugin
  with a template source; routes `GET /api/plugins/{id}/prompts[/{name}]` (architecture §25.10).
- **Packages**: `ManifestRequires.Plugins` (`PluginRequirement(Id, Origin, Min, Sha)`; a manifest with `requires.extensions` is read as
  `plugins` and never written back), `PluginRequirements.Derive/Of/Check` (errors `plugin_missing`, `plugin_version`, `step_unknown`; a
  different `sha` is a warning; `TrustFragment` = `|plugin:…`), `PluginUse.Find(document, catalog)` (what the trust dialog and the CLI
  list), `PackageStore.DeclarePlugins(session, requires)` (saving `workflow.yaml` also saves `manifest.requires`).
  `PluginConfigMigration.Migrate` turns `Extensions.<Name>` of `config.json` into `Plugins.<id>` in memory (written on the next save);
  `EnvironmentSections.Plugins` and `LegacyExtensions` are reserved names.

## NuGet per package (architecture §16)

`PackageManifest.Requires.Nuget` (`NugetRequirement(Id, Version)`: a NuGet version or range, floating versions refused by `Problem()`),
`PackageFormat.NugetLockEntry` (`nuget.lock.json`), `WorkspaceStore.ReadNugetLock/SaveNugetLock/DeleteNugetLock`,
`PackageStore.SaveNuget(session, requires, lock)`. `NugetResolver.RestoreAsync(requirements, options)` resolves into a `NugetLock`
(exact versions, SHA-512 of each `.nupkg`, packages the host supplies) and `MaterializeAsync(lock, options)` returns the
`NugetEnvironment` (assembly paths, native folders, notes) from the private cache, fetching by hash when `options.AllowNetwork` and a
source has the package. `PackageNuget` (registered singleton) is what the hosts use: `Describe(package)` → `PackageNugetState`
(`Status`: `None`, `NotRestored`, `Stale`, `Ready`), `RestoreAsync(requires, lockText, force)`, `EnvironmentAsync(package, allowNetwork)`,
`TrustItems(requires, lockText)`. `PackageUnits` passes the environment to `CSharpCompileOptions.AdditionalReferences`/
`NativeLibraryDirectories`; a package whose packages cannot be materialized is a unit error (`NuGet: …`), not an exception. Options:
`NuGetSources`, `NuGetCacheDirectory`; `NugetSourceConfig.Resolve(explicit, userSettings, environment?)` merges the sources (explicit
ones, the `WORKFLOW_DESIGNER_NUGET_SOURCES` variable and the user settings' sources; UNC and device paths are left out).
`NugetUserConfig` (`Validate`, `Describe`, `ResolveCache`, `InspectCache`, `ProbeAsync`) backs the settings screen (architecture §20.2)
and `UserSettingsStore.SaveNuGet` writes it. Importing part of a configuration: `ConfigSections` (`Describe`, `Normalize`) and the
`sections` argument of `LibraryStore.ApplyConfig`/`ApplyConfigFromPackage`/`ApplyConfigObject`, `DescribeConfigSections`,
`DescribePackageConfigSections` (architecture §20.1).

## JavaScript of a package (architecture §18)

`PackageScripts` (`WorkflowDesigner.Core.Engine`): `Describe(options, package | libraries + requested)` → `PackageScriptInfo { Libraries,
HostFunctions }` (what trust and the CLI show; `Canonical()` feeds the trust hash), `Requested(manifest)`, `HostFunctions()` (the
built-ins, sorted). `WorkspaceStore.ListScripts/ReadScript/SaveScript/DeleteScript` (`scripts/<name>.js`),
`PackageStore.SaveScriptHost(session, names)` (the request, in `manifest.requires.hostFunctions`), `PackageManifest.Scripts` and
`ManifestRequires.HostFunctions`. `WorkflowDesignerOptions.ScriptFileRoots` and `ScriptGrantableFunctions` are host settings (never in
a package). `WorkflowValidator` adds `script_syntax`, `script_library_unknown`, `script_host_function_unknown` errors and
`script_host_function_not_granted`/`script_host_call_not_allowed`/`script_require_not_declared` warnings; the grant of a run is the
internal `PackageScripts.For(options, package, environment, trusted)`.

JavaScript validators and script objects (architecture §18.7): `PackageScripts.EngineCatalog(options, package?)` →
`(IScriptCatalog, Problem?)` (the catalog a run gets: built-ins, the host's and the plugins' libraries and script objects, the
package's libraries); `PackageScripts.Catalog(options)` → `(ScriptHostFunctionInfo[], ScriptLibraryInfo[])` (what
`GET /api/script/catalog` answers: host functions with `object` for script object methods, libraries with `source`);
`PackageScripts.FunctionsAsync(options, package?)` → `(ScriptFunctionDto[], problems)`. Validation codes, located on the line of
`validators` / `resultValidators`: `js_validator_name`, `js_validator_library_unknown`, `js_validator_function`, plus `script_catalog`
(two libraries or functions with one name); a plugin's or the host's library that does not compile is a `script_syntax` error without
`file`. `PluginDto` carries `scriptObjects: [ { name, type, methods, description } ]` and `scriptLibraries: [name]` (loaded plugins;
warnings `script-object`, `script-library`).
