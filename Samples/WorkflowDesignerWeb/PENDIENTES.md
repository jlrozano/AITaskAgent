# Pending items for the visual workflow designer

> To resume: `RETOMAR.md` (single entry point, ordered backlog) and `PACKAGES-AND-TEMPLATES-SPEC.md`
> (zip packages, per-workflow configuration, portable encryption, library and templates). This file keeps the detail of the
> loose defects and improvements that `RETOMAR.md` §4 (P4) only summarizes.

State at 2026-10-18, at the end of the first build. Contracts and deviations are in
`docs/designer/architecture.md` and `docs/designer/core-api.md`. Each item says whether it has been seen running or whether it is
an inference.

## Code of the code steps: log, progress, check and help (2026-11-17)

Context: `RETOMAR.md` §0 (entry «CODE STEPS», 2026-11-17) and `docs/designer/architecture.md` §14.8, §18.9. All of this is uncommitted. Backend seen in tests only
(`StepCodeTests`, `StepCodeCheckEndpointTests`, `ScriptProgressTests`, `StepCallProgressTests`); not seen in a browser.

Open decisions (waiting for the owner):
- **Should a JavaScript validator or hook have `progress`, and should its `console.*` reach the run viewer?** Today `progress` exists only in the code of a
  `ScriptStep` (`ScriptRunner.cs`, the `kind === 'step'` block of the bootstrap). A validator's or hook's `console.*` is written under the logger category of the step
  it belongs to (`JsFunctionCall.cs:47`), and `RunLogForwarder` forwards only the `ScriptStep` category and `CSharpStep.<id>`: a JavaScript validator of an `LlmStep`
  logs nowhere the designer shows. The same holds for a C# hook or validator (they have no `call`).
- **The failure line of a step.** A failing `ScriptStep` leaves, besides its `step.completed`, a `log` event of level `error` with the whole message and **no
  `stepId`** (`ScriptStep.Fail` logs under the forwarded category without a `Step` value, `ScriptStep.cs`). A failing `CSharpStep` leaves none (it logs under
  `AITaskAgent.CSharp.CSharpStep`, not forwarded). Either attribute the script's line and add the C# one, or drop the script's (the `step.completed` already carries the
  error). Left as it was.
- **`step.progress` carries no `stepPath` and drops `Metadata`** (`RunEventMapper.cs`, the `StepProgressEvent` case): inside a loop or a parallel branch the event names
  the step, not the iteration. Adding the path needs the framework to put it on the event (a `StepProgressEvent` has none).

Known limits:
- `POST …/code/check-step` does not read the workflow: the JavaScript hints (`require` or `host.x.y(` not declared, unknown names) are added only when the request
  carries the step's `uses` (and `allow`), which the frontend does not send today; the C# check compiles the body over the **saved** `csharp/shared.cs` (a shared file
  being edited in another dialog is not seen) and without the other `CSharpStep`s.
- `POST …/code/check` (libraries) still reports, for an error on the **first line** of a library, the column counted with the function header the worker wraps it in
  (38 characters too many; read in the code, `ScriptBundle.MapLocations` plus `CodeCompletion.PositionIn`, not reproduced in a test): it reads the position from the
  message (`PackageScripts.CheckLibraryAsync`). `ScriptSyntaxIssue.Column` (new) already gives the column
  of the item's own text; the route was left unchanged because it was not part of this work.
- A script cannot see the attempt number (`function (input, context)` has no third argument), unlike C# (`call.Attempt`, `call.LastResult`).
- Nothing bounds how many `log`/`progress` messages one call sends beyond its `timeoutMs`; the run keeps the last `MaxEventsPerRun` events (20 000 by default).
- `call.Progress` (the synchronous form) waits for the event channel; the framework's channel never waits, a custom one that does would block the step's thread
  meanwhile (`ProgressAsync` is the form to `await`).
- `ScriptIsolationTests.A_long_native_call_is_stopped_by_the_timeout_and_the_worker_is_gone` failed once in five full runs of `AITaskAgent.Extensions.Script.Tests`
  during this work (the error did not name the 500 ms limit; it ended in about 1 s instead of the usual 2.9 s) and passed in the other four and three times on its
  own. The script of that test does not call `progress`; the cause was not determined (inferred: the heap sampler tripping before the timer).
- Help topics: left out because they could not be verified in code — what the run panel shows for each run event beyond the `step.progress` text
  («mensaje · actual/total», `features/runs/eventFilter.ts`), the designer screens where `uses`, `allow`, the host functions of the package and the NuGet packages are
  edited, and what happens to a C# body that ignores cancellation after the step's time limit.

## Providers describe themselves: known limits and open decisions (2026-11-17)

Context: `RETOMAR.md` §0 (entry 2026-11-17) and `docs/designer/architecture.md` §13.2 item 5. All of this is uncommitted.

Open decisions (waiting for the owner):
- **Should `openai` require `BaseUrl` again?** `OpenAILlmService.Describe` declares `BaseUrl` optional with the default `https://api.openai.com/v1` (`OpenAILlmService.cs:146`, `:155`), and `openai-responses` does the same. A
  provider of an OpenAI-compatible third party (Groq, NVIDIA, LM Studio) that forgets `BaseUrl` is therefore not refused: it talks to `api.openai.com` and sends its key there. The alternative is `required: true` for
  `openai` (then only the real OpenAI would have to write the URL).
- **Should provider-specific inference win over `RoleDefaults`?** Today the precedence is provider < `RoleDefaults` < role (`LlmProviderSchemaBinder.WithRoleDefaults`, `BaseLlmStep.MergeOptions`): a
  `RoleDefaults` value overrides the same key set on a provider. The alternative is RoleDefaults < provider < role.

Known limits:
- A service registered only by the host (not in `EngineServices.KnownLlmServices`, which has `openai`, `openrouter`, `azure-openai`, `gemini`, `claude-code`) is validated with the generic schema (`BaseUrl` required, no listing).
  This includes `openai-responses`, `azure-openai-responses` and `ollama`, which have a schema in the framework but are not registered by the Core.
- The provider secret is still `ApiKey` by name: an `x-secret` on an inference option would not be encrypted or masked by the backend (`ConfigStore` only handles the provider's `ApiKey`).
- The `Inference` of roles and providers is not type-validated by the backend (only `RoleDefaults` is, `LlmConfigValidation.ValidateRoleDefaults`).
- `RoleDefaults` travels with the `roles` section on library import (`Library/ConfigSections.cs:17`, `Library/LibraryStore.cs:846`): it cannot be imported on its own.
- Step-scoped inference (`x-scope: step`) is not a declarative property and the inspector does not render it; the only mechanism is the step's `configureRequest` hook.
- Frontend (`features/environment/`): the schema fields are labelled with the schema key (`Temperature`, `reasoning_effort`...), without a Spanish label; a secret option (`x-secret`) other than `ApiKey` shows as a
  password input but is stored in clear, because the backend only encrypts `ApiKey`; the listings are kept in memory per provider (`useProviderListings.tsx`) and are dropped on a page refresh; with free entry
  (`allowsCustomModel`), Enter picks the first filtered match and the typed text needs the explicit «Usar «texto»» option (`shared/ui/Combobox.tsx`); the UI has not been seen in a browser (tests only).

## `selectConversation` and the synchronous slots in JavaScript (2026-10-24)

Built and tested (contract: `docs/designer/architecture.md` §14.3, §14.4 R2, §18.8 «Synchronous slots»; protocol 5 unchanged). What remains C#-only and
why, and what is open:

- **C#-only: `onConversationCreated`, and only it.** Its argument is the `ConversationContext` the step will use, which a C# hook changes in place
  through its methods (add messages, bookmarks); a JSON copy plus a patch cannot reproduce that faithfully. Deciding the conversation from JavaScript is
  `selectConversation`. Every other slot of `StepHooks`/`LlmStepHooks` takes JavaScript (checked by reflection in `ScriptHookTests` and `HookDocsTests`).
- **Completed events of a host's own type are read-only in JavaScript.** Only the framework's `StepCompletedEvent` can be rebuilt (`with`); any other
  `IStepCompletedEvent` refuses the write (the hook fails, logged and ignored like any `enrich*` failure). No such type exists in the repository today.
- **A synchronous JavaScript hook blocks a thread-pool thread** while it waits (bounded by `TimeoutMs` + 2 s + 10 s). Not measured under many parallel
  branches with synchronous JavaScript hooks (thread-pool growth); the run's calls are serialized anyway.
- **The extra 10 s of the bounded wait (`JsHook.SyncSlackMs`) is a constant**, not an option. Make it configurable only if a real case needs it.
- **`StatelessTemplateLlmStep` + `selectConversation: true`**: the round uses the shared history, but the step's `SaveStateAsync` still saves its own
  fresh conversation for a suspension. Not changed (C#-only step, not in the designer's catalog).
- **Not seen in a browser**: the switch, stubs and help of the new/opened slots are checked by Vitest and the Web endpoint test only; `wwwroot` not
  rebuilt.

## Hook code dialog: editable from the start, docked help, «Comprobar» (2026-10-24)

Built and tested (contract: `docs/designer/architecture.md` §14.7 «The code dialog since 2026-10-24»; route in `core-api.md` «Code editor»). Open:

- **Read-only package: no unlocking action.** The notice says who holds it and to reopen the package; there is no «Guardar una copia editable» because
  `save-as` from a read-only session was not checked (the client keeps `readOnly` after `savedAs`, `packagesReducer.ts` `case 'savedAs'`). Decide whether to add one.
- **«Comprobar» checks `shared.cs` without the `CSharpStep` bodies** (they do not declare hooks); a change in `shared.cs` that breaks a step body shows up only on
  «Validar». The JavaScript check uses the bundle of all the run catalog's libraries (another broken library is a warning with its file).
- **The existing-stub detection is by name** (`<IdDelStep>_<Slot>` plus an optional number, with the slot's argument type): a stub renamed by hand is not found
  and a new one is inserted.
- **The library selector of a new JavaScript function is disabled once the text is edited** (moving it would drop the edits); save or cancel to change it.
- **The trust dialog opened from «Confiar…» says «Confiar y ejecutar»** (its text is the run's); here it only unlocks editing. Not changed.
- **Not seen against the user's backend on 5190** (seen against a scratch backend on 5193 with a temporary workspace and Vite on 5196); `wwwroot` not rebuilt.

## Hooks without `next`, JavaScript hooks, validator stubs and help (2026-10-23, after the JS validators)

Built and tested (contract: `docs/designer/architecture.md` §14.6, §14.7, §18.8; script protocol 5). Not done / open:

- **The language of a free slot is not remembered**: the name is the choice (`js:…`), so a slot without a hook starts in C# every time the inspector is
  opened; switching to JS only changes what the row offers until something is bound.
- **The help is in Spanish only and is not versioned per plugin**: a plugin's own `StepHooks` subtype (a new slot) gets a topic name
  (`hook.<slot>`) but no Markdown, so its «Ayuda» shows «No se pudo leer la ayuda: …». The slot table of `HookDocs` (short meanings) also needs an entry for
  each new member; `HookDocsTests` fails until it has one (by design).
- **JavaScript completion of `args.result` / `args.input` uses the step's own `outputSchema` / `inputSchema` only**: an `LlmStep` whose output type comes
  from a `[ResponseType]` class of the unit, or a step without a schema, completes nothing after `args.result.` (no type inference from the previous step).
- **The dialog edits the whole library** (`scripts/<lib>.js`), like the C# one edits the whole `shared.cs`; there is no per-function view.
- **`delete args.result`** throws (assign `null` instead); deleting a property *inside* a writable member works and is part of the patch.
- **C# completion documentation comes from the framework's XML files** (`<assembly>.xml` beside each reference): the runtime's own assemblies ship none in a
  runtime without an SDK, so `string.`, `Task.`… show signatures without summaries.
- **Not seen in a browser against the backend on 5190**, and `wwwroot` not rebuilt (`npm run build`, the user's step). The «El editor avanzado no se pudo
  cargar» notice exists now: if it appears after rebuilding, the reason is in the browser console.
- `HookSlot.Signature` (framework) now shows the after form for the four around slots; hosts that displayed it get the new text (the delegate property did not
  change).

## JavaScript validators and script objects (2026-10-23)

Built and tested (contract: `docs/designer/architecture.md` §18.7; framework additions `IValidatorFactory`, validators naming an `IPipelineRunHook`,
`IExtensionBuilder.AddScriptObject`, `RegisteredScriptObject`, `ExtensionKinds.ScriptObject/ScriptLibrary`; script protocol 4). Not done / open:

- ~~**Hooks in JavaScript** (`hooks:` slots): not built (decided as a later round).~~ Built 2026-10-23 (§18.8, entry above).
- Validator calls of one run are serialized with the ScriptStep calls (one V8 isolate per run), so validators of parallel branches do not run JavaScript at the
  same time; a runaway validator holds the others at most its `TimeoutMs` (2000 by default) plus the 2 s grace.
- A JavaScript validator cannot be asynchronous (a returned `Promise` is «another shape»: the step fails). It may call every script object method and nothing else:
  the generic host functions (`config.get`, `file.*`, a host's `DelegateHostFunction`) are not offered to validators (no YAML place to declare an `allow`).
- Listing what a library exports runs its top-level code once per run start (in the worker, 10 s, the run's heap cap, no host function, logs dropped): a library
  whose top level calls `host.*` cannot be listed and its validators fail the run at start.
- The plugins' `js/` files are read once per loaded plugin version and kept in memory; they are covered by the trust hash at approval (folder tree hash; for a
  `.nupkg`, entries checked against the package on load), but a file changed on disk after approval is not re-verified until the plugin is reloaded (the same
  limit as the plugin's own executables, architecture §25.4).
- A library name shared by two sources (package and plugin, two plugins) makes the run's catalog fail to build; validation reports it (`script_catalog`), the
  run fails with the catalog's message. No namespacing of plugin library names.
- `ExamplePlugin` was not changed: the end-to-end tests use a plugin compiled in the test (`JsValidatorDesignerTests`, folder) and the NuGet test packs
  `plugin/js/` (`PluginNupkgFolderTests`); there is no designer-level end-to-end run of a `.nupkg` plugin's `js/` library (its folder is the same
  `PluginContext.Folder` the designer reads for a folder plugin).
- Not seen against the user's backend on 5190 nor in a browser; `wwwroot` not rebuilt (`npm run build` needed for 5190).
- Linux: not run (as the rest of the worker).

## ScriptStep: one compile per run (2026-10-23)

Built and tested (contract: `docs/designer/architecture.md` §18.6; framework addition `IPipelineRunHook`/`IPipelineRunHookProvider`). Open:

- Not seen in the designer against the user's backend on 5190 (not restarted): a compile error now arrives as an exception of `ExecuteAsync`
  («The JavaScript of this run does not compile, so no step was run: …»), which `RunManager` turns into a failed run with that message (inferred from
  `RunManager.cs` `catch (Exception ex)`; not seen in the browser). The run view shows no step as failed in that case, only the run.
- Script calls of one run are serialized (one V8 isolate): parallel branches do not run JavaScript at the same time; a hang holds the others at most its
  `timeoutMs` + 2 s. A pool of workers per run would lift it at the cost of one compile per worker; not built.
- The process memory limit and the `ArrayBuffer` cap are those of the largest `maxHeapMb` of the run, not of each step (the heap soft cap stays per call).
- A run that only reaches its scripts in a branch never taken still pays the start-up and the compile (≈ 0.4 s).
- Steps the run cannot see in advance (a `nextStep` child, the target of a programmatic `SwitchStep<T>`, children of composite steps of other extensions)
  still get one worker per call.
- Linux: the memory watchdog path is still not run; the per-call heap baseline (full GC + committed baseline) was measured on Windows only.
- `docs/ARCHITECTURE-v2.md` (YAML section) still says «`ScriptStep` runs in the host process…»: stale since the worker (commit bcd9987), not touched here.

## Code editor and language choice (2026-10-23)

Built and tested (contract: `docs/designer/architecture.md` §8.2 and «Deviations and backend of the code editor»; routes: `core-api.md` «Code editor»). Open:

- ~~Open question: hooks and validators in JavaScript.~~ **Decided and built 2026-10-23** (see «JavaScript validators and script objects» above): validators and
  result validators in JavaScript run in the run's worker (one per run, not one per attempt) with facades over JSON; JavaScript hooks are a later round.
- Not seen against the user's backend on 5190: Roslyn completion from the browser (tested by `CodeEndpointTests` and in the mock UI only), `wwwroot` not rebuilt.
- C# highlighting is lexical (`@codemirror/legacy-modes` clike): no semantic colouring, no hover tooltips; documentation is shown only in the completion list
  (`info`). A hover provider over Roslyn (`QuickInfo`) would need another route.
- The first time CodeMirror loads inside `HookCodeDialog`, the caret on the hook's method may be set on the fallback textarea just before the editor replaces it
  (the handover keeps the caret only when the textarea had the focus); later openings use the cached editor.
- `ResponseEditor` (suspension response, JSON or text), the read-only `YamlView` and the chat box keep their plain controls on purpose.
- The mock API returns no Roslyn symbols (`mockCompleteCode`), so `?mock=1` shows only the static C# list.
- Rollup now emits a shared chunk named after `hookStub` (75 KB) next to `index`; it is loaded at start like before (no behaviour change), only the file names moved.

## Findings from verification with the linear root (2026-10-18)

Seen in a real browser (Playwright) against the backend. What follows is what P1d (2026-10-18) has not closed; what was done
(focus on click on an edge, palette with a nested step, server `warnings`) is in «Deviations» of `architecture.md`.

- ~~A newly created `SwitchStep`, with `cases: {}`, does not paint lanes (nor `default`) until a case is added~~: fixed on
  2026-10-18 (P3b): `LayoutBuilder.measure` treated the only slot (the declared `default`) as a body without a lane; it now paints
  the lane if the step declares more containers. Tested in jsdom (`WorkflowCanvas.test.tsx`); the look, by eye in a browser.
- ~~A step dropped on the canvas lands on top of other nodes until «Ordenar» is pressed~~: gone on 2026-10-20 (a dropped box is moved off its neighbours, nothing
  can overlap). The `dependsOn` notice may still partially cover the first node.
- `BreakStep`, `LoopStep` and `ScriptStep` created from the palette come out without their mandatory properties (e.g. `script`), and
  the YAML leaves them empty without the local indicator warning. **Not done**: the catalog marks as mandatory properties that have a
  default value (see «Known defects»), so a local warning would give false positives, and local errors block running. First the catalog
  must be fixed (`required` only without a default), or local validation needs a «warning» level.
- The backend catalog still declares `structural: ['dependsOn']` and `required: [maxRetries]` on `BreakStep`; the frontend ignores
  the first (it belongs to the Core).
- Dragging a root step only changes its position, not the order (order is changed by connecting or with move up/down); any reorder
  re-lays out the root steps and loses manual positions.
- Untested: `ParallelStep` from the UI, reordering by dragging the node itself, `?mock=1`, the native `beforeunload`, and, after P1d,
  focus on clicking an edge (`tabIndex={-1}` was applied to the canvas section and `focus()` to `onEdgeClick`; jsdom does not paint
  edges, so it is only checked in a browser).

## Proposals awaiting a decision

None. (The Delphi-style property panel was done on 2026-10-19: `PropertyGrid` / `HooksGrid`, see `RETOMAR.md`.)

## Pending after the inspector grids and multiple selection (2026-10-19)

Contract and what was verified in the browser: `docs/designer/architecture.md` §8.1.

- **Host references of the unit: resolved (2026-10-20).** `UnitLoadContext` defers shared assemblies to the host (`CSharpCompileOptions.IsSharedAssembly`), the `.host.dll` copy is gone, and the user can add shared assemblies in `settings.json` (`sharedAssemblies`). Open: no UI for that setting (edit the file, restart); not covered by a test with a real extra package.
- **The hook code dialog edits the whole `shared.cs`** (one `CodeArea`, no per-method view) and normalises nothing: CRLF files keep their
  line ends on insert, the textarea shows LF. A long unit makes the dialog long; a method-level editor was not asked for.
- **A JSON / map / list editor in a dialog drops an invalid draft on Cancelar and blocks Aceptar while it is invalid**: intended, but the
  dialog gives no «descartar el borrador» hint beyond the disabled button's tooltip.
- **«Añadir sin reemplazar» in mixed hook lists**: with several steps whose `validators` / `resultValidators` differ, the cell shows
  «(varios valores)» and editing it starts from an empty list and REPLACES the list of every step; there is no way to append one
  name to each step's own list.
- **Delegate variance in the signature filter**: `HooksGrid` offers a hook in a slot only if the signature text is equal; the server
  also accepts compatible delegates (`HookRegistry.TryGet` with `IsInstanceOfType`), and those hooks are not offered.
- **«Guardar como plantilla» with a Ctrl+click set** saves only the primary step (the template flow reads the Shift range, not
  `selectedIds`).
- **Supr does not delete a group**: with several steps selected it only deletes the primary one.

## Findings from the sessions chat verification (2026-10-18)

- Narrow window (≈760 px wide): horizontal overflow, «Tema:» clipped in the header, minimap too large over
  the canvas, and the run panel very compressed (the statistics column takes the width). Not fixed: it is only CSS and cannot be
  verified without a browser; the header has gained the package title, «Más» and the lock, so it should be reviewed at the same time.
- With the window at ≈1250 px height, the Result panel is still tight and scrolls a few pixels.
- After «Enviar», the message box keeps the text instead of emptying. Not reproduced in jsdom: in text mode
  the box empties when the server accepts the turn (`MessageBox`); in JSON mode it keeps the JSON on purpose. It needs to be seen in a browser.
- The message for a turn interrupted by a restart comes out in English («Interrupted by a restart…»). It is Core text (`Sessions`),
  outside `ClientApp`.
- The session list shows repeated titles that are only told apart by the time (`sessionOptionLabel`). Not touched: which datum
  distinguishes them best (turns, first sentence, number) is decided by seeing it.
- Sessions of a deleted package stay `orphaned`, and no view lists them (`GET /sessions?package=` only returns those of the open package).
- Untested: `advanced-story` run (needs an LLM), suspension inside `ParallelStep`, the CLI `session …` outside its tests, trimming of
  the history at 32,000 characters, and two tabs sending to the same session (409).

## Untested

- `LlmStep` with a real LLM (everything was tested with `ScriptStep` and LLM doubles). The real OpenAI and Gemini registration in
  `WorkflowDesigner.Core` was inferred from how CodebaseAnalysis does it, and streaming was not tested.
- `SwitchStep`, `LoopStep` and `ParallelStep` from the UI (Loop and Break only with the CLI).
- The Core's `RunTimeout`.
- Native window-close dialog with unsaved changes (in Playwright only checked that the handler fires).
- Light and dark theme, and the Vite dev server (port 5174).
- The full `npm ci` + `npm run build` of `dotnet publish`. It was tested with `-p:SkipClientApp=true`.
- After the last viewport fix, the SPA in `wwwroot` has not been verified again in a browser.

## Known defects

- `BreakStep.when` (and `SwitchStep.on`) with operators such as `>=` are not evaluated: the template has no operators and, if the
  expression does not resolve, it returns its own text, which counts as true, so the loop breaks on the first pass. With
  `when: input.done` it works. It is a framework issue (`TemplateExpression` / `TinyTemplateRendered`), not a designer one. Options: have
  the framework give an error or false for an expression that does not resolve, or have the designer warn.
- ~~The inspector marks with `*` properties that have a default value (`timeoutMs`, `maxHeapMb`... of `ScriptStep`)~~: fixed in the
  frontend on 2026-10-18 (`schemaToFields` does not mark a property with a `default` as mandatory). The Core catalog still lists them in `required`.
- The descriptions of `BreakStep`, `GroupStep`, `LoopStep` and `ParallelStep` come out empty in the catalog: the framework is missing `[Description]`.
- On save, a single-line `script: |` becomes a quoted scalar. It was not checked whether the final line break changes.
- The YAML factory stops at the first error, so `/validate` returns a single error per round of the framework.
- The emitted YAML does not keep the comments of hand-written YAML (a design decision; key order is kept).
- Tools: `tools: [names]` in `LlmStep`, `GET /api/tools`, FileTools and MCP (sections of `environment.json`) resolved on 2026-10-18
  (`core-api.md` §7). The `ITool`s registered by `ConfigureEngineServices` already count: the step looks for them in the execution's
  provider, not in `AvailableTools.Instance`.

## Suspension, tools and environment (2026-10-18)

Verified with tests (Core, Web, CLI): suspension and resumption with ScriptStep + SuspendStep, simulated restart with a `file` store,
409 with `memory`, retry through `outputSchema`, discard, context and conversation, FileTools confined (`..`, absolute paths, sibling
folder, junction). Pending or untested:

- **Untested with a real MCP server**: only the error path (non-existent command). Connecting, listing and running real MCP tools,
  and several servers at once, is inferred from the code of `McpToolProvider`.
- **Untested with a real LLM that calls tools**: the LLM double only checks which tools are offered to it.
- `FileToolsConfiguration` is static: with `MaxConcurrentRuns > 1`, two simultaneous runs share roots (`core-api.md` §7). The root
  fix is roots per tool instance in the framework.
- FileTools gaps in the framework, not fixed: TOCTOU between checking and opening, hard links, case-insensitive comparison on systems
  that distinguish case.
- ~~`SampleWorkspace` without the new sections nor `ask-and-continue`~~: closed in P1b (2026-10-18): it seeds `hello-script`,
  `greet-llm` and `ask-and-continue` as zips with `Storage`/`FileTools`/`Mcp`, and `library/configs/default.zip`.
- The `runs/suspended` records do not expire: they accumulate until they are resumed or discarded.
- An `LlmStep` that suspends in the middle of a tool call saves its state in instance fields (framework limitation,
  `docs/guides/human-in-the-loop.md`). The Core creates the pipeline per run, so it is not shared, but it is not tested.
- The UI for answering a suspension belongs to the frontend (another agent); it has not been verified against this backend.

## Multi-turn sessions (backend, 2026-10-18)

Verified with tests (Core, Web, CLI, no real LLM): memory between turns with `context.set`; the suspension state, the step cache,
`TokensUsed` and `CostUsd` are not carried over; a suspended turn → resumed or discarded via `/runs`; restart with a `running` turn
(→ `failed`) and with `suspended` on a `file` store (still resumable); 409; invalid names; deletion of the conversation (`file` and
`yaml`); and two turns of `advanced-story` with the LLM double. Pending:

- **Frontend**: the Result tab with sessions does not exist yet (another agent).
- **Memory limits**: 256 KiB per session; when exceeded, the largest keys are removed with a warning in the turn, without the
  workflow noticing. Untested with real large values (a long story fits easily). There is no cap on the number of turns or sessions:
  `sessions/` grows until they are deleted.
- **Session deletion**: there is no deletion by age. Deleting with `conversation=true` uses the store that `Storage.Conversation` names
  at that moment; if it was changed in between, the old conversation is orphaned. The file names of `file`/`yaml` conversations replicate
  those of the framework (its `IConversationStorage` has no deletion): if the framework changes them, deletion stops finding them
  (there is a test for `yaml`).
- **Concurrent sessions**: with `MaxConcurrentRuns = 1`, only one turn runs at a time in the whole backend (the second gets a 409).
  Backend and CLI writing the same session at the same time: the last one wins. A turn is completed only by the process that launched it.
- A turn whose process dies stays `failed` («Interrupted by a restart»); it is not retried.
- `Storage.Conversation = memory`: a session's conversation is lost on restart; the memory (in the session file) is not. Since
  `advanced-story` uses `useConversationHistory: false`, this does not show there.
- Untested: a session with a real LLM, and with a workflow that uses the conversation history between turns.

## Frontend improvements

- Validation errors arrive per step, not per property (requires a `property` field on the server).
- Each keystroke in a text field is a separate undo step (not grouped). Not done: grouping consecutive `updateStep` calls on the same
  field touches the reducer's history (as dragging with `setPosition` does) and may break undo tests; it deserves its own design.
- Renaming a provider or a role updates roles, fallbacks and `DefaultRole`, but not the `profileName` of the steps in the open document.
  Not done: the configuration panel does not know the document; a `useWorkflow` action is needed that renames across the whole document
  when applied, and doing it halfway would leave broken references, which are worse than today.
- The UI keeps at most 2000 run events (with 20,000, the reducer took 4.7 s versus 153 ms). If more is needed, the reducer must stop
  copying the array on each event.
- The catalog does not mark mandatory containers: pruning of empty containers is a heuristic (the single body of Group/Loop/Parallel and
  the maps are kept) until `ContainerSpecDto` has `required`.
- `NumberField` is duplicated in `inspector/fields` and `environment/forms`. They are not unified: the first keeps the text being edited
  and validates with minimum and maximum (mandatory value from the schema); the second is an optional `<input type="number">`. Joining
  them would change the behaviour of the two forms.
- `lazy` in `features/workflows/index.ts` requires whoever mounts `YamlPreview` to put a `Suspense` around it.
- There is no JavaScript editor with highlighting or autocompletion (it is a monospaced `textarea`).
- Not covered by a real-browser test: dragging nodes, highlighting of the drop target, and autolayout followed by fit view.

## Packages in the frontend (P1d, 2026-10-18)

Done and documented in «Deviations» (`Frontend P1d`); not verified in a real browser. Pending:

- **E2E verification** of creating, editing, saving, reopening and running `hello-script` against the real backend (there is only
  jsdom with the simulated API), and of the zip download and upload.
- ~~Master password (P2)~~ and ~~configuration library (P3a)~~: done in the frontend on 2026-10-18 (see «Frontend P2/P3a» below).
  Templates (P3b) were done afterwards (see «Frontend P3b»).
- **Routes by name**: `#/designer/<nombre>` breaks if the package is renamed from outside (another tab or the CLI).
- **Saving with an identical PUT** dirties the package: the content is not compared (`workingChanged` is marked after any write).
- **Header**: with the title, «Más» and the lock it is tight below ≈1100 px.

## Frontend P2/P3a: master password and configuration library (2026-10-18)

Done and documented in «Deviations» (`Frontend P2/P3a`); tested only in jsdom with the simulated API. Pending:

- **E2E verification in a real browser** against the backend with `WORKFLOW_DESIGNER_KEY` undefined: setting the password the first
  time, unlocking, running with a 423, exporting without keys, saving and applying a configuration, and the look of the header (now with
  «Biblioteca» and the lock) and of the locked-keys notice.
- **Validating with locked keys** is detected by the text «Claves bloqueadas» of the error (the Core does not set `code` in `WorkflowError`).
- **Saving as a configuration «without keys»**: the server does not list the variables, so the UI reads them from the saved
  configuration (including the `${VAR}` that were already there).
- **No inactivity lock** and no «forget the password when closing the tab»: the password
  stays in the backend's memory until «Bloquear» or a restart.
- **`hasEncryptedSecrets`** is read on startup, when another package is opened, and after saving; it is not refreshed by itself if
  another tab or the CLI changes the state.
- ~~**Templates (P3b)**: empty tab~~: done in the frontend on 2026-10-18 (see «Frontend P3b» below).
- **Catalog and sessions of this document**: the remaining «Catalog» items belong to the Core or the framework, and the «Sessions»
  items need a browser (CSS) or a decision (repeated titles); they stay.

## Frontend P3b: step templates (2026-10-18)

Done and documented in «Deviations» (`Frontend P3b`); tested only in jsdom with the simulated API. Pending:

- **E2E verification in a real browser** against the backend: inserting `ConCuentoActual` with the form, prefix and target (root, a
  Switch case and `default`, a Parallel branch, Loop, Group); dragging a template onto the canvas and seeing where it lands; Shift+click
  on siblings; right click; «Guardar como plantilla…» with candidates; the library preview (size, dark theme); and the «la plantilla ha
  cambiado» indicator.
- **Editing a template's content (RF-25)**: only the description and parameters are edited. Opening it on the canvas requires a
  template editing session in the Core (`PackageSession` of `kind: template`), and for the inspector to accept `${{ params.x }}` in numeric fields.
- **Loss of schemas and prompts when editing a template**: `PUT /library/templates/{n}` replaces everything, and `GET` does not return
  the content of the resources; the UI requires accepting that they are discarded. Missing in the backend: `GET` with the content (or a
  `PUT` that keeps what is not sent).
- **Multiple selection**: only consecutive siblings, with Shift+click (no rectangle or keyboard), and only to save as a template; the
  range cannot be deleted or moved.
- **Inserting in the middle of the root** re-lays out the whole root (the existing `inOrder` rule) and loses manual positions, including
  those of the inserted steps.
- **Origins**: `template-origins` is read when the package is opened and when the library changes from this tab; it is not refreshed by
  itself if another tab or the CLI changes a template.

## Development environment

- `npm install` from scratch fails on this machine because of the peers of Vitest 5: the `package-lock.json` was seeded from the one of
  CodebaseAnalysisWeb. Use `npm ci`.
- `Samples/WorkflowDesignerWeb/wwwroot/` is in `.gitignore`: it is generated by the SPA build.
- The FileTools and McpIntegration tests do not run on this machine; the configuration schema of `FileToolsOptions` and
  `McpServerConfig` (`ConfigurationModel()`) is only checked by compilation.

## Out of scope for v1 (open decisions)

- The generic or constructor-based LLM steps (`TemplateLlmStep<,>`, `IntentionAnalyzerStep<>`, `RouterStep`) do not carry `[StepTag]`,
  so they are not in the catalog.
- **Output consistency in `SwitchStep`** (2026-10-18, not analysed): all branches of a Switch (each case and `default`) should return the
  same output type. Today I have not found it checked: `SwitchStep` declares `IStepResult` as input and output (`DeclarativeSwitchStep.cs:28`),
  and the YAML factory only compares schema names between steps linked by `dependsOn`. The output of a `GroupStep` is that of its last
  step, so the effective output of the last step of each branch (`outputSchema` when they declare one) would have to be compared, also
  when there are nested Groups and Switches. Decide whether the check goes in the framework or only in the designer's validator (a
  warning on the canvas).
- **Canvas for large flows** (reference: Talend ETL; not analysed): visual groupings so as not to get lost. Ideas to study: entering a
  group and seeing it on its own canvas with breadcrumbs; collapsed groups that summarize their execution state (running, ok, failed,
  aggregated duration and cost); search and jump to a step; colours and labels per group; layout by levels; a minimap that respects
  the levels; and performance with hundreds of nodes (`onlyRenderVisibleElements`). Today containers collapse, but there is no level
  navigation or aggregated summary.
- **Deep nesting in the UI**: Group inside Group, Switch inside Group, and Group inside a case. The engine supports it (maximum depth 64
  and a cap of 200,000 nodes, according to `docs/guides/yaml-pipelines.md`); on the canvas and in the inspector only simple nesting has
  been tested, and the round-trip and dragging between levels remain to be checked.
- **Reusable steps with parameters → step templates by copy** (decided by the user, 2026-10-18): a library template is inserted by
  copying its steps (with ID remapping and `${{ params.x }}` parameters substituted on insertion). The saved YAML consists of normal
  steps, with no framework changes, and correcting the template does not change what was already copied. Specified in
  `PACKAGES-AND-TEMPLATES-SPEC.md` §6-§7; backlog P3b of `RETOMAR.md`. `REUSABLE-FLOWS-ANALYSIS.md` is superseded.
- Server authentication: today only loopback, no users.
- `ConfigurationModel()` is not yet consumed by the framework for validation; only the Environment panel uses it to describe the configuration.

## Step packages in the backend (part 3a, 2026-10-20) (replaced by plugins, 2026-10-21)

Contract in `docs/designer/architecture.md` §22 (now §25.9: `PluginService`). Deferred (the CLI wiring and `requires.steps` items are done by plugins: `plugin …`, `requires.plugins`; the rest still applies to plugins):

- **Frontend**: done on 2026-10-20 (part 3b, see «Step packages in the frontend» below).
- **CLI**: `AddStepPackages` + `LoadStepPackagesAsync` (or `StepPackageService.Create` + `LoadInstalledAsync` before `StepCatalog.Create`)
  and its own trust (`--trust` → `AlwaysTrust`, else `NeverTrust`) are not wired yet.
- **Workflow packages do not declare the step packages they use**: a zip that uses a package step fails elsewhere on an unknown tag, and the
  trust of the workflow package says nothing about the step package. Needs a `requires.steps` (id, version, hash) in the manifest.
- **NuGet settings changed at run time** (`PUT /api/nuget/sources`) reach the step packages only at the next workspace opened or start: the
  loader's options are immutable. Rebuilding the loader in place would lose its record of what is loaded.
- **Reopening a workspace loads its packages again** in new load contexts (memory grows with every reopening). A process-wide cache of
  services by install folder would avoid it; not done because switching is rare and the cache would keep the seed of the first workspace.
- **Shown trust requests live in memory** (30 minutes): a restart between the two steps asks again.
- Not seen in a browser: only the API tests (`StepPackageEndpointTests`) exercise it.

## Step packages in the frontend (part 3b, 2026-10-20) (replaced by plugins, 2026-10-21): the tab and its files were replaced by `features/plugins`

Built in `ClientApp`: tab «Paquetes NuGet» of the Environment view (`features/environment/stepPackages/`), `state/stepPackages.tsx`,
`api` (`getStepPackages`, `installStepPackage` with a discriminated result, `removeStepPackage`, mock in `api/mockStepPackages.ts`),
«NuGet» badge in the palette, «Etiqueta tomada del nombre de la clase» note in the inspector. Checked in a browser (mock, light and dark)
and against a real backend on port 5196 with a local folder feed. Open points:

- **Portability of the workflow zip**: a zip that uses a package step still fails on an unknown tag in another workspace. The UI only says
  so in the inspector note for an unknown type («Configuración → Paquetes NuGet»); it does not offer to install the missing package because
  the manifest does not carry id/version/hash (needs `requires.steps`, see above).
- **Installing while a run is in progress** is allowed by the backend and by the UI (no warning, no block). A run keeps its engine collection,
  so it is safe, but the user is not told that a running workflow will not see the new steps.
- **NuGet sources changed in Settings** apply to step packages only at the next workspace or start (§22.6): the tab does not say so and does
  not refresh `sources`/`offline` after the dialog closes (it shows what `GET /step-packages` said at load; reopen the tab or install to re-read).
- **Memory when reopening workspaces**: each reopening loads the packages again in new load contexts; nothing in the UI shows it.
- **Revalidation after installing** repeats «Validar» only when a remote result was on screen (a stale one); with none, the local checks
  already follow the reloaded catalog. Assumption, not asked for explicitly.
- **Problems list** shows what `GET /step-packages` returns, including the failed attempt of a package that was never installed (e.g.
  `nuget-not-found` of a typo) until the backend restarts; only `not-approved` of a package listed as pending is hidden (it is redundant).
- **Catalog reload shows «Cargando catálogo…»** in the palette for an instant (the provider sets `loading` on every `reload()`).
- **Mock feed**: only `Acme.Steps`, `Plain.Steps` and `Clash.Steps` exist; any other id is `nuget-not-found` (`Ghost.*`/`NotFound.*` included).
  Removed packages stay in the mock catalog until the workspace is reopened, like the real backend until it restarts.
- **Not covered by a browser run against the real backend**: the 409 `trust_stale` (checked with `curl` against the real contract and in
  Vitest with the mock), the update of a loaded package (`restartRequired`) and dark theme (checked with the mock only).
- **Drop feedback**: during a drag of an existing step, Escape hides the line but does not cancel the drag (d3-drag has no
  cancel), so the next mouse move shows it again and releasing still drops. At the top level no line is shown (the insertion
  index there depends on the selection, `topLevelInsertIndex`, not on the cursor). Lane hosts are highlighted but the line
  only counts steps (lanes are not siblings). Not checked in a real browser, only in Vitest/jsdom.

## Canvas context menu and Alt+Arrow shortcuts (2026-10-20)

Built (`CanvasContextMenu.tsx`, `domain/stepMenu.ts`, see `architecture.md`). Tested in jsdom only; **not seen in a browser**. Open points:

- **Menu position and submenu flipping** are measured with `getBoundingClientRect`, which is all zeros in jsdom: the clamping to the window
  edge and the left-flip of submenus are untested and need a look in a browser (also the look of `canvasMenu.css`, dark theme included).
- **Several steps selected**: the menu only offers «Guardar N steps como plantilla…». Moving, duplicating or deleting a multi-selection
  (and Alt+Arrow with several selected, which does nothing) is not done.
- **«Pegar»** is not offered: the app has no step clipboard (nothing to paste). «Copiar»/«Pegar» would need one.
- **Map slots**: «Mover a…» and «Añadir paso aquí» never offer a case that does not exist yet (`cases` keys are user data); add the case first.
- **Duplicate** drops `dependsOn` from the copy (a legacy root step would otherwise keep running after the same steps as the original) and
  does not copy the collapsed state or the saved positions of the subtree (they are recomputed).
- **Alt+Arrow and screen readers**: the move is announced by nothing (no live region); the new order is only visible on the canvas.
- ~~Inserting or moving to the END of a nested list without a position keeps the old behaviour...~~: obsolete on 2026-10-20 (the layout is derived, no positions).

## Compact boxes and free positions with snap on drop (2026-10-20 evening, replaces «100 % automatic layout»)

**«Layout 100 % automatic» (2026-10-20 afternoon: nothing stored, a dropped box went back to its slot) is SUPERSEDED the same evening by «free positions
with snap on drop + order and membership only from the context menu or the inspector».** Why: the afternoon version came from a misreading («ahora se
colocan automáticamente»); what the user wants is that each box stays where it is dropped (with a light snap) and that the execution order never depends
on geometry. Contract: `architecture.md`, «Frontend: compact boxes, free positions with snap on drop». The three problems the user rejected in the first
free-positions version stay solved: compact boxes (108×80), no reordering or jumping arrows on drop, and unfolding a container pushes what is below
instead of hiding it. Still open:

- **Existing `.layout.json` files**: `positions` of files written before today (long boxes) are honoured now; overlaps with the compact sizes are resolved
  by the push. «Ordenar» recomputes everything.
- **A step without a saved position moves with its neighbours** (it is placed in the free space after the placed ones, recomputed on every render):
  new steps added from the menu («Añadir paso aquí», «Insertar después de…», duplicate) land below/right of the placed ones, not next to their anchor, until
  the user drags one (then the siblings are pinned). Not decided whether to pin on insertion.
- **Pinned-then-folded gap**: touching any box pins its siblings where they are; if a container was unfolded at that moment, folding it later leaves a gap
  (the pushed boxes were pinned at their base position, so this only happens if the user dragged the pushed box itself).
- **Push direction in `LR`**: a box below an unfolded container is pushed to its right (main axis), not further down; per the spec («a la derecha en LR»).
- **Centered chains**: dagre centers a chain; a wide container shifts narrower siblings sideways when the whole list is auto-placed. One line in `dagrePositions`.
- **Edges in jsdom** are not rendered; `SequenceEdge` is covered by `floating.ts` tests and the browser run.
- **Tooltips** are the native `title`; the tag is not visible on the canvas without hovering.
- **Not seen in a browser**: dark theme, the validation mark on a box, run dots, real backend, multi-selection drag (only the grabbed box moves), screen reader.
- «Mover a…» (context menu and inspector) puts the step at the END of the chosen list; there is no «move to position N» other than up/down.
- Dragging a nested box far outside its container grows the container to contain it (it never leaves it); the way out is «Sacar del contenedor».

## Installed packages view (2026-10-20, architecture §24) (replaced by plugins, 2026-10-21): see «Plugins frontend» below

- Race seen in jsdom: clicking «Paquetes instalados» before the first package finishes auto-opening makes the hash go back to `#/designer/<pkg>` (reproducible with any view; not fixed).
- The class name of each step is not shown (the catalog DTO has no type name).
- Extensions of a folder cannot be hot-added or removed from the UI (restart); the view only tells so (plugins: a folder is added live with the rescan and approval; removing or updating still needs a restart).
- Seen in a real browser (Playwright, own backend on 5191, CodebaseAnalysis published into a temporary workspace); not seen with a NuGet package installed in the real backend, nor the dark theme of the new view.

## Plugins frontend (2026-10-21, plugins phase 4)

Contract: `docs/designer/architecture.md` §25.9 and «Deviations of plugins phase 4». One list «Plugins instalados» (`#/installed`) replaces the extensions
and NuGet-step-package views; «Añadir plugin…» uploads `.nupkg` files to the local repository.

- **Not run against the real backend**: only jsdom (Vitest) and a real browser on `?mock=1`. The client follows the DTOs of §25.9 and the routes and codes read
  from `PluginEndpoints.cs` and «Deviations of plugins phase 3»; no request has been sent to the real endpoints.
- **No editor for a plugin's configuration**: the view shows the schema (secrets masked) but values are edited in `config.json` as before.
- **Settings warning for a missing source folder** probes each enabled folder with `POST /api/nuget/sources/test` on opening; it does not watch the disk.
- **Folder uploads over 200 `.nupkg` upload nothing** (client rule, so a half-uploaded set does not leave dependencies loose); the server also caps it.
- **Races not covered**: two uploads in flight from two tabs; closing the upload dialog stops the queue but the file being sent finishes.

## Plugins (2026-10-21, plugins phases 1-6)

Contract: `docs/designer/architecture.md` §25 (migration guide §25.12) and «Deviations of plugins phase 1-5». Open points that belong to no single phase:

- **Plugin «only of libraries»** (e.g. SQLite for a `CSharpStep`, a NuGet with no steps) is **postponed by the user** («lo hablamos más adelante»); today a library reaches a zip only through `requires.nuget` (§16).
- ~~Plugin secrets are not encrypted or masked~~ (done by the audit fixes, «Deviations of plugins phase 6»): the `x-secret` fields of a **loaded** plugin are encrypted, masked and stripped on export. Still open: a field of a plugin that is not loaded in the process is stored as written (only an `enc:` value is handled without it); paths do not follow arrays, maps or `$ref`; static plugins (`services.AddPlugin`) publish no secret fields; the field list is process-wide (`PluginSecretFields`), not per workspace.
- **Executables a plugin starts are not re-checked** (`dotnet-enricher/` of CodebaseAnalysis and the like): they are part of the folder's tree hash when it is approved, but nothing hashes them again when the plugin runs them, so a file replaced after the approval runs. Assemblies, dependencies and native libraries are re-checked by the load context (§25.4).
- **Code of a plugin runs before it is refused after approval**: the host's `Accept` (tool names) instantiates the plugin's tools and the loader describes its step types (attribute constructors) before the plugin can still be refused; an approved update is loaded aside for that check and its load context stays until the restart. Approval is the consent to run its code, so this is by design, but a refused plugin is not «nothing ran».
- **Template-source order is by plugin id**, not by the order of `requires.plugins` (the engine collection does not know the manifest).
- **No editor for a plugin's configuration** in the UI: values are edited in `config.json` (the view only shows the schema).
- **DNS rebinding is [?] not verified**: whether the backend rejects a foreign `Host` header (loopback bind plus `CrossSiteGuard` are what exist). Check before exposing anything beyond the user's own browser.
- **Replacing the same id and version of a `.nupkg` is not supported** (`package_conflict`; delete it from the repository first); changed content of a loaded folder plugin is `restart-required`; removing or updating a loaded plugin needs a restart (non-collectible contexts, the registry has no removal).
- **A folder of more than 200 `.nupkg` uploads none** in the UI (all or nothing, so no dependency is left loose); the 200-file limit is the dialog's (the server takes one file per request); the CLI's `plugin repo add <folder>` caps at 200 too.
- **Plugin tool vs FileTools tool of the same name**: the plugin's wins and the tool list carries an informative problem only; with FileTools enabled in a package, a step that names `view_file` runs the plugin's copy with no validation error (decision of the user, phase 3). Against an MCP server of the package it is `tool_ambiguous`. **Since 2026-10-22** every tool also has a qualified name (`FileTools:view_file`, `Plugin:<id>:view_file`, `Mcp:<server>:<tool>`, `Host:<name>`) that reaches the shadowed one and escapes `tool_ambiguous` (architecture §25.9); the bare name is unchanged.
- **Plugin prompts are found by convention** (`<plugin folder>/templates/*.md`, read-only in the UI, §25.10): a template source that keeps its templates elsewhere renders but is not listed, and the contract `ITemplateProvider` still cannot enumerate. Nothing validates a role's SystemPrompt against prompt names.
- **A plugin that carries its own `FileTools.dll` has its own `FileToolsConfiguration`** (observed in `FolderPluginTests`, 2026-10-22): `FileTools` is not in `SharedAssemblySet`, so CodebaseAnalysis' `DesignerRun.Begin` sets the plugin copy's root while the host's write tools (`write_to_file`, `replace_file_content`, `multi_replace_file_content`) read the host copy, set by `FileToolsScope.Apply` from the package's FileTools settings. CodebaseAnalysis' auditors do not name write tools; a step that does would write under the designer's FileTools root, not the repository.
- **Not verified**: the UI against the real backend (only jsdom and a browser on `?mock=1`); the browser E2E of phase 5; `WorkflowDesignerWeb.Tests` after phase 5 [I] (only a project reference and three DLL names changed); real NuGet.org or authenticated feeds; a published plugin with a native library really loaded.
- **Small leftovers**: the `[Description]` of `CaInit` still says «extension configuration»; the published CodebaseAnalysis folder has 354 files, so any rebuild changes its tree hash and asks for approval again; the independent audit of phase 7 is [I] pending; the diagram `docs/assets/diagrams/yaml-schema-compilation.excalidraw` was not touched (it has no mention of `IExtension`).

## Plugins driven by an `IExtension` (2026-10-22)

Contract: `docs/designer/architecture.md` §25.3a and «Deviations of the IExtension-driven plugins». Built and checked; open points:

- **The extension's code runs after approval even if the plugin is then refused** (`collision`, `Accept`): its constructor, `Info()` and `Register` have already run (same limit as attribute and tool constructors, §25.5). Nothing runs before approval (tested).
- **The pre-trust collision check uses the scan's preview, not the real registration**: an extension that registers fewer or other steps/hooks than the scan sees can be stopped by a collision it would not have, or pass one it has (the post-load check on the real registration still refuses it whole).
- **`Info()` is compared by name (named kinds) or by class (the rest)**: tools that a tool *source* creates are not compared (only the source's class), and an `ITool` instance reports its `Name` property only when it has one.
- **Services an extension adds in `Register` are copied into every engine collection as descriptors** (an instance is shared between engines, and a service that duplicates a framework one would shadow it): the framework's own extensions are not meant to be run through this path.
- **`builder.Plugin.Section` is empty while the loader runs `Register`** (the engine composes the real configuration per engine, later): an extension that needs configuration to decide what to register cannot; it can read `builder.Plugin.Folder`.
- **A plugin that has an `IExtension` ignores any `IPluginConfiguration` class it also contains**, and `IPluginConfiguration` remains only for plugins without an extension (fallback). `extension.json`'s `extensionType` is read as `extension`.
- **The framework's own extensions declare minimal `Info()`**: FileTools and CSharp/Script/Llm list what they register through the builder or their service registrations; Mcp declares only its configuration (its tools depend on the server).
- **Not seen**: the plugins view and the trust dialog against the user's backend with the new fields (`wwwroot` was not rebuilt; Vite on 5174 serves the sources), and the repacked `.nupkg` installed through the UI (tested through `NupkgPluginTests` with the real package and a folder feed).

## CodebaseAnalysis as one `.nupkg` (2026-10-22)

Contract: `docs/designer/architecture.md` §25.2 («NuGet plugin shaped as a folder») and «Deviations of the plugin folder inside a `.nupkg`». Built and checked (CLI, nuget.org, browser); open points:

- **The `dotnet-enricher/` CLI ships whole** (it runs as a separate process with its own `deps.json`, so its libraries cannot come from the plugin's NuGet closure): 27 of the 28 MB of the package, 15.8 MB of them the SQLite natives of ~25 runtime identifiers (`dotnet-enricher/runtimes`). Options not taken: trim the RIDs in `pack-plugin.ps1` (smaller, but the package stops being portable), or ship the enricher as its own optional package.
- **Satellite resource DLLs of NuGet dependencies** (`lib/<tfm>/<culture>/X.resources.dll`) are flattened into one folder by file name by the resolver (behaviour from §16, not new): one culture wins. Not observed to break anything; not tested.
- **Java analyzer**: `plugin/Enrichment/Java/JavaAnalyzer.java` travels in the package as in the folder, but the original runner still reads the host's copy (`AppContext.BaseDirectory`, objection 55).
- **The upload dialog cannot know whether a remote source has a dependency** (it does not query the sources): with sources configured it says the missing ones will be downloaded at install; with none it says to upload them or configure a source. Packages the host supplies are `availableIn: "host"` and are not listed.
- **`PluginDto.folder` is null for NuGet plugins**: the extracted `plugin/` folder (in the NuGet cache) is not shown in the view; the «Dónde se instalan» text still suggests `dotnet publish` for CodebaseAnalysis.
- **A cache extracted by an older loader is not re-extracted** for the same id, version and hash (the marker only checks the hash): a package with `plugin/` installed before this change would have no `plugin/` folder. None existed; delete the cache entry if it happens.
- **Versions**: `plugin.json`'s `version` is used for the package unless `-Version` is given; the nuspec's version wins at load. Repacking with other bytes and the same version is `package_conflict` on upload: bump the version.
