# Visual workflow designer: architecture and contracts

Design record of the workflow designer sample: the contracts between `WorkflowDesigner.Core`, `WorkflowDesignerWeb`
(backend), `WorkflowDesigner.Cli` and the frontend (`WorkflowDesignerWeb/ClientApp`), and the decisions behind them. Code
comments cite it as «architecture §N», so section numbers are stable; numbered sections hold the contracts, and the
«Deviations» sections record where the build departed from them. Sections marked as superseded keep their number only
because code comments cite it.

Starting decisions:

1. React frontend and ASP.NET backend in `Samples/`, over a reusable Core (Core + CLI + Web).
2. The node layout lives in a separate file from the YAML.
3. The steps offered are the ones registered in `IStepRegistry` (the engine's flow steps, `LlmStep`, `ScriptStep`, `CSharpStep`,
   `ExecStep`, `SuspendStep`…) plus the steps of loaded plugins (§25).
4. Execution is observed through the pipeline events (SSE) and painted over the schema.
5. Besides the steps, providers, profiles, schemas and prompts are configured: everything needed to run.

## 1. Projects

| Project | Contents |
|---|---|
| `Samples/WorkflowDesigner.Core` | No ASP.NET. Step catalog, document and YAML emission/reading, validation, packages and workspace, configuration (LLM), event-based execution, sessions, library, plugins. Reused by Web and CLI. |
| `Samples/WorkflowDesignerWeb` | `Microsoft.NET.Sdk.Web`, minimal APIs, SSE with replay, loopback only. Serves the compiled SPA. |
| `Samples/WorkflowDesignerWeb/ClientApp` | React 19 + TypeScript + Vite + `@xyflow/react`. |
| `Samples/WorkflowDesigner.Cli` | `validate`, `list-steps`, `list-hooks`, `plugin`, `run`, `suspended`, `resume`, `session`, `package`, `migrate`, `library`. |
| `Samples/WorkflowDesigner.Core.Tests`, `WorkflowDesigner.Cli.Tests`, `WorkflowDesignerWeb.Tests` | xUnit for the Core, the CLI and the backend. |

Backend port: `http://127.0.0.1:5190`. Vite in development: `5174` with a proxy of `/api` to `5190`.

## 2. On-disk workspace

A folder (`WorkflowDesigner:Workspace`; the CLI takes `--workspace`; how the web backend chooses it at start-up and how it is
switched from the application: §13.5):

```
<workspace>/
  workflows/<name>.zip      # the packages: one workflow each, with its own configuration (§12)
  library/                  # library of configurations and step templates (§12)
  data/                     # execution data (another folder with WorkflowDesigner:DataDirectory / --data)
    packages/index.json     # package index; packages/<id>/ holds per-package data such as trust.json
    work/                   # working copies of the packages open for editing
    sessions/<id>.json      # multi-turn sessions (§11)
```

A package (zip, or its working copy) holds `manifest.json`, `workflow.yaml`, `layout.json`, `config.json`, optionally
`README.md`, `schemas/<name>.json`, `prompts/<name>.md`, `csharp/shared.cs`, `nuget.lock.json` and `scripts/<name>.js`
(§12, §15, §16, §18).

- `config.json` has the shape of the `AITaskAgent:LlmProviders` section (`Providers`, `Profiles`, `DefaultProfile`,
  `FallbackProviders`, `ProfileDefaults`) plus `Storage`, `FileTools`, `Mcp`, `Timeouts`, `Secrets` and the plugins' sections.
  A file with the former keys (`Roles`, `DefaultRole`, `RoleDefaults`, or `Extensions.<Name>`) is read with the current ones
  (`ConfigStore.Migrate`, over the framework's `LlmEnvironmentMigrator`) and the next save writes them so. An `ApiKey` is either
  a `${VARIABLE}` reference (stored as is and expanded by the framework) or a key of its own, which the designer stores
  encrypted: `enc:v2:` with the master password, or `enc:v1:` (the current OS user's key) when no master password is unlocked
  (§12; Core API §10.1). The API never returns a stored key or its encryption (it shows `********`), and decryption happens
  only in memory, when building the engine for a validation or a run (also in the CLI). A plaintext key typed by hand is used
  and gets encrypted on the next save from the designer.
- `layout.json`: `{ "version": 1, "positions": {}, "viewport": { "x": 0, "y": 0, "zoom": 1 }, "collapsed": ["<stepId>"], "direction": "TB" | "LR" }`.
  `positions` holds the position of each box the user has placed (`{ "<stepId>": { x, y } }`, relative to the parent container
  or lane, absolute at the first level; a box without an entry gets an automatic position); `viewport` is absent until the user
  pans or zooms; `direction` is optional (absent = `TB`) and is what «Vertical / Horizontal» stores. Changing the direction
  clears `positions` (see «Frontend: compact boxes, free positions with snap on drop»).
- Package, schema and prompt names are `[A-Za-z0-9._-]+`, with no `..`, no trailing dot and no reserved Windows device name;
  any other name is rejected (it is browser input that ends up as disk paths).

## 3. YAML v2 semantics the designer must respect

Source: [`docs/guides/yaml-pipelines.md`](../guides/yaml-pipelines.md) and `AITaskAgent.Yaml`.

- A document has only `name` and `steps`. Each step: `id` (unique across the whole document, no `/`), `type` (the step's
  tag), `dependsOn`, `inputSchema`, `outputSchema`, `hooks`, `validators`, `resultValidators` (§14), and the remaining keys
  are the step's public properties in camelCase.
- The designer **does not write `dependsOn`**: the order of the root steps is the order of the YAML list (a linear list),
  and inside a container too. In the engine `dependsOn` is optional, only exists at the first level and, when it appears,
  defines the order by topological sort; without it, the execution order is the declaration order
  (`YamlPipelineFactory.ValidateAndOrder`). The Core keeps reading and emitting it because existing YAML files carry it.
- Mixed-order trap: mixing steps with and without `dependsOn` reorders the execution. `A`, `B(dependsOn: A)`, `C`
  declared like this run as `A, C, B` (Kahn: the ones without dependencies first, in declaration order).
  That is why validation warns (`warnings`) for every step that declares a `dependsOn`.
- Without `type` but with `steps`, it is an implicit `GroupStep`.
- Containers: properties of type `List<IStep>` (`steps` in Group and Loop, `default` in Switch, and `branches` in
  Parallel, where each element is a branch: `AITaskAgent.Core/Steps/ParallelStep.cs`) or
  `Dictionary<string, List<IStep>>` (only `cases` in Switch).
- `null`/`~` means "not set". `inputSchema`/`outputSchema` are schema names from the package.

## 4. Document (DTO shared by Core, Web and frontend)

```ts
type JsonValue = string | number | boolean | null | JsonValue[] | { [k: string]: JsonValue };

interface WorkflowDocumentDto { name: string; steps: StepNodeDto[]; }

interface StepNodeDto {
  id: string;
  type?: string;                 // absent = implicit GroupStep
  dependsOn?: string[];          // optional, inherited: first level only; the designer does not write it (it can reorder execution)
  inputSchema?: string;
  outputSchema?: string;
  hooks?: Record<string, string>;      // slot -> registered hook name (§14)
  validators?: string[];               // §14
  resultValidators?: string[];         // §14 (`schema:Name` included)
  properties: Record<string, JsonValue>;               // non-container properties, as in the YAML
  containers?: Record<string, StepNodeDto[] | Record<string, StepNodeDto[]>>;  // by property name
}
```

Emitting the YAML of a document and reading it back gives the same document (round-trip by content: comments and the
style of hand-written YAML are not kept; key order is).

## 5. Catalog

`GET /api/catalog`

```ts
interface CatalogDto {
  steps: StepTypeDto[];
  plugins: PluginDto[];          // loaded plugins (§25.9); pending or failed ones: GET /api/plugins
  llm?: { serviceTypes: { name: string; listsModels: boolean; allowsCustomModel: boolean; schema: JsonSchema }[] };
  timeouts?: { defaultWorkflowSeconds: number; defaultStepSeconds: number; maxSeconds: number; containerTags: string[] };
  pluginProblems?: PluginProblemDto[];
}
interface StepTypeDto {
  tag: string;
  description: string;
  category: 'flow' | 'llm' | 'script' | 'csharp' | 'system' | 'other';
  parameters: JsonSchema;                    // IStepRegistry.Describe(tag).Parameters without containers and structural keys
  containers: { name: string; kind: 'list' | 'map'; description?: string; execution: 'sequential' | 'parallel' }[];
  structural: ('dependsOn' | 'inputSchema' | 'outputSchema' | 'hooks' | 'validators' | 'resultValidators')[];
  hookSlots?: HookSlotDto[];                 // §14
  plugin?: PluginOriginDto;                  // the plugin the step comes from (§25.9)
  help?: string;                             // help topic of the step's code (GET /api/help/{topic})
}
```

## 6. REST API (camelCase JSON; everything under `/api`)

The workflows live in packages (§12), so almost every route is scoped to a package id. The full list of routes, bodies and
error codes is in [`Samples/WorkflowDesignerWeb/README.md`](../../Samples/WorkflowDesignerWeb/README.md#api); the main groups:

| Routes | Purpose |
|---|---|
| `GET /catalog`, `GET /hooks` | Step catalog (§5); engine hooks |
| `POST /workflows/to-yaml`, `POST /workflows/from-yaml` | `{ document }` → `{ yaml }`; `{ yaml }` → `{ document }` (stateless) |
| `GET/POST /packages`, `POST /packages/import`, `POST /packages/new-id`, `GET/DELETE /packages/{id}`, `POST /packages/{id}/open\|save\|save-as\|close\|rename`, `GET /packages/{id}/export` | Packages and their edit sessions (§12) |
| `GET/PUT /packages/{id}/workflow`, `GET /packages/{id}/yaml` | `{ document, layout, yaml }` / `{ document, layout? }` → `{ yaml }` |
| `POST /packages/{id}/validate` | `{ document }` → `{ ok, errors: { message, line?, column?, stepId?, code?, file?, codeLine? }[], warnings: { message, stepId? }[] }` (`warnings` does not affect `ok`) |
| `GET/PUT /packages/{id}/config` | The package's `config.json`; stored keys shown as `********` |
| `GET/PUT/DELETE /packages/{id}/schemas/{name}`, `…/prompts/{name}` (and `GET` of the lists) | Schemas and prompts of the package |
| `GET /packages/{id}/tools`, `GET /packages/{id}/hooks`, `POST /packages/{id}/providers/{name}/models`, `GET/POST /packages/{id}/trust`, `GET /packages/{id}/template-origins` | Tools, hooks, provider models, trust, inserted templates |
| `GET/PUT /packages/{id}/csharp/shared`, `GET /packages/{id}/scripts`, `PUT/DELETE /packages/{id}/scripts/{name}`, `PUT /packages/{id}/script-host`, `GET /script/catalog` | C# unit (§15) and JavaScript libraries (§18) |
| `GET/PUT /packages/{id}/nuget`, `POST /packages/{id}/nuget/restore`, `GET/PUT /nuget/sources`, `POST /nuget/sources/test`, `GET /nuget/cache` | NuGet per package and application NuGet settings (§16, §20.2) |
| `POST /code/complete`, `GET /code/snippets`, `POST /packages/{id}/code/check`, `POST /packages/{id}/code/check-step`, `GET /help`, `GET /help/{topic}` | Code editor (§8.2) |
| `POST /runs`, `GET /runs/{id}`, `GET /runs/{id}/events?after=<seq>`, `POST /runs/{id}/cancel`, `GET /runs/suspended`, `DELETE /runs/suspended/{id}`, `POST /runs/{id}/resume` | Runs (§7, §10.3) |
| `GET/POST /sessions`, `GET/DELETE /sessions/{id}`, `POST /sessions/{id}/turns` | Sessions (§11) |
| `GET /secrets/status`, `POST /secrets/unlock`, `POST /secrets/lock` | Master password (§12) |
| `/library/…` | Library of configurations and templates (§12) |
| `GET /workspace`, `POST /workspace/open`, `POST /workspace/migrate` | Workspace (§13.5) and migration of the flat workspace |
| `GET/POST /plugins`, `DELETE /plugins/{id}`, `POST /plugins/rescan`, `POST /plugins/files`, `GET /plugins/repo`, `DELETE /plugins/repo/{id}/{version}`, `GET /plugins/{id}/prompts[/{name}]` | Plugins (§25.10) |

Runs: `POST /runs` takes `{ package, source?: working|saved, document?, input, context? }` → 202 `{ runId }`;
`GET /runs/{id}` → `{ runId, workflow, packageId, status, startedAt, finishedAt?, result?, error?, errorType?, suspension?, resumedFrom? }`;
`POST /runs/{id}/cancel` → 202 `{ runId, status }`; `GET /runs/{id}/events` is SSE, event `run`, `id:` = `seq`, replay with
`after` or `Last-Event-ID` (`after` wins).

Errors: `{ "error": "message" }`, plus `errors` on a 422 and a machine-readable `code` where the client has to tell cases
apart, with 400/403/404/409/410/413/415/422/423. Loopback only, allowed `Host`, `CrossSiteGuard`, CSP and mandatory JSON
(`Samples/WorkflowDesignerWeb/Hosting/WebSecurity.cs`).

The routes of the flat workspace that existed before packages (`/workflows` except `to-yaml` and `from-yaml`,
`/environment`, `/schemas`, `/prompts`, `/tools`) answer 410 with `{ error, code: "gone", replacement }`, the route that replaced
them (`Samples/WorkflowDesignerWeb/Api/LegacyRoutes.cs`).

## 7. Execution events

```ts
interface RunEventDto {
  seq: number; runId: string; ts: string;
  type: 'run.started' | 'run.completed' | 'run.failed' | 'run.cancelled' | 'run.suspended' | 'run.resumed'
      | 'step.started' | 'step.completed' | 'step.progress' | 'step.timeout' | 'step.retry'
      | 'branch.started' | 'branch.completed' | 'llm.response' | 'tool.started' | 'tool.completed' | 'log';
  stepId?: string;            // the step's id (the last segment of the StepPath; ids are unique)
  stepPath?: string;
  level?: 'info' | 'warning' | 'error';
  message?: string;
  data?: Record<string, JsonValue>;  // step.completed: success, durationMs, error, errorType?, model?, tokens?, costUsd?;
                                     // llm.response: model, provider, finishReason, tokens, promptTokens, completionTokens, costUsd, toolCalls, contentLength
}
```

Each run has its own `EventChannel`; the mapper (`RunEventMapper`) is generic (no domain phases or reports). Streaming chunks
are discarded and `step.completed` only copies figures, never the result.

**What the code of a step tells the run (§14.8).** Two kinds of event come from the author's code, both with `stepId` = the step:
`log` (what the code writes to its log: a `ScriptStep`'s `log()`/`console.*`, `data.source = "script"`, message `[ScriptStep <id>] <text>`; a
`CSharpStep`'s `call.Log(...)`, `data.source = "csharp"`, message = the text; `level` `info` | `warning` | `error`; nothing below Information)
and `step.progress` (a `StepProgressEvent`: a script's `progress(message, current?, total?)`, a C# body's `call.Progress(...)` /
`call.ProgressAsync(...)` or its own `call.Context.SendEventAsync(new StepProgressEvent { … })`; `level` `info`, `message`,
`data = { eventType, current, total }`; no `stepPath`).

## 8. Frontend: organization

Guideline: small components that do not mix data, state and presentation (target ~150 lines; a few, such as
`HookCodeDialog.tsx` and `HooksGrid.tsx`, are larger). Layers that only depend downward:

```
src/
  app/            App.tsx (shell and composition), providers.tsx, DesignerLayout (centre + single side panel), SideColumn
  api/            client.ts, sse.ts, types.ts          (the only layer that calls fetch), plus the in-memory mock API (mock*.ts)
  domain/         pure types and functions: documentTree, documentToGraph, graphEdits, ids, layout, commonFields, hookStub…   (no React)
  state/          workflowReducer (with undo/redo), runReducer, packagesReducer, contexts and hooks useWorkflow/useCatalog/useEnvironment/useRun/usePackages/…
  features/
    canvas/       WorkflowCanvas, nodes/StepNode, nodes/ContainerNode, nodes/LaneNode, edges/SequenceEdge, CanvasToolbar, CanvasContextMenu
    palette/      StepPalette
    inspector/    Inspector, StepInspector (tabs Properties/Hooks), grid/ (PropertyGrid, HooksGrid), fields/* (String, Number, Boolean, Enum, StringList, IntList, StringMap, Json, Code, Prompt, Profile, Tools, ScriptNames)
    environment/  EnvironmentPanel (configuration of the open package), ProvidersEditor, ProfilesEditor, SchemasEditor, PromptsEditor, TimeoutsEditor, McpEditor, StorageEditor…
    runs/         RunPanel, RunInputEditor, EventLog, useRunController, session/ (§11)
    packages/     PackageMenu (new, open, save, save as, import, export, rename, close, delete), PackagePrompts
                  (409 conflict, recover, trust), MigrationBanner, SecretsLock (lock and master password), SecretsBanner
    workflows/    ValidationIndicator, YamlPreview, YamlImportDialog
    library/      LibraryView (Configurations and Templates tabs), ConfigLibraryActions (save as and apply a configuration)
    templates/    TemplateDialogs (insert a template with parameters and «Guardar como plantilla…» (Save as template); mounted by the app)
    plugins/      PluginsView and the plugin install and trust dialogs (§25)
    settings/     application settings (NuGet sources, §20.2)
    workspace/    WorkspaceControl (§13.5)
  shared/         ui/ (Button, Panel, Tabs, Field, Dialog…), hooks/, code/ (CodeEditor: CodeMirror 6 loaded separately, pure completion sources)
```

Designer layout: canvas with a bottom panel (Execution | YAML) and, on the right, **a single resizable side panel** with
two **tabs**, «Pasos» (Steps, `palette`) and «Inspector» (`inspector`), one visible at a time (both stay mounted; the inactive one is
`hidden`). The whole column folds into a rail with one vertical label per tab. The active tab, folding and width are stored in
`localStorage` (`workflowDesigner.sidePanel.v1`, optional); selecting a step (not adding one from the palette) switches to
«Inspector». The composition lives in `app/` (`DesignerLayout`, `SideColumn`, `useSidePanel`); the features do not know about it.

### 8.1 Inspector and multiple selection

- **Selection.** `useWorkflow().selectedIds` is everything selected (the primary `selection` included): the Ctrl/Cmd+click set
  (`multiSelection`), else the Shift+click sibling range (`rangeSelection`), else the primary alone. Ctrl/Cmd+click toggles a step
  (`actions.selectStepsToggle`); the box (Shift+drag on the background) replaces the set (`actions.selectSteps`, the last id is the
  primary). Edits prune the dead ids from the set but do not empty it.
- **Inspector with two inner tabs**, «Propiedades» (Properties) and «Hooks» (`shared/ui/Tabs`, `aria-label` «Secciones del Inspector», id prefix
  `inspector`; the side tabs are «Secciones del panel lateral», prefix `side`). Only the active panel is mounted. «Propiedades» =
  header (`StepHeader`, `TemplateOriginNote`), validation errors, «Estructura» (Structure: inputSchema/outputSchema), `PropertyGrid`, the
  «Compilar» (Compile) button with the C# diagnostics, and `ContainersSection`. «Hooks» = `HooksNotes` (empty server list, retries warning) +
  `HooksGrid`. `PropertyRow` is still used by `ParametersForm` (package parameters).
- **Grids** (`inspector/grid/`): generic, they know neither steps nor the document. `PropertyGrid(fields, values[], onChange(name,
  changes[{index,value}]), context, …)`: categories «Obligatorias» / «Opcionales» / «Con valor por defecto» / «Otras» (required, optional,
  with a default, other), filter, draggable divider (the percentage is remembered in `workflowDesigner.inspectorSplit.v1`), description bar
  of the focused row (sticky at the bottom of the panel), bold = some step has a value different from its default, «Quitar» (Remove),
  keyboard (↑↓ Home End, Enter, Esc). `HooksGrid(slots, registered, schemas, values[], onChange(changes[{index,patch}]), …)`: a row per slot
  whose select offers only the hooks with the slot's signature (text equality, `sameSignature`; delegate variance is not offered), and
  expandable `validators` / `resultValidators` rows. The pure part of multi-editing is `src/domain/commonFields.ts`.
- **Two columns, one line per row; complex properties in a dialog.** **Simple** kinds are edited in the cell: `string` (one line),
  `number`, `boolean` (checkbox; double click on the row toggles it), `enum` and `profile` (selects; double click on the row moves to
  the next value). **Dialog** kinds (`usesDialog`, `grid/summary.ts`): `text`, `code`, `prompt`, `stringList`, `intList`, `stringMap`,
  `tools`, `scriptNames`, `json`. Their cell shows a read-only **summary** (`3 tools`, first line of the code/prompt with «…»,
  `{…} 4 claves` (keys), `[a, b, +2]`, `«name» (plantilla)` (template); empty = dim «(vacío)» (empty) or the default marked
  «(por defecto)» (default); mixed = «(varios valores)» (several values)) and a small **«…» button** (`aria-label` «Editar <name>»,
  it is the `label for` target) that opens `PropertyDialog`; double click on the row does the same. The dialog (`EditDialog`,
  rendered in a portal on `body` so its keys and focus never reach the grid) reuses the field component of `FIELD_COMPONENTS` (or of
  `editors`) over a **copy** of the value: **Accept writes once** (one undo step, also with several steps), Cancel / Esc / × discard,
  Accept is disabled while an editor holds an unwritable value (`aria-invalid`, e.g. malformed JSON, repeated map key). With differing
  values the dialog warns, starts empty and writes nothing unless something is touched. Keyboard: Enter / F2 on a row enter the cell
  editor of a simple row and open the dialog of a complex one; Esc reverts a simple row; ↑↓ Home End as before. When the package is
  not trusted the server gives no tools (`useTools().trustRequired`): `FieldContext.toolsTrust` makes the tools dialog show
  `TOOLS_TRUST_MESSAGE` with a «Confiar…» (Trust…) button (`ensureTrusted`) instead of «No hay tools disponibles» (no tools available),
  and the tools summary says so while empty. The «Línea N» (Line N) button of the compiler diagnostics opens the `code` dialog and
  selects the line.
- **Hooks rows.** `HooksGrid` has the same two-column rows. A slot row = name | select of the hooks with the slot's
  signature | «…» | «Quitar»; **«…» and a double click on the row open `HookCodeDialog`** (`inspector/HookCodeDialog.tsx`, passed to the
  grid as `codeDialog`; Enter / F2 on a slot row still enter the select). `validators` / `resultValidators` are rows with a summary
  («2 validadores», 2 validators) + «…» that opens a dialog with the sortable list (a copy; Accept writes once); each name that comes
  from the package's code has a «Código» (Code) button that opens `HookCodeDialog` on it.
- **`HookCodeDialog`.** C# hooks are declared in `csharp/shared.cs` with `[Hook]`, `[Validator]`, `[ResultValidator]` and registered as
  `Class.Method` (§15.6); slots that accept JavaScript can also take a function of a package library (§18.8). A slot with a hook of the
  package's unit (`source` starts with `unit:`) opens the editor of `shared.cs` with the cursor and scroll on the method (`findHookLine`).
  A hook of another origin (host, plugin, DI) shows its signature, origin and description read-only. A free slot (or a name no longer
  registered) gets a **stub**, inserted when the dialog opens (§14.7 «The code dialog»): method name
  `<StepId>_<Slot>` (unique in the unit; `Steps` with several steps), inserted in `public static class Hooks` (or appended in a new one;
  `insertStub` skips strings/comments when finding the closing brace). The accept button reads «Aceptar y enlazar» (Accept and bind)
  when something was created, «Guardar y cerrar» (Save and close) when only edited, «Cerrar» otherwise; it saves `shared.cs`
  (`persisted(saveSharedCSharp)`, `useHooks().refresh()`, `refreshTrust()`) and binds `Hooks.<name>` to the slot (to every selected
  step). Errors of the unit (`useHooks().diagnostics` + `useValidation().remote`, file `csharp/shared.cs`) are listed in the dialog.
  Editing is locked, with a visible notice of the reason and the action on top of the dialog (§14.7), when no package is open, when it
  is read-only (`current.readOnly`) or, for C#, when it is not trusted («Confiar…» opens the trust dialog). An already trusted package
  stays trusted after the edit (`PUT /csharp/shared` records the new hash), so this never dead-ends.
- **How the stub is generated.** The server describes each slot structurally: `HookSlotDto` carries `returnType`, `parameters[{type,name}]`,
  `unitCompatible` and `header` (`Samples/WorkflowDesigner.Core/Engine/HookStubs.cs`, called from `StepCatalog`). It reads the delegate
  of the `StepHooks` property by reflection (`Invoke` of the generic definition, with nullable annotations from `NullabilityInfoContext`
  and tuple names from `TupleElementNamesAttribute`) and writes C# keywords, tuples `(IStepResult? Result, string? Error)` and
  `global::Ns.Type` for namespaces the unit does not import (its global usings, mirrored from `CSharpUnitCompiler.Usings`).
  `HookSignatures.Describe` (the text) drops all of that, so it is not enough. A client that gets a server without these fields falls
  back to `shapeFromSignature` (Func / Action / HookAround from the text), see `src/domain/hookStub.ts`. The body (`stubBody`) is
  `return Task.CompletedTask;` for a `Task` method (every around slot is written in its after form, `Task Name(TArgs args)`, §14.6),
  `return next();` only for an old `HookAround` shape a server without `signatures` describes, nothing for `void` and
  `throw new NotImplementedException();` otherwise. JavaScript stubs and validator stubs: §14.7.
  On insertion the client rewrites every `global::Ns.Type` of the stub as `Type` and adds the missing `using Ns;` after the usings at
  the top of `shared.cs` (`importNamespaces`, `missingUsings`), so the body can also name those types
  (`ToolLimitDecision.FinalAnswer(...)`). A `using` only resolves names: the assembly must still be referenced by the unit.
- **Host references of the unit (LLM slots).** The types of the LLM slots (`LlmStepHooks`: `BuildMessageArgs`, `ToolLimitArgs`,
  `ToolLimitDecision`, `LlmRequest`...) live in `AITaskAgent.Extensions.Llm`, which the framework's allowlist (`UnitReferences.Allowed`)
  does not include. The designer adds it without touching the framework: `Samples/WorkflowDesigner.Core/Engine/UnitHostReferences.cs` is a
  closed list of host assemblies (only that one; ASP.NET, `System.Diagnostics.Process`, `System.Net.*`, `System.Console` stay out),
  passed to every unit as `CSharpCompileOptions.AdditionalReferences` by `PackageUnits` (with or without NuGet packages; NuGet never
  resolves `AITaskAgent.*`, so they do not overlap), and `HookStubs` counts those assemblies as reachable, so `unitCompatible` is true
  for every slot of the built-in steps. The files are the host's own assemblies (`UnitHostReferences.Files()`). The unit's load context
  does not load them again: `UnitLoadContext.Load` returns null for any assembly the host declares shared
  (`CSharpCompileOptions.IsSharedAssembly`; default only `AITaskAgent.*`), so the reference falls through to the default context whatever
  its file name, and the hook binds (without that, `Delegate.CreateDelegate` returns null and the cast throws `InvalidCastException`).
  `PackageUnits` passes `SharedAssemblySet.HostWins` (shared by name **and** present in the host), the same rule the NuGet resolver and
  `IsolatedLoadContext` use. The set is the built-in one (`AITaskAgent.*`, `Newtonsoft.Json`, `NJsonSchema*`, `Microsoft.Extensions.*`,
  platform) plus `sharedAssemblies` of `settings.json` (`"Acme.*"`/`"Acme."` prefix, other = exact name), loaded once at start-up by the
  Web and the CLI via `SharedAssemblySet.Configure`; a change needs a restart. "Whatever the process has loaded" is deliberately not the
  criterion: it depends on load order and host, and would overrule a package's own version of a dependency. Tests: `HookStubCompileTests`
  (the stub of every slot, as written and with usings, compiles and binds; an LLM hook of the unit runs in a run; `Process`,
  `HttpClient`, `Console` still do not compile).
- **One step.** Header with id (rename), «Eliminar step» (Delete step), structure, containers. **Several steps** (`selectedIds.length > 1`):
  header with the count of selected steps (`MultiHeader`: ids and types) and, in the grids, the **intersection**: properties with the same
  name and field kind in every step (`commonFields` over `schemaToFields(type.parameters)` plus `unknownFields`, as the single
  form does) and the hook slots with the same name and signature (`commonSlots`; `validators` / `resultValidators` only if every
  type admits them). A cell whose values differ shows «(varios valores)» and is only edited on activation (it starts empty and
  writes to all). Rename, delete, structure, containers and `TemplateOriginNote` are single-step only. No selection: the
  workflow settings («Selecciona un step para editarlo.», select a step to edit it).
- **One undo step per multiple edit.** `actions.updateSteps(patches: {id, patch}[])` (reducer `updateSteps`) applies the `StepPatch`
  of every step inside one `commit`, so it is one history entry, and it is atomic (if one patch fails nothing is applied and
  `lastEditError` carries the message). It is meant for property/hook patches: the reducer does not follow `patch.id` renames in the
  multiple selection for it. With one step the inspector uses `updateStep`.
- **Canvas behaviour with the selection box.** (1) The selection box also selects the edges between the boxed steps; the resulting
  `onEdgesChange` would call `select(null)` and empty the box result, so `onEdgesChange` is ignored while a box is in progress.
  (2) Shift+mouse-down would extend the native text selection of the page under the box: `preventDefault` on shift+mouse-down in the
  canvas. (3) After a box, xyflow's `nodesselection-rect` would swallow clicks on the selected steps: it is kept as a frame with
  `pointer-events: none` (dragging a selected node already moves the set).
- **Not implemented:** double-click to create a C# stub, «add without replacing» in mixed hook lists, delegate variance in the signature
  filter.

### 8.2 Code editor

Every place where code is edited uses one component, `shared/code/CodeEditor` (`language: 'csharp' | 'javascript' | 'json' | 'yaml' | 'text'`,
`value`/`onChange`, `readOnly`, `disabled`, `rows`, `placeholder`, `completions`, `diagnostics`, `jsonSchema`, plus the `id`/`aria-*` that `Field` gives).

- **Library: CodeMirror 6**, not Monaco. Reasons: size (Monaco is several MB plus web workers that Vite must bundle and serve), no workers,
  theming by CSS variables (the editor theme and the `HighlightStyle` only use `tokens.css` variables, so light/dark follow `data-theme`
  and `prefers-color-scheme` with no code; `--code-*` tokens for syntax colours in the three theme blocks), keyboard accessibility (Tab
  indents, **Escape then Tab within 2 s moves the focus out**, CodeMirror's own `tabFocusMode`; with the completion list open, Escape only
  closes the list and does not cancel the enclosing `<dialog>`), and it mounts in jsdom. The `@codemirror/*` and `@lezer/*` packages are
  pinned to exact versions in `ClientApp/package.json` (`legacy-modes` provides C# through `clike`).
- **Lazy and offline.** `CodeEditor` (main bundle) renders a monospaced textarea (Tab indents, Escape releases Tab) until
  `loadCodeMirror()` (`import('./CodeMirrorEditor')`, a separate chunk served from `wwwroot`, not preloaded) resolves; a failed load keeps
  the textarea. If the textarea had the focus, the caret moves to the editor when it mounts. The CodeMirror chunk is fetched the first time
  an editor opens.
- **Contracts free of CodeMirror.** `shared/code/types.ts`: `CodeCompletionSource = ({ text, pos, explicit, signal }) => { from, to?, options,
  validFor?, filter? } | null` (or a promise of it) with `CodeCompletion { label, type, detail, info, snippet, apply, boost }`;
  `CodeDiagnostic { line, column?, endLine?, endColumn?, severity, message }` (1-based, what the server already returns). The sources are
  pure functions over text and caret (tested without a browser); consumers memoize them (CodeMirror identifies a source by identity):
  - **JavaScript** (`completion/scriptGlobals.ts`): the globals the worker defines (`ScriptRunner.Bootstrap` and `ScriptBundle.WrapStep`):
    `input`, `context.get/set`, `log`, `progress`, `console.log/info/warn/error/debug`, `hash.sha256/sha1/md5`, `base64.encode/decode`,
    `uuid.v4`, `date.format/parse`, `path.join/normalize/basename/dirname/extname`, `require` (the package's library names inside
    `require('…')`), `host.<ns>.<fn>` from `GET /api/script/catalog` (flagged when this host would not grant it), `nextStep`; each with an
    `info` (in Spanish, like the rest of the UI) saying what is a copy and what writes. A library (`scripts/<name>.js`) has no `input` and
    gets `module`/`exports`; a JavaScript hook gets `args`. `@codemirror/lang-javascript` adds keywords, snippets and local variables.
  - **C#** (`completion/csharpStatic.ts`, `csharpSource.ts`): keywords, a few snippets and, in a `CSharpStep` body, `call` with the members of
    `StepCall`; with a backend, `POST /api/code/complete` (Roslyn over the package's unit, [Core API](core-api.md) «Code editor»)
    is asked at the start of a word or after a dot (aborted when the user keeps typing); after a dot the server's symbols win, elsewhere
    they are merged with the static words; a failure or `timedOut` leaves the static list. In `csharp/shared.cs` the list also offers
    `validator` / `resultValidator` (`GET /api/code/snippets`) and `hook <slot>` for every slot of the catalog: the stub of
    `domain/hookStub.ts`, which starts with the server's `HookSlotDto.header` (the parameter header; single source `Engine/HookDocs.cs`,
    see «Deviations and backend of the code editor»); the header is also the `info` of those entries. `state/codeAssist.ts`
    (`useCSharpCompletion(stepId | null)`, `useTemplateCompletion`, `sharedSnippets`) wires them to the API, the open package and the
    catalog, and works without providers (static only).
  - **JSON** (`completion/jsonSchema.ts`): a tolerant cursor scanner gives the path and whether a key or a value is being written; keys
    come from `properties` (required first, with type and description), values from `enum`/`const`/`default`/boolean/null; `$ref` `#`,
    `#/definitions/…`, `#/$defs/…`, `items`, `additionalProperties`, `anyOf`/`oneOf` are followed. Inside a closed string (`"ti|"`, quotes
    auto-closed) the source filters itself and replaces the whole string (`filter: false`). Lint: syntax errors at their offset (a small
    parser with positions) and, with a schema, warnings for type, `required`, `enum` and `additionalProperties: false`. Schemas used: the
    property schema of a `json` field (`FieldDescriptor.schema`), the run input (first step's `inputSchema`, `RunInputEditor`) and a
    draft-07 subset metaschema (`JSON_SCHEMA_META`) in the Schemas tab.
  - **Templates** (`completion/templates.ts`): only inside `{{ … }}`: `input`, `context` and `context.<key>` for the keys the open workflow
    writes or reads (`context.set/get('k')` in scripts, `call.Set/Get("k")` in C#, `{{ context.k }}` elsewhere; lowercased like
    `PromptTemplateResolver`). Free text highlights `{{ … }}` and does not auto-close quotes.
  - **YAML**: syntax errors from the error nodes of the Lezer tree.
- **Server diagnostics as marks**: the step's code errors of the last «Validar» (Validate; `codeLine`/`column`; C# compiler and
  `script_syntax`) through `FieldContext.code.diagnostics`; the unit's errors in the `shared.cs` editors; `scripts/<name>.js` errors in the
  library editor. The «Línea N» buttons (`CSharpDiagnostics`, also for a ScriptStep's `script`) use `revealLine`, which moves the CodeMirror
  selection through a handle registry (`shared/code/registry.ts`, so the main bundle does not import CodeMirror) or, with the fallback,
  the textarea. The hook and validator dialog also checks the text that is not saved yet («Comprobar», Check: on demand and 1 s after
  typing stops, `POST /api/packages/{id}/code/check`) and marks its problems; a locked editor (`readOnly`/`disabled`) stays focusable and
  readable, and the dialog always says why it is locked and what unlocks it (§14.7).
- **Where it is used.** Inspector: `CodeField` (`script` of ScriptStep, `code` of CSharpStep, any `x-editor: code:*`; named by the property
  in the grid dialog), `JsonField`, `PromptField` (inline prompt with template completion), «C# del paquete» (the package's C#,
  `SharedCSharpSection`), `HookCodeDialog`, «Librerías JS» (JS libraries, `ScriptsSection`). Configuration: Schemas (JSON + metaschema),
  Prompts (text + templates), a profile's SystemPrompt, plugin prompts (read-only). Run: input (JSON + input schema), initial context
  metadata (JSON). «Importar YAML» (Import YAML). **Not using it:** `ResponseEditor` (JSON *or* plain text by design), descriptions, the
  chat message box, stop sequences and key/value editors (not code), and the read-only `YamlView` (a viewer with its own highlighter).
- **Language of a code step.** «Lenguaje del código» (code language: JavaScript | C#; `CodeLanguageSwitch`, a radio group with arrow keys in
  «Propiedades» of one `ScriptStep` or `CSharpStep`, shown when the catalog has both). There is no `language` key: the language **is** the
  step type, already in the document and the YAML, kept by the layout (positions are by id) and validated by the Core against the catalog.
  Switching is one `updateStep` patch (`domain/codeLanguage.ts`, one undo step): `type` changes, the code moves between `script` and `code`
  commented line by line under a minimal valid body (`return call.Ok(call.Input.Value);` / `return input;`), properties the target type
  does not declare are removed and listed, hooks, validators and schemas stay (both types derive from `StepBase`). Hooks are C#
  (`csharp/shared.cs`) or, for the slots that accept it, JavaScript functions of a library (§18.8); validators and result validators can
  also be JavaScript functions of a library, `js:<library>.<function>` (§18.7).
- **Tests.** `shared/code/CodeEditor.test.tsx` mounts the real CodeMirror in jsdom (`Range.getClientRects` stubbed): label association, C#
  highlighting, external value changes, read-only, server diagnostics plus JSON syntax marks, `revealLine`, a custom source reaching the
  completion state, Tab indents but Escape+Tab does not trap the focus, and the fallback/load handover. `completion/completion.test.ts`
  covers the pure sources. Everywhere else `src/test/setup.ts` mocks `loadCodeMirror` with a promise that never resolves, so screen tests
  exercise the real fallback textarea (same label, `data-language`, Tab/Escape). Also `domain/codeLanguage.test.ts`,
  `Inspector.language.test.tsx`, `state/codeAssist.test.tsx` and the header in `hookStub.test.ts` / `Inspector.hookCode.test.tsx`.

Contracts between layers (all features consume them; `state/` defines them; the members listed are the main ones):

- `useWorkflow()` → `{ document, layout, selection, selectedIds, rangeSelection, dirty, errors, legacyDependsOn, executionOrder, canUndo, canRedo, fileName, lastEditError, actions, inspectorActions }`, with
  `actions`: `addStep(tag, parent?, index?, at?)`, `insertStep(step, parent?, index?, at?)`, `insertSteps(steps, parent?, index?, at?)` (templates: a single undo
  step), `selectRange(id)` (Shift+click: consecutive siblings), `removeStep(id)`, `updateStep(id, patch)`, `updateSteps(patches)` (several `updateStep`
  as one undo step), `moveStep(id, newParent?, index?)`, `connect(from, to)` (reorders: `to` goes right after `from` in its list) /
  `disconnect(from, to)` (always rejected: edges are not deleted), `normalizeOrder()` (YAML with `dependsOn`),
  `setDirection('TB' | 'LR')`, `arrange()`, `setPositions(positions)`, `setViewport(viewport)`, `toggleCollapsed(id)`, `setName(name)`,
  `addSlot` / `removeSlot` / `renameSlot` (cases of a map container), `select(id | null)`, `selectStepsToggle(id)`, `selectSteps(ids)`,
  `undo()`, `redo()`, `load(doc, layout, options?)`, `markSaved(fileName?)`, `renameFile(fileName)`, `clearEditError()`.
- `usePackages()` → `{ list, current, dirty, prompt, open(name), create, importZip, save(), saveAs, rename, close, remove, reload, exportZip, exportYaml, ensureTrusted, persisted, refreshTrust, … }`
  (§12): `current` is the open package (`{ id, name, editId, readOnly, lockedBy?, trust }`) and `dirty` covers the document, the
  working copy and the drafts of the configuration panel. `useWorkflow().fileName` is the name of the open package.
- `useCatalog()` → `{ steps, byTag, plugins, pluginProblems, serviceTypes, timeoutDefaults, loading, error, containerSpecs, reload }`.
- `useEnvironment()` → `{ hasPackage, environment, schemas, prompts, profiles, loading, error, reload, saveEnvironment, load/save/deleteSchema, load/save/deletePrompt, listProviderModels? }`.
- `useRun()` → `{ status, runId, stepStates: Record<stepId, { state: 'idle'|'running'|'suspended'|'ok'|'failed'; durationMs?; error?; errorType?; tokens?; costUsd? }>, events, totals, error, errorType, reconnecting, suspension, resumedFrom, suspended, start(input, context?), attach(runId), resume(runId, response), discardSuspended(runId), cancel(), reset() }` (`status` includes `suspended`; see §10.3).
- `useTools()` → `{ tools, loading, error, trustRequired, trustMessage }` (`GET /api/packages/{id}/tools`).

## 9. Conventions

- New code follows the style of its neighbours: C# with brief XML comments and names in English; frontend with strict
  TypeScript, reducers and hooks.
- Each piece comes with its tests (xUnit; Vitest on the frontend). Where the build departs from a contract, the departure is
  recorded in a «Deviations» section of this document.
- Tests never call a real LLM: `ScriptStep` and LLM test doubles are enough.
## Deviations

Implementation notes: where the code refines or departs from the contract of the sections above. The SPA's interface is in
Spanish, so UI labels are quoted as they appear, with an English gloss.

### Frontend: foundations (`ClientApp`)

- **`branches` of ParallelStep is a list, not a map.** `ParallelStep.Branches` is `List<IStep>`
  (`AITaskAgent.Core/Steps/ParallelStep.cs:51`) and in the YAML each element is a branch. The catalog and the frontend treat
  it as `kind: 'list'`; the only map container is `cases` of SwitchStep.
- **Field `execution` in `ContainerSpecDto`** (`'sequential' | 'parallel'`, default `sequential`), so that the canvas does not
  chain the elements of `branches`. The catalog emits `parallel` only for `ParallelStep.branches`.
- **`x-editor` hint in `parameters`**: a JSON Schema extension the inspector reads to pick an editor. The catalog emits
  `code:javascript` (`script` of ScriptStep), `script-libraries` and `script-host` (its `uses` and `allow`), `code:csharp`
  (`code` of CSharpStep), `template` (`userPrompt`/`systemPrompt` of LlmStep), `tools` (`tools` of LlmStep) and `seconds`
  (`timeout`, §13.3). Template parameters may carry `profile` (or the former `role`) and `prompt` (§12).
- **Tags carry the `Step` suffix**: `GroupStep`, `LoopStep`, `ParallelStep`, `SwitchStep`, `BreakStep`, `ExecStep`,
  `SuspendStep`, `LlmStep`, `ScriptStep`, `CSharpStep` (`[StepTag]` attributes).
- **The configuration keeps the PascalCase keys of the `AITaskAgent:LlmProviders` section** (`Providers`, `Profiles`,
  `DefaultProfile`, `FallbackProviders`, and inside them `ServiceType`, `BaseUrl`, `ApiKey`, `Provider`, `Model`, ...): the API
  is camelCase except for the configuration object, which travels as the file is (`EnvironmentDto` in `src/api/types.ts`).
- **Layout positions are relative to the canvas parent node** (as in xyflow): a step inside a container stores its position
  relative to the container, or to its lane when the container has several slots or a map.
- **`useWorkflow()` beyond §8**: `fileName`, `dirty`, `lastEditError`, `lastEditSource`, `legacyDependsOn`, `executionOrder`,
  `inspectorActions`, and the actions `insertStep`, `insertSteps`, `connect`, `disconnect`, `normalizeOrder`, `setViewport`,
  `toggleCollapsed`, `setDirection`, `arrange`, `setPositions`, `setName`, `addSlot`, `removeSlot`, `renameSlot`, `selectRange`,
  `markSaved`, `renameFile` and `clearEditError`. `addStep`/`insertStep`/`insertSteps` accept an optional `index` and an optional
  drop point `at`; `load(document, layout, { fileName?, dirty? })`. `useEnvironment()` exposes `profiles`, `reload`,
  `saveEnvironment`, `loadSchema`/`saveSchema`/`deleteSchema` and `loadPrompt`/`savePrompt`/`deletePrompt`. `useRun()` adds
  `runId`, `totals`, `error`, `errorType`, `reconnecting`, `attach`, `resume`, `discardSuspended` and `reset`; its `status` is
  `idle | starting | running | suspended | completed | failed | cancelled`.
- `Samples/WorkflowDesignerWeb/wwwroot/` (the output of `npm run build`) is ignored by the root `.gitignore`.

### Core (`Samples/WorkflowDesigner.Core`)

Real API in [`core-api.md`](core-api.md).

- **`branches` is a list** with `execution: 'parallel'`; every other container carries `execution: 'sequential'`.
- **Prompts are `.md` files**: the framework's `FileTemplateProvider` loads `<name>.md`.
- **`stepId` = `StepName`, not the last segment of `StepPath`** (§7): the framework's `StepPath` of a step event is the path of
  the step's parent. The Core emits `stepPath` = parent path + `/` + id (format in `core-api.md` §6).
- **The configuration is PascalCase**, as the `AITaskAgent:LlmProviders` section that the Core passes to the engine. Stored keys are
  masked as `********`.
- **`POST /runs` compiles before returning the `runId`**: a workflow that does not compile throws `WorkflowValidationException`
  (422 with `errors`) instead of creating a failed run.
- **Validation may need several rounds**: the framework's factory stops at its first error. The designer's own checks (ids,
  schemas, profiles) are reported together, and if any of them fails nothing is compiled.
- **Emitted YAML** does not keep comments; `yes`/`no`/`on`/`off` are written without quotes because the engine reads YAML 1.2 core
  (`on:` is a SwitchStep key).
- **LLM services**: the Core registers the `ServiceType` values it knows (`openai`, `openrouter`, `azure-openai`, `gemini`,
  `claude-code`); any other service goes through `WorkflowDesignerOptions.ConfigureEngineServices`, which runs after the Core's
  registrations.

### Frontend: canvas and palette (`features/canvas`, `features/palette`)

- **Dragging a step only changes its position**: while the drag lasts the position lives in the canvas's local state
  (`useNodeDrag`), so the box and its arrows follow the cursor; on drop `positionsOnDrop` snaps it and `setPositions` stores it
  (one undo step). Order and container membership never change by dragging: they change from the context menu or the inspector
  (details in «Frontend: compact boxes, free positions with snap on drop»).
- **Accessible nodes**: `aria-label` = step id; simple steps have the role `button`, containers and lanes the role `group`.
- **Pure module `src/domain/placement.ts`**: `absoluteBoxes`, `hostedSlot`, `dropTargetAt`, `resolvePaletteDrop`,
  `topLevelInsertIndex`, `insertionPointFor`.
- **Drop feedback**: only the host container or lane is highlighted (`is-drop-target`) while a palette piece is dragged over the
  canvas. A palette piece goes to the end of the host's list; at the root it goes after the selected root step.
- `src/app/App.test.tsx` imports `features/canvas/test/setupCanvas.ts` (jsdom stubs that xyflow needs).

#### Canvas context menu and Alt+Arrow shortcuts

- **Right click on a step** (`CanvasContextMenu.tsx`, pieces in `contextMenuParts.tsx`): «Subir» / «Bajar» (move up / down),
  «Mover a…» (move to…, a submenu with the valid slots), «Sacar del contenedor» (move out of the container), «Duplicar»
  (duplicate), «Eliminar» (delete) and, on containers, «Plegar» / «Desplegar» (fold / unfold), «Seleccionar contenido» (select
  contents) and «Añadir paso aquí» (add a step here, one entry per slot); also «Insertar después de…» (insert after…) and
  «Guardar como plantilla…» (save as template). With several steps selected only the template item is offered. **Right click on
  the pane**: «Ordenar» (arrange), «Ordenar en vertical (arriba → abajo)» / «Ordenar en horizontal (izquierda → derecha)» (the
  current one checked) and «Añadir paso…» (add a step). There is no paste: the app has no step clipboard.
- **Logic in `src/domain/stepMenu.ts`** (pure): `moveByOffset`, `moveDestinations` (excludes the step, its subtree and its current
  slot; includes list slots the catalog declares and the document lacks, which `moveStep` creates; map keys are never invented),
  `moveOutTarget`, `planDuplicate` (ids `<id>_<n>` unique in the whole document, subtree included; the copy carries no
  `dependsOn`). «Mover a…» always appends to the destination list. Every menu entry is one state action, hence one history step.
- **Alt+ArrowUp / Alt+ArrowDown** (`useCanvasHandlers.onKeyDownCapture`): moves the selected step within its list; ignored with
  several steps selected or while typing in a field. It runs in the capture phase so that xyflow does not also move the box.
- **Delete** shares `useCanvasHandlers.requestDelete` with the Delete key (same confirmation for containers with children).


### Web backend and CLI (`WorkflowDesignerWeb`, `WorkflowDesigner.Cli`)

The workflow routes of this section were replaced by the package routes («Web P1b»); what still holds:

- **Workflow reads always return `layout`**: without a layout file (or with an unreadable one) an empty layout arrives
  (`version: 1`, no positions). Nulls are omitted in all responses.
- **Saving a workflow** (`PUT /packages/{id}/workflow`): `layout` is optional (if missing, the saved one is kept), and the document
  does not have to validate (work in progress is saved); validation is a separate route.
- **Errors**: `{ "error": "message" }` plus, on 422s, `errors`. A body that cannot be read is 400, a non-JSON body 415, one that is
  too large 413.
- **JSON is mandatory only when there is a body**: `POST /runs/{id}/cancel` carries none and therefore needs no `Content-Type`;
  `CrossSiteGuard` protects it.
- **`POST /runs/{id}/cancel`** answers 202 `{ runId, status }`, also when the run had already finished; 404 if it does not exist.
  The SSE stream closes when the run ends.
- **SPA build**: the csproj builds `ClientApp` (`npm ci` + `npm run build`) only on `dotnet publish` or with
  `-p:BuildClientApp=true`, so that `dotnet test` never invokes npm.
- **CLI exit codes** (`ExitCodes`): 0 success, 1 validation failed, 2 usage or I/O, 3 run failed, 4 cancelled (Ctrl+C), 5
  `--timeout` elapsed, 6 suspended, 7 approval required (`plugin install` without `--trust`), 70 internal.

### Frontend: integration (`ClientApp`)

- **Navigation with pending changes**: `useHashRoute().navigate(route, { force? })` checks `confirmLeave()` and returns `false` if
  the user stays; external hash changes (back/forward, an edited URL) are reverted with `replaceState`. `usePackageRoute`
  navigates with `force` (automatic sync). The open package registers `useLeaveGuard(..., { navigation: false })`: it only warns
  through the browser's `beforeunload`, because the document survives a change of view.
- **Absent containers**: `insertStep`/`moveStep`/`removeStep` receive the catalog's container specs. Inserting or moving into a
  declared and absent container creates it empty; when a list container empties it is removed, unless it is the only container
  the step declares (body of Group/Loop/Parallel) or it is a map.
- **Origin of edit notices**: `lastEditSource` (`'canvas' | 'inspector'`) and `inspectorActions` in `useWorkflow()`; the canvas
  shows only its own notices and the inspector (`InspectorNotice`) its own.
- **`useRun().reconnecting`** is true while the SSE is cut and resumed; the run summary shows «reconectando…» (reconnecting).
- **`MAX_EVENTS` is 2000** (`state/runReducer.ts`): each event copies the array, so raising it needs a chunked store.
- **Bundle**: the canvas, `YamlPreview`, the configuration panel, the installed-plugins view, the code editor and the mock API are
  loaded with `React.lazy` / dynamic `import()`.

### Frontend: compact boxes, free positions with snap on drop (`features/canvas`, `domain/layout|geometry|freePlacement|placement`)

Positions are free and snap on drop; order and container membership change only through the context menu or the inspector.

- **Compact boxes** (`GRAPH_METRICS`, `domain/layout.ts`): step 108×80 (icon on top, name below in 1-2 lines; tag, full name,
  description and run summary in the native `title`); folded container 40 high (`collapsedHeight`); an unfolded container is as
  large as its content needs, minimum width 230; header 34, lane header 26, padding 14, `rankSep` 44, `nodeSep` 28.
- **Geometry is the saved position plus a derived push.** `layoutDocument` places every list of siblings
  (`LayoutBuilder.placeSiblings`): (1) a box with a saved position keeps it (`layout.positions[id]`, relative to its parent, the
  container or lane, whose content origin is `(padding, header + padding)`; inside a container it is clamped to that origin and the
  container grows to contain it); (2) if no box of the list has a saved position, all are placed with dagre; (3) if only some have
  one, the others are placed with dagre in the free space after them (below the lowest placed box in `TB`, right of the rightmost
  in `LR`); (4) `pushApart` (`domain/geometry.ts`) resolves overlaps: boxes are visited along the main axis and one that overlaps
  an already fixed box moves past it (gap `PUSH_GAP` 20), in cascade. `StepBox.basePosition` is the position before the push.
- **Unfold pushes, fold gives the room back** (derived, never stored): the push is a pure function of the current positions and
  sizes, so unfolding a container shoves whatever it now overlaps down (`TB`) or right (`LR`), nested containers propagate to their
  parent, and folding restores what the user had placed. A box that does not collide is never moved.
- **Drop** (`useNodeDrag` → `positionsOnDrop`, `domain/freePlacement.ts`): the box keeps the dropped position snapped to a 10 px
  grid (`GRID`) counted from the content origin of its parent. If it would cover a sibling (or sit closer than `MIN_GAP` 8 px) it
  goes to the nearest free spot (`placeBox`, `DROP_GAP` 16). **Dropping over an unfolded container does not put the box inside**;
  the box is moved outside it. Siblings without a saved position are pinned where they are. A click without movement emits
  nothing. One undo step (`setPositions`).
- **Entry from the palette or a template** (`usePaletteDrop`, `at`): at the first level the new box is centred on the drop point,
  snapped and moved off its neighbours (`positionsOnInsert`); its place in the order is after the selected root step or at the
  end. Over an unfolded container or lane it goes to the end of that list with an automatic position (`at` is honoured only at the
  first level).
- **Reducer** (`state/workflowReducer.ts`): `setPositions` merges positions and never touches the document; `arrange()` («Ordenar»)
  empties `positions` (every box is recomputed with dagre, order untouched, one undo step); `setDirection(d)` saves `direction` and
  empties `positions`; `moveStep` to another list drops the step's saved position and keeps it when only the index changes;
  `removeStep` drops the positions of the subtree; renaming follows the id. Arrows are the sequence edges of the list order
  (`seq:a->b`), never derived from geometry.
- **Direction** is persisted: `WorkflowLayoutDto.direction?: 'TB' | 'LR'` (absent = `TB`, `layoutDirection(layout)`), C#
  `WorkflowLayout.Direction` (`Workspace/WorkspaceStore.cs`). Toolbar: «Ordenar», «Vertical ↓», «Horizontal →» (`aria-pressed` =
  current). Lanes of a Switch or Parallel are side by side in both directions.
- **Arrows** float (`edges/floating.ts`, `edges/SequenceEdge.tsx`), `ConnectionMode.Loose`. `floatingSides(source, target,
  direction)` depends only on the two rectangles: while the target lies beyond the source on the main axis the arrow leaves the
  far side and enters the near one; only when the boxes overlap on the main axis does it use the cross axis. Edges exist only
  between visible siblings.
- **Inspector** (`features/inspector/ChildList.tsx`): `WorkflowSettings` lists the root steps and `ContainersSection` the slots of
  a container; each row has up/down, «Mover a…» (`moveDestinations`) and remove.

### Frontend: order by the list, without `dependsOn` (`ClientApp`)

The order of the root steps is the order of the YAML list, as inside containers, because mixing steps with and without
`dependsOn` reorders execution (§3).

- **Derived edges**: `documentToGraph` draws `sequence` edges (`seq:a->b`) between consecutive neighbours of the root and of each
  sequential slot; there are no `dependsOn` edges. They are selectable but never deletable.
- **`connect(from, to)`** moves `to` right after `from` in their list (same list; otherwise `lastEditError`). `disconnect` always
  leaves in `lastEditError` how the order is changed, so that the Delete key on an edge gives a notice. `normalizeOrder()`,
  `legacyDependsOn` and `executionOrder` are in `useWorkflow()`; `executionOrder` replicates the engine's rule.
- **Insertion**: clicking or dropping from the palette onto the root adds right after the selected root step, or at the end; with a
  nested step selected, as its sibling right after it.
- **Legacy YAML**: `dependsOn` values are kept on save. The canvas shows a notice (`LegacyOrderNotice`) with the effective order
  and «Normalizar» (normalize: the root is set to the effective order and every `dependsOn` is removed, nested ones included; one
  undo step; rejected if there is a cycle). The inspector shows `dependsOn` only as a read-only note; local validation still flags
  cycles and non-existent or nested ids. Renaming a step updates the `dependsOn` that cite it.

### Frontend: storage, tools and suspension (`ClientApp`, contract §10)

- **Configuration**: tabs «Almacenamiento» (storage) and «Herramientas» (tools) (`StorageEditor`, `ToolsEditor`).
  `features/environment/model/environmentMapping.ts` is the only module that knows the keys. Accepted MCP transports: `Stdio`,
  `StreamableHttp` and `Sse` (`McpIntegration/Configuration/McpServerConfig.cs`). MCP environment variables and headers get the
  same treatment as `ApiKey` (sentinel `********`, `${VAR}` in plaintext). With more than one MCP server the editor shows a
  warning without blocking the save.
- **State**: `useTools()` (`state/tools.tsx`, `GET /packages/{id}/tools`) and, in `useRun()`, `suspension`, `resumedFrom`,
  `suspended`, `resume(runId, response)` and `discardSuspended(runId)`. Run status `suspended` does not count as active (another
  run can be launched); when `run.suspended` arrives, every running step is shown as suspended.
- **`run.suspended` ends the SSE stream** of that `runId` (it is in `TERMINAL_RUN_EVENTS`); resuming creates a new `runId` with its
  own subscription.
- **Discarding a suspension** calls `DELETE /api/runs/suspended/{runId}`.
- **The resumed run** shows the run it came from (`run.resumed.data.resumedFrom`); there is no navigation to the events of the
  previous run.

### Sessions: backend (`WorkflowDesigner.Core/Sessions`, Web and CLI, contract §11)

- **`TurnDto` additions**: `inputTruncated?`/`outputTruncated?` (the saved value is the start of the text, or of the compact JSON,
  as text) and `warnings?` (memory keys that were not carried over, names only). `suspension` is the `SuspensionDto` of `RunInfo`.
- **`title` without turns** is the workflow name; the first `input` replaces it only if no `title` was given on creation.
- **A resumed attempt that fails or is cancelled** does not leave the turn `failed`: `RunManager` keeps the suspended run, so the
  turn goes back to `suspended` with the failure in `error`.
- **`DELETE /sessions/{id}`**: 409 if a turn is in progress; with a suspended one, it discards its run. `?conversation=true` also
  deletes the conversation in the store that `Storage.Conversation` names now.
- **`durationMs`** is the execution time of all the turn's attempts (without the wait in suspension); tokens and cost are summed
  over all attempts.
- **`SessionManager` must be resolved at startup** because it listens to the resumes and discards of `RunManager`: the backend's
  workspace switcher does it, and the CLI in `resume`, `suspended` and `session`.
- **Concurrency**: writes are serialized per session within the process; a backend and a CLI writing the same session at the same
  time = the last writer wins.
- **Example workflow** (`workspace-src/advanced-story/workflow.yaml`): it keeps the last story in `context.lastStory`, prepends
  it to the request in `ReviewStory` and `Questions` with a `ScriptStep` (`reviewContext`, ...), the classifier receives it in its
  system prompt (`{{context.lastStory ?? (none)}}`), and `saveStory` deletes `draft1`/`draft2` from memory with
  `context.set(k, null)`.

### Frontend: sessions in the Result tab (`features/runs/session`, contract §11)

- **Default mode = session**; «Ejecución única» (single run: JSON input, initial context, suspended runs) remains.
- **`useRun().attach(runId)`** follows a run created by the server with the same reducer as `start`/`resume` (it replays the
  events and follows the new ones).
- **The server is the source of truth**: after starting a turn the session is requested and `attach` is called; when the followed
  run ends or suspends, the session is requested again. A resume is recognised by `run.resumedFrom`.
- **Turns use the saved package** (`POST /sessions/{id}/turns` only carries `input`): with unsaved changes a warning is shown next
  to the message box.
- **Message box**: if the first step's `inputSchema` has a single mandatory text property, a textarea is used and
  `{ <property>: text }` is sent; otherwise the JSON editor, with Ctrl+Enter.
- **Deleting a session** offers the history only or history and conversation (`?conversation=`); it is disabled only with a
  `running` turn. The last session used is remembered per package id in `localStorage`
  (`workflowDesigner.lastSession.<id>`).
- **Viewing the events of a past turn** follows its `runId` (SSE replay); for a resumed turn only the last attempt can be reached.

### Core P1a: packages (`Samples/WorkflowDesigner.Core`, contract §12)

Full API, typed errors and HTTP mapping in `core-api.md` §9.

- **Each package has its own stores**: `PackageSession.Workspace` / `.Config`; `RunRequest` names a package by `PackageId`,
  `PackageFile` or `PackageDirectory` plus `Source`; `EnvironmentStore` remains as an `[Obsolete]` alias of `ConfigStore`.
- **`Open` does not open when there is something to recover**: it returns `Recoverable` and the caller chooses `Recover` or
  `Discard` (`RecoveryChoice`). A working copy is offered only if it comes from the same zip and has changes; one without changes is
  deleted on its own.
- **`SaveAs` reassigns the session**: the original zip stays as it was and the session goes on editing the new one. **`Close` with
  changes and without `discard` throws** `PackageHasChangesException` (409).
- **`Save` without changes does not touch the zip**; the conflict check (409) uses the zip's SHA-256, not the date.
- **The default `RunRequest` runs the working copy** (`Source = PackageSource.Working`). `PackageFile` and `PackageDirectory` (not
  serialized to JSON) are for the CLI; a zip run that way is extracted to `<data>/work/run-<runId>/`, which is always deleted.
- **Suspended runs** keep `packageId`, `packageName` and a snapshot zip with what ran; resuming uses the snapshot's YAML, schemas
  and prompts and the package's saved configuration.
- **Orphan warning in validation** (`warnings`): a schema or prompt of the package that no step uses.
- **Zip limits** (`PackageLimits`): 20 MiB per zip, 500 entries, 5 MiB per decompressed entry, 50 MiB in total; the 100:1
  compression ratio is checked only from 64 KiB decompressed per entry.
- **Deterministic zips**: the writer sets the «version made by» host of each record to 3 (Unix) and the attributes to 0644, so the
  bytes do not depend on the system; the Deflate output still depends on the runtime.
- **Relative `Storage` paths** resolve under `<data>/packages/<id>/`.

### CLI P1c: packages (`Samples/WorkflowDesigner.Cli`, contract §12)

The CLI's commands and options are documented in `Samples/WorkflowDesigner.Cli/README.md`; here, behaviour worth knowing.

- **Temporary folders**: a zip run is extracted by the Core (`<data>/work/run-<id>/`, `core-api.md` §9.5). The CLI uses
  `%TEMP%/workflow-designer-cli/<guid>/` only for its own work (loose YAML, `validate`'s disposable host) and deletes it.
- **`--data` and `--workspace`**: `--data` defaults to `<workspace>/data` when `--workspace` is given, else
  `%LOCALAPPDATA%\WorkflowDesigner\data`.
- **Sessions and `resume` need the package in the workspace**: `session new x.zip`, `session turn --package` and
  `resume --package` copy the zip, byte for byte and with its `id`, into the workspace's `workflows/`.
- **`run`**: `--source-dir <folder>` replaces the positional argument. A loose YAML (`--config`, `--schemas`, `--prompts`) is
  dressed as a package folder and runs as a `PackageDirectory`; plaintext keys of `--config` are encrypted in the copy. `--env` is
  rejected with an error that names `--config`. Compile errors carry `file:line:column` (`package.zip!workflow.yaml` for a zip).
- **Exit codes**: a rejected zip or folder (`InvalidPackageException`, `PackageTooLargeException`), `DuplicatePackageIdException`,
  `PackageNameConflictException`, `PackageReadOnlyException` and `PackageConflictException` are 2.
- **`package info`** shows the Stdio servers with command and arguments, FileTools folders, `Storage`, the kind of each key
  (`literal`, `variable`, `enc:v1`, `enc:v2`) and the names, never the values, of MCP environment variables and headers.
- **`package pack`** overwrites the zip at `-o` atomically; `package unpack` requires an empty or non-existent folder;
  `package new-id` rewrites in place unless `-o` is given.

### Web P1b: packages (`Samples/WorkflowDesignerWeb`, contract §12)

The package routes, over the API of `core-api.md` §9. They are summarized in `Samples/WorkflowDesignerWeb/README.md` (API section).

**Errors.** `{ "error", "code"?, "errors"?, ...extras }`. Mapping of the Core's exceptions (`ApiPipeline.Map`,
`Api/ApiPipeline.cs`):

| Exception | HTTP · `code` · extras |
|---|---|
| `InvalidPackageException` | 422 · the Core's `Code` (`entry-name`, `duplicate-entry`, `symlink`, `compression-ratio`, `missing-manifest`...) · `entry?` |
| `PackageTooLargeException` | 413 · `zip-size`, `too-many-entries`, `entry-size`, `total-size` · `entry?` |
| `PackageNotFoundException` / URL id that is not 32 hex | 404 · `package_not_found` |
| `PackageNotOpenException` | 404 · `package_not_open` |
| `DuplicatePackageIdException` | 409 · `duplicate-id` · `files[]` |
| `PackageNameConflictException` | 409 · `name_conflict` |
| `PackageConflictException` | 409 · `conflict` · `conflict` (`modified`\|`deleted`), `savedAt?` |
| `PackageHasChangesException` · `PackageOpenException` | 409 · `has_changes` · `package_open` |
| `PackageReadOnlyException` | 423 · `read_only` · `lockedBy?` |
| `InvalidWorkspaceNameException` | 400 |
| (trust, §13.4 and below) | 403 · `untrusted_package` · `trust` (and 409 `trust_stale` when confirming with an old hash) |
| (old route) | 410 · `gone` · `replacement` |

**Routes and DTOs** (camelCase; `PackageSummary` is the Core's: `{ id, name, file, updatedAt, description?, hasSecrets, open, readOnly?, problems[] }`):

- `GET /packages` → `PackageSummary[]` · `POST /packages { name, description?, fromConfig? }` → 201 `PackageSummary`.
- `POST /packages/import?name=` with the zip as body (`application/zip`, `application/x-zip-compressed` or
  `application/octet-stream`; any other type → 415) → 201 `PackageSummary`. Limit 20 MiB (413). It is the only package route with a
  non-JSON body.
- `GET /packages/{id}` → `{ package: PackageSummary, session?: PackageOpenResponse, trust: TrustDto }`.
- `POST /packages/{id}/open` with an optional body `{ recovery?: "ask"|"recover"|"discard" }` (default `ask`) →
  `PackageOpenResponse = { editId?, readOnly, lockedBy?, recovered?, recoverable?, dirty?, trust? }`. With an orphaned copy that has
  unsaved changes and `ask`: `{ readOnly: false, recoverable: true }` without `editId` (nothing was opened); the client repeats with
  `recover` or `discard`.
- `POST /packages/{id}/save { force? }` → 200 `{ changed, package, warnings }`; 409 `conflict`.
- `POST /packages/{id}/save-as { name }` → 201 `PackageSummary` with the **new id**; the edit session moves to the new package.
- `POST /packages/{id}/close { discard? }` → 204; with changes and without `discard`, 409 `has_changes`.
- `POST /packages/{id}/rename { name }` → 200 `PackageSummary` (same `id`). `DELETE /packages/{id}` → 204 / 404.
- `POST /packages/new-id { name }`: for two zips with the same id (`duplicate-id`); `name` is the file name without `.zip` → 200
  `PackageSummary` with a new id.
- `GET /packages/{id}/export?secrets=keep|strip` → the **saved** zip as a download (see «Web P2/P3» for `strip`).
- `GET /packages/{id}/workflow` → `{ document, layout, yaml }` · `PUT` `{ document, layout? }` → `{ yaml }`.
  `GET /packages/{id}/yaml` → `workflow.yaml` of the working copy as a download.
- `GET|PUT /packages/{id}/config`: masked keys, 204 on save (or 200 with `warnings`), 422 with `errors`.
- `GET /packages/{id}/schemas`, `GET|PUT|DELETE …/schemas/{n}`, `GET …/prompts`, `GET|PUT|DELETE …/prompts/{n}`.
- `POST /packages/{id}/validate { document }` → `{ ok, errors, warnings }` · `GET /packages/{id}/tools`.
- `GET /packages/{id}/trust` → `TrustDto` · `POST /packages/{id}/trust { hash? }` → `TrustDto` (with a `hash` that no longer
  matches, 409 `trust_stale` with the current `trust`).
- `POST /runs { package, source?: "working"|"saved", document?, input, context? }` → 202 `{ runId }`. `source` defaults to
  `working`: with the package not open, 404 `package_not_open`; `saved` runs the zip even if it is not open.
- `POST /sessions { package, title? }` → 201 · `GET /sessions?package=<id>`.
- `POST /workspace/migrate { dryRun? }` → the Core's `MigrationReport`. A missing `dryRun` counts as `true`: nothing moves unless
  `false` is sent.
- The former flat-workspace routes answer 410 `gone` with a `replacement` (`Api/LegacyRoutes.cs`); `POST /workflows/to-yaml` and
  `from-yaml`, `/catalog`, `/runs/*` and `/sessions/*` remain.

**Trust.** `PackageTrust` (`Hosting/PackageTrust.cs`) computes `TrustDto = { trusted, required, hash, mcp[], fileToolsRoot?,
fileToolsDirectories[], exec?, csharp?, nuget?, plugins?, scripts? }`. `required` is true when the package starts MCP servers,
opens folders through `FileTools` (`RootDirectory` or `AdditionalAllowedDirectories`; nothing counts with `FileTools.Enabled =
false`), runs `ExecStep` commands (§13.4), carries C# (§15.5) or NuGet packages (§16.4), uses plugin steps (§25.9) or asks the
host for script functions (§18.4); otherwise the package is trusted as is. Secrets (MCP headers, environment values) are not part
of the hash, so changing a key does not ask for trust again. `<data>/packages/<id>/trust.json` stores the confirmed hash. Edits made
through the designer's own `PUT …/config` and `PUT …/workflow` keep a trusted package trusted. The CLI does not ask.

**Other behaviour.**

- `WorkflowDesigner:DataDirectory` (appsettings; relative to the content root) feeds `WorkflowDesignerOptions.DataDirectory`;
  empty = `<workspace>/data`.
- `SampleWorkspace.EnsureCreated(root, reader?)` seeds a workspace that does not exist or has no files:
  `workflows/hello-script.zip`, `greet-llm.zip`, `ask-and-continue.zip` and `library/configs/default.zip`.
- Body limits: `WorkflowDesigner:MaxBodyKilobytes` (default 2048) for JSON; 20 MiB for the zip uploads.
- The client must validate resource names before building a URL: the browser normalizes `..` in a path before sending it.

### Frontend P1d: packages (`ClientApp`, contract §12)

`src/api/client.ts` implements «Web P1b»; the mock (`api/mock*.ts`) imitates it.

- **State**: `PackagesProvider` (`state/packages.tsx`, pure reducer `packagesReducer`). Provider order (`app/providers.tsx`):
  Workspace → TemplateUi → Secrets → Catalog → Workflow → Packages → Validation → Plugins → TemplateOrigins → Environment →
  Tools → Hooks → Scripts → Run. `useEnvironment()` and `useTools()` read the open package. Opening waits for the catalog
  (the containers' layout needs it) and closes the previous package after opening the new one.
- **Unsaved («●»)**: the document, the working copy or the drafts of the configuration panel changed. The working copy counts as
  changed after any write the server accepts. It is shown in the header and in `document.title`.
- **Save** (button and Ctrl+S): sends the configuration drafts, then `PUT /packages/{id}/workflow` if the document changed, then
  `POST /save`. A 409 `conflict` opens a dialog («Sobrescribir» = `save { force }` (overwrite), «Guardar como…» (save as),
  «Recargar» (reload), «Cancelar»).
- **Routes**: `#/designer/<name>` and `#/config/<name>` use the package **name**, not the id; `#/environment` is read as
  `#/config`; `#/library/configs|templates/<name>` and `#/installed` name no package.
- **Recover**: an `open` answered with `recoverable` opens a dialog («Recuperar» / «Descartar» / «Cancelar») and repeats
  `open { recovery }`.
- **Trust**: read from `open.trust` (else `GET /packages/{id}/trust`). The UI asks before running and before a session turn when
  `required && !trusted`, showing what the package touches; «Confiar y ejecutar» (trust and run) sends `POST /trust { hash }` with
  the hash shown. A 403 `untrusted_package` opens the same dialog and retries once; a 409 `trust_stale` keeps it open with the new
  `trust`.
- **Migration**: on startup, `POST /workspace/migrate { dryRun: true }`; with `needed` a notice offers to review and migrate.
- **Menu** (`features/packages`): «Nuevo» (new), «Abrir» (open), «Guardar» (save), «Guardar como» (save as) and, under «Más»
  (more): «Nuevo desde configuración…» (new from configuration), «Importar .zip…», «Exportar paquete (.zip)», «Exportar sin
  claves…» (export without keys), «Exportar YAML», «Renombrar…» (rename), «Cerrar paquete» (close) and «Borrar paquete…» (delete).
  A package listed with `duplicate-id` offers a new id (`POST /packages/new-id`) before it is opened.
- **Runs and sessions**: `POST /runs { package, source: 'working', document, input, context? }` with the editor's document;
  `POST /sessions { package }`, `GET /sessions?package=`.
- **Validation**: the server's `warnings` are shown apart from the errors; the local validator flags unknown step types with the
  catalog's tags (`validateDocument(doc, { knownTags })`).
- **Shared pieces**: `ConfirmDialog`, `NameDialog` and `VariablesDialog` live in `shared/ui`; `downloadText` and `downloadBlob` in
  `shared/download.ts`.
- **Mock**: `createMockApi()` returns the API plus `controls`; in tests `src/test/OpenPackage.tsx` opens a package.

### Frontend P2/P3a: master password and configuration library (`ClientApp`, contract §12)

- **Password** (`state/secrets.tsx`, `SecretsProvider`): it keeps the `GET /secrets/status` result, the dialog and
  `withUnlock(operation)`: on a 423 `secrets_locked` it opens the dialog, waits and repeats the operation once; if the user cancels,
  it rejects with the original error. The password is not kept in the provider: it lives in the form's local state
  (`UnlockForm`), is sent with `unlock()` and cleared when the server answers. It is never stored in `localStorage`, cookies or
  logs. `requestUnlock` returns `false` instead of waiting when no dialog host (`SecretsLock`) is mounted.
- **Where a 423 is handled**: running, creating a session and sending a turn, saving and «guardar como», `PUT` of a package or
  library configuration, and «guardar como configuración». **Validation** reports a locked key as an error with
  `code: secrets_locked` (not a 423); `ValidationIndicator` then offers to unlock.
- **Lock and notice**: the header shows the real state; with `firstTime` the dialog asks for the password twice and warns that
  losing it forces all keys to be re-entered. When unlocked it offers «Bloquear» (lock, `POST /secrets/lock`). `SecretsBanner`
  (not modal) appears with `hasEncryptedSecrets && !unlocked`.
- **Save warnings** (`warnings` of `POST /save` and of a configuration `PUT`) appear as warning toasts.
- **Library** (`features/library`, `#/library/configs|templates/<name>`): tabs «Configuraciones» (configurations) and
  «Plantillas» (templates). The configuration editor is the package's `EnvironmentPanel` in library mode (source switched by
  `EnvironmentSourceProvider` in `state/environment.tsx`); features do not import each other, so the app passes the panel to
  `LibraryView`.
- **«Guardar como configuración» / «Aplicar configuración…»** (save as configuration / apply configuration, in the Configuration
  view): the panel's drafts are sent first (`usePackages().flushDrafts`). Applying chooses replace (default) or merge, shows
  `conflicts`, `reenter` and `warnings`, and leaves the package unsaved; applying does not record trust, so the UI refreshes it
  (`usePackages().refreshTrust()`) and a package with MCP servers or folders asks for trust again.
- **Inspector forms**: `schemaToFields` does not mark as mandatory a property that has a default value.

### Core P2 and P3: portable encryption, library and templates (`Samples/WorkflowDesigner.Core`, contract §12)

Full API, errors and their HTTP mapping in `core-api.md` §10.

- **New secrets without a password**: with `WorkflowDesignerOptions.RequireMasterKeyForNewSecrets = true` saving a new key while
  locked throws `SecretsLockedException` (423 `secrets_locked`); with `false` the key is encrypted as `enc:v1:` with the user's
  protector and a warning. The web host enables it by default («Web P2/P3»). Saving a package with the password unlocked
  re-encrypts its `enc:v1:` values, and `enc:v2:` values with another salt, to `enc:v2:` (`ConfigStore.Reseal`); without a password
  they are saved as they are, with a warning in `SaveResult.Warnings`. `Reseal` never blocks a save.
- **Password service**: `ISecretProtector` remains the user's protector (reads `enc:v1:`, fallback for writing) and the password is
  `MasterKeyProvider`: from `WorkflowDesignerOptions.MasterKey`, else from `WORKFLOW_DESIGNER_KEY`, else from `Unlock`. `Lock()`
  forgets it whatever its source.
- **Iterations**: new values use 600,000 (`PasswordSecretProtector.DefaultIterations`); a value read with iterations outside
  1,000..10,000,000 is treated as tampered, so that a foreign package cannot force a derivation of minutes.
- **Which salt governs**: the one of the configuration's `Secrets.Verifier`. A package without a verifier and with `enc:v2:` values
  from elsewhere re-encrypts them with a new salt on save and creates the verifier.
- **`RunManager.StartAsync`** lets `SecretsLockedException` and `WrongMasterKeyException` propagate typed (423 / 422 with their
  `code`); a tampered or undecryptable value becomes a `WorkflowValidationException` whose error carries the `code`
  (`secret_tampered`, `secret_undecryptable`). A workflow without LLM steps does not decrypt anything.
- **Messages**: the `enc:v2:` messages are in Spanish (e.g. «Claves bloqueadas…», locked keys); the `enc:v1:` ones in English.
- **Package index version 2**: `index.json` stores the verifier of each zip.
- **Export without keys**: each key becomes `${WD_<SERVER>_<KEY>}` (suffix `_2`, `_3` on a clash), or is left empty with the
  `empty` style.
- **Library** (`LibraryStore`): a configuration is edited by opening its zip in a temporary folder under `<data>/work/` through
  `ConfigStore` (same masking and encryption rules). Applying writes the working copy's `config.json` without validating it
  (problems come out as `warnings`); `Merge` does not count identical values as a conflict.
- **Templates**: the schema keys of `parameters` (including `x-editor`) are stored as they are; `inputSchema` and `outputSchema`
  accept parameters, `id` and `type` do not; only the schemas and prompts some step names are copied; the `sha256` of
  `manifest.templates` hashes the normalized content, so renaming a template does not mark it as changed;
  `CreateTemplateFromSelectionAsync` escapes a literal `${{` to `$${{`; the parameter candidates are a step's profile, prompts,
  `maxIterations` and context keys, and a parameterized `maxIterations` becomes an integer again on insertion. There is no
  template editing session: a template is replaced whole with `SaveTemplateAsync`.

### CLI P2/P3: master password, rekey, strip-secrets and library (`Samples/WorkflowDesigner.Cli`, contract §12)

- **Password**: `--key <text>` (warns that it stays in the shell history), `--key-file <file>` or `WORKFLOW_DESIGNER_KEY`, in
  that order of priority; `CliHost` passes it to `WorkflowDesignerOptions.MasterKey`.
- **Exit codes** for secrets (`CliApp`, `ApiKeyDecryptionException`): locked or wrong password = 2, with a CLI message that says how
  to give the password; tampered or undecryptable = 1. `validate` tells the locked cases apart by the error `Code`
  (`secrets_locked`, `wrong_master_key`) and exits with 2.
- **`package rekey`**: `--from-v1` (password from `--key`/`--key-file`/variable) or `--old-key-file` + `--new-key-file`; mixing
  them, or giving only one half, is a usage error. Without `-o` it rewrites the zip in place.
- **`package strip-secrets <zip|folder> -o <zip> [--empty]`**: stdout is only the variables, one per line; the summary goes to
  stderr.
- **`library list|import|export`, `library template show|instantiate`, `library config save|apply|import`** over `--workspace`
  (mandatory). `instantiate` inserts at the end of the root unless `--after <stepId>` or
  `--into <stepId>[/<container>[/<case>]]`; parameters with `--param k=v` (repeatable) and `--params-json`; a value that does not
  fit is a `TemplateParameterException` (exit 2) and nothing is written.
- **Editing a zip** (`instantiate`, `config apply`): the zip is copied to a temporary workspace, opened, changed and saved with the
  Core's rules (with a password, `enc:v1:` values become `enc:v2:`; the YAML is emitted again, so comments are lost), and the
  original is rewritten only if something changed.

### Web P2/P3: encryption, library and templates (`Samples/WorkflowDesignerWeb`, contract §12)

**Host.** `WorkflowDesigner:MasterKey` → `WorkflowDesignerOptions.MasterKey` (source `configuration`; `WORKFLOW_DESIGNER_KEY` is
the source `environment`) and `WorkflowDesigner:RequireMasterKeyForNewSecrets` (default `true`: saving a new key without a
password is 423 `secrets_locked` and writes nothing).

**Errors** (`ApiPipeline.Map`; no message carries a password, value or ciphertext):

| Exception | HTTP · `code` · extras |
|---|---|
| `SecretsLockedException` | 423 · `secrets_locked` |
| `WrongMasterKeyException` | 422 · `wrong_master_key` |
| `ApiKeyDecryptionException` | 422 · `secret_tampered` \| `secret_undecryptable` · `provider?` |
| `LibraryItemNotFoundException` | 404 · `library_item_not_found` |
| `LibraryNameConflictException` | 409 · `library_name_conflict` |
| `TemplateParameterException` | 422 · `invalid_parameters` · `errors: [{ parameter, message }]` |
| `InvalidTemplateException` | 422 · `invalid_template` · `errors: string[]` |
| `InvalidTemplateSelectionException` | 422 · `invalid_selection` |
| unknown `{kind}` in `/library/{kind}` | 404 · `library_kind_unknown` |

`POST /runs` returns a tampered or undecryptable key as a 422 `errors[]` entry carrying its `code`; `secrets_locked` and
`wrong_master_key` arrive as typed errors (also in `POST /sessions/{id}/turns`). Validation returns all of them as `errors` with
`ok: false`.

**Encryption.**

- `GET /secrets/status` → `{ unlocked, source: "environment"|"configuration"|"session"|null, hasEncryptedSecrets, firstTime }`
  (`firstTime`: the workspace knows no verifier yet).
- `POST /secrets/unlock { password }` → the same state; an empty or missing `password` → 400; a password that opens none of the
  known verifiers → 422 `wrong_master_key`. `POST /secrets/lock` → state. The password lives only in the process memory.
- `POST /packages/{id}/save` → `{ changed, package, warnings }` (keys that were not re-encrypted).
- `PUT /packages/{id}/config` → 204 without notices, 200 `{ warnings, changed }` with notices.
- `GET /packages/{id}/export?secrets=keep|strip&style=variables|empty&format=zip|json`: `strip` removes all keys and needs no
  password; header `X-Required-Variables` (comma-separated) and, with `format=json`, body
  `{ fileName, contentBase64, requiredVariables, blanked }`. It exports the saved zip, not the working copy.
- `POST /packages { name, description?, fromConfig? }`: `fromConfig` = name of a library configuration (copied with its keys and
  verifier).

**Library** (`{kind}` = `configs` | `templates`; `LibraryItemSummary` = `{ kind, name, file, id?, description?, updatedAt, hasSecrets, steps?, parameters?, requires?, sha256?, problems[] }`):

| Route | Effect |
|---|---|
| `GET /library/{kind}` | `LibraryItemSummary[]` |
| `DELETE /library/{kind}/{n}` | 204 · 404 |
| `POST /library/{kind}/{n}/rename { name }` | 200 summary · 409 if the name exists |
| `POST /library/{kind}/import?name=` | zip as body (`application/zip` \| `x-zip-compressed` \| `octet-stream`; 20 MiB) → 201 summary; wrong kind 422 `wrong-kind`; repeated name 409 |
| `GET /library/{kind}/{n}/export` | zip. For `configs`, `?secrets=strip` (+ `style`, `format=json`) as with a package |
| `GET /library/configs/{n}` | the **masked** configuration (same shape as `GET /packages/{id}/config`) |
| `PUT /library/configs/{n}` | configuration → 204, or 200 `{ warnings, changed }`; 422 `errors[]` if not valid |
| `POST /library/configs` | `{ name, fromPackage, secrets?: "keep"\|"strip", style?: "variables"\|"empty", description?, overwrite? }` → 201 summary (the package must be open; it starts from its working copy) |
| `POST /library/configs/{n}/apply` | `{ package, mode?: "replace"\|"merge", sections? }` → `{ mode, conflicts: [{ kind, name }], reenter: string[], warnings: string[] }`. The package is left with unsaved changes; trust is not recorded |
| `GET /library/templates/{n}` | `{ manifest, template, layout?, parameters?, requires: { profiles, profileParameters, schemas, prompts, tools }, schemas: string[], prompts: string[], sha256, warnings[] }` |
| `POST /library/templates/suggest` | `{ package, stepIds[], document? }` → `{ stepIds[], candidates: [{ key, kind, stepId?, property?, value, suggestedName, selected }], schemas[], prompts[], warnings[] }`; 422 `invalid_selection` if it is not one step or consecutive siblings |
| `POST /library/templates` | `{ name, description?, fromPackage, stepIds[], parameters: [{ key, name, description? }], document?, overwrite? }` → 201 summary; 409 if it exists without `overwrite`; 422 `invalid_template` |
| `PUT /library/templates/{n}` | `{ description?, parameters?, steps, layout?, schemas?, prompts? }` → 200 summary. Replaces the content; `schemas`/`prompts` left out keep the ones the template carries |
| `POST /library/templates/{n}/instantiate` | `{ package, params?, prefix?, existingIds?, x?, y? }` → `{ steps[], stepIds[], layout, resources: { schemas[], prompts[], reused[], renamed{} }, warnings[] }`; the package must be open (404 `package_not_open`). Writes schemas and prompts to the working copy and records `manifest.templates`; the frontend inserts `steps` |
| `GET /packages/{id}/template-origins` | `[{ template, templateId?, sha256?, insertedAt?, stepIds[], status: "unchanged"\|"changed"\|"missing" }]` |

Library configurations can also be applied section by section, and from another package (§20.1).

`instantiate` and tools: only when the template names `tools` and the package is trusted does the backend list the package's tools
and pass them to the Core (a warning per missing tool); with an untrusted package nothing is listed (listing starts MCP servers)
and a warning says the tools were not checked.

### Frontend P3b: step templates (`ClientApp`, contract §12)

- **Who opens what** (features do not import each other): `state/templateUi.tsx` (`TemplateUiProvider`) holds
  `requestInsert(template, target?)`, `requestSave(stepIds)` and `templatesRevision`, which rereads the template list and the
  origins when the library changes. `features/templates` (`TemplateDialogs`) draws the dialogs; the app passes it the parameters
  form (`ParametersForm` from `features/inspector`) and passes `LibraryView` the read-only preview canvas
  (`ReadOnlyWorkflowCanvas`, loaded with `lazy`).
- **Insert** (`state/templateInsert.ts`, `useTemplateInsert`): `POST …/instantiate` with `existingIds` = the ids of the document
  being edited, and `x, y` only when it was dropped with the cursor; the result goes through `insertSteps` (all steps or none, one
  history step). The package is then marked as changed and its schemas and prompts are reread. The server's warnings appear as
  toasts; undo reverts the document and leaves the copied resources in place.
- **Target** (`domain/templates.ts`): after the selected step, the end of the root, or the end of any slot of any container
  (including slots the catalog declares and the document lacks). Dragging a template uses its own MIME type
  (`TEMPLATE_NAME_MIME` in `shared/dnd.ts`); the canvas opens the dialog instead of inserting on its own.
- **Form** (`schemaToFields`; `x-editor: profile|prompt` → `ProfileField`/`PromptField` with the open package's profiles and
  prompts): required parameters without a value block the insertion; an optional instance prefix follows the Core's rule
  (`^[A-Za-z_][A-Za-z0-9_.-]*$`, up to 60 characters); a 422 `invalid_parameters` is shown under the form. A read-only package
  cannot receive templates.
- **Shift+click** (`rangeSelection`, action `selectRange(id)`): selects the consecutive siblings between the anchor and `id`; if
  they are not siblings it sets `lastEditError` and changes nothing. Document changes, `select` and undo/redo clear it. The
  multi-selection is the designer's own, not xyflow's (`multiSelectionKeyCode` is `null`).
- **Save as template**: «Guardar como plantilla…» on the canvas toolbar and in the context menu. The dialog calls
  `POST /library/templates/suggest` with the document being edited, shows the candidates as the server marks them, and creates the
  template with `POST /library/templates`; a 409 `library_name_conflict` offers to replace it (`overwrite`).
- **Origin** (`state/templateOrigins.tsx`, `TemplateOriginsProvider`): `GET /packages/{id}/template-origins` when the package opens
  and when `templatesRevision` changes; the inspector notes which template a step came from and whether the template has changed
  or left the library (`TemplateOriginNote`).
- **«Plantillas» tab**: list and detail (parameters, requirements with `RequirementsList` from `shared/ui`, carried schemas and
  prompts, warnings, preview), insert into the open package, edit, rename, delete, import and export.
- **Editing a template** (`EditTemplateDialog`) is limited to its description and parameters; steps and layout are sent back as they
  are, and schemas and prompts are not sent, so the server keeps them.

### Plugins phase 1: framework and NugetLoader

- The contract and its notes are in §25 («Plugins: unified loading (contract)», «Deviations of plugins phase 1»); §17 and §21-§24
  describe the former model only as a pointer.
## 10. Storage, suspension and tools

The step that suspends is generic (`SuspendStep`: whoever answers can be a person or another system); the context and the
conversation are stored wherever the configuration says; FileTools and MCP are enabled; FileTools is confined to the folder the
process runs from and to the folders the user adds, with environment variables.

### 10.1 New sections of `environment.json` (PascalCase, `${VAR}` and environment variables in all texts)

Since packages (§12) these sections live in each package's `config.json`, with the same shape
(`Samples/WorkflowDesigner.Core/Workspace/EnvironmentSections.cs:16-28`):

```json
{
"Storage": {
  "Context":      { "Type": "memory | file", "Directory": "" },
  "Conversation": { "Type": "memory | file | yaml", "Directory": "" }
},
"FileTools": { "Enabled": true, "RootDirectory": "", "AdditionalAllowedDirectories": [ "${HOME}/docs" ] },
"Mcp": [ { "Name": "x", "TransportType": "Stdio", "Command": "", "Arguments": [], "WorkingDirectory": "",
           "EnvironmentVariables": { "K": "v" }, "Url": "", "Headers": { "Authorization": "..." }, "TimeoutSeconds": 30 } ]
}
```

- `Storage` binds to the framework's `AITaskAgent:Storage` (default: `memory`). If a type is `file` (or `yaml`), the
  directory is mandatory; a relative directory is resolved against the package's data folder, `<data>/packages/<id>`
  (`Engine/EngineSettings.cs:45-65`, `Execution/RunManager.cs:459`).
- An empty `FileTools.RootDirectory` = the working directory of the process running (backend or CLI); a relative one is resolved
  against that directory. `AdditionalAllowedDirectories` must be absolute folders; one whose variable is undefined is left out
  with a warning (`Engine/EngineSettings.cs:67-119`). Only the root and the additional folders are allowed.
- The values of `Mcp[].Headers` and `Mcp[].EnvironmentVariables` are secrets: they are treated like an `ApiKey` (encrypted on
  disk, the API returns `********`, `********` in a PUT = unchanged, `${VAR}` stays in plaintext)
  (`Workspace/EnvironmentSections.cs:56`).
- Framework limit: `McpExtension` registers the unkeyed `IMcpToolProvider` with `TryAdd`, so only the first server registered in
  a collection is the unkeyed one; every server is also a keyed `IMcpToolProvider` under its name
  (`McpIntegration/Extensions/ServiceCollectionExtensions.cs:30-37`). The designer Core does not use `McpExtension`: it connects
  each server with its own `McpToolProvider`, so all of them take effect (`Engine/EngineTools.cs:147-151`, `:236-253`). Valid
  transports: `Stdio`, `StreamableHttp`, `Sse` (case-insensitive); `Name` must be unique, case-insensitive; `TimeoutSeconds` is a
  whole number between 1 and 600, 30 by default (`Workspace/EnvironmentSections.cs:65`, `:251-268`, `:309-312`;
  `Engine/EngineSettings.cs:162`). Details (expansion of `${VAR}`, `${HOME}`, relative root) in `core-api.md` §7.

### 10.2 Tools

- `GET /api/packages/{id}/tools` (trusted packages only; the former `GET /api/tools` answers 410:
  `WorkflowDesignerWeb/Api/PackageEndpoints.cs:453`, `Api/LegacyRoutes.cs:21`) →
  `{ name, description, source: 'FileTools' | 'Mcp:<server>' | 'Plugin:<id>' | 'Host', parameters: JsonSchema, qualifiedName }[]`
  (the tools that are active with the package's configuration; `Engine/EngineTools.cs:26-31`). **Qualified names:** every tool has a
  second name `<source>:<name>` (`FileTools:write_to_file`, `Plugin:Acme.Steps:view_file`, `Mcp:<server>:<tool>`, `Host:<name>`),
  returned as `qualifiedName`, accepted in `tools: [...]` (ignoring case, trimmed) and never ambiguous, so it is also the way out of
  `tool_ambiguous` (`Validation/WorkflowCompiler.cs:149-188`). The name the model sees (`ITool.Name`) never changes. A tool whose bare
  name another tool wins (a plugin's `view_file` over the one of FileTools) is listed twice: the winner under its bare `name`, the loser
  as an extra entry whose `name` is its qualified name, so a picker can offer it (`Engine/EngineTools.cs:109-129`).
- `LlmStep` accepts `tools: [names]` in YAML: the framework's `YamlLlmStep.ToolNames` (YAML key `tools`); the `Tools` property
  itself is `[JsonIgnore]` (`AITaskAgent.Extensions.Llm/Steps/YamlLlmStep.cs:119-121`, `:139-140`). A name that does not exist is a
  validation error with the name and the list of available ones. The catalog marks that property with the hint
  `x-editor: 'tools'` (`Catalog/StepCatalog.cs:292`).
- Tools are only built for a workflow whose `LlmStep` names some of them (`WorkflowCompiler.UsesTools`,
  `Validation/WorkflowCompiler.cs:49-50`; listing an MCP server starts or calls it). Servers that do not respond within their
  `TimeoutSeconds` do not appear in the listing (the problem is logged), and the reason is added to the validation error for a
  missing name. Bare-name clashes are resolved in order: the plugins' and the host's tools first, then FileTools, then the MCP
  servers in order; the first one wins and the others are reported in `warnings` with the qualified name that still reaches them.
  A plugin tool that clashes with a tool of one of the package's MCP servers is listed and used, but a step that names it by its
  bare name is an error `tool_ambiguous` (`Engine/EngineTools.cs:274-303`, `:362-402`).

### 10.3 Initial context, suspension and resumption

- `POST /api/runs` also accepts `context?: { metadata?: { [k: string]: JsonValue }, conversationId?: string }`:
  initial metadata and a previous conversation (loaded from the `Storage.Conversation` store by id; if it does not exist, an empty
  one is created with that id) (`Execution/SuspendedRuns.cs:11-23`, `Execution/RunInfo.cs:58-60`).
- Run states include `suspended` (`Execution/RunInfo.cs:109-118`). Events: `run.suspended` (`data`: `stepId`, `stepPath`, `marker`,
  `message`, `dataToReview`, `rejectionReason`, `durationMs`; `Execution/RunManager.cs:1122-1137`) and `run.resumed`.
- On suspension, the designer saves the context with the `Storage.Context` store and a record of the suspension in the data
  folder: `<data>/runs/suspended/<runId>.json` (package id and name, the YAML that ran, the suspension, the dates, where the context
  was stored, the conversation) plus a snapshot of the package that ran, `<runId>.package.zip` (`Execution/SuspendedRuns.cs:108-182`).
  Resuming always uses the snapshot, not the current workflow (which may have changed).
- `GET /api/runs/suspended` → `{ runId, workflow, packageId, packageName, packageMissing?, stepId, stepPath, marker, message,
  dataToReview, rejectionReason?, suspendedAt, resumedFrom?, resumable }[]`, newest first (`Execution/SuspendedRuns.cs:53-103`). The
  record survives restarts; with `Storage.Context = memory` the context does not, `resumable` is false and resuming gives 409.
- `POST /api/runs/{runId}/resume` with `{ response: JsonValue }` → 202 `{ runId }` with a new run id; that run's second event (after
  `run.started`) is `run.resumed` with `data.resumedFrom` and `data.stepId` (`Execution/RunManager.cs:660-680`). If the response does
  not meet the `outputSchema` of the `SuspendStep`, the step suspends again with `rejectionReason` (another `run.suspended`).
- `DELETE /api/runs/suspended/{runId}` → 204: discards the suspended run (deletes the record, the snapshot and the stored context);
  404 if there is none with that id; 409 if that run is in progress or being resumed (`Execution/RunManager.cs:395-412`).
  `POST /api/runs/{runId}/cancel` on a suspended run does the same and answers 202 `{ runId, status }` with `status` `cancelled`
  (`WorkflowDesignerWeb/Api/RunEndpoints.cs:57-68`, `Execution/RunManager.cs:358-393`).
- `run.suspended` is the last event of that run, and the SSE stream closes after it, as after `run.completed`. `GET /api/runs/{id}`
  adds `suspension` (`stepId`, `stepPath`, `marker`, `message`, `dataToReview`, `rejectionReason?`) and `resumedFrom`
  (`Execution/RunInfo.cs:99-105`); it also answers for a suspended run that only exists on disk (after a restart).
  The conversation of `conversationId` is saved when the run ends in any state except `cancelled` (`Execution/RunManager.cs:970-972`);
  with `Storage.Conversation = memory` it lives in the process (shared among runs until restart).
- CLI: `run ... --context <context.json> --conversation <id>`, `suspended [--json] [--discard <runId>]` and
  `resume <runId> (--answer-json '<json>' | --answer <file.json>)`; exit code 6 = the run suspended
  (`WorkflowDesigner.Cli/Commands/RunCommand.cs:21-25`, `Commands/SuspendedCommands.cs:17`, `:95-97`, `CliArguments.cs:25`).
- Suspending inside a `ParallelStep` branch is a known limitation of the framework: the branch suspension is not propagated
  (`AITaskAgent.Core/Steps/SuspendStep.cs:38-40`).

## 11. Sessions: multi-turn conversation in the Result tab

A run can continue the interaction like a chat, and the final answers accumulate in the «Resultado» (Result) tab
(`ClientApp/src/features/runs/RunPanel.tsx:25`). Between one turn and the next, two things carry over: (1) the previous
conversation, via `conversationId` against the `Storage.Conversation` store, and (2) what the scripts store with `context.set`
(the session's memory). The history is saved on the server, in `<data>/sessions/<id>.json` (`Sessions/SessionStore.cs:48`), not in
the browser. The same `PipelineContext` is not reused between turns (fast-forwarding would serve the steps already done from the
cache): each turn is a new run with a new context, the `conversationId` and the memory as metadata.

```ts
interface SessionSummaryDto {
  id: string;
  workflow: string;                     // visible name of the session's package
  packageId?: string;                   // null for a session of the old flat workspace that was not migrated
  orphaned?: boolean;                   // the package no longer exists: the history can be read, no turn can start
  title: string; turns: number; updatedAt: string;
}
interface SessionDto extends SessionSummaryDto {
  conversationId: string;               // "sess-<id>"
  memory: Record<string, JsonValue>;    // context.set keys carried between turns
  createdAt: string;
  items: TurnDto[];
}
interface TurnDto {
  n: number; runId: string;             // runId of the last attempt (a resume replaces it; resumedFrom keeps the previous one)
  status: 'running' | 'completed' | 'failed' | 'cancelled' | 'suspended';
  input: JsonValue; inputTruncated?: boolean;
  output?: JsonValue; outputTruncated?: boolean;
  error?: string; errorType?: string;
  startedAt: string; finishedAt?: string; durationMs?: number;
  promptTokens?: number; completionTokens?: number; costUsd?: number;
  suspension?: { stepId: string; stepPath: string; marker?: string; message?: string; dataToReview?: JsonValue; rejectionReason?: string };
  resumedFrom?: string;
  warnings?: string[];
}
```

(`Samples/WorkflowDesigner.Core/Sessions/SessionDtos.cs:8-129`.)

| Method and route | Body → response |
|---|---|
| `GET /sessions?package=<id>` | → `SessionSummaryDto[]` (most recent first). `?workflow=` is refused with 400 |
| `POST /sessions` | `{ package, title? }` → 201 `SessionDto` (new `conversationId`) |
| `GET /sessions/{id}` | → `SessionDto` |
| `DELETE /sessions/{id}?conversation=true\|false` | → 204 (deletes the history and, if requested, its conversation) |
| `POST /sessions/{id}/turns` | `{ input: JsonValue }` → 202 `{ n, runId }`; 409 if a turn is running or a suspended one is unresolved; 403 `untrusted_package` if the package is not trusted |
| `POST /runs/{runId}/resume` | if the run belongs to a session, it updates the turn (new `runId`, `resumedFrom`) |
| `DELETE /runs/suspended/{runId}` | if the run belongs to a session, the turn becomes `cancelled` |

(`WorkflowDesignerWeb/Api/SessionEndpoints.cs:10-83`.)

- The turn completes on the server (closing the browser does not lose it): when it finishes, it saves `output`, errors, tokens and
  cost, and updates the session's memory and the conversation. Events are followed through the SSE of `/runs/{runId}/events`.
  A turn runs the saved package (`PackageSource.Saved`).
- `title` by default: the start of the first `input` (60 characters, `Sessions/SessionStore.cs:40`). The stored `input` and `output`
  are cut to `WorkflowDesignerOptions.MaxTurnValueChars` (32,000 characters) and flagged with `inputTruncated` / `outputTruncated`
  (`WorkflowDesignerOptions.cs:133`).
- Session ids are workspace names (`[A-Za-z0-9._-]+`); the file is written atomically. The data folder of the example workspace is
  ignored by git (`.gitignore:87`).
- CLI: `session new <package.zip | name> [--title <text>]`, `session list [--workflow <name>]`, `session show <id>`,
  `session turn <id> (--input-json '<json>' | --input <file.json>)`, `session delete <id> [--conversation]`
  (`WorkflowDesigner.Cli/Commands/SessionCommand.cs:19-24`).
- Which keys form the memory: every key of `Metadata` except those starting with `__`, `TokensUsed`, `CostUsd`, `null` values and
  anything that is not JSON (`Sessions/SessionMemory.cs:16-35`), up to `WorkflowDesignerOptions.MaxSessionMemoryBytes` (256 KiB,
  `WorkflowDesignerOptions.cs:126`). Details in `core-api.md` §8 and in «Sessions: backend» under Deviations.

## 12. Packages, portable encryption, library and templates

A workflow is a package: a `.zip` with its own configuration (`config.json`, which replaces the `environment.json` of §10.1), schemas,
prompts and layout. The flat workspace of §2 is migrated to packages (`WorkspaceMigration`). Secrets are encrypted with the portable
`enc:v2` format under a master password, and the workspace has a library of configurations and step templates. The Core API is in
`core-api.md` §9 (packages) and §10 (encryption, library, templates); the REST routes and DTOs are in «Web P1b» and «Web P2/P3» under
Deviations and in `Samples/WorkflowDesignerWeb/README.md`. Code comments cite the rules of the packages specification as RN-01..08 and
RF-nn; that specification is not part of the repository.

## 13. Contract changes after the end-to-end verification

- **`WorkflowError.Code`** (Core): optional machine-readable code, serialized as `code` and omitted when null (`secrets_locked`,
  `wrong_master_key`, ...) (`Documents/WorkflowError.cs:10-18`). The CLI (`validate`) and the frontend decide on the code, never on
  the message text.
- **`PUT /api/library/templates/{name}`**: `schemas` and `prompts` are optional; a resource kind that is not sent keeps what the
  template had (`Library/LibraryStore.cs:976-981`).
- **`default-profile-unknown`** (frontend validation issue) is only a warning when the configuration has no profiles (a new package
  starts with `DefaultProfile` and no profiles); otherwise it is an error
  (`ClientApp/src/features/environment/model/environmentValidation.ts:241`).
- **`PackageStore.OpenFolder`** does not create `schemas/` or `prompts/` in a folder it does not own (`Packages/PackageStore.cs:872-889`);
  `migrate --dry-run` leaves no empty folders.
- **Canvas**: `fitView` is capped at 100 % zoom (`ClientApp/src/features/canvas/canvasModel.ts:9`); at about 760 px the run panel
  columns stack (`ClientApp/src/features/runs/runs.css:8`). Placement of dropped steps: see «Frontend: compact boxes, free positions
  with snap on drop».


### 13.1 Automatic partial save to the zip

Session turns run the saved zip, so an edit that stays only in the working copy (for example new API keys in the configuration)
would not reach them. Each edit is therefore written to the zip as well.

- **`PackageStore.SaveEntries(session, entries, force = false)`** and **`SaveEntries(session, entries, delete, force = false)`** (Core,
  `Packages/PackageStore.cs:494-518`): builds the new zip from the current zip on disk, replacing only the named entries with the
  working copy's bytes (an entry the working copy no longer has is removed; `delete` forces removals). Same guarantees as `Save`:
  atomic write and RN-01..05 validation (`PackageArchive.WriteFile`), determinism, 409 against `OriginSha256` (`force` skips it), 423
  for a read-only session, `config.json` resealed to `enc:v2` with warnings, `manifest.updatedAt` refreshed (the manifest's other
  fields come from the saved zip). Nothing is written when the entries already equal the saved ones. Afterwards only those entries'
  hashes are moved in the session's saved fingerprint, so `HasChanges` still reports whatever was not written. `manifest.json`
  cannot be named (`ArgumentException`).
- **Web**: `PUT config`, `PUT workflow` (`workflow.yaml` + `layout.json`), `PUT/DELETE schemas/{n}`, `PUT/DELETE prompts/{n}`,
  `PUT csharp/shared` and `PUT/DELETE scripts/{n}` write the working copy and then call `SaveEntries` for their own entries
  (`WorkflowDesignerWeb/Api/PackageEndpoints.cs:159-345`). `PUT config` answers 204, or 200 `{ warnings, changed, savedToPackage }`
  when the save has warnings (`:203-207`). If the zip changed from outside, the working copy keeps the edit and the answer is the
  same 409 `conflict` as saving; 423 for read-only. Not auto-saved (they stay unsaved until «Save package»): applying a library
  configuration and inserting a template, because they replace whole contents in one go and the user confirms them first.
- **Frontend**: `usePackages().persisted(op)` wraps those writes (`ClientApp/src/state/environment.tsx:44`, `:101`); on a 409
  `conflict` it marks the package pending and opens the conflict dialog (the same one as «Save package»). A successful write does
  not mark the package as changed (`noteChange` is used for apply-config and templates). The header's «Sin guardar» (Unsaved)
  (`ClientApp/src/app/AppHeader.tsx:50`) means canvas edits not yet sent, panel drafts not yet sent, or a write that failed (409).
  The canvas document is sent with the save flow (Save, Ctrl+S, export, save as): one PUT per save, never per keystroke. Ctrl+S is
  the forced full save.
- Consequence for the working copy: a recovered orphan working copy only exists when something stayed pending (409, apply-config,
  template, or a crash between the working-copy write and the zip write); «close without saving / discard» drops that pending
  content; the 409 can be raised by any edit, not only by «Save package».

### 13.2 Time limits, the real error, provider types and model listing

The framework's own defaults (`AITaskAgent.Core/Configuration/TimeoutOptions.cs:9`, `:12`: pipeline 60 min, step 10 min) may cut slow
model calls, so the designer sets its own and reports which limit was hit.

**1. `Timeouts` section of `config.json`** (PascalCase, whole seconds, 1..86400; edited in Configuration → «Tiempos» (Timeouts),
`ClientApp/src/features/environment/EnvironmentEditor.tsx:23`):

```json
{ "Timeouts": { "DefaultWorkflowTimeout": 1800, "DefaultStepTimeout": 300, "DefaultToolTimeout": 120, "Steps": { "LlmStep": 600, "ScriptStep": 20 } } }
```

- **Defaults** (when the section or a field is absent; shown in the UI and published in `GET /api/catalog` → `timeouts`):
  workflow **30 min**, step **5 min** (`Engine/TimeoutSettings.cs:25-35`, `Catalog/CatalogDto.cs:17`). A step type with no entry of
  its own uses the step default, so an `LlmStep` has 5 min unless configured.
- **How it reaches the framework.** `DefaultWorkflowTimeout` → `AITaskAgent:Timeouts:DefaultPipelineTimeout` and
  `DefaultStepTimeout` → `AITaskAgent:Timeouts:DefaultStepTimeout` (`Engine/EngineServices.cs:230-241`), so the framework's
  `Pipeline` enforces both. The optional `DefaultToolTimeout` (field «Llamada a herramienta» (Tool call), empty = no limit) →
  `AITaskAgent:Timeouts:DefaultToolTimeout`, written only when set, so otherwise the framework's default (no limit) stays. In
  addition `RunManager` owns the run's limit with its own `CancellationTokenSource` (the smaller of `DefaultWorkflowTimeout` and the
  host's `WorkflowDesigner:RunTimeoutSeconds`, `WorkflowDesignerWeb/Program.cs:82-83`), started before the pipeline's: when it has
  fired the run fails with `The workflow exceeded its limit of N s (Timeouts.DefaultWorkflowTimeout)` and `errorType`
  `WorkflowTimeout` (`Execution/RunManager.cs:893-896`, `:1113`). The framework's own pipeline timeout only cancels the step in
  flight, which reports a bare cancellation, so the cause has to be known outside it. A user cancellation is still `cancelled`.
- **Per type, without touching the framework.** After compiling, `TimeoutSettings.Apply` walks the compiled steps (nested ones through
  `ContainerDetection`, the same rule as the YAML factory) and sets `StepBase.Timeout` on the steps that have none: the `Steps[tag]`
  entry if there is one. A `timeout` written in the YAML always wins. **Container steps** (group, loop, parallel, switch) with no
  entry get the *workflow* limit: their time is the sum of their children's, and the framework applies `DefaultStepTimeout` to
  containers too (`Engine/TimeoutSettings.cs:65-111`).
- Validation: `EnvironmentSections.ValidateTimeouts` (422 on save with the path, e.g. `Timeouts.Steps.LlmStep must be a whole number
  of seconds between 1 and 86400.`; an unknown key is also an error) (`Workspace/EnvironmentSections.cs:176-233`). A tag that no
  registered step has is not an error on the server (the package may come from another build); the editor warns. The section is a
  designer section (`EnvironmentSections.Names`, `:53`): it is not part of `AITaskAgent:LlmProviders`; applying a library
  configuration in Merge mode copies it only when the package has none (`Library/LibraryStore.cs:849-856`).
- Other timers, which stay where they are and are listed in the tab: `RequestTimeoutSeconds` (per attempt; 5 min by default in the
  OpenAI-compatible service) and `StreamingInactivityTimeoutSeconds` (2 min) of `Inference` (provider or profile)
  (`AITaskAgent.Extensions.Llm/Configuration/LlmInferenceSettings.cs:140-154`, `OpenAILLmService/OpenAILlmService.cs:288-294`); the
  OpenAI-compatible service's option `StreamingNoProgressTimeoutSeconds` (5 min, `OpenAILlmService.cs:303-309`; the editor does not
  offer it); MCP `TimeoutSeconds` (1-600, 30; it bounds the connection and listing of that server, `Engine/EngineTools.cs:242-243`);
  and the step's own `timeoutMs` (`ScriptStep`). `TimeoutOptions.DefaultToolTimeout` is read by `LlmTool.ExecuteAsync` as a per-call
  limit, infinite by default, that a tool's own `ExecutionTimeout` overrides
  (`AITaskAgent.Extensions.Llm/Tools/Base/LlmTool.cs:61-68`, `:103-105`). The streaming inactivity limit is not a timeout of
  this section: it is `LlmInferenceSettings.StreamingInactivityTimeoutSeconds` of the provider or the profile.

**2. Real error.**
- **Framework behaviour:** `AITaskAgent.Core/Execution/Middlewares/TimeoutMiddleware.cs`. When the step's timer fired and the
  caller's token was not cancelled, any error result that comes back (an `OperationCanceledException` wrapped by `RetryMiddleware`, or
  the plain message a step such as `ScriptStep` returns after catching the cancellation) is replaced by
  `ErrorStepResult.FromException(step, new TimeoutException("Step <name> exceeded its limit of <n> s"))`, and the `StepTimeoutEvent`
  is emitted (`TimeoutMiddleware.cs:148-160`). The exception type is kept in `IStepResult.Error.OriginalException` (`IStepError`).
  Test: `Tests/StepTimeoutReportTests.cs`.
- **`errorType`** (`Execution/ErrorTypes.cs:10-69`), derived from `Error.OriginalException` and its inner exceptions: `Timeout`,
  `WorkflowTimeout`, `Cancelled`, `LlmHttp<status>` (`LlmHttp401`: from `HttpRequestException.StatusCode`, a `StatusCode` property, or
  the `HTTP 401: ...` text the OpenAI service writes), `LlmProvider`, `ToolIterationLimit`, `Validation` (an error without exception:
  validation of the output or input, or a plain error message) and `Exception:<TypeName>`.
- Where it is serialized: `data.errorType` of `step.completed` (only when it failed), of `step.timeout` (`Timeout`) and of
  `run.failed`; `errorType` of `RunInfo` (`GET /runs/{id}`, the CLI's final JSON; `Execution/RunInfo.cs:95-97`) and of a failed
  session turn (`TurnDto.errorType`). Absent when there is no error. The frontend shows it next to the message (Result tab, step
  table, session turn).
- The `step.timeout` message is `<step>: exceeded its limit of <n> s` (`Execution/RunEventMapper.cs:60`).

**3. Provider type as a drop-down.** `GET /api/catalog` has `llm.serviceTypes: [{ name, listsModels, allowsCustomModel, schema }]`
(`Catalog/CatalogDto.cs:20-43`), built from `EngineServices.KnownLlmServices` (`openai`, `openrouter`, `azure-openai`, `gemini`,
`claude-code`; `Engine/EngineServices.cs:68-76`), not from the frontend. An empty `ServiceType` still means «the provider's name»;
an unknown stored value is shown as «<x> (desconocido)» (unknown) (`ClientApp/src/features/environment/ProviderForm.tsx:77`), kept,
and warned about (the engine resolves a type by exact name or by a registered name that contains it, ignoring case,
`Engine/EngineServices.cs:206-215`; the editor uses the same rule).

**4. Models by query.** `POST /api/packages/{id}/providers/{name}/models` (no body) →
`{ models: [{ name, displayName?, contextWindow?, inputPricePerMillion?, outputPricePerMillion?, cachedInputPricePerMillion? }], source: "api" | "cache" | "builtin" }`
(`Engine/ProviderModelCatalog.cs:18-34`).
- `ProviderModelCatalog` (Core) reads the package's **saved** configuration, decrypts the key in memory (423 `secrets_locked` / 422
  `wrong_master_key` exactly as a run) and asks the provider's LLM service (`ILlmService.ListModelsAsync`): how each service lists is
  the service's own business, see item 5. `claude-code` (its `BaseUrl` is the path of `claude.exe` or `claude`, and it has no key)
  has nothing to ask: the fixed aliases `haiku`, `opus`, `sonnet` come back with `source: "builtin"`
  (`ClaudeCodeLlmService/ClaudeCodeProviderSchema.cs:28-30`). A service that does not list and a service type the Core does not
  know: 422 `models_not_supported` (add them by hand). The key is never returned, logged or placed in an error; provider error
  bodies are not forwarded; redirects are not followed; each call has its own 15 s limit (both are the framework's rules,
  `AITaskAgent.Extensions.Llm/Support/LlmModelListHttp.cs:27-29`); answers asked to an API are cached for 1 minute keyed by a hash of
  (service, URL, API version, key); a `builtin` list is not cached (`Engine/ProviderModelCatalog.cs:107-156`). Errors: 422
  `models_not_supported` / `models_no_key` / `models_bad_config` (undefined `${VAR}`, `BaseUrl` that is not http(s)), 502
  `models_unauthorized` (provider 401/403) / `models_unreachable` (network, timeout) / `models_failed`
  (`WorkflowDesignerWeb/Api/ApiPipeline.cs:300-306`), 404 for a provider that is not in the saved configuration. Trusted packages
  only (`PackageTrust`, like `/tools`): the key, or the variable a `${VAR}` names, is sent to the provider's `BaseUrl`
  (`Api/PackageEndpoints.cs:463-472`).
- Frontend: «Actualizar modelos» (Refresh models) in the provider editor (disabled while the configuration has unsaved changes,
  because the server uses the saved key) merges the answer into `Models` without losing anything (existing rows with their prices,
  models written by hand, and models that a profile or fallback of that provider uses, so a valid configuration does not become
  invalid: the engine requires a profile's model to be in the list). After saving, a provider that is new or whose service,
  `BaseUrl` or key changed, that declares no models and whose service lists them, is queried and saved again automatically; a
  failure is a warning and manual entry still works. The model of a profile is chosen with a filterable combobox
  (`shared/ui/Combobox`, keyboard: arrows, Home/End, Enter, Esc) from the provider's list; a stored value that is not in the list is
  kept and flagged (the save validation still refuses it, as the engine does).

**5. Providers describe themselves.** The framework's `ILlmService` has two default interface members, `Describe()` and
`ListModelsAsync(...)` (`AITaskAgent.Extensions.Llm/Abstractions/ILlmService.cs:53`, `:65`); the schema conventions (`x-path`,
`x-scope`, `x-secret`) and the per-service declarations are in [`docs/guides/configuration.md`](../guides/configuration.md). What
the designer does with them:
- **Backend.** `Engine/ProviderModelCatalog.cs` finds the provider, expands the variables, decrypts the key, caches for a minute and
  delegates to the service; it hands the service only the properties its schema declares (`Declares` in the same file, `:161-162`),
  so `claude-code` is never given a key. `Engine/LlmServiceDescriptions.cs` keeps one instance of each known service to describe and
  list. `llm.serviceTypes[]` is `{ name, listsModels, allowsCustomModel, schema }` (`Catalog/CatalogDto.cs:20-43`,
  `Catalog/StepCatalog.cs:157`, `:168`). The models answer adds `contextWindow` and the three price fields only when the provider's
  API returned them. `Workspace/LlmConfigValidation.cs` checks, on save, the required properties of each provider by its service's
  schema (a provider can be saved without `BaseUrl` or `ApiKey` when its schema allows it; `azure-openai` needs `ApiVersion`,
  `OpenAILLmService/AzureOpenAILlmService.cs:38`) and the shape of `ProfileDefaults`; a service type the Core does not know is held
  to the generic schema (`BaseUrl` required). The package configuration accepts a top-level `ProfileDefaults`
  (`{ "Inference": {...} }`; the former key `RoleDefaults` is read as it), which travels with the `profiles` section on library
  import (`Library/ConfigSections.cs:17`, `Library/LibraryStore.cs:849-856`). The backend host registers `ProviderModelCatalog`
  itself (`WorkflowDesignerWeb/Hosting/WorkspaceServices.cs:65`). `LlmStep` exposes no model or inference property, only
  `profileName` (a profile).
- **Provider form** (`features/environment/ProviderForm.tsx`, driven by `serviceTypes[].schema`: `features/environment/model/providerSchema.ts`,
  `features/environment/forms/SchemaFields.tsx`, `features/environment/forms/SchemaInferenceFieldset.tsx`). Connection fields appear only if the schema declares
  them; a property is required when it is in the schema's `required` and has no `default` (`providerSchema.ts`, `schemaProps`); the
  field kind follows the type (text or password, number, boolean as a tri-state select with an unset option labelled «Heredar»
  (Inherit) by default, «(por defecto)» (default) in the provider form and «(heredar)» (inherit) in the profile form, an enum select,
  a list of strings, a JSON textarea for anything else); each value is written at its `x-path`. The free «Otras opciones» (Other
  options) editor appears only when the schema does not say `additionalProperties: false` (`allowsFreeOptions`,
  `providerSchema.ts:104`). Values the schema does not show are kept and listed under the form («Se conservan sin mostrar, porque
  no aplican a …», "kept without being shown, because they do not apply to …"). Without a schema, or with a service type the
  catalog does not know, the fixed fields and the `BaseUrl` rule apply. The validation issue code for a missing required property is
  `required-missing` (`features/environment/model/environmentValidation.ts:13`, `:203`).
- **Profile form** (`features/environment/ProfileForm.tsx`): shows the profile-scoped properties of its provider's schema. The model
  is a combobox over the provider's `Models` plus the last queried listing (`features/environment/useProviderListings.tsx`: in
  memory, one per provider, shared by the Providers and Profiles tabs); «Consultar modelos» (Query models) is disabled while the
  configuration has unsaved changes, because the server lists from the saved configuration (`disabledReason`). Picking or typing a
  model the provider does not declare adds it to the provider's `Models`, with the listing's prices when it has them
  (`features/environment/forms/ProviderModelPicker.tsx`, `pick`).
- **«Por defecto (todos los perfiles)»** (Default, all profiles) (`features/environment/ProfileDefaultsForm.tsx:13`,
  `ProfilesEditor.tsx`): the first entry of the profiles list, not a profile; it edits `ProfileDefaults.Inference`. Its fields are
  the union, by `x-path`, of the profile-scoped properties of the service types the package's providers use (`unionProps`,
  `providerSchema.ts:107`); it is absent from the saved configuration when empty
  (`features/environment/model/environmentMapping.ts:387-391`).
- **Model list editor** (`features/environment/forms/ModelListEditor.tsx`, `forms/ProviderModelPicker.tsx`): adds models from the
  provider's listing (context window and prices in the option label) and copies the prices into the `Models` entry.
  `allowsCustomModel` decides between pick-or-type and a strict select (`shared/ui/Combobox.tsx`, `allowCustom`); a `builtin` source is
  reported as a fixed list of the service (`features/environment/model/listing.ts`, `describeSource`).
- The step inspector shows `profileName` as a profile drop-down; step-scoped inference (`x-scope: step`) is not rendered (the
  framework has no declarative per-step inference).

### 13.3 The `timeout` of a step is a duration in the YAML and whole seconds in the document

A step's `timeout` is `StepBase.Timeout` (`TimeSpan?`); the YAML v2 factory converts through JSON and a bare integer does not convert
to `TimeSpan` (the step «could not be created»). The designer therefore types it in seconds and writes a duration.

- **Units.** In the designer the step's `timeout` is **whole seconds** (an integer ≥ 1). In the document
  (`StepNode.Properties["timeout"]`) it is that integer; in the YAML it is the duration the framework converts, the invariant
  `TimeSpan.ToString("c")` (`00:53:20`, `1.00:00:00` from 24 h). The conversion is `Documents/StepTimeout` (`TryGetSeconds`, `Format`,
  `TryParseDuration`; `Documents/StepTimeout.cs:13-54`) and happens in `YamlEmitter` (seconds → duration) and `YamlReader` (duration →
  seconds), for every step type, containers included. The YAML round trip is kept.
- **Catalog.** `StepCatalog` replaces the untyped `timeout` of every step type with
  `{ "type": "integer", "minimum": 1, "description": "Límite de tiempo del step, en segundos (entero, mínimo 1). Vacío: usa el de la pestaña «Tiempos».", "x-editor": "seconds" }`
  (the description is shown in the UI: "time limit of the step, in seconds (integer, minimum 1); empty uses the one of the «Tiempos»
  tab"; `Catalog/StepCatalog.cs:350-351`). The inspector's number field renders it (integer, ≥ 1; empty removes the property, which
  then takes the limit of the «Tiempos» tab).
- **Reading.** `YamlReader` accepts a duration (`hh:mm:ss`, `d.hh:mm:ss`, plain or quoted; no fractions of a second, no zero or
  negative) and an **integer**, which is read as **seconds** (older designer builds wrote it). The integer case adds a warning to
  `WorkflowReadResult.Warnings` (`YamlReader.LegacyTimeoutWarning`: «timeout numérico interpretado como segundos; se reescribirá como
  duración», "numeric timeout read as seconds; it will be rewritten as a duration"; `Documents/YamlReader.cs:43`) and
  `WorkflowReadResult.Yaml` is the read text with that scalar rewritten **in place** (`timeout: 3200` → `timeout: 00:53:20`; no line
  moves, so line maps and error positions stay valid). Anything else (`soon`, `0`, `-5`, `1.5`, a quoted `"3200"`, a list) is kept as
  read: the reader does not refuse the package, the validator reports it.
- **Validation.** `WorkflowCompiler.PreCheck` (`Validation/WorkflowCompiler.cs:64`) reports a `timeout` that is not a whole number of
  seconds ≥ 1 as an error of the step, on the line of its `timeout` key, **before** the factory builds the step. The warning of a
  numeric timeout reaches `ValidationResult.Warnings` by the YAML paths (`ValidateYamlAsync`, `ValidatePackageAsync`: CLI `validate`)
  and, for the editor (which validates the document, not the file), `ValidateAsync(package, document)` re-reads the package's saved
  `workflow.yaml` and adds the same warning for the steps the document still has (`Validation/WorkflowValidator.cs:63-99`, `:146`):
  it stands until the workflow is saved, which writes the duration.
- **Execution.** The engine always receives the duration: a run of a document emits it; a run of a package's own `workflow.yaml`
  (CLI `run x.zip`, `source: saved`, resume) compiles `WorkflowReadResult.Yaml`. The warning is also the first `log` event of the run
  (level `warning`, `data.source` = `workflow`; `Execution/RunManager.cs:898-909`). The suspension snapshot stores the rewritten text.
- **Interaction with `Timeouts` by type.** `TimeoutSettings.Apply` only sets `StepBase.Timeout` on steps whose value is still null,
  so the step's own `timeout` wins over `Timeouts.Steps[tag]` and over the container default (test
  `The_timeout_of_the_step_wins_over_the_limit_of_its_type`, `WorkflowDesigner.Core.Tests/StepTimeoutTests.cs:240`). The workflow
  limit still bounds the whole run.
- **Limitations.** The column of a `timeout` error is not reported (the line map keeps lines only). The web editor shows the legacy
  warning only when it validates a package whose saved file still has the number; a document pasted as YAML into the editor is read
  by the same reader but its warning is not shown.

### 13.4 `ExecStep` in the designer: category `system`, trust to run, policy and CLI notices

The framework has the step `ExecStep` (`AITaskAgent.Core/Steps/ExecStep.cs`, [`docs/guides/yaml-pipelines.md`](../guides/yaml-pipelines.md)):
it runs an external program (not through a shell) and its result is the text of stdout. A package that carries one runs a program
with the user of the backend or the CLI, so it is treated like the MCP `Stdio` servers: shown, confirmed once, and checked again
when it changes. All of this is in `Samples/`; the framework is not involved.

- **Catalog.** `StepCategories.System = "system"` (`Catalog/CatalogDto.cs:163`). `StepCatalog.CategoryOf` has a rule **per type**
  before the one per assembly (`SystemSteps`, today `ExecStep`; `Catalog/StepCatalog.cs:249-273`). The designer adds to the schema
  what the framework's does not say: `inheritEnvironment` as `enum: ["minimal", "all"]` with `default: "minimal"`, `args` as `array`
  of `string` and `okExitCodes` as `array` of `integer`, and `x-literal: true` on `executable` (it takes no templates)
  (`DescribeExecProperty`, `Catalog/StepCatalog.cs:301-309`). `env` already arrives as `object` with
  `additionalProperties: { type: string }`.
- **Inspector.** `schemaToFields` (`ClientApp/src/features/inspector/schemaToFields.ts`) has two field kinds for this: `intList` (a
  list of integers, committed only when every item is an integer) and `stringMap` (any `object` whose `additionalProperties` is a
  string and has no properties of its own: name/value rows; a repeated or empty name is an error and does not reach the document).
  Both are reusable by any step. A field with `x-literal` shows a permanent note («Valor literal: no admite plantillas ({{ }}); se usa
  tal cual», "literal value: no templates; used as is"; `features/inspector/PropertyRow.tsx:29`). The palette and the canvas know
  `system` (label «Sistema» (System), `features/palette/paletteModel.ts:11`; token `--cat-system`, `features/canvas/canvas.css:53`); a
  category the frontend does not know falls into «Otros» (Other) (`paletteModel.ts:12`).
- **Trust.** `PackageTrust` reads the **effective workflow** too (`WorkflowDocument.AllSteps()` through `ExecCommands.Find`, which
  reaches nested steps and the ones inserted from templates; `WorkflowDesignerWeb/Hosting/PackageTrust.cs:27`, `:45`). With one
  `ExecStep` the package needs trust, so a run (working copy, saved zip, session turn) is a 403 `untrusted_package` until confirmed;
  **validating does not need trust** unless the workflow also names tools. `TrustDto.exec` is a list of `ExecCommand`: `stepId`,
  `executable` (literal), `args[{ text, dynamic }]` (`dynamic` when the text has `{{`), `dynamicArgumentCount`, `workingDirectory?`
  and `workingDirectoryDynamic`, `envNames` (sorted; **never the values**) and `inheritsAllEnvironment`
  (`Catalog/ExecCommands.cs:8-32`). `stdin` is not exposed. It is absent when there is none.
- **Hash.** Without commands the hash is the same as for a package without `ExecStep`. With commands it also covers, per command and
  in a stable order (moving a step changes nothing), the executable, the text of each argument, the working directory, the env
  **names** and the inheritance; not env values, not stdin (`PackageTrust.cs:188-213`). A changed command, a new or renamed variable,
  another template, or `inheritEnvironment: all` ask again; a changed env value does not.
- **Edits by the user keep the trust, as with the config.** `PUT /packages/{id}/workflow` (and `PUT …/config`, `save-as`) records the
  hash again after the write **only if the package was trusted before it**: an imported package stays untrusted however it is
  edited. Consequence: a package that was trusted because it had nothing to confirm (created here, or imported without servers,
  folders or commands) and gets an `ExecStep` through the editor is trusted at once; that is the user's own act, like adding an MCP
  server.
- **A run that carries a document is judged by that document.** The editor sends the workflow on screen (`document`) when it runs,
  saved or not, so `PackageTrust.ForRun(id, source, document)` takes the commands from it, not from the working copy
  (`PackageTrust.cs:118`, `Api/RunEndpoints.cs:28-32`). `POST /packages/{id}/trust` accepts `{ hash?, document? }` for the same
  reason: the frontend sends the editor's document, the hash is compared with the one computed for it, and a hash computed for
  something else is a 409 `trust_stale` carrying the current `trust` (`Api/PackageEndpoints.cs:490-500`). Known edge: after
  confirming an unsaved document, `GET …/trust` describes the working copy, which may differ until the workflow is saved; running
  again with that document needs nothing further.
- **Policy (defense in depth).** `Engine/DesignerExecPolicy` (internal) is the `IExecStepPolicy` every run registers, **after**
  `ConfigureEngineServices` so a host cannot replace it with a permissive one. Trust reaches it without Core knowing Web through
  `RunRequest.ExecTrusted` (`[JsonIgnore]`, **false by default**, so a client cannot set it from the body;
  `Execution/RunInfo.cs:50-56`), plus an optional `execTrusted` on `RunManager.ResumeAsync` and `SessionManager.StartTurnAsync`. The
  web host sets it after its 403 check (a resume: only while the package is trusted now; `Api/RunEndpoints.cs:44-51`); the CLI
  always sets it (whoever launches decides). Without it every `ExecStep` is denied with «the package is not trusted for execution in
  this run.». Confinement: the working directory must be inside `FileTools.RootDirectory` (empty = the process's working directory)
  or one of `AdditionalAllowedDirectories`; with `FileTools.Enabled = false` only the process's directory remains; a step with no
  `workingDirectory` runs in the root; a relative one is taken against it. Anything outside is denied (also `..`, and a sibling that
  only shares the prefix) (`Engine/DesignerExecPolicy.cs:20-70`). It checks the declared path: links and junctions are not resolved,
  and the command itself can still reach whatever its user can: it is not a sandbox. A package that declares no folders is therefore
  confined to the backend's working directory.
- **CLI.** `package info` prints one `exec:` line per command (step, executable, arguments with how many are dynamic, working
  directory, env names, inheritance; `exec` array in `--json`) and the same warnings. `run` and `validate` print one stderr line per
  command, without secrets and without asking (`WorkflowDesigner.Cli/PackageSupport.cs:160-176`):
  `warning: this package runs the external command 'x' (step 'go': 3 argument(s), 1 dynamic; sets A, B; inherits the whole environment)`.
- **Result tab.** The error of a failed command is shown as it comes (`errorType` `Exception:ExecStepException`): the message carries
  the exit code and the end of stderr, and line breaks are kept.
- **Limitations.** No sandbox (a command can read secrets in the files its user can read, and `inheritEnvironment: all` gives it the
  backend's environment, keys included; the dialog says so). The trust gate of the tools listing and of validation with tools uses
  the whole package's trust, so an untrusted package with commands and tools asks before listing tools even though the commands
  would not run. Env values are shown in the inspector as plain text.

### 13.5 The workspace lives outside the repository and can be opened from the application

A user's workspace may hold encrypted keys (`enc:v2`), so by default it is not inside the repository, and the application can open
another workspace. Only `Samples/` is involved; the framework is not.

- **Location and settings.** The default workspace is `%USERPROFILE%\WorkflowDesigner\workspaces\default`
  (`~/WorkflowDesigner/workspaces/default` on Linux and macOS; `Workspace/WorkspaceLocations.cs:37-39`). The user settings are
  `%LOCALAPPDATA%\WorkflowDesigner\settings.json` (`~/.local/share/WorkflowDesigner/settings.json`) with
  `{ "lastWorkspace": "...", "recent": ["..."] }` (at most 10, the most recent first, no duplicates; read tolerantly, written
  atomically; a relative path in the file is ignored) (`Workspace/UserSettings.cs:14-18`, `:51-68`). The same file also holds NuGet
  settings (§20.2). `Workspace/UserSettings.cs` (`UserSettingsStore`) and `Workspace/WorkspaceLocations.cs` take every path as a
  parameter, so no test reads or writes the real profile.
- **Order at start-up.** The explicit option `WorkflowDesigner:Workspace` (command line, environment variable or appsettings;
  relative = against the content root) > `lastWorkspace` (only if that folder still exists) > the default location
  (`WorkflowDesignerWeb/Program.cs:38-52`, `Workspace/WorkspaceLocations.cs:42-57`). The resulting folder is created and seeded with
  `SampleWorkspace` (no keys: `${OPENAI_API_KEY}`) when it has no files. Two keys exist for hosts and tests:
  `WorkflowDesigner:SettingsFile` and `WorkflowDesigner:DefaultWorkspace`. An explicit workspace is **not** recorded in the settings (a
  one-off override must not change what the next plain start opens); one that comes from `lastWorkspace` or the default is recorded
  at start, and every workspace opened from the application is (`Hosting/WorkspaceSwitcher.cs:51-70`).
- **`WorkflowDesigner:DataDirectory`** belongs to the start-up workspace: a workspace opened later keeps `<workspace>/data` (a shared
  data folder would mix the sessions and suspended runs of two workspaces). Opening the start-up workspace again brings the setting
  back (`Hosting/WorkspaceSwitcher.cs:58`, `:150`, `:163`).
- **A replaceable container.** Everything bound to the workspace root (`PackageStore`, `LibraryStore`, `RunManager`,
  `SessionManager`, `WorkspaceMigration`, the catalog, validator, `ToolCatalog`, `SecretsManager`, trust) lives in a **child
  container** owned by `WorkspaceHost` (Core). `OpenAsync(path)` builds the container of the new workspace first (nothing changes if
  that fails), then swaps it and disposes the old one (which releases its package locks and cancels nothing: callers check first).
  What is not bound to a root is created once and shared by all containers: the secret protector and the `MasterKeyProvider`, so
  **the master password that was unlocked stays unlocked** (the verifiers belong to each package and library; a workspace whose
  packages were sealed with another password reports the usual 422 `wrong_master_key` / locked keys). The options in use are cloned
  (`WorkflowDesignerOptions.CloneFor`, `WorkflowDesignerOptions.cs:43-51`; `WorkspaceHost.cs:74-79`), so what a host changed in them
  (`ConfigureEngineServices`...) carries over. The CLI and the Core tests do not switch and use `AddWorkflowDesigner` directly.
- **How the web resolves services per request.** The endpoints ask for `PackageStore`, `RunManager`... as parameters. Those types are
  registered in the backend's container as transients that read the host's current container (for start-up code and tests), and a
  middleware (`UseWorkspaceServices`) gives each request a thin `IServiceProvider` that answers the bound types from the host **at
  that moment** and everything else from the request scope (`Hosting/WorkspaceServices.cs:24-96`). Resolving them through the request
  scope would dispose a store or a run manager at the end of the request. The list of bound types is one array
  (`WorkspaceServices.Bound`); a new service that depends on the root must be added there.
- **API.** `GET /api/workspace` → `{ path, name, isDefault, isSample, source: explicit|last|default|opened, gitRepository?,
  dataDirectory, defaultPath, recent: [{ path, name, exists, current }] }` (`Hosting/WorkspaceSwitcher.cs:10-28`). `isSample` is true
  while the workspace holds only the seeded packages. `gitRepository` is the folder with a `.git` (directory or file) at or above the
  workspace, else absent. `POST /api/workspace/open { path, create?, discard? }` → the same body (`Api/WorkspaceEndpoints.cs:12-16`).
  Same guards as the rest: loopback only and `CrossSiteGuard`.
  - **Validation (400, `code`).** `invalid_path` (empty, not absolute, device path, drive root, the profile folder or other
    well-known user folders, a system folder, a file, missing folder, missing parent when creating), `nested_workspace` (inside the
    open workspace or around it; the same folder is a no-op), `not_a_workspace` (opening a folder without `workflows`, `library` or
    `data`), `not_empty` (creating in a folder with entries) (`Workspace/WorkspaceLocations.cs:96-177`). `create` needs a new or empty
    folder whose parent exists: **nothing is written outside the new workspace**, and it is seeded with the examples.
  - **Conflicts (409).** `runs_active` while a run is starting or executing (suspended runs wait on disk and do not count);
    `unsaved_changes` with `packages: [{ id, name }]` when an edit session has changes that are not in the zip (the working copy
    autosaves each edit, so this is what a failed save or a conflict left pending; the canvas and drafts are the client's).
    `discard: true` confirms. On success the edit sessions of the old workspace are closed and their working copies deleted, the new
    container replaces the old and the workspace is recorded (`Hosting/WorkspaceSwitcher.cs:90-161`). If building the new workspace
    fails after the sessions were closed, the old workspace stays open.
  - One switch at a time. A request that was already running against the old container when the switch happens is not interrupted
    (single-user local tool; the check for runs is the guard).
  - The migration of the flat format and its banner work per workspace: the frontend asks again after a switch.
- **Frontend.** The header has a «Workspace» control (`ClientApp/src/features/workspace/WorkspaceControl.tsx`): name and abbreviated
  path (full path in the tooltip, a warning mark inside a repository) that opens the «Abrir workspace» (Open workspace) dialog: a
  path field (the browser cannot browse the file system; the server validates), the recent list (click to open; the open one and
  those that no longer exist are disabled), «Abrir» (Open) and «Crear aquí» (Create here), and a permanent alert when the workspace
  is inside a git repository («Este workspace está dentro de un repositorio: las claves cifradas podrían subirse», "this workspace is
  inside a repository: the encrypted keys could be pushed"; `WorkspaceControl.tsx:92`). `WorkspaceProvider` (`ClientApp/src/state/workspace.tsx:18`,
  mounted in `app/providers.tsx:30`) holds the info and re-mounts everything below it with a new `key` after a switch, so packages,
  runs, sessions, trust and the route start clean (the URL goes back to `#/designer`). Unsent changes on screen are confirmed before
  calling the server, and a 409 `unsaved_changes` lists the packages and asks again with `discard`. The mock implements the same
  routes, validations and 409s (`api/mockWorkspace.ts`).
- **Limitations.** The seed always brings the three examples (`hello-script`, `greet-llm`, `ask-and-continue`;
  `Hosting/WorkspaceSwitcher.cs:46`); a fully empty new workspace is not offered. No folder browser. A workspace inside a repository,
  such as the repository's `Samples/WorkflowDesignerWeb/workspace`, can be opened (the dialog warns). The CLI does not read the user
  settings: it always takes `--workspace`.

## 14. Step hooks, validators and result validators

Built in the framework; the designer consumes it as described under §14.5 and §14.7.

### 14.1 Types

| Type | Project / namespace | What it is |
|---|---|---|
| `IHookRegistry`, `HookRegistry` (default, `Add(name, kind, hook, description = null, source = "host")`), `HookInfo`, `HookKind` (`Hook`, `StepValidator`, `ResultValidator`) | `AITaskAgent.Abstractions` / `AITaskAgent.Core.Hooks` | Named delegates a YAML step references. A name is unique across kinds and sources: registering it twice throws. `TryGet(name, kind, delegateType, out hook)` rebinds with delegate variance; `List()` feeds diagnostics and the designer. Registered as singletons (`HookRegistry` and `IHookRegistry`) by `AddAITaskAgentYaml()`. |
| `IResultValidator`, `StepHookException` | `AITaskAgent.Abstractions` / `AITaskAgent.Core.Hooks` | Validator of the response itself; the exception that wraps a failing hook or validator and names it and the step. |
| `StepResult.ResultValidators` / `AttachResultValidators(...)` | `AITaskAgent.Abstractions` | Validators stamped on a result by its step. The virtual `StepResult.ValidateAsync` runs them after the result's own check. Not persisted with the pipeline context: the step stamps them again on every result. |
| `HookAttribute`, `ValidatorAttribute`, `ResultValidatorAttribute`, `ResponseTypeAttribute` | `AITaskAgent.Abstractions` / `AITaskAgent.Core.Hooks` | The attributes of a package's C# unit (§15.3), shared with the plugin loader. |
| `StepHooks` (record), argument records (`PostProcessArgs`, `FinalizeArgs`, `TimeoutArgs`, `EnrichActivityArgs`, `EnrichStartedArgs`, `EnrichCompletedArgs`, `ValidateArgs`, `ResultValidateArgs`), `HookAround<TArgs,T>`, `HookVirtualAttribute`, `HookCodeOnlyAttribute`, `HooksTypeAttribute`, `HookSlots`, `HookSlot`, `HookDispatch`, `DelegateValidator`, `DelegateResultValidator`, `SchemaResultValidator`, `ResponseSchemaBuilder` | `AITaskAgent.Core` / `AITaskAgent.Core.Hooks` (`ResponseSchemaBuilder` in `AITaskAgent.Core.Execution`) | Hook slots and their dispatch. They live in Core because the arguments carry `StepBase`. `StepHooks.OnTimeout` (`TimeoutArgs`) is marked `[HookCodeOnly]`: it is set from code only and is not a `hooks:` slot. |
| `LlmStepHooks : StepHooks` + arguments (`BuildMessageArgs`, `ConfigureRequestArgs`, `ParseResponseArgs`, `SelectConversationArgs`, `ConversationCreatedArgs`, `ToolLimitArgs`, `ToolLimitReason`, `ToolLimitDecision`) | `AITaskAgent.Extensions.Llm` / `AITaskAgent.LLM.Steps` | LLM-only slots. `BaseLlmStep` declares `[HooksType(typeof(LlmStepHooks))]`; `YamlLlmStep` inherits it. |
| `IHookOutcome<T>`, `HookForms` (`After`, `AfterTypeOf`, `AfterAsAround`), `IHookData<TSelf>`, `HookDataMember` / `HookDataMember<TArgs>`, `HookDataProperty`, `HookData` (`MembersOf`, `Read`, `Write`, `ToJson`, `ToText`, `WithValue`, `Convert`), `IHookFactory`, `IValidatorFactory`; `HookSlot.AfterType` / `AcceptedTypes` / `ArgsType`, `HookSlots.Bound` | `AITaskAgent.Core` / `AITaskAgent.Core.Hooks` | The after form of the around slots (§14.6), the data view a hook in another language receives (§18.8), and the factories that build hooks and validators whose name carries a prefix (`js:`) instead of being registered. |

`StepBase` has `Hooks` (`StepHooks?`, `[JsonIgnore]`), `ResultValidators` (getter only, `[JsonIgnore]`), `AddResultValidator`, and the
virtual `PostProcessAsync`. `Enrichable` is `[JsonIgnore]` and is not configurable from YAML (YAML uses the enrichment hooks instead).
`StepResultFactory.BuildJsonSchema` is internal; its public face is `ResponseSchemaBuilder.Build(Type)` (and `Build<T>()`).

### 14.2 YAML keys

Three structural keys, valid on every step that derives from `StepBase` (rejected with a message on any other step type), resolved by
`YamlPipelineFactory` after `inputSchema`/`outputSchema` and before `dependsOn` (the binder is `HookBinder`, in `AITaskAgent.Yaml`):

```yaml
- id: Auditor_Errores
  type: LlmStep
  outputSchema: Finding
  validators: [Findings.NoDuplicates]          # semantic: IStepValidator (registry kind StepValidator, or an IStepValidator service by Id)
  resultValidators: ["schema:Finding", Findings.Check]   # the response's own contract (registry kind ResultValidator, IResultValidator service, or the built-in schema:<registered schema>)
  hooks:                                       # slot -> registered hook name
    postProcess: Reports.AttachProvenance
    onFinalize: Notes.End
    onConversationCreated: Notes.Begin         # LLM-only slot
    onToolLimit: Auditor.FinalAnswer           # LLM-only slot
```

A name whose prefix belongs to a registered `IValidatorFactory` (validators) or `IHookFactory` (hooks), such as `js:<library>.<function>`, is
built by that factory before the registry is asked (§18.7, §18.8).

Errors are build errors that name the step, the key and, when useful, the available names: unknown name, a name of another kind, wrong
signature (both the registered signature and the accepted ones are shown), unknown slot (the valid slots are listed; LLM slots are not valid
on a non-LLM step), the same validator name in the registry and in DI («defined more than once»), unknown or unregistered `schema:` name. A
`resultValidators: ["schema:X"]` that repeats the step's own `outputSchema: X` logs a warning (redundant).

### 14.3 Slots

Delegate types are exact (a compatible delegate is rebound with variance). The signature is the text the designer shows.

| Slot | Delegate | Dispatch | Notes |
|---|---|---|---|
| `postProcess` | `Func<PostProcessArgs, Task>` (after form, writable `args.Result`) or `HookAround<PostProcessArgs, IStepResult>` | virtual `StepBase.PostProcessAsync`, called from the explicit `IStep.ExecuteAsync` after `ExecuteAsync` | per attempt, only for results without error and without suspension data, before validation; the step's own value is the unchanged result (`args.Result` / `next()`); a replaced result must be assignable to the output type (otherwise `StepHookException`, fatal) |
| `onFinalize` | `Func<FinalizeArgs, Task>` | notification, explicit `IStep.FinalizeAsync` (after the virtual) | once, with the final result (success or error); an exception is wrapped in a `StepHookException` |
| `enrichActivityBefore`, `enrichActivityAfter` | `Action<EnrichActivityArgs>` | virtual `EnrichActivityBefore/After` (after `Enrichable`) | exceptions are logged and swallowed; also JavaScript (§18.8, synchronous slots) |
| `enrichStarted` | `Func<EnrichStartedArgs, StepStartedEvent>` | virtual `EnrichStartedEvent` | exceptions logged and swallowed, the event as it was before the hook is used; also JavaScript |
| `enrichCompleted` | `Func<EnrichCompletedArgs, IStepCompletedEvent>` | virtual `EnrichCompletedEvent` | same |
| `buildUserMessage`, `buildSystemMessage` (LLM) | `Func<BuildMessageArgs, Task>` (after form, writable `args.Message`) or `HookAround<BuildMessageArgs, string?>` | virtual `BuildUserMessageAsync/BuildSystemMessageAsync`; `YamlLlmStep` feeds its own rendering to the same dispatcher (`DispatchUserMessageHook/DispatchSystemMessageHook`) | the step's own message (`Prompt`, or the rendered `userPrompt`/`systemPrompt`) is `args.Message` / `next()`; once per invocation round (retries reuse it) |
| `configureRequest` (LLM) | `Func<ConfigureRequestArgs, LlmRequest>` | virtual `ConfigureLlmRequest` | before the JSON response format is applied; also JavaScript |
| `parseResponse` (LLM) | `Func<ParseResponseArgs, Task>` (after form, writable `args.Result` and `args.Error`) or `HookAround<ParseResponseArgs, (IStepResult? Result, string? Error)>` | virtual `ParseLlmResponseAsync` | the built-in parsing is `args.Result`/`args.Error` / `next()`; an `Error` (or a null result) retries the step with it as feedback |
| `selectConversation` (LLM) | `Func<SelectConversationArgs, Task>` (writable `args.UseHistory`) | decision at the call site in `ExecuteAsync` (private `SelectConversationAsync`), first attempt of each round, right after the virtual `GetConversationContext` | the virtual's choice is the default (`UseHistory` = it returned the context's conversation: `true` for `BaseLlmStep`, `UseConversationHistory` for `YamlLlmStep`, `false` for `StatelessTemplateLlmStep`); `true` = the context's conversation, `false` = a fresh `ConversationContext` with the history's `MaxTokens` and token counter; unchanged = the virtual's own object; runs before the round's bookmark and `onConversationCreated`; must be idempotent (runs again on a fallback round); an exception is a `StepHookException` (fatal, no retry, no fallback, no model call) |
| `onConversationCreated` (LLM) | `Func<ConversationCreatedArgs, Task>` | notification at the call site (first attempt of each round) | must be idempotent (also fires again after a provider fallback); the only C#-only slot (§18.8) |
| `onToolLimit` (LLM) | `Func<ToolLimitArgs, Task<ToolLimitDecision>>` | decision at the call site in `ExecuteAsync`, right after the tool loop | see §14.4 |

Validators are not slots. `validators` fill the `StepBase.Validate` list (`DelegateValidator` wraps a registry delegate; the first failure
short-circuits; a failure is a `Semantic` validation event and a retry of the whole step). `resultValidators` fill `StepBase.ResultValidators`
(stamped on every result and run by `StepResult.ValidateAsync` in the structural slot: a `Structural` validation event and a retry). Result
types that override `ValidateAsync` must call `base` after their own check; the framework's `JsonStepResult`, `LlmJsonStepResult`,
`LlmStringStepResult` and `LlmIntentionResult` do. An exception thrown by a validator (any validator, not only a delegate one) ends the step as
a fatal error (no retry) after finalizing; the delegate validators wrap it in a `StepHookException` that names the validator and the step.

### 14.4 Precedence rules

1. **A hook is the default implementation of its virtual method**, one layer above the built-in behaviour. The most derived override runs
   first; an override that does not call `base` replaces the hook too (inheritance wins over the instance delegate).
2. **R1.** A framework step that overrides a hookable virtual must call `base` or the dispatcher the base uses
   (`YamlLlmStep.BuildUserMessageAsync/BuildSystemMessageAsync` call the dispatcher with their own rendering because the base default,
   `Prompt`, is not their behaviour). `HookReflectionTests` scans the framework assemblies and fails on a new override that does neither.
3. **R2.** Notification hooks (`onFinalize`, `onConversationCreated`) and the call-site decisions (`onToolLimit`, `selectConversation`) fire
   from the call site and cannot be bypassed by an override. `selectConversation` is deliberately **not** dispatched inside the virtual
   `GetConversationContext` (the general rule of §14.6): `YamlLlmStep`, `StatelessTemplateLlmStep` and the AdvancedLlmPipeline sample's
   `CustomStatelessTemplateLlmStep` (through its base) override that virtual without calling `base`, so a dispatch inside it would be skipped;
   it runs right after the virtual, which keeps the rule's meaning (the step's own value is already computed and is the default) for every
   subclass. A turn resumed after a suspension restores its saved conversation and does not run `selectConversation` again.
4. **R3.** At build time the binder logs a warning when the step's most derived declaration of a hook's virtual is an override outside the
   framework assemblies («runs only if … calls base»). Whether it calls base cannot be known without IL, so it is a warning, not an error.
5. **`onToolLimit`.** When the tool loop ends without an answer (`ToolLimitReason.IterationLimit`: `ToolIterationLimitExceededException`;
   `LoopCut`: the repeat detector or `ToolLoopStopRequestedException`), the hook returns `ToolLimitDecision.Fail` (the behaviour without the
   hook) or `ToolLimitDecision.FinalAnswer(prompt)`: the prompt is added as a user message and the model is called once more, in the same
   attempt, with `tool_choice: none` set on a copy of the request (tool definitions stay). The invocation's bookmark and `state.Message` are
   untouched, so `FinalizeAsync` rewinds the tool traffic and the final prompt and writes the original turn's `[user, assistant]` pair, also in a
   stateful step (shared conversation). The usage of the cut turn is added to the final one. A model that still asks for tools in that turn
   has the calls dropped. `SwitchToNextFallback` is not involved. Without the hook nothing changes. There is no `ToolLimitFinalAnswerPrompt`
   property.
6. Hooks are immutable (`StepHooks` is a record replaced as a whole); delegates must be re-entrant and keep state in the `PipelineContext`,
   because one step instance serves concurrent runs and parallel branches.

### 14.5 Designer contract

- `StepTypeDto.hookSlots` (`null`-safe): `[{ "name": "postProcess", "signature": "Func<PostProcessArgs, Task>", "description": "...",
  "signatures": ["Func<PostProcessArgs, Task>", "HookAround<PostProcessArgs, IStepResult>"], "languages": ["csharp", "javascript"],
  "help": "hook.postProcess", … }]`. `signature` is the form the designer writes (the after form of an around slot); every field is listed in
  §14.7. Built from `HookSlots.For(type)`; empty for a step that does not derive from `StepBase`. `StepTypeDto.structural` lists `hooks`,
  `validators`, `resultValidators` for every `StepBase` step; `StepCatalog.StructuralKeys` includes them.
- `GET /api/hooks`: `{ "hooks": [{ "name", "kind": "hook"|"stepValidator"|"resultValidator", "signature", "description", "source" }] }` from
  `IHookRegistry.List()` (plus the `IStepValidator` services as `stepValidator`, source `di`), sorted by name. The hooks of a package's C# unit
  and its JavaScript functions are listed by `GET /api/packages/{id}/hooks` (§15.6). Result validators `schema:<name>` for every schema of the
  package are offered by the designer itself.
- The document model keeps `hooks` (map slot → name), `validators` and `resultValidators` (lists of names) through the YAML reader/emitter
  round trip, validates names against the registry, and warns that a validator on `ExecStep`/`ScriptStep` re-runs the whole step per attempt
  (recommending `maxRetries: 1`).

### 14.6 The after form of the around slots

A hook runs **at the end of the concrete virtual method**, with the method's parameters and the step's own value already computed; whoever
inherits calls `base.Method()` where it needs to, knowing the hook runs there. In the designer a hook has **no `next`**: it receives `args` with
a writable member for the outcome and returns nothing.

- **Slots concerned** (the `HookAround<TArgs, T>` properties of the framework, checked by `HookAfterFormTests`):
  `postProcess` (`args.Result`), `buildUserMessage` and `buildSystemMessage` (`args.Message`), `parseResponse` (`args.Result`, `args.Error`).
  The other slots were never around slots and keep their delegate.
- **Contract:** `IHookOutcome<T> { T Outcome { get; set; } }`, implemented explicitly by the four argument records (and, for the JavaScript
  data view, by `ConfigureRequestArgs`, `EnrichStartedArgs`, `EnrichCompletedArgs` and `ToolLimitArgs`, §18.8); `PostProcessArgs.Result` has
  a public setter; `BuildMessageArgs.Message`, `ParseResponseArgs.Result` and `ParseResponseArgs.Error` are settable properties (null in an
  around hook). `HookForms.After<TArgs, T>(Func<TArgs, Task>)` turns an after-form hook into the slot's `HookAround`:
  `args.Outcome = await next(); await hook(args); return args.Outcome;`. `HookSlot.AfterType` (`Func<TArgs, Task>` when the slot's `TArgs`
  is `IHookOutcome<T>`), `HookSlot.AcceptedTypes` and `HookSlot.Signature` (the after form's text when there is one).
- **Binding.** `HookBinder` takes a registered hook of **either** form, by signature: the property's `HookAround`, or `Func<TArgs, Task>`
  adapted with `HookForms.AfterAsAround`. The after form must return exactly `Task` (delegate variance would also let a `Task<T>` method
  through and its value would be ignored: it is refused). A name of neither form is a build error that names both: «the signature of 'X' is
  …, but slot 'postProcess' expects Func<PostProcessArgs, Task> or HookAround<PostProcessArgs, IStepResult>». `HookAround` stays supported;
  the R1/R3 rules and `HookReflectionTests` are unchanged because the dispatch did not move.
- **Semantics.** The virtual methods dispatch through `HookDispatch.AroundAsync` with their built-in behaviour as `next`, so the order
  (postProcess once per successful attempt, before result validators and validators; build messages once per invocation round; parseResponse
  per response) and the exception rules (a hook exception is a `StepHookException`, fatal, no retry, no provider fallback; `parseResponse`
  with `Error` or a null result retries) are the same for both forms. A replaced `postProcess` result is still checked against the output
  type. Tests: `Tests/HookAfterFormTests.cs` (both forms), `StepHooksTests`/`LlmHooksTests` (around form).

### 14.7 Hooks and validators in the designer

The hooks of a step are edited in the «Hooks» tab of the step inspector (`features/inspector/grid/HooksGrid.tsx`,
`features/inspector/StepInspector.tsx:30`): one row per slot and two rows, `validators` and `resultValidators`, each opening a list dialog.

- **Stubs.** C#: `Task Name(TArgs args)` with `return Task.CompletedTask;` for an around slot (no `next`); a validator stub (C#
  `[Validator]`/`[ResultValidator]` method from `GET /api/code/snippets`, or a JavaScript `exports.<fn> = function (args) { return true; }`) is
  offered by «Crear stub» (Create stub) in the `validators` / `resultValidators` list dialog. JavaScript: `exports.<fn> = function (args) { }`
  added to a package library (`scripts/<lib>.js`, an existing one or a new one) and bound as `js:<lib>.<fn>` (§18.8).
- **The comment of every stub is only the structure of `args`** (one source, `Samples/WorkflowDesigner.Core/Engine/HookDocs.cs`): C# from
  reflection over the arguments record (`// args: PostProcessArgs` then `//   Result: IStepResult — lectura/escritura`, one line per public
  member; the access text is Spanish: `solo lectura` (read-only), `lectura/escritura` (read/write) or `método` (method)); JavaScript from the
  framework's data view (`HookData.MembersOf`) plus `vars`. `HookDocsTests` checks both against the types by reflection. `JsValidatorDocs`
  builds the validator headers and stubs.
- **`HookSlotDto` fields** after `header`: `signatures` (every form the engine binds), `languages` (`["csharp"]` or
  `["csharp","javascript"]`), `jsUnsupported` (why a slot is C#-only), `jsHeader`, `jsMembers` (`JsMemberDto` list, the completion of
  `args.`), `help` (topic). `CodeSnippetDto.help`. `CSharpCompletionItem.Documentation` / `.Container` (`AITaskAgent.Extensions.CSharp`; the
  summary of the symbol's XML documentation, read from `<assembly>.xml` beside each reference by `UnitReferences`) and
  `CodeCompletionItemDto.info` (Web): for the members of hook and validator arguments the designer uses the Spanish one-line meaning of
  `HookDocs.Meanings` instead.
- **Language switch.** Each slot row has a C# | JS radio group (JS disabled for a C#-only slot, with «solo C#» (C# only) written next to it
  and the full reason in its title); the list dialog of `validators` / `resultValidators` has its own, which filters «Añadir…» (Add…) and
  decides the stub's language. No YAML key: the name is the choice (`js:…` is JavaScript), a free slot starts in C#. The code dialog opens in
  the chosen language (`HookCodeDialog.tsx`: `CSharpCodeDialog` / `JsCodeDialog`). JavaScript is available for every slot except
  `onConversationCreated`.
- **Help.** `Samples/WorkflowDesigner.Core/Help/*.md` (embedded resources `Help/<topic>.md`; topics `hooks`, `validator`, `resultValidator`,
  `hook.<slot>` for the 13 slots, and `step.ScriptStep` and `step.CSharpStep`, §14.8), written in Spanish with identifiers in English: when it
  runs, order relative to retries/validation/middleware, every member, what happens on an exception or when the writable member is left alone,
  what JavaScript can do, and an example in C# and JavaScript (C#-only slots say why). `HelpTopics.Read(topic)` only serves names of the
  embedded set (`^[A-Za-z][A-Za-z0-9]*(\.[A-Za-z][A-Za-z0-9]*)?$`). `GET /api/help` → `{ topics }`, `GET /api/help/{topic}` →
  `{ topic, markdown }` or 404 `help_topic_not_found`. The dialog's help panel (button «Ayuda» (Help), and F1) renders it with
  `src/shared/markdown` (own minimal renderer, no dependency), loaded lazily (`lazy` in `HookHelp.tsx`).
- **Completion after `.`** C#: Roslyn, with the documentation above in the popup; `args.`, `args.Result.`, nested members and the unit's
  types (`CSharpCompletionTests.Nested_members_complete_after_each_dot`). JavaScript (`src/shared/code/completion/scriptGlobals.ts`): `args.`
  from `jsMembers` (a hook) or the validator's members, nested objects (`args.step.`, `args.response.`), the step's
  `outputSchema`/`inputSchema` for `args.result.`/`args.input.`, the members of a string, number or array by type, the standard globals,
  `console.`, `host.<object>.<method>` and `require('…')`; each item shows its type and meaning.
- **Editor load failure.** When the CodeMirror chunk fails to load, `CodeEditor` (`src/shared/code/CodeEditor.tsx`) shows «El editor
  avanzado no se pudo cargar…» (the advanced editor could not be loaded) with «Reintentar» (Retry) and logs the reason with `console.error`.

#### The code dialog (editable from the start, docked help, «Comprobar»)

- **Editable from the start.** A free slot or validator opens the **whole** `csharp/shared.cs` (or JavaScript library) with the stub already
  inserted in the working text, unsaved and editable. The name field («Nombre del método» / «Nombre de la función»: method / function name)
  renames the inserted declaration in place (`renameMethod` / `renameJsFunction` in `domain/hookStub.ts`). JavaScript: the function goes to
  the first library of the package, or to a new `hooks` library. A slot whose stub is already in the unit under the suggested base name
  (`<StepId>_<Slot>`, `findSlotStub`; JavaScript `findJsSlotStub`) opens that method and binds it, without inserting a duplicate. A bound name
  the unit **declares** opens its code even when it is not registered (`findHookLine`). Accept saves when there are changes and binds what was
  created; Cancel discards it all. A read-only preview remains only when no package is open.
- **Locked editor: reason and action** (`HookCodeParts.tsx`, `codeLockOf` + `CodeLockNotice`): no package → «No hay ningún paquete
  abierto…» (no package is open); read-only → who holds it and to close it in the other process and reopen the package; C# of an untrusted
  package → «Confiar…» (Trust…), wired to `usePackages().ensureTrusted()`. JavaScript needs no trust.
- **Wider dialog with the help docked.** `EditDialog className="hook-dialog"` (`features/inspector/hookCode.css`): `min(1500px, 96vw)` wide,
  `min(80vh, 900px)` tall, code on the left and the Markdown help on the right, visible by default. Hiding it is remembered in the
  `localStorage` key `wd.hookCode.help`. Below 900 px the panes stack.
- **«Comprobar» (Check).** A button and an automatic check 1 s after typing stops (`useCodeCheck`, `AUTO_CHECK_MS`) call
  `POST /api/packages/{id}/code/check` (core-api «Code editor») with the editor's text: «Sin errores» (no errors), or the list of problems
  where each one with a line moves the caret there; the same problems are marks in the editor. It never saves.

### 14.8 The code of the code steps: log, progress, check and help

What the code of a `ScriptStep` or a `CSharpStep` logs and reports reaches the run's events. Backend contract:

- **Log reaches the run viewer in both languages.** `RunLogForwarder` (`Execution/RunEventChannel.cs`, the logging provider of a run's engine)
  forwards two kinds of category as `log` events, Information and above: the `ScriptStep` category (the step is the `Step` value of the line)
  and `CSharpStep.<step id>` (`StepCall.LogCategoryPrefix`; the step is the rest of the category). `data.source` is `script` or `csharp`.
  Nothing else is forwarded (the engine's own logging stays out).
- **Progress shortcut in both languages**, the same `StepProgressEvent` of the step: C# `call.Progress(message, current = null,
  total = null)` and `Task call.ProgressAsync(message, current = null, total = null, eventType = "progress")` (`AITaskAgent.Extensions.CSharp`,
  §15.2); JavaScript `progress(message, current?, total?)` (§18.9), in the code of a `ScriptStep` only. `RunEventMapper` turns a
  `StepProgressEvent` into `step.progress` with `data = { eventType, current, total }`.
- **`POST /api/packages/{id}/code/check-step`** — body `{ "language": "javascript" | "csharp", "stepType"?: "ScriptStep" | "CSharpStep",
  "stepId": string, "text": string, "uses"?: [string], "allow"?: [string] }`. It checks the code of **one step** without saving it, the way a
  run compiles it, with the same answer, guards, gate (two checks at once), timeout (`WorkflowDesigner:CodeCheckTimeoutMilliseconds`,
  20 000 ms by default; 200 `{ timedOut: true }`) and guarantees as `POST …/code/check` (§14.7): nothing is written, loaded or cached, and none
  of the author's code runs in this process; it needs no trust. `javascript`: `text` is the step's function in one bundle with the libraries
  of the run's catalog, compiled in a script worker and **not run** (`PackageScripts.CheckStepAsync`). Another library that does not compile
  is a **warning** with its `file`. With `uses` (and `allow`) the static hints of the validation are added (`ScriptChecks.Check`:
  `script_library_unknown`, `script_host_function_unknown`, `script_require_not_declared`, `script_host_call_not_allowed`,
  `script_host_function_not_granted`, with their line); without `uses` they are skipped. An empty script is the error `script_empty`.
  `csharp`: `text` is the body of the step's method over the package's unit (the **saved** `csharp/shared.cs`, the schemas and the locked
  NuGet packages, never downloaded), through `CSharpUnitCompiler.CheckAsync` (`PackageUnits.CheckStepAsync`); the other `CSharpStep`s of the
  workflow are not part of it. `line`/`column` (1-based) are positions **in `text`** (JavaScript: `ScriptSyntaxIssue.Column`, which takes the
  function header out of the first line's column; C#: `CSharpDiagnostic.CodeLine`); a problem elsewhere (`csharp/shared.cs`,
  `schema:<name>`, `scripts/<other>.js`) carries `file`. A missing `return` in C# has no line (the compiler reports it on the closing brace of
  the generated method). Errors: 400 for a missing `text` or `stepId`, `unsupported_language`, `unsupported_step_type` (a `stepType` that does
  not match the language); 413 over 256 Ki characters; 404 for a package that is not open.
- **Help.** Two topics, `step.ScriptStep` and `step.CSharpStep` (`Help/step.<Tag>.md`, served by `GET /api/help/{topic}`): what the code is,
  input and pipeline variables, log and events, failing on purpose, retries, time and cancellation, trust and isolation, libraries, queuing
  steps, the step's properties, examples and the usual error messages. `HelpTopics.ForStep(tag)` gives the topic of a step type; the catalog
  names it in **`StepTypeDto.help`** (only on `ScriptStep` and `CSharpStep`). `StepCodeTests` keeps the help honest: every C# example compiles
  as a step body, every JavaScript example compiles, the loop and retry examples run, and the properties table is the catalog's.
- **Completion.** `call.` completes through Roslyn (§8.1), so `Progress` and `ProgressAsync` are offered; the members of `StepCall` carry a
  Spanish one-line meaning (`Engine/StepCodeDocs.cs`, as `HookDocs.Meanings` does for hook arguments). The JavaScript globals are a client-side
  list (`ClientApp/src/shared/code/completion/scriptGlobals.ts`); the backend's syntax check compiles and does not resolve names, so it never
  flags an unknown global.

### Framework: hooks (phase A, contract §14)

- **Where the types live.** `IHookRegistry`/`HookRegistry`/`HookInfo`/`HookKind`, `IResultValidator` and `StepHookException` are in
  `AITaskAgent.Abstractions` (`StepResult` needs them); `StepHooks`, the arguments, `HookSlots` and the delegate validators are in
  `AITaskAgent.Core` (the arguments carry `StepBase`); `LlmStepHooks` is in `AITaskAgent.Extensions.Llm`. The Yaml project does not reference
  the LLM extension, so the binder is generic: a step type declares its hooks record with `[HooksType]` and `HookSlots.For(type)` enumerates
  the slots by reflection.
- **Result validators** are attached to each result by `StepBase` (replace, not append, so a passthrough step does not inherit an upstream
  list) and run by the virtual default of `StepResult.ValidateAsync`. `RetryMiddleware` catches any exception (other than a cancellation)
  thrown by the two validation calls and ends the step as a fatal error after finalizing. `CriticResult` of the AdvancedLlmPipeline sample
  overrides `ValidateAsync` without calling `base`: it is not YAML-usable.
- **`ValidateArgs` has no `Attempt`** (neither `IStepValidator` nor `StepBase.Validate` carry it) and result validators run with
  `CancellationToken.None` (`IStepResult.ValidateAsync` has no token). Both are interface limits.
- **`YamlLlmStep.BuildUserMessageAsync/BuildSystemMessageAsync` do not call `base`**: they call the same protected dispatcher the base default
  uses, with their own rendering as `next`. `BaseLlmStep.FinalizeAsync` awaits `base.FinalizeAsync` on every exit; `onFinalize` itself is
  dispatched from the explicit `IStep.FinalizeAsync`.
- **`onToolLimit` is implemented in `ExecuteAsync` (`HandleToolLimitAsync`), not in `SwitchToNextFallback`.** The final answer is a second
  call inside the same attempt (no fallback round, no `attempt` reset). `tool_choice: none` goes on a copy of the request, so a later retry of
  the same invocation can call tools again. The usage of the tool loop (also when it hit the iteration limit) is summed with the final call's.
- **`tagHandlers` by name from DI is not supported:** `YamlPipelineV2Tests.An_LlmStep_rejects_the_inherited_properties_that_do_nothing_in_YAML`
  states that `tagHandlers` is rejected in YAML.
- **Catalog tests:** `CatalogTests.Serializes_to_the_contract_shape` and `Structural_keys_are_not_parameters` cover `hookSlots` and the three
  structural keys. The frontend only uses `structural.includes(...)`, so unknown keys are harmless.

### Designer: hooks, validators and result validators (phase B, contract §14.5)

- **Document.** `StepNode` has `Hooks` (`OrderedDictionary<string,string>`, slot → name), `Validators` and `ResultValidators`
  (`List<string>`), all optional and omitted when empty, next to `inputSchema`/`outputSchema` (the DTO is `StepNodeDto` in the frontend).
  `YamlReader` reads the three keys out of `properties` (a malformed value is a located error: «'hooks' must be a mapping…», «'validators'
  must be a list of names»); `YamlEmitter` writes them after `outputSchema` and before the properties; `TemplateEngine.Clone` copies them
  (names are not templates: `${{ params }}` does not apply to them).
- **`HookCatalog` (Core, `Engine/HookCatalog.cs`).** `List()` builds a throw-away engine collection (with `ConfigureEngineServices`) and
  returns the `IHookRegistry` entries plus every `IStepValidator` service not already listed by name (`source: di`), sorted by name, as
  `HookInfoDto { name, kind, signature, description, source }`. `ListForAsync(package)` adds the hooks of the package's C# unit and its
  JavaScript functions (`PackageHooksDto`, §15.6). It is one of the services `WorkspaceServices` binds to the open workspace. Signatures are
  text built by `HookSignatures.Describe` (C# keywords and tuples: `Func<ValidateArgs, Task<(bool, string)>>`; tuple element names and
  nullable annotations do not survive reflection). **A host registers hooks in `WorkflowDesignerOptions.ConfigureEngineServices`** (replace
  the `HookRegistry`/`IHookRegistry` singletons with its own registry, or add `IStepValidator` services): validation, runs and
  `GET /api/hooks` all build their engine collection through it.
- **`GET /api/hooks`** (`CatalogEndpoints`): `{ "hooks": [HookInfoDto] }`, global to the workspace; empty when the host registers nothing.
- **Validation (`Validation/HookChecks.cs`).** After `PreCheck`, when a step uses any of the keys: every problem at once and located on the
  key's line: unknown name («'X' is not a registered step validator. Available: …»), a name of another kind («'X' is a step validator, not a
  hook»), unknown slot («'nope' is not a hook slot of 'ScriptStep'. Valid slots: …»), a step type that does not accept the key, and
  `schema:<Name>` naming a schema that the package does not have. The signature of each delegate is checked by the factory when the pipeline
  is built, so a wrong signature arrives as the factory's error. Warning (never an error): `ExecStep`/`ScriptStep` with a validator or result
  validator **and an explicit `maxRetries` above 1** (the message, in Spanish, says the whole step is repeated on every attempt and recommends
  `maxRetries: 1`). Both steps default to `MaxRetries = 1` (`ExecStep.cs:94`, `ScriptStep.cs:124`), so without an explicit value the warning
  is not emitted.
- **CLI.** `validate` prints warnings and errors; `list-steps` shows `hook slots: …` per step (and `hookSlots` in `--json`); `list-hooks
  [--json]` lists what the engine itself offers (nothing, unless the CLI is linked to a host that registers some).
- **Frontend.** `state/hooks.tsx` (`HooksProvider`/`useHooks`; `useHooks` does not throw without a provider, so isolated inspector tests keep
  working) and the «Hooks» tab (`features/inspector/grid/HooksGrid.tsx`): `validators` and `resultValidators` as ordered lists (`schema:<Name>`
  for each schema of the package and `js:<library>.<function>` in `resultValidators`), one row per slot of the step type, and the retry
  warning (`HooksNotes.tsx`). A name the server no longer has shows «(no registrado)» (not registered) and is kept until removed.
  `domain/graphEdits.updateStep` patches the three keys (`null` removes them).

## 15. C# unit per package

Everything below lives in `AITaskAgent.Extensions.CSharp` (Roslyn and `NJsonSchema.CodeGeneration.CSharp` only there; Core and Yaml are not
involved) and in the shared designer Core, so the CLI and the Web behave the same. NuGet packages for the unit plug in through
`CSharpCompileOptions.AdditionalReferences` and `NativeLibraryDirectories` (§16).

### 15.1 Package format

- Optional entry **`csharp/shared.cs`** (workflow packages only; UTF-8; 5 MiB like any entry): declarations shared by every C# step of the
  package (classes, helpers, hooks, validators, response types). `PackageArchive` whitelists it (`Classify` rank 7, `FromDirectory`,
  `ExtractTo`), `WorkspaceStore` reads and writes it (`ReadSharedCSharp`/`SaveSharedCSharp`/`DeleteSharedCSharp`), `PackageStore.SaveEntries`
  saves it like any entry.
- Manifest field **`csharp`**: `{ "shared": "csharp/shared.cs" }`, written by `PackageArchive.Write` exactly when the entry exists and removed
  when it does not (informative; the entry is the authority and the trust looks at entries, never at the manifest).
- The step's own code is **not** an entry: it is the `code` property of a `type: CSharpStep` step in `workflow.yaml` (a block scalar, like
  `script:` of `ScriptStep`).

### 15.2 The step and the generated unit

```yaml
- id: Normalize
  type: CSharpStep
  code: |
    var name = call.InputAs<string>() ?? "";
    return call.Ok(new { name = Strings.Title(name) });   // Strings: a class of csharp/shared.cs
```

- `CSharpStep` (`[StepTag("CSharpStep")]`, `AITaskAgent.CSharp`; category `csharp` and `x-editor: code:csharp` on `code` in the designer's
  catalog; `MaxRetries = 1`) derives from `StepBase` (input `IStepResult`, output `JsonStepResult`) and is the delegated step of the unit: it
  looks up the generated method of its step id in the run's `ICSharpUnit`. It is **not** a subclass of `DelegatedStep<,>`: closed over
  `IStepResult`, that class makes the two `ExecuteAsync` overloads collide.
- One compilation per package. Syntax trees: `generated/Usings.g.cs` (global usings: `System`, `System.Collections.Generic`, `System.Linq`,
  `System.Threading`, `System.Threading.Tasks`, `Newtonsoft.Json`, `Newtonsoft.Json.Linq`, `AITaskAgent.Core.Abstractions`,
  `AITaskAgent.Core.Models`, `AITaskAgent.Core.Hooks`, `AITaskAgent.CSharp`, `Workflow`, and one alias per schema class), one
  `generated/schema.<name>.cs` per schema class, `csharp/shared.cs` (verbatim, its own file path in diagnostics) and `generated/Steps.g.cs`.
  Simplified shape of the generated steps (the real file uses fully qualified names):

<!-- snippet: skip pseudo-code: simplified shape of the generated file (the body is shown as "...") -->
```csharp
// Pseudo-code: shape of generated/Steps.g.cs
namespace Workflow;
public static partial class Steps
{
    [StepMethod("Normalize")]
    public static async Task<IStepResult> Normalize(StepCall call)
    {
#line 14 "workflow.yaml"
        var name = ...;      // the body as written, line for line
#line default
    }
}
```

- Method name: the step id with every character that is not a letter, a digit or `_` replaced by `_` (prefixed `_` when it starts with a
  digit); a clash gets a numeric suffix (`_2`, `_3`…); a C# keyword gets `@`. `Steps` is `partial` so `shared.cs` can add to it. A body that
  closes its method and declares other members is the error `WFCS008`.
- **`StepCall`** (public, in `AITaskAgent.CSharp`): `Step`, `StepName`, `Input` (`IStepResult`), `Context` (`PipelineContext`), `Attempt`,
  `LastResult`, `Services`, `CancellationToken`; `InputAs<T>()`, `Get<T>(key)`/`Set(key, value)` (context metadata), `Ok(value = null)` (a
  `JsonStepResult`), `Ok(value, nextSteps)`, `Fail(message, exception = null)`, `CreateStep(tag, id, config = null)` (through the
  `IStepRegistry` of the run, to build `NextSteps`), `Log(message, level = LogLevel.Information)` (the `ILogger` of category
  `CSharpStep.<step id>`: `StepCall.LogCategoryPrefix`, `StepCall.LogCategory(stepName)`), `Progress(message, current = null, total = null)`
  and `Task ProgressAsync(message, current = null, total = null, eventType = "progress")` (a `StepProgressEvent` of the step through
  `Context.SendEventAsync`; `Progress` waits for it; §14.8). The body must return an `IStepResult`; a null return or an exception becomes an
  error result naming the step (and the `workflow.yaml` line, when the stack trace has one).
- **Execution is in process** with the full API; a `NextSteps` list on the returned result is honoured by the pipeline as for any step.

### 15.3 Hooks, validators, response types and schema classes

- Attributes (`AITaskAgent.Abstractions`, namespace `AITaskAgent.Core.Hooks`, which the generated usings import), usable in `shared.cs` on
  `public static` methods of public classes: `[Hook]`, `[Validator]` (signature `Task<(bool IsValid, string? Error)> M(ValidateArgs args)`),
  `[ResultValidator]` (same with `ResultValidateArgs`), each with an optional `Description`; a wrong shape is the error `WFCS001`. Registry
  name: `Class.Method`. They are registered in the engine's `IHookRegistry` with **source `unit:<package name>`** through a decorator
  (`AddCSharpUnit`), so the host's own registry keeps working and a clash between a unit name and another source is the usual «defined more
  than once» build error. A `[Hook]` may have any signature; the binder rebinds it to the slot it is named under (variance rules of
  `HookRegistry.TryGet`).
- `[ResponseType]` / `[ResponseType("Name")]` on a public class of `shared.cs`: after loading, `ResponseSchemaBuilder.Build(type)` gives its
  schema and the designer registers it in the run's `SchemaRegistry` under that name (default: the class name), so `outputSchema: Name` and
  `schema:Name` work. A response type named like a package schema file is an **error** (`WFCS005`), as is any type declared in `shared.cs`
  with the simple name of a schema class (`WFCS002`); a name declared twice as a response type is `WFCS006`.
- Schema-first: for every `schemas/<name>.json` of a package that has C# content one class is generated with
  `NJsonSchema.CodeGeneration.CSharp` (Newtonsoft attributes, POCO, in namespace `Workflow.Schemas.<Name>` and reachable as `<Name>` through a
  global alias). A schema the generator cannot turn into a class is a warning (`WFCS004`), not an error.
- The unit's response-type names are valid in `PreCheck` (schema existence) and the hooks of the unit are valid in `HookChecks`: the designer
  compiles the unit before them.

### 15.4 Compilation, cache, load

- `CSharpUnitCompiler.CompileAsync(CSharpUnitSources, ct)` returns `UnitCompilation { Hash, Diagnostics, Unit?, Success, Source, Elapsed }`
  (`Source`: `UnitCacheSource.None`, `Memory` or `Disk`). The key is a SHA-256 of the sources, the compiler and runtime version and the
  reference set. The emitted DLL and PDB are cached in memory and, when `CSharpCompileOptions.CacheDirectory` is set (the designer uses
  `<data>/csharp-cache`), on disk (`<hash>.dll`, `.pdb`, `.json` with the diagnostics), so a new process (the CLI) does not compile again.
  `CheckAsync` compiles the same way and returns only the diagnostics: nothing is loaded or cached.
- References are an allowlist of the running runtime's assemblies (`UnitReferences`), not the whole runtime: the core contract, collections,
  `System.Linq*`, `System.Memory`, `System.Text.*` (regular expressions, JSON, encodings), `System.Threading*`, `System.ComponentModel*`,
  `System.IO`, `System.Reflection`, `System.Security.Cryptography`, `System.Net.Primitives`, `netstandard`, `Newtonsoft.Json`, `NJsonSchema`,
  `AITaskAgent.Abstractions`/`Core`/`Extensions.CSharp` and the `Microsoft.Extensions.*.Abstractions` the framework shows in its signatures.
  No `System.Diagnostics.Process`, `System.Net.*` (except `System.Net.Primitives`) or `System.Console`: it stops honest mistakes, **not
  malice** (reflection reaches anything the process can).
- Each `CompileAsync` returns a **new** `CSharpUnit` over its own collectible load context (`UnitLoadContext`; static state of user code is
  per run). `CSharpUnit` is `IDisposable`: disposing unloads the context; the designer registers it through a factory so the run's service
  provider disposes it.
- Diagnostics are `CSharpDiagnostic { Id, Severity, Message, File, Line, Column, StepId, CodeLine }`; for a step body `File` is
  `workflow.yaml`, `Line` the YAML line (through `#line`), `Column` the column in the body's line, `CodeLine` the line inside the body,
  `StepId` the step. A diagnostic outside the body (a missing `return` is reported at the method end) is reported at the step's first code
  line. In the designer they become `WorkflowError` (`message`, `line`, `column`, `stepId`, optional `file`: `csharp/shared.cs` for the
  shared file, `null` for the YAML).

### 15.5 Trust, policy and CLI

- `TrustDto.csharp` (optional, absent when the package has no C#): `{ steps: [{ stepId, code, lineCount, sha256 }], shared?: { code,
  lineCount, sha256 } }`. A package with any C# is `required` (like a command): a run is a 403 `untrusted_package` until confirmed;
  **validating does not need trust** (compiling executes nothing). The hash covers, in stable order, each step id with the SHA-256 of its code
  and the SHA-256 of `shared.cs`; without C# the hash is unchanged. Edits made by the user in the designer keep a trusted package trusted
  (same rule as commands), including `PUT /api/packages/{id}/csharp/shared`.
- Policy: `ICSharpExecutionPolicy` (extension, `string? Deny(CSharpExecution request)` with `Kind` `Step`/`Hook`/`Validator`/`ResultValidator`,
  `Name`, `Package`) is asked by every kind of unit code: `CSharpStep` when it executes, the unit's hooks and validators when the YAML binds
  them (a denial fails the build of the pipeline with the reason, located on the step). The designer registers `DesignerCSharpPolicy` after
  the host's services, with the same flag as `ExecStep` (`RunRequest.ExecTrusted`, false by default; the web backend sets it only after the
  trust check, the CLI always): a resume whose package is no longer trusted therefore fails to start when the workflow binds a hook or
  validator of the unit, and its `CSharpStep`s are denied. Validation registers no policy (binding runs nothing). Without a policy (framework
  use) everything runs.
- CLI: `run`/`validate` print one stderr line per C# step and one for `shared.cs` (`warning: this package runs C# code in this process (step
  'x': N line(s), sha256 …)`), `package info` lists them (`csharp` in `--json`); it never asks. The CLI runs the zip through the same Core
  compiler and cache.

### 15.6 Web and frontend contract

- `GET /api/packages/{id}/csharp/shared` → `{ "text": "..." | null }` (null when the package has none); `PUT` with `{ "text": "..." }` writes
  and saves the entry (an empty text deletes it); both on the open package.
- `GET /api/packages/{id}/hooks` → `{ "hooks": [HookInfoDto], "diagnostics": [WorkflowError], "responseTypes"?: [string],
  "scriptFunctions": [...], "scriptProblems": [...] }`: the engine's hooks plus the ones of the unit of the working copy (shared file and
  schemas only: step bodies do not declare hooks), the response types of the unit, and the JavaScript functions usable as validators (§18.7);
  empty `diagnostics` when it compiled. `GET /api/hooks` stays global.
- `StepCategories.CSharp = "csharp"`; catalog hint `x-editor: code:csharp`. `POST /api/packages/{id}/validate` returns the unit's diagnostics
  as errors/warnings with `stepId` and `line`; the inspector shows the ones of the selected step under the code field with their line inside
  the code.

### Deviations of phase C

- **`CSharpStep` is not a `DelegatedStep` subclass**: closed over `IStepResult`, the two `ExecuteAsync` overloads of `TypedStep` collide.
  `CSharpStep : StepBase` looks up the generated method on each execution (by step id) in the `ICSharpUnit` of the run; a missing method or
  unit is a step error.
- **Typed YAML parameters are not bound to method parameters**: the method is `Steps.<Id>(StepCall call)`; `StepCall` carries input, context,
  attempt, last result, services and token.
- **Manifest field `csharp`** is written by `PackageArchive.Write` only (not by the working copy's `manifest.json`), so a working copy never
  looks dirty because of it.
- **`TrustDto.csharp`** is serialized as `csharp` (an explicit `JsonPropertyName`; the camelCase default would give `cSharp`).
- **Validation compiles and loads the unit** (needed to know hooks and response types) without trust. Nothing of the author's code is
  executed: the attributes the unit defines are read from metadata (`SchemaAttributeReader`), and since binding a method runs the module
  initializer, a `[ModuleInitializer]` in `shared.cs` is a compile error (`WFCS009`) and `CSharpUnit.Load` refuses an assembly that has one
  before loading it (reported as `WFCS007`).
- **The remote validation result is shared state in the frontend** (`ValidationProvider`): the header indicator and the inspector of a C#
  step read the same result; «Compilar» (Compile) calls the same validation.
- **`PackageHooksDto.responseTypes`**: names of `[ResponseType]` classes, offered in `schema:` selectors.

## 16. NuGet packages per workflow package (the per-extension part was replaced by plugins, §25)

One resolver, `NugetResolver` in `AITaskAgent.NugetLoader`, used by the designer Core (`WorkflowDesigner.Core.Nuget.PackageNuget`), the CLI and
the Web; the C# extension stays free of NuGet and only receives file paths (`CSharpCompileOptions.AdditionalReferences`,
`NativeLibraryDirectories`).

### 16.1 Declaration

- Package: manifest field **`requires`** = `{ "nuget": [ { "id": "Humanizer.Core", "version": "2.14.1" } ] }` (unknown manifest fields are
  kept by `Extra`). A folder plugin ships its own dependencies and a NuGet plugin is resolved by `PluginLoader` (§25.2, §25.7).
- `version` is a NuGet version or range as written by NuGet (`1.2.3` means «1.2.3 or higher», `[1.2.3]` exact, `[1.0,2.0)`). **Floating
  versions (`1.*`, `*`) are rejected** at declaration time.
- Only workflow packages; entries are unique by id (case-insensitive).

### 16.2 Lock file

- Optional package entry **`nuget.lock.json`** (workflow packages, rank 8, 5 MiB limit like any entry). `PackageArchive.Classify`/
  `FromDirectory`/`ExtractTo` whitelist it; `WorkspaceStore.ReadNugetLock/SaveNugetLock/DeleteNugetLock` read it from the working copy root;
  `PackageStore.SaveEntries` copies `manifest.requires` from the working copy to the zip's manifest when the saved entries include the lock,
  the workflow or a script.
- Shape: `{ "version": 1, "targetFramework": "net10.0", "requiresHash": "<sha256 of the canonical requirements>", "packages": [ { "id",
  "version" (exact), "hash": "sha512-<base64 of the .nupkg>", "direct": true|false, "dependencies": ["id/version", …] } ], "provided": [ { "id",
  "version", "hostAssembly" } ] }`. `provided` lists packages left out because the host supplies them (shared set).
- **Run time never resolves**: a run or a validation only materializes the lock (the exact versions, hash-checked). A lock whose
  `requiresHash` differs from the manifest is *stale*; a missing lock with requirements is *not restored*.

### 16.3 Resolver (`NugetResolver`)

- `RestoreAsync(requirements, options, ct)` → `NugetRestoreResult(Lock, Environment, Notes)`. Uses `NuGet.Protocol` (`FindPackageByIdResource`
  over each source) and `NuGet.Packaging`/`NuGet.Frameworks`: the lowest version satisfying every range that mentions the package, **only the
  dependency group of the nearest target framework to `net10.0`**, an error when no version satisfies the ranges together. It is a simplified
  NuGet algorithm, not `NuGet.Resolver`: see «Deviations of phase D».
- `MaterializeAsync(lock, options, ct)` → `NugetEnvironment(References, NativeDirectories, Packages, Notes)` (references: the DLLs of the
  nearest TFM of each package's `lib/`; native directories: `runtimes/<rid>/native` of the current runtime identifier); works **offline from
  the cache**; downloads a missing package only when `options.AllowNetwork` and a source has it; always checks the `.nupkg` SHA-512 against the
  lock and refuses a mismatch.
- Shared set (**host wins**, `SharedAssemblySet`): a package whose id is in the shared set and which the host process can load by that name is
  not downloaded; an assembly of the shared set (`AITaskAgent.*`, `Newtonsoft.Json`, `NJsonSchema*`, `Microsoft.Extensions.*`, `System.*`,
  `Microsoft.NETCore.*`, `NETStandard.Library`, `Microsoft.Win32.*`, `Microsoft.CSharp`, plus what a host adds with
  `SharedAssemblySet.Configure`) is never loaded from a package. A requested major version above the host's is reported as a warning note (the
  host's version is used).
- Native libraries: `runtimes/<rid>/native/*` for the running runtime identifier are extracted and passed as `NativeLibraryDirectories`; the
  unit's load context probes them in `LoadUnmanagedDll`.

### 16.4 Cache, sources, trust

- Cache: **`<cache>/packages/<id lower>/<version>/`** (`<cache>` is `<data>/nuget` by default) with the `.nupkg`, `content/` (the extracted
  files) and `ok.json` (hash, target framework and runtime identifier of the extraction: another one extracts again), written under a `.lock`
  file of the folder that excludes other processes (CLI and Web share the cache); never `~/.nuget`. Shared by all packages (content addressed
  by id/version and verified by hash), so two packages can load different versions: every load context reads its own files.
- Sources: `WorkflowDesignerOptions.NuGetSources` (folder paths or `https://…/index.json` URLs), filled by `NugetSourceConfig.Resolve` from, in
  order: the host's explicit list (`WorkflowDesigner:NuGetSources` for the web backend, `--nuget-source` for the CLI), the variable
  `WORKFLOW_DESIGNER_NUGET_SOURCES` (`;`-separated) and the enabled sources of the user's settings file (`nuget.sources`, or the older
  `nugetSources`); UNC and device paths are left out with a warning. **Never** in the zip. No sources = offline. `GET /api/nuget/sources`
  lists them. The cache folder is `WorkflowDesignerOptions.NuGetCacheDirectory` (CLI: `--nuget-cache`, then the user settings file) or
  `<data>/nuget`.
- Trust: a package with requirements is `required` (like commands and C#): `TrustDto.nuget` = `[ { id, version, hash?, direct } ]` (from the
  lock when it matches the declarations; the declared ranges, without hash, otherwise) and the trust hash covers it (in stable order); without
  requirements the hash is unchanged. **Restoring (any network or cache write) needs a trusted package** (403 `untrusted_package`);
  validating never touches the network.

### 16.5 Web, CLI, frontend

- `GET /api/packages/{id}/nuget` → `{ requires: [{id,version}], lock: { packages, provided, stale: bool } | null, status: "none" |
  "notRestored" | "stale" | "ready", sources: [...] }`; `PUT` with `{ requires: [...] }` saves the declaration (and keeps the lock only while it
  matches them); `POST /api/packages/{id}/nuget/restore` (optional body `{ force }`, trust required) → the same body plus `notes` and
  `resolved`. Error codes: 400 `invalid_nuget_requirement`, 403 `untrusted_package`, 502 `nuget_restore_failed` (the message names the id and
  the sources tried).
- CLI: `package restore <package.zip | folder> [-o <package.zip>] [--nuget-source <folder|url>]... [--nuget-cache <dir>] [--force]` (the only
  command that resolves ranges: it writes the lock into the zip, or `nuget.lock.json` into the folder), `package info` shows requirements,
  status and the lock (`nuget` in `--json`), `validate` reads the cache and never fetches, `run` fetches a missing locked package by its pinned
  hash when a source is configured.
- Frontend: section «Paquetes NuGet» (NuGet packages) of the workflow settings (`features/inspector/NugetSection.tsx`, after «C# del paquete»
  (the package's C#) and the scripts section): list id/version, «Restaurar» (Restore), status, hashes; the trust dialog lists the packages
  with hashes.

### Deviations of phase D

- **Simplified resolver, not `NuGet.Resolver`.** Sources, package reading and framework selection are `NuGet.Protocol`, `NuGet.Packaging`
  and `NuGet.Frameworks` (7.3.1); the version choice is `NugetResolver`'s own loop: the lowest version that satisfies every range that
  mentions the package, repeated until nothing changes, an error naming the clashing ranges when none fits. It does not implement NuGet's
  «nearest wins» rule, floating versions, or `NuGet.Resolver`'s constraint solver. Packages that become unreachable after a version change are
  dropped together with the constraints they contributed.
- **`AllowNetwork` means «may read the configured sources at all»** (folders and URLs alike), not only «may use the network». With it false
  (validation, and a package opened without trust) only the cache is read, so validating never writes to the cache or touches a source. A
  run passes `RunRequest.ExecTrusted` (the web backend checked trust first, the CLI always sets it): a trusted run may therefore fetch a
  locked package that is missing from the cache, **by its pinned SHA-512**; it never resolves ranges.
- **Sources.** Web backend = `WorkflowDesigner:NuGetSources`, then `WORKFLOW_DESIGNER_NUGET_SOURCES`, then the user's settings file; CLI =
  `--nuget-source` (repeatable) then the environment variable, then the same user settings file, which the CLI reads but never writes.
  `NugetSourceConfig.Resolve` is the single place that merges them.
- **`WorkflowDesignerOptions.NuGetCacheDirectory`.** A host whose data folder is throwaway (the CLI validating a zip uses a temporary one)
  needs a cache that lasts: `--nuget-cache <dir>`, defaulting to `<data>/nuget` for a persistent host and to the NuGet folder of the CLI's
  default data folder (`%LOCALAPPDATA%\WorkflowDesigner\data\nuget` on Windows) for a temporary one.
- **The lock travels with the declarations.** `PackageStore.SaveNuget(session, requires, lock)` saves both (a null lock removes it).
- **Trust.** A package with declarations is `required`; the hash adds `|nuget:` plus the id, exact version and SHA-512 sorted by id (the
  declared range, without hash, when there is no matching lock), and is unchanged for a package without them. `PUT …/nuget` re-records the
  hash when the package was trusted; `POST …/nuget/restore` is a 403 `untrusted_package` before anything is downloaded and re-records the hash
  after a successful restore.
- **`POST …/nuget/restore` is not always a resolution.** When the lock already matches the declarations (and `force` is not set) it only
  materializes the lock, fetching what is missing by hash (`resolved: false`); declarations without a matching lock are resolved again. The
  CLI's `package restore` behaves the same.
- **Shared set = host wins, by name.** A package of the set which the host process can load by that name is left out of the lock
  (`provided`) and never downloaded; an assembly of that set inside another package is never loaded from it. The load context of the unit
  (`UnitLoadContext`) resolves only the assemblies the host handed it, so anything else falls through to the default context.
- **One load context per unit, not per package version.** The context is the collectible load context of each compiled unit (`CSharpUnit`),
  created on every run and disposed with it; two packages (or two runs) can therefore load different versions of a library side by side.
  Whether an unloaded context is really collected depends on the author's code leaving no thread or timer alive.
- **Native libraries:** `runtimes/<rid>/native` of the running identifier is extracted to `<cache>/packages/<id>/<version>/content/native` and
  probed by `UnitLoadContext.LoadUnmanagedDll`; managed `runtimes/<rid>/lib/<tfm>` overrides `lib/<tfm>` of the same file name.
- **No `nuget.config`:** the user's NuGet configuration files (and their credentials) are not read; a source that needs authentication is not
  supported.
- **Package signatures.** The designer never verifies package signatures; it checks each `.nupkg` against the SHA-512 of its own lock.
  `NuGet.Packaging` depends on `System.Security.Cryptography.Pkcs`; `AITaskAgent.NugetLoader` pins its patched `8.0.2`, and
  `Samples/WorkflowDesigner.NuGetAudit.props` (imported by the designer Core, CLI, Web and their three test projects) imports the loader's
  `NuGetAudit.props`, which currently suppresses nothing.
- **Extensions (`extension.json`) — replaced by plugins.** `PluginLoader` calls `NugetResolver` for a NuGet plugin with its own lock
  (`<data>/plugins/plugin-locks/…`, §25.6) and the shared cache. `ExtensionNuget.Parse` (the `nuget` section of an `extension.json`) is still
  public in `AITaskAgent.NugetLoader`, but nothing outside its tests calls it.
- **Frontend.** `NugetSection` in the workflow settings; the trust dialog lists the packages with the start of their hash. «Restaurar» saves
  pending edits first, asks for trust when the package is not trusted, and shows the server's message (502 names the package). The mock API
  simulates a lock deterministically (ids starting with `Ghost` or `NotFound` fail).

## 17. Dynamic loading of extensions — superseded by §25

Plugins (§25) replaced the earlier «extension» model (a folder with `extension.json` and one `IExtension`, read once at start and trusted at
host level). A plugin is driven by its one `IExtension` (§25.3a). The old loader, the `extension.json` manifest as the primary format and the
host-level trust no longer exist. This section keeps what still holds and the table of renames.

### 17.1 What still holds

- **The framework loads nothing**: `AITaskAgent.Core` has no loader. The loader is `AITaskAgent.NugetLoader` (`PluginLoader`, §25.7); the
  designer Core wraps it in `PluginService` (§25.9), and the CLI and the Web share that service.
- **One non-collectible load context per plugin; the host wins** for `SharedAssemblySet` (`AITaskAgent.*`, `Newtonsoft.Json`, `NJsonSchema*`,
  `Microsoft.Extensions.*`, `System.*`…); the plugin's own assemblies are loaded from bytes, so the files are not locked and the hash that was
  approved is the hash of what was loaded (§25.4, §25.5). The context is named `plugin:<nuget|folder>:<id>/<version>`.
- **A plugin that fails never takes the host down** and registers nothing; problems are reported with a code (`PluginProblemDto`,
  `LoadReportDto`).
- **Opening a package without its plugin does not make it read-only, and it round-trips.** An unknown step is read as a leaf whose properties
  (for an unknown container, also its children) are plain data and the emitter writes them back unchanged; validation and run fail instead:
  `plugin_missing` when `requires.plugins` names a plugin that is not installed or not loaded, else `step_unknown` (the framework's wording
  `unknown type '<tag>'` and the step's line are kept). Comments and formatting of the YAML are lost on save, as always.
- **Removing a loaded plugin, or loading another version of it, needs a restart**; adding one is live (§25.5).
- **The package never carries the plugin**: `manifest.requires.plugins` names it by id (and optionally `origin`, `min`, `sha`); the DLLs live
  in the application, not in the zip.

### 17.2 Renames (extension and step package → plugin)

Everything below also applies to §21-§24, which point here.

| Before (§17, §21-§24) | Now |
|---|---|
| «extension» (folder + `IExtension`) and «step package» (NuGet) | **plugin**: `origin` `nuget` or `folder`; scope `explicit`, `workspace` or `install` |
| `<root>/<Name>/extension.json` (`name`, `assembly`, `contract`, `extensionType`, `nuget`) | `plugin.json` `{ id, version?, description?, contract, assemblies? }` (§25.2); `extension.json` is still read, as a `plugin.json`, with the warning `legacy-manifest`, and its `nuget` section is ignored |
| roots `<Workspace>/extensions`, `<install dir>/extensions` | `<Workspace>/plugins`, `<install dir>/plugins`; `<Workspace>/extensions` is still searched as a legacy root (§25.9) |
| `ExtensionDirectories`, `AutoDiscoverExtensions`, `WORKFLOW_DESIGNER_EXTENSIONS`, `WorkflowDesigner:ExtensionDirectories`, `--extensions` | `PluginDirectories`, `AutoDiscoverPlugins`, `WORKFLOW_DESIGNER_PLUGINS`, `WorkflowDesigner:PluginDirectories`, `--plugins` (no alias: the old names are usage errors) |
| `ExtensionHost`, `ExtensionLoadContext`, `ExtensionInfo`, `ExtensionChecks`, `StepPackageService`, `NugetStepLoader`, `NugetStepLoaderOptions` | `PluginService` (designer Core), `PluginLoader`, `PluginLoaderOptions`, `IsolatedLoadContext`, `PluginRequirements` |
| `steps-packages.json`, `<data>/step-packages/<id>/<version>/nuget.lock.json` | `<data>/plugins/plugins.json`, `<data>/plugins/plugin-locks/<id>/<version>/nuget.lock.json`; the old file is migrated once and renamed `steps-packages.json.migrated` (§25.6) |
| load context `nuget-steps:<id>/<version>` and the extension's one | `plugin:<origin>:<id>/<version>` |
| step without `[StepTag]` (step packages): class name, `tagged: false`; extensions: not registered | `Type.FullName`; never dropped; `StepTypeDto.tagged` is gone |
| `Extensions.<Name>` of `config.json`, `AITaskAgent:Extensions:<Name>`, `IExtension.ConfigurationModel()` | `Plugins.<id>`, `AITaskAgent:Plugins:<id>`, `IExtension.ConfigurationType`/`ConfigurationModel()`/`ConfigurationDefaults`/`RootSections` (`IPluginConfiguration` stays for a plugin without an extension; §25.1, §25.9); migrated in memory when a file is read |
| the `IExtension` class of an extension folder | the plugin's entry point (§25.3a): its `Register` registers everything and its `Info()` declares it; a plugin without one loads by type discovery |
| `requires.extensions: [{ name, min?, sha256? }]`; codes `extension_missing`, `extension_version`; trust fragment `\|ext:` | `requires.plugins: [{ id, origin?, min?, sha? }]`; `plugin_missing`, `plugin_version`; `\|plugin:` (§25.9) |
| `ExtensionRequirements`, `ExtensionUse`, `PackageStore.DeclareExtensions` | `PluginRequirements`, `PluginUse`, `PackageStore.DeclarePlugins` |
| `GET /api/extensions`; `GET`/`POST`/`DELETE /api/step-packages` | `/api/plugins` (§25.10); the old routes do not exist |
| `CatalogDto.extensions`/`extensionProblems`; `StepTypeDto.extension`/`nuget`/`tagged`; `TrustDto.extensions` | `plugins`/`pluginProblems`; `StepTypeDto.plugin { id, version, origin }`; `TrustDto.plugins` |
| CLI `extension list\|info\|verify\|restore` and `steps install\|list\|remove` | the `plugin` group (§25.11); exit code 7 stays «needs approval» |
| trust: extensions had none of their own (host-level); only step packages asked | every plugin of either origin goes through the two-step trust before anything is loaded (§25.4) |
| «Paquetes instalados» / «Extensiones» / «Paquetes NuGet» (UI) | «Plugins instalados» (installed plugins, §24) |
## 18. Extensible JavaScript

The JavaScript step (`ScriptStep`) runs in a separate worker process (bare V8, JSON in and out, no .NET object exposed to the script). On top of
that, a step can load named libraries, call host functions the host grants, queue next steps, and validators and hooks can be written in
JavaScript. The framework side lives in `AITaskAgent.Extensions.Script` (+ `AITaskAgent.Extensions.Script.Worker`); the package side lives in the
shared designer Core, so the CLI and the Web behave the same.

### 18.1 Protocol

Host and worker exchange one JSON object per line over the worker's stdin/stdout. Both sides carry the protocol version
(`ScriptProtocol.Version`, currently **6**) and refuse a peer that speaks another one. The current messages are described in §18.6 (protocol 3:
one worker per run), §18.7 (4: validators), §18.8 (5: hooks) and §18.9 (6: progress); the authoritative list is the remark on `Msg` in
`AITaskAgent.Extensions.Script/Protocol/ScriptProtocol.cs`. What applies to every version:

- Worker→host `call` (`fn`, `args` as JSON text) asks for a host function; the host answers with `value` carrying `ok` and `json` or `error`
  (the reply to `get`, `{json}`, is the same message). `get`/`set`/`log` read and write the context and log. `result` carries `nextSteps`
  (JSON text of an array of step definitions, or absent).
- Host-call limits (per execution of the step: the counts restart with each call of the script): `maxCalls` default 100, ceiling 10 000;
  `maxCallBytes` (arguments + replies) default 1 MiB, ceiling 8 MiB. They are counted by the worker and, authoritatively, by the host (an
  over-budget call is answered with an error; the YAML cannot raise the ceilings). Time spent in host functions counts against `timeoutMs`.

### 18.2 What the script sees

- `log`, `console`, `context.get/set`, `input`, and (all frozen):
  - **`require(name)`**: closed. Only the names in the step's `uses` (CommonJS wrapper `(module, exports, require)`, cached per run, cycles get
    the partial `exports`); anything else throws `module 'x' is not declared in 'uses'.`. Libraries are compiled with the rest of the run's
    JavaScript when the run starts (§18.6), each under its own document name (`lib:<name>`) so errors name it; only their execution is lazy
    (on the first `require`).
  - **Native library** (in the worker; .NET delegates, pure functions, no I/O): `hash.sha256/sha1/md5(text) → hex`, `base64.encode/decode(text)`
    (UTF-8), `uuid.v4()`, `date.format(iso|ms, format, tz?)` and `date.parse(text, format, tz?)` (invariant culture; the zone is `UTC`, a fixed
    offset such as `+02:00`, or a system time zone id), `path.join/basename/dirname/extname/normalize` (pure string logic, `/`).
  - **`host.<ns>.<fn>(args)`**: defined only for the functions in `allow`; each call is one `call` round trip; a host error is a catchable JS
    `Error`; `args` and the reply are JSON values.
  - **`nextStep(definition)`**: queues a step `{ type, id, ...properties }` (the YAML v2 shape). On success the host builds each one through the
    run's step registry, names it with `id`, and puts them in the result's `NextSteps` (at most 50; an unknown `type`, a missing `id` or a
    duplicate `id` is a step error naming the index). The queue is discarded when the script fails.

### 18.3 Host side (framework)

- `IScriptHostFunction { Name, Description, ArgsSchema, InvokeAsync(JToken args, ScriptCallContext context, CancellationToken) }`;
  `ScriptCallContext(StepName, Context, Services)` (`Context` is the `PipelineContext`). `IScriptLibrary { Name, Description, Source }` (plain
  record: `ScriptLibrary`). Both are DI services (`AddScriptHostFunction`, `AddScriptLibrary`); `IScriptCatalog` (default `ScriptCatalog`) lists
  them, and a duplicate name is an error.
- **Default deny.** A host function runs only when it is (1) listed in the step's `allow`, (2) known to the catalog, and (3) granted by the host:
  `ScriptHostOptions.GrantedFunctions` (empty by default). The step can narrow, never widen; a package manifest cannot widen either (it only
  *requests*, the host decides). Without `ScriptHostOptions` registered nothing is granted. Script object methods (§18.7) are the exception: their
  registration is their grant.
- Built-ins (registered by `ScriptExtension.Register`, always listed, granted only by the host; `BuiltInHostFunctions.Create()` is public):
  `config.get(name)` (reads `ScriptHostOptions.Config`, read-only text values; null when not set), `file.readText(path)` and `file.exists(path)`
  under `ScriptHostOptions.FileRoots` (canonical full path; `..` escapes, reparse points, UNC and device paths refused; UTF-8 text only,
  `MaxFileBytes` default 1 MiB). With no roots, or outside them, `file.readText` is an error and `file.exists` returns `false`.
- `ScriptStep` properties: `uses` (library names), `allow` (host function names), `maxCalls`, `maxCallKb`. All optional; a step without them
  behaves as a plain script.
- Static validation (`ScriptChecks.Check`, public): a name in `uses` or `allow` the catalog does not know is an **error**
  (`script_library_unknown`, `script_host_function_unknown`); an `allow` function the host does not grant (other than a script object method) is
  a **warning** (`script_host_function_not_granted`); a `host.x.y(` mention of a function not in `allow` is a warning (approximate, by regex: the
  hard guarantee is that the worker only defines what `allow` lists); a `require('x')` literal not in `uses` is a warning.
  `ScriptSyntax.CheckAsync` compiles scripts and libraries through one worker, with the same bundle a run compiles (§18.6).

### 18.4 Package format and trust (designer Core)

- Optional package entries **`scripts/<name>.js`** (workflow packages, UTF-8, at most 5 MiB each like every entry; `<name>` follows the workspace
  name rule, `WorkspaceStore.IsValidName`) are the package's libraries. Manifest field **`scripts`**: `[ { "name", "file", "sha256" } ]`, kept in
  step with the entries by `PackageArchive.Write` (informative; the entries are the authority). Manifest `requires.hostFunctions`:
  `["file.readText", ...]` = what the package **asks** for. A package without libraries and requests is byte-identical to one written before
  these fields existed.
- Host side (never in the zip): `WorkflowDesignerOptions.ScriptFileRoots` (Web `WorkflowDesigner:ScriptFileRoots`, CLI `--script-root`,
  repeatable; empty by default), the `Script` section of the package's `config.json` (`{ "Script": { "Config": { "k": "v" } } }`, string values,
  feeds `config.get`), and the set of functions the designer is willing to grant at all (`WorkflowDesignerOptions.ScriptGrantableFunctions`,
  default `config.get`, `file.readText`, `file.exists`).
- **Grant = request ∩ grantable ∩ trusted run** (`PackageScripts.For`). An untrusted run (or a validation) grants nothing; a trusted run grants
  what the package requests and the host allows. Libraries alone (pure JavaScript in the sandbox) need no trust; a package with
  `requires.hostFunctions` needs trust (403 `untrusted_package` until confirmed). `TrustDto.scripts` =
  `{ libraries: [ { name, code, lineCount, sha256 } ], hostFunctions: [ { name, description, granted } ] }`. The trust hash adds `|js:` plus the
  libraries (with hashes) and the requested functions **only when the package asks for host functions**, so a package without a request keeps the
  hash it had.

### 18.5 Web, CLI, frontend

- `GET /api/script/catalog` → `{ hostFunctions: [ { name, description, argsSchema, grantable, object } ], libraries: [ { name, description, source } ] }`
  (global: built-ins, what the host registered, the plugins' script object methods with `object` (§18.7), and the host's and plugins' libraries
  with `source`).
- `GET /api/packages/{id}/scripts` → `{ libraries: [ { name, text, sha256 } ], hostFunctions: [string] }`; `PUT /api/packages/{id}/scripts/{name}`
  `{ text }` (empty text deletes it; 400 `invalid_script_name`); `DELETE /api/packages/{id}/scripts/{name}` (404 when it does not exist);
  `PUT /api/packages/{id}/script-host` `{ hostFunctions: [string] }` (the request list; unknown names → 400 `unknown_host_function`). Editing
  keeps a trusted package trusted only when it asks for no host function (otherwise the hash changes and trust is asked again).
- `POST /api/packages/{id}/validate` adds the `ScriptChecks` and syntax diagnostics (with `stepId`, `line`, and `file` = `scripts/<name>.js` for
  libraries).
- CLI: `package info` lists libraries and requested functions (`--json`: `scripts`); `run` and `validate` print one stderr line per library and
  per granted host function; `run` takes `--script-root <dir>` (repeatable).
- Frontend (the UI is in Spanish): the workflow settings have «Librerías JS» (JS libraries: list, editor per library, add/delete) and «Funciones
  del host» (host functions: checklist from the catalog) (`features/inspector/ScriptsSection.tsx:84`, `:162`); `uses`/`allow` of a ScriptStep are
  name selectors (`ScriptNamesField`); the trust dialog has a JavaScript section. The run view shows events of step ids the canvas does not know as
  indented children of the step that emitted them, marked «dinámico» (dynamic) (`features/runs/StepTable.tsx:58`).

### 18.6 One compile per run (protocol 3)

At the start of each pipeline execution all the JavaScript of the workflow is joined and compiled once; each step then calls its own function.
The bundle is compiled per execution, never cached between executions.

- **Where the run starts.** Framework contract (`AITaskAgent.Abstractions/Abstractions/IPipelineRunHook.cs`, namespace
  `AITaskAgent.Core.Abstractions`): `IPipelineRunHook.RunStartingAsync(steps, context, cancellationToken) → Task<IAsyncDisposable?>` and
  `IPipelineRunHookProvider { RunHook }`. `Pipeline.ExecuteAsync` (through `AITaskAgent.Core/Execution/PipelineRunHooks.cs`) walks the steps
  known before the run (top level; Group, Parallel, Loop, declarative Switch cases and default), groups them by the hook they name, calls each
  hook once with `(path, step)` pairs, and disposes what they return when the run ends (success, error, cancellation, suspension). A hook that
  throws fails the run before any step runs. `ScriptStep` implements the provider explicitly (`ScriptRunHook.Instance`); nothing else in the
  framework knows about scripts.
- **Bundle** (`Protocol/ScriptBundle.cs`, compiled into host and worker): line 1
  `globalThis.__bundle = { steps: Object.create(null), libs: Object.create(null) };`, then one line-aligned piece per script
  (`globalThis.__bundle.steps["<step path>"] = function (input, context) {<script>\n};`) and per used library
  (`globalThis.__bundle.libs["<name>"] = function (module, exports, require) {…}`). The key is the step's path in the tree (deterministic; `#2` is
  added on a duplicate). V8 positions `workflow-bundle:L:C` are mapped back to `<step id>:<line>:<col>` of the step's own script, and the inferred
  `globalThis.__bundle.steps.` prefix and the glue frames are dropped.
- **Protocol 3**: host→worker `load` (`pieces` JSON, `heapMb` = the largest of the run, `check`) answered by `loaded` (`errors` =
  `[ { id, error? } ]`, `error`); `run` (`fn`, `input`, `timeoutMs`, `heapMb`, `stackKb`, `uses`, `allow`, `maxCalls`, `maxCallBytes`);
  `result` carries `recycle`. The worker serves calls until stdin closes.
- **Compile.** The bundle is compiled once (`V8Runtime.Compile`). On a syntax error each piece is compiled alone to report every error under its
  own id and line. Then the compiled bundle runs once in a throwaway context (10 s cap) and every function's `Function.prototype.toString` must
  equal the text it was wrapped in, with exactly as many functions as pieces: a script that closes its function early is refused (its id, and
  the affected neighbour's).
- **Call.** Each call: full GC, baseline heap info, soft cap = baseline + the step's `maxHeapMb`, fresh context (`runtime.CreateScriptEngine`),
  run the compiled bundle and bootstrap (only the step's `uses` reach `require`), call, check the heap against the cap, reset the cap. Time,
  heap or engine failures answer `recycle: true` and the host kills that worker; the next call of the run starts a new one from the pieces the
  host kept.
- **Host.** `ScriptRunSession` (pieces, one `ScriptWorker`, a gate that serializes calls), `ScriptRunSessions` (keyed by the context's
  `Metadata` instance, which branch clones share; a nested run stacks its session), `ScriptWorker` (started fail-closed under the job object /
  watchdog; `load`, `run`, kill). A step not in the run's bundle (a `nextStep` child, a step executed directly) runs alone: a session with a
  bundle of one, disposed after the call. A worker that cannot be started at run start does not fail the run: each step reports it when it runs.
- **Designer.** `ScriptSyntax.CheckAsync` sends the same pieces with `check: true`, so validation and run compile the same text and report the
  same messages and lines (`ScriptRunBundleTests.Validation_and_run_compile_the_same_bundle_and_report_the_same_error`).
- **Costs and limits.** Parallel branches with scripts are serialized (no JavaScript in parallel); a hang holds the others at most its
  `timeoutMs` + 2 s. The process memory limit and the `ArrayBuffer` cap follow the largest `maxHeapMb` of the run. A run whose scripts are only in
  a branch never taken still pays the start-up and the compile.

### 18.7 JavaScript validators and script objects (protocol 4)

Validators and result validators can be written in JavaScript. They run in the **per-run worker** (§18.6), never in the host process: V8 in
process is not safe for this server (an out-of-memory in V8 kills the process, and some loops ignore interruption).

- **Declaration.** The existing YAML keys, with the name `js:<library>.<function>` (`validators: [js:orders.checkTotal]`,
  `resultValidators: [js:orders.wellFormed]`). The library is what comes before the last dot (a library name may contain dots); the function is a
  JavaScript identifier the library exports (`exports.checkTotal = function (args) {…}`). Libraries come from the run's `IScriptCatalog`: the
  host's (`AddScriptLibrary`), the package's `scripts/<name>.js` (designer) and each plugin's `js/<name>.js` (below). Framework contract
  (`AITaskAgent.Core/Hooks/ValidatorFactory.cs`): `IValidatorFactory { Prefix; CreateValidator(name, StepBase); CreateResultValidator(name,
  StepBase) }`, registered in DI; `HookBinder` asks the factory whose prefix starts a name before the hook registry (a factory's
  `InvalidOperationException` becomes «Step 'x' (type 'T'): validator 'name': …»). The JavaScript extension registers `JsValidatorFactory` (prefix
  `js:`): a malformed name or a library the catalog does not know is a **build error**; whether the library exports the function is checked when
  the run starts and by the designer.
- **Run.** `JsValidator` (one class for both keys) implements `IPipelineRunHookProvider` with the ScriptStep's hook; `PipelineRunHooks` also
  looks at a `StepBase`'s validators and result validators, and the step is passed once per hook. `ScriptRunHook` adds the library of every `js:`
  validator of the known steps, and the libraries it `require`s with a literal name (`ScriptLibraryClosure`), to the run's bundle; a run **without
  ScriptSteps** but with JavaScript validators starts the worker all the same (same lifetime: released at the end, also on failure, cancellation
  or suspension; rebuilt from the kept pieces after a kill). The `load` also asks the worker for the functions those libraries export (each library
  runs once in a throwaway context, 10 s and the run's heap cap, no host function, logs dropped); a validator whose function is missing, or whose
  library throws while loading, fails the run before any step runs: «A JavaScript validator of this run names a function its library does not
  export, so no step was run: step 'p', validator 'js:lib.nope': the library 'lib' has no function 'nope' (it exports: a, b).». A compile error of
  the library is reported with the library's own line (`lib:<name>:<line>:<col>`). A validator of a step the run could not see (a `NextSteps`
  child, a validator called outside a run) gets a worker of its own for the call.
- **Protocol 4**: `load.exports` (JSON array of library names) answered by `loaded.exports` =
  `{ "<lib>": { "functions": [..] } | { "error": ".." } }`; `run.call` = `step` (default) or `validate`, with `fn` = the library, `export` = the
  function and `input` = the payload `{ result, keys, step? }`; the `result.json` of a `validate` call is the envelope `{ type, value?, patch }`.
- **The facades** (`ScriptRunner` bootstrap, `makeArgs`). The function receives one argument, `args`, a read-only `Proxy` whose members are
  `args.result` (the result's `Value` as JSON, **read-only**), `args.vars` (the pipeline variables, **read/write**) and, for a step validator only,
  `args.step` (`{ name }`, **read-only**); `Object.keys(args)` is exactly that. This mirrors the C# contract: `ValidateArgs(Step, Result,
  Context, CancellationToken)` and `ResultValidateArgs(Result, Context, CancellationToken)`, neither of which can replace the result
  (`IStepValidator`/`IResultValidator` return `Task<(bool IsValid, string? Error)>`); `Context.Metadata` is writable in C#, so `args.vars` is
  writable here. Every facade is a `Proxy` over plain JSON values of the call's own context (no .NET object is handed to V8): property access,
  nesting, `in`, `Object.keys`, `for…in`, `for…of`, spread, `Object.assign`, the array methods and `JSON.stringify` work as on plain data. A
  write, delete, `defineProperty`, `setPrototypeOf` or freeze of a read-only facade throws `TypeError: args.result.lines[0].qty is read-only.`
  (the property's path). `args.vars` reads a variable from the host the first time it is used (`get`; only JSON-like values: `JToken`, string,
  bool, numbers, dates, guids; anything else does not exist for the script); a written value is JSON-cloned (a function or `undefined` throws a
  `TypeError`).
- **Patch format.** The writes to `args.vars` come back as `[ { "op": "set", "path": [..], "value": .. } | { "op": "delete", "path": [..] } ]` in
  order; `path[0]` is the variable, the rest walks into its JSON value (property names, array indices). A value is the final state of what was
  written; a write anywhere under an array records the **outermost array whole**; a write into an object that was replaced or deleted after it was
  read is not recorded. The host (`VariablePatch.Apply`) applies it after the call to `PipelineContext.Metadata`: a one-element path sets or
  removes the variable; a longer one changes the stored `JToken` in place. The patch is applied only when the function returned a valid shape.
- **Return mapping** (same contract as C#): `true` → valid; `false` → `(false, "JavaScript validator 'js:x.y' rejected the result.")`; a string
  → valid when it is empty or blank, otherwise `(false, text)` (so `return errors.join('; ')` works); `{ isValid: bool, error? }` →
  `(isValid, error)` (a missing error gets the default text). Anything else (`undefined`, a number, a `Promise`: the function is synchronous) →
  `StepHookException`. A JavaScript exception, a broken limit (time, heap: the worker is killed and the next call starts another) or a dead
  worker → `StepHookException` too: the step ends as a fatal error without retry, exactly like an exception of a C# validator (§14.3). A
  rejection retries the step like any invalid answer.
- **Environment of the function.** `console.*` and `log` go to the logger of the step's type, prefixed `[js:x.y of <step>]`; `require` (its
  library's closure), the native library and `host.<object>.<method>` of the script objects (below) exist; `input`, `context` and `nextStep` do
  not. Each call runs in a fresh V8 context: neither globals nor a library's module state survive from one call to the next.
- **Limits.** `JsValidatorOptions` (DI; `services.ConfigureJsValidators(options)`): `TimeoutMs` 2000, `MaxHeapMb` 64, `MaxStackKb` 512,
  `MaxCalls` 100, `MaxCallKb` 1024 per call, with the ScriptStep's ranges and ceilings. The run's worker is sized for the largest heap cap of its
  steps and validators.
- **Script objects.** `IExtensionBuilder.AddScriptObject(name, Type, factory?, description?)` (Abstractions), whose default body registers a
  `RegisteredScriptObject(Name, Type, Factory, Description)` in `builder.Services` (so every builder supports it and a plugin's captured services
  carry it to the engine); typed forms in the extension: `IExtensionBuilder.AddScriptObject<T>(…)` (`ScriptExtensionBuilderExtensions`) and
  `IServiceCollection.AddScriptObject<T>(…)`. `ScriptObjects.Functions` turns each into host functions `<name>.<method>` (`ScriptObjectFunction`,
  public): the **public instance methods** of the type, inherited ones included, in camelCase; not those of `object`, `Dispose`/`DisposeAsync`,
  property/event accessors, operators, generic methods, methods with `ref`/`out`/pointer or delegate parameters or a delegate return; at most one
  data parameter (the script's argument, `JToken.ToObject`), plus an optional `CancellationToken` and `ScriptCallContext` the host fills;
  `Task`/`ValueTask` results are awaited. An object whose methods cannot be exposed (an overload: two methods with one script name; two data
  parameters) is left out of the catalog with a logged warning. No property navigation, no delegates: the call is the `host.ns.fn` JSON round
  trip (counted calls and bytes). The instance is created once per service provider. **Registering the object is its grant**: a
  `ScriptObjectFunction` needs no `ScriptHostOptions.GrantedFunctions` entry; a ScriptStep still lists it in `allow`; a JavaScript validator may
  call every script object method and nothing else. `ExtensionCapture.ActualInfo` reports them (kind `ExtensionKinds.ScriptObject`), so an
  extension declares them in `Info()` (`new ExtensionEntry(ExtensionKinds.ScriptObject, "inventory", typeof(Inventory).FullName)`) to avoid
  `info-mismatch`.
- **Plugin libraries.** `ScriptLibraryFolder.Load(folder, owner)` reads `<PluginContext.Folder>/js/*.js` (top level, name = file name,
  `[A-Za-z0-9_.-]`, at most 1 MiB each, strict UTF-8). For a `.nupkg` plugin shaped as a folder the files ship as `plugin/js/<name>.js`. The
  designer reads each loaded plugin's folder once per loaded version (`Plugins/PluginScripts.cs`) and registers the libraries in every engine
  collection (`PluginWiring.ApplyContributions`); the files are part of the plugin's trust hash (folder tree hash; entries of the verified
  `.nupkg`: a changed extracted file is `content-mismatch` on the next load,
  `PluginNupkgFolderTests.The_js_libraries_of_a_package_land_in_the_plugin_folder_and_a_changed_one_stops_the_reload`); a file changed after
  approval is not read again until the plugin is reloaded (same limit as the executables of §25.4). Kind `ExtensionKinds.ScriptLibrary` names them
  on the plugin's card; it is the host's listing, never part of `Info()`/`ActualInfo`. A library name that two sources share is a catalog error
  (validation `script_catalog`; at run time the catalog cannot be built).
- **Designer.** `PackageScripts.EngineCatalog(options, package)` is the catalog a run gets (built-ins, host, plugins, package). Validation
  (`PackageScripts.CheckAsync`, on the line of the key): `js_validator_name` (malformed), `js_validator_library_unknown`, `js_validator_function`
  (from the same worker listing a run uses, so validation and run say the same words), and `script_syntax` for the libraries a run would bundle (a
  plugin's or the host's is reported without a file). `HookChecks` skips `js:` names. `GET /api/packages/{id}/hooks` adds
  `scriptFunctions: [ { name, library, function, source } ]` (every function of every library, `source` = `package` | `plugin:<id>` | `host`) and
  `scriptProblems`; the inspector's validator lists offer them. `GET /api/code/snippets` adds `jsValidator` and `jsResultValidator`
  (`language: "javascript"`, `members`): an exported function whose header comes from `Engine/JsValidatorDocs.cs`, the single description of the
  facades (what each member is, read-only or read/write, what to return), also the source of the editor's `args.` completion;
  `ScriptValidatorTests` pins `Object.keys(args)` so the docs and the worker cannot drift. The plugin card lists `scriptObjects` and
  `scriptLibraries`.
- **Cost.** Each validation pays a fresh V8 context plus the facades; a run with any JavaScript pays the worker start-up and the bundle compile
  once.

### 18.8 JavaScript hooks (protocol 5)

Hooks can be written in JavaScript with the same facades and patch as the validators (§18.7); only slots whose arguments are objects with
behaviour stay C#-only.

- **Declaration.** The existing `hooks:` syntax with the validator's name form: `hooks: { postProcess: js:orders.stamp }` (library = before the
  last dot). Framework contract: `IHookFactory { Prefix; CreateHook(name, StepBase, HookSlot) }` (`AITaskAgent.Core.Hooks`, DI), asked by
  `HookBinder` before the registry; its errors carry the YAML location: «Step 'out' (type 'JsonOut'): hook 'postProcess' (line 7, column 20)
  'js:nolib.f': the JavaScript library 'nolib' is not known to this host. Libraries: lib.». The extension registers `JsHookFactory` (prefix
  `js:`). A malformed name, an unknown library or a C#-only slot is a build error; whether the library exports the function is checked when the
  run starts («A JavaScript validator or hook of this run names a function its library does not export, so no step was run: step 'out', hook
  'postProcess' 'js:lib.missing': …») and by the designer with the same words.
- **Which slots.** A slot takes JavaScript when its arguments have a **data view** (`IHookData<TSelf>`, static `DataMembers`) and its delegate
  has a known form: asynchronous (`Func<TArgs, Task>`, notification; or `Func<TArgs, Task<T>>` whose args are `IHookOutcome<T>`, decision; an
  around slot in its after form) or synchronous (`Action<TArgs>`, or `Func<TArgs, T>` whose args are `IHookOutcome<T>`, transform; see
  «Synchronous slots»). Result: `postProcess`, `onFinalize`, `enrichActivityBefore`, `enrichActivityAfter`, `enrichStarted`, `enrichCompleted`,
  `buildUserMessage`, `buildSystemMessage`, `configureRequest`, `parseResponse`, `selectConversation`, `onToolLimit`. **C#-only**:
  `onConversationCreated` (`JsHookSlots.Unsupported(slot)`: «its arguments (ConversationCreatedArgs) are objects with behaviour»): its argument
  is the `ConversationContext` the step will use, which a hook changes in place through its methods; a JSON copy and a patch cannot reproduce
  that faithfully. Deciding the conversation from JavaScript is `selectConversation`'s job. (`onTimeout` is code-only and not a `hooks:` key.)
  Checked by `ScriptHookTests.Every_slot_but_onConversationCreated_takes_javascript` and
  `HookDocsTests.Only_onConversationCreated_is_csharp_only_and_says_why`.
- **The data view** (`HookData`, Core; one list per arguments record, the single source of the facades, the stub header and the completion):

  | Args | Members (writable in bold) |
  |---|---|
  | `PostProcessArgs` | `step {name}`, `attempt`, `input`, **`result`** (the value; written back in place with `HookData.WithValue`, which keeps the result's type, error, metrics and validators), `isSuspended` |
  | `FinalizeArgs` | `step {name}`, `result` (null on error), `hasError`, `error` |
  | `BuildMessageArgs` | `step {name}`, `input`, **`message`** |
  | `ParseResponseArgs` | `step {name}`, `response {content, finishReason, model, tokensUsed}`, **`result`** (a written value is built like the built-in parsing: `BaseLlmStep.ResultFromJson`, internal), **`error`** |
  | `ToolLimitArgs` | `step {name}`, `reason`, `message`, `maxToolIterations`, **`finalAnswerPrompt`** (text = `FinalAnswer(text)`, null = `Fail`; through the explicit `IHookOutcome<ToolLimitDecision>`) |
  | `EnrichActivityArgs` | `step {name}`, `activity {traceId, spanId, parentSpanId, operationName}` (null without an activity), **`displayName`** (`Activity.DisplayName`; null/empty = the operation name), **`tags`** (`{ name: value }`; a tag whose JSON did not change keeps its original object, a new/changed one is set with `SetTag` as a scalar or as the compact JSON of an array/object, a missing or null one is removed), `input`, `result` (null before execution or on error). Without an activity the writes are ignored. |
  | `EnrichStartedArgs` | `step {name}`, `event {eventType, stepName, stepPath, correlationId, timestamp, attemptNumber}`, **`additionalData`** (object or null; an unchanged entry keeps its original object, a null entry is removed), **`suppressFromUser`**, `input`. The event is rebuilt as `BaseEvent with { … }` through the explicit `IHookOutcome<StepStartedEvent>`. |
  | `EnrichCompletedArgs` | `step {name}`, `event {eventType, stepName, stepPath, correlationId, timestamp, success, durationMs, errorMessage}`, **`additionalData`**, **`suppressFromUser`**, `result` (null on error), `hasError`. Rebuilt with `with` only when the event is the framework's `StepCompletedEvent`; any other `IStepCompletedEvent` is read-only (a write throws «args.additionalData cannot be written: the completed event is a X, which the framework cannot rebuild»), and its `success`/`stepPath` read null. |
  | `ConfigureRequestArgs` | `step {name}`, `messages` (the request's conversation as data), `tools` (names), **`options`** (the whole `LlmInferenceSettings.Options`; the written object replaces them), **`model`** (not empty), **`systemPrompt`**, **`temperature`**, **`topP`**, **`maxTokens`** (number or null). Each write builds a new request (`with`; the copy constructor clones the options, so the original is never touched) through the explicit `IHookOutcome<LlmRequest>`. Written back in the view's order, so the typed members win over the same key written in `options`. |
  | `SelectConversationArgs` | `step {name}`, `attempt`, `input`, `history` (the shared conversation's messages: `role`, `content`, and when present `name`, `toolCallId`, `toolCalls [{id, name, arguments}]`; `Message.Metadata`/`Native` are not exposed), **`useHistory`** (boolean only). |
  | `ValidateArgs` / `ResultValidateArgs` | `result`, `step {name}` / `result` (documentation of §18.7's facades; the validator payload is unchanged) |

  Plus `args.vars` for every one. Objects with behaviour (`StepBase`, `Activity`, `CancellationToken`, `IServiceProvider`,
  `ConversationContext`, `LlmRequest`) are never members: only data read from them, and writes applied back by the host.
- **The patch is applied in the view's order**: the host writes the touched members back in the order of `DataMembers`, not in the order of the
  writes.
- **Synchronous slots.** `enrich*` and `configureRequest` are synchronous delegates; `JsHook.NotifySync` / `TransformSync` call `RunBlocking`:
  the data view is read and the payload built on the caller's thread; only the worker call runs on the thread pool (`Task.Run`, so no
  `SynchronizationContext` is captured; the caller holds no lock: the run session's gate is taken and released inside the call). The caller
  blocks for at most `SyncWaitMs = JsValidatorOptions.TimeoutMs + 2 s (kill grace) + 10 s (SyncSlackMs: queueing behind another serialized call
  of the run and a respawn)`, with a linked `CancellationTokenSource` that cancels the call at that bound (the worker client kills the worker; the
  next call starts another). The patch is applied on the caller's thread, so an abandoned call's late answer is never applied. A timeout of the
  call itself, a killed or dead worker, a JavaScript error or a write that does not fit is a `StepHookException`, handled by the slot's own rule:
  `StepBase` logs and swallows it for the `enrich*` slots (the base event is used); `configureRequest` fails the step (fatal, no retry). Cost: the
  waiting thread is a blocked thread-pool thread (bounded). Tests: `ScriptSyncHookTests`.
- **`selectConversation` in JavaScript** is an ordinary asynchronous notification slot (`Func<TArgs, Task>`): `args.useHistory` is its writable
  member, so the notification plus the patch is enough (`ScriptSyncHookTests.A_selectConversation_hook_reads_the_history…`).
- **Run.** `JsHook` (internal) is the target of the slot's delegate (built by reflection with the slot's own delegate type) and implements
  `IPipelineRunHookProvider` with the ScriptStep's hook; `PipelineRunHooks` also looks at the targets of a step's hooks (`HookSlots.Bound`), so a
  run whose only JavaScript is a hook starts the worker (`ScriptHookTests.A_run_whose_only_javascript_is_a_hook…`). Same `JsValidatorOptions`
  limits per call, same kill and respawn. Shared code for validators and hooks: `JsFunctionCall` (payload `keys`, allow list, bridge, bundled
  session or a worker of its own).
- **Protocol 5** (the synchronous slots and `selectConversation` use the same `hook` call; only the host waits differently). `run.call = hook`,
  payload `{ fields, writable, keys }`, envelope `{ type, patch, fields }`: `patch` is the `args.vars` patch of §18.7, `fields` the patch of the
  writable members (same format, `path[0]` is the member). The facade (`makeArgs`, hook branch): one getter per field; a read-only member throws
  `TypeError: args.input.x is read-only.`; a writable one can be changed inside (`args.result.total = 5`) or reassigned (`args.message = '…'`);
  `delete args.result` throws (assign null). The host applies `fields` to a copy of the values it sent (`VariablePatch.Apply` over a
  dictionary), writes each touched member back through the data view, then applies `patch` to the variables.
- **Return and errors.** The function returns nothing: any other return is a `StepHookException` («it returned object; a JavaScript hook
  returns nothing and changes args.result (or args.vars).»; a `Promise` is named as such). A JavaScript error, a broken limit, a value that does
  not convert (`args.result = 'x'` on a numeric result) or a dead worker is a `StepHookException` too, handled as an exception of a C# hook of the
  slot. The exception names the function (`Hook 'js:bad.throws' of step 'out' failed: …`).
- **Designer.** `PackageScripts.CheckAsync` validates `hooks:` `js:` names with the validators' listing (codes `js_hook_name`,
  `js_hook_library_unknown`, `js_hook_slot` for a C#-only slot, `js_hook_function`; on the line of `hooks:`); `HookChecks` skips them. The slot
  dropdown offers the `scriptFunctions` in JavaScript mode. Tests: `ScriptHookTests`, `JsHookDesignerTests`.

### 18.9 Progress from a script (protocol 6)

- **Global.** `progress(message, current?, total?)`, frozen, in a `step` call only (next to `context` and `nextStep`): a JavaScript validator or
  hook and the load-time listing do not get it. The event is the **step's** progress; a library `require`d by the step's code runs in the same
  context and sees it.
- **Message.** Worker→host `progress` (`text`, `current`, `total`), one way like `log`: the worker does not wait. `text` is the message
  (`null`/`undefined` = empty; a value that is not text is sent as JSON, like `log`), cut at `ScriptLimits.MaxLogLength` (8192) with
  `...[truncated]`; `current`/`total` are JSON integers or null. In the script a figure must be a finite number (otherwise `TypeError: progress:
  current must be a number.`); it is truncated towards zero and kept within 32 bits; the host again accepts only integers that fit 32 bits
  (anything else is null), so only an `int?` reaches the event.
- **Host.** `IScriptHostBridge.ProgressAsync(message, current, total, ct)` (internal, with a default that does nothing: the validators' and hooks'
  bridge keeps it). `ScriptStep`'s bridge sends `StepProgressEvent { StepName = step id, EventType = ScriptStep.ProgressEventType ("progress"),
  Message, CurrentProgress, TotalProgress, CorrelationId }` through `PipelineContext.SendEventAsync`, which swallows delivery failures and does
  nothing without an event channel: `progress` never fails a step.
- **Limits.** None of its own beyond the message length: like `log`, the number of calls is bounded only by the call's `timeoutMs`. A host that
  keeps events bounds them itself (the designer's `RunEventLog`, `WorkflowDesignerOptions.MaxEventsPerRun`, default 20 000).
- **Version.** `ScriptProtocol.Version = 6`; a worker of an older protocol is refused with the usual message. Tests: `ScriptProgressTests`,
  designer `StepCodeTests`.

### Deviations of phase F

Implementation details of §18.1-§18.5 that the contract above does not spell out:

- **Library names follow the workspace rule** (`WorkspaceStore.IsValidName`), the one schemas and prompts use; the entry is `scripts/<name>.js`
  (rank 9 in `PackageArchive.Classify`, a `scripts` folder in `FromDirectory`/`ExtractTo`). `PackageArchive.Write` rewrites the manifest
  `scripts` list (`SyncScriptsField`) only when it changes, so a package without libraries stays byte-identical.
- **`PackageStore.SaveEntries` also copies `manifest.requires` when a `scripts/…` entry is saved**, and `PackageStore.SaveScriptHost` (the
  request list, `PUT …/script-host`) saves the workflow entry with it: the request travels with the same mechanism as the NuGet lock.
  `ManifestRequires.IsEmpty` tells whether anything is left in `requires`.
- **Grant registration.** The grant computed by `PackageScripts.For` is registered after the host's own services (`EngineExtras.Scripts`): it
  replaces a `ScriptHostOptions` the host registered, so a host cannot widen a package by accident. The `Script` section of `config.json` is
  reserved (`EnvironmentSections.Script`).
- **`uses`/`allow`/`maxCalls`/`maxCallKb`** carry catalog editor hints (`x-editor: script-libraries` | `script-host`,
  `Catalog/StepCatalog.cs:288`). A function not requested by the package or not grantable is a validation **warning**
  (`script_host_function_not_granted`) and a failure at run time.
- **Syntax diagnostics** are `WorkflowError`s with code `script_syntax`: a step's carries `stepId`, the YAML line of the failing line (first line
  of the block plus the line inside the script) and `codeLine`; a library's carries `file = scripts/<name>.js`.
- **Frontend.** `ScriptsProvider`/`useScripts` (`state/scripts.tsx`), `ScriptsSection` (the two settings sections of §18.5), `ScriptNamesField` for
  `uses`/`allow` (a name the catalog lacks is kept and marked «no disponible» (not available), `features/inspector/fields/ScriptNamesField.tsx:54`;
  a function the host would not grant is flagged), a JavaScript section in the trust dialog (`features/packages/PackagePrompts.tsx:229`), and the
  «dinámico» marker of §18.5.

## 19. (Removed)

This section described a sample that is no longer part of the repository.

### Import a configuration from another package

Reuse the providers and profiles of another package without typing them again. Besides «Guardar como configuración…» (Save as configuration:
package → library, keys kept encrypted or stripped) and «Aplicar configuración…» (Apply configuration: library → open package, `replace` or
`merge`, `POST /library/configs/{n}/apply`) (`features/library/ConfigLibraryActions.tsx`), plus `POST /packages { fromConfig }`, there is a
direct path from **another package of the workspace**, without the library in between:

- **Core:** `LibraryStore.ApplyConfigFromPackage(sourcePackageId, package, mode = Merge, sections = null)` reads the saved `config.json` of the
  other package; `LibraryStore.ApplyConfigObject(JsonObject, package, mode, sections)` is the body shared with `ApplyConfig` (same merge/replace
  rules, same `reenter` list and warnings; nothing is written to disk until the package is saved). The same package as source is
  `InvalidPackageException("same-package")`.
- **Web:** `POST /api/library/configs/from-package { package, fromPackage, mode?, sections? }` → `ApplyConfigResultDto` as apply (mode default
  `merge`; 400 for a missing field or a wrong mode; 404 for an unknown source; the target must be open, `package_not_open` otherwise).
- **CLI:** `library config import --source <other.zip> --package <package.zip> [--mode merge|replace] --workspace <dir>`; exit code 2 for usage
  errors.
- **Frontend:** «Aplicar configuración…» first asks «De dónde viene» (where it comes from): the library or «Otro paquete» (another package: a
  select of the other saved packages of the workspace; merge by default) (`features/library/ApplyConfigDialog.tsx`).
- **Keys:** copied as stored (`${VAR}` as text, `enc:v2:` values unchanged, never plaintext, nothing printed). Encrypted values open with the
  same master password; those that do not decrypt come back in `reenter`; they are re-sealed to the package's salt at the next save (as with
  apply).
- **Merge rules:** providers, profiles, fallbacks and MCP servers the package lacks are added; same name = the package's is kept and listed in
  `conflicts`; `Storage`, `FileTools`, `Timeouts` and `DefaultProfile` are copied only if the package has none.
- **Tests:** Web `Import_from_another_package_merges_its_saved_configuration_without_the_library`, CLI
  `Config_import_takes_the_configuration_of_another_package_zip_without_the_library_and_never_prints_keys`.

## 20. Import by sections and the application's NuGet settings

### 20.1 Importing only some sections of a configuration

- **Section ids** (`ConfigSections`, `Samples/WorkflowDesigner.Core/Library/ConfigSections.cs`): `providers` (`Providers` and
  `FallbackProviders`), `profiles` (`Profiles`, `DefaultProfile` and `ProfileDefaults`; the former id `roles` is accepted as `profiles`), `mcp`,
  `timeouts`, `storage`, `filetools`, and `plugins:<id>` (a plugin's own section under `Plugins`, §25.9; the former `extensions:<Name>` is
  accepted as `plugins:<Name>`). `Describe(config)` lists only the sections the configuration has, with `{ id, label, count, names }`;
  `Normalize(ids)` lower-cases the fixed ids (a plugin id keeps its case), removes repeats and throws `ArgumentException` for an unknown id or an
  empty list. `Secrets` (the verifier) and `Script` are not importable on their own.
- **Core:** `LibraryStore.ApplyConfig`, `ApplyConfigFromPackage` and `ApplyConfigObject` take `IEnumerable<string>? sections = null`. **`null` =
  the whole configuration.** With sections the package's configuration is the base and only the selected sections change: `merge` uses the merge
  rules over the selected sections (plus plugin sections: added when missing, a `conflicts` entry of kind `plugin` when a different one exists);
  `replace` takes the source's value for each selected section the source has and leaves the rest of the package alone (so replacing a subset is
  not «make the package equal to the source»; with every section checked the UI sends no `sections`, which is the whole replacement).
  `ConfigApplyResult.sections` echoes what was applied (null = all).
- **Profiles without their providers:** when profiles are imported, a warning (not an error) names the providers they point to that the package
  does not have after the import («Los perfiles importados apuntan a proveedores que el paquete no tiene: …», `LibraryStore.cs:620`). Only
  profiles that were added or replaced are checked.
- **Keys:** `enc:v2:` values travel as stored, never in plaintext; the `reenter` list and the warnings of apply cover them. Only the slots of
  imported providers and MCP servers are checked.
- **API:** `sections: [...]` in the bodies of `POST /api/library/configs/from-package` and `POST /api/library/configs/{name}/apply`; unknown or
  empty (`[]`) → 400 and nothing changes. Preview for the form: `GET /api/library/configs/{name}/sections` and
  `GET /api/library/configs/from-package/{id}/sections` → `[{ id, label, count, names }]` (404 for an unknown item or package).
- **CLI:** `library config import … --sections providers,profiles,plugins:Name`, `library config apply … --sections …`, and
  `library config import --source <zip> --list-sections` (prints `id<TAB>count<TAB>names`, needs no `--package`). An unknown section is a usage
  error (exit code 2).
- **Frontend:** «Aplicar configuración…» shows a «Qué importar» (what to import) group of checkboxes (all checked at first, the names of the
  items under each) for both origins (`features/library/ApplyConfigDialog.tsx`); with none checked it cannot continue; the confirmation lists the
  chosen sections; the result lists plugin conflicts. A server without the preview route imports everything.

### 20.2 NuGet sources and cache folder of the application

- **Settings file** (`%LOCALAPPDATA%\WorkflowDesigner\settings.json`, `UserSettings`): `nuget: { sources: [{ name, source, enabled }],
  cacheDirectory }`. An older plain `nugetSources` list is still read (each entry is an enabled source named after itself) and is folded into
  `nuget.sources` the first time the settings screen saves. Disabled entries stay in the file and are not used.
- **Precedence:** sources are the union, in this order: host (`WorkflowDesigner:NuGetSources`, CLI `--nuget-source`) → environment variable
  `WORKFLOW_DESIGNER_NUGET_SOURCES` → enabled entries of the settings file. The cache folder is the first of: `WorkflowDesigner:NuGetCacheDirectory`
  or `--nuget-cache` → `nuget.cacheDirectory` of the settings file → `<data>/nuget` (the CLI's default without a workspace:
  `%LOCALAPPDATA%\WorkflowDesigner\data\nuget`).
- **CLI:** reads the same file (`CliSettings`: `WORKFLOW_DESIGNER_SETTINGS` or the default path; it never writes it). Tests point
  `CliSettings.PathOverride` at a file of their own so a developer's settings never leak in.
- **Validation** (`NugetUserConfig.Validate`, every problem is returned at once): a name and a source are required, names (case-insensitive) and
  sources are unique, only absolute folders or `https://` URLs, **no `http://`, no user, password or query in a URL (feeds with authentication
  are not supported: no credential is stored anywhere)**, the cache folder must be absolute.
- **API** (`Api/NugetSettingsEndpoints.cs`): `GET /api/nuget/sources` → `{ sources, entries: [{ name, source, enabled, origin:
  settings|appsettings|env, editable }], cacheDirectory, cacheOrigin: appsettings|settings|default, cacheSetting, settingsFile }`;
  `PUT /api/nuget/sources { sources: [{ name, source, enabled }], cacheDirectory }` → the same DTO (400 `invalid_nuget_settings` with
  `problems[]`; `settings_not_writable`); `POST /api/nuget/sources/test { source }` → `{ ok, kind: folder|url, message, packages }` (a folder
  must exist and reports its `.nupkg` count; an `https` URL gets one GET with a 5 s timeout, no credentials, nothing written);
  `GET /api/nuget/cache` → `{ directory, exists, files, packages, bytes }` of the cache in use.
- **Applied live:** saving writes `settings.json` and updates the options of the open workspace (`WorkspaceHost.Options`, which the next
  workspace opened clones), so a restore uses the new sources and cache at once. Plugins already loaded keep the closure they read at load time;
  the NuGet settings of the plugin service are read when the workspace's service is created (a new workspace or a restart).
- **Frontend:** the header's settings dialog «Ajustes de la aplicación» (application settings, `features/settings/AppSettingsControl.tsx`) →
  NuGet sources (`features/settings/NugetSettingsPanel.tsx`): the sources of the host or the environment read-only with their origin, the
  editable ones (active checkbox, name, folder or URL, «Probar» (test), remove), «Añadir origen» (add source), «Carpeta de caché» (cache folder;
  read-only when the host fixes it), «Ver tamaño» (show size), «Guardar ajustes» (save settings) and the problems the server reports.
- **Limits:** no authenticated feeds; no `nuget.config` is read; the URL probe makes an outbound request to what the user typed (the backend is
  loopback-only and cross-site guarded); changing the cache folder does not move what was already downloaded.

## 21. Step packages loaded at run time — superseded by §25

The former `NugetStepLoader` and its `steps-packages.json` no longer exist: plugins (§25) replace them (`PluginLoader`, §25.7; `plugins.json`,
§25.6, which migrates an old `steps-packages.json` once; renames in §17.2). Usage guide: `AITaskAgent.NugetLoader/README.md`. How the NuGet
origin of `PluginLoader.InstallAsync(id, version)` behaves beyond §25:

1. The id and the version (a version or a range, never floating) are checked as in §16.1 (`NugetRequirement.Problem`) → `invalid-package`,
   nothing written.
2. A lock made for exactly this request (`requiresHash`) is reused and only materialized (offline works); failing that, when the installed
   version satisfies the request its own lock is reused; otherwise `NugetResolver.RestoreAsync` resolves it (needs `AllowNetwork` and a source).
   The cached `.nupkg` files are checked against the lock (`hash-mismatch`) and every extracted DLL and native library must be byte-identical to a
   file of its `.nupkg` (`content-mismatch`).
3. For the same version with a different closure, the new lock is written only after approval, so a refused install never leaves the installed
   plugin with a lock its approval does not cover. If another version of the plugin is loaded in this process, the new one is approved, recorded
   and reported `restart-required`.
4. Trust is asked unless `plugins.json` already approved this exact version, `.nupkg` hash and closure hash; not approved → nothing loaded,
   nothing recorded. Approved but nothing loadable (`no-assemblies`, `load-failed`) → not recorded.
5. `LoadInstalledAsync` never reads a source: lock → `.nupkg` hash → cache → content check → trust (asked only when the approved hashes differ,
   `Changed`) → load. A reload that changes nothing writes nothing. `RemoveAsync` removes the entry and its locks, keeps the cache, and the types
   stay registered until the restart.

## 22. Step packages in the designer (backend) — superseded by §25

The designer's former step-package service and routes are replaced by `PluginService` (§25.9) and the `/api/plugins…` routes (§25.10);
`ApprovalTrustPolicy` is described in §25.9. Behaviour that §25 does not state in one place:

- **`StepCatalog` is swapped whole.** It keeps one immutable state (`CatalogDto`, tag → `StepTypeInfo`, revision) behind a volatile reference;
  `Refresh()` rebuilds it under a lock and swaps it, so the singletons that hold the catalog (`YamlReader`, `PackageStore`, `LibraryStore`,
  `WorkflowValidator`, `RunManager`, `PackageTrust`, the endpoints) see it without changing reference. `PluginsChanged` calls it (§25.9).
  `Snapshot()` returns a catalog frozen on the current state: `YamlReader.Read`, `WorkflowValidator` and the preparation of a run take one at the
  start, so an operation never mixes two states. Registries never remove a tag, so a refreshed catalog only adds. A registered step type that
  cannot be described is left out and listed in `CatalogDto.pluginProblems` with code `step-describe-failed` (tag as `step`, assembly as
  `folder`).
- **Each workspace has its own plugin service and install folder** (`<data>/plugins`), created over its options; opening another workspace
  creates a new service and loads that workspace's plugins before building its container. The types of the previous workspace stay in the
  process (load contexts are not collectible) but are in neither the registry, the catalog nor the runs of the new one; reopening a workspace
  loads its plugins again in new contexts (memory grows with each reopening). The local repository `<data>/nuget-repo` is per workspace too.
- **Plugin types reach every engine collection** (catalog, validation, run, hook and tool listings) after `ConfigureEngineServices`; a tag the
  collection already has keeps its type. A dedicated internal `WorkflowDesignerOptions.Plugins`, reset by `CloneFor`, is used instead of chaining
  `ConfigureEngineServices`, because `WorkspaceHost` clones the options in use and a chained delegate would carry one workspace's plugins into the
  next.
- **The two steps of the approval** (`ApprovalTrustPolicy`): the first call is refused and the request is remembered as shown (for 30 minutes,
  `ApprovalTrustPolicy.ShownLifetime`); the second approves only when it carries the `Sha512` (and optionally the closure digest) of a request
  this backend showed less than 30 minutes ago, once. A hash learnt elsewhere is refused and shown. A plugin whose content changed since it was
  approved is refused at start-up and listed as pending. **What it protects against:** installs nobody meant and cross-site requests
  (`CrossSiteGuard`, loopback only). It does not prove that a person is in front of the screen: the API has no authentication and
  `CrossSiteGuard` lets through requests without `Sec-Fetch-Site`, so any process of the same user can make the 202 and then the 200. Such a
  process can already run code as that user.
- **Installing while a run is in progress is allowed**: a run uses the collection built when it started and the catalog only gains tags.
- **Limits**: the shown requests live in memory (a restarted backend shows the request again: 409 `trust_stale`, then 200); the NuGet settings
  are read when the workspace's service is created; no sandbox: an approved plugin runs in the host process with its permissions; the two-step
  approval does not authenticate the user.

## 23. Step packages in the CLI — superseded by §25.11

The former `steps …` and `extension …` command groups are the single `plugin` group of §25.11; `--extensions` is `--plugins`; exit code **7**
(`ExitCodes.ApprovalRequired`: needs approval, nothing was loaded or recorded; repeat with `--trust`) and 0/1/2 keep their meaning. Behaviour
that §25.11 does not repeat:

- A CLI command is one process: «install» means «recorded for the next command» and «restart» means «the next command». Nothing is loaded live.
- `run`, `resume`, `session turn`, `validate`, `list-steps` and `package info` create the plugin service with `NeverTrust` before the catalog is
  built and load what is recorded from the cache (no network, no sources); a plugin that changed is reported on stderr
  (`warning: plugin not loaded (<code>): …`, with the approving command) and not loaded, and the workflow fails on the unknown step tag.
  `list-steps --strict` exits 1 on such problems.
- `--trust` exists only on `plugin install` and approves exactly the plugin being installed (`InstallTrust`, armed only while that install runs),
  never `AlwaysTrust`; `plugin trust` approves an already recorded plugin the same way.
- `<data>` is `--data`, else `<workspace>/data` with `--workspace`, else `%LOCALAPPDATA%\WorkflowDesigner\data`; `validate`, `list-steps` and
  `package info` take `--data` too. Commands that only read leave the install and repository folders byte-for-byte as they were. `session` and
  `resume` have no `--nuget-cache`: they use `<data>/nuget`.
- Two CLI processes over one data folder keep each other's entries (`plugins.json.lock`); two installs of the same plugin at the same time end
  with the last write. There is no sandbox.

## 24. «Plugins instalados»: one place for plugins

The header view `#/installed`, labelled «Plugins instalados» (installed plugins, `app/AppHeader.tsx:18`), lists every plugin and needs no open
package (the per-package configuration view says «Abre un paquete», open a package, when none is open). It is `features/plugins`
(`PluginsView`, `PluginCard`, `PluginTrustDialog`, `PluginLoadResult`, `AddPluginButton`/`AddPluginDialog`, `RepositoryList`, `WhereInstalled`)
and `state/plugins.tsx`. The header button adds ` ⚠` when a plugin is in error, pending or needing a restart, or a registry problem belongs to no
plugin (`app/AppHeader.tsx:77`).

- Each plugin is a card with an origin badge (folder / NuGet), its state (`loaded`, `pending-trust`, `error`, `restart-required`), folder, hash,
  the steps with their tag, tools, hooks, templates and configuration (schema with secret fields flagged), warnings and notes; install by
  id/version, «Añadir plugin…» (add plugin: `.nupkg` files or a folder, §25.8, §25.10), approve (the two-step trust dialog lists hashes,
  assemblies and contributions) and remove. «Dónde se instalan» (where they are installed) shows the roots, install, cache and repository folders
  from `GET /api/plugins`, and a `dotnet publish` command to publish a folder plugin.
- The palette marks steps of a plugin with a «Plugin» badge (the id as tooltip) and the inspector links the step to the view.
- Data comes from `GET /api/plugins` (§25.10) and `CatalogDto.plugins` / `StepTypeDto.plugin`; the view edits no plugin configuration.
- **Not implemented**: the class name of a step is not shown (`StepTypeDto` has no type name); there are no per-package plugins (a plugin is
  global to the application, per workspace folder).

## 25. Plugins: unified loading (contract)

A **plugin** is the single unit of extension: a NuGet package or a folder that adds steps, tools, hooks, validators, response types, templates
and configuration. This section is what the framework and `AITaskAgent.NugetLoader` implement, and what the designer (service §25.9, REST
§25.10, CLI §25.11, frontend §24) runs on; §17 and §21-§24 describe the former model only as notes and the table of renames (§17.2). A plugin
is driven by one class that implements `IExtension`: its `Register` registers everything the plugin needs and `Info()` declares what it is
going to register (§25.3a). The same `IExtension` is the framework's own DI composition (Llm, Script, FileTools, Mcp, CSharp). Type discovery
(§25.3) is the trust preview and the fallback for a plugin that has no `IExtension`.

### 25.1 Contracts in the framework

| Contract | Assembly / namespace | Shape |
|---|---|---|
| `[Hook(Name?, Description?)]`, `[Validator(Description?)]`, `[ResultValidator(Description?)]`, `[ResponseType(name?)]` | `AITaskAgent.Abstractions`, `AITaskAgent.Core.Hooks` | On `public static` methods / public classes. Hook name = `Name` or `Class.Method` (nested `Outer.Inner.Method`, no namespace); validators always `Class.Method`. The C# unit honours `Name` too. |
| `IExtension` | `AITaskAgent.Abstractions`, `AITaskAgent.Core.Abstractions` | `string Name`; `void Register(IExtensionBuilder)`; `Type? ConfigurationType` and `JsonSchema? ConfigurationModel()` (default: `TypeSchemaBuilder` over the type); default members `ExtensionInfo Info()` (empty by default), `IReadOnlyDictionary<string,string?> ConfigurationDefaults(PluginContext)` and `IReadOnlyList<string> RootSections` (same key rules as `IPluginConfiguration.Defaults/RootSections`). For a plugin, one public concrete class with a public parameterless constructor. |
| `ExtensionInfo`, `ExtensionEntry`, `ExtensionKinds` | `AITaskAgent.Abstractions`, `AITaskAgent.Core.Abstractions` | Plain data: `ExtensionInfo.Entries: [ExtensionEntry(Kind, Name, Type?, Description?)]`, kinds `step`, `tool`, `toolSource`, `hook`, `validator`, `resultValidator`, `responseType`, `templateSource`, `configuration`, `rootSection`, `scriptObject` (§18.7; named, reported by `ActualInfo`) and `scriptLibrary` (named; the host's listing of a plugin's `js/`, never in `ActualInfo`). `ExtensionInfo.Difference(declared, actual)` compares by name for named kinds and by class for the rest. No `ITool` here: classes are named by `FullName`. |
| `IExtensionBuilder` | `AITaskAgent.Abstractions`, `AITaskAgent.Core.Abstractions` | Besides `Services` and the `AddStep…` members: `Plugin` (`PluginContext?`: id, version, folder while a host runs it; null in a plain collection), `AddHook(name, kind, MethodInfo, description?)`, `AddHooksFromAssembly(Assembly)`, `AddResponseType(name, Type)`, `AddResponseTypesFromAssembly(Assembly)`, `AddToolType(Type)`, `AddToolInstance(object)`, `AddToolSourceInstance(object)`, `AddTemplateSourceInstance(object)`; default bodies throw `NotSupportedException` (a builder that cannot wire something says so). `AddScriptObject(name, Type, factory?, description?)`, whose default body adds a `RegisteredScriptObject` to `Services` (every builder supports it; typed form `AddScriptObject<T>` in `AITaskAgent.Extensions.Script`). Typed forms in `AITaskAgent.Extensions.Llm` (`AITaskAgent.LLM.Configuration.ExtensionBuilderToolExtensions`): `AddTool<T>()`, `AddTool(ITool)`, `AddToolSource(IToolSource)`, `AddTemplates(ITemplateSource)`, `AddToolsFromAssembly`, `AddTemplatesFromAssembly`, `AddAllFromAssembly`. |
| `ExtensionDiscovery` / `AssemblyDiscovery` | `AITaskAgent.Core.Abstractions` (Abstractions) / `AITaskAgent.LLM.Configuration` (`AITaskAgent.Extensions.Llm`) | Reusable discovery helpers: `ExtensionDiscovery.TaggedSteps/Hooks/ResponseTypes/Describe(assembly)` (what Abstractions sees), `AssemblyDiscovery.Describe(assembly)` (adds tools, tool sources and template sources). An extension that registers with `AddAllFromAssembly` can return `AssemblyDiscovery.Describe(assembly)` from `Info()`; one that registers by hand writes its `ExtensionInfo` by hand. |
| `ExtensionCapture` | `AITaskAgent.Abstractions`, `AITaskAgent.Core.Abstractions` | An `IExtensionBuilder` that registers nowhere and keeps what `Register` asked for (`CapturedSteps`, `Hooks`, `ResponseTypes`, `ToolTypes`, `ToolInstances`, `ToolSources`, `TemplateSources`, `Services`); `ActualInfo(extension)` reports it as an `ExtensionInfo`. The loader and the host-referenced plugins use it. |
| `IPluginConfiguration` | `AITaskAgent.Abstractions`, `AITaskAgent.Core.Abstractions` | **Fallback**: only for a plugin without an `IExtension` (an extension-driven plugin declares its configuration through the `IExtension` members above, which give the same schema, defaults, root sections and `x-secret` marking). `Type? OptionsType`; `JsonSchema? Schema()` (default: `TypeSchemaBuilder.Build(OptionsType, configuration: true)`); `IReadOnlyDictionary<string,string?> Defaults(PluginContext)` (default empty; keys relative to the plugin's section, or to the root for a key of a root section); `IReadOnlyList<string> RootSections` (default empty). At most one per plugin, public parameterless constructor. `PluginConfigurationRules.Problem(section)`: a root section is a top-level name and never `AITaskAgent`. |
| `PluginContext(Id, Version, Folder, IConfiguration Section)` | `AITaskAgent.Abstractions`, `AITaskAgent.Core.Abstractions` | `Folder`: the folder plugin, the extracted `plugin/` folder of a NuGet plugin shaped as a folder (§25.2), or the extracted `lib` folder of another NuGet plugin. |
| `IToolSource { IEnumerable<ITool> Create(PluginContext) }` | `AITaskAgent.Extensions.Llm`, `AITaskAgent.LLM.Tools.Abstractions` | Tools with arguments or dependencies. A public concrete `ITool` with a public parameterless constructor is discovered on its own. |
| `ITemplateSource { ITemplateProvider? Create(PluginContext) }` | `AITaskAgent.Core`, `AITaskAgent.Support.Template` | Chained after the workflow package's own `prompts/`. |

`AITaskAgent.Abstractions` references `Microsoft.Extensions.Configuration.Abstractions` (for `PluginContext.Section`).

### 25.2 Plugin, manifest, own assemblies

- **NuGet plugin**: a package resolved by `NugetResolver` (§16) into the private cache; its nuspec is the manifest; its **own assemblies** are
  the direct package's `lib/<nearest tfm>` DLLs (never its dependencies).
- **NuGet plugin shaped as a folder**: a package with the entry `plugin/plugin.json`. The resolver extracts every `plugin/**` entry with its
  relative path to `<cache>/packages/<id>/<version>/content/plugin` (entries that would leave it are refused, the extraction caps apply); the
  loader then treats that folder as a folder plugin's: `plugin.json` (`assemblies`, or the folder rules below) names the own assemblies,
  `PluginContext.Folder` is that folder (content files and private executables are there), and the other DLLs at its top level are private
  dependencies beside the closure of the nuspec's `dependencies` (downloaded from the configured sources like any NuGet dependency; the host's
  shared set is not). The manifest's `id` must be the package id (`id-mismatch`); the nuspec's version wins over the manifest's. Every file of
  `plugin/` is checked against the verified `.nupkg` (a file added, missing or changed in the cache is `content-mismatch`) and its SHA-512 is
  what the load context accepts. A `*.deps.json` should not be shipped there (its packages would not be beside the main assembly).
- **Folder plugin**: a folder used in place (nothing is copied), usually a `dotnet publish` output. Optional `plugin.json`:
  `{ "id": "Example", "version": "1.0.0"?, "description": "…"?, "contract": 1, "assemblies": ["ExamplePlugin.dll"]?, "extension": "Full.Type.Name"? }`.
  `id` (a NuGet-style id) and an integer `contract` ≥ 1 are required; a `contract` above `PluginFolder.SupportedContract` (1) is
  `contract-too-new`; `assemblies` are file names inside the folder (no `..`, no rooted path, `.dll`). Without `plugin.json`, a legacy
  `extension.json` is read as one (`name` → `id`, `assembly` → `assemblies`, `extensionType` → `extension`, warning `legacy-manifest`; its
  `nuget` section is ignored: a folder ships its dependencies). Without either: the own assembly is `<folder name>.dll`, else the only DLL at the
  top (several DLLs: `no-assemblies`); the id is the caller's (`InstallFolderAsync(folder, id)`) or the folder name; contract 0. A manifest id
  that is not the caller's id is `id-mismatch`. Version: the manifest's, else `[AssemblyInformationalVersion]` (without `+metadata`) or the
  assembly version of the first own assembly (read from metadata), else `0.0.0`, normalized. UNC and device paths (`\\…`, `\\?\…`) are refused
  (`invalid-plugin`).
- Only the own assemblies are scanned for contributions (a published folder carries `FileTools.dll` and others whose types must not appear as
  the plugin's).
- **Entry point**: the one public concrete `IExtension` of the own assemblies, or the class `plugin.json` names with `"extension"`. Several
  `IExtension` classes and no `extension` is the stopping problem `multiple-extensions`; a name that is not one of them, `extension-not-found`;
  a plugin whose only `IExtension` cannot be created (not public, abstract, generic, no public parameterless constructor), `invalid-extension`.
  All three are found from metadata, before trust.

### 25.3 Discovery without side effects

`PluginScanner.Scan(ownAssemblies, dependencies, extensionType?)` reads **metadata only** (`System.Reflection.Metadata` over the bytes): no
`Assembly.Load` of the plugin, no load context, no attribute constructor, before approval (a test compares `AssemblyLoadContext.All` and the
loaded assemblies before and after). Base types and interfaces are followed through the plugin's own and dependency files (metadata) and, for
shared assemblies (`SharedAssemblySet.HostWins`), through the host's copy; a type whose base or interface is in an assembly nobody has is
reported (`type-load-failed`) and left out. Result `PluginContributions` (JSON camelCase, part of the trust request):

| Field | What |
|---|---|
| `steps: [{ tag, type, tagged }]` | Public, concrete, non-generic `IStep`; `tag` = `[StepTag]` or `Type.FullName` (`tagged: false`); never dropped. Only a concrete, non-generic class that is not public goes to `LoadReport.Skipped` (`not-public`); abstract classes, interfaces and open generics are bases, never reported. |
| `tools: [{ type }]` | Public concrete `ITool` with a public parameterless constructor. |
| `toolSources`, `templateSources: [{ type }]`; `configuration: { type } \| null` | `IToolSource`, `ITemplateSource`, `IPluginConfiguration`: public, concrete, parameterless constructor (else `invalid-contribution`, ignored); two configurations = `multiple-configurations`. |
| `hooks: [{ name, kind: Hook\|StepValidator\|ResultValidator, type, method, description }]` | `public static`, non-generic methods of public classes (else `invalid-hook`, ignored). |
| `responseTypes: [{ name, type }]` | `[ResponseType]` public, non-abstract, non-generic classes (else `invalid-response-type`). |
| `extensions: [type]`, `extension: { type } \| null` | Every public concrete `IExtension` with a public parameterless constructor, and the entry point chosen among them (§25.2, §25.3a); an `IExtension` that cannot be created next to a valid one is ignored with the warning `ignored-extension`. |
| `assemblies: [file]` | The own assemblies scanned. |

A tag, hook name or response type name declared twice inside the plugin is `collision`.

**This scan is the trust preview**: it is what the user sees and approves. For a plugin that has an `IExtension` it is a prediction, not the
registration: what `Register` really registers is only known after approval (§25.3a).

### 25.3a The entry point: `IExtension`, `Info()` and `info-mismatch`

A plugin is driven by a class that implements `IExtension` and registers everything it needs (steps, tools, hooks, validators, response types,
templates, configuration); `IExtension.Info()` returns what it is going to register, by discovery or by hand. `[StepTag]`, `[Hook]`,
`[Validator]`, `[ResultValidator]` and `[ResponseType]` let `AddStepsFromAssembly`, `AddHooksFromAssembly` and `AddResponseTypesFromAssembly`
register by scan without names. Tool names are qualified by the plugin (§25.9) and plugin prompts are read-only (§25.10).

**Security: nothing of the plugin runs before approval.**
- The trust dialog and `TrustRequest.Contributions` show **what the metadata scan (§25.3) sees** plus the **entry point**
  (`contributions.extension.type`, found by metadata too). That list is a preview; it is not what `Register` will do.
- `Info()`, the constructor and `Register` run **after** approval, inside the plugin's load context (`PluginExtensionRunner.Run`, called by
  the loader). A test compiles a plugin whose constructor, `Info()` and `Register` write marker files and asserts that none exists, no assembly of
  the plugin is loaded and `AssemblyLoadContext.All` is unchanged after a refused install, and that the three exist after an approved one
  (`PluginExtensionTests.Nothing_of_the_plugin_runs_before_approval_and_the_extension_runs_only_after`).
- A plugin refused after approval (collision, `Accept`) has already run its constructor, `Info()` and `Register` (known limit, as for attribute
  and tool constructors in §25.5).

**`Info()` is the plugin's declaration and is not trusted.** After loading, the loader runs `Register` against an `ExtensionCapture` (nothing is
registered anywhere; the step registry it reads is the loader's) and compares `Info()` with what was really registered
(`ExtensionCapture.ActualInfo`, which adds `ConfigurationType` and `RootSections`): `ExtensionInfo.Difference` → problem **`info-mismatch`** (a
warning; the message names the items declared and not registered, and registered and not declared). **The real registration is what the
designer uses.** If `Info()` throws: `info-failed` (warning) and the declaration is taken as empty. `LoadedPlugin.Extension` (`PluginExtension`)
keeps the instance, `Declared`, `Registered`, `Missing`, `Extra` and the instances `Register` handed over (tool instances, tool sources, template
sources, the services it added).

**Selection and failure.** Exactly one `IExtension` in the own assemblies drives the plugin (§25.2). If the constructor or `Register` throws, or
registers a hook or response type name twice, or a step tag twice: `extension-failed`, nothing of the plugin is registered and it is not
recorded. **A plugin with no `IExtension` loads by the type discovery of §25.3.** For an extension-driven plugin the lists in `LoadedPlugin`
(`Steps`, `Tools`, `ToolSources`, `Hooks`, `ResponseTypes`, `TemplateSources`) are the real registration; `Configuration` is null (the extension
declares it). Collisions (§25.5) are checked before trust on the scan's preview and again, after loading, on the real registration.

**What `Register` may do and what the host does with it.** `builder.Plugin` gives the id, the exact version and the folder (its `Section` is
empty: the engine composes the real one later, per engine). Steps go to the loader's registry after the collision checks; hooks, response
types, template sources and tool sources/instances are returned in `LoadedPlugin` and wired per engine collection by `PluginWiring` (§25.9): a
tool source is created once and its `Create(PluginContext)` is called per engine, a tool class is created per engine, a tool instance is shared.
`builder.Services` are the plugin's own service descriptors, copied into each engine collection as they are (an instance is shared; do not
register the framework's services there). **Configuration:** `ConfigurationType` / `ConfigurationModel()` (schema; `x-secret` is marked from
`[PasswordPropertyText]`/`[DataType(Password)]`), `ConfigurationDefaults(PluginContext)` and `RootSections` replace `IPluginConfiguration`, so a
plugin that has an extension ignores any `IPluginConfiguration` class it also contains.

### 25.4 Trust

Nothing is loaded before `ITrustPolicy.ApproveAsync(TrustRequest, CancellationToken)` approves, unless `plugins.json` already approved the same
content. `TrustRequest(Id, Version, Sha512, Dependencies, Assemblies, Kind) { NativeLibraries, Origin, Folder, Contributions }`:

- NuGet: `Sha512` of the locked `.nupkg`, `Dependencies` the closure with hashes, `Assemblies` every managed DLL of the closure (and every DLL of
  a `plugin/` folder, as `plugin/<relative path>`), `NativeLibraries` the `runtimes/<rid>/native` files; approval also remembers the closure hash
  (`approvedClosure`).
- Folder: `Sha512` = **tree hash** (`PluginFolder.Hash`): lines `<relative path with />\t<lowercase hex SHA-512 of the file>\n` for **every**
  file below the folder (links not followed, at most `MaxFolderFiles` = 20 000), sorted ordinally, SHA-512 of the UTF-8 text as
  `sha512-<base64>`; `Assemblies` every `*.dll` of the tree; `Dependencies` empty. Any added, removed, renamed or changed file asks again
  (`Changed`). The own assemblies are loaded from bytes checked against the tree; the folder's load context loads a private dependency only when
  it is a file of the approved tree whose bytes still have the approved hash (otherwise not loaded / `FileLoadException`).
- `Kind` (`TrustRequestKind`): `Install`, `Update` (another version), `Changed` (same version, other content). `AlwaysTrust` and `NeverTrust`
  approve everything / nothing; the designer's two-step `ApprovalTrustPolicy` is described in §22 and §25.9.
- **After approval** the load context re-checks what it reads later, for both origins. NuGet: the SHA-512 of every assembly and native library
  the cache check read is kept; a dependency is loaded from bytes with that hash and a native library is hashed through a handle that denies
  writes and loaded before it is closed; a file not in the approved set is not loaded from the context, a changed one is a `FileLoadException`
  whose `Data["plugin-problem"]` is `content-changed` (the loader turns it into the stopping problem `content-changed` while it loads). Folder:
  the same with the tree's hashes (native libraries included). **Limit**: executables a plugin starts by itself (for example a CLI shipped in a
  subfolder) are part of the tree hash at approval time, but nothing re-checks them when the plugin runs them.

### 25.5 Load, collisions, restart

- One non-collectible `IsolatedLoadContext` per plugin, named **`plugin:<nuget|folder>:<id>/<version>`** (`PluginIdentity.ContextName`;
  `PluginIdentity.Of(type)` reads it back); the host wins by `SharedAssemblySet`.
- **All or nothing**: a step tag, hook name or response type name that another owner already has (the host's registry, or another plugin of the
  loader) stops the plugin whole with `collision`, whose message names both owners (`plugin 'B' 1.0.0 (folder)`, `plugin 'A' 2.0.0 (nuget)` or
  `the host (<assembly>)`). Checked from metadata **before trust** (nothing is asked or loaded) and again after loading; then
  `PluginLoaderOptions.Accept(LoadedPlugin)` lets the host refuse it too (tool names: the loader never instantiates a tool). A refused plugin
  registers nothing and is not recorded (its assemblies stay loaded in their context: contexts are not collectible).
- `restart-required`: another version (or other content) of a loaded plugin is approved and recorded for the next start; tags owned by another
  version of the same id are not a collision. Removing a loaded plugin needs a restart. Such an update goes through the same rules as a first
  install against the **other** owners: step tags, hook names and response types of other plugins stop it before trust (`collision`), and after
  approval it is loaded into a load context of its own and offered to `Accept` (tool names) without registering anything (that context stays in
  the process); a refused update is not recorded. The step tags of an update recorded for the next start are taken too: another plugin that
  declares one is a `collision` now («recorded to load at the next start»), not at that start.
- After approval each step type is described once (`IStepRegistry.Describe`); one that throws is skipped (`type-load-failed`), the rest load.
  Contributions are resolved by metadata token in the loaded assemblies (the same bytes that were scanned). Steps go to the loader's
  `IStepRegistry`; everything else is returned in `LoadedPlugin` for the host (nothing instantiated): `Tools`, `ToolSources`, `Hooks`
  (`PluginHook(Name, Kind, Method, Description)`, `CreateDelegate()`), `ResponseTypes`, `TemplateSources`, `Configuration`.
  `PluginRegistration.AddHooks(HookRegistry, LoadedPlugin)` registers the hooks with source **`plugin:<id>`** (`LoadedPlugin.HookSource`).
- **Extension-driven plugins** (§25.3a): the lists above are filled from what `Register` registered into the capturing builder, not from the
  scan; the tag/hook/response collision check, the `Describe` of each step and `Accept` run on that real registration (a probe of an update runs
  `Register` too, in its own load context). `LoadedPlugin.Extension` carries the instance and the declaration comparison.
- States for the designer's service, from a `LoadReport`: `Plugin != null` → `loaded`; problem `not-approved` → `pending-trust`;
  `RestartRequired` → `restart-required`; any other stopping code → `error(code)`.

### 25.6 `plugins.json`

`<InstallDirectory>/plugins.json` (every write atomic, under `plugins.json.lock`, re-read before applying the change; a reload that changes
nothing writes nothing; an unreadable file is copied aside as `plugins.json.corrupt-<utc>` and reported `store-corrupt`):

```json
{ "version": 1, "plugins": [
  { "id": "Acme.Steps", "origin": "nuget", "version": "1.2.0", "requested": "[1.0,2.0)", "sha512": "sha512-…", "approvedSha512": "sha512-…",
    "approvedClosure": "<sha256 hex>", "installedAtUtc": "…", "steps": ["AcmeTag"] },
  { "id": "Example", "origin": "folder", "version": "1.0.0", "folder": "…/plugins/Example", "sha512": "sha512-<tree>",
    "approvedSha512": "sha512-<tree>", "description": "…", "installedAtUtc": "…", "steps": ["…"] } ] }
```

Locks of NuGet plugins: `<InstallDirectory>/plugin-locks/<id lower>/<version lower>/nuget.lock.json` (§16.2 format). **Migration**: when
`plugins.json` does not exist and `<LegacyStepPackagesDirectory or InstallDirectory>/steps-packages.json` (written by the former step-package
loader) does, it is converted once (origin `nuget`), its locks are copied to `plugin-locks/`, and the old file is renamed
`steps-packages.json.migrated`; `PluginLoader.StoreNotes` says so. An id is unique across origins (`duplicate-id`).

### 25.7 Public API of `AITaskAgent.NugetLoader`

- `PluginLoader(PluginLoaderOptions options, IStepRegistry registry, ITrustPolicy trust, ILogger? logger = null)`:
  `Task<LoadReport> InstallAsync(string id, string version, CancellationToken = default)` (NuGet),
  `Task<LoadReport> InstallFolderAsync(string folder, string? id = null, CancellationToken = default)`,
  `Task<IReadOnlyList<LoadReport>> LoadInstalledAsync(CancellationToken = default)`,
  `Task<RemoveResult> RemoveAsync(string id, CancellationToken = default)`,
  `static FolderInspection InspectFolder(string folder, string? id = null, int maxFiles = 20000)`,
  `LoadProblem? ContentConflict(string id, string version, string sha512)` (`package-conflict` when the entry, lock or cache has other bytes);
  `Installed: IReadOnlyList<InstalledPlugin>`, `Loaded: IReadOnlyList<LoadedPlugin>`, `StoreProblems`, `StoreNotes`, `Options`, `RegistryPath`;
  `event EventHandler<LoadReport>? PluginsChanged`; `const string NotFoundHint` (appended to `nuget-not-found` while installing).
- `PluginLoaderOptions { Sources, CacheDirectory (required), InstallDirectory (required), LegacyStepPackagesDirectory?, AllowNetwork = false,
  AllowRemote = true, SourcesOptionName?, TargetFramework = "net10.0", MaxFolderFiles = 20000, MaxExtractedEntryBytes = 256 MiB,
  MaxExtractedPackageBytes = 1 GiB, Accept? }`.
- `LoadReport { Id, Version, Origin, Folder?, Approved, Recorded, Registered: [RegisteredStep(Tag, Type, Tagged)], Skipped: [SkippedStep(Type,
  Reason, Message)], Problems: [LoadProblem(Code, Message)], Notes, Contributions?, Plugin?: LoadedPlugin, RestartRequired }`.
- `InstalledPlugin(Id, Version, Sha512, ApprovedSha512, InstalledAtUtc, Steps) { Origin, Folder?, Requested?, Description? }`;
  `RemoveResult(Id, Removed, RestartRequired, Message)`; `LoadedPlugin(Id, Version, Origin, Folder, Assemblies, Steps, Tools, ToolSources, Hooks,
  ResponseTypes, TemplateSources, Configuration) { Description, HookSource, Extension }`; `PluginExtension(Instance, TypeName, Declared,
  Registered, Missing, Extra, ToolInstances, ToolSourceInstances, TemplateSourceInstances, Services) { Matches }`;
  `PluginIdentity(Origin, Id, Version)` with `ContextName`, `Of(Type|Assembly)`, `Parse`; `PluginOrigin { Nuget, Folder }` (JSON
  `nuget`/`folder`).
- `PluginScanner.Scan(own, dependencies?, extensionType?) → PluginScanResult(Contributions, Problems)`, `PluginScanner.AssemblyVersionOf(path)`;
  `PluginContributions` (fields of §25.3, including `Extensions` and `Extension`); `PluginManifest` (including `Extension`);
  `PluginFolder.ReadManifest(folder, id?) → (PluginManifest?, Problems)`, `PluginFolder.Hash(folder, maxFiles) → PluginFolderTree(Folder, Sha512,
  Files) { HashOf(path) }`, `PluginFolder.IsNetworkPath`, `PluginFolder.SupportedContract`.
- `PluginExtensionRunner.Run(IExtension, PluginContext, IStepRegistry?, List<LoadProblem>, Action<Exception>? = null, ILogger? = null) →
  PluginExtensionRun?(Extension, Capture, Contributions)` (also used by hosts that reference a plugin assembly). Problem codes of the entry point:
  stopping `multiple-extensions`, `extension-not-found`, `invalid-extension`, `extension-failed`; warnings `info-mismatch`, `info-failed`,
  `ignored-extension`.
- `LocalNupkgRepository(string folder, NupkgLimits? limits = null, string targetFramework = "net10.0")`: `Task<NupkgAddResult> AddAsync(Stream)`,
  `AddFileAsync(path)`, `Task<IReadOnlyList<NupkgFolderItem>> AddFolderAsync(folder)`, `NupkgListing List()`, `bool Remove(id, version)`,
  `static NupkgInspection Inspect(path, limits?, tfm, displayName?)`, `static string FileNameOf(id, version)`, `Folder`.
  `NupkgInspection(Id, Version, Sha512, Size, Dependencies: [NupkgDependency(Id, Range, AvailableIn?: "local-repository" | "host")], Path)`,
  `NupkgAddResult(Package, AlreadyPresent)`, `NupkgException.Code`: `invalid_nupkg`, `package_conflict`, `too_large`, `invalid_path`.
  `NupkgLimits { MaxBytes = 100 MiB, MaxNuspecBytes = 1 MiB, MaxEntries = 20000, MaxFilesPerFolder = 200 }`.
- `NugetMaterializedPackage.PluginDirectory` (the extracted `plugin/` of a package with `plugin/plugin.json`, else null),
  `NugetResolver.PluginEntryPath(root, relative)` (where an entry below `plugin/` is extracted; null when it would leave `root`).
- `NugetOptions` (the resolver's options): `AllowNetwork` (default `true`) and `AllowRemote = true` — with `AllowNetwork`, folder sources are
  usable and `http(s)` ones only when `AllowRemote`; `AllowRemote` never makes a source usable when `AllowNetwork` is false; only remote sources
  with it off = `offline` «remote sources are off» — and the extraction caps `MaxExtractedEntryBytes = 256 MiB`, `MaxExtractedPackageBytes =
  1 GiB`, `MaxPackageEntries = 20000` (bytes really written are counted; past a cap `NugetException.Code = "too_large"`, loader
  `nuget-too-large`, nothing extracted).

### 25.8 Local repository of `.nupkg` files

Validation before anything is copied: size (streamed to a temporary file of the repository, cut past `MaxBytes`), `PK\x03\x04` signature, entry
count, exactly one `.nuspec` at the root, the nuspec decompressed with a byte cap and parsed with `DtdProcessing.Prohibit` (a DTD is
`invalid_nupkg`), id and version from `PackageArchiveReader.GetIdentity()` (never the client's file name), id checked with
`NugetRequirement.Problem`, destination `id.version.nupkg` in lower case with the normalized version and checked to be inside the folder, moved
atomically. Same id, version and bytes = `AlreadyPresent` (idempotent); other bytes = `package_conflict` (replacing a version is not supported).
Dependencies of the nearest framework group are reported with `availableIn: "local-repository"` when the repository has a satisfying version,
and `"host"` when the host supplies that package (`SharedAssemblySet.HostProvides`: never downloaded). Adding registers and loads nothing; the
loader installs from the folder as from any source (offline with `AllowRemote = false`); a dependency no source has fails with
`nuget-not-found` naming it.
### 25.9 The designer's plugin service (`WorkflowDesigner.Core.Plugins`)

One mutable `PluginService` per workspace options object. Web, CLI and frontend are written against it.

**Creation and hosting.** `PluginService.Create(WorkflowDesignerOptions options, ITrustPolicy trust, ILogger? logger = null)` attaches the
service to the options (internal `options.Plugins`, reset by `CloneFor`; a second call throws `InvalidOperationException`); `PluginService.Of(options)`
returns it or null (no service = no plugins). It seeds its own `StepRegistry` with the steps of an engine collection of those options, so a plugin tag
that the engine or the host already has is a `collision`. `services.AddPlugins(options, trust, logger?)` + `await provider.LoadPluginsAsync()` for a
fixed host; `WorkspaceHost.PluginTrust` (`Func<WorkflowDesignerOptions, ITrustPolicy>`) and `WorkspaceHost.PluginLogger` for a host that switches
workspaces (`OpenAsync` creates the service and awaits `LoadAsync` before building the container). `Attach(StepCatalog)` makes the catalog refresh
on `PluginsChanged`.

**Folders and sources.** `LoaderOptions` is a `PluginLoaderOptions { InstallDirectory = <data>/plugins, LegacyStepPackagesDirectory =
<data>/step-packages (its steps-packages.json is migrated once, §25.6), CacheDirectory = the designer's NuGet cache, Sources = [<data>/nuget-repo,
..options.NuGetSources], AllowNetwork = true, AllowRemote = true when any configured source is remote (https), Accept = the tool-name rule }`. UNC and
device paths among `options.NuGetSources` are left out (logged). The local repository is a source of the plugins only: `options.NuGetSources` (used by
the package `requires.nuget` of §16) never gets it. `Offline` = no remote source.
Folder roots (`Roots: [PluginRootDto { path, origin: explicit|workspace|install, exists, legacy }]`, in this order): `options.PluginDirectories`
(`WorkflowDesigner:PluginDirectories`, CLI `--plugins`, `WORKFLOW_DESIGNER_PLUGINS` through `PluginDirectoryConfig.Resolve`; UNC and device
paths left out), then, unless `options.AutoDiscoverPlugins = false` (default `true`), `<Workspace>/plugins`, `<Workspace>/extensions` (the legacy root,
scope `workspace`, `legacy: true`; `extension.json` is read as `plugin.json` with the warning `legacy-manifest`) and `<application directory>/plugins`
(`AppContext.BaseDirectory`, scope `install`). A root is itself a plugin when it has `plugin.json`/`extension.json`; otherwise each subfolder with a
manifest or a DLL is one.

**Operations** (problems are reported, never thrown, except cancellation):
- `Task<IReadOnlyList<LoadReport>> LoadAsync(ct)`: loads what `plugins.json` records (from folders and the cache only, never from a source), then `RescanAsync`.
- `Task<IReadOnlyList<LoadReport>> RescanAsync(ct)`: every folder of the roots that `plugins.json` does not record goes through the trust
  policy (`ApprovalTrustPolicy`/`NeverTrust`: a pending request read from metadata, nothing loaded; `AlwaysTrust`: loaded live). A folder of the legacy
  root whose id is already installed from elsewhere is skipped with the warning `legacy-duplicate` (`PluginService.LegacyDuplicateCode`).
- `Task<PluginInstallResult> InstallAsync(id, version, PluginApproval? approval = null, ct)` (NuGet) and
  `InstallFolderAsync(folder, id? = null, PluginApproval? approval = null, ct)` (approve or install a folder) → `PluginInstallResult(LoadReport
  Report, PendingTrust? Pending, bool Installed)`; `Installed` = recorded in `plugins.json`. Approval is two-step: `PluginApproval(Sha512, Closure?)`,
  `PluginTrust.ClosureOf(TrustRequest)`, `PluginTrust.CurrentApproval`, `ApprovalTrustPolicy(TimeProvider?)` (a shown request stays approvable for
  `ApprovalTrustPolicy.ShownLifetime` = 30 min). For a folder, `Sha512` is the tree hash.
- `Task<RemoveResult> RemoveAsync(id, ct)`; `Task<PluginListDto> ListAsync(ct)` / `PluginListDto Describe()`; `DescribeLoaded()`;
  `FindLoaded(id)`, `FindInstalled(id)`, `ScopeOf(folder)`; `Installed`, `Loaded`, `StoreProblems`, `Revision`, `ResponseTypeNames`;
  `event EventHandler<LoadReport> PluginsChanged`; `Attach(StepCatalog)`.
- Local repository (`Repository`: the loader's `LocalNupkgRepository` over `<data>/nuget-repo`; adding a file registers and loads nothing):
  `Task<AddNupkgResultDto> AddNupkgAsync(Stream, ct)`, `AddNupkgFileAsync(path, ct)`, `Task<IReadOnlyList<AddNupkgFolderItemDto>>
  AddNupkgFolderAsync(folder, ct)`, `NupkgRepositoryDto ListRepository()`, `bool RemoveFromRepository(id, version)`; errors are
  `NupkgException.Code` (`invalid_nupkg`, `package_conflict`, `too_large`, `invalid_path`) and `ArgumentException` for an invalid id/version.
- States (`PluginStates`): `loaded`; `pending-trust` (problem `not-approved`); `restart-required` (another version or content recorded, or
  removed while loaded: `error: { code: "removed", message: "Se quitó; desaparecerá al reiniciar." }` ("Removed; it disappears on restart"));
  `error` (the first stopping problem, or `not-loaded` for a recorded plugin this process never loaded). Warning codes (the plugin loads):
  `info-mismatch`, `info-failed`, `ignored-extension`, `legacy-manifest`, `legacy-duplicate`, `invalid-hook`, `invalid-response-type`,
  `invalid-contribution`, `type-load-failed`.

**DTOs (JSON camelCase).**
- `PluginListDto { plugins: [PluginDto], problems: [PluginProblemDto], pending: [TrustRequestDto], roots: [PluginRootDto], installDirectory,
  cacheDirectory, repositoryDirectory, sources: [string] (repository first), offline, restartRequired }`. `plugins` = the recorded ones plus
  folders found by a rescan (or installs) that are not recorded (pending or failed).
- `PluginDto { id, version, origin: nuget|folder, state, scope: explicit|workspace|install|null, folder?, sha512?, installedAtUtc?, description?,
  error?: { code, message }, loadedVersion?, steps: [{ tag, type }], tools: [name] (loaded only), hooks: [{ name, kind: hook|validator|resultValidator,
  description? }], responseTypes: [name], hasTemplates, configurationSchema? (loaded only; secret fields carry "x-secret": true),
  rootSections: [name], warnings: [{ code, message }], notes: [string], extension?: { type, declared: [ExtensionEntry], registered: [...],
  missing: [...], extra: [...] }, scriptObjects: [...] (loaded only, §18.7), scriptLibraries: [name] (the plugin's `js/` folder, loaded only) }`.
  `extension` is the plugin's `IExtension`: before approval only `type` (read from metadata; `declared`/`registered` empty, because nothing of the plugin
  has run); once loaded, what `Info()` declared, what `Register` registered and the difference (also reported as the warning `info-mismatch`).
  Absent for a plugin without an `IExtension`. The plugins view shows the entry point («Punto de entrada», "Entry point") and an «Info() y registro»
  ("Info() and registration") section (`ClientApp/src/features/plugins/PluginCard.tsx:86`, `:207`).
- `PluginProblemDto { id?, version?, code, message, folder?, step? }` (also `step-describe-failed` from the catalog: `step` = tag, `folder` =
  assembly). `TrustRequestDto { id, version, sha512, closure, dependencies: [{ id, version, sha512 }], assemblies, kind: install|update|changed,
  askedAtUtc, origin, folder?, contributions? (the loader's `PluginContributions`, §25.3), nativeLibraries? }`.
- `LoadReportDto { id, version, origin, folder?, approved, recorded, registered: [{ tag, type }], skipped: [{ type, reason, message }],
  problems: [{ code, message }], notes, restartRequired }`.
- `AddNupkgResultDto { id, version, sha512, size, alreadyPresent, dependencies: [{ id, range, availableIn? }] }`,
  `AddNupkgFolderItemDto { file, result?, error? }`, `NupkgRepositoryDto { directory, packages: [{ id, version, sha512, size, dependencies }],
  problems }`.
- Catalog: `CatalogDto { steps, plugins: [PluginDto] (loaded ones only), llm, timeouts, pluginProblems: [PluginProblemDto] }`; built-in `IExtension`s
  are not listed. `StepTypeDto.plugin: { id, version, origin }` (absent for the engine's and the host's steps). Trust: `TrustDto.plugins:
  [PluginTrustItem { id, version, origin, scope?, folder?, sha512?, steps: [stepId] }]` (Web, `PluginTrustItem.From(PluginUse)`).

**Engine wiring** (`EngineServices.Create`, every collection: catalog, validation, run, hooks, tools). After `AddAITaskAgentYaml` and before
the designer's tool set and `ConfigureEngineServices`: configuration composed by `PluginWiring.Compose` — each plugin's
`Defaults(ctx)` (keys relative to `AITaskAgent:Plugins:<id>`, or to the root for a key of one of its root sections) < the collection's
configuration (with `Plugins` of `config.json` as `AITaskAgent:Plugins:<id>`) < each plugin's `RootSections` lifted from
`AITaskAgent:Plugins:<id>:<section>` to `<section>`; a root section that `PluginConfigurationRules.Problem` rejects (`AITaskAgent`, a path) is
ignored and logged. Hooks go on the collection's `HookRegistry` with source `plugin:<id>` (a name already taken is logged and skipped). Templates:
`ChainedTemplateProvider` = the package's `prompts/` first, then each plugin's `ITemplateSource` (plugins ordered by id). JavaScript libraries of each
plugin's `js/` folder are registered as `IScriptLibrary` (§18.7). The services the plugin's extension added in `Register` are copied as descriptors into
the collection. Tools: one instance of each plugin `ITool`/`IToolSource` tool built with the collection's composed configuration, registered before the
tool set so a step resolves the plugin's instance. Response types: `PluginSchemaSet` read by `WorkflowCompiler.LoadSchemasAsync` (a name the package
already has is an error), and `ResponseTypeNames` valid in `PreCheck`/`HookChecks`. After `ConfigureEngineServices`: the plugins' step types (a tag the
collection already has keeps its type). `PluginParts.From(LoadedPlugin)` reads the real registration of the plugin's extension (`LoadedPlugin.Extension`):
tool classes (created per engine), tool instances, `IToolSource` instances (their `Create(PluginContext)` per engine), template-source instances, hooks,
response types, the services the extension added, and its configuration through `ExtensionConfiguration` (an `IPluginConfiguration` over the extension's
`ConfigurationModel()`, `ConfigurationDefaults`, `RootSections`). A plugin without an extension is wired from its discovered types.

**Qualified tool names.** Framework: `ToolAlias(Name, Tool)` (`AITaskAgent.LLM.Tools.Abstractions`) is a service that gives a tool another lookup key;
`YamlLlmStep.ResolveTools` adds every `ToolAlias` after the `ITool` services and the `ITools` registry, so a bare name always has priority. Designer:
`PluginWiring` registers `Plugin:<id>:<name>` next to each plugin tool instance; `EngineToolSet.Register` registers `FileTools:<name>`,
`Mcp:<server>:<name>` and `Host:<name>` for every tool, **including the ones `Deduplicate` dropped** (`EngineToolSet.Shadowed`). `EngineToolSet.Names`
(what `CheckToolNames` compares against) holds the winners' bare names plus the qualified name of every tool; `Ambiguous` is keyed by bare name, so a
qualified name is never `tool_ambiguous`. `ToolInfoDto.qualifiedName` is always filled and the shadowed tools are extra listing entries named by their
qualified name.

**Tools.** The tool listing (`Engine/EngineTools.cs`) puts, in order, the plugins' tools (source `Plugin:<id>`) and the host's `ITool` services (`Host`),
then FileTools, then MCP; the first name wins. A plugin tool with the name of a FileTools tool wins with an informative problem only (not an error).
A plugin tool with the name of a tool of an MCP server of the package is listed as the plugin's, the listing carries a problem, and
`EngineToolSet.Ambiguous` makes a step whose `tools:` names it a validation error with code **`tool_ambiguous`** (the run refuses as for any validation
error). The qualified names above always resolve. Between two plugins with the same tool name, the later one is refused whole by `Accept`
(`collision`, naming both).

**Static plugins.** `services.AddPlugin(Assembly assembly, string id, string? folder = null)` (namespace `WorkflowDesigner.Core.Plugins`,
`PluginServiceCollectionExtensions`): for hosts and tests that reference a plugin project (`ConfigureEngineServices`); reflection over that
assembly only with the scanner's rules (steps strictly: a tag of another type throws), then the same wiring. An assembly with exactly one public concrete
`IExtension` is driven by it (`PluginExtensionRunner`, no loader, no trust); several is an error. Its tools are listed as `Plugin:<id>`; its steps have no
`StepTypeDto.plugin` and it is not in `CatalogDto.plugins`. Static plugins do not publish secret fields (see «Plugin secrets» in §25.12).

**Packages.** `manifest.requires.plugins: [PluginRequirement { id, origin?, min?, sha? }]`; reading a manifest turns the older `requires.extensions:
[{ name, min?, sha256? }]` into plugin entries (`name` → `id`, `min` kept, `sha256` dropped; an entry `plugins` already has wins) and never writes
`extensions` again. `PluginRequirements.Derive(document, catalog, existing)` / `Of(manifest)` / `Check(document, map, catalog, requirements)`
(codes `plugin_missing`, `plugin_version`, `step_unknown`; a different `sha` is a warning) / `AtLeast`; `PackageStore.DeclarePlugins(session,
requires)`. `PluginUse.Find(document, catalog)` → `PluginUse(Id, Version, Origin, Folder?, Sha512?, Scope?, StepIds)`. Trust hash:
`PluginRequirements.TrustFragment(uses, config)` = `|plugin:` + JSON of `[{ Id, Origin, Sha512, Config }]` sorted by id, `Config` = SHA-256 of the
package's `Plugins.<id>` section with secret values left out (the fields the loaded plugin's schema marks `x-secret`, plus any `enc:`/`********` value);
empty without plugins, so the hash of a package that uses none is unchanged.

**Configuration migration.** `config.json` `Extensions.<Name>` → `Plugins.<id>` in memory (`PluginConfigMigration.Migrate`, an entry
`Plugins` already has wins) when `ConfigStore` reads the file and when it saves (so the next save writes `Plugins`), when a library or another
package's configuration is applied, in `ConfigSections.Describe` and in the trust fragment. `EnvironmentSections.Plugins` and
`EnvironmentSections.LegacyExtensions` (`"Extensions"`) are reserved names (never an LLM provider). `ConfigSections`: ids `plugins:<id>` (label
«Plugin <id>»); the merge conflict kind is `plugin`. At run time the engine only has `AITaskAgent:Plugins:<id>`.

**Options.** `PluginDirectories`, `AutoDiscoverPlugins`, internal `Plugins`; `MaxPluginUploadBytes` (default 100 MiB) is the cap of a `.nupkg` for the
local repository. `NugetUserConfig.Validate` refuses UNC (`\\server\share`) and device (`\\?\`, `\\.\`) paths for sources and the cache folder.

### 25.10 Web routes of the plugins (`WorkflowDesignerWeb`)

Everything under `/api`, camelCase JSON; the mutating routes go through the same `CrossSiteGuard` as every other POST/DELETE (`Sec-Fetch-Site: cross-site` → 403
before anything runs). `/api/packages/...` (the workflow zips) is separate.

| Route | Request | Answers |
|---|---|---|
| `GET /api/plugins` | | 200 `PluginListDto` (§25.9). |
| `POST /api/plugins` | `{ id, version }` (NuGet) **or** `{ folder, id? }` (folder plugin); the second step adds `approvedSha512` (+ optional `approvedClosure`) | 202 `PluginInstallResponse { installed:false, restartRequired:false, report: LoadReportDto, pending: TrustRequestDto }` (nothing loaded or recorded); 200 `{ installed:true, restartRequired, report }`; 400 `invalid_plugin`; 409 `trust_stale`; 422 `plugin_install_failed` or `folder_not_allowed`. |
| `DELETE /api/plugins/{id}` | | 200 `{ id, removed:true, restartRequired, message }`; 404 `plugin_not_found`; 400 `invalid_plugin`. |
| `POST /api/plugins/rescan` | none | 200 `{ reports: [LoadReportDto], list: PluginListDto }`: one report per folder of the roots that `plugins.json` does not record (they stay `pending-trust`; nothing is loaded). |
| `POST /api/plugins/files` | the raw `.nupkg` as the body (`Content-Type: application/octet-stream`, `application/zip` or `application/x-zip-compressed`) | 201 `AddNupkgResultDto` (also when `alreadyPresent`: the same bytes are idempotent); 400 `invalid_nupkg`; 409 `package_conflict`; 413; 415. |
| `GET /api/plugins/repo` | | 200 `NupkgRepositoryDto { directory, packages:[{ id, version, sha512, size, dependencies }], problems:[{ code, message }] }`. |
| `DELETE /api/plugins/repo/{id}/{version}` | | 200 `{ id, version, removed:true }`; 404 `repo_package_not_found`; 400 `invalid_plugin`. |
| `GET /api/plugins/{id}/prompts` | | 200 `[name]`: the prompts of a **loaded** plugin, sorted (empty when it has none); 404 `plugin_not_found` when it is not loaded; 400 `invalid_plugin`. Read-only. |
| `GET /api/plugins/{id}/prompts/{name}` | | 200 `{ text }` (the raw file, not rendered); 404 when the plugin or the prompt does not exist; 400 for an invalid name. There is no `PUT`/`DELETE`/`POST` route for plugin prompts. |

**Plugin prompts.** `ITemplateProvider` cannot enumerate, so the designer reads the plugin's `templates/` folder (`<LoadedPlugin.Folder>/templates/*.md`) by
convention, only for a plugin that has a template source (`PluginPrompts.List/Read`, same name rules and containment as the package's prompts:
`WorkspaceStore.ValidateName` + `ResolvePath`; a file that is a link is not read). A source that keeps its templates elsewhere is not listed (it still
renders); a static plugin (`services.AddPlugin`) is not «loaded» for this purpose. The frontend lists them in the Prompts tab under «De plugins»
("From plugins", `ClientApp/src/features/environment/PluginPromptsSection.tsx:46`), grouped by plugin; a package prompt with the same name shadows the
plugin's because the package's `prompts/` come first in the chain. They open read-only and are offered in the SystemPrompt picker of the profile form.

**Install and approval (`POST /api/plugins`).** `id` must match `^[A-Za-z0-9][A-Za-z0-9_.-]{0,127}$`, `version` must pass `NugetRequirement.Problem` (a version
or range, never floating), `approvedSha512` must be `sha512-<base64>` and `approvedClosure` `sha256-<hex>` (and needs `approvedSha512`); a `folder` request
must not carry `version`. First call: 202 with `pending` and nothing loaded. Second call with the `sha512` (and `closure`) the user saw: 200 and the plugin
is live (steps in `GET /api/catalog`, no restart) unless another version or other content was already loaded (`restartRequired: true`). Another hash, or a
request this backend did not show (expired after 30 min, backend restarted): 409 `trust_stale` with the current `pending` and `report`. What the loader
cannot install (not found in any source, hash mismatch, a collision with the engine or with another plugin, an own assembly that is not a .NET
assembly…): 422 `plugin_install_failed` with the first problem's message and `report`. **`folder` must be a plugin root or inside one** (`roots` of
`GET /api/plugins`); anything else (another path, a UNC or device path) is 422 `folder_not_allowed` and nothing is read. The command line installs
arbitrary paths (`plugin install --folder`).

**Files (`POST /api/plugins/files`).** The body is streamed to a temporary file of the local repository `<data>/nuget-repo` with a cap of
`WorkflowDesigner:MaxPluginUploadBytes` (default 100 MiB; bytes really read, not the declared length): a `Content-Length` over the cap is a 413 before
reading, and a chunked body that passes the cap is also a 413. Content types: only the three above; multipart, JSON or anything else is 415. Before
copying (`LocalNupkgRepository`): zip signature, at most 20 000 entries (`NupkgLimits.MaxEntries`), exactly one `.nuspec` at the root, the nuspec
decompressed with a byte cap and parsed with DTDs prohibited, id and version read with `PackageArchiveReader.GetIdentity()` (never the client's file
name), destination `id.version.nupkg` in lower case with the normalized version, moved without overwriting. All of those are 400 `invalid_nupkg`
(a nuspec that is a decompression bomb too: only «over the cap» is 413). Same id and version with the same bytes: 201 with `alreadyPresent: true`;
other bytes: 409 `package_conflict` (a version cannot be replaced; delete it first). Also 409 `package_conflict` (the file is not kept) when the
installed plugin, its lock or the NuGet cache have that id and version with other bytes, because an install would load that copy, not the upload
(`PluginLoader.ContentConflict`). `dependencies` are those of the framework group nearest to `net10.0`; `availableIn` is `"local-repository"` when the
repository has a satisfying version, `"host"` when the host already provides that assembly (`SharedAssemblySet.HostProvides`), and absent otherwise
(`AITaskAgent.NugetLoader/LocalNupkgRepository.cs:409-415`). **Uploading registers, records and loads nothing**: the plugin appears in
`GET /api/plugins/repo` and the install is the two-step `POST /api/plugins` (`{ id, version }`), which reads the repository as a source (so it works with
no remote source). The frontend uploads a folder as one request per file.

**Error bodies.** `{ "error": message, "code": code, ...extra }` as everywhere (`ApiError`): `invalid_plugin` (+ `problems: [string]` on `POST`), `trust_stale` (+ `pending`,
`report`), `plugin_install_failed` (+ `report`), `folder_not_allowed`, `plugin_not_found`, `repo_package_not_found`, and from the nupkg validation `invalid_nupkg`,
`package_conflict`, `too_large` (a 413 raised inside the repository when the stream passes the cap without a declared length; the early 413 of the web layer has
no `code`).

**Configuration of the web layer.** `WorkflowDesigner:PluginDirectories`, `WorkflowDesigner:AutoDiscoverPlugins`, `WorkflowDesigner:MaxPluginUploadBytes`
(`WebLimits.MaxPluginUploadBytes` for the early rejection and `WorkflowDesignerOptions.MaxPluginUploadBytes` for the repository, read from the same key).
`WorkspaceHost.PluginTrust` is an `ApprovalTrustPolicy`; `PackageTrust` uses `PluginUse`/`PluginRequirements.TrustFragment` and `TrustDto.plugins`.

### 25.11 The `plugin` group of the CLI (`WorkflowDesigner.Cli`)

`--plugins <dir>` (repeatable) adds plugin roots on `validate`, `run`, `resume`, `list-steps`, `package info` and the `plugin` actions that read the roots.
`--json` as in the rest of the CLI. Every action that opens the host (all but `verify`, and `info` of a folder or a `.nupkg`) takes `--data <dir>` and
`--workspace <dir>` (data folder: `--data`, else `<workspace>/data`, else `%LOCALAPPDATA%/WorkflowDesigner/data` or `~/.local/share/WorkflowDesigner/data`;
the local repository is `<data>/nuget-repo` and the recorded plugins `<data>/plugins`). Unknown actions and options are usage errors (exit 2).

| Command | What it does | Exit |
|---|---|---|
| `plugin list [--plugins …] [--nuget-cache …]` | Loads what is recorded (never from a source), looks at the roots (nothing is approved), prints plugins, roots, repository, sources, problems and pending requests with the command that approves each; `--json` = `PluginListDto`. | 0; 1 when a recorded plugin cannot load (a folder never approved is not a failure). |
| `plugin info <id \| folder \| file.nupkg>` | Folder: manifest, tree hash, entry point, contributions (read from metadata). `.nupkg`: id, version, sha512, size, dependencies. Id: the plugin as listed (entry point and `Info: N declared, M registered, K different`, steps, tools, hooks, response types, templates, settings, warnings). | 0; 1 when a folder or package is not loadable; 2 for an argument that is neither an existing path nor a known plugin. |
| `plugin install <id> [--version v] [--trust] [--nuget-source …] [--nuget-cache …]` | NuGet. Without `--version`, the highest version of the id in the local repository. | 0 installed; **7** without `--trust` (shows the request, loads and records nothing); 1 failed (`install failed (code)` on stderr); 2 usage (floating version, bad id, no version known). |
| `plugin install --file <x.nupkg> [--trust]` | Id and version from the nuspec; the file is copied to the local repository first (with or without `--trust`, so an exit 7 still leaves it there), then as above. `--trust` approves only a request whose `sha512` is the file's. | as above; 1 when what would be installed resolves to other content; 2 for a file that is not a package or conflicts with the repository (`invalid_nupkg`, `package_conflict`, `too_large`). |
| `plugin install --folder <dir> [--id id] [--trust]` | Approves and records a folder plugin (any existing path; the tree is hashed and used in place). | as above. |
| `plugin trust <id \| folder>` | The approval itself, without `--trust`: prints what it approved (hashes). An id is looked up among the folder plugins of the roots. Only that folder is approved. | 0 (also when it is already approved and loaded); 2 when no folder matches. |
| `plugin remove <id>` | The next command stops loading it. | 0; 1 when it is not installed; 2 for an invalid id. |
| `plugin rescan [--plugins …]` | Lists only the folders of the roots that were never approved (`--json`: `{ roots, found, reports, pending, problems }`). | 0; 1 when a found folder is in error. |
| `plugin verify <folder \| file.nupkg>` | The author's check; problems on stderr. | 0 valid; 1 not valid; 2 path does not exist. |
| `plugin repo add <file \| folder>` | Validates and copies; installs nothing. A folder is imported file by file (at most 200 `.nupkg` files, `NupkgLimits.MaxFilesPerFolder`). | 0; 1 when a file of a folder was refused; 2 for a single file refused or a folder over the limit. |
| `plugin repo list` | Packages with their dependencies, marking those not in the repository. | 0; 1 if there are files that are not valid packages. |
| `plugin repo remove <id> --version v` | Removes one file; the installed plugin is not touched. | 0; 1 when it is not there; 2 for an invalid id or version. |

`--trust` approves exactly the plugin being installed (`InstallTrust`, armed only while that install runs; the load of what is already installed, which
happens first, is never approved by it). The read-only commands (`list`, `info`, `rescan`, `verify`, `repo list`, and the loading done by `validate`, `run`,
`list-steps`, `package info`) load with `NeverTrust` and record nothing. `run` and `validate` announce on stderr each plugin a package uses; a recorded plugin
that does not load (changed content, cache not matching its lock, collision) is a `warning: plugin not loaded (code)` with the approving command. Exit codes:
0 success, 1 failure, 2 usage, 7 = needs approval (`ExitCodes.ApprovalRequired`). `package info --json` has
`plugins { used: [{ id, version, folder, sha512, origin, steps }], requires: [{ id, min, sha, status, installed }] }`; `list-steps --json` has
`plugin { id, version, origin }` per step.

### 25.12 Writing a plugin, and files from the extension era

**Plugin author.** A plugin is driven by one public concrete class that implements `IExtension` (§25.3a), shipped in an assembly named by `plugin.json`;
its `Register` adds what the plugin brings. A plugin without one still loads by type discovery (§25.3), but then the only way to register a tool with
constructor arguments is an `IToolSource` found by scan.

| `IExtension.Register` / `Info()` | What it does |
|---|---|
| `builder.AddStep<T>("Tag")`, `builder.AddStepsFromAssembly(asm)` | the steps; an explicit tag, else `[StepTag]`, else `Type.FullName` (`AddStepsFromAssembly` only takes the tagged ones) |
| `builder.AddTool<T>()` / `AddTool(ITool)` / `AddToolSource(IToolSource)` / `AddToolsFromAssembly(asm)` (extension methods of `AITaskAgent.Extensions.Llm`) | the tools: a class (one instance per engine), an instance (shared), or a source you build (with its constructor arguments) whose `Create(PluginContext)` runs per engine; listed as `Plugin:<id>`, with the qualified name `Plugin:<id>:<name>` |
| `builder.AddHook(name, kind, method)`, `AddHooksFromAssembly(asm)`, `AddResponseTypesFromAssembly(asm)` | `public static` methods marked `[Hook(Name = "…")]`, `[Validator]`, `[ResultValidator]`, and `[ResponseType]` classes (namespace `AITaskAgent.Core.Hooks`, assembly `AITaskAgent.Abstractions`); hooks get the source `plugin:<id>` |
| `builder.AddTemplates(ITemplateSource)` | the templates; the package's `prompts/` win, then the plugins' sources (ordered by plugin id) |
| `builder.AddAllFromAssembly(asm)` | all of the above by scan of one assembly; then `Info()` can return `AssemblyDiscovery.Describe(asm)` (or `ExtensionDiscovery.Describe(asm)` from Abstractions) |
| `ConfigurationType`, `ConfigurationModel()`, `ConfigurationDefaults(PluginContext)`, `RootSections` | schema, defaults, root sections and `x-secret` marking of the plugin's settings; the engine composes the configuration and reads the user's values under `AITaskAgent:Plugins:<id>`; the plugin's folder is `PluginContext.Folder` (or `builder.Plugin?.Folder` inside `Register`) |
| `Info()` | what you declare you will register (by discovery or by hand); compared with the real registration after loading (`info-mismatch`, a warning) |
| `plugin.json` | `{ id, version?, description?, contract: 1, assemblies?, extension? }` (`extension` only to choose among several `IExtension` classes); ship the dependencies in the folder (`dotnet publish`): a folder plugin has no `nuget` section |

A plugin that has no `IExtension` can still provide its configuration with an `IPluginConfiguration` class; a plugin with an extension ignores it.
Check the result with `workflow-designer plugin verify <folder|file.nupkg>` and `plugin info <folder>`; both read metadata only. Example:
`Samples/ExamplePlugin` (`ExampleExtension`, `plugin.json` with `id: Example`, setting `Plugins.Example.Suffix` read by `UppercaseStep` at
`AITaskAgent:Plugins:Example:Suffix`).

**Plugin secrets.** The fields a loaded plugin's schema marks `x-secret` (format `password`: `[PasswordPropertyText]` or `[DataType(DataType.Password)]` on
its options class, or `x-secret` in a hand-written schema) are encrypted in `config.json` like API keys (`enc:v1:`, or `enc:v2:` with the master password
unlocked), masked (`********`) when read, decrypted for the engine, and replaced by `${WD_<ID>_<KEY>}` in an export without keys (`PluginSecretFields`).
A field name alone (`ApiKey`, `Token`…) does not make a field secret: the plugin author must declare it. An `enc:` value or a `********` under `Plugins` is
treated as a secret even when its plugin is not loaded; any other value of a plugin that is not loaded is left as it is. Paths follow nested `properties`
only (not arrays, maps or `$ref`). A plugin without a schema has no secret fields.

**Files from the extension era** (read for compatibility, written in the new form):
- Folders in `<workspace>/extensions/<Name>` are still found (legacy root, warning `legacy-manifest` when they carry `extension.json`, whose
  `extensionType` key is read as `extension`) and show as **pending trust**: nothing is loaded until they are approved in «Plugins instalados»
  ("Installed plugins", `ClientApp/src/app/AppHeader.tsx:18`) or with `plugin trust <folder>`. Moving them to `<workspace>/plugins/` removes the warning.
- Approving is needed once per folder and again after any change of any file of it (tree hash).
- Workflow zips read `requires.extensions` as `requires.plugins` and `Extensions.<Name>` of `config.json` as `Plugins.<id>`; both are written in the new form
  on the next save.
- The install records of `<data>/step-packages/steps-packages.json` are migrated once into `plugins.json` (§25.6).

### Deviations of plugins phase 1

- **`load-failed` from the scan stops the plugin before trust**: an own assembly that is not a readable .NET assembly is reported and nothing
  is asked.
- **Tool-name collisions are decided by the host**, through `PluginLoaderOptions.Accept`: a tool's name is an instance property and the loader
  instantiates nothing.
- **`RegisteredStep.Tagged`** (whether `[StepTag]` was declared) stays in the loader's report; the designer's `LoadReportDto` does not carry it.
- **Folder plugins have no `nuget` section**: the folder ships its dependencies.
- **NuGet locks live in `<install dir>/plugin-locks/<id>/<version>/nuget.lock.json`**, beside `plugins.json`.
- **`invalid-contribution`, `invalid-hook`, `invalid-response-type` are warnings** (the item is ignored, the plugin loads); `collision`,
  `multiple-configurations`, `load-failed`, `invalid-plugin` stop it.

### Deviations of plugins phase 2

- **The local repository goes first in the source list** (`[<data>/nuget-repo, ..NuGetSources]`): with the same id and version in a feed, the uploaded
  file wins. The repository folder is created by the first upload.
- **Every folder needs approval**, also one in an explicit root.
- **Template chain order is by plugin id**, not by the order of `requires.plugins` (the engine collection does not know the manifest).
- **`CatalogDto.plugins` lists the loaded plugins only**; pending and failed ones are in `GET /api/plugins` (`PluginListDto`). Built-in
  `IExtension`s (LLM, Script, C#) are not in the catalog.
- **Static plugins (`AddPlugin`) are registered inside `ConfigureEngineServices`**, after the designer's tool set: a FileTools tool of the
  same name wins there in a run.

### Deviations of plugins phase 3

- **`POST /api/plugins/rescan` answers `{ reports, list }`; `POST /api/plugins/files` answers 201 also for `alreadyPresent`.**
- **Web: a folder can only be approved from inside a plugin root** (422 `folder_not_allowed`). The folders the UI can show
  (`pending[].folder`, `plugins[].folder`) are always in a root, and accepting an arbitrary path from a request would let any script that gets past
  the loopback binding and `Sec-Fetch-Site` point the backend at a folder of its choosing. The CLI installs any path.
- **Web: only the size cap is a 413.** A nuspec that is a decompression bomb is within the cap on the wire and is refused once read: 400 `invalid_nupkg`
  (the nuspec has its own byte cap; the zip is never extracted).
- **Plugin vs FileTools is not `tool_ambiguous`**: the plugin's tool wins the listing and the run and the tool list carries an informative problem.
  Plugin vs an MCP server of the package stays `tool_ambiguous` (`Deduplicate`, `internal`). Consequence: a step that names `view_file` in a package with
  FileTools enabled and a plugin that offers `view_file` runs the plugin's copy without any validation error (`FileTools:view_file` names the other one).
- **CLI: `plugin install <id>` without `--version`** takes the highest version of that id in the local repository (usage error when there is none): the
  loader does not accept a floating «latest». `plugin trust` approves without `--trust` (the command is the consent). `plugin install --folder`/`trust`
  accept any existing path (the CLI is the user's own process).

### Deviations of plugins phase 4 (frontend)

- **One view, one state**: `features/plugins` (`PluginsView`, `PluginCard`, `PluginTrustDialog`, `PluginLoadResult`, `AddPluginButton`/`AddPluginDialog`,
  `RepositoryList`, `WhereInstalled`, `usePluginFlow`) and `state/plugins.tsx` (`PluginsProvider`, `usePlugins`, `useInstalledSummary`). Route `#/installed` and
  the header button «Plugins instalados» ("Installed plugins"; it carries a count and ⚠ when a plugin is in error, pending or needs a restart, or a registry
  problem belongs to no plugin).
- **API client** (`api/client.ts`): `getPlugins`, `listPluginPrompts`, `getPluginPrompt`, `installPlugin` (202 → `pending`, 409 `trust_stale` → `stale`,
  422 `plugin_install_failed` → `failed`, anything else throws), `removePlugin`, `rescanPlugins` (the `{ reports, list }` answer is ignored; the list is
  requested again), `addPluginFile` (raw `application/octet-stream` body, one file per request), `getPluginRepository`, `removeFromPluginRepository`.
- **Catalog in the UI**: `CatalogDto.plugins`/`pluginProblems` and `StepTypeDto.plugin`; the inspector header and the palette show a «Plugin» badge (id as
  tooltip). Library section ids `plugins:<id>`, conflict kind `plugin`; `TrustDto.plugins`.
- **Where the UI is stricter than the server**: a folder of more than 200 `.nupkg` files uploads none (all-or-nothing, so no dependency is left loose); a
  pending plugin never shows its `not-approved` marker as an error; installing from Settings closes it and hands the request to the view through
  `shared/pluginInstall.ts` (the view owns the trust flow). `features/plugins/index.ts` exports only `AddPluginButton`; `App` lazy-loads `PluginsView` by its
  module path so the view stays in its own chunk.
- **Secrets**: `SchemaTree` masks defaults and flags `x-secret` / `format: password` fields; the view edits no plugin configuration.
- **`?mock=1`** starts the SPA against the in-browser simulator (`api/mock.ts`, plugin demo state in `api/mockPlugins.ts`).
- When a `.nupkg` was uploaded, the UI compares its `sha512` with the one of the trust request before offering trust (`usePluginFlow`'s `expectedSha512`).
  «Añadir plugin…» ("Add plugin…") shows «Ya instalado» ("Already installed") instead of an install action for a NuGet plugin already loaded at that version
  (`ClientApp/src/features/plugins/AddPluginDialog.tsx:177`).

### Deviations of plugins phase 5

- **A hook name that is already registered is logged and skipped** when a plugin's hooks are wired (`PluginWiring.cs:266-271`).

### Deviations of plugins phase 6 (load and trust checks)

- **Updates go through the collision rules**: an update of a loaded plugin (another version, or other content; NuGet and folder) is checked against the
  other owners' step tags, hook names and response types before trust, loaded aside after approval and offered to `Accept` (tool names), and only then
  recorded (§25.5). The step tags of an update recorded for the next start count as taken. Each approved update keeps one more load context until the restart.
- **A `.nupkg` with the id and version of something the loader would reuse is refused**: `PluginLoader.ContentConflict(id, version, sha512)` names the
  installed entry, the lock or the cached `.nupkg` of that id and version with another hash; `PluginService.AddNupkgAsync`/`AddNupkgFileAsync`/
  `AddNupkgFolderAsync` turn it into `package_conflict` (Web 409, CLI exit 2) and remove the file they added.
- **Checks after approval** (§25.4): `IsolatedLoadContext.Named(…)` with the approved files and the tree check cover `Load` of NuGet dependencies and
  `LoadUnmanagedDll` (both origins); `content-changed` is reported in `Exception.Data[IsolatedLoadContext.ProblemKey]` and as a stopping problem while
  loading. Executables a plugin starts are outside these checks (limit in §25.4).
- **The cache check has extraction caps**: only entries that are extracted are decompressed, each and all together within
  `PluginLoaderOptions.MaxExtractedEntryBytes` / `MaxExtractedPackageBytes` (default 256 MiB / 1 GiB, also passed to the resolver), counting bytes really read;
  past them the problem is `nuget-too-large`.
- `LocalNupkgRepository` caches the identity of each file by path, size and write time to compute dependency availability; a listing inspects again.
- UNC and device paths are left out of the NuGet sources by `NugetSourceConfig.Resolve` and by `PluginService.Create` (logged).
- `NugetMaterializedPackage.Description` is read from the nuspec of the direct package and fills `PluginDto.description` of NuGet plugins.
- The web backend logs each tool-listing problem once per process (`Api/ToolProblemLog.cs`); `/tools` and `pluginProblems` still carry all of them.

### Deviations of the plugin folder inside a `.nupkg`

- **A plugin can ship as one `.nupkg` with a folder inside** (§25.2): `plugin/plugin.json` turns the package's `plugin/` tree into a folder plugin's folder
  (extracted with its relative paths, so `templates/`, `js/` or a private executable exist under `PluginContext.Folder`) with the same manifest rules,
  while the nuspec's `dependencies` remain NuGet dependencies resolved, hashed (trust request and lock) and loaded as before
  (`AITaskAgent.NugetLoader/NugetResolver.cs:509`, `:751-752`). Without `plugin/plugin.json`, a NuGet plugin's own assemblies are the DLLs of `lib/<tfm>`.
- **Upload dialog and errors**: dependencies missing from the local repository are downloaded from the configured sources at install (with no source:
  upload them or configure one); `nuget-not-found` while installing ends with `PluginLoader.NotFoundHint`.

### Deviations of the IExtension-driven plugins

- **One class drives a plugin**: a plugin is driven by one class that implements `IExtension` and registers everything it needs; `IExtension.Info()`
  declares what it will register. The attributes `[StepTag]`, `[Hook]`, `[Validator]`, `[ResultValidator]`, `[ResponseType]`, the qualified tool names and
  the plugin prompts view apply as well (§25.3a).
- **Nothing of the plugin runs before approval**: the trust dialog shows the metadata scan and the entry point found by metadata; `Info()` and
  `Register` run after approval. `Info()` is not trusted: the loader compares it with the real registration (`info-mismatch`, a warning naming the items)
  and the real registration is what the designer uses. Several `IExtension` classes = stopping `multiple-extensions` from metadata before trust, unless
  `plugin.json` names one with `"extension": "Full.Type.Name"` (manifest `contract` stays 1); none = type discovery. `IExtension.Info()` has a default
  (empty); the discovery helpers are `ExtensionDiscovery` (Abstractions) and `AssemblyDiscovery` (Extensions.Llm).
- **`IPluginConfiguration` is the fallback.** The extension declares its configuration with `ConfigurationType`/`ConfigurationModel()` plus the default
  members `ConfigurationDefaults(PluginContext)` and `RootSections`; the designer reads them through `ExtensionConfiguration`, an `IPluginConfiguration`
  over the extension. A plugin with an extension ignores any `IPluginConfiguration` class it also has.
- **Framework types.** `ExtensionInfo` is one list of `ExtensionEntry(kind, name, type, description)` with `ExtensionKinds`; the comparison key is the name
  for step, hook, validator, response type and root section and the class for the rest (a tool created by a tool source is not compared, only the
  source). The builder members in Abstractions take types and objects (`AddToolType(Type)`, `AddToolInstance(object)`, `AddToolSourceInstance(object)`,
  `AddTemplateSourceInstance(object)`) because Abstractions knows neither `ITool` nor `ITemplateSource`; the typed forms are extension methods in
  `AITaskAgent.Extensions.Llm` (`AddTool<T>`, `AddTool(ITool)`, `AddToolSource`, `AddTemplates`, `AddToolsFromAssembly`, `AddTemplatesFromAssembly`,
  `AddAllFromAssembly`); the default bodies of the Abstractions members throw `NotSupportedException`, so third-party builders still compile. The
  framework's service-collection builder (`AddExtension`) wires hooks into the collection's `HookRegistry` (source `di`), tools and tool sources under their
  `ITool`/`IToolSource` interface, templates as `ITemplateSource`, response types as `RegisteredResponseType` singletons. `ExtensionCapture` (the builder
  that registers nowhere) and `PluginExtensionRunner.Run` are public: the loader and `services.AddPlugin(assembly, id)` share them. Loader codes: stopping
  `extension-not-found`, `invalid-extension`, `extension-failed`; warnings `info-failed`, `ignored-extension`. The pre-trust collision check uses the scan's
  preview; the real registration is checked again after loading (all or nothing).
- **A version cannot be replaced in the local repository** (`package_conflict`): if a previous upload has the same id and version, delete it from the
  repository first or bump the version.

### Deviations and backend of the code editor

- **Framework (`AITaskAgent.Extensions.CSharp`, `Compilation/CSharpCompletion.cs`).** `public sealed record CSharpCompletionRequest(string Text,
  int Caret, string? StepId = null)`, `public sealed record CSharpCompletionItem(string Label, string Kind, string? Detail = null, int Boost = 0)`, `public sealed record
  CSharpCompletionList(int From, int To, IReadOnlyList<CSharpCompletionItem> Items)` (with `static Empty(int caret)`), and on `CSharpUnitCompiler` (`partial`)
  `public const int MaxCompletionItems = 300` and `public Task<CSharpCompletionList> CompleteAsync(CSharpUnitSources context, CSharpCompletionRequest request,
  CancellationToken ct = default)`. The completion builds its compilation the same way as compiling does (references, usings, schema classes, shared file,
  generated `Steps` wrapper), so what the editor binds against and what is emitted cannot drift. Completion never emits, loads or touches the disk cache. It uses
  the `SemanticModel` only (no `Microsoft.CodeAnalysis.Features`/`Workspaces`): after a dot (`x.`, `x?.`, `Ns.`) the left side is resolved (namespace or type → its
  members, static ones for a type; a value → instance members including reduced extension methods); otherwise the symbols in scope filtered by the typed prefix
  (case-insensitive), and with nothing typed only locals, parameters and members of the containing type. Constructors, operators, accessors and unspeakable names
  are dropped; overloads are grouped. `UnitReferences.FromFiles` caches a `MetadataReference` per file path, size and write time.
- **Designer Core.** `PackageUnits` creates the compiler (host references, the package's locked NuGet packages, `SharedAssemblySet.HostWins`; a plain compiler
  without packages) and exposes `CompleteAsync(package?, request)`, used by the public `CodeCompletion` (`Engine/CodeCompletion.cs`: `CompleteCSharpAsync`,
  `Snippets()`, `CodeSnippetDto`). When a package's NuGet packages cannot be materialized, completion falls back to the host references instead of failing.
- **Parameter headers: `Engine/HookDocs.cs`.** The comment block a C# hook method starts with (`HookDocs.CSharpHeader`) lists only the structure of `args`: one
  line per member with its type and access (`solo lectura` / `lectura/escritura` / `método`, i.e. read-only / read-write / method), built by reflection.
  Short meanings per member (`HookDocs.Meanings`, `CSharpMeaning`) are shown in the completion popup, and the detailed explanation of each slot is the Markdown
  help. These texts are in Spanish because they are shown to the user. `HookSlotDto.header` carries the C# header (`HookStubs.Describe` fills it; a `jsHeader`
  property carries the JavaScript one), and `GET /api/code/snippets` returns the validator and result-validator skeletons built with the same header. `HookStubs`
  names the parameter of a delegate slot `args` instead of the BCL's `arg`/`obj`.
- **Web.** `Api/CodeEndpoints.cs` (`MapCodeEndpoints`, so the cross-site guard and `ApiPipeline` apply): `POST /api/code/complete` and
  `GET /api/code/snippets` as described in `core-api.md` («Code editor»). The completion timeout is configurable
  (`WorkflowDesigner:CodeCompletionTimeoutMilliseconds`, default 5000); at most 2 completions run at once and a slot is released when the work really ends,
  not when the request gives up on it; a zero `boost` is left out of the JSON.
