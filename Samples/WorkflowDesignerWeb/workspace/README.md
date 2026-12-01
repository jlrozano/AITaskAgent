# Sample workspace: story-writing machine

Designer workspace in package format (`../PACKAGES-AND-TEMPLATES-SPEC.md` §4 and §11) with the sample
`Samples/AdvancedLlmPipeline` converted to YAML v2. **The backend no longer opens it by default** (since 2026-10-19 the default workspace lives outside the repository, architecture §13.5): open it from the
Workspace control of the application, with `--WorkflowDesigner:Workspace`, or copy it. These zips are examples **without keys**: do not save keys of your own in
them (they would travel with the repository); use `${VARIABLE}` or your own workspace. The CLI receives it with `--workspace`.

The zips are **generated**: the editable source is in `../workspace-src/<name>/` (structure of §4.1, with a `manifest.json`
with a fixed `id`), and it is packed with the CLI, which always writes the same bytes (RN-06):

```powershell
workflow-designer package pack Samples/WorkflowDesignerWeb/workspace-src/advanced-story -o Samples/WorkflowDesignerWeb/workspace/workflows/advanced-story.zip
workflow-designer package pack Samples/WorkflowDesignerWeb/workspace-src/ask-and-continue -o Samples/WorkflowDesignerWeb/workspace/workflows/ask-and-continue.zip
workflow-designer package pack Samples/WorkflowDesignerWeb/workspace-src/codebase-analysis -o Samples/WorkflowDesignerWeb/workspace/workflows/codebase-analysis.zip
workflow-designer package pack Samples/WorkflowDesignerWeb/workspace-src/codebase-analysis-llm-wiki -o Samples/WorkflowDesignerWeb/workspace/workflows/codebase-analysis-llm-wiki.zip
workflow-designer package pack Samples/WorkflowDesignerWeb/workspace-src/default -o Samples/WorkflowDesignerWeb/workspace/library/configs/default.zip
```

If you edit a zip from the designer, unpack it again with `package unpack` into its `workspace-src/` folder (otherwise the test
`ExampleWorkspaceDeterminismTests` will fail: it compares each zip with the packing of its sources). The run data
(`data/`, `sessions/`, `runs/`, `legacy/`, `*.zip.lock`) is ignored by git; the zips in `workflows/` and `library/` are not.

| File | Contents |
|---|---|
| `workflows/advanced-story.zip` | `workflow.yaml`, `layout.json`, `config.json`, `schemas/{StoryRequest,UserIntention,CriticData}.json` and `prompts/*.md` (the sample's templates, using the `{{input.x}}` / `{{context.x}}` syntax) |
| `workflows/ask-and-continue.zip` | Suspension without an LLM: `prepare` (ScriptStep) → `approve` (`SuspendStep` with `message` and `outputSchema: Approval`) → `apply` (ScriptStep with the response). Input `{ "order": "A-1", "qty": 2 }`; response `{ "approved": true, "comment": "..." }`. Minimal configuration (no providers) and `schemas/Approval.json` |
| `workflows/codebase-analysis.zip` | CodebaseAnalysis as a package (architecture §19): `Init` → `DetectAndIndexGraphStep` → `LanguageEnricherStep` → `DotNetEnricherStep` → `SqlFacetExtractorStep` → `ParallelReportsExecution` (nine `Auditor_*` YAML `LlmStep`s with the plugin's hooks) → `ExecutiveSynthesizerStep`. **Needs the `CodebaseAnalysis` plugin**: one file, `pwsh Samples/CodebaseAnalysis.Designer/pack-plugin.ps1` → `bin/nupkg/CodebaseAnalysis.1.0.0.nupkg`, added with «Plugins instalados» → «Añadir plugin…» → «Archivo(s) .nupkg…» (its third-party libraries are downloaded from the configured NuGet sources), or as a folder (`dotnet publish Samples/CodebaseAnalysis.Designer -c Release -o <workspace>/plugins/CodebaseAnalysis`, then approve it in «Plugins instalados»; a folder published earlier under `<workspace>/extensions/` is still found and also waits for approval; see `Samples/CodebaseAnalysis.Designer/README.md`) and `OPENAI_API_KEY`. Input `{ "repositoryPath": "C:/path/to/repo" }` (optional `reports`, `forceReindex`). The package asks for trust: it runs the plugin's code (it declares `requires.plugins: [{ "id": "CodebaseAnalysis" }]`, and its configuration is the `Plugins.CodebaseAnalysis` section) |
| `library/configs/default.zip` | The configuration of `advanced-story` as a library entry (`kind: config`): providers, fallbacks and roles from the sample's `appsettings.json`. Keys such as `${GOOGLE_API_KEY}`, `${OPENROUTER_API_KEY}` and `${GROQ_API_KEY}` (no encrypted secrets) |

The `config.json` of `advanced-story` also contains `Storage` (contexts and conversations in `contexts` and `conversations`, relative
to the package's data folder; ignored by git: a suspended run survives a backend restart), `FileTools`
(root = the process working directory and one extra sample folder, `${HOME}/workflow-designer-files`, so the
package asks for trust confirmation before it runs) and an empty `Mcp`. The records of suspended runs go to
`runs/suspended/` and the session history to `sessions/` (both ignored). `hello-script` and `greet-llm` are not here:
the backend seeds them from code into an empty workspace.

Example input: `{ "message": "Escribe un cuento de un dragón que tiene miedo al fuego" }`.

Flow: `classify` (intent with `outputSchema: UserIntention`) → `route` (`SwitchStep` over
`input.selectedOption`) → `NewStory` (outliner → two writers in parallel → critic with
`CriticData` → rewriter → publisher → `saveStory`), `ReviewStory` (`reviewContext` → reviewer →
`saveRevisedStory`), `Questions` (`questionsContext` → assistant) or `default` (fixed out-of-scope message).

## What was simplified with respect to the C# version

The designer does not keep the YAML comments when saving; this list is the reference.

1. **`IntentionAnalyzerStep<T>` + `RouterStep`** become an `LlmStep` with `outputSchema` and a `SwitchStep`.
   The option catalogue, which the C# generates from the `IntentionOption` list, is written by hand in
   `prompts/classify_system.md`, and the check that the option exists is the schema's `enum`.
2. **Reduced intent schema** to `selectedOption`, `selectionReason` and `detailedPrompt`. Left out:
   `userFeedback` (message, questions and chips) and `extraInformation` (a free dictionary, which a strict schema
   with `additionalProperties: false` does not accept). There is also no event with `UserFeedback.Message`
   emitted by the C# analyzer.
3. **Different default route**: in C#, `Other` goes to the fixed message and the `defaultRoute` is Questions. In YAML there is no
   `Other` case: it falls through to `default`, which is the fixed message. An unknown option (which the `enum` already prevents)
   would also end there, not in Questions.
4. **Drafts passed to the critic and the rewriter through `context`**. The C# `StatelessRewriterStep` reads
   `context.StepResults["Router/NewStoryPhase/ParallelWriters"]` and puts the drafts into the `CriticResult`; in
   YAML there is no access by name to the results of other steps. Each branch of the parallel block is a group with the
   writer and a `ScriptStep` that stores its text with `context.set("draft1"|"draft2", input)`, and the critic and rewriter
   templates read it with `{{context.draft1}}` / `{{context.draft2}}` (the `context` keys reach the templates in lowercase).
   The C# critic read `{{Input.Writer1.Value}}` from the `ParallelResult`; here it also reads from `context`.
5. **Critic validation**: `CriticResult.ValidateAsync` requires non-empty texts that are not blank; the schema requires the
   two fields with `minLength: 1`, so a text made only of spaces passes.
6. **Memory between turns is per session, not per conversation**. The C# keeps the last story with a callback
   (`lastStory`), persists the conversation (`FileConversationStorage`, bookmarks, `/clear`) and seeds it with "Este es
   el cuento actual". Here `saveStory` and `saveRevisedStory` store the text with `context.set("lastStory", …)` and a
   designer session (`docs/designer/architecture.md` §11) passes it to the next turn as initial metadata:
   `reviewContext` and `questionsContext` prepend it to the request ("## Cuento actual" + "## Petición"/"## Pregunta"), and
   the classifier sees it in its system prompt (`{{context.lastStory ?? (none)}}`), so "hazlo más corto" revises the
   previous story without pasting it again. Without a session (a standalone run) there is no previous story: the request goes as is
   and, to revise a story, the message must include it. `saveStory` removes `draft1`/`draft2` from memory
   (`context.set(k, null)`). There are no bookmarks or `/clear`.
7. **All `LlmStep`s with `useConversationHistory: false`**, like the `Stateless*` steps of the sample. The
   C# classifier is a `TemplateLlmStep` (not `Stateless*`) and works over the conversation, which does not exist here.
8. **Input and output**: the C# receives a `UserInputResult` (text); here the input is `{ "message": "..." }`
   (schema `StoryRequest`) and the result is the value of the last step (a text).

`TemplateUsageExample.cs` and `ConversationBookmarkSteps.cs` from the sample are not part of the pipeline and have not been
converted.

## Checks

- `dotnet run --no-restore --project Samples/WorkflowDesigner.Cli -- validate Samples/WorkflowDesignerWeb/workspace/workflows/advanced-story.zip`
- `Samples/WorkflowDesigner.Core.Tests/ExampleWorkspaceDeterminismTests.cs`: each versioned zip is byte for byte the packing of
  its `workspace-src/` folder, has the same `id`, and the packages validate without errors or warnings.
- `Samples/WorkflowDesigner.Core.Tests/AdvancedStoryWorkspaceTests.cs`: rebuilds the flat format from `workspace-src/`, migrates it,
  does the round trip read → emit → read, and runs the four routes against the LLM double (no real LLM).

## Reusing providers and roles from another package

Without typing them again: open the destination package, **Configuración → «Aplicar configuración…» → «Otro paquete»**, choose the source package and `Combinar` (adds what is missing, keeps the package's own on a name clash) or `Reemplazar`. The same from the CLI: `workflow-designer library config import --source otro.zip --package destino.zip --workspace <dir>`. Encrypted keys travel as stored (never in plaintext) and open with the same master password; `${VAR}` references are copied as text. Via the library: «Guardar como configuración…» in the source and «Aplicar configuración…» in the destination. **Only some parts:** the dialog has a «Qué importar» list of checkboxes (providers, roles, MCP servers, time limits, storage, file tools, and each extension's own section); mark only what you want (with `Reemplazar`, only the marked sections are replaced). CLI: `--sections providers,roles` (and `--list-sections` to see what the source has). Importing roles without their providers warns you which providers are missing (it does not block). NuGet sources and cache folder are not part of a package: they are set in «Ajustes» (header) and saved in your `settings.json`.
