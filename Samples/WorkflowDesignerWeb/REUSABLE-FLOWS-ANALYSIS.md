# Functional analysis: reusable and parameterized flows

> **SUPERSEDED (2026-10-18).** The user discarded reference-based flows (`FlowStep`, flow registry, expansion in the
> framework): reusable groups are **step templates that are copied**. The valid specification is
> `PACKAGES-AND-TEMPLATES-SPEC.md` (§6-§7) and the entry point `RETOMAR.md`. Only the inventory of the current code state (§2, as a reference of risks) and the idea of some test cases (§14), already adapted in the specification, remain valid here. Do not implement anything in this document.

> **TEMPORARY document** (2026-10-18). It will be deleted or moved to `docs/` when the user decides on §13. Claims about the current system carry `file:line` read; what is inferred is marked «(inferred)» and what has not been verified «(not verified)». Paths are relative to the repository root unless stated otherwise.

## 1. Goal and scope

The goal is to be able to define once a set of steps with parameters (a **reusable flow**) and then use it as one more step, anywhere a step fits today: the root, a case or the `default` of a `SwitchStep`, a branch of `ParallelStep`, the body of a `LoopStep` or of a `GroupStep`, and the body of another flow. The proposal is that the use is written like any step (`type: <FlowName>` with its parameters as properties) and that the saved YAML can be run with the CLI and with any framework host, without depending on the designer, because a YAML that only the designer understands breaks the rule that the workspace is the source of truth that the engine runs.

The first version includes the definition in workspace files, typed parameters with default value and requiredness, substitution at build time of the pipeline, input and output contract with workspace schemas, nesting with cycle detection, resumption of suspensions inside a flow, and in the designer the palette, the instance node, the parameter form, editing the definition on its own canvas, «convert selection into flow» (Spanish UI text) and «expand inline». Left out of the first version: parameters that are lists of steps (passing steps to a flow as a «hole»), conditional steps by parameter (including or removing a step according to a boolean), explicit versioning of definitions (`EscritorConCritica@2`), isolated context per instance, publication of flows between workspaces, and suspension inside a flow used in a `ParallelStep` branch, which inherits the current framework limitation (§9).

## 2. Verified current state

### 2.1 What serves as a base

The YAML factory already resolves each `type` against a registry by name and fails with the list of available types when it does not find it (`AITaskAgent.Yaml/Execution/YamlPipelineFactory.cs:248-252`), so adding a second registry that is consulted when the first one does not have the tag is a localized change in `BuildStep`. That second registry has an almost literal precedent in `SchemaRegistry`: it loads the files of a folder, names each entry by its file, rejects repeated names even when they come from subfolders and is consulted by name during construction (`AITaskAgent.Yaml/Schemas/SchemaRegistry.cs:40-63`, `:137-152`), and it is registered as a singleton next to the factory (`AITaskAgent.Yaml/Configuration/YamlServiceCollectionExtensions.cs:23-24`). The designer builds a service provider per run and loads the workspace schemas into it before compiling (`Samples/WorkflowDesigner.Core/Execution/RunManager.cs:504-515`, `Samples/WorkflowDesigner.Core/Validation/WorkflowCompiler.cs:165-176`), so a flow registry loaded the same way needs no new lifecycle mechanism (inferred).

Value validation is also reusable: the factory checks each property against the JSON Schema that describes the step, with enumerations, coercion of number or boolean to text and the rule that `null` means «not set» (`YamlPipelineFactory.cs:277-292`, `:448-488`). If the parameters of a flow are declared with the same JSON Schema types, the instance is validated with the same code and the same messages. The step registry describes each tag with a parameter JSON Schema (`AITaskAgent.Core/Steps/StepRegistry.cs:118-119`, `:150-162`), which is what the designer catalog hands to the inspector (`Samples/WorkflowDesigner.Core/Catalog/StepCatalog.cs:80-91`), so a flow that publishes a parameter schema with the same shape is edited with the existing form without writing another one.

At run time, the cache path of a step is the path of its container plus its name (`AITaskAgent.Core/Execution/Pipeline.cs:254`, `:378-381`), and a container that runs its children adds its name to the path (`Pipeline.cs:326` for the `NextSteps` of a `GroupStep`, `AITaskAgent.Core/Steps/LoopStep.cs:63` with `Iter_n`, `AITaskAgent.Core/Steps/ParallelStep.cs:97` with the branch). Two copies of the same body hung from containers with different names already have distinct cache keys without doing anything (inferred from those lines). The pattern of «a container that runs its children inside its own `ExecuteAsync`» exists in `LoopStep` (`LoopStep.cs:66`), and the pipeline already distinguishes the suspension of a child from that of the container so as not to overwrite the saved state (`Pipeline.cs:282-291`); a flow step that runs its body that way inherits the resumption already proven for loops (inferred). The result of a group is that of the last child (`Pipeline.cs:350-351`), which is the natural semantics of the result of a flow.

Finally, the first step of a pipeline provides the `inputSchema` of the whole pipeline (`YamlPipelineFactory.cs:196`, `:34-35`), and the factory already compares the `outputSchema` of a step with the `inputSchema` of the step that depends on it (`YamlPipelineFactory.cs:627-633`), two pieces that the contract of a flow uses directly.

### 2.2 What prevents it today

IDs are unique across the whole document, nested ones included, and the error says so explicitly (`YamlPipelineFactory.cs:233-240`); the designer validator applies the same rule (`WorkflowCompiler.cs:81-86`) and the frontend generates unique ids across the whole document (`Samples/WorkflowDesignerWeb/ClientApp/src/domain/ids.ts:24-30`). The engine, moreover, rejects at run time a nested step name that repeats that of a step already seen at a higher level (`AITaskAgent.Core/Execution/StepValidation.cs:9-32`, called at `Pipeline.cs:90`), so two copies of the same body with the same local ids would not pass even if the factory allowed them. `inputSchema` and `outputSchema` are only accepted on types that implement `IJsonSchemaStep` (`YamlPipelineFactory.cs:330-343`), and `GroupStep` does not implement it (`AITaskAgent.Core/Steps/GroupStep.cs:14`), so today there is no way to declare the contract of a group. A pipeline document only admits `name` and `steps` (`YamlPipelineFactory.cs:158-183`), and `CreateFromFolderAsync` concatenates all the `*.yaml` files of a folder and its subfolders as steps of the same pipeline (`YamlPipelineFactory.cs:118-131`): a folder of flows inside the pipelines folder would be mixed with them.

No property is substituted at build time: the factory passes the values as they are to the registry (`YamlPipelineFactory.cs:292-298`), and there are properties that do not admit a template because they are consumed when the step is built, such as the role of an `LlmStep`, which is resolved in the deserialization callback and fails there if it does not exist (`AITaskAgent.Extensions.Llm/Steps/YamlLlmStep.cs:31-37`, `:240-245`), or `maxIterations` of a loop, which is an integer (`LoopStep.cs:43`). The `{{ }}` template only exists at run time, over a model with `input` and `context` (`AITaskAgent.Core/Support/Template/TemplateExpression.cs:72-83`, `AITaskAgent.Extensions.Llm/Support/PromptTemplateResolver.cs:48-59`), and a marker that does not resolve is painted empty with, at most, a warning in the log (`AITaskAgent.Core/Support/Template/TinyTemplateRendered.cs:100-107`). `PromptTemplateResolver.Resolve` admits variables of a step that are mixed into `context` (`PromptTemplateResolver.cs:34-53`), but `YamlLlmStep` passes it none (`YamlLlmStep.cs:249-259`).

In the designer, the catalog is built once from the step registry (`StepCatalog.cs:48`, `:58-69`), so it does not see workspace content that changes while it runs. The snapshot of a suspension saves only the workflow YAML (`Samples/WorkflowDesigner.Core/Execution/SuspendedRuns.cs:111-113`) and resumption compiles that snapshot (`RunManager.cs:164-165`), whereas schemas and prompts are read live from the workspace on each run (`RunManager.cs:504-510`). The frontend indexes run state by `stepId` (`ClientApp/src/state/runReducer.ts:91-93`, `ClientApp/src/features/canvas/canvasModel.ts:55`), and the Core maps `stepId` to the event's `StepName` (`Samples/WorkflowDesigner.Core/Execution/RunEventMapper.cs:14-18`, `:30`).

### 2.3 Side findings

`docs/designer/architecture.md:72` says that the `branches` of `ParallelStep` is a map, but the property is a list (`ParallelStep.cs:49`) and the example YAML uses it as a list (`Samples/WorkflowDesignerWeb/workspace/workflows/advanced-story.yaml:24-50`); and `architecture.md:36` speaks of `prompts/<name>.txt` when the workspace uses `.md`. The palette already has a category labelled «Flujo» for the Core steps (`ClientApp/src/features/palette/paletteModel.ts:7`), which forces the new section to be named differently (§10). A `BreakStep` only breaks the loop if its result is the last one of the iteration, because the pipeline does not stop the siblings that come after it (`LoopStep.cs:79-82`; no reference to `BreakStepResult` in `Pipeline.cs`), which matters for §8.9. Containers that run their children inside their `ExecuteAsync` fall under the per-step timeout, whose default value is one minute (`AITaskAgent.Core/Configuration/TimeoutOptions.cs:12`, `AITaskAgent.Core/Execution/Middlewares/TimeoutMiddleware.cs:30`); whether that already affects a `LoopStep` with several LLM calls is not verified.

## 3. Glossary

- **Flow (definition):** file `flows/<Name>.yaml` with name, description, parameters, contract and body of steps. The name is the tag with which it is used. In the UI it is called «reusable flow» so as not to confuse it with the «Flow» palette category.
- **Instance (use):** a step of a workflow or of another flow whose `type` is the name of a flow. It has its `id` like any step and its parameters as properties.
- **Parameter:** named value with JSON Schema type, optional default value and required flag, which the instance sets and the body references.
- **Contract:** `input` and `output` of the definition, names of workspace schemas that the instance's input and the flow's result must meet. Both are optional.
- **Expansion:** build-time step of the pipeline that, for an instance, validates the parameters, substitutes their references in a copy of the body and builds the resulting steps inside a container step `FlowStep` named after the instance.
- **Instance path:** the chain of instance ids from the root (`redaccion.borrador1`), which prefixes the names of the expanded steps.

## 4. Use cases

**UC-1. Create a flow from scratch.** Actor: the person designing. (1) In the palette, section «Reusable flows», presses «New flow» and types a valid name that matches no tag or flow. (2) The designer opens an empty canvas for the definition, with breadcrumbs `Workspace › Flows › <Name>`, and a definition panel with description, parameters and contract. (3) Adds steps from the palette as in a workflow and, in their properties, uses the parameter reference (§7) wherever it wants a configurable value; the inspector offers the declared parameters. (4) Saves: the Core validates the definition and writes `flows/<Name>.yaml` and its layout. (5) The flow appears in the palette with its description.

**UC-2. Extract selected steps into a flow.** Actor: the person designing. (1) Selects in the canvas one or several sibling and consecutive steps of the same container. (2) Presses «Convert into flow», gives a name and the designer proposes as parameters the values that repeat or that are roles, prompts and context keys, without creating them without confirmation. (3) Confirms: the definition is created with those steps (local ids kept) and the selection is replaced by an instance with a new id and the current values as parameters. (4) An undo reverts both changes. The resulting workflow YAML runs as before except for the names of the internal steps, which take the instance prefix (§8.2).

**UC-3. Use a flow in two cases of a Switch with different parameters.** Actor: the person designing. (1) Drags `ConCuentoActual` to the case `ReviewStory` and again to the case `Questions`. (2) Each instance receives a unique id (`revisar`, `responder`) and the inspector shows the parameter form; fills in different role, heading and save key in each. (3) Validates: the Core expands both instances without id collision, and if the flow declares `output` it compares the output contract of each case (§9.1).

**UC-4. Nest flows.** Actor: the person designing. (1) Inside the definition of `RedaccionConCritica` places two instances of `BorradorGuardado` in the branches of a `ParallelStep`. (2) On save, the Core checks that there is no cycle between definitions and that the nesting depth does not exceed the limit (§8.10). (3) In the workflow, the `RedaccionConCritica` node shows its aggregated state and one can enter it and, from inside, each `BorradorGuardado`.

**UC-5. Edit the definition and see the impact.** Actor: the person designing. (1) Opens `EscritorConCritica` and adds a required parameter with no default value. (2) Before saving, the designer warns «used in N places of M workflows; K instances do not set the new parameter» with the navigable list. (3) Saves; the affected workflows become invalid until the parameter is set, and the validation of each one says so with the line of the instance.

**UC-6. Run by CLI without the designer.** Actor: the person running. (1) Runs `run advanced-story --workspace <path>` (or a host of its own with `YamlPipelineFactory`). (2) The host loads `schemas/` and `flows/` into its registries, as it loads the schemas today. (3) The factory expands the instances and runs. (4) The events and the output show the internal steps with their instance path. No step requires the designer.

**UC-7. Suspend inside a flow and resume after changing its definition.** Actors: the engine, the person running, the person designing. (1) A run enters the instance `aprobar` of `RevisionHumana`, whose `SuspendStep` suspends; the suspended path is `aprobar/aprobar.preguntar`. (2) The Core saves the snapshot with the workflow YAML and the text of all the definitions used (§9.4). (3) Someone edits `RevisionHumana` and renames `preguntar`. (4) It is resumed: the Core compiles the snapshot, not the current files, so the path still exists and the resumption works; the list of suspended runs indicates that the definition has changed since the suspension.

## 5. Functional requirements and business rules

### 5.1 Functional requirements

| Id | Requirement | Acceptance criterion |
|---|---|---|
| RF-01 | Flow registry in the framework, loaded from a folder before building. | `FlowRegistry.LoadFromFolderAsync(flows)` loads N files and `TryGet(name)` finds them; an invalid file fails with its path and line. |
| RF-02 | Use as a step with `type: <Name>`. | A workflow with an instance at the root, in a case, in a branch, in a loop and in another flow compiles and runs with the CLI. |
| RF-03 | Typed parameters with default and requiredness. | A missing required parameter, an incorrect type or an unknown property in the instance fail at build time with the instance id, the parameter name and the line. |
| RF-04 | Substitution at expansion with type preservation. | `maxIterations: ${{ params.vueltas }}` with `vueltas: 3` builds a `LoopStep` with `MaxIterations == 3`; `profileName: ${{ params.rol }}` resolves the role at build time. |
| RF-05 | Input and output contract. | An input that does not meet `input` produces an error of the instance step before running its body; a result that does not meet `output` produces an error of the instance step. |
| RF-06 | Ids and paths per instance. | Two instances of the same flow in the same workflow compile; their internal steps are called `<instance>.<localId>` and have distinct cache keys. |
| RF-07 | Cycle detection and depth limit. | `A` that uses `B` that uses `A` fails when loading the flows with the chain `A → B → A`; exceeding the maximum depth fails with the instance path. |
| RF-08 | Dynamic catalog of flows in the designer. | `GET /api/flows` lists the flows with description, parameter schema, contract, derived requirements and number of uses, and reflects a newly saved flow without restarting. |
| RF-09 | Validation and run in the designer. | `/workflows/validate` on a workflow with instances returns the expansion errors with file, line and instance; `/runs` runs it. |
| RF-10 | Resumption snapshot with definitions. | A suspension inside a flow resumes even if the definition was changed or deleted afterwards. |
| RF-11 | Editing the definition on its own canvas, with breadcrumbs. | Opening an instance («Enter») shows the body of the flow; the breadcrumbs return to the workflow. |
| RF-12 | Convert selection into flow and expand inline. | Converting and then expanding returns a document equivalent to the original except for ids. |
| RF-13 | Impact warning when renaming, deleting or changing parameters. | The dialog shows the number of uses and the workflows; renaming updates the uses in the workspace's workflows at the same time. |
| RF-14 | Instance with missing definition. | The workflow opens and can be edited; the node is shown as «flow not found», validation gives an error and the run does not start. |

### 5.2 Business rules

| Id | Rule | Acceptance criterion |
|---|---|---|
| RN-01 | The name of a flow follows the workspace name rule `[A-Za-z0-9._-]+` and does not match any registered tag. | Loading `flows/LlmStep.yaml` fails with «the name matches a registered step». |
| RN-02 | Local ids are unique within the definition; global uniqueness is checked after expanding. | A definition with two `writer` fails on load; a user id `a.b` next to an instance `a` with local step `b` fails at build time. |
| RN-03 | Parameters cannot be called `id`, `type`, `dependsOn`, `inputSchema` or `outputSchema`. | The definition fails on load. |
| RN-04 | An instance does not declare `inputSchema`/`outputSchema`: the contract belongs to the definition. | The factory rejects the key in the instance with a message that refers to the definition. |
| RN-05 | A reference to an undeclared parameter is an error when loading the definition, not an empty text. | `${{ params.tono }}` without `tono` declared fails with file and line. |
| RN-06 | `dependsOn` is not supported inside the body of a flow; the order is that of declaration. | A definition with `dependsOn` fails on load. |
| RN-07 | A `BreakStep` in the body only affects loops of the flow's own body; the result of `FlowStep` is never a `BreakStepResult`. | An instance whose last step is a `BreakStep`, inside a `LoopStep` of the workflow, does not break that loop. |
| RN-08 | A flow that contains (directly or transitively) a `SuspendStep` cannot be used in a `ParallelStep` branch. | Validation rejects it with the branch path and that of the `SuspendStep`. |
| RN-09 | The maximum nesting depth of flows is 8 (proposed) and the total of expanded steps is bounded. | Exceeding either fails at build time. |
| RN-10 | Deleting a flow in use requires confirmation with the list of uses. | Without confirmation, the deletion does not happen. |

## 6. Data model

### 6.1 Definition

The definition lives in `flows/<Name>.yaml`, a sibling folder of `workflows/` and `schemas/` (not inside `workflows/`, so that it does not mix if someone uses `CreateFromFolderAsync` on it, `YamlPipelineFactory.cs:118-131`). The root key is `flow` instead of `name`, so that a definition passed by mistake as a workflow fails with «Unknown key 'flow'» (`YamlPipelineFactory.cs:179-182`) instead of running half-way. Its form is the following; `parameters` uses a subset of JSON Schema (type, `enum`, `default`, `description`, `minimum`/`maximum`) plus `required: true` on the parameter itself, which is more readable than the JSON Schema list and is translated to it for the catalog:

```yaml
flow: <Nombre>                  # tag de uso; debe coincidir con el nombre del fichero
description: <texto para la paleta>
parameters:                     # type: string|integer|number|boolean|array|object; enum, default
  <param>: { type: <tipo>, description: <texto>, default: <valor>, required: true }  # required excluye default
input: <schema>                 # opcional: contrato de entrada
output: <schema>                # opcional: contrato de salida
steps: [ ... ]                  # cuerpo; mismas reglas que un contenedor de steps, ids locales
```

### 6.2 Instance

```yaml
- id: <idDeInstancia>           # único en el documento, como cualquier step
  type: <Nombre>
  <param>: <valor>              # los parámetros con default pueden omitirse
```

### 6.3 Three flows extracted from `advanced-story`

`advanced-story.yaml` repeats three patterns: writer with draft saving (`:25-50`, twice almost identical), the critical chain rewrite-publication (`:51-69`) and «prepend the current story, call an LLM and save» (`:79-112`, twice with differences in heading, role and saving).

```yaml
# flows/BorradorGuardado.yaml
flow: BorradorGuardado
description: Escribe un borrador con un rol y unos prompts y lo deja en una clave del contexto.
parameters:
  rol:          { type: string, default: Writers, description: Rol LLM del escritor. }
  promptSistema: { type: string, required: true, description: Prompt de sistema (nombre en prompts/). }
  tono:         { type: string, enum: [neutro, humorístico, oscuro], default: neutro }
  claveBorrador: { type: string, required: true, description: Clave de contexto donde se guarda. }
steps:
  - id: escribir
    type: LlmStep
    profileName: ${{ params.rol }}
    useConversationHistory: false
    systemPrompt: ${{ params.promptSistema }}
    userPrompt: |
      Write a short story (max 300 words), with a ${{ params.tono }} tone, following this outline:

      {{input}}
  - id: guardar
    type: ScriptStep
    script: |
      context.set("${{ params.claveBorrador }}", input);
      return input;
```

```yaml
# flows/RedaccionConCritica.yaml
flow: RedaccionConCritica
description: Dos borradores en paralelo, crítica, reescritura y publicación.
parameters:
  tono:        { type: string, enum: [neutro, humorístico, oscuro], default: neutro }
  rolCritico:  { type: string, default: Critic }
steps:          # sin output: el resultado es texto
  - { id: esquema, type: LlmStep, profileName: Outliner, useConversationHistory: false,
      systemPrompt: outliner_system, userPrompt: outliner_prompt }
  - id: escritores
    type: ParallelStep
    branches:
      - id: borrador1
        type: BorradorGuardado
        promptSistema: writer1_system
        tono: ${{ params.tono }}
        claveBorrador: draft1
      - id: borrador2
        type: BorradorGuardado
        promptSistema: writer2_system
        tono: ${{ params.tono }}
        claveBorrador: draft2
  - id: critica
    type: LlmStep
    outputSchema: CriticData
    profileName: ${{ params.rolCritico }}
    useConversationHistory: false
    systemPrompt: critic_system
    userPrompt: critic_prompt
  - { id: reescribir, type: LlmStep, profileName: Rewriter, useConversationHistory: false,
      systemPrompt: rewriter_system, userPrompt: rewriter_prompt }
  - { id: publicar, type: LlmStep, profileName: Publisher, useConversationHistory: false,
      systemPrompt: publisher_system, userPrompt: publisher_prompt }
```

```yaml
# flows/ConCuentoActual.yaml
flow: ConCuentoActual
description: Antepone el último cuento a la petición, llama a un LLM y opcionalmente guarda la respuesta.
parameters:
  encabezado:    { type: string, default: Petición }
  rol:           { type: string, required: true }
  promptSistema: { type: string, required: true }
  promptUsuario: { type: string, required: true }
  claveGuardado: { type: string, default: "", description: Vacío para no guardar. }
input: UserIntention
steps:
  - id: contexto
    type: ScriptStep
    script: |
      const story = context.get("lastStory");
      if (typeof story !== "string" || story.length === 0) return input;
      return Object.assign({}, input, {
        detailedPrompt: "## Cuento actual\n" + story + "\n\n## ${{ params.encabezado }}\n" + input.detailedPrompt
      });
  - id: responder
    type: LlmStep
    profileName: ${{ params.rol }}
    useConversationHistory: false
    systemPrompt: ${{ params.promptSistema }}
    userPrompt: ${{ params.promptUsuario }}
  - id: guardar
    type: ScriptStep
    script: |
      const key = "${{ params.claveGuardado }}";
      if (key) context.set(key, input);
      return input;
```

With them, the `route` of `advanced-story` looks like this (the previous `classify` and the `default` do not change). The cleanup of `draft1`/`draft2` and the saving of `lastStory` remain in the workflow because they are session decisions, not flow decisions:

```yaml
  - id: route
    type: SwitchStep
    on: input.selectedOption
    cases:
      NewStory:
        - id: redaccion
          type: RedaccionConCritica
          tono: humorístico
        - id: saveStory
          type: ScriptStep
          script: |
            context.set("lastStory", input);
            context.set("draft1", null);
            context.set("draft2", null);
            return input;
      ReviewStory:
        - id: revisar
          type: ConCuentoActual
          rol: StoryReviewer
          promptSistema: reviewer_system
          promptUsuario: reviewer_prompt
          claveGuardado: lastStory
      Questions:
        - id: preguntas
          type: ConCuentoActual
          encabezado: Pregunta
          rol: QuestionsAssistant
          promptSistema: questions_system
          promptUsuario: questions_prompt
```

The passing of `{{input}}` to an inline `userPrompt` of `BorradorGuardado` is necessary because the tone has to reach the text of the prompt and the files in `prompts/` only see `input` and `context` at run time (`PromptTemplateResolver.cs:55-59`); a multi-line inline prompt is painted as a template when there is no file with that name (`PromptTemplateResolver.cs:61-90`). The alternative of exposing the parameters to the prompt files at run time is discussed in §7.3.

## 7. Semantics of the parameters

### 7.1 Types, defaults and requiredness

The types are the JSON Schema ones that the inspector already handles and that the factory checks (`YamlPipelineFactory.cs:461-487`): `string`, `integer`, `number`, `boolean`, `array` and `object`, with `enum` over text. The effective value of a parameter is that of the instance, or its `default`, or an error if it is required; an optional parameter with no default that the instance does not set is substituted by `null`, and as `null` in a step property means «not set» (`YamlPipelineFactory.cs:287-290`), the internal step keeps its own default. That last rule makes an optional parameter such as `maxIterations: ${{ params.vueltas }}` useful without forcing the flow to repeat the default of the `LoopStep`.

### 7.2 When substitution happens

There are two possible moments and the proposal uses both, each with its own syntax. Substitution at **expansion time** rewrites the body before building the steps, and it is the only one that works for structural properties that do not admit a template, such as `profileName` (resolved at deserialization, `YamlLlmStep.cs:240-245`), `maxIterations`, `outputSchema` or a prompt name. It operates on the JSON tree of the body, not on the YAML text, and distinguishes two cases: if the reference occupies the whole scalar value, the value is substituted with its type (integer, boolean, list or object); if it goes inside a text, its textual representation is inserted and the result is text. Map keys (the `cases` of a Switch) also admit textual substitution, because parameterizable `on`/`cases` is a real case (inferred). Substitution at **run time** remains the usual one, `{{ input... }}` and `{{ context... }}` in prompts, `on`, `when` and `message`, and expansion does not touch it: `{{input}}` passes intact to the expanded step.

### 7.3 Syntax

The syntax has to avoid two clashes: `${VAR}`, which the framework expands from environment variables in the configuration with the expression `\${(\w+)}` (`AITaskAgent.Core/Configuration/ConfigurationPatchExtensions.cs:165-173`), and `{{ }}`, which belongs to run time. It should also be plain YAML without quotes, and in YAML a plain scalar cannot start with `%`, `@` or a backtick, and one that starts with `{` opens a flow mapping (not verified with the framework's reader, but it is the grammar of YAML 1.2); `@[path]` is already the file inclusion of the template (`TinyTemplateRendered.cs:334-335`).

| Alternative | Example | Advantages | Disadvantages |
|---|---|---|---|
| A. `${{ params.x }}` | `profileName: ${{ params.rol }}` | Familiar (GitHub Actions), valid plain scalar, not captured by `\${(\w+)}` because after `${` comes `{`, the `params.` prefix leaves room for future namespaces. | It contains `{{ params.x }}`: if something ran unexpanded, the template would paint it empty; it is mitigated because expansion fails on unresolved references (RN-05). Inside a mapping or list in flow style (`{ ... }`) the braces are indicators and the value needs quotes. |
| B. `$(x)` | `profileName: $(rol)` | Short, no braces. | Clashes in `ScriptStep` with JavaScript code that uses `$(`; no namespace; looks like Azure DevOps with other semantics. |
| C. Object form `{ $param: x }` plus A for interpolation | `maxIterations: { $param: vueltas }` | The type is explicit and the tool detects it without parsing text. | Two syntaxes for the same thing; the object does not work inside a prompt, and the property validator would see an object where it expects an integer until expanded. |

The recommendation is **A**, with the escape `$${{` to write the literal text and with the rule that expansion rejects any `${{` that is not a declared `params.<name>`. For the prompt files there is a second piece, optional and for a later phase: that `FlowStep` publishes the effective parameters as template variables of the instance's scope (`{{ flow.tono }}`), taking advantage of the `variables` argument that `PromptTemplateResolver.Resolve` already admits (`PromptTemplateResolver.cs:34-53`). It requires passing that scope through the context without using `Metadata`, which branches of parallel steps and nested flows share (`AITaskAgent.Abstractions/Models/PipelineContext.cs:139-158`), so it is a framework change of size M and it is left as decision D-08.

## 8. Execution semantics

### 8.1 Where expansion happens

| Option | How | Consequences |
|---|---|---|
| A. In `AITaskAgent.Yaml` (recommended) | `FlowRegistry` loaded like `SchemaRegistry`; `BuildStep` consults the flow registry when the step registry does not have the tag and builds a `FlowStep`. | CLI, `YamlPipelineDemo` and any host run the saved YAML; a single place with the rules; the errors come out of the factory as today. Cost: a framework change and its guide. |
| B. Only in the designer | The Core flattens the instances into `GroupStep` before compiling. | The saved YAML does not run outside the designer or with another host's CLI; the contract and the aggregated state are lost in the flattening; two implementations if it is ever brought into the framework. |
| C. Dynamic CLR types | Emit a class per flow and register it with its tag. | The registry rejects a repeated tag with another type (`StepRegistry.cs:51-61`), and reloading a changed definition would require another type with another name; `Describe` takes the schema from the type's properties (`StepRegistry.cs:150-152`), so one property per parameter would have to be emitted; fragile code for nothing that A does not do. |

With A, the factory does in `BuildStep`, for an instance: check the keys against the parameter schema (with `CheckValue`, `YamlPipelineFactory.cs:448-488`), compute the effective values, clone the body, substitute, build the children with the same `BuildStep` and the instance path as prefix, and create the `FlowStep` with `Name = id`, the flow name, the effective parameters and the contract schemas. The definitions are validated when they are loaded (local ids, references, cycles), and what depends on the values (that the role exists, that the value fits the internal property) is validated at each expansion, because only then is the value known.

### 8.2 Ids and paths

Each expanded step is called `<instancePath>.<localId>`, with `.` as separator because `/` is forbidden in ids (`YamlPipelineFactory.cs:228-231`). For the instance `revisar` of `ConCuentoActual` in the case `ReviewStory` of `route`, the local step `responder` is called `revisar.responder` and its cache key is `route/route[ReviewStory]/revisar/revisar.responder`, because the Switch wraps each case in a group called `route[ReviewStory]` (`AITaskAgent.Core/Steps/DeclarativeSwitchStep.cs:67`, `:86`). The prefix is redundant for the cache, which is already unique by path (§2.1), but it is not for two things: the engine check that forbids repeating the name of a step of a higher level (`StepValidation.cs:9-32`) and the designer state indexed by `stepId` (`runReducer.ts:91-93`). Prefixing resolves both without touching the engine or the frontend; the alternative, local names and state by `stepPath`, is discussed in D-06. The expanded names are registered in the same session of ids as the rest of the document, so that a collision of a user id with an expanded name is detected as it is today (`YamlPipelineFactory.cs:233-240`).

### 8.3 Cache and fast-forward

`FlowStep` runs its body inside its `ExecuteAsync`, with its name added to the path, like `LoopStep` (`LoopStep.cs:63-68`), and not like `GroupStep`, which returns its children in `NextSteps` so that the pipeline runs them afterwards (`GroupStep.cs:48-50`, `Pipeline.cs:324-351`). Thus the flow step sees the result of its body, can validate the output contract and emits its end event after the body and not before (inferred from the order of `Pipeline.cs:259-357`). In the cache, the instance is kept with its result and each internal step with its key; when resuming, the instance is not in the cache if something inside suspended (`Pipeline.cs:282-291`), it runs again and its finished children are served from the cache (inferred, same mechanism as the loop). `FlowStep` has `MaxRetries = 1`, like the other containers (`GroupStep.cs:21`), because retrying a whole body would repeat LLM calls already made, and its timeout must not be that of a single step (risk R-04).

### 8.4 Events and aggregated state

The internal steps emit their events as always, with `StepName` equal to the expanded name and `StepPath` with the instance path, which the Core already translates (`RunEventMapper.cs:14-18`). The flow step emits start and end like any step, with the duration of the whole body, which is the aggregated state of the collapsed node (inferred from §8.3). Aggregated tokens and cost are added up by the designer over the events whose `stepPath` starts with the instance path; no new event is needed in the first version.

### 8.5 Context

The proposal is **shared** context, like `GroupStep`: the body reads and writes the same `Metadata` and the same conversation as the one who uses it. It is what the patterns to be extracted do today (`advanced-story.yaml:36`, `:82`, `:96` read and write `lastStory` and the drafts) and what makes the session memory work, which is the initial `Metadata` (`Samples/WorkflowDesigner.Core/Sessions/SessionManager.cs:202`). The cost is assumed explicitly: a flow that writes a fixed key may overwrite that of another instance, and that is why the good practice, which the `BorradorGuardado` example follows, is to receive the key as a parameter. Isolated context (clone on entry, return only the result) is left out of the first version and is D-03.

### 8.6 Result and contract

The result of the flow is that of the last step of the body, as in `GroupStep`. If the definition declares `input`, `FlowStep` validates the input before running the body; if it declares `output`, it validates the result at the end. Both failures are errors of the instance step, with the schema name and the validation detail, using the same `JsonStepResult.Validate` that the pipeline uses for its input (`YamlPipelineFactory.cs:57-66`). `FlowStep` implements `IJsonSchemaStep`, so the factory assigns it the schemas through the existing path (`YamlPipelineFactory.cs:330-343`); a flow in the first position provides its `input` as the `inputSchema` of the pipeline (`:196`) and the name check between steps linked by `dependsOn` works without changes (`:627-633`).

### 8.7 Errors

Construction errors quote the full chain: «Step `revisar.responder` (flow `ConCuentoActual`, instance `revisar` in `advanced-story.yaml` line 80): LLM role `Revisor` is not configured» (Spanish UI/message text in the designer's example), with the line of the definition file when the error is in the body and that of the instance when it is in a parameter. Today the position comes from `YamlJson.Where` over the token, which only knows the line of the document being read (`AITaskAgent.Yaml/Execution/YamlJson.cs:66`), and the designer converts it into a workflow line (`WorkflowCompiler.cs:195-209`); with flows the message has to carry the source file and `Locate` must not attribute to the workflow a line from another file. Run-time errors inside the body propagate as today: the first error stops the body and the flow step returns that error.

### 8.8 Recursion and limits

Direct or indirect recursion is detected when loading the registry, by walking the «flow uses flow» graph of the `type`s in the body, and the error quotes the cycle. Since a `type` could depend on a parameter if `type: ${{ ... }}` were admitted, the first version forbids it, and thus the graph is static. Even without cycles, expansion multiplies: a flow of ten steps used ten times by another used ten times is a thousand steps, and the YAML reader's node cap (`YamlJson.cs:73-76`) counts nodes read, not expanded. A maximum depth of 8 and a cap of expanded steps per pipeline (for example 5,000) are proposed, both as constants of the factory.

### 8.9 Loop control

A `BreakStep` inside the body breaks the loops of the body; if its result came out of the `FlowStep`, it would also break a loop of the workflow that contained the instance (`LoopStep.cs:79-82`), which leaks control through the abstraction. `FlowStep` unwraps it as the loop does and returns a normal result with its value (RN-07). A flow that wants to end the loop of whoever uses it expresses it with its output and a `BreakStep` with `when` in the workflow.

### 8.10 Name scope

Flow names share space with the tags of the step registry, because both go in `type`. The proposed rule is to reject when loading a flow whose name matches a registered tag (RN-01), with exact case as the registry (`StepRegistry.cs:88-89`), but also checking the match ignoring case, because `flows/llmstep.yaml` on Windows is an error waiting to happen. A new tag from an extension that matches an existing flow breaks the loading of the flow, not of the registry, and the message says so; always prefixing (`flow:Name`) would avoid the clash at the cost of a `type` different from the others, and it is D-05.

## 9. Interaction with what is already built

### 9.1 `SwitchStep`

The coherence of the output of the branches of a Switch is noted as pending (`Samples/WorkflowDesignerWeb/PENDIENTES.md:148`), and with flows it gains value because the output of a branch that is a single instance is known from its contract without inspecting the body. The proposal is that the designer validator computes the «declared output» of each branch (the `output` of a flow or the `outputSchema` of the last step) and warns when two branches declare different schemas, without blocking, and that the framework does not check it in the first version because a branch without a declaration does not allow concluding anything. A flow inside a case is built like any step of the case, so the cache key includes the name of the case (§8.2).

### 9.2 `ParallelStep`

An instance is a step, so it works as a branch without changes, as the two instances of `BorradorGuardado` in the example show. The branch runs with cloned context (`ParallelStep.cs:89`) and shares `Metadata` and `StepResults` (`PipelineContext.cs:139-158`), so two instances in parallel branches that write the same key overwrite each other; the key parameter avoids it. Suspension in a branch does not propagate (`ParallelStep.cs:21-24`), and that is why RN-08 rejects a flow that may suspend in a branch, which requires the flow catalog to know whether a flow contains, transitively, a `SuspendStep`.

### 9.3 `LoopStep` and `BreakStep`

An instance inside a loop runs in each turn with its key `loop/Iter_n/instance/...` (`LoopStep.cs:63`), and the loop's `outputIterationToMetadata` is visible to the body through the shared context (`LoopStep.cs:49`, `:57-60`). `BreakStep` control follows the rule of §8.9.

### 9.4 `SuspendStep` and resumption

`SuspendStep` works at the root and inside a group, a loop and a Switch (`AITaskAgent.Core/Steps/SuspendStep.cs:35-40`), and inside a `FlowStep` it works by the same path as in the loop (inferred, §8.3). The suspended path (`PipelineResume.GetSuspendedStepPath`, `AITaskAgent.Core/Execution/PipelineResume.cs:49-53`) includes the instance path and the expanded name. Today the snapshot saves only the workflow YAML (`SuspendedRuns.cs:111-113`), and if resumption expanded the current definitions, a change in the body would move or remove the suspended path and the step would never receive the response. The proposal is to raise the record to version 2 with a map `flows: { name: yamlText }` of all reachable definitions, and that resumption builds the flow registry from that map and not from disk. Schemas and prompts are still read live (`RunManager.cs:504-510`), which is an existing inconsistency that flows do not worsen but do make more visible; including them in the snapshot is part of D-04.

### 9.5 Sessions and memory

The session memory is the initial `Metadata` of the turn (`SessionManager.cs:202`), and with shared context what a flow writes with `context.set` goes to the memory just as if the workflow wrote it. There is no change in `SessionManager`; the only consequence is documentary: the parameter panel must let one see which context keys a flow writes when they are parameters.

### 9.6 Tools and roles

Roles and tools are named in properties (`profileName`, `tools`) and, if they are parameters, they are only known after expanding. The designer validator walks `document.AllSteps()` today, which does not see inside the instances (`Samples/WorkflowDesigner.Core/Documents/WorkflowDocument.cs:23`, `WorkflowCompiler.cs:70-114`), and that has a worse consequence than a lost warning: `UsesLlm` and `UsesTools` decide whether keys are decrypted and tools are built (`WorkflowCompiler.cs:27-52`), so a workflow whose only `LlmStep`s are inside flows would start without decrypted keys (inferred). The Core has to compute those checks over the expanded document.

### 9.7 Validator, reader and layout

The designer's reader, for a `type` that is not in the catalog, does not detect containers (`Samples/WorkflowDesigner.Core/Documents/YamlReader.cs:158-160`, `:194-204`), which for an instance is correct because its keys are scalar or structured parameters. The layout is saved by `stepId` (`docs/designer/architecture.md:51`); a definition has its own `flows/<Name>.layout.json` and the instance occupies a single node in the workflow's layout.

### 9.8 Related `PENDIENTES` items

The level navigation with breadcrumbs and the collapsed groups with aggregated state of the «canvas for large flows» (`PENDIENTES.md:149`) are exactly the UI that needs «enter» an instance, so it is worth building it once for groups and flows. Deep nesting in the UI (`PENDIENTES.md:150`) becomes more likely with nested flows, and this proposal closes the idea noted in `PENDIENTES.md:151`.

### 9.9 Interaction with the per-workflow configuration (hypothesis pending a decision)

The coordinator raises, as an open decision of the user, that the configuration today in `environment.json` (providers, roles, storage, FileTools, MCP) becomes per workflow, in a package with `workflow.yaml`, layout, `config.json` and possibly its `schemas/` and `prompts/`, plus workspace configuration presets applied by copy. It is taken here as a working hypothesis, without considering it closed. Under that hypothesis, flow definitions should live in a **workspace library** (`flows/`) and be used **by reference**, unlike the presets, because the value of a flow is precisely that a change in the definition reaches all its uses; copying them to the package would turn each use into a fork. A private flow of a package (`<package>/flows/`) is reasonable, but in the first version it should not be able to hide a library one with the same name: a duplicate is an error, as in `SchemaRegistry` (`SchemaRegistry.cs:144-148`).

The roles, schemas and prompts named by the body of a flow are resolved against the package of the workflow that uses it, because it is the engine of that run that builds the steps (`RunManager.cs:504-515`). So that a failure does not appear only when running, the flow catalog publishes the **derived requirements** of each definition, computed from the body (literal roles of `profileName`, schemas of `inputSchema`/`outputSchema`/contract, prompts by name, tools) and marking as «depends on parameter X» those that come from a parameter; the validation of a workflow checks those requirements against its package after expanding and gives an error of the type «the instance `revisar` of `ConCuentoActual` requires the role `StoryReviewer`, which does not exist in the configuration of `advanced-story`». Deriving the requirements rather than writing them by hand in the definition is recommended, because a manual list gets out of date. The resumption snapshot would then include the workflow YAML, the definitions used and the package's `config.json` at the moment of suspension (without decrypted secrets), and schemas and prompts of the package if it is decided to freeze them (D-04).

## 10. Designer (UX)

**Palette.** Its own section «Reusable flows», below the current categories (`paletteModel.ts:4-11`), with a common search box, a «New flow» button and, per flow, description and number of uses. The label «Flow» is not reused, because it already names the Core steps.

**Instance node.** Collapsed by default, with the flow name as type, the id, chips with the fixed parameters (those that differ from the default, in bold) and, during a run, the aggregated state (running, ok, error, suspended), the duration and the summed cost. Actions: «Enter», «Expand inline», «Open definition».

**Parameter form.** It is the current inspector fed with the flow's parameter schema, the same as with a registered step (`StepCatalog.cs:80-91`), with the description of each parameter and the indication of required. Inside a definition, each field of an internal step offers «Use parameter…», which inserts `${{ params.x }}` and shows the value as a chip instead of as text.

**Convert selection into flow.** Available with a selection of consecutive sibling steps of the same container (UC-2). If the selection is not consecutive or crosses containers, the action appears disabled with the reason.

**Edit the definition.** Its own canvas with the same tools and a side definition panel (description, parameters with add, remove and order, contract with schema selectors, derived requirements read-only). The breadcrumbs (`advanced-story › route › NewStory › redaccion (RedaccionConCritica) › borrador1 (BorradorGuardado)`) remember from which instance one entered; during a run, the internal nodes show the state of that instance by filtering events by its path.

**Expand inline.** Replaces the instance with a `GroupStep` with the body already substituted and the local ids renamed to unique ids of the document; it is the exit for someone who wants to break the abstraction in one place without affecting the others.

**Rename and delete.** Both show «used in N places» with links. Renaming rewrites the `type` of the uses in the workspace's workflows and flows in the same operation; deleting requires confirmation and leaves the uses as «flow not found».

**Missing definition.** The workflow opens anyway: the instance is painted with a warning, its properties are edited as free text (like any unknown type), validation gives an error with the line and the run does not start. The YAML is not lost on save.

## 11. Changes by layer and phases

| Layer | Change | Size | Depends on |
|---|---|---|---|
| Framework `AITaskAgent.Yaml` | `FlowRegistry` (loading, validation of definitions, cycles, derived requirements), expansion in `BuildStep` with typed substitution, id prefix, errors with source file, registration in `AddAITaskAgentYaml`. | L | — |
| Framework `AITaskAgent.Core` | `FlowStep` (runs the body like `LoopStep`, validates contract, unwraps `BreakStepResult`, own timeout); `StepValidation` and `ValidateRequiredContext` walk it as a container. | M | — |
| Framework, optional | Template variable scope per instance (`{{ flow.x }}`) without `Metadata`. | M | D-08 |
| Designer Core | `WorkspaceStore` with `flows/`; dynamic flow catalog; `PreCheck`, `UsesLlm` and `UsesTools` over the expanded document; multi-file `Locate`; snapshot v2; use analysis for impact and renaming. | L | Framework |
| Web API | `GET/PUT/DELETE /api/flows/{name}`, `GET /api/flows`, `POST /api/flows/validate`, `GET /api/flows/{name}/usages`, renaming. | M | Core |
| CLI | Load the workspace's `flows/`; `list-steps` shows flows; `validate` accepts a definition. | S | Core |
| Frontend | Palette section, instance node, parameter form, definition canvas with breadcrumbs, event filtering by path, convert and expand, impact dialogs. | L | API |

**F1, framework and CLI.** Flow registry, expansion, `FlowStep` and CLI. Accepted when the `advanced-story` rewritten in §6.3 compiles and runs with the CLI and an LLM double, two instances of the same flow coexist, a cycle and a badly typed parameter fail with messages that quote file and line, and a suspension inside a flow in a loop resumes.

**F2, designer Core.** Dynamic catalog, validation with localized errors in the correct file, run and snapshot v2. Accepted when `/workflows/validate` and `/runs` work on the rewritten workflow, an `LlmStep` present only inside a flow receives decrypted keys, and a resumption after editing the definition uses the snapshot.

**F3, UI for use and editing.** Palette, instance node, parameters, definition canvas with breadcrumbs and aggregated state. Accepted when a person creates a flow, uses it twice in a Switch with different parameters, runs it and sees the state of each instance and of its internal steps.

**F4, extraction and navigation.** Convert selection, expand inline, impact of renaming and deleting, and the level navigation shared with groups. Accepted when converting and then expanding returns an equivalent document, and renaming updates all the uses in the workspace.

## 12. Risks and discarded alternatives

**Risks.**

- **R-01, long names.** The instance prefix lengthens the names in events and logs (`a.b.c.step`); it is accepted because the designer shows them relative to the instance and the depth is bounded.
- **R-02, shared context.** Two instances that write the same key overwrite each other without warning; it is mitigated with the convention of receiving the keys as a parameter and with derived requirements that list the literal keys of `context.set` (only approximately deducible in scripts).
- **R-03, changes to definitions without version control.** A change breaks all users at once; it is mitigated with the impact warning and with validation of all the affected workflows on save.
- **R-04, timeout.** If `FlowStep` inherits the default per-step timeout (one minute, `TimeoutOptions.cs:12`), a flow with several LLM calls will fail; it needs its own timeout (none by default, or the configured sum) and to check what `LoopStep` does today in the same situation (not verified).
- **R-05, errors in another file.** The designer locates errors by lines of the workflow (`WorkflowCompiler.cs:195-209`); if it is not adapted, it will point to wrong lines.
- **R-06, incomplete `UsesLlm`.** Without the change of §9.6, workflows with LLM only inside flows fail at run time with an unclear key error (inferred).

**Discarded alternatives.**

- **A `flows:` section inside the workflow's own YAML.** It solves reuse within one document but not between workflows, which is half of the value, and it forces copying definitions.
- **A single `FlowStep` type with `flow:` and `with:`** (`type: FlowStep`, `flow: ConCuentoActual`, `with: {...}`). It is simpler to implement and needs no name scope, but it contradicts the request to use the flow as one more step and leaves the parameter form without its own schema in the catalog; it stays as plan B if the name scope gave problems.
- **Expansion only in the designer** and **dynamic CLR types**, for the reasons in the table of §8.1.
- **Textual substitution over the YAML before parsing.** It loses types, breaks the indentation with multi-line values and opens YAML injection with a value containing `:` or line breaks.
- **References to parameters with `{{ }}`.** It mixes expansion and execution in the same syntax and, since an unresolved marker is painted empty (`TinyTemplateRendered.cs:100-107`), errors would pass in silence.

## 13. Open decisions for the user

Answer each row with «de acuerdo» (agreed) or with the option you prefer.

| Id | Decision | Options | Recommendation | Why | Answer |
|---|---|---|---|---|---|
| D-01 | Parameter syntax | A `${{ params.x }}`; B `$(x)`; C object `{ $param: x }` + A | A | Plain YAML scalar, does not clash with `${VAR}` nor with JS, fails if it does not resolve. | |
| D-02 | Where it expands | Framework; designer only; CLR types | Framework | The saved YAML runs with any host. | |
| D-03 | Context | Shared; isolated; isolated with list of exported keys | Shared in v1 | It is what the current patterns and the session memory do. | |
| D-04 | Version that a resumption runs | Live definition; snapshot of definitions; snapshot of definitions, schemas and prompts | Snapshot of definitions (and decide schemas and prompts separately) | With the live one, the suspended path can disappear. | |
| D-05 | Scope and name collision | Reject flow with a tag name; mandatory prefix `flow:Name`; the tag wins silently | Reject | Uniform `type` and explicit error on load. | |
| D-06 | Identity of the internal steps | Prefix `instance.local`; local names and state by `stepPath` | Prefix | Avoids the engine's naming rule and does not touch the frontend. | |
| D-07 | Where the definitions live (with §9.9) | Library `flows/` by reference; copy in each package; both without hiding | Library by reference, private per package without hiding | The copy cancels the propagation of changes. | |
| D-08 | Parameters visible in prompt files | No (expansion only); yes, `{{ flow.x }}` in a later phase | No in v1, yes in a later phase | It requires a new variable scope in the framework. | |
| D-09 | Requirements of a flow | Derived from the body; declared by hand; both | Derived | A manual list gets out of date. | |
| D-10 | Output coherence of the Switch | Warning in the designer; error in the framework | Warning in the designer | Without a declaration nothing can be concluded. | |

## 14. Acceptance test cases

1. A flow with one parameter of each type and defaults is used without setting any, and each internal step receives the default value, or its own when the parameter's default is `null`.
2. `maxIterations: ${{ params.vueltas }}` with `vueltas: "3"` (text) fails at build time because the property expects an integer; with `3` it builds.
3. An instance with a missing required parameter, another with an unknown key and another with `outputSchema` fail with the instance id and line.
4. Two instances of the same flow at the root and in two cases of a Switch compile and their cache keys are different.
5. A user id `a.b` and an instance `a` with local step `b` produce the duplicate-id error.
6. `A → B → A` fails when loading the flows; a chain of 9 levels fails with the instance path.
7. A flow with `input: UserIntention` receives an input that does not meet it and returns an error without running its first step; with `output` unmet it returns an error at the end.
8. A flow whose last step is a `BreakStep`, used inside a `LoopStep` of the workflow, does not break the workflow's loop.
9. A `SuspendStep` inside a flow inside a loop suspends at `loop/Iter_1/inst/inst.preguntar` and resumes with the response.
10. After suspending, the definition is edited and then deleted; resumption keeps working with the snapshot.
11. A flow with `SuspendStep` in a `ParallelStep` branch is rejected by validation.
12. A workflow whose only `LlmStep` is inside a flow runs with decrypted encrypted keys.
13. The CLI runs the rewritten `advanced-story` with an LLM double and produces the same output as the original.
14. An error in line 12 of `flows/ConCuentoActual.yaml` is shown with that file and that line, not with line 12 of the workflow.
15. Renaming `ConCuentoActual` updates the two uses in `advanced-story` and validation stays clean; deleting it leaves both nodes as «flow not found» without losing the YAML on save.
16. Converting the steps `reviewContext`, `storyReviewer` and `saveRevisedStory` into a flow and then expanding returns a document that runs the same.
