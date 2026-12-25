# Designer features

Each folder of `src/features/` is a module that plugs into the application through **a single import**:
`src/features/<feature>/index.ts`. The application (`src/app/`) only knows what that `index.ts` exports, with one exception:
`App` loads the «Plugins instalados» view lazily from `features/plugins/PluginsView` so that it stays out of the main bundle.
Everything else in the folder is private and can be reorganized without notice, except the few files other features import
(listed under the rules below).

The exported components fix the props contract (in the header comment of each file) and use the real hooks; the wiring is
tested in `src/app/` (`App.test.tsx` and the other `*.test.tsx` there). Whoever reworks a feature **keeps the exported name and
its props**.

## Common rules

1. **Allowed dependencies** (downward only):
   - `src/state` (hooks such as `useWorkflow`, `useCatalog`, `useEnvironment`, `useRun`, `usePackages`, `useApi`; the full list is
     what `src/state/index.ts` exports).
   - `src/domain` (pure functions: tree, `documentToGraph`, edits, validation, layout).
   - `src/shared` (`ui/`, `hooks/`, `dnd.ts`, `theme.tsx`) and the **types** of `src/api/types.ts`.
   - From `src/api/client.ts`, only what is not a request: the error class and helpers (`ApiError`, `isWrongMasterKey`,
     `templateErrors`, `parameterErrors`) and constants (`MAX_PACKAGE_BYTES`). Requests still go through `useApi()`.
2. **Forbidden**:
   - Importing from another feature (`../otra-feature/...`). If two features need something in common, it goes to `shared/`
     (presentation) or `domain/` (pure logic). The drag from palette to canvas, for example, is understood through the contract
     of `shared/dnd.ts`, not by importing each other. Existing exceptions, which are debt to move to `shared/` or `domain/`
     rather than precedent: `canvas` imports `groupSteps` from `palette/paletteModel`; `plugins` imports `formatBytes` from
     `settings/settingsModel` and `SchemaTree` from `environment/SchemaTree`; `settings` imports `AddPluginButton` from
     `plugins` (its `index.ts`).
   - Doing `fetch`, building a client with `createHttpApi` from `src/api/client.ts`, or importing `src/api/mock.ts` outside
     tests: the API arrives through `useApi()` and the state hooks.
   - Mutating the document: every change goes through `useWorkflow().actions`. If an action is missing, it is requested (or
     added in `state/` with its test); it is not worked around.
   - Touching `src/app/` or the files of another feature. If the props contract is not enough, it is noted in
     `docs/designer/architecture.md`, section «Deviations».
   - Literal colors in CSS: only variables from `src/styles/tokens.css` (this is how light and dark themes both work).
3. **Size**: no component of more than ~150 lines, nor one that mixes data, state and presentation. Non-trivial logic → a
   feature's own hook (`useXxx.ts`) or a pure function in `domain/`.
4. **Styles**: a feature's own `.css` file, imported from its root component, with classes prefixed by the feature name
   (`canvas-…`, `inspector-…`).

## Contract per feature

| Feature | Exports | Hooks used | Notes |
|---|---|---|---|
| `canvas` | `WorkflowCanvas` `{ className? }`, `ReadOnlyWorkflowCanvas` `{ document, layout?, className? }` | `useWorkflow`, `useCatalog`, `useRun`, `useTemplateUi` | `@xyflow/react` v12 (import its CSS here). Paints `documentToGraph(document, layout, { containerSpecs })`; boxes keep the position where the user drops them (`layout.positions`, snapped to a grid; dropped over another box or over a container it is moved to the nearest free spot and never enters the container); the order and the container membership change only from the context menu or the inspector; unfolding a container pushes what would overlap and folding gives the room back; «Ordenar» recomputes every position with dagre. Accepts `STEP_TAG_MIME` and `TEMPLATE_NAME_MIME` (the latter asks for the insert dialog). Shift+click → `selectRange` (consecutive siblings); right click and the toolbar button → `requestSave` («Guardar como plantilla…» (Spanish UI/message text)). `ReadOnlyWorkflowCanvas` is the preview of a template, with its own `WorkflowProvider`. |
| `palette` | `StepPalette` (section «Pasos» of the side panel) | `useCatalog`, `useWorkflow`, `useLibraryTemplates`, `useTemplateUi` | Click → `addStep(tag)`; drag → `setDraggedStepTag`. At the end, a «Plantillas» section (same search box): click → `requestInsert`; drag → `setDraggedTemplate`. |
| `inspector` | `Inspector` (section «Inspector» of the side panel), `ParametersForm` `{ parameters, values, onChange }` | `useWorkflow`, `useCatalog`, `useEnvironment`, `useTemplateOrigins` | Form built from `parameters` (JSON Schema, `x-editor` hint, also `profile` and `prompt`); writes with `updateStep` and `addSlot/removeSlot/renameSlot`. Shows «insertada desde X» (`TemplateOriginNote`). `ParametersForm` (a template's parameters) is passed by the app to `templates`. |
| `environment` | `EnvironmentPanel` `{ extraActions?, library? }` | `useEnvironment`, `usePackages` (+ `useToast`) | Full view `#/config/<paquete>`: configuration of the open package (without a package, «Abre un paquete»). Warns about its drafts with `reportDrafts` for the `●` and Ctrl+S. API keys: `${VARIABLE}` in plain text, or a secret in a password field (the server encrypts it; only «Clave guardada» is shown). |
| `runs` | `RunPanel` `{ initialMode? }` | `useRun`, `useWorkflow`, `useApi` | Session mode (multi-turn transcript in the Result tab, `session/`) or single-run mode (JSON input, example and validation from the `inputSchema` of the first step); events, totals. The state over the nodes is painted by the canvas. |
| `packages` | `PackageMenu`, `PackagePrompts`, `MigrationBanner`, `SecretsLock`, `SecretsBanner`, `useSavePackage` | `usePackages`, `useEnvironment`, `useSecrets`, `useApi`, `useToast` | Package menu (new, new from configuration, open, save, save as, import, export with or without keys, rename, close, delete) and the 409 conflict, recover and trust dialogs. Lock and master-password dialog (the password only lives in the form's state). The app syncs the hash from `fileName`. |
| `library` | `LibraryView` `{ route, navigate, ConfigPanel, TemplatePreview }`, `ConfigLibraryActions` | `useLibraryConfigs`, `useLibraryTemplates`, `usePackages`, `useSecrets`, `useTemplateUi`, `useApi` | View `#/library/configs\|templates/<nombre>`: configurations (list, editor, import, export, rename, delete) and templates (`TemplatesTab`: list, detail with preview, insert, edit description and parameters, rename, delete, import, export). `ConfigPanel` is the app's `EnvironmentPanel` (in `library` mode) and `TemplatePreview` is the `ReadOnlyWorkflowCanvas`; `ConfigLibraryActions` (save as and apply configuration) goes in `EnvironmentPanel` as `extraActions`. |
| `templates` | `TemplateDialogs` `{ ParametersForm }` | `useTemplateUi`, `useTemplateInsert`, `usePackages`, `useWorkflow`, `useApi` | The dialogs that other features request through `useTemplateUi()` without importing them: insert a template (parameters with the inspector's fields, prefix, target) and «Guardar como plantilla…» (candidates for parameters). Mounted by `App`. |
| `workflows` | `ValidationIndicator`, `YamlPreview` | `useWorkflow`, `usePackages`, `useApi` | Validation (server errors and warnings) and live YAML. |
| `plugins` | `AddPluginButton` `{ onInstall, size? }` | `usePlugins`, `useInstalledSummary`, `useCatalog`, `useToast` | «Añadir plugin…» (uploads `.nupkg` files or a folder to the local repository). The «Plugins instalados» view (`PluginsView`) is loaded by `App` lazily from its own file. |
| `settings` | `AppSettingsControl` | `useApi`, `usePlugins`, `useToast` | The «Ajustes» (Settings) button of the header: NuGet sources and cache. |
| `workspace` | `WorkspaceControl`, `abbreviatePath` | `useWorkspace`, `usePackages`, `useWorkflow`, `useRun`, `useToast` | The Workspace control of the header and its «Abrir workspace» dialog. |

## How a feature is tested

- Vitest + Testing Library, `*.test.tsx` files next to the component.
- It is mounted with the real providers and the simulated API, without a backend:

  ```tsx
  import { createMockApi } from '../../api/mock'; // en tests sí se permite: es el doble de la API
  import { AppProviders } from '../../app/providers';

  render(
    <AppProviders api={createMockApi({ latencyMs: 0, eventDelayMs: 0 })}>
      <MiFeature />
    </AppProviders>,
  );
  ```

  `AppProviders` does not open any package. To have a document, a configuration and a run, call
  `usePackages().open('classify-and-route')` from a helper component of the test (`src/test/OpenPackage.tsx`) and, if another
  document is needed, `useWorkflow().actions.load(doc, layout)` afterwards. The mock's package ids are `mockPackageId(nombre)`;
  `createMockApi(...).controls` causes a 409, a foreign package, etc. For a run failure, use
  `createMockApi({ failStepId: 'classify' })` or the input `{ "$failAt": "classify" }`.
- Pure logic extracted into `domain/` is tested without React.
- In the browser, without a backend: `npm run dev` and open `http://localhost:5174/?mock=1`.
