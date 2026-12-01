# workflow-designer (CLI)

Validates and runs workflow packages (`.zip`) and loose YAML v2 files from the console, with the same Core as the designer web app
(`Samples/WorkflowDesigner.Core`). Executable: `workflow-designer`.

```powershell
dotnet run --no-restore --project Samples/WorkflowDesigner.Cli -- <command> ...
```

A **package** is a single `.zip` (specification `Samples/WorkflowDesignerWeb/PACKAGES-AND-TEMPLATES-SPEC.md` §4):
`manifest.json`, `workflow.yaml`, `config.json` (providers, roles, `Storage`, `FileTools`, `Mcp`), `schemas/*.json`,
`prompts/*.md`. A zip that breaks the container rules (disallowed entries, zip-slip, size limits, no
manifest…) is **rejected as a whole** with exit code 2 and the name of the entry; nothing is run or written.

## Commands

```powershell
# Validates without running anything (accepts a .zip, a folder unpacked with `package unpack` or a loose YAML).
# Errors as package.zip!workflow.yaml:line:column: error: message [step 'id']; warnings (dependsOn, orphan schemas or prompts,
# MCP Stdio processes, ExecStep commands) on stderr, without changing the exit code
workflow-designer validate pedido.zip
workflow-designer validate carpeta-volcada

# Registered tags, with description and containers (text or JSON)
workflow-designer list-steps [--json]           # also shows each step's hook slots
workflow-designer list-hooks [--json]           # hooks and validators the engine offers (architecture §14)

# Plugins (NuGet packages and folders that bring steps, tools, hooks...): see the Plugins section below
workflow-designer plugin list | info | install | remove | rescan | verify | trust | repo add|list|remove

# Runs a package: any zip, or one from the workspace by name or by id (workflows/<name>.zip)
workflow-designer run pedido.zip --data C:\datos --input-json '{"n": 21}'
workflow-designer run pedido --workspace C:\mi-workspace --input datos.json --timeout 120
workflow-designer run pedido.zip --events jsonl > eventos.jsonl
workflow-designer run --source-dir carpeta-volcada          # a folder as is, without packing it

# Compatibility: a loose YAML with its configuration (replaces the old --env)
workflow-designer run pedido.yaml --config config.json [--schemas schemas\] [--prompts prompts\]

# Initial context and conversation (Storage.Conversation of the package)
workflow-designer run pedido.zip --data C:\datos --context contexto.json --conversation sesion-1

# Suspended runs (a SuspendStep waits for a response): list, resume, discard
workflow-designer suspended --data C:\datos [--json]
workflow-designer resume <runId> --data C:\datos --answer-json '{ "approved": true }' [--package pedido.zip]
workflow-designer suspended --data C:\datos --discard <runId>

# Multi-turn sessions (<datos>/sessions/<id>.json): each turn is a new run with the conversation and the memory
# (context.set) of the session
workflow-designer session new pedido.zip --data C:\datos [--title "Cuentos"] [--json]
workflow-designer session list --data C:\datos [--workflow pedido] [--json]
workflow-designer session show <id> --data C:\datos [--json]
workflow-designer session turn <id> --data C:\datos --input-json '{ "message": "Hazlo más corto" }' [--package pedido.zip]
workflow-designer session delete <id> --data C:\datos [--conversation]

# Inspects and manipulates the zip without running anything
workflow-designer package info pedido.zip [--json]            # manifest, entries, providers, roles, Storage,
                                                              # FileTools folders, MCP servers (Stdio = local process) and ExecStep commands
workflow-designer package unpack pedido.zip -o carpeta        # leaves the zip's structure; the folder must be empty
workflow-designer package pack carpeta -o pedido.zip          # deterministic: the same folder gives the same bytes
workflow-designer package export-yaml pedido.zip [-o wf.yaml] # workflow.yaml to stdout or to a file
workflow-designer package new-id pedido.zip [-o copia.zip]    # new id (for a copy made by hand); prints the id
workflow-designer package strip-secrets pedido.zip -o limpio.zip [--empty]   # copy without keys; stdout = variables to define
workflow-designer package rekey pedido.zip --from-v1 --key-file clave.txt    # enc:v1 and plain-text keys -> enc:v2
workflow-designer package rekey pedido.zip --old-key-file vieja.txt --new-key-file nueva.txt [-o copia.zip]  # change the password

# Migrates an old workspace (workflows/*.yaml + environment.json) into packages
workflow-designer migrate --workspace C:\mi-workspace --dry-run
workflow-designer migrate --workspace C:\mi-workspace
```

```powershell
# Workspace library (library/configs/<n>.zip and library/templates/<n>.zip): always by copy, always with --workspace
workflow-designer library list [configs|templates] --workspace C:\mi-workspace [--json]
workflow-designer library import templates ConCuentoActual.zip --workspace C:\mi-workspace [--name Otro]
workflow-designer library export templates ConCuentoActual -o copia.zip --workspace C:\mi-workspace
workflow-designer library export configs default -o sin-claves.zip --strip --workspace C:\mi-workspace   # variables via stdout
workflow-designer library template show ConCuentoActual --workspace C:\mi-workspace [--json]    # parameters and requirements

# Inserts a template into the workflow of a zip and saves the package (rewritten in place, atomically)
workflow-designer library template instantiate ConCuentoActual --package pedido.zip --workspace C:\mi-workspace `
    --param rol=Writers --param promptSistema=Eres-un-revisor --prefix revisar [--after paso | --into switch/cases/si]

# Configurations: save a package's configuration to the library and apply a library one to a package
workflow-designer library config save [nombre] --from pedido.zip [--strip [--empty]] [--description "..."] [--overwrite] --workspace C:\mi-workspace
workflow-designer library config apply nombre --package pedido.zip [--mode replace|merge] --workspace C:\mi-workspace
workflow-designer library config import --source otro.zip --package pedido.zip [--mode merge|replace] --workspace C:\mi-workspace
```

### Master password and encrypted keys (`enc:v2`)

`--key-file <file>` (first line, without line end), `--key <text>` and the variable `WORKFLOW_DESIGNER_KEY` (priority in
that order: `--key` first) are accepted by `run`, `validate`, `resume`, `session turn`, `package rekey --from-v1` and `library *`, and
reach the Core as `WorkflowDesignerOptions.MasterKey`. They are never printed; `--key` warns on stderr that it stays in the history
and in the process list. The keys in `config.json` are encrypted with AES-256-GCM and a key derived from that password
(`enc:v2:`, specification §5): the zip can be moved to another machine and opened with the password.

- **Without a password** (or with a wrong one) a workflow with LLM steps can neither be validated nor run: exit code **2** and
  «falta la contraseña maestra (WORKFLOW_DESIGNER_KEY, --key-file o --key)» or «contraseña maestra incorrecta para este
  paquete» (`secrets_locked`, `wrong_master_key`). A **tampered** value (the password opens the package and that value does not) is
  exit code **1**, with the provider's name and without the value. A workflow without LLM steps (or tools) reads no key and runs
  without a password.
- **`package rekey <zip> --from-v1`** encrypts, with the given password, this user's `enc:v1` keys and the plain-text keys.
  **`--old-key-file` and `--new-key-file`** change the password (and bring the `enc:v1` keys along); with a wrong old password
  the zip does not change (exit code 2). A key that cannot be decrypted (an `enc:v1` from another user) is left as it is,
  named on stderr, and the command ends with 1. Without `-o` it rewrites the zip in place.
- **`package strip-secrets <zip|folder> -o <zip>`** leaves a copy without keys: each key, MCP header and MCP environment variable
  becomes `${WD_<SERVER>_<KEY>}` (or empty with `--empty`), and the `Secrets` section disappears. Via **stdout only the
  variables the recipient must define** go, one per line; the summary goes to stderr. `-o` is mandatory and cannot be the
  source itself (the original keeps its keys). To export without keys from an unpacked folder, it is the same command;
  `package pack` and `package export-yaml` do not touch secrets.

### Library: templates and configurations

Each item is a zip (`manifest.kind` = `config` or `template`) with the same limits and rules as a package; importing an
invalid one rejects it entirely (exit code 2). Everything is by copy: what is inserted or applied already belongs to the package and does not change if the
library changes. The commands that modify a package (`template instantiate`, `config apply`) open a working copy of the zip
in a temporary folder, make the changes, save with the Core's rules (they re-encrypt the keys with the package's salt if there is a password
and never write one in plain text) and replace the original zip atomically; they only rewrite it if something changed.

- **`template instantiate`** inserts the template's steps into the zip's `workflow.yaml`: **at the end of the root** unless
  `--after <stepId>` (right after that step, wherever it is in the list) or `--into <stepId>[/<container>[/<case>]]` (at the end
  of that container: `group`, `switch/cases/si`, `switch/default`; without a container the id is enough if the step has only one and it is a
  list). Parameters: `--param name=value` (repeatable) and/or `--params-json '{...}'`; the value is typed with the template's schema (a
  `string` parameter receives the text as is; an `integer`, `boolean`, list or object is read as
  JSON). `--prefix` prepends an instance prefix to the ids; colliding ids get `_2`, `_3`… The template's schemas and prompts are
  copied into the package, reused if an identical one already exists, or copied as `<name>_2` if there is a different one
  (stdout reports it). A value that does not match the parameters (exit code 2) writes nothing. Warnings (a role the package
  does not have, a resulting workflow that does not validate) go to stderr and do not change the exit code. If the package has `layout.json`, the
  new steps are placed below the existing ones (when the template includes positions); if not, none is created. The origin is noted
  in `manifest.templates`.
- Side effect of saving with the Core's rules: if there is a password (`--key`, `--key-file` or the variable), the `enc:v1` keys of the
  package become `enc:v2` when it is rewritten. The YAML is emitted again in the designer's format (the comments of the original YAML
  are not kept).
- **`config save [name] --from <zip>`** saves the package's `config.json` as `library/configs/<name>.zip` (by default, the
  file's name); `--strip` removes the keys (variables via stdout), `--overwrite` replaces an existing one.
  **`config apply <name> --package <zip>`**: `replace` (the default) leaves the package's configuration equal to the library's; `merge` adds the providers, roles and MCP servers that are missing and keeps the package's own in a conflict (it reports the count via stdout). The `enc:v2` keys are copied as they are (they open with the same password), and those that do not decrypt here are warned about on stderr.
  **`config import --source <other.zip> --package <zip>`**: the same as `config apply` but the source is the `config.json` of another package zip (providers, roles, Timeouts, Storage...), without going through the library; `merge` is the default. Keys are copied as stored (never in plaintext); the `enc:v2` ones open with the same master password. `--sections providers,roles,mcp,timeouts,storage,filetools,plugins:<Name>` imports only those sections (also on `config apply`; with `replace`, the rest of the package stays as it is; an unknown section is exit code 2) and `--list-sections` prints what the source has (`id<TAB>count<TAB>names`) and needs no `--package` (architecture §20.1).

### Data, workspace and temporary folders

- **`--data <dir>`**: folder for run data (suspended runs with a snapshot of the package, sessions,
  and the package's relative `Storage` directories in `<data>/packages/<id>/`). By default, `<workspace>/data` if `--workspace` is given and,
  otherwise, `%LOCALAPPDATA%\WorkflowDesigner\data` (`~/.local/share/WorkflowDesigner/data` outside Windows).
- **`--workspace <dir>`**: folder with `workflows/<name>.zip` (no path of the repository is assumed; to work on the web backend's default workspace pass
  `%USERPROFILE%\WorkflowDesigner\workspaces\default`, `~/WorkflowDesigner/workspaces/default` elsewhere: the CLI does not read the web's user settings); it is only needed for `run <name>` and to locate
  packages by name. Without it, the zips that the CLI imports for its sessions live in `<data>/workspace/workflows/`.
- **A zip passed to `session new`, `session turn --package` or `resume --package` is copied (byte for byte, same `id`) to the
  workspace's `workflows/`**: sessions run the *saved* package of the workspace, by `id`, the same as in the backend.
  If there is already one with that `id` and other bytes, it is replaced (with a note on stderr). A session whose package no longer exists
  is listed as orphaned (`(package gone)`) and asks for `--package <zip>` to continue.
- **Temporary folder**: `run x.zip` extracts the zip to `<data>/work/run-<id>/` (the Core does it) and deletes it when the
  run ends, whatever its outcome: success, failure, suspension, Ctrl+C or `--timeout`. A loose YAML with `--config` and
  `validate` use `%TEMP%\workflow-designer-cli\<guid>\`, which is deleted in a `finally`. When any command starts, the
  leftovers older than 24 hours in both locations are swept (in case a process died by force). `--source-dir` and
  `validate <folder>` work on a temporary copy of the folder (the Core creates empty `schemas/` and `prompts/` in which it
  opens): the user's folder is not touched.
- **MCP Stdio**: a package whose configuration starts local processes (`Mcp[].TransportType: Stdio`) announces it on stderr
  before running (`warning: this package starts the MCP server 'x' as a local process: ...`). The CLI does not ask:
  whoever launches it decides. `package info` shows it with its arguments (without the values of environment variables or
  headers, nor the query of a URL).
- **External commands (`ExecStep`)**: `run` and `validate` print one stderr line per `ExecStep` of the workflow, nested ones included
  (`warning: this package runs the external command 'x' (step 'go': 3 argument(s), 1 dynamic; sets A, B; inherits the whole environment)`), without the arguments'
  text, environment values or stdin. As with MCP, the CLI does not ask: whoever launches it decides, and `run`, `session turn` and `resume` mark the run as trusted
  for execution. The designer's policy still confines the working directory to the folders of `FileTools` (by default the process's working directory). `package
  info` lists each command (executable, arguments with how many are dynamic, working directory, environment variable **names**, inheritance; `exec` in `--json`).

### `run` options

| Option | Effect |
|---|---|
| `--data <dir>` / `--workspace <dir>` | See above |
| `--source-dir <folder>` | Runs a folder unpacked with `package unpack`, instead of the package (the two cannot be given together) |
| `--input <file.json>` / `--input-json '<json>'` | Input of the first step (not both at once) |
| `--config <config.json>` | Only with a loose YAML: its configuration. It is copied to a temporary folder with the plain-text keys encrypted for this user. `--schemas <dir>` and `--prompts <dir>` supply the `*.json` and `*.md` it needs. Without `--config`, an empty configuration. `--env` no longer exists and the error says so |
| `--context <file.json>` / `--conversation <id>` | Initial context `{ "metadata": {...}, "conversationId": "..." }`; `--conversation` wins |
| `--events text\|jsonl\|none` | `text` (default) on stderr; `jsonl` on stdout, with the result as the last line (`"type": "result"`); `none` |
| `--timeout <sec>` | Cancels the run after that time |

The final state (`runId`, `status`, `result`, `error`, `errorType`, `packageId`) goes to stdout as JSON; `errorType` (`Timeout`, `WorkflowTimeout`, `LlmHttp401`, `Exception:<Type>`...) is present on a failed run, and a text event that has one ends with it in parentheses. The `Timeouts` section of `config.json` (workflow, step and per-step-type limits in seconds, defaults 30 min and 5 min) applies to the CLI as to the backend; `--timeout` is a separate, outer limit that cancels the run. A flag that requires a value and does not
receive one is an error (it does not swallow the next flag). `session turn` waits for the turn to finish and prints its response
(a text as is; another value as JSON; with `--json`, the whole turn), with the events on stderr as in `run`.

A run that gets suspended ends with exit code 6 and explains on stderr how to resume it. To resume it from another
invocation, `Storage.Context` must be `file` in the package; with `memory`, `resume` fails with exit code 2 and a message that
says so. `resume` uses, from the suspended package, the snapshot of the YAML, schemas and prompts, and the **current
configuration** of the workspace's package with the same `id` (`--package` puts it there beforehand) or, if it does not exist, the one from the snapshot.

## Exit codes

| Code | Meaning |
|---|---|
| 0 | Valid / run completed |
| 1 | Validation failed (`validate`, `run`, `resume`, `session turn`; in `migrate`, some workflow could not be converted); an **altered** encrypted value; `package rekey` with keys that could not be decrypted; `plugin install` that failed; `plugin list` and `list-steps --strict` with problems; something refused by `plugin repo add <folder>` |
| 2 | Incorrect usage, file or folder not found, **zip or folder rejected as a package**, **master password missing or wrong** (`secrets_locked`, `wrong_master_key`), library name in use, invalid template parameters |
| 3 | The run failed |
| 4 | Cancelled with Ctrl+C |
| 5 | Cancelled by `--timeout` |
| 6 | Run suspended: a step waits for a response (`suspended`, `resume`) |
| 7 | `plugin install` without `--trust`: the plugin was shown, nothing was loaded or recorded |
| 70 | Internal error |

API keys, passwords and encrypted values are never printed: not in events, not in errors, not in the final state
(there are tests that search for them in everything that goes out via stdout and stderr). The package's configuration can contain
`${VARIABLE}` keys, in plain text (only in a loose YAML with `--config`), `enc:v2:` (master password, portable) or `enc:v1:`
of the OS user (DPAPI on Windows, `~/.config/WorkflowDesigner/secret.key` on other systems; they are migrated with `package rekey
--from-v1`), and they are decrypted in memory. A key encrypted by another user or machine makes the validation of a workflow with LLM steps fail
(exit code 1) with a message asking to re-enter it in the designer; workflows without LLM do not read it.

## Tests

```powershell
dotnet test Samples/WorkflowDesigner.Cli.Tests --no-restore
```

Argument parser, `validate`, `list-steps`, `run` with ScriptStep over zips and loose YAMLs (without LLM), suspension and
resumption, sessions, `package *` (also `rekey` and `strip-secrets`), the master password (priority order, without it, wrong one,
altered value, workflow without LLM, that nothing is printed), `library *` (import, export, templates inserted at the root, after a step
and inside a Switch case with the resulting YAML run without the library, typed parameters, schemas and prompts, saved and applied
configurations), `plugin *` (folders and NuGet packages, the two-step trust, `--file`, the local repository, that read-only commands write nothing), `migrate`, and the deletion of the temporary folders on success, failure, suspension,
cancellation (the `CancellationToken` that Ctrl+C activates in `Program`) and timeout. Each test invocation fails if it leaves anything in
the CLI's temporary folders. What is **not** tested: a real Ctrl+C against the process (the tests call
`CliApp.RunAsync` in the process itself with a cancelled token).

- **C# (`CSharpStep`, `csharp/shared.cs`, architecture §15)**: `package info` lists one `csharp:` line per step and one for the shared file (line count and the start of the SHA-256, never the code), `validate` compiles the unit (errors located on the workflow line, or on `csharp/shared.cs`) and `run`/`validate` print one stderr line per piece of C# (`warning: this package runs C# code in this process (step 'x': N line(s), sha256 …)`). `run` never asks. The emitted assembly is cached in `<data>/csharp-cache`.

## NuGet packages of a package (architecture §16)

A package declares NuGet packages in `manifest.requires.nuget` and pins them in `nuget.lock.json`. `package restore <package.zip | folder> [-o <package.zip>] [--nuget-source <folder|url>]... [--nuget-cache <dir>] [--force]` is the only command that resolves ranges: it writes the lock into the zip (or `-o`), or the lock file into the folder; with a lock that already matches it only fetches what the cache lacks, by the pinned hash (`--force` resolves again). `package info` lists the requirements and the lock (`nuget:` lines; `--json` has `nuget { status, requires, packages }`). `validate` reads the cache and never fetches, so an unrestored package does not validate («never restored»). `run` announces each package on stderr (`warning: this package loads NuGet package 'X' 1.0.0 into this process (sha512 …)`) and, being trusted by whoever launches it, fetches a missing locked package by its hash when a source is configured. Sources: `--nuget-source` (repeatable) and `WORKFLOW_DESIGNER_NUGET_SOURCES` (`;`-separated); the cache is `--nuget-cache` or `<data>/nuget` (`%LOCALAPPDATA%\WorkflowDesigner\data\nuget` for a throwaway host such as `validate`). The CLI reads the same user settings file as the web backend (`WORKFLOW_DESIGNER_SETTINGS` or `%LOCALAPPDATA%\WorkflowDesigner\settings.json`; it never writes it): the enabled sources of `nuget.sources` are added after `--nuget-source` and the environment variable, and `nuget.cacheDirectory` is the cache unless `--nuget-cache` is given (architecture §20.2). It never reads `nuget.config`; feeds with authentication are not supported.

## Plugins (architecture §25)

A plugin is what brings steps (and, optionally, tools, hooks and validators, response types, templates and settings) to the designer: a **NuGet package** or a **folder** (a
`dotnet publish` output with an optional `plugin.json`). One group, `plugin`, replaces the former `extension` and `steps` groups, and `--plugins` replaces `--extensions` (there
is no alias: an old command line is a usage error, exit 2). Loading a plugin executes its code, with no sandbox and the permissions of the process that runs a step of it, so the
CLI never loads what the user did not approve by hash: whoever launches it decides.

```powershell
workflow-designer plugin list [--plugins <dir>]... [--nuget-cache <dir>] [--data <dir>] [--workspace <dir>] [--json]
workflow-designer plugin info <id | folder | file.nupkg> [--json]
workflow-designer plugin install <id> [--version <v | range>] [--trust] [--nuget-source <folder|url>]... [--nuget-cache <dir>] [--data <dir>] [--workspace <dir>] [--json]
workflow-designer plugin install --file <x.nupkg> [--trust] [--nuget-source …]... [--nuget-cache <dir>] [--data <dir>] [--json]
workflow-designer plugin install --folder <dir> [--id <id>] [--trust] [--nuget-cache <dir>] [--data <dir>] [--json]
workflow-designer plugin remove <id> [--data <dir>] [--workspace <dir>] [--json]
workflow-designer plugin rescan [--plugins <dir>]... [--nuget-cache <dir>] [--data <dir>] [--workspace <dir>] [--json]
workflow-designer plugin verify <folder | file.nupkg>
workflow-designer plugin trust <id | folder> [--plugins <dir>]... [--nuget-cache <dir>] [--data <dir>] [--workspace <dir>] [--json]
workflow-designer plugin repo add <file.nupkg | folder> [--data <dir>] [--workspace <dir>] [--json]
workflow-designer plugin repo list [--data <dir>] [--workspace <dir>] [--json]
workflow-designer plugin repo remove <id> --version <v> [--data <dir>] [--workspace <dir>] [--json]
```

- **Where plugins come from.** Folder plugins are looked for in `--plugins <dir>` (repeatable; a folder of plugin folders, or one plugin folder), `WORKFLOW_DESIGNER_PLUGINS`
  (`;`-separated), `<workspace>/plugins` (with `--workspace`), `<workspace>/extensions` (the legacy root: its `extension.json` is read as `plugin.json`, warning `legacy-manifest`)
  and `<install dir>/plugins`. **Nothing found there is loaded before it is approved**: `plugin list` shows it as `PENDING-TRUST` with the exact command that approves it.
  NuGet plugins are resolved from the local repository `<data>/nuget-repo` (always a source, and only of the plugins), `--nuget-source` (repeatable),
  `WORKFLOW_DESIGNER_NUGET_SOURCES` and the user's settings file (§20.2); a source that is a UNC or `\\?\` path is refused. Without `--workspace` and `--data`, the repository
  is `%LOCALAPPDATA%\WorkflowDesigner\data\nuget-repo` and the recorded plugins are in that `data` folder (`~/.local/share/WorkflowDesigner/data` elsewhere).
- **Installing and trust.** `plugin install <id>` resolves the package and, without `--trust`, only **shows** what would be loaded (id, version, sha512, dependencies with hashes,
  assemblies, native libraries, what it contributes), loads and records nothing and exits **7**; with `--trust` it installs and prints the registered steps. `--version` is a version or a
  range, never floating; without it the highest version of that id in the local repository is used (usage error when there is none). `plugin install --file x.nupkg` does the same
  for a file: id and version come from its nuspec (never from the file name), the file is copied to the local repository first (with or without `--trust`: copying loads and records nothing) and
  the install runs from there. `plugin install --folder <dir>` (`--id` names a folder without manifest) and `plugin trust <id | folder>` approve a folder plugin: the hash is the whole tree's and
  the folder is used in place. `plugin trust` is the approval itself: it prints what it approved (hashes included); an id is looked up among the folders of the plugin roots. Only the
  plugin being installed or trusted is approved, never another one that is waiting or changed.
- **Listing and reading.** `plugin list` shows installed plugins (origin, hash, state `loaded`, `PENDING-TRUST`, `RESTART-REQUIRED` or `ERROR`, steps), the folders, the sources, the
  problems and the requests waiting for approval; exit 1 when a recorded plugin cannot load (a folder never approved is not a failure). `plugin rescan` lists only the folders of the roots
  that were never approved. `plugin info` describes a folder (hash, steps, hooks, private assemblies), a `.nupkg` (id, version, hash, dependencies) or an installed plugin (steps, tools, hooks,
  response types, settings); `plugin verify` is the author's check of a folder or a `.nupkg` (exit 1 on any problem). **None of these writes anything** (the tests compare the folders byte by byte).
- **The local repository.** `plugin repo add <file | folder>` validates each `.nupkg` before copying it (zip signature, a single `.nuspec` at the root, id and version read from it, size cap; a folder is
  imported file by file, exit 1 if one is refused) and installs nothing; `plugin repo list` shows its packages and the dependencies each one lacks; `plugin repo remove <id> --version <v>` removes
  one file (what is installed from it is not touched). A package that is already there with the same bytes is accepted (idempotent); other bytes under the same id and version are refused
  (`package_conflict`, exit 2: replacing a version is not supported). A package whose dependencies no source has fails at install with `nuget-not-found` naming the missing one.
- **Where it is used.** Installed plugins live in `<data>/plugins` (`--data`, as for `run`; `validate`, `list-steps` and `package info` take `--data` too, else the default data folder) and are
  loaded, without network, by `run`, `resume`, `session turn`, `validate`, `list-steps` and `package info` from the hash approved at install: a plugin whose content changed is reported on
  stderr and not loaded (`list-steps --strict` exits 1), and the workflow fails on the unknown step (`plugin_missing` names the plugin when the package requires it). `list-steps` marks each plugin step
  `(plugin Id)` (`--json`: `plugin { id, version, origin }`). `run` and `validate` announce on stderr each plugin a package uses (`warning: this package runs code of plugin 'X' 1.0.0 (folder) in this
  process (step(s) …; folder; sha512 …)`, and that it was found automatically when it was not given with `--plugins`); `package info` lists the plugins used and the state of each `requires.plugins`
  entry (`present`, `missing`, `version too low`, `different build`; `--json`: `plugins { used, requires }`).
- **Exit codes of the group**: 0 ok; 1 `install` that failed (collision, hash, resolution…), problems in `list`, something refused by `repo add <folder>`, an id not installed; 2 usage, a file that is
  not a package or conflicts with the repository, a folder that does not exist; **7** `install` without `--trust` (nothing loaded or recorded; repeat with `--trust`).

## JavaScript of a package (architecture §18)

`package info` lists the libraries (`scripts/<name>.js`, with line count and hash, never the code) and the host functions the package asks for, with
whether this host grants them (`--json`: `scripts { libraries, hostFunctions }`); `validate` checks `uses`/`allow` and the syntax of every script and
library and announces them on stderr; `run` announces them too and, as it always trusts the package it is given, grants what the package asks for **and**
the host allows (`config.get` reads the `Script.Config` of the package's `config.json`). `run --script-root <dir>` (repeatable) is the only way a script
reads a file (`file.readText`, `file.exists`); without it those functions fail.
