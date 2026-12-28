# WorkflowDesignerWeb

Web backend of the visual designer for YAML v2 workflows (minimal APIs, `Microsoft.NET.Sdk.Web`) and host of the SPA
(`ClientApp/`, React + Vite). All the logic lives in `Samples/WorkflowDesigner.Core`; the endpoints only translate HTTP.
This README is the reference for the HTTP API. Each workflow is a `.zip` package with its own configuration; the package
layout and the command-line tools are described in [`Samples/WorkflowDesigner.Cli/README.md`](../WorkflowDesigner.Cli/README.md).

## Ports

| What | Address |
|---|---|
| Backend (API and published SPA) | `http://127.0.0.1:5190` (loopback only) |
| Vite in development | `http://localhost:5174`, with `/api` proxied to the backend |

## Development

```powershell
# Terminal 1: backend
dotnet restore Samples/WorkflowDesignerWeb --ignore-failed-sources -p:WarningsNotAsErrors=NU1801
dotnet run --no-restore --project Samples/WorkflowDesignerWeb

# Terminal 2: frontend
cd Samples/WorkflowDesignerWeb/ClientApp
npm ci
npm run dev        # http://localhost:5174
```

`dotnet build` and the tests never compile the SPA: `wwwroot/` may not exist and the API works the same.

### Which workspace opens

The backend no longer points at a folder of the repository in development. The workspace is the first of: the explicit option `WorkflowDesigner:Workspace`
(`--WorkflowDesigner:Workspace "<absolute path>"`, environment variable or an appsettings you write; relative = against the content root), the `lastWorkspace` of your user
settings (`%LOCALAPPDATA%\WorkflowDesigner\settings.json`, `~/.local/share/WorkflowDesigner/settings.json` elsewhere) and `%USERPROFILE%\WorkflowDesigner\workspaces\default`
(`~/WorkflowDesigner/workspaces/default`), which is created and seeded with the examples (no keys) the first time. Your keys stay outside the repository.

Change workspace from the application: the **Workspace** control in the header opens the «Abrir workspace» (Open workspace) dialog (type an absolute path, pick a recent one, or «Crear aquí» (Create here) for a new or empty folder; a
warning stays on while the workspace is inside a git repository). It needs no run in progress and asks before discarding unsaved changes; the unlocked master password is kept.
To open the story-writing sample (`advanced-story`), open or copy the folder `Samples/WorkflowDesignerWeb/workspace`
(see `workspace/README.md`: its zips are examples **without keys**; do not save keys of your own there). It needs `GOOGLE_API_KEY` and `OPENROUTER_API_KEY`
(`GROQ_API_KEY` only for the fallback).

## Publish

```powershell
dotnet publish Samples/WorkflowDesignerWeb -c Release -o out
```

Publishing runs `npm ci` and `npm run build` in `ClientApp/` (requires Node) and copies `wwwroot/` to the output. With
`-p:SkipClientApp=true` this is skipped (for example, with an already built `wwwroot/`), and with `-p:BuildClientApp=true` the
normal build also builds the SPA. The ScriptStep worker (`AITaskAgent.Extensions.Script.Worker.*` and ClearScript) reaches
the output on its own through the Core reference.

## Configuration (`appsettings.json`, section `WorkflowDesigner`)

| Key | Default | What it does |
|---|---|---|
| `Workspace` | empty = the last workspace opened, else `%USERPROFILE%\WorkflowDesigner\workspaces\default` | Explicit workspace folder: `workflows/<name>.zip` and `library/` (relative = against the content root). It wins over the remembered one and is not remembered. If it does not exist or has no files, a sample is seeded |
| `DataDirectory` | empty = `<Workspace>/data` | Run data: sessions, suspended runs, working copies and each package's relative `Storage` (`packages/<id>/`, with its `trust.json`). Relative = against the content root. Applies to the workspace of start-up only |
| `SettingsFile` | empty = `%LOCALAPPDATA%\WorkflowDesigner\settings.json` | User settings file (`lastWorkspace`, `recent`). Tests always set it to a temporary file |
| `DefaultWorkspace` | empty = `%USERPROFILE%\WorkflowDesigner\workspaces\default` | Where the default workspace lives. Tests always set it to a temporary folder |
| `MaxConcurrentRuns` | 1 | Simultaneous runs; one more is 409 |
| `MaxRetainedRuns` | 20 | Finished runs that are remembered |
| `MaxEventsPerRun` | 20000 | Cap on the event log of each run |
| `RunTimeoutSeconds` | 0 (the framework's) | Timeout for a complete run |
| `MaxBodyKilobytes` | 2048 | Maximum size of a request body (413) |
| `SseKeepAliveSeconds` | 15 | SSE keep-alive comment |

`Urls` (`http://127.0.0.1:5190`) and `AllowedHosts` (`localhost;127.0.0.1;[::1]`) are the usual ones; a URL that is not
loopback aborts startup. Equivalent environment variables: `WorkflowDesigner__Workspace`, etc.

The sample workspace seeded into an empty folder (`Hosting/SampleWorkspace.cs`) contains three packages in
`workflows/`: `hello-script.zip` (two ScriptSteps, needs no LLM), `greet-llm.zip` (an LlmStep with the `greeting` schema
and the `greeter` prompt; this one does need `OPENAI_API_KEY`) and `ask-and-continue.zip` (a `SuspendStep`, no LLM), plus
`library/configs/default.zip` with the configuration they share (provider and `default` profile with `${OPENAI_API_KEY}`,
`Storage` in files with relative directories `contexts` and `conversations`, and FileTools in the working directory).
The workflows are linear, without `dependsOn`: the order is that of the YAML.

`POST /api/packages/{id}/validate` returns `{ ok, errors, warnings }`. `dependsOn` is optional and inherited: if the document
has any, `warnings` carries one warning per step (`{ message, stepId }`) because it may reorder the execution relative to
the written order (`A, B(dependsOn A), C` runs as `A, C, B`). Warnings do not change `ok` or `errors`.

## API

Everything is under `/api`, camelCase JSON; errors are `{ "error": "message" }`, with `errors` in the 422 responses and a `code` where the client
must tell cases apart (packages, library, secrets, plugins: the codes are listed with each route below).

| Status | When |
|---|---|
| 400 | Invalid name (`..`, separators, reserved names), unreadable body or missing required field |
| 403 | Request from another site (`Sec-Fetch-Site`) that changes state; untrusted package (`code: untrusted_package`) |
| 404 | Package, schema, prompt, library item (`library_item_not_found`) or run not found; package not open (`package_not_open`); unknown `/api` route |
| 409 | Run limit; repeated package name or id; repeated library name (`library_name_conflict`); saving with the zip changed outside (`code: conflict`); closing with changes; resuming a suspended run whose context was lost or is already being resumed; discarding a run in progress |
| 410 | Path of the previous flat workspace: `{ code: "gone", replacement }` |
| 413 / 415 | Body too large (zip: 20 MiB) / body that is not JSON (zip in the import) |
| 422 | Zip that breaks RN-01..05 (`code` and `entry`), unreadable YAML, invalid configuration or schema |
| 422 (encrypted) | `wrong_master_key` (the password does not open the package), `secret_tampered`, `secret_undecryptable`; templates: `invalid_template`, `invalid_parameters`, `invalid_selection` |
| 423 | Package opened read-only because another process has it (`code: read_only`); keys locked (`code: secrets_locked`) |

`POST` and `PUT` with a body require `Content-Type: application/json` (except `POST /packages/import`, which carries the zip with
`application/zip`); `POST /runs/{id}/cancel` has no body.
`GET /runs/{id}/events` is SSE (`event: run`, `id:` = `seq`); it resumes with `?after=<seq>` or `Last-Event-ID`
(`after` wins) and the server closes the connection when the run ends (also after `run.suspended`).

Packages (those of an open package require its edit session, which is a working copy in
`<data>/work/`):

| Route | Effect |
|---|---|
| `GET /packages` · `POST /packages` | List `{ id, name, file, updatedAt, description, hasSecrets, open, readOnly?, problems[] }` · create `{ name, description?, fromConfig? }` → 201 (`fromConfig`: name of a library configuration; 404 `library_item_not_found`) |
| `POST /packages/import?name=` | Body = zip (limit 20 MiB, `CrossSiteGuard`) → 201; RN-01..05 → 422, RN-04 limits → 413; writes nothing if it fails |
| `GET /packages/{id}` | Summary + edit session (`editId`, `readOnly`, `dirty`, `trust`) if open + `trust` |
| `POST /packages/{id}/open` | `{ recovery?: ask\|recover\|discard }` → `{ editId, readOnly, lockedBy?, recovered?, dirty, trust }`; with an orphaned unsaved copy and `ask`, `{ recoverable: true }` and it does not open |
| `POST /packages/{id}/save` · `save-as` · `close` · `rename` | `{ force? }` → `{ changed, package, warnings[] }` (409 `conflict`; `warnings`: keys that could not be re-encrypted to `enc:v2`) · `{ name }` → 201 with a new `id` · `{ discard? }` → 204 (409 `has_changes`) · `{ name }` → 200 |
| `DELETE /packages/{id}` | 204; the package's sessions become orphaned (`orphaned`) |
| `POST /packages/new-id` | `{ name }` (file name) → new id for a zip with a duplicate id (`duplicate-id`) |
| `GET /packages/{id}/export?secrets=keep\|strip&style=variables\|empty&format=zip\|json` | The saved zip (download). `strip` removes all keys (`${WD_<SERVER>_<KEY>}` or empty) and lists the variables in the `X-Required-Variables` header (or in the body with `format=json`: `{ fileName, contentBase64, requiredVariables, blanked }`); does not need a password |
| `GET\|PUT /packages/{id}/workflow` · `GET …/yaml` | `{ document, layout, yaml }` / `{ document, layout? }` → `{ yaml }` · `workflow.yaml` (download) |
| `GET\|PUT /packages/{id}/config` | The configuration with masked keys (formerly `/environment`). `PUT` responds 204, or 200 `{ warnings[], changed, savedToPackage }` if there are warnings (`savedToPackage`: the `config.json` entry was also written into the zip); 423 `secrets_locked` if a new key has to be encrypted without a password; 422 `wrong_master_key` |
| `GET /packages/{id}/template-origins` | Inserted templates (`manifest.templates`) with `status`: `unchanged` \| `changed` \| `missing` |
| `GET\|PUT\|DELETE /packages/{id}/schemas/{n}` · `…/prompts/{n}` | As before, inside the package; `GET …/schemas` and `…/prompts` list |
| `POST /packages/{id}/providers/{name}/models` | Models the provider reports, asked to the provider's LLM service (`ILlmService.ListModelsAsync`: OpenAI-compatible `GET {BaseUrl}/models`, OpenRouter with context window and prices, Gemini `models.list`, a fixed list for `claude-code`; `azure-openai` does not list) with the package's **saved** key (never returned or logged): `{ models: [{ name, displayName?, contextWindow?, inputPricePerMillion?, outputPricePerMillion?, cachedInputPricePerMillion? }], source: api\|cache\|builtin }`. 423 `secrets_locked`, 403 untrusted, 404 provider, 422 `models_not_supported` / `models_no_key` / `models_bad_config`, 502 `models_unauthorized` / `models_unreachable` / `models_failed`. Cached for a minute |
| `POST /packages/{id}/validate` · `GET /packages/{id}/tools` | `{ document }` → `{ ok, errors, warnings }` · tools with the package's configuration (403 if not trusted) |
| `GET\|POST /packages/{id}/trust` | What would start, open or run (MCP commands, URLs, folders, `exec` commands) and the confirmation `{ hash?, document? }` |
| `POST /runs` | `{ package, source?: working\|saved, document?, input, context? }`; `workflow` no longer exists |
| `POST /sessions` · `GET /sessions?package=` | `{ package, title? }` · filter by package id |
| `GET /secrets/status` · `POST /secrets/unlock` · `POST /secrets/lock` | `{ unlocked, source: environment\|configuration\|session\|null, hasEncryptedSecrets, firstTime }` · `{ password }` → status (422 `wrong_master_key`) · forgets the password |
| `/library/*` | Library of configurations and templates (table below) |
| `GET /workspace` | The open workspace: `{ path, name, isDefault, isSample, source, gitRepository?, dataDirectory, defaultPath, recent: [{ path, name, exists, current }] }` |
| `POST /workspace/open` | `{ path, create?, discard? }` → the same body. 400 `invalid_path` / `nested_workspace` / `not_a_workspace` / `not_empty`; 409 `runs_active`, 409 `unsaved_changes` (`packages: [{ id, name }]`; repeat with `discard`) |
| `POST /workspace/migrate` | `{ dryRun? }` (default `true`) → migration report of the flat workspace (of the open workspace) |

Library (`{kind}` = `configs` or `templates`):

| Route | Effect |
|---|---|
| `GET /library/{kind}` · `DELETE /library/{kind}/{n}` | List of `LibraryItemSummary` · 204 / 404 |
| `POST /library/{kind}/{n}/rename` | `{ name }` → 200 summary (409 if the name exists) |
| `POST /library/{kind}/import?name=` · `GET /library/{kind}/{n}/export` | Zip as body (20 MiB, same checks as a package) → 201 · download (for `configs`, also `?secrets=strip`) |
| `GET\|PUT /library/configs/{n}` | Masked configuration · save from the editor (204, or 200 `{ warnings, changed }`) |
| `POST /library/configs` | `{ name, fromPackage, secrets?: keep\|strip, style?, description?, overwrite? }` → 201 |
| `GET /library/configs/{n}/sections` · `GET /library/configs/from-package/{id}/sections` | The sections of a library configuration · of the saved `config.json` of another package, with their counts |
| `POST /library/configs/{n}/apply` | `{ package, mode?: replace\|merge, sections? }` → `{ mode, conflicts[], reenter[], warnings[] }`; leaves the package unsaved and untrusted if it brings MCP |
| `POST /library/configs/from-package` | `{ package, fromPackage, mode?: merge\|replace, sections? }` → the same result as `apply`, taking the saved `config.json` of another package as the source |
| `GET /library/templates/{n}` | `{ manifest, template, layout?, parameters?, requires, schemas[], prompts[], sha256, warnings[] }` |
| `POST /library/templates/suggest` | `{ package, stepIds[], document? }` → candidates for a parameter of “Save as template” |
| `POST /library/templates` | `{ name, description?, fromPackage, stepIds[], parameters[{ key, name, description? }], document?, overwrite? }` → 201 |
| `PUT /library/templates/{n}` | Full `TemplateContent` (replaces everything) → 200 summary |
| `POST /library/templates/{n}/instantiate` | `{ package, params?, prefix?, existingIds?, x?, y? }` → `{ steps[], stepIds[], layout, resources, warnings[] }`; writes schemas and prompts into the working copy |

The routes from before the packages (`/workflows` except `to-yaml` and `from-yaml`, `/environment`, `/schemas*`,
`/prompts*`, `/tools`) respond 410 with the new route. `GET /catalog` also carries `llm.serviceTypes` (the `ServiceType` values the engine registers, each as `{ name, listsModels, allowsCustomModel, schema }`, the schema being what the service says about its provider properties through `ILlmService.Describe()`) and `timeouts` (the defaults above). Failures carry `errorType` (`Timeout`, `WorkflowTimeout`, `Cancelled`, `LlmHttp401`, `Validation`, `Exception:<Type>`...): `data.errorType` of `step.completed`, `step.timeout` and `run.failed`, and `errorType` of `GET /runs/{id}` and of a failed session turn. `/catalog`, `/runs/*` and `/sessions/*` remain.

**Portable encryption.** The master password comes from `WorkflowDesigner:MasterKey` (unattended services only: the environment variable `WORKFLOW_DESIGNER_KEY` is better), or from `POST /secrets/unlock`; it lives only in the process's memory and does not appear in responses or logs. `WorkflowDesigner:RequireMasterKeyForNewSecrets` (default `true`) makes saving a new key without a password a 423 `secrets_locked`; with `false` it is encrypted as `enc:v1` with a warning.

**Trust.** A package that brings MCP servers or FileTools folders (`AdditionalAllowedDirectories`
or `RootDirectory`) only runs, lists tools or validates a workflow with `tools` after `POST /packages/{id}/trust`: until then
those routes give 403 `untrusted_package` with what has to be confirmed. The confirmation stores a hash of those
sections in `<data>/packages/<id>/trust.json`; edits made from the designer (`PUT …/config`) keep the trust of a package that is already trusted, and a configuration changed outside the designer (or an imported package) asks for it again.
A package that asks for none of the items listed in this section (MCP servers, folders, a root, commands, C# code, NuGet packages, plugin steps, host functions) asks for nothing.

**Commands (`ExecStep`).** A workflow with an `ExecStep` (nested ones and those inserted from templates included) also needs the trust to
**run** (403 `untrusted_package` before the first run; **validating does not need it**). `trust` gains `exec`: for each command the executable, its arguments
(`dynamic: true` when they carry `{{`), the working directory (`workingDirectoryDynamic`), the **names** of its environment variables (never the values, nor
`stdin`) and `inheritsAllEnvironment`. The hash covers all that, so a changed command asks again and a changed env value does not. A run judges the `document` it
carries (the editor's, saved or not), and `POST …/trust` takes `{ hash?, document? }` for the same reason. `PUT …/workflow` keeps the trust of a package that was
already trusted, like `PUT …/config`. As defense in depth, the run's engine denies every `ExecStep` unless this host marked the run as trusted
(`RunRequest.ExecTrusted`, not settable from JSON) and confines `workingDirectory` to the package's `FileTools` folders (by default the backend's working directory).
It is not a sandbox: the command runs with the backend's user.

Suspension, tools and extended environment:

| Route | Effect |
|---|---|
| `GET /packages/{id}/tools` | Active tools with the package's configuration: FileTools and those of each MCP server (`source`: `FileTools` or `Mcp:<name>`) |
| `POST /runs` with `context` | `{ metadata?, conversationId? }`: initial metadata (`{{context.x}}`) and conversation to continue |
| `GET /runs/suspended` | Suspended runs (persisted in `<data>/runs/suspended/` with a snapshot of the package), with `resumable` |
| `POST /runs/{id}/resume` | `{ response }` → 202 `{ runId }` new; 404 if there is no suspended run, 409 if its context was lost |
| `DELETE /runs/suspended/{id}` | 204; deletes the record and the context. 404 / 409 (in progress) |
| `POST /runs/{id}/cancel` | On a suspended run, discards it (like `DELETE`) |

`GET/PUT /packages/{id}/config` include `Storage`, `FileTools`, `Mcp` and `Timeouts` (whole seconds: `DefaultWorkflowTimeout`, `DefaultStepTimeout`, `DefaultToolTimeout` and `Steps: { <tag>: seconds }`; defaults 30 min, 5 min, no limit and none); the values of `Mcp[].Headers` and
`Mcp[].EnvironmentVariables` are secrets, like the `ApiKey`s (encrypted on disk, `********` in the API). FileTools
can read and **write** to its root (by default, the backend's working directory) and to the added folders;
an MCP `Stdio` server is a process that the backend starts with its user, without that confinement.

Multi-turn sessions. Each turn is a new run with the session's
conversation (`conversationId` against `Storage.Conversation`) and its memory (the keys that the scripts
store with `context.set`) as initial metadata; the server completes the turn even if nobody follows the SSE. The
history goes to `<data>/sessions/<id>.json`. A session belongs to a package (`packageId`) and its turns run the
**saved** zip; if the package is deleted, the session becomes `orphaned` and does not accept turns.

| Route | Effect |
|---|---|
| `GET /sessions?package=` | Summaries `{ id, workflow, packageId, orphaned?, title, turns, updatedAt }`, most recent first (`workflow` = the package's visible name) |
| `POST /sessions` | `{ package, title? }` → 201 with the session (`conversationId` = `sess-<id>`); 404 if the package does not exist |
| `GET /sessions/{id}` | The session: `memory`, `items` (turns with `status`, `input`, `output`, `error`, tokens, cost, `suspension`, `resumedFrom`) |
| `DELETE /sessions/{id}?conversation=true\|false` | 204; with `true` it also deletes its conversation from the current store. 409 if a turn is in progress |
| `POST /sessions/{id}/turns` | `{ input }` → 202 `{ n, runId }`; 409 if there is a turn in progress or an unresolved suspended one, or the run limit is reached |

`POST /runs/{runId}/resume` and `DELETE /runs/suspended/{runId}` on the run of a turn update it (new `runId` and
`resumedFrom`; discarding = `cancelled`). Default caps: memory of 256 KiB (`MaxSessionMemoryBytes` of the Core) and
stored `input`/`output` of 32,000 characters (`MaxTurnValueChars`, trimmed with `inputTruncated`/`outputTruncated`).

## Security

Loopback only, `AllowedHosts`, mandatory JSON, cross-site guard, CSP in `index.html`, body limit, and the
package/schema/prompt names are validated by the Core; package ids in the URL are accepted only as 32 hexadecimal digits,
and each entry of an imported zip is checked one by one (nothing leaves the workspace and data folders). The import of a zip has its own
limit (20 MiB) and RN-01..05 checks; running someone else's package requires trusting its MCP servers and folders first.

### API keys

In the package's configuration, `ApiKey` accepts a `${VARIABLE}` reference (stored as is) or the key itself, which is
stored **encrypted** in the package's `config.json` as `enc:v1:<base64>`: DPAPI of the Windows user running the backend;
on Linux/macOS, AES-256-GCM with a random master key in `~/.config/WorkflowDesigner/secret.key` (permissions
`0600`). The API never returns the key or its encryption: `GET /api/packages/{id}/config` shows `********`, and sending `********`
back in the `PUT` keeps the stored key. Decryption happens only in memory, when validating or running; the key does not
appear in events, errors or logs. A plain-text key typed by hand into the file is used and encrypted on the next
save from the designer.

Portable encryption (`enc:v2:`): with the master password unlocked (`/secrets/unlock`), new keys are stored as
`enc:v2:` (AES-256-GCM, key derived from the password with PBKDF2) and travel with the package; `enc:v1:` values are moved to v2 when the
package is saved. Without a password a new key cannot be saved (423) nor can a workflow with LLM steps that uses `enc:v2`
keys run (423 `secrets_locked`); one without LLM does run. “Export without keys” replaces them with `${WD_…}`.

Limitations of user encryption (`enc:v1:`, only for what is already saved or with `RequireMasterKeyForNewSecrets=false`): the encryption belongs to the OS user. A package copied to another machine or another user does not decrypt:
validating or running a workflow with LLM steps gives an error that names the provider and asks to re-enter the key (
workflows without LLM are not affected). To re-enter it, type the key again in the panel (or put `${VARIABLE}`)
and save. Renaming a provider with a masked key gives 422: the key is associated with the name, so it must be typed again.
It does not protect against another process of the same OS user, which can decrypt it. A workspace inside a repository
(for example `Samples/WorkflowDesignerWeb/workspace`) would leave a key of your own encrypted in a versioned zip: keep your workspace outside it (the default one is), use `${VARIABLE}`
there, and heed the warning the Workspace dialog shows inside a git repository.

## Tests

```powershell
dotnet test Samples/WorkflowDesignerWeb.Tests --no-restore
```

`WebApplicationFactory` with a temporary workspace per class; no test calls an LLM or starts an MCP server.
With a `-p:OutDir` outside the repository, `DevelopmentWorkspaceTests` fails (it looks for `AITaskAgent.slnx` walking up from the
DLL): use a `bin/agent-out/` folder inside the test project itself.

**JavaScript (`ScriptStep`).** A package can carry libraries (`scripts/<name>.js`, a step lists them in `uses` and loads them with `require`) and ask the host for functions (`manifest.requires.hostFunctions`, `config.get`, `file.readText`, `file.exists`; a step lists the ones it calls in `allow`). Libraries are sandboxed JavaScript and need no trust; a package that **asks** for host functions needs trust, and only a trusted run is granted what it asks **and** the host allows (`WorkflowDesigner:ScriptFileRoots` for the file functions, default none; `Script.Config` of `config.json` for `config.get`). `TrustDto.scripts` lists the libraries (code, hash) and each request with `granted`. Routes: `GET /api/script/catalog`, `GET /api/packages/{id}/scripts`, `PUT`/`DELETE /api/packages/{id}/scripts/{name}` (`{ "text" }`, empty deletes; 400 `invalid_script_name`) and `PUT /api/packages/{id}/script-host` (`{ "hostFunctions" }`; 400 `unknown_host_function`). Script diagnostics (`script_syntax`, `script_library_unknown`, …) come with `POST …/validate`; a library's carry `file: "scripts/<name>.js"`.

**C# (`CSharpStep`).** A package with C# (a `CSharpStep` or `csharp/shared.cs`) needs trust to run, like one with commands: `TrustDto.csharp` lists each step's code and the shared file with line count and SHA-256, and the hash covers them. Compiling for `POST …/validate` executes nothing and needs no trust. Routes: `GET`/`PUT /api/packages/{id}/csharp/shared` (`{ "text" }`, empty deletes) and `GET /api/packages/{id}/hooks` (engine hooks plus the unit's, with `diagnostics` and `responseTypes`). Errors of a step body carry `line` (YAML), `column`, `codeLine`; those of the shared file carry `file: "csharp/shared.cs"`.

**Plugins** (framework side: [Plugins](../../docs/extensibility/plugins.md)). A plugin is a NuGet package or a folder (`plugin.json` + DLLs, a `dotnet publish` output) that brings steps, tools, hooks, templates or settings; it replaces the former «extensions» and «step packages». Folders: `WorkflowDesigner:PluginDirectories` (a list; relative paths resolve against the content root), the variable `WORKFLOW_DESIGNER_PLUGINS` (`;`-separated), `<Workspace>/plugins`, `<Workspace>/extensions` (legacy: `extension.json` is read as `plugin.json`) and `<install dir>/plugins` (these three unless `WorkflowDesigner:AutoDiscoverPlugins` is `false`). **A folder found there is listed and never loaded before the user approves it** (two steps: `POST /api/plugins` answers 202 with the tree hash and what it would contribute; the same call with `approvedSha512` answers 200 and loads it live). Routes: `GET /api/plugins` (plugins with state `loaded`, `pending-trust`, `error` or `restart-required`, problems, pending requests, roots, repository and sources), `POST /api/plugins` (`{ id, version }` for NuGet or `{ folder }` for a folder inside a root; optional `approvedSha512`/`approvedClosure`; 202, 200, 400 `invalid_plugin`, 409 `trust_stale`, 422 `plugin_install_failed` or `folder_not_allowed`), `DELETE /api/plugins/{id}` (200, 404 `plugin_not_found`; takes effect at the next start), `POST /api/plugins/rescan`. The `.nupkg` files the user adds live in `<data>/nuget-repo`, always a NuGet source (of the plugins only): `POST /api/plugins/files` takes the raw file as the body (`application/octet-stream` or `application/zip`; multipart is a 415), streams it to a temporary file with a cap (`WorkflowDesigner:MaxPluginUploadBytes`, 100 MiB), validates it before copying (zip signature, a single `.nuspec` at the root, id and version read from it) and answers 201 with `{ id, version, sha512, size, alreadyPresent, dependencies }`: **it registers and loads nothing**, installing is the two-step flow above; 400 `invalid_nupkg`, 409 `package_conflict`, 413. `GET /api/plugins/repo` lists the repository and `DELETE /api/plugins/repo/{id}/{version}` removes one file (404 `repo_package_not_found`). `GET /api/catalog` carries the loaded `plugins` and `pluginProblems`, and each step its `plugin { id, version, origin }`. A package that uses a plugin's step is `required` for trust: `TrustDto.plugins` shows id, version, origin, folder, hash and the steps that use it, and the trust hash covers the plugin's hash and its settings section. Saving a workflow records the plugins it uses in `manifest.requires.plugins`; a package whose plugin is not installed fails validation with `plugin_missing` naming it. Plugin code runs in the backend's process with its permissions and its secrets in memory: **loading it executes it**, so the plugin folders are a trust boundary.

**NuGet packages per package.** A package declares NuGet packages in `manifest.requires.nuget` (`[{ "id", "version" }]`, a version or a range, no floating versions) and `nuget.lock.json` pins the exact versions with the SHA-512 of each `.nupkg`. The C# unit compiles and loads against them. Routes: `GET`/`PUT /api/packages/{id}/nuget` (declarations, lock, `status`: `none`, `notRestored`, `stale`, `ready`; `400 invalid_nuget_requirement`), `POST /api/packages/{id}/nuget/restore` (`{ "force": true }` resolves again; needs trust, `403 untrusted_package`; `502 nuget_restore_failed` names the package) and the application's NuGet settings: `GET`/`PUT /api/nuget/sources` (sources with their origin, editable ones in the user's `settings.json`, cache folder; `400 invalid_nuget_settings` with every problem), `POST /api/nuget/sources/test` (probe a folder or an `https` feed) and `GET /api/nuget/cache` (size); the «Ajustes» (Settings) button of the header edits them and a save applies to the running backend. The trust dialog (`TrustDto.nuget`) lists the packages with their hashes, and the trust hash covers them. Sources: `WorkflowDesigner:NuGetSources` (folders or URLs), `WORKFLOW_DESIGNER_NUGET_SOURCES` and `nuget.sources` (or the older `nugetSources`) in the user's `settings.json`; the cache folder is `WorkflowDesigner:NuGetCacheDirectory`, then `nuget.cacheDirectory`, then `<data>/nuget`; none means offline (only the private cache `<data>/nuget`). Validating never fetches; restoring is the only call that resolves ranges; a trusted run fetches a missing locked package by its pinned hash.
