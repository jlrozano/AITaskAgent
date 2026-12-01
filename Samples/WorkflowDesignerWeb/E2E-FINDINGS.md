# E2E findings: real browser against the real backend (2026-10-18)

First verification of the designer (Core, Web, CLI, frontend of P1, P2, P3) in a real Chromium (Playwright) against a real
backend on port 5191, with the SPA built to a temporary folder and a COPY of the example workspace plus the packages
seeded by code (`hello-script`, `greet-llm`, `ask-and-continue`). No real LLM or MCP server was used: ScriptStep,
SuspendStep and a fake key `sk-FAKE-...` with a test master password. Screenshots (not in the repo):
the session scratchpad (outside the repository)
(`01*` start and migration, `02*` create/edit, `03*` run, `04*` trust, `05*` package menu, `06*` conflict and recovery, `07*` lock,
`08*` configuration and library, `09*` templates, `10*` suspension and session, `11*` drag, themes and widths, `v*` re-checks after the fixes).

## Flows verified in the browser

| # | Flow | Result |
|---|---|---|
| 1 | Start, package list, migration banner | passes. A legacy workspace (`environment.json` + `workflows/x.yaml`) shows the banner, the dialog lists what is converted, «Migrar ahora» creates `old-one.zip`, `library/configs/default.zip` and `legacy/<date>/` |
| 2 | Create an empty package, add ScriptSteps from the palette, edit properties, Ctrl+S, reload, reopen | passes (the page reopens the last package; the saved script and `timeoutMs` come back) |
| 3 | Run `hello-script` | passes (nodes turn green, events, result) |
| 4 | Trust of a foreign package (`advanced-story`, FileTools folder) | the dialog looks right and lists the folder. «Confiar y ejecutar» was NOT pressed: the package has LLM steps and the machine may have real provider keys in its environment |
| 5 | Save as, rename, export zip (with and without keys, variables dialog), export YAML, import zip (name prefilled), delete | passes. The stripped zip has no `enc:` and `${WD_FAKEPROV_APIKEY}`; the zip with keys has `enc:v2:` and no plaintext |
| 6 | 409 conflict (zip edited outside) and orphan working copy | passes: the 409 dialog offers reload / save as / overwrite, overwrite works; killing only the backend and reopening offers «Recuperar los cambios» and recovers the provider added to the configuration |
| 7 | Padlock | passes: first save of a key opens the set-password dialog (mismatch disables the button), `enc:v2` on disk, lock, banner «Claves bloqueadas», wrong password message (422), unlock, validate with locked keys offers «Desbloquear claves…», export without keys |
| 8 | Configuration view and library | passes: add provider and role, save as configuration (with keys), library list and editor, apply (replace, with its warnings dialog), new from configuration. «Combinar» (merge) was not exercised in the browser |
| 9 | Templates | passes: Shift+click range, «Guardar como plantilla…» with a context-key parameter, palette section, library detail with parameters table and preview (light and dark), insert twice into two Switch cases plus a third with prefix `rev` (`ScriptStep_1_2`, `rev_ScriptStep_1`), exported YAML has no `${{`, one Undo reverts one insertion |
| 10 | Suspension, resume and chat on `ask-and-continue` | passes (single run and session; two turns) |
| 11 | Dragging, Supr on an edge, themes, widths | see findings; Supr on an edge shows the «las flechas no se borran» notice |

## Findings

Severity: high (loses work or blocks a flow), medium (visible defect with a workaround), low (cosmetic or rough edge).

### Fixed

| ID | Severity | Finding | Fix |
|---|---|---|---|
| E01 | medium | A package created from «Nuevo» has `DefaultRole: "default"` and no roles. The frontend validator treated that as an error (`default-role-unknown`), so the configuration could not be saved, and the toast only said «Corrige los errores marcados» with nothing marked | `default-role-unknown` is a warning when there are no roles; the toast now carries the first error message (`environmentValidation.ts`, `useEnvironmentEditor.ts`) |
| E02 | medium | Header overflowed horizontally below ≈1185 px (the theme button was cut at 1100 px), the title wrapped in three lines and «Sin errores locales» in three | `.app-header` wraps in two rows, nowrap brand and status, the menu no longer wraps inside itself; verified 1440, 1280, 1100 and 760 px, no horizontal scroll (`app.css`, `workflows.css`) |
| E03 | medium | `fitView` zoomed one or two steps up to 200 %, and that viewport was saved in `layout.json`, so reopening the package showed two giant nodes and the rest offscreen | `fitViewOptions` with `maxZoom: 1` and the same options in «Ajustar vista» (`FIT_OPTIONS` in `canvasModel.ts`). Layouts already saved with a big zoom keep it until «Ajustar vista» |
| E04 | medium | A step dropped from the palette, or a node dragged, over other first-level steps landed on top of them (known item of `PENDIENTES.md`) | `avoidOverlap` in `domain/placement.ts`: at first level it drops below the lowest step when it would overlap; inside containers and lanes it stays where it is dropped. Verified with real drag and drop |
| E05 | medium | Window ≈760 px: the run panel left ≈170 px to the result and the minimap covered a step | container query stacks the two columns under 640 px (`runs.css`); the minimap is 150×100 |
| E06 | low | `GET /packages/{id}/tools` was requested for an untrusted package: two 403 errors in the console at start (the first package opens by default) | `ToolsProvider` does not ask while the package is untrusted (`state/tools.tsx`) |
| E07 | low | Provider form: inputs of fields without a hint were pushed down against those with a hint (grid stretch) | `.ui-field { align-content: start }` |
| E08 | low | Validator, title status and Undo/Redo of the designer showed in Configuration and Library | only in the designer view (`AppHeader.tsx`) |
| E09 | low | `hello-script` logged «greeting undefined»: its first step reads `input.name` and the default input of the run box is `{ "text": "hola" }` | the seeded script takes `input.name \|\| input.text \|\| "world"` (`SampleWorkspace.cs`) |
| E10 | low | «Claves bloqueadas: el proveedor 'x' está cifrada…» (gender) | wording «…usa una clave cifrada con la contraseña maestra…» (`SecretProtection.cs`) |
| E11 | low | `ValidationIndicator` and the CLI told «keys locked» / «wrong password» in `validate` by searching the message text | see D2 |

### Known defects closed on request

| ID | Finding | Fix |
|---|---|---|
| D1 | `PUT /api/library/templates/{n}` replaced everything and `GET` returns only names of schemas and prompts: saving from the editor dropped the resources, and the dialog needed an «Entiendo que guardar descarta…» checkbox | `TemplateContent.Schemas` and `Prompts` are nullable: not sent = kept on a replace (empty on a create); sent = exactly those (an empty object removes them). The frontend no longer sends them nor shows the checkbox; the mock behaves the same. Tests: `Replacing_a_template_without_sending_resources…` (Core), `A_put_without_schemas_and_prompts_keeps…` (Web), `TemplatesTab.test.tsx` |
| D2 | CLI and frontend told `secrets_locked` / `wrong_master_key` in `validate` by the text of the message | `WorkflowError` has a `Code` (JSON `code`, omitted when null). The validator and the run path fill it from `ApiKeyDecryptionException.Code`. `ValidateCommand` and `ValidationIndicator` decide on the code; `mergeValidationErrors` keeps it. Tests assert the code (Core `SecretsV2Tests`, Web `SecretsEndpointTests`) |
| D3 | `PackageStore.OpenFolder` created `schemas/` and `prompts/` in the user's folder | `WorkspaceStore(root, readOnly, createFolders)`; `OpenFolder` passes `false`, so nothing is created; `LoadSchemasAsync` skips a missing `schemas/`. Test: `A_source_folder_runs_as_it_is_and_is_left_in_place` asserts both folders are absent |
| D4 | `migrate --dry-run` left empty `workflows/`, `data/work` (and library folders) behind in an empty workspace | `MigrateCommand` removes the folders it created when they hold no file after a dry run. Test: `A_dry_run_over_a_folder_with_only_an_environment_json_creates_no_folder`. (The server still creates them at start, by design) |
| D5 | `EnvironmentPanel.realEnvironment` test skipped (no `environment.json`) | now reads `workspace-src/advanced-story/config.json` (3 providers, 8 roles, Storage, FileTools, Mcp); it runs and passes |
| D6 | `A_working_copy_with_unsaved_changes_is_offered_after_a_restart…` failed once | NOT reproduced: 15/15 alone and 3 full runs pass. Probable cause (not proven): `PackageStore.Dispose` decided «no differences» when reading the working copy hit an IO error (a file in use) and deleted it, so no orphan existed. `Dispose` now keeps a working copy it could not compare (`DiffersFrom(..., keepWhenUnreadable: true)`) |

### Open

| ID | Severity | Finding |
|---|---|---|
| O1 | low | «Exportar sin claves…» downloads `<name>.zip`, the same name as the export with keys, so one overwrites the other in Downloads. The name is part of the tested contract (`fileName` in the JSON export); a `-sin-claves` suffix needs a decision |
| O2 | low | The bottom panel (run, events, chat) is short on a 900 px window; there is a resize handle but the session transcript is only a few lines high until it is dragged |
| O3 | low | One run showed «La ejecución no ha terminado o no devolvió resultado» in the Result tab right after a resume although every node was green; not reproduced in six more attempts (the API returns the result). Possible race between the end of the stream and the fetch of the run |
| O4 | low | Selection of a range of siblings (Shift+click) is visible only by a thin blue border; the toolbar button label does not say how many are selected |
| O5 | low | The minimap still covers part of the lower-right corner at narrow widths (smaller now, not removed) |
| O6 | low | Merge mode of «Aplicar configuración…» and «Confiar y ejecutar» were not exercised in the browser |
| O7 | info | `fitView` pads the top by the same amount as the others: the first node can sit under the canvas toolbar |
| O8 | info | Dragging a first-level node only moves it, never its order (known); after a drop below the last step the arrow crosses the nodes until «Ordenar» |

## Decisions

- **Template resources on PUT**: «not sent = keep» was chosen over making `GET` return the texts, because the editor edits only
  description and parameters and the texts can be large; the editor of template content (RF-25) can still send both maps.
- **`WorkflowError.Code` is the last positional parameter**, so every existing call site compiles; `Code` is serialized as `code` and
  omitted when null. Hosts must never branch on `Message`.
- **`default-role-unknown` becomes a warning only when there are no roles**; with roles and an unknown default it stays an error.
- **Overlap avoidance only at first level**: in containers and lanes the step stays where it is dropped (the header and the list bound it).
- **`OpenFolder` never creates folders in a folder it does not own**; owned extractions keep creating them.
- **Not touched**: framework (`AITaskAgent.*`, `FileTools`, `McpIntegration`, `Tests/`), and the documents under translation
  (`architecture.md`, `PENDIENTES.md`, `RETOMAR.md`, `docs/RETOMAR.md`, `features/README.md`). The coordinator should add to
  `architecture.md` «Desviaciones» the `Code` field of `WorkflowError`, the optional `schemas`/`prompts` of `PUT /library/templates/{n}`,
  and remove the three `PENDIENTES.md` items fixed here (validate by text, template resources, narrow window / overlapping drops).

## Tests after the fixes

| Suite | Result |
|---|---|
| `Samples/WorkflowDesigner.Core.Tests` | 361/361 |
| `Samples/WorkflowDesignerWeb.Tests` | 239/239 |
| `Samples/WorkflowDesigner.Cli.Tests` | 133/133 |
| `ClientApp` Vitest | 654/654 (76 files) |
| `ClientApp` `tsc -b --noEmit` | no errors |
