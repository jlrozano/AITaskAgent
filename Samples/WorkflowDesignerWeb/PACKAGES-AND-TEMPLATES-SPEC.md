# Specification: execution packages, portable encryption, library and step templates

Status: specification to build (2026-10-18). It replaces what `docs/designer/architecture.md` §2 and §10.1
say about the workspace and `environment.json`, and leaves `REUSABLE-FLOWS-ANALYSIS.md` obsolete except as an inventory of
risks. Claims about the current code carry `file:line` (paths relative to `Samples/` unless stated otherwise); what is inferred is marked «(inferred)» and what has not been verified «(not verified)». Entry point for resuming:
`RETOMAR.md` in this same folder.

## 1. Goal

The designer today stores a flat workspace: `workflows/*.yaml`, a single `environment.json` and shared `schemas/` and `prompts/`
(`WorkflowDesigner.Core/Workspace/WorkspaceStore.cs:58-71`), and the LLM, storage, FileTools and MCP configuration is one for all workflows (`EnvironmentStore.cs:244` always writes `workspace.EnvironmentPath`). Keys are encrypted with the user's DPAPI (`Workspace/SecretProtection.cs:28-29`, prefix `enc:v1:` at `:185`), so a workflow cannot be moved to another machine with its keys. This specification turns each workflow into a self-contained **execution package** `.zip` with its own configuration, changes encryption to a portable one based on a master password,
and adds a workspace **library** with reusable configurations and **step templates** that are inserted by copy. The framework (`AITaskAgent.*`) does not change.

## 2. Closed decisions (user, 2026-10-18; not reopened)

| # | Decision |
|---|---|
| D1 | The configuration (providers, roles, `Storage`, `FileTools`, `Mcp`) belongs to the **workflow** (execution package), not to the environment. |
| D2 | The package is **a single `.zip`** «Excel-style»: it is opened, edited and saved as `.zip`, with no visible working folder and no parallel format. Execution data lives outside the zip. |
| D3 | **AES-256-GCM** encryption with a key derived from a **master password** that does not travel in the zip; format `enc:v2:`; migration of `enc:v1:`; export without keys. |
| D4 | **Library** at workspace level with configurations and step templates, reused **always by copy**. |
| D5 | Reusable groups are **copied templates**: inserting copies the steps; the resulting YAML is normal steps; if the template changes, what was copied does not change. No `FlowStep`, no flow registry, no changes to the framework. |
| D6 | What is already built is not redone: it is adapted (§9). |

Design decisions taken by this specification (the author's recommendation, pending only objections): a working copy on disk per edit session (§4.3), identity by the manifest `id` (§4.5), salt per configuration embedded in each value (§5.2), library items as zips read by the same reader (§6.1), `${{ params.x }}` substitution only at insertion (§7.3).

## 3. Glossary

- **Package:** a `<name>.zip` file with a workflow and everything it needs to run, except the plain-text keys and the execution data.
- **Working copy:** a temporary folder where the backend extracts an open package to edit it; the user never sees it.
- **Execution data:** sessions, suspended runs, saved contexts and conversations; they live in the data folder (`<workspace>/data/` in the backend, `--data` in the CLI).
- **Library:** `<workspace>/library/`, with `configs/<name>.zip` and `templates/<name>.zip`.
- **Template:** a list of steps with optional parameters that is copied into a package; its origin is noted in the manifest without a link.

## 4. Execution package

### 4.1 Contents

```
advanced-story.zip
  manifest.json          # obligatorio
  workflow.yaml          # obligatorio: YAML v2 (name + steps), el mismo que hoy
  layout.json            # opcional: el WorkflowLayout de hoy (version, positions, viewport, collapsed)
  config.json            # obligatorio: lo que hoy es environment.json, con secretos enc:v2 o ${VAR}; incluye la sección Timeouts (segundos; arquitectura §13.2)
  schemas/<nombre>.json  # los JSON Schema que referencia el workflow
  prompts/<nombre>.md    # las plantillas de prompt que referencia el workflow
  README.md              # opcional, texto libre
```

`manifest.json`:

```json
{
  "format": "workflow-designer/package",
  "formatVersion": 1,
  "kind": "workflow",
  "id": "5f0c2a7e9b1d4c3e8a6f1b2c3d4e5f60",
  "name": "advanced-story",
  "description": "Máquina de cuentos (sample AdvancedLlmPipeline)",
  "createdAt": "2026-10-18T10:00:00Z",
  "updatedAt": "2026-10-18T12:30:00Z",
  "generator": "WorkflowDesigner 1.0",
  "templates": [
    { "template": "ConCuentoActual", "sha256": "9c1e…", "insertedAt": "2026-10-18T12:00:00Z", "stepIds": ["reviewContext_2", "reviewer_2"] }
  ]
}
```

`config.json` keeps exactly the PascalCase shape of `environment.json` (`docs/designer/core-api.md` §5 and §7) plus a
`Secrets` section with the password verifier (§5.3). Full example (keys trimmed):

```json
{
  "Secrets": { "Verifier": "enc:v2:Qm9kZWdh…" },
  "Providers": {
    "GoogleBase": { "ServiceType": "gemini", "BaseUrl": "https://generativelanguage.googleapis.com/v1beta/openai/",
                    "ApiKey": "enc:v2:Qm9kZWdh….600000.k3J9…", "Models": [ { "Name": "gemini-2.5-flash" } ] },
    "OpenRouterBase": { "ServiceType": "openrouter", "BaseUrl": "https://openrouter.ai/api/v1", "ApiKey": "${OPENROUTER_API_KEY}" }
  },
  "FallbackProviders": [ "OpenRouterBase" ],
  "Roles": { "Writers": { "Provider": "GoogleBase", "Model": "gemini-2.5-flash" } },
  "DefaultRole": "Writers",
  "Storage": { "Context": { "Type": "file", "Directory": "contexts" }, "Conversation": { "Type": "file", "Directory": "conversations" } },
  "FileTools": { "Enabled": true, "RootDirectory": "", "AdditionalAllowedDirectories": [ "${HOME}/workflow-designer-files" ] },
  "Mcp": []
}
```

The semantics of each section do not change except one: a relative `Storage.*.Directory` resolves against
`<data>/packages/<id>/`, not against the workspace (today `Engine/EngineSettings.cs:46-64` does it against
`workspace.Root`, and in the CLI that root would be the temporary extraction folder, which is deleted). An empty `FileTools.RootDirectory`
still means the process working directory (`EngineSettings.cs:76`), never the extraction folder.

### 4.2 Container rules (RN)

| Id | Rule | Acceptance criterion |
|---|---|---|
| RN-01 | Only the entries of §4.1 are accepted. Schema and prompt names follow the `WorkspaceStore` rule (`[A-Za-z0-9._-]+`, ≤ 100, no `..`, no trailing dot, no Windows device names: `WorkspaceStore.cs:104-133`). | A zip with `scripts/x.js`, `schemas/sub/a.json`, `prompts/CON.md` or `../x` is rejected whole with 422 and the entry name; nothing is written to disk. |
| RN-02 | Zip-slip: no entry is extracted with `ExtractToDirectory`; each name is validated and resolved with the `ResolvePath` check (`WorkspaceStore.cs:136-149`). Absolute paths, `\`, `:` (drive or ADS), entries with Unix symbolic-link attributes and encrypted entries of the zip itself are rejected. | Test with `../../evil`, `C:/x`, `/etc/x`, `a\b`, `prompts/a.md:ads` and a symlink: all rejected. |
| RN-03 | Duplicates: two entries whose names match case-insensitively are rejected. | `schemas/A.json` + `schemas/a.json` → 422. |
| RN-04 | Limits: zip ≤ 20 MiB; total uncompressed ≤ 50 MiB; ≤ 500 entries; entry ≤ 5 MiB; compression ratio per entry ≤ 100:1. Reading counts real bytes while decompressing (it does not trust the header). | A 10 KB zip bomb that declares 1 MB but decompresses to 1 GB is cut off when the limit is passed and the zip is rejected. |
| RN-05 | `manifest.json` with known `format` and `formatVersion`; a `formatVersion` higher than the supported one → error «package of a newer version» (Spanish UI/message text). `workflow.yaml` and `config.json` are required and readable (YAML from the Core's reader; JSON object). | A zip without a manifest is rejected with a message that suggests `migrate` if it contains a loose `.yaml`. |
| RN-06 | Deterministic write: entries in fixed order (manifest, workflow, layout, config, schemas, prompts, README), fixed entry date 1980-01-01, optimal `Deflate`, UTF-8 without BOM, line endings as they are. | Packing the same folder twice gives zips that are identical byte for byte. |
| RN-07 | Atomic save: `<folder>/.<name>.zip.<guid>.tmp` is written, reread and validated (RN-01..05), and replaced with `File.Replace` (or `File.Move(overwrite)` if there is no target), like `WorkspaceStore.WriteAtomic` (`WorkspaceStore.cs:267-284`). | Killing the process during the save leaves the previous zip intact. |
| RN-08 | A package open in another process (file `.<name>.zip.lock` with `pid`, process start time and host, like the `owners` of sessions, `core-api.md` §8) opens read-only with a warning; a lock from a dead process is ignored and replaced. | Backend and CLI `package unpack` in parallel: the second one sees the lock; after killing the first, it opens normally. |

### 4.3 Editing: working copy on disk per edit session

When a package is opened, the backend validates it and extracts it to `<data>/work/<editId>/`, and from then on the workflow, config, schema and prompt endpoints read and write that copy, which has the structure of today's workspace. «Save» packs the copy into the zip (RN-07) and «Close» deletes it. The alternative of editing in memory is discarded because the engine loads schemas and prompts from folders (`SchemaRegistry.LoadFromFolderAsync` in
`AITaskAgent.Yaml/Schemas/SchemaRegistry.cs:40-44`, `FileTemplateProvider(promptsFolder)` in `WorkflowDesigner.Core/Engine/EngineServices.cs:97`), so each validation or run would have to dump memory to disk anyway; with the copy on disk the Core reuses `WorkspaceStore`, `EnvironmentStore`, `WorkflowValidator` and `RunManager` pointed at another root, which is the smallest change. The copy survives a backend restart, which gives «recover unsaved changes» for free: when a package is opened with an orphaned copy of the same `id` and the same origin `sha256`, recovering or discarding it is offered, as Excel does.

The working copy is an implementation detail and not a format: it is not listed, not exported and its path does not leave the API. This respects D2 (the user only sees the `.zip`) and the cost is that a save rewrites the whole zip, which with the limits of RN-04 takes milliseconds.

Concurrent changes: on open, the zip's `sha256` and date are saved; on save, if the zip has changed since then (another tab with another edit session, a CLI `package pack`, a manual copy), the save returns 409 with
`{ conflict: "modified", savedAt }` and the UI offers «Overwrite», «Save as…» and «Discard my changes and reload». Within the same backend, opening the same package twice returns the same edit session (one copy per package and process), so two browser tabs edit the same thing and the last PUT wins, as today with `PUT /workflows`.

### 4.4 Where packages live

In the backend, `<workspace>/workflows/<name>.zip`, and the file name is the visible name. The CLI accepts any zip path. Renaming in the UI renames the file and `manifest.name`; the `id` does not change.

### 4.5 Identity and execution data outside the zip

The package is identified by `manifest.id` (32 hex, generated on creation), not by its name or path, so renaming or moving the zip does not break sessions or suspended runs. The backend keeps `<data>/packages/index.json`
(`id → { file, name, sha256, seenAt }`) that it rebuilds on startup and on listing by walking `workflows/*.zip` (it only reads the manifests). Two zips with the same `id` (a copy made by hand) are both listed with the problem `duplicate-id`; opening one offers «Assign a new id to this copy». «Save as…» and import with a conflict always generate a new `id`.

Data folder (backend `<workspace>/data/`, configurable with `WorkflowDesigner:DataDirectory`; CLI `--data`, by default the one of `--workspace` if given and otherwise `%LOCALAPPDATA%\WorkflowDesigner\data` or `~/.local/share/WorkflowDesigner/data`):

```
data/
  packages/index.json
  packages/<id>/contexts/ conversations/      # destino de Storage relativo
  sessions/<sessionId>.json                    # SessionDto + packageId
  runs/suspended/<runId>.json                  # registro v2 (§9.3) + <runId>.package.zip (instantánea)
  work/<editId>/                               # copias de trabajo
```

### 4.6 Functional requirements of the package

| Id | Requirement | Acceptance criterion |
|---|---|---|
| RF-01 | Create an empty package or one from a library configuration. | `POST /api/packages { name, fromConfig? }` creates `workflows/<name>.zip` with manifest, `workflow.yaml` (`name` and `steps: []`) and the copied `config.json`; it appears in the list. |
| RF-02 | Open, edit, save, save as, close, rename, delete. | Editing a prompt and saving changes only that entry of the zip (the rest byte for byte the same except `manifest.updatedAt`). |
| RF-03 | Import a zip (upload) and export it (download) with or without keys. | Importing a zip that violates RN-01..05 leaves nothing in `workflows/`; exporting «without keys» produces a zip whose `config.json` contains no `enc:` and the response lists the variables to supply. |
| RF-04 | Export the YAML and dump the content to a folder (diff mitigation). | `GET …/yaml` downloads `workflow.yaml`; `workflow-designer package unpack x.zip -o folder` leaves the structure of §4.1 and `package pack folder -o x.zip` rebuilds it identically (RN-06). |
| RF-05 | Recover an orphaned working copy. | Killing the backend with unsaved changes and reopening the package offers recovery; accepting it restores the changes. |
| RF-06 | Check the package's resources. | Validation lists schemas or prompts that are referenced and missing (error) and those that are unreferenced (warning «orphan»). |

Accepted trade-off (D2): the zip has no readable diff in git and each save rewrites it whole. It is mitigated with RF-04, with deterministic writing (RN-06, a zip without changes does not appear modified) and, for the repository's examples, with sources in a folder and a test that checks that the versioned zip is the one that comes out of packing them (§10).

## 5. Portable encryption

### 5.1 What changes and what stays

The interface `ISecretProtector { Protect(byte[]); Unprotect(byte[]); }` (`SecretProtection.cs:11-19`), the sentinel `********` (`EnvironmentStore.cs:33`), the rules of `Save` for `********`, `${VAR}`, empty and new text (`EnvironmentStore.cs:137-245`), the treatment of `Mcp[].Headers` and `Mcp[].EnvironmentVariables` as secrets and the rule that a key that does not decrypt only blocks workflows with LLM steps (`Validation/WorkflowCompiler.cs:27-37`) stay. The default protector changes (master password instead of `ForCurrentUser`) and so does the format of new values (`enc:v2:`); `ApiKeySecrets` (`SecretProtection.cs:182-213`) dispatches by prefix.

### 5.2 Format and derivation

```
enc:v2:<salB64url>.<iteraciones>.<base64(nonce[12] | tag[16] | cifrado)>
```

The AES-256 key is derived with **PBKDF2-HMAC-SHA256, 600,000 iterations** (`Rfc2898DeriveBytes.Pbkdf2`), random salt of 16 bytes; the nonce is random, 12 bytes per value, and the associated data is the constant `WorkflowDesigner.Secret.v2`.
PBKDF2 rather than Argon2 because it is in the .NET BCL with no dependencies and with 600,000 iterations it meets the current OWASP recommendation for SHA-256; the cost of each derivation (on the order of 0.3 s, not measured on this machine) is why the salt is **per configuration and not per value**: each `config.json` has one salt, all its values carry it embedded, and the process caches the derived key by `(salt, iterations)` while it holds the password, so decrypting ten keys costs one derivation. Embedding the salt in each value means that a value copied to another configuration (applying a configuration, inserting a template, migration) keeps decrypting with the same password; on save, values with another salt are re-encrypted with the configuration's salt so that derivations do not pile up. The iterations go in the value so they can be raised without breaking what exists.

### 5.3 Distinguishable errors

`Secrets.Verifier` is the `enc:v2` encryption of the constant `workflow-designer-verifier` with the configuration's salt. When decrypting: if the verifier does not decrypt, the error is «wrong master password for this package» (without decrypting anything else); if the verifier decrypts and a value does not, «the value of `<provider>` is altered or was encrypted with another password». No message contains the value, its ciphertext or the password (`ApiKeyDecryptionException`, `SecretProtection.cs:171-179`, is extended with the reason).

| Situation | Backend | CLI |
|---|---|---|
| No password and the workflow has LLM with `enc:v2` keys | Validation: error «locked keys: enter the master password»; run: 423 `{ error, code: "secrets_locked" }` | Exit code 2: «missing master password (`WORKFLOW_DESIGNER_KEY`, `--key-file` or `--key`)» |
| Wrong password | 422 «wrong password for this package» | Exit code 2, same text |
| Altered value | Validation error with the provider | Exit code 1 |
| Workflow without LLM or tools | Runs without a password (it does not read keys) | Same |

### 5.4 Source of the password

- **CLI:** `WORKFLOW_DESIGNER_KEY`, `--key-file <file>` (first line, without line end) and `--key <text>`; priority `--key` > `--key-file` > variable. `--key` prints a warning to stderr (it stays in the history and in the process list).
- **Backend:** `WorkflowDesigner:MasterKey` (only for unattended services; not recommended in `appsettings.json`) or `WORKFLOW_DESIGNER_KEY`; if there is none, the UI asks for it.
- **UI:** when the designer opens, `GET /api/secrets/status` → `{ unlocked, source: "environment" | "configuration" | "session" | null, hasEncryptedSecrets }`. If there are packages with `enc:v2` and it is locked, a non-modal notice «Locked keys · Unlock» opens a dialog for the password; `POST /api/secrets/unlock { password }` validates it against the known verifiers and keeps it **only in the process memory**; `POST /api/secrets/lock` forgets it. The first time (no verifier in the workspace) the dialog asks for the password twice and warns that losing it forces re-entering all keys. The browser never stores it (no `localStorage` or cookies).

### 5.5 Migration of `enc:v1:`

An `enc:v1:` keeps being read with the old protector (DPAPI on Windows, key file on other systems,
`SecretProtection.cs:28-37`). If it decrypts, the value is used in memory and the next save re-encrypts it as `enc:v2` (it requires the password to be unlocked; if there is none, it is saved as is with a warning). If it does not decrypt, the error says «key encrypted with DPAPI of another user or machine: enter it again», as today. `workflow-designer package rekey` re-encrypts a whole package (`--from-v1`, or `--old-key-file` and `--new-key-file` to change password).

### 5.6 Export without keys

Each literal or encrypted secret is replaced with `${WD_<SERVER>_<KEY>}` (uppercase, non-alphanumerics to `_`, e.g.
`${WD_GOOGLEBASE_APIKEY}`), or with empty if chosen; `Secrets` is removed. The response (and the CLI on stdout) lists the variables the recipient must define. Existing `${VAR}` are not touched.

### 5.7 What it protects and what it does not

It protects the zip in transit and in repositories, the copies, the files in the data folder and the API responses.
It does not protect against whoever has the zip and the password (they run it and can dump the keys with a script that reads them from the configuration in memory, inferred), nor against a process that reads the memory of the backend or the CLI while the password is unlocked; nor does it prevent swapping two encrypted values between fields of the same configuration, because the associated data does not include the field path (chosen so that copying and renaming do not break decryption). Without the password a package whose LLM steps use encrypted keys cannot run; with `${VAR}` it can.

## 6. Library

### 6.1 Format and location

Each item is a zip with the same reader, writer and limits as packages (RN-01..07) and `manifest.kind` equal to `config` or `template`. A zip is chosen rather than loose files because a template carries schemas and prompts, because importing and exporting between workspaces is copying one file, and because this gives a single validation point for untrusted inputs. Location: `<workspace>/library/configs/<name>.zip` and `library/templates/<name>.zip`, with names per `WorkspaceStore.ValidateName`.

```
library/configs/default.zip      manifest.json (kind: config) + config.json
library/templates/ConCuentoActual.zip
                                 manifest.json (kind: template) + template.yaml + layout.json? + schemas/ + prompts/
```

### 6.2 Configurations (RF)

| Id | Requirement | Acceptance criterion |
|---|---|---|
| RF-10 | «Save as configuration» from the open package, with or without keys. | Creates `library/configs/<n>.zip` with the package's `config.json`; «without keys» applies §5.6. |
| RF-11 | «Apply configuration» to an open package, mode **Replace** (default) or **Merge**. | Replace: the package's `config.json` becomes the library's. Merge: adds providers, roles, fallbacks and MCP servers (by name, case-insensitive) that are missing; on conflict the package's is kept and the response lists the conflicts; `Storage`, `FileTools` and `DefaultRole` are only copied if the package does not have them. There is no UI undo: the operation asks for confirmation and the working copy is left unsaved until «Save». |
| RF-12 | Keys when applying. | `enc:v2` values are copied as they are and re-encrypted with the package's salt on save (§5.2); those that do not decrypt with the current password are copied and the response lists them as «to re-enter»; `enc:v1` values are handled per §5.5. |
| RF-13 | «New workflow from configuration». | As RF-01 with `fromConfig`. |
| RF-14 | Edit a library configuration with the same editor as the package's (Configuration tab in library mode), rename, delete, import and export. | Deleting affects no package (there is no link). |

### 6.3 Templates (RF; semantics in §7)

| Id | Requirement | Acceptance criterion |
|---|---|---|
| RF-20 | List templates with description, number of steps, parameters and derived requirements; preview. | The preview paints the steps with the canvas in read-only mode using the template's `layout.json` (or autolayout); there is no saved image. |
| RF-21 | Insert at the root (after the selected step or at the end), in a case or in `default` of a Switch, in a Parallel branch, inside a Loop or Group. | The saved YAML contains only normal steps; `workflow-designer run` runs it without the library. A single undo step reverts the insertion in the document. |
| RF-22 | Parameter form when inserting, with the inspector. | The fields come from `parameters` with `schemaToFields` (`ClientApp/src/features/inspector/schemaToFields.ts`); required ones without a value block «Insert». |
| RF-23 | «Save as template» from the canvas with a step (and its subtree) or a range of consecutive siblings. | Creates `library/templates/<n>.zip` with the steps, the schemas and prompts they reference, and the chosen parameters. |
| RF-24 | Edit metadata (name, description, parameters), rename, delete, import and export. | Renaming or deleting changes no package (what was copied is already theirs). |
| RF-25 | Edit the content of a template. | It opens as a package in template mode (same canvas, no run or configuration tab). |

## 7. Templates: semantics

### 7.1 Format

`template.yaml` (the `name` of the YAML v2 is replaced by `template` so that passing it to the engine by mistake fails with an unknown key instead of running):

```yaml
template: ConCuentoActual
description: Antepone el último cuento a la petición, llama a un LLM y guarda la respuesta en la memoria.
parameters:                       # JSON Schema (draft del resto del sistema); opcional
  type: object
  properties:
    encabezado:    { type: string, default: Petición, description: Título de la petición bajo el cuento }
    rol:           { type: string, description: Rol LLM, x-editor: role }
    promptSistema: { type: string, description: Nombre del prompt de sistema, x-editor: prompt }
    claveGuardado: { type: string, default: "", description: "Clave de context.set; vacío = no guardar" }
    maxTokens:     { type: integer, minimum: 1 }
  required: [ rol, promptSistema ]
  additionalProperties: false
steps:
  - id: contexto
    type: ScriptStep
    script: |
      const story = context.get("lastStory");
      if (typeof story !== "string" || story.length === 0) return input;
      return Object.assign({}, input, {
        detailedPrompt: "## Cuento actual\n" + story + "\n\n## ${{ params.encabezado }}\n" + input.detailedPrompt });
  - id: responder
    type: LlmStep
    profileName: ${{ params.rol }}
    useConversationHistory: false
    systemPrompt: ${{ params.promptSistema }}
    userPrompt: reviewer_prompt
  - id: guardar
    type: ScriptStep
    script: |
      const key = "${{ params.claveGuardado }}";
      if (key) context.set(key, input);
      return input;
```

Template rules: unique ids within it; no `dependsOn` (the designer writes linear workflows, `docs/designer/architecture.md` §3); parameters cannot be called `id`, `type`, `steps`; every reference `${{ params.x }}` must name a declared parameter (otherwise the template is not saved).

### 7.2 Parameter syntax

`${{ params.<name> }}` (optional spaces). It does not clash with `${VAR}` because the framework's variable expansion uses `\${(\w+)}` (`AITaskAgent.Core/Configuration/ConfigurationPatchExtensions.cs:172`) and after `${` comes `{`; it does not clash with `{{ input.x }}`/`{{ context.x }}` at run time because only the form with `$` and prefix `params.` is substituted, and insertion fails on any `${{` that does not resolve, so it never reaches the engine. `$${{` writes the literal text.

### 7.3 Substitution at insertion time

The document tree is walked (`StepNode.Properties` and the keys of container maps such as `cases`), never the YAML text:

- **Whole value** (`maxIterations: ${{ params.n }}`): it is replaced with the value with its JSON type (number, boolean, list, object). If the parameter is optional, has no `default` and is not given, the property is removed (in YAML v2 `null` means «not set», `architecture.md` §3) and the step keeps its default.
- **Inside a text** (scripts, inline prompts, `on`, `when`, `message`): its textual representation is inserted (text as is; numbers and booleans in invariant form; objects and lists as compact JSON). An absent optional without default is inserted as empty text with a warning.
- **Template `.md` prompts:** they are substituted the same way before being copied into the package (§7.5), because prompt files only see `input` and `context` at run time (`AITaskAgent.Extensions.Llm/Support/PromptTemplateResolver.cs:55-59`).
- **Value validation:** the given values are validated against `parameters` in the backend (NJsonSchema) before substituting; after substituting, the fragment is validated with the Core's own checks (ids, schemas, roles) over the resulting document, as warnings, not as a block.

### 7.4 ID remapping

IDs are unique across the whole document (factory and designer: `ClientApp/src/domain/ids.ts:24-31` generates `<tag>_<n>` across the whole document). On insertion, each template id that already exists in the document (or that clashes with another id already remapped in the same insertion) becomes `<id>_<n>` with the lowest free `n ≥ 2`; with an optional **instance prefix** in the form (`revisar`), all of them become `<prefix>_<id>` and then the suffix rule applies. The positions in the template's `layout.json` are moved with the new ids and shifted to the target gap. In YAML v2 no value references ids of other steps except `dependsOn`, which templates forbid: the results of other steps are not read by name, and that is why the sample uses `context.set` (`WorkflowDesignerWeb/workspace/README.md:45-50`). The keys of `context.set/get` are not ids and are not remapped automatically (a script is code; rewriting it by regex would break legitimate strings): they become parameters when the template is saved (§7.6), which is where the risk that two insertions overwrite the same key is resolved.

### 7.5 Requirements and copying of resources

The requirements are **derived** from the content, not written by hand: roles (literal `profileName`), schemas (`inputSchema`, `outputSchema`), prompts (values of `systemPrompt`/`userPrompt` that match a `.md` of the template; the rest is inline text, `PromptTemplateResolver.cs:61-90`) and tools (`tools`). On insertion:

| Resource | If it does not exist in the package | If it exists with the same content | If it exists with other content |
|---|---|---|---|
| Schema | It is copied | It is reused | It is copied as `<name>_2` (lowest free) and the references in the fragment are rewritten |
| Prompt `.md` (after §7.3) | It is copied | It is reused | Same as schema |
| Role | Warning «role X does not exist in the configuration»; if the parameter carries `x-editor: role`, the form offers the package's roles | — | — |
| Tool | Warning with the available ones | — | — |

Resources are written into the working copy when the insertion is confirmed; undoing the insertion on the canvas does not delete them, and the RF-06 check marks them as orphans.

### 7.6 Save selection as template

The canvas today supports only one selection (`ClientApp/src/state/workflowReducer.ts:47`, `selection: string | null`) and has multi-selection disabled (`ClientApp/src/features/canvas/CanvasView.tsx:71`). v1 allows saving a step with its subtree or a range of consecutive siblings in the same list, chosen with Shift+click on siblings (no rectangle selection). The dialog proposes as parameter candidates, unchecked except the roles: the `profileName`s, the prompt names, `maxIterations`, and the literal keys of `context.set("…")`/`context.get("…")` in scripts (regular-expression detection, approximate); the checked ones are substituted with `${{ params.x }}` with `default` equal to the current value. Referenced schemas and prompts are copied into the template. The template saves its `layout.json` with the relative positions of the chosen steps.

### 7.7 Non-binding origin

Inserting adds an entry to `manifest.templates` of the package (§4.1) with name, `sha256` of the template and inserted ids. It is informative: nothing reads it to run or to propagate. Accepted trade-off (D5): correcting a template does not correct what was copied, and there is no «used in N places»; at most, the UI can show «inserted from X (the template has changed since then)» by comparing the `sha256`.

## 8. Security of FileTools, MCP and foreign packages

An imported package brings its configuration, and `Mcp[]` with `Stdio` transport starts a process with the backend's user (`docs/designer/core-api.md` §7), while `FileTools.AdditionalAllowedDirectories` opens folders for reading and writing. Running a foreign package is equivalent to running its code. Rule: the backend marks a package as **untrusted** when it is imported or when one is opened whose `config.json` (`Mcp` and `FileTools` sections) has changed outside the designer (hash saved in `data/packages/<id>/trust.json`); before its first run, before listing its tools or validating a workflow with `tools`, the UI shows the MCP commands, URLs and folders and asks for «Trust». The CLI does not ask (whoever launches it decides), but `package info` shows it and `run` prints it to stderr if there is `Stdio`. The rest of §10 of the architecture stays the same: confinement of FileTools and its known framework gaps (TOCTOU, hard links), and the static `FileToolsConfiguration` with `MaxConcurrentRuns > 1` (`core-api.md` §7), which becomes more likely with per-package configuration: two packages with different roots run at the same time share the last applied one. While the framework does not have roots per instance, `MaxConcurrentRuns` stays at 1 by default and the documentation warns about it.

## 9. Changes to what is already built

### 9.1 Core

| Piece | Today | Change |
|---|---|---|
| `WorkspaceStore` | Single root with `workflows/`, `schemas/`, `prompts/`, `environment.json` (`WorkspaceStore.cs:58-71`) | Kept as the view of **a working copy** (`workflow.yaml`, `layout.json`, `config.json`, `schemas/`, `prompts/`): constructor with a `PackageLayout` instead of the fixed names. New `PackageStore` (list, create, open → `PackageSession`, save, import, export, rename, delete, index) and `PackageArchive` (reader/writer with RN-01..07). |
| `EnvironmentStore` | Reads and writes `workspace.EnvironmentPath` (`EnvironmentStore.cs:30`, `:244`) | Renamed to `ConfigStore` (temporary alias) over the `config.json` of the edit session; same API (`Read`, `Save`, `ReadForEngine`); adds `Secrets.Verifier`, re-encryption to the package's salt and v1/v2 dispatch. |
| `SecretProtection` | DPAPI/AES per user (`SecretProtection.cs:22-38`) | `PasswordSecretProtector : ISecretProtector` (§5.2) and `MasterKeyProvider` (environment, configuration, session; cache of derived keys). `ForCurrentUser` remains only to read `enc:v1`. |
| `WorkflowValidator`, `RunManager`, `ToolCatalog` | Singletons tied to one `WorkspaceStore` and one `EnvironmentStore` (`WorkflowDesignerServiceCollectionExtensions.cs:33-35`; `RunManager.cs:42-43`; `Engine/EngineTools.cs:112`) | They receive the package root per request: `RunRequest { PackageId, Source: Working \| Saved, Document? }`. For `Saved` the Core extracts the zip to `data/work/run-<runId>/` and deletes it when it finishes. Schemas and prompts come from that root (`RunManager.cs:505`, `:510`). |
| `EngineSettings.Storage` | Relative directories against the workspace (`EngineSettings.cs:46-64`; `RunManager.cs:356`, `:494`) | Against `data/packages/<id>/`. |
| `SuspendedRuns` | Record v1 with `Workflow` and a snapshot of only the YAML (`Execution/SuspendedRuns.cs:100-140`); resume compiles that snapshot (`RunManager.cs:164-165`) but reads schemas, prompts and the environment live | Record v2 with `packageId`, `packageName` and a copy of the package that ran in `runs/suspended/<runId>.package.zip`. Resume uses from the snapshot the YAML, schemas and prompts, and the package's **current configuration** by `id` (so that a corrected key works), or the snapshot's if the package no longer exists. It reads v1 records (without `packageId`) while the migration lasts. |
| `SessionManager`, `SessionStore` | Session per workflow name; checks `WorkflowExists` (`Sessions/SessionManager.cs:61`) and each turn runs the workflow by name (`:195-204`) | `SessionDto` adds `packageId` (and `workflow` becomes the visible name). Turns run the **saved** package (as they use the saved workflow today, `architecture.md` Deviations «sessions in the Result tab»). Files in `data/sessions/`. |
| `SampleWorkspace` (Web) | Seeds `environment.json`, one schema, one prompt and two flat workflows (`WorkflowDesignerWeb/Hosting/SampleWorkspace.cs:14-28`) | Seeds `workflows/hello-script.zip` and `greet-llm.zip` with `PackageArchive` and `library/configs/default.zip`. |

### 9.2 API

Everything under `/api`; JSON except uploads (`application/zip`, its own 20 MiB limit, also protected by `CrossSiteGuard`) and downloads. The endpoints of an open package require the edit session (`404` if the package is not open).

| Route | Effect |
|---|---|
| `GET /packages` | `{ id, name, file, updatedAt, description, hasSecrets, open, readOnly?, problems[] }[]` |
| `POST /packages` | `{ name, fromConfig? }` → 201 summary |
| `POST /packages/import` | zip body, `?name=` → 201; RN-01..05 → 422 |
| `POST /packages/{id}/open` | → `{ editId, readOnly, recovered?: boolean, recoverable?: boolean }` |
| `POST /packages/{id}/save` | `{ force? }` → 200; 409 `{ conflict }` (§4.3); 423 if saving requires encryption and it is locked |
| `POST /packages/{id}/save-as` | `{ name }` → 201 with new `id` |
| `POST /packages/{id}/close` | `{ discard }` → 204 |
| `POST /packages/{id}/rename` · `DELETE /packages/{id}` | renames file and manifest · deletes the zip (sessions become orphaned and are listed as such) |
| `GET /packages/{id}/export?secrets=keep\|strip` | zip; with `strip`, header `X-Required-Variables` and an alternative JSON body with `?format=json` |
| `GET\|PUT /packages/{id}/workflow` | what is today `GET\|PUT /workflows/{name}` |
| `GET /packages/{id}/yaml` | `workflow.yaml` |
| `GET\|PUT /packages/{id}/config` | what is today `GET\|PUT /environment` |
| `GET\|PUT\|DELETE /packages/{id}/schemas/{n}`, `…/prompts/{n}` | as today |
| `POST /packages/{id}/validate` · `GET /packages/{id}/tools` | `{ document }` → `{ ok, errors, warnings }` · tools with the package's configuration |
| `POST /packages/{id}/trust` | §8 |
| `POST /runs` | `{ package, source?: "working" \| "saved", document?, input, context? }`; `workflow` ceases to exist |
| `POST /sessions` | `{ package, title? }` |
| `GET /secrets/status` · `POST /secrets/unlock` · `POST /secrets/lock` | §5.4 |
| `GET /library/configs` · `GET\|DELETE /library/configs/{n}` · `PUT /library/configs/{n}` | list · read (masked) and delete · save from the editor |
| `POST /library/configs` | `{ name, fromPackage, secrets: "keep" \| "strip" }` |
| `POST /library/configs/{n}/apply` | `{ package, mode: "replace" \| "merge" }` → `{ conflicts[], reenter[] }` |
| `GET /library/templates` · `GET\|DELETE /library/templates/{n}` | list · `{ manifest, template (document), layout, parameters, requires }` |
| `POST /library/templates` | `{ name, description, fromPackage, stepIds[], parameters }` |
| `PUT /library/templates/{n}` · `POST /library/templates/{n}/rename` | metadata and content |
| `POST /library/templates/{n}/instantiate` | `{ package, params, prefix?, existingIds[] }` → `{ steps, layout, resources: { schemas[], prompts[], renamed{} }, warnings[] }`; writes the resources to the working copy; the frontend inserts the steps |
| `POST /library/{kind}/import` · `GET /library/{kind}/{n}/export` | zip |
| `POST /workspace/migrate` | `{ dryRun }` → report (§11) |

After the P1 phase, the old routes are deprecated and respond `410 Gone` with the new endpoint in the message: `GET|PUT|DELETE /workflows/{name}`,
`GET /workflows`, `POST /workflows/validate`, `GET|PUT /environment`, `/schemas*`, `/prompts*` and `GET /tools`. `POST /workflows/to-yaml` and `from-yaml` (stateless), `/catalog`, `/runs/*` and `/sessions/*` (with the changes above) remain.

### 9.3 CLI

| Command | Behaviour |
|---|---|
| `run <package.zip> [--input…] [--key-file\|--key] [--data <dir>] [--source-dir <folder>]` | Extracts to `%TEMP%/workflow-designer-cli/<guid>/` (as the temporary copy does today, `WorkflowDesigner.Cli/WorkspaceLocator.cs:70-100`) and **always** deletes it, also with Ctrl+C, timeout, suspension or exception (`try/finally` + deletion at startup of leftovers older than 24 h). `--source-dir` runs an unpacked folder without packing it. |
| `validate <package.zip>` | Errors as today, with `package.zip!workflow.yaml:line:column`. |
| `suspended [--data]`, `resume <runId> [--data] [--package <zip>] [--answer…]` | The snapshot is in the data folder; the configuration is taken from `--package`, from the index or from the snapshot (§9.1). |
| `session new <package.zip> …`, `session list\|show\|turn\|delete` | `--data` instead of `--workspace`; `session turn` needs to locate the zip (`--package` or index). |
| `package info\|unpack\|pack\|export-yaml\|strip-secrets\|rekey\|new-id` | Inspection (includes MCP `Stdio` and FileTools folders), dump, deterministic packing, YAML export, removing keys (§5.6), re-encrypting (§5.5) and new id. |
| `library list\|import\|export` | Over `--workspace`. |
| `migrate --workspace <dir> [--dry-run]` | §11. |
| `run <workflow.yaml> --config <config.json> [--schemas <dir>] [--prompts <dir>]` | Compatibility: running a loose YAML (replaces `--env`). |

Exit codes: today's (0, 1, 2, 3, 4, 5, 6, 70); a zip rejected by RN-01..05 or a missing or wrong password is 2.

## 10. Screen-by-screen UX

- **Header:** views «Diseñador», «Configuración» and «Biblioteca» (today «Diseñador» and «Entorno», `ClientApp/src/app/AppHeader.tsx:11-12`; routes `#/designer/<package>`, `#/config/<package>`, `#/library/configs|templates/<n>`, `ClientApp/src/shared/hooks/useHashRoute.ts:4-30`). A padlock indicator (locked/unlocked) that opens the dialog of §5.4.
- **Workflows menu → packages menu:** New (empty or from configuration), Open, Save (Ctrl+S), Save as, Import .zip, Export (with or without keys), Export YAML, Rename, Close, Delete. Title with `●` if there are unsaved changes in the working copy (document, configuration, schemas or prompts), not only in the document as today.
- **Configuration:** the current «Entorno» view (providers, roles, storage, tools, schemas, prompts) becomes the editor of the open package's configuration; with no open package it is shown empty with «Open a package». Extra actions: «Save as configuration», «Apply configuration…». At global level only the key padlock remains and, in the library, the configurations.
- **Library:** two tabs. Configurations: list, editor (the same as Configuration), import, export, delete. Templates: list with description, parameters and requirements, read-only canvas preview, «Insert into the open package», edit, rename, delete, import, export.
- **Palette:** a «Templates» section at the end, with a common search box; click or drag opens the parameter form (inspector in a dialog) with optional instance prefix and target (the gap where it was dropped or, with a click, the one from the current insertion rule).
- **Canvas:** Shift+click for a range of siblings; context menu «Save as template…».
- **Result and sessions:** no visible changes except that the session belongs to the package and a notice if the package has unsaved changes (turns use the saved one).
- **Trust notice** (§8) before the first run of an untrusted package.

## 11. Migration of the current workspace

`workflow-designer migrate --workspace <dir>` and `POST /api/workspace/migrate` (the UI offers it with a notice when it finds `environment.json` or `workflows/*.yaml`) do the following, idempotently:

1. They validate everything before writing; with `--dry-run` they only report.
2. For each `workflows/<n>.yaml`: they create `workflows/<n>.zip` with a new `id`, the YAML, `<n>.layout.json` as `layout.json`, a copy of `environment.json` as `config.json`, and the schemas (`inputSchema`/`outputSchema` of all steps) and prompts (`systemPrompt`/`userPrompt` that match a `.md`) it references. References to non-existent resources are reported and do not block.
3. Keys: if the password is available, the `enc:v1` values that decrypt are re-encrypted to `enc:v2`; if not, they are copied as `enc:v1` (they keep working on the same machine and user) and the report asks for `package rekey --from-v1`.
4. `environment.json` moves to `library/configs/default.zip`.
5. Sessions and suspended-run records receive `packageId` from the workflow name; they move to `data/`.
6. The originals move to `legacy/<date>/` (they are not deleted); a second `migrate` does nothing.

There is no dual reading at run time: after migrating, the old format is only read by `migrate` and by
`run <yaml> --config`. Keeping both formats alive would duplicate `WorkspaceStore` and the endpoints without benefit, because the migration is automatic and reversible by copying `legacy/` back.

**Example workspace in the repository:** the sources move to `Samples/WorkflowDesignerWeb/workspace-src/<n>/` (structure of §4.1, with a `manifest.json` of fixed `id`), and `workspace/workflows/advanced-story.zip` and `ask-and-continue.zip` are generated with `workflow-designer package pack` (RN-06) and versioned; a test compares the versioned zip with the packing of its sources. `workspace/environment.json` moves to `workspace/library/configs/default.zip`. `.gitignore` ignores `workspace/data/` and `workspace/legacy/` in addition to what it already ignores (`.gitignore:85-89`).

## 12. Risks and objections (they do not reopen decisions)

- **Objection to D2 (zip as the only format):** it loses the readable diff in git and forces rewriting the whole file on save. Mitigated (RF-04, RN-06, example sources in a folder), not eliminated: a user package versioned in git is reviewed with `package unpack`.
- **Copies of a template diverge (D5):** no propagation of corrections and no «used in N places»; `manifest.templates` only informs.
- **Static `FileToolsConfiguration`:** with per-package configuration and `MaxConcurrentRuns > 1`, roots get mixed between runs (§8). Fundamental fix in the framework, out of scope.
- **Password in the backend's memory:** any process of the same user that reads its memory obtains it; there is no inactivity lock in v1.
- **Loss of the password:** unrecoverable; keys must be re-entered. The UI warns when it is set.
- **Foreign packages run code** (MCP `Stdio`, FileTools with writing, ScriptStep): mitigated with the trust of §8 in the backend, not in the CLI.
- **Detection of context keys in scripts by regex:** approximate; it may propose false candidates or miss computed keys.
- **Snapshot per suspended run:** one zip per suspended run; the records still do not expire (`PENDIENTES.md`).
- **Orphaning after undoing an insertion:** copied schemas and prompts stay in the package until deleted (RF-06 flags them).
- **Objections and notes on P1a (Core, 2026-10-18):**
  - The `.<name>.zip.lock` lock lives next to the zip, in `workflows/`: if the workspace is in git it appears as an untracked file while the package is open. `*.zip.lock` is missing from `.gitignore` (P1e).
  - RN-04: the compression ratio is only checked from 64 KiB decompressed; below that, any ratio is harmless and small files of repeated text exceed it without being a bomb.
  - RN-06: the bytes of the versioned zips depend on the .NET runtime's Deflate (a zlib change between versions would change them): the P1e determinism test must regenerate and warn, not only compare.
  - §4.5 calls the index `packages/index.json`, but the Core treats it as a rebuildable cache (the truth is the manifests of the zips): it does not need to be read to know which packages exist.

- **Objections and notes on P2/P3 (Core, 2026-10-18):**
  - §5.3 and §9.2 ask for 423 on save when encryption is needed and the password is locked. If a new value without a password were always rejected, the Web and CLI tests that save keys would have stopped passing and the first start on a machine without a password would not allow saving a single key before setting it. The Core encrypts with `enc:v1` (current user) and warns, and only rejects with `RequireMasterKeyForNewSecrets`. Cost: a newly saved v1 value is not portable until the next save with the password unlocked; the host that has an unlock dialog must enable the option.
  - §7.7 says `manifest.templates` stores the `sha256` «of the template». With the zip's hash, renaming a template (it changes the manifest and the `template:` key) would mark it as changed: a hash of the normalized content is used instead.
  - §5.2 sets no iteration cap on reading: a foreign package with 2,000 million would force minutes of derivation. The Core rejects (as an altered value) anything that declares outside 1,000..10,000,000.
  - RF-25 (editing the content of a template «as a package in template mode») is resolved with a GET and a PUT of the full content (`LibraryStore.GetTemplateAsync` / `SaveTemplateAsync`), without an edit session with a working copy: each save rewrites the template's zip (milliseconds) and a third kind of working copy is avoided. Pending Web and frontend if they want the same menu as a package.

## 13. Phases

| Phase | Content | Size | Depends on | Acceptance |
|---|---|---|---|---|
| P1a Core | `PackageArchive`, `PackageStore`, edit sessions, index, `WorkspaceStore` over the working copy, `RunRequest` per package, relative storage to data, suspended v2, sessions with `packageId`, `migrate` | L | — | Tests of §14 1-12 and 19-21 in `WorkflowDesigner.Core.Tests` |
| P1b Web | Routes of §9.2 (packages, config, schemas, prompts, runs, sessions, migrate), 410 for the old ones, zip upload and download, `SampleWorkspace` | M | P1a | `WorkflowDesignerWeb.Tests` updated and green |
| P1c CLI | `run`/`validate`/`resume`/`session` over zip, `package *`, `migrate`, `--data` | M | P1a | `WorkflowDesigner.Cli.Tests` green; deletion of the temporary folder proven on success, failure, suspension and Ctrl+C |
| P1d Frontend | Packages menu, Configuration view, save conflicts, recovery, migration, trust | L | P1b (contract fixed beforehand) | Vitest green and Playwright E2E: create, edit, save, reopen, run `hello-script` |
| P1e Examples | `workspace-src/`, generated zips, determinism test | S | P1c | The test compares byte by byte |
| P2 Encryption | `enc:v2`, `MasterKeyProvider`, verifier, unlock/lock, `rekey`, export without keys, v1 migration | M | P1a | §14 13-18 |
| P3a Configuration library | §6.2 in Core, Web, CLI and UI | M | P1, P2 | RF-10..14 |
| P3b Templates | §7 complete: format, instantiate, remapping, resources, save selection, Shift+click, palette, preview | L | P1 | §14 22-30 |

## 14. Acceptance test cases

1. Create a package, add a ScriptStep, a schema and a prompt, save: the zip contains exactly the entries of §4.1 in the order of RN-06.
2. Saving twice without changes produces the same `sha256` except `updatedAt` (which only changes if there were changes).
3. Importing zips with `../x`, absolute path, `\`, symlink, case-insensitive duplicate entry, `prompts/CON.md`, disallowed entry and compression bomb: all 422 and `workflows/` unchanged.
4. Zip > 20 MiB or > 500 entries: 413/422 without reading it whole.
5. Killing the process during the save (injecting a failure after writing the temporary file): the previous zip is still readable.
6. Modifying the zip from outside after opening it and saving: 409; with `force` it overwrites; «save as» creates another `id`.
7. Renaming and moving the zip: sessions and suspended runs stay linked by `id`.
8. Two zips with the same `id`: listed with `duplicate-id`; «new id» resolves it.
9. Orphaned working copy after a restart: it is offered and recovered.
10. A package with `Storage` `file` and a relative directory saves contexts to `data/packages/<id>/contexts`, also from the CLI.
11. Suspend `ask-and-continue`, change its prompt and its schema in the package, resume: it uses the snapshot's; correcting the package's key does affect the resume.
12. CLI `run package.zip` with success, failure, suspension, Ctrl+C and timeout: the temporary folder does not exist at the end.
13. Package with `enc:v2` key on another machine with the password: runs (with an LLM double); without password: exit code 2 and message; with another password: «wrong password».
14. Altering one byte of a key's ciphertext: «altered value» naming the provider and without the value.
15. No error message, log or event contains the password, the value or its ciphertext (a test that searches for the strings in everything captured).
16. An `enc:v1` of the same user is migrated to `v2` on save with the password unlocked; from another user it gives the re-enter error.
17. Export without keys: no `enc:` in the zip and the list of variables matches the secrets.
18. Workflow without LLM or tools with encrypted keys runs without a password.
19. `migrate` of the current example workspace produces `advanced-story.zip` and `ask-and-continue.zip` that validate, `library/configs/default.zip` and `legacy/`; repeating it changes nothing.
20. The old routes respond 410 with the new route.
21. `advanced-story.zip` passes the `AdvancedStoryWorkspaceTests` adapted (four routes with an LLM double and a two-turn session).
22. Inserting `ConCuentoActual` twice in two cases of a Switch: ids `contexto`, `contexto_2`…, YAML without `${{` and runnable by CLI.
23. With prefix `revisar`: ids `revisar_contexto`, `revisar_responder`, `revisar_guardar`.
24. `maxIterations: ${{ params.n }}` with `n: 3` gives the integer 3; with `"3"` the form rejects it; an absent optional removes the property.
25. Parameter inside a `.md` prompt: the copied prompt carries the value; with another value and the same name, `<name>_2` is created and the step references it.
26. Template schema equal to the package's: it is reused; different: `<name>_2` and references updated.
27. Non-existent role: warning with the package's roles; the insertion proceeds.
28. Save as template a range of siblings with a `context.set("draft1")`: the dialog proposes `draft1` as a parameter; accepting it produces `${{ params.… }}` with that default.
29. Changing the template after inserting it: the package does not change; the UI shows «the template has changed since insertion».
30. Undoing an insertion: the document returns to its previous state in one step; the copied resources appear as orphans in validation.
