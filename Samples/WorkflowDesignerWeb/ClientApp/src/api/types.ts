// Tipos del contrato con el backend (docs/designer/architecture.md §2-§7). Es el único sitio donde se describen
// los DTO: domain/, state/ y features/ los importan de aquí.

// ---------------------------------------------------------------------------------------------------------------
// JSON
// ---------------------------------------------------------------------------------------------------------------

export type JsonValue = string | number | boolean | null | JsonValue[] | { [k: string]: JsonValue };
export type JsonObject = { [k: string]: JsonValue };

/** JSON Schema (draft-07 en la práctica). Se tipan los campos que usan los formularios; el resto pasa tal cual. */
export interface JsonSchema {
  $schema?: string;
  $ref?: string;
  title?: string;
  description?: string;
  type?: JsonSchemaType | JsonSchemaType[];
  properties?: Record<string, JsonSchema>;
  required?: string[];
  items?: JsonSchema;
  enum?: JsonValue[];
  default?: JsonValue;
  format?: string;
  minimum?: number;
  maximum?: number;
  minLength?: number;
  maxLength?: number;
  additionalProperties?: boolean | JsonSchema;
  oneOf?: JsonSchema[];
  anyOf?: JsonSchema[];
  /** Pista de editor (extensión propia): 'multiline', 'code:javascript', 'template', 'tools'; en parámetros de plantilla, 'profile' y 'prompt'. */
  'x-editor'?: string;
  /** Propiedad literal (extensión propia): no admite plantillas `{{ }}` (p. ej. `ExecStep.executable`); el inspector lo avisa. */
  'x-literal'?: boolean;
  /** Esquemas de los tipos de servicio LLM: dónde se escribe el valor en la configuración (`BaseUrl`, `Inference.<Clave>`, `Inference.Options.<Clave>`). */
  'x-path'?: string;
  /** Dónde se puede dar el valor: `provider`, `profile` y/o `step`. */
  'x-scope'?: string[];
  /** El valor es un secreto (se teclea como contraseña). */
  'x-secret'?: boolean;
  [extra: string]: unknown;
}

export type JsonSchemaType = 'string' | 'number' | 'integer' | 'boolean' | 'object' | 'array' | 'null';

// ---------------------------------------------------------------------------------------------------------------
// Documento (§4) y layout (§2)
// ---------------------------------------------------------------------------------------------------------------

/** Valor de un contenedor: lista (`steps`, `default`, `branches`) o mapa de listas (`cases`). */
export type ContainerValue = StepNodeDto[] | Record<string, StepNodeDto[]>;

export interface StepNodeDto {
  id: string;
  /** Tag del step; ausente = GroupStep implícito. */
  type?: string;
  /** Solo en el primer nivel. */
  dependsOn?: string[];
  inputSchema?: string;
  outputSchema?: string;
  /** Hooks del step (§14): slot → nombre registrado. */
  hooks?: Record<string, string>;
  /** Validadores semánticos (nombres registrados), en orden. */
  validators?: string[];
  /** Validadores del resultado (nombres registrados o `schema:<Nombre>`), en orden. */
  resultValidators?: string[];
  /** Propiedades que no son contenedor, tal como en el YAML. */
  properties: Record<string, JsonValue>;
  /** Por nombre de propiedad contenedora. */
  containers?: Record<string, ContainerValue>;
}

export interface WorkflowDocumentDto {
  name: string;
  steps: StepNodeDto[];
}

export interface XYPosition {
  x: number;
  y: number;
}

export interface ViewportDto {
  x: number;
  y: number;
  zoom: number;
}

/**
 * `workflows/<nombre>.layout.json`. El layout es automático (2026-10-20): la vista ya no guarda posiciones por caja (`positions`
 * queda en `{}` por compatibilidad con el formato; los ficheros antiguos se leen y se ignoran). Lo que sí se guarda es la
 * dirección del layout, los contenedores plegados y la vista.
 */
export interface WorkflowLayoutDto {
  version: 1;
  positions: Record<string, XYPosition>;
  viewport?: ViewportDto;
  collapsed?: string[];
  /** Dirección del layout automático: `TB` (arriba → abajo, por defecto si falta) o `LR` (izquierda → derecha). */
  direction?: 'TB' | 'LR';
}

// ---------------------------------------------------------------------------------------------------------------
// Catálogo (§5)
// ---------------------------------------------------------------------------------------------------------------

export type StepCategory = 'flow' | 'llm' | 'script' | 'csharp' | 'system' | 'other';
export type StructuralField = 'dependsOn' | 'inputSchema' | 'outputSchema' | 'hooks' | 'validators' | 'resultValidators';

/** Un slot de `hooks:` de un tipo de step (§14.5). */
export interface HookSlotDto {
  name: string;
  /** Firma con la que se escribe un hook del slot. Desde 2026-10-23, en un slot «alrededor», la forma sin `next`: `Func<TArgs, Task>`. */
  signature: string;
  description?: string;
  /** Tipo de retorno del método que escribe el diseñador (`Task` en un slot «alrededor»). Ausente en servidores antiguos: se deduce de `signature`. */
  returnType?: string;
  /** Parámetros del método como código C#, en orden. */
  parameters?: HookParameterDto[];
  /** false = algún tipo de la firma no lo referencia la unidad C# del paquete (un método para el slot no compilaría allí). */
  unitCompatible?: boolean;
  /** Cabecera de comentarios `//` con solo la estructura de `args` (miembro, tipo y acceso); la pone el servidor delante de cada stub de C#. */
  header?: string;
  /** Todas las firmas que el motor enlaza al slot (la sin `next` y, en un slot «alrededor», la antigua con `next`). Ausente = solo `signature`. */
  signatures?: string[];
  /** Lenguajes en que se puede escribir un hook del slot. Ausente = solo C#. */
  languages?: ('csharp' | 'javascript')[];
  /** Por qué el slot es solo C# (argumentos con comportamiento o slot síncrono). */
  jsUnsupported?: string;
  /** Cabecera `//` de una función JavaScript del slot: la estructura de `args`. */
  jsHeader?: string;
  /** Miembros de `args` de una función JavaScript del slot (para completar `args.`). */
  jsMembers?: JsMemberDto[];
  /** Tema de ayuda del slot (`GET /help/{topic}`). */
  help?: string;
}

/** Respuesta de `GET /help/{topic}`: el Markdown de un tema de ayuda. */
export interface HelpTopicDto {
  topic: string;
  markdown: string;
}

/** Petición de autocompletado de C# (`POST /code/complete`): con `stepId`, `text` es el cuerpo de ese CSharpStep; sin él, `csharp/shared.cs`. */
export interface CodeCompleteRequest {
  language: 'csharp';
  text: string;
  caret: number;
  /** Paquete abierto cuya unidad (shared.cs, schemas, NuGet) se usa; sin él, solo las referencias del host. */
  packageId?: string | null;
  stepId?: string | null;
}

/** Petición de «Comprobar» (`POST /packages/{id}/code/check`, §14.7): el texto del editor sin guardar; nada se escribe ni se ejecuta en el servidor. */
export interface CodeCheckRequest {
  /** `csharp`: el texto es `csharp/shared.cs`; `javascript`: es la librería `library`. */
  language: 'csharp' | 'javascript';
  text: string;
  /** JavaScript: nombre de la librería (existente o nueva). */
  library?: string;
  /** JavaScript: función que la librería tiene que exportar. */
  function?: string;
}

/** Un problema de «Comprobar»: `line`/`column` (desde 1) son del texto comprobado; `file`, si está en otro fichero (otra librería, un schema). */
export interface CodeCheckDiagnosticDto {
  severity: 'error' | 'warning';
  message: string;
  line?: number | null;
  column?: number | null;
  file?: string | null;
  /** Id del compilador (`CS0103`, `WFCS001`) o `script_syntax`, `js_load`, `js_function`. */
  code?: string | null;
}

/**
 * Petición de «Comprobar» del código de UN step (`POST /packages/{id}/code/check-step`): el cuerpo de un ScriptStep (JavaScript, cuerpo de función
 * con `return`) o de un CSharpStep (C#, cuerpo con `call`), sin guardar. Propuesta del cliente: el `check` de siempre solo entiende `shared.cs`
 * y librerías, y mandarle un cuerpo de step daría errores falsos, por eso va a una ruta propia. Un servidor sin ella contesta 400/404/405 y el
 * diálogo esconde «Comprobar» y lo explica.
 */
export interface StepCodeCheckRequest {
  language: 'csharp' | 'javascript';
  stepType: 'ScriptStep' | 'CSharpStep';
  stepId: string;
  text: string;
}

export interface CodeCheckResponse {
  /** Sin errores (los avisos no cuentan). Ausente con `timedOut`. */
  ok?: boolean;
  diagnostics?: CodeCheckDiagnosticDto[];
  /** JavaScript: las funciones que exporta la librería. */
  exports?: string[];
  /** El servidor no terminó a tiempo. */
  timedOut?: boolean;
}

export interface CodeCompletionItemDto {
  label: string;
  /** Tipo de CodeMirror: class, method, property, variable, namespace, constant, interface, enum, type, keyword. */
  kind: string;
  detail?: string | null;
  boost?: number | null;
  /** Qué es el símbolo, en una línea (el significado de un miembro de `args`, o el resumen de su documentación XML). */
  info?: string | null;
}

export interface CodeCompleteResponse {
  from: number;
  to: number;
  items: CodeCompletionItemDto[];
  /** El servidor no terminó a tiempo (5 s): sin propuestas. */
  timedOut?: boolean;
}

/** Un método de ejemplo para `csharp/shared.cs` (validadores), con la cabecera de parámetros del servidor (`GET /code/snippets`). */
export interface CodeSnippetDto {
  name: string;
  kind: HookKind;
  description: string;
  header: string;
  /** Método completo; el nombre es literalmente `Nombre`. */
  code: string;
  /** Lenguaje del snippet; ausente = `csharp` (servidor antiguo). Los de JavaScript son validadores `js:` de una librería (§18.7). */
  language?: 'csharp' | 'javascript';
  /** Solo en los de JavaScript: los miembros del parámetro `args` que recibe la función. */
  members?: JsMemberDto[];
  /** Tema de ayuda del tipo de validador (`validator`, `resultValidator`). */
  help?: string;
}

/** Un miembro del parámetro `args` de un validador JavaScript (`args.result`, `args.vars`, `args.step`, `args.step.name`). */
export interface JsMemberDto {
  path: string;
  type: string;
  /** «solo lectura» o «lectura/escritura». */
  access: string;
  meaning: string;
  /** Si un validador de resultado (`resultValidators:`) también lo recibe. */
  resultValidator: boolean;
}

export interface CodeSnippetsDto {
  snippets: CodeSnippetDto[];
}

export interface HookParameterDto {
  type: string;
  name: string;
}

/** Lo que registra el servidor: un hook (`hooks:`), un validador (`validators:`) o un validador de resultado (`resultValidators:`). */
export type HookKind = 'hook' | 'stepValidator' | 'resultValidator';

export interface HookInfoDto {
  name: string;
  kind: HookKind;
  signature: string;
  description?: string;
  /** `host`, `di` o `unit:<paquete>`. */
  source: string;
}

export interface ContainerSpecDto {
  name: string;
  kind: 'list' | 'map';
  description?: string;
  /**
   * Cómo se ejecutan los elementos de una lista: en el orden declarado (por defecto) o a la vez (`branches` de
   * ParallelStep). Campo opcional añadido por el frontend; véase «Desviaciones» en architecture.md.
   */
  execution?: 'sequential' | 'parallel';
}

export interface StepTypeDto {
  tag: string;
  description: string;
  category: StepCategory;
  /** Describe(tag).Parameters sin los contenedores. */
  parameters: JsonSchema;
  containers: ContainerSpecDto[];
  structural: StructuralField[];
  /** Slots de `hooks:` del tipo (vacío o ausente si no deriva de StepBase / servidor antiguo). */
  hookSlots?: HookSlotDto[];
  /** El plugin que aporta el step (§25.9) y su versión exacta cargada; ausente en los pasos del motor y del host. */
  plugin?: PluginOriginDto;
}

/** Un valor posible de `Providers.<n>.ServiceType` y si el motor sabe preguntarle sus modelos. */
export interface ServiceTypeDto {
  name: string;
  listsModels: boolean;
  /** El modelo puede ser un texto que el listado no trae (combobox); false = solo los listados. Ausente en servidores antiguos. */
  allowsCustomModel?: boolean;
  /**
   * JSON Schema plano de la configuración del tipo: `properties` por clave tal como se escribe en la configuración, cada una con
   * `x-path`, `x-scope` y opcionalmente `x-secret`; `required` y `additionalProperties: false` en la raíz. Ausente en servidores antiguos.
   */
  schema?: JsonSchema;
}

export interface LlmCatalogDto {
  serviceTypes: ServiceTypeDto[];
}

/** Valores por defecto y límites de la sección `Timeouts` (segundos). */
export interface TimeoutDefaultsDto {
  defaultWorkflowSeconds: number;
  defaultStepSeconds: number;
  maxSeconds: number;
  /** Tipos de step que contienen otros steps: sin valor propio usan el límite del workflow, no el del step. */
  containerTags: string[];
}

export interface CatalogDto {
  steps: StepTypeDto[];
  /** Los plugins cargados; los pendientes de confianza o con error están en `GET /plugins`. Las `IExtension` integradas ya no se listan. */
  plugins: PluginDto[];
  /** Ausente en servidores antiguos. */
  llm?: LlmCatalogDto;
  timeouts?: TimeoutDefaultsDto;
  /** Problemas de plugins y pasos que no se pudieron describir; ausente o vacío si no hay. */
  pluginProblems?: PluginProblemDto[];
}

/** Un modelo que el proveedor dice tener (`POST /packages/{id}/providers/{name}/models`). */
export interface ProviderModelDto {
  name: string;
  displayName?: string;
  contextWindow?: number;
  inputPricePerMillion?: number;
  outputPricePerMillion?: number;
  cachedInputPricePerMillion?: number;
}

export interface ProviderModelsDto {
  models: ProviderModelDto[];
  /** `api` (recién preguntado), `cache` o `builtin` (lista fija: el servicio no tiene a quién preguntar, como `claude-code`). */
  source: 'api' | 'cache' | 'builtin';
}

// ---------------------------------------------------------------------------------------------------------------
// Workflows (§6)
// ---------------------------------------------------------------------------------------------------------------

export interface WorkflowFileDto {
  document: WorkflowDocumentDto;
  layout: WorkflowLayoutDto;
  yaml: string;
}

export interface SaveWorkflowRequest {
  document: WorkflowDocumentDto;
  layout: WorkflowLayoutDto;
}

export interface YamlDto {
  yaml: string;
}

export interface ValidationErrorDto {
  message: string;
  line?: number;
  column?: number;
  stepId?: string;
  /** Código estable cuando el problema lo tiene (`secrets_locked`, `wrong_master_key`…): se decide por él, nunca por el texto. */
  code?: string;
  /** Otro fichero que el YAML al que se refiere `line` (`csharp/shared.cs`, la unidad C# del paquete); ausente para el YAML. */
  file?: string;
  /** Código de un step C#: línea (desde 1) dentro del código; `line` es la del YAML y `column`, la de la línea del código. */
  codeLine?: number;
}

export interface ValidationWarningDto {
  message: string;
  stepId?: string;
}

export interface ValidationResultDto {
  ok: boolean;
  errors: ValidationErrorDto[];
  /** No afecta a `ok` (dependsOn heredado, schemas o prompts huérfanos…). Ausente en servidores anteriores. */
  warnings?: ValidationWarningDto[];
}

/** Cuerpo del 422 de `POST /workflows/from-yaml`. */
export interface FromYamlErrorDto {
  errors: ValidationErrorDto[];
}

// ---------------------------------------------------------------------------------------------------------------
// Configuración del paquete (config.json; antes environment.json, con la forma de AITaskAgent:LlmProviders)
// ---------------------------------------------------------------------------------------------------------------

export interface InferenceSettingsDto {
  Temperature?: number;
  MaxTokens?: number;
  JsonSupport?: boolean;
  [extra: string]: JsonValue | undefined;
}

export interface ProviderDto {
  ServiceType: string;
  BaseUrl?: string;
  /** `${VARIABLE}`; si no lo es, el backend lo devuelve enmascarado. */
  ApiKey?: string;
  Inference?: InferenceSettingsDto;
  [extra: string]: JsonValue | InferenceSettingsDto | undefined;
}

/** Un perfil LLM: proveedor, modelo, inferencia y fallbacks. Sin `SystemPrompt` ni `Skills` (van en un agente). */
export interface ProfileDto {
  Provider: string;
  Model: string;
  Inference?: InferenceSettingsDto;
  [extra: string]: JsonValue | InferenceSettingsDto | undefined;
}

/** `ProfileDefaults`: valores que heredan todos los perfiles (el valor del propio perfil gana, y este gana al del proveedor). */
export interface ProfileDefaultsDto {
  Inference?: InferenceSettingsDto;
  [extra: string]: JsonValue | InferenceSettingsDto | undefined;
}

export interface FallbackProviderDto {
  Provider: string;
  Model: string;
}

/** Almacén de contexto o de conversación (§10.1). `Directory` es obligatorio si `Type` no es `memory`. */
export interface StorageEntryDto {
  Type?: string;
  Directory?: string;
}

export interface StorageDto {
  Context?: StorageEntryDto;
  Conversation?: StorageEntryDto;
}

export interface FileToolsDto {
  Enabled?: boolean;
  /** Vacío = directorio de trabajo del proceso que ejecuta. */
  RootDirectory?: string;
  AdditionalAllowedDirectories?: string[];
}

/** Servidor MCP (§10.1). Los valores de `EnvironmentVariables` y `Headers` son secretos (centinela `********`). */
export interface McpServerDto {
  Name?: string;
  TransportType?: string;
  Command?: string;
  Arguments?: string[];
  WorkingDirectory?: string;
  EnvironmentVariables?: Record<string, string>;
  Url?: string;
  Headers?: Record<string, string>;
  TimeoutSeconds?: number;
}

/** Las claves van como en `config.json` (PascalCase, igual que la sección de configuración). */
/** Límites de tiempo, en segundos enteros (`Steps`: tag del step → segundos). */
export interface TimeoutsDto {
  DefaultWorkflowTimeout?: number;
  DefaultStepTimeout?: number;
  /** Una llamada a una herramienta (`AITaskAgent:Timeouts:DefaultToolTimeout`); ausente = sin límite. */
  DefaultToolTimeout?: number;
  Steps?: Record<string, number>;
}

export interface EnvironmentDto {
  Providers: Record<string, ProviderDto>;
  Profiles: Record<string, ProfileDto>;
  DefaultProfile?: string;
  FallbackProviders?: FallbackProviderDto[];
  ProfileDefaults?: ProfileDefaultsDto;
  Storage?: StorageDto;
  FileTools?: FileToolsDto;
  Mcp?: McpServerDto[];
  Timeouts?: TimeoutsDto;
  /** Configuración propia de cada plugin (§25.9): `{ <id>: {...} }`. */
  Plugins?: Record<string, unknown>;
}

export interface PromptDto {
  text: string;
}

// ---------------------------------------------------------------------------------------------------------------
// Ejecuciones (§6-§7)
// ---------------------------------------------------------------------------------------------------------------

/** Contexto inicial de una ejecución (§10.3). */
export interface RunContextDto {
  metadata?: JsonObject;
  conversationId?: string;
}

/**
 * `package` es el id del paquete (§9.2). Sin `document` se ejecuta el contenido guardado o el de la copia de trabajo
 * según `source` (por defecto `working`); con `document`, ese documento con los recursos y la configuración del paquete.
 */
export interface StartRunRequest {
  package: string;
  source?: 'working' | 'saved';
  document?: WorkflowDocumentDto;
  input: JsonValue;
  context?: RunContextDto;
}

export interface StartRunResponse {
  runId: string;
}

export type RunStatus = 'running' | 'suspended' | 'completed' | 'failed' | 'cancelled';

export interface RunInfoDto {
  runId: string;
  status: RunStatus;
  startedAt: string;
  finishedAt?: string;
  result?: JsonValue;
  error?: string;
  /** Tipo del fallo de una ejecución fallida: `Timeout`, `WorkflowTimeout`, `Cancelled`, `LlmHttp401`, `Validation`, `Exception:<Tipo>`... */
  errorType?: string;
}

export type RunEventType =
  | 'run.started'
  | 'run.completed'
  | 'run.failed'
  | 'run.cancelled'
  | 'run.suspended'
  | 'run.resumed'
  | 'step.started'
  | 'step.completed'
  | 'step.progress'
  | 'step.timeout'
  | 'step.retry'
  | 'branch.started'
  | 'branch.completed'
  | 'llm.response'
  | 'tool.started'
  | 'tool.completed'
  | 'log';

export interface RunEventDto {
  seq: number;
  runId: string;
  ts: string;
  type: RunEventType;
  /** Id del step (último segmento del StepPath; los ids son únicos). */
  stepId?: string;
  stepPath?: string;
  level?: 'info' | 'warning' | 'error';
  message?: string;
  /**
   * step.completed: success, durationMs, error, errorType (si falla); run.failed: success, durationMs, error, errorType; llm.response: model, promptTokens, completionTokens, costUsd;
   * run.suspended: stepId, stepPath, marker, message, dataToReview, rejectionReason?; run.resumed: resumedFrom.
   */
  data?: Record<string, JsonValue>;
}

/** Eventos que cierran el flujo de una ejecución. Suspender cierra ese runId: reanudar abre otro nuevo. */
export const TERMINAL_RUN_EVENTS: ReadonlySet<RunEventType> = new Set(['run.completed', 'run.failed', 'run.cancelled', 'run.suspended']);

// ---------------------------------------------------------------------------------------------------------------
// Tools, suspensión y reanudación (§10.2-§10.3)
// ---------------------------------------------------------------------------------------------------------------

export interface ToolDto {
  /** Lo que se pone en `tools: [...]`: el nombre de la tool, o su nombre cualificado si otra tool tiene el mismo nombre (una entrada extra del listado). */
  name: string;
  description: string;
  /** `FileTools`, `Mcp:<servidor>`, `Plugin:<id>` o `Host`. */
  source: string;
  parameters: JsonSchema;
  /** `<origen>:<nombre>` (`FileTools:view_file`, `Plugin:Acme.Analysis:view_file`): siempre vale en `tools` y nunca es ambiguo. Falta en un servidor antiguo. */
  qualifiedName?: string;
}

export interface SuspendedRunDto {
  runId: string;
  /** Puede faltar (registro sin nombre de workflow). */
  workflow?: string;
  stepId: string;
  stepPath?: string;
  marker: string;
  message: string;
  dataToReview?: JsonValue;
  rejectionReason?: string;
  resumedFrom?: string;
  suspendedAt: string;
  /** `false`: el contexto se perdió (almacén en memoria tras un reinicio); reanudar daría 409. Ausente = reanudable. */
  resumable?: boolean;
}

export interface ResumeRunRequest {
  response: JsonValue;
}

/**
 * Cuerpo de error del backend: `{ "error": "mensaje" }` con 400/403/404/409/422/423/501. Campos opcionales: `code`
 * (`conflict`, `read_only`, `untrusted_package`, `trust_stale`, `name_conflict`, `not_implemented`, `secrets_locked` (423),
 * `wrong_master_key` y `secret_tampered` (422), `library_item_not_found`, `library_name_conflict`…) y extras según el
 * código: `conflict` y `savedAt` en el 409 de guardar (§4.3), `trust` en el 403/409 de confianza (§8).
 */
export interface ApiErrorBody {
  error?: string;
  errors?: ValidationErrorDto[];
  code?: string;
  conflict?: 'modified' | 'deleted';
  savedAt?: string;
  trust?: TrustDto;
  /** `nuget_restore_failed`: por qué falló (`not_found`, `offline`, `conflict`, `hash_mismatch`...). */
  reason?: string;
  /** `unsaved_changes` (409 al abrir otro workspace): los paquetes abiertos con cambios sin guardar. */
  packages?: { id: string; name: string }[];
  /** `invalid_nuget_settings` (400): todos los problemas de la lista de orígenes. */
  problems?: string[];
  /** `trust_stale` (409) de `POST /plugins`: lo que hay que volver a revisar y lo que hizo el cargador. */
  pending?: TrustRequestDto;
  /** `plugin_install_failed` (422) y `trust_stale` (409): el informe del cargador. */
  report?: LoadReportDto;
}

// ---------------------------------------------------------------------------------------------------------------
// Sesiones: conversación multi-turno (§11). Cada turno es una ejecución nueva en el servidor.
// ---------------------------------------------------------------------------------------------------------------

export type TurnStatus = 'running' | 'completed' | 'failed' | 'cancelled' | 'suspended';

export interface SessionSummaryDto {
  id: string;
  /** Id del paquete al que pertenece la sesión (ausente en sesiones migradas sin paquete). */
  packageId?: string;
  /** Sesión de un paquete que ya no existe. */
  orphaned?: boolean;
  /** Nombre visible del paquete. */
  workflow: string;
  title: string;
  turns: number;
  updatedAt: string;
}

export interface TurnSuspensionDto {
  stepId: string;
  stepPath?: string;
  marker?: string;
  message?: string;
  dataToReview?: JsonValue;
  rejectionReason?: string;
}

export interface TurnDto {
  n: number;
  /** runId del último intento: una reanudación lo sustituye y `resumedFrom` guarda el anterior. */
  runId: string;
  status: TurnStatus;
  input: JsonValue;
  output?: JsonValue;
  error?: string;
  /** Tipo del fallo de un turno fallido (como `RunInfoDto.errorType`). */
  errorType?: string;
  startedAt: string;
  finishedAt?: string;
  durationMs?: number;
  promptTokens?: number;
  completionTokens?: number;
  costUsd?: number;
  suspension?: TurnSuspensionDto;
  resumedFrom?: string;
  /** El servidor guarda solo el principio de entradas y salidas largas; estas marcas lo indican. */
  inputTruncated?: boolean;
  outputTruncated?: boolean;
  /** Claves de memoria que no se arrastraron (solo nombres). */
  warnings?: string[];
}

export interface SessionDto extends SessionSummaryDto {
  conversationId: string;
  /** Claves de `context.set` arrastradas entre turnos. */
  memory: Record<string, JsonValue>;
  createdAt: string;
  items: TurnDto[];
}

export interface CreateSessionRequest {
  /** Id del paquete. */
  package: string;
  title?: string;
}

export interface StartTurnResponse {
  n: number;
  runId: string;
}

// ---------------------------------------------------------------------------------------------------------------
// Paquetes (especificación §4 y §9.2)
// ---------------------------------------------------------------------------------------------------------------

export interface PackageSummaryDto {
  /** Ausente en un zip que no es paquete (`problems` dice por qué). */
  id?: string;
  /** Nombre visible = nombre del fichero sin `.zip`. */
  name: string;
  file: string;
  updatedAt: string;
  description?: string;
  hasSecrets: boolean;
  /** Hay una sesión de edición abierta en el servidor. */
  open: boolean;
  readOnly?: boolean;
  /** `duplicate-id`, `invalid: <motivo>`, `locked: …`. */
  problems?: string[];
}

export interface CreatePackageRequest {
  name: string;
  /** Configuración de la biblioteca con la que empezar (P3). */
  fromConfig?: string;
}

/** `recover` restaura la copia de trabajo huérfana; `discard` la borra y abre el zip tal como está. */
export type RecoveryChoice = 'recover' | 'discard';

export interface OpenPackageRequest {
  recovery?: RecoveryChoice;
}

/** Un servidor MCP de la configuración, tal como lo enseña el diálogo de confianza. */
export interface TrustMcpDto {
  name: string;
  transportType: string;
  command?: string;
  arguments?: string[];
  workingDirectory?: string;
  url?: string;
}

/** Un argumento de un `ExecStep`, con `dynamic` cuando lleva una plantilla (`{{`) que solo se conoce al ejecutar. */
export interface TrustExecArgDto {
  text: string;
  dynamic: boolean;
}

/**
 * Un `ExecStep` del workflow tal como lo enseña el diálogo de confianza: el ejecutable (literal), cada argumento, el directorio
 * de trabajo, los NOMBRES de las variables de entorno que fija (nunca los valores, ni el stdin) y si hereda todo el entorno.
 */
export interface TrustExecDto {
  stepId: string;
  executable: string;
  args: TrustExecArgDto[];
  /** Cuántos de `args` son dinámicos. */
  dynamicArgumentCount: number;
  workingDirectory?: string;
  workingDirectoryDynamic: boolean;
  envNames: string[];
  inheritsAllEnvironment: boolean;
}

/**
 * Qué puede hacer un paquete (§8). `required`: trae servidores MCP, carpetas de FileTools o comandos externos (`ExecStep`) y hay
 * que confirmarlo; si no, el paquete es confiable sin más. `hash` identifica lo mostrado: se devuelve al confiar. `exec` sale del
 * workflow (no de `config.json`) y falta si no hay ningún `ExecStep`; ejecutar exige la confianza, validar no.
 */
export interface TrustDto {
  trusted: boolean;
  required: boolean;
  hash: string;
  mcp?: TrustMcpDto[];
  fileToolsRoot?: string;
  fileToolsDirectories?: string[];
  exec?: TrustExecDto[];
  /** El C# del paquete (§15.5): el código de cada `CSharpStep` y `csharp/shared.cs`, con su hash. Falta si no hay ninguno. */
  csharp?: TrustCSharpDto;
  /** Los paquetes NuGet que cargaría la unidad C# (§16.4): los del lock con su hash, o los declarados si aún no hay lock. Falta si no declara ninguno. */
  nuget?: TrustNugetDto[];
  /** Los plugins cuyos steps usa el paquete (§25.9): su código corre en el proceso del backend. Falta si no usa ninguno. */
  plugins?: TrustPluginDto[];
  /** El JavaScript del paquete (§18.4): sus librerías (JS en el sandbox, sin confianza) y las funciones del host que pide (eso sí la exige). Falta si no tiene nada. */
  scripts?: TrustScriptsDto;
}

/** Una librería JS del diálogo de confianza: el texto con su hash. */
export interface TrustScriptLibraryDto {
  name: string;
  code: string;
  lineCount: number;
  sha256: string;
}

/** Una función del host que el paquete pide: qué hace y si este host se la daría a una ejecución de confianza. */
export interface TrustScriptHostDto {
  name: string;
  description?: string | null;
  granted: boolean;
}

/** El JavaScript de un paquete en el diálogo de confianza (§18.4). */
export interface TrustScriptsDto {
  libraries: TrustScriptLibraryDto[];
  hostFunctions: TrustScriptHostDto[];
}

/** Una función del host que los scripts pueden llamar (`GET /api/script/catalog`, §18.5). */
export interface ScriptHostFunctionDto {
  name: string;
  description?: string | null;
  /** JSON Schema del argumento, o null. */
  argsSchema?: JsonSchema | null;
  /** True si este host estaría dispuesto a dárselas a un paquete de confianza que las pida. */
  grantable: boolean;
  /** Objeto de script de un plugin del que es método (`host.<object>.<method>`): no se pide, lo concede el plugin. Ausente/null en las del host. */
  object?: string | null;
}

/** Lo que ofrece este host a los scripts (§18.5): las funciones del host y las librerías registradas por el host (las del paquete van aparte). */
export interface ScriptCatalogDto {
  hostFunctions: ScriptHostFunctionDto[];
  /** `source`: `plugin:<id>` o `host`. */
  libraries: { name: string; description?: string | null; source?: string }[];
}

/** Una librería JS del paquete abierto (`scripts/<name>.js`). */
export interface ScriptLibraryDto {
  name: string;
  text: string;
  sha256: string;
}

/** El JavaScript del paquete abierto (`GET /packages/{id}/scripts`): sus librerías y las funciones del host que pide (`manifest.requires.hostFunctions`). */
export interface PackageScriptsDto {
  libraries: ScriptLibraryDto[];
  hostFunctions: string[];
}

/** Un plugin del diálogo de confianza: versión, origen, carpeta y hash (NuGet: del `.nupkg`; carpeta: del árbol) y los steps del paquete que lo usan. */
export interface TrustPluginDto {
  id: string;
  version: string;
  origin: PluginOrigin;
  scope?: PluginScope | null;
  folder?: string | null;
  sha512?: string | null;
  steps: string[];
}

/** Un paquete NuGet del diálogo de confianza: versión exacta y SHA-512 del `.nupkg` según el lock (sin hash si no está restaurado). */
export interface TrustNugetDto {
  id: string;
  version: string;
  hash?: string | null;
  direct: boolean;
}

/** Un trozo de C# que el paquete ejecutaría en el proceso del backend: el código tal cual, su tamaño y su SHA-256. */
export interface TrustCSharpCodeDto {
  /** Id del step; null/ausente para `csharp/shared.cs`. */
  stepId?: string | null;
  code: string;
  lineCount: number;
  sha256: string;
}

export interface TrustCSharpDto {
  steps: TrustCSharpCodeDto[];
  shared?: TrustCSharpCodeDto | null;
}

/** `GET/PUT /packages/{id}/csharp/shared`: el texto de `csharp/shared.cs` (null si el paquete no lo tiene; un texto vacío al guardar lo borra). */
export interface SharedCSharpDto {
  text: string | null;
}

/** Un paquete NuGet que el paquete declara (§16.1): `version` es una versión o un rango de NuGet; las versiones flotantes (`1.*`) no se admiten. */
export interface NugetRequirementDto {
  id: string;
  version: string;
}

/** Un paquete del lock (§16.2): versión exacta y hash SHA-512 del `.nupkg`. */
export interface NugetLockPackageDto {
  id: string;
  version: string;
  hash: string;
  direct: boolean;
  dependencies?: string[];
}

/** Un paquete que el host ya trae (conjunto compartido): no se descarga ni se carga el del paquete. */
export interface NugetProvidedDto {
  id: string;
  version: string;
  hostAssembly: string;
}

/** `none`: nada declarado; `notRestored`: declarado y sin lock; `stale`: el lock es de otras declaraciones; `ready`: el lock corresponde. */
export type NugetStatus = 'none' | 'notRestored' | 'stale' | 'ready';

export interface NugetNoteDto {
  level: 'info' | 'warning';
  message: string;
}

/** `GET/PUT /packages/{id}/nuget` y `POST /packages/{id}/nuget/restore` (§16.5). `notes` y `resolved` solo vienen al restaurar. */
export interface NugetStateDto {
  requires: NugetRequirementDto[];
  lock: { packages: NugetLockPackageDto[]; provided: NugetProvidedDto[]; stale: boolean } | null;
  status: NugetStatus;
  sources: string[];
  notes?: NugetNoteDto[];
  resolved?: boolean;
}

/** `GET /packages/{id}/hooks`: los hooks del motor más los de la unidad C# del paquete; `diagnostics` dice por qué faltan los de la unidad. */
export interface PackageHooksDto {
  hooks: HookInfoDto[];
  diagnostics: ValidationErrorDto[];
  /** Nombres de las clases de la unidad marcadas `[ResponseType]`: schemas que un step puede nombrar en `outputSchema` o `schema:`. */
  responseTypes?: string[];
  /** Funciones JavaScript que se pueden nombrar como validador (`js:<librería>.<función>`, §18.7). Ausente en un servidor antiguo. */
  scriptFunctions?: ScriptFunctionDto[];
  /** Por qué una librería no ofrece ninguna función (una línea cada una). */
  scriptProblems?: string[];
}

/** Una función exportada por una librería JS que un step puede usar como validador (`js:<librería>.<función>`). */
export interface ScriptFunctionDto {
  /** `js:stock.inStock`. */
  name: string;
  library: string;
  function: string;
  /** `package`, `plugin:<id>` o `host`. */
  source: string;
}

/** Respuesta de `POST /packages/{id}/open`. Con `recoverable`, no se abre nada (sin `editId`): hay que elegir. */
export interface OpenPackageResult {
  editId?: string;
  readOnly: boolean;
  /** Quién lo tiene abierto, si es de solo lectura. */
  lockedBy?: string;
  /** La copia de trabajo se restauró de una sesión anterior con cambios sin guardar. */
  recovered?: boolean;
  recoverable?: boolean;
  /** La copia de trabajo ya difiere del zip (p. ej. tras recargar la página con la sesión viva). */
  dirty?: boolean;
  /** Confianza (§8). Ausente: se pide aparte con `GET /packages/{id}/trust`. */
  trust?: TrustDto;
}

export interface SavePackageRequest {
  /** Sobrescribe aunque el zip haya cambiado desde que se abrió. */
  force?: boolean;
}

export type SecretsMode = 'keep' | 'strip';

/** Descarga de un paquete (`GET /packages/{id}/export`). */
export interface PackageExportDto {
  blob: Blob;
  fileName: string;
  /** Variables de entorno que el destinatario debe definir (cabecera `X-Required-Variables`). */
  requiredVariables: string[];
}

export interface SecretsStatusDto {
  unlocked: boolean;
  source: 'environment' | 'configuration' | 'session' | null;
  hasEncryptedSecrets: boolean;
  /** Ningún paquete ni configuración de la biblioteca tiene verificador: la contraseña que se escriba pasa a ser la maestra. */
  firstTime?: boolean;
}

/** Resultado de guardar el paquete (`POST /packages/{id}/save`): avisos como el recifrado o «sin contraseña maestra». */
export interface SavePackageResult {
  warnings: string[];
}

/** Qué elementos de la biblioteca hay: configuraciones y, con P3b, plantillas (`/library/{kind}`). */
export type LibraryKind = 'configs' | 'templates';

/** Un elemento de la biblioteca (`LibraryItemSummary` del Core). Un zip ilegible sale sin `id` y con `problems`. */
export interface LibraryItemDto {
  kind: 'config' | 'template';
  name: string;
  file?: string;
  id?: string;
  description?: string;
  updatedAt: string;
  hasSecrets: boolean;
  /** Plantillas: número de steps (los anidados cuentan). */
  steps?: number;
  /** Plantillas: nombres de los parámetros. */
  parameters?: string[];
  /** Plantillas: lo que necesitan de un paquete. */
  requires?: TemplateRequirementsDto;
  /** Plantillas: hash del contenido (el que anota `manifest.templates` al insertar). */
  sha256?: string;
  problems?: string[];
}

export type ApplyMode = 'replace' | 'merge';

/** Cuerpo de `POST /library/configs`: guarda la configuración de un paquete abierto como elemento de la biblioteca. */
export interface CreateLibraryConfigRequest {
  name: string;
  /** Id del paquete (su copia de trabajo). */
  fromPackage: string;
  secrets: SecretsMode;
  description?: string;
}

/** Resultado de `POST /library/configs/{n}/apply`. */
export interface ApplyConfigResultDto {
  mode?: ApplyMode;
  /** Combinar: lo que ambos tenían (se conserva lo del paquete). */
  conflicts: { kind: string; name: string }[];
  /** Claves copiadas que no descifran con la contraseña actual: hay que reintroducirlas. */
  reenter: string[];
  warnings: string[];
  /** Las secciones que se aplicaron (§20.1); ausente = la configuración entera. */
  sections?: string[] | null;
}

/** Informe de `POST /workspace/migrate` (§11). */
export interface MigrationReportDto {
  dryRun: boolean;
  /** Hay un `environment.json` o `workflows/*.yaml` antiguos por migrar. */
  needed: boolean;
  legacyDirectory?: string;
  packages?: { name: string; id?: string; file?: string; created?: boolean; missingSchemas?: string[] }[];
  configLibrary?: string;
  sessions?: number;
  suspendedRuns?: number;
  encryptedKeysPending?: number;
  warnings?: string[];
  errors?: string[];
}

// ---------------------------------------------------------------------------------------------------------------
// Workspace abierto (architecture §13.5): `GET /workspace` y `POST /workspace/open`
// ---------------------------------------------------------------------------------------------------------------

/** Un workspace de la lista de recientes. */
export interface RecentWorkspaceDto {
  path: string;
  name: string;
  /** La carpeta sigue existiendo (un disco desconectado o una carpeta borrada no se pueden abrir). */
  exists: boolean;
  current: boolean;
}

/** El workspace abierto en el servidor. */
export interface WorkspaceInfoDto {
  path: string;
  name: string;
  /** Es la ubicación por defecto (`%USERPROFILE%\WorkflowDesigner\workspaces\default`). */
  isDefault: boolean;
  /** Solo contiene los paquetes de ejemplo que el diseñador siembra. */
  isSample: boolean;
  /** De dónde salió al arrancar: la opción explícita, el último abierto, la ubicación por defecto, o abierto desde la aplicación. */
  source: 'explicit' | 'last' | 'default' | 'opened';
  /** Carpeta del repositorio git que contiene el workspace (un `.git` en ella o por encima); ausente si no está en ninguno. */
  gitRepository?: string;
  dataDirectory: string;
  defaultPath: string;
  recent: RecentWorkspaceDto[];
}

/** Cuerpo de `POST /workspace/open`. */
export interface OpenWorkspaceRequest {
  path: string;
  /** Crea (y siembra con los ejemplos) un workspace en una carpeta nueva o vacía. */
  create?: boolean;
  /** Confirma descartar los cambios sin guardar de los paquetes abiertos (409 `unsaved_changes` sin esto). */
  discard?: boolean;
}

// ---------------------------------------------------------------------------------------------------------------
// Plantillas de steps (especificación §6.3 y §7; rutas reales en «Web P2/P3» de architecture.md)
// ---------------------------------------------------------------------------------------------------------------

/** Lo que una plantilla necesita de un paquete, derivado de su contenido (§7.5). */
export interface TemplateRequirementsDto {
  profiles: string[];
  /** Parámetros con `x-editor: profile`: el formulario ofrece los perfiles del paquete. */
  profileParameters: string[];
  schemas: string[];
  prompts: string[];
  tools: string[];
}

/** `template.yaml`: el `name` es el de la plantilla. */
export interface TemplateDocumentDto {
  name: string;
  description?: string;
  /** JSON Schema de los parámetros (`x-editor: profile|prompt` para los selectores). */
  parameters?: JsonSchema;
  steps: StepNodeDto[];
}

/** `GET /library/templates/{n}`. `manifest` solo se lee en parte. */
export interface TemplateDetailDto {
  manifest: { id?: string; name?: string; description?: string; createdAt?: string; updatedAt?: string; [extra: string]: unknown };
  template: TemplateDocumentDto;
  /** Posiciones relativas de los steps, para la vista previa; ausente si la plantilla no las guarda. */
  layout?: WorkflowLayoutDto | null;
  parameters?: JsonSchema | null;
  requires: TemplateRequirementsDto;
  /** Schemas y prompts que la plantilla lleva (solo nombres: la API no da su contenido). */
  schemas: string[];
  prompts: string[];
  sha256: string;
  warnings: string[];
}

/**
 * Cuerpo de `PUT /library/templates/{n}`: reemplaza descripción, parámetros, steps y layout. `schemas` y `prompts` son opcionales: si se
 * omiten el servidor conserva los que la plantilla ya lleva; si se envían, la plantilla lleva exactamente esos.
 */
export interface TemplateContentDto {
  description?: string;
  parameters?: JsonSchema | null;
  steps: StepNodeDto[];
  layout?: WorkflowLayoutDto | null;
  schemas?: Record<string, string>;
  prompts?: Record<string, string>;
}

export interface InstantiateTemplateRequest {
  /** Id del paquete (debe estar abierto). */
  package: string;
  params?: Record<string, JsonValue>;
  prefix?: string;
  /** Ids del documento que se está editando (puede tener steps sin guardar). */
  existingIds?: string[];
  x?: number;
  y?: number;
}

export interface InstantiateTemplateResult {
  steps: StepNodeDto[];
  stepIds: string[];
  /** Posiciones por id nuevo, con la esquina superior izquierda en (x, y). Vacío si la plantilla no tiene layout. */
  layout?: Partial<WorkflowLayoutDto> | null;
  resources: { schemas: string[]; prompts: string[]; reused: string[]; renamed: Record<string, string> };
  warnings: string[];
}

/** Una entrada de `manifest.templates` comparada con la biblioteca (`GET /packages/{id}/template-origins`). */
export interface TemplateOriginDto {
  template: string;
  templateId?: string;
  sha256?: string;
  insertedAt?: string;
  stepIds: string[];
  status: 'unchanged' | 'changed' | 'missing';
}

export type ParameterCandidateKind = 'profile' | 'prompt' | 'maxIterations' | 'contextKey';

/** Un valor del que se puede hacer parámetro al guardar una selección como plantilla (§7.6). */
export interface ParameterCandidateDto {
  key: string;
  kind: ParameterCandidateKind;
  stepId?: string;
  property?: string;
  value: JsonValue;
  suggestedName: string;
  /** Solo los perfiles vienen marcados. */
  selected: boolean;
}

export interface SuggestTemplateRequest {
  package: string;
  stepIds: string[];
  /** El documento que se está editando (puede tener steps sin guardar). */
  document?: WorkflowDocumentDto;
}

export interface TemplateSelectionDto {
  /** Steps que se guardarían (la selección resuelta, sin los anidados), en orden del documento. */
  stepIds: string[];
  candidates: ParameterCandidateDto[];
  schemas: string[];
  prompts: string[];
  warnings: string[];
}

export interface CreateTemplateRequest {
  name: string;
  description?: string;
  fromPackage: string;
  stepIds: string[];
  /** `key` es la de un candidato; `name`, el nombre del parámetro. */
  parameters: { key: string; name: string; description?: string }[];
  document?: WorkflowDocumentDto;
  overwrite?: boolean;
}

/** Una sección de una configuración que se puede importar sola (§20.1): un checkbox del formulario. `id`: `providers`, `profiles`, `mcp`, `timeouts`, `storage`, `filetools` o `plugins:<id>`. */
export interface ConfigSectionDto {
  id: string;
  label: string;
  /** Cuántos elementos tiene (proveedores, perfiles, servidores; 1 en las secciones enteras). */
  count: number;
  names: string[];
}

/** Un origen NuGet de los ajustes del usuario (§20.2). Sin credenciales: los orígenes con autenticación no están soportados. */
export interface NugetSourceEntryDto {
  name: string;
  /** Carpeta absoluta o URL `https://…/index.json`. */
  source: string;
  enabled: boolean;
}

/** Un origen tal como lo lista `GET /nuget/sources`: `origin` dice de dónde viene y solo los de `settings` se editan. */
export interface NugetSourceViewDto extends NugetSourceEntryDto {
  origin: 'settings' | 'appsettings' | 'env';
  editable: boolean;
}

/** `GET/PUT /nuget/sources`: orígenes y carpeta de caché de la aplicación (no del paquete). */
export interface NugetSettingsDto {
  /** Los que se usan ahora (activos, en orden). */
  sources: string[];
  entries: NugetSourceViewDto[];
  /** La caché en uso. */
  cacheDirectory: string;
  /** `appsettings` (solo lectura), `settings` o `default` (`<data>/nuget`). */
  cacheOrigin: 'appsettings' | 'settings' | 'default';
  /** Lo que guarda el fichero de ajustes para la caché (para editar), o null. */
  cacheSetting?: string | null;
  settingsFile: string;
}

/** Cuerpo de `PUT /nuget/sources`: 400 `invalid_nuget_settings` con `problems` si algo no vale. */
export interface SaveNugetSettingsRequest {
  sources: NugetSourceEntryDto[];
  /** Null o vacío = la de por defecto. */
  cacheDirectory?: string | null;
}

/** `POST /nuget/sources/test`: una carpeta debe existir; una URL https contesta a un GET. */
export interface NugetSourceProbeDto {
  ok: boolean;
  kind: 'folder' | 'url';
  message: string;
  packages?: number | null;
}

/** `GET /nuget/cache`: qué hay en la carpeta de caché en uso. */
export interface NugetCacheInfoDto {
  directory: string;
  exists: boolean;
  files: number;
  packages: number;
  bytes: number;
}

// ---------------------------------------------------------------------------------------------------------------
// Plugins (architecture.md §25.9): una sola unidad instalable global (antes «extensión» y «paquete NuGet de steps»). Origen `folder` o
// `nuget`; los de NuGet se instalan en dos pasos (primero se muestra, luego se confía) y los de carpeta se aprueban igual.
// ---------------------------------------------------------------------------------------------------------------

export type PluginOrigin = 'nuget' | 'folder';
/** De dónde sale la carpeta de un plugin de carpeta: configuración/`--plugins` (`explicit`), `<workspace>/plugins` o `<instalación>/plugins`. */
export type PluginScope = 'explicit' | 'workspace' | 'install';
export type PluginState = 'loaded' | 'pending-trust' | 'error' | 'restart-required';

/** Un código del cargador y su mensaje (el motivo de un `error`, o un aviso de un plugin que sí cargó). */
export interface PluginMessageDto {
  code: string;
  message: string;
}

export interface PluginStepDto {
  tag: string;
  type: string;
}

export interface PluginHookDto {
  name: string;
  kind: 'hook' | 'validator' | 'resultValidator';
  description?: string | null;
}

/** Una cosa que una `IExtension` registra (o declara en `Info()`): `kind` = `step`, `tool`, `toolSource`, `hook`, `validator`, `resultValidator`, `responseType`, `templateSource`, `configuration` o `rootSection`. */
export interface ExtensionEntryDto {
  kind: string;
  name: string;
  type?: string | null;
  description?: string | null;
}

/**
 * La `IExtension` que lleva el plugin. Antes de aprobarlo solo se sabe la clase (por metadatos; `declared` vacío: nada del plugin se ejecuta); cargado,
 * `declared` es lo que dijo `Info()`, `registered` lo que `Register` registró de verdad y `missing`/`extra` la diferencia (el aviso `info-mismatch`).
 */
export interface PluginExtensionDto {
  type: string;
  declared: ExtensionEntryDto[];
  registered: ExtensionEntryDto[];
  /** Declarado por `Info()` y no registrado. */
  missing: ExtensionEntryDto[];
  /** Registrado y no declarado. */
  extra: ExtensionEntryDto[];
}

/** Un plugin tal como lo cuentan `GET /plugins` y el catálogo. `tools` y `configurationSchema` solo vienen si está cargado. */
export interface PluginDto {
  id: string;
  /** Versión registrada (la que cargará el próximo arranque) o la mostrada si la carpeta espera confianza. */
  version: string;
  origin: PluginOrigin;
  state: PluginState;
  scope?: PluginScope | null;
  folder?: string | null;
  sha512?: string | null;
  installedAtUtc?: string | null;
  description?: string | null;
  error?: PluginMessageDto | null;
  /** La versión cargada en este proceso cuando no es `version`. */
  loadedVersion?: string | null;
  steps: PluginStepDto[];
  tools: string[];
  hooks: PluginHookDto[];
  responseTypes: string[];
  hasTemplates: boolean;
  /** JSON Schema de su sección `Plugins.<id>`; los campos secretos llevan `"x-secret": true`. */
  configurationSchema?: JsonSchema | null;
  rootSections: string[];
  warnings: PluginMessageDto[];
  notes: string[];
  /** La `IExtension` del plugin; ausente si no tiene (se carga por descubrimiento de tipos). */
  extension?: PluginExtensionDto | null;
  /** Objetos de script que registra (`host.<name>.<method>(args)`); ausente en un servidor antiguo. */
  scriptObjects?: PluginScriptObjectDto[];
  /** Librerías JS que aporta (carpeta `js/` del plugin); ausente en un servidor antiguo. */
  scriptLibraries?: string[];
}

/** Un objeto de script de un plugin: sus métodos se llaman como `host.<name>.<method>(args)`. */
export interface PluginScriptObjectDto {
  name: string;
  type: string;
  methods: string[];
  description?: string | null;
}

/** El plugin del que viene un tipo de step (`StepTypeDto.plugin`); ausente en los pasos del motor y del host. */
export interface PluginOriginDto {
  id: string;
  version: string;
  origin: PluginOrigin;
}

/** Un problema del fichero de registro, de un plugin o de un paso que el catálogo no pudo describir (`step-describe-failed`: `step` = tag, `folder` = ensamblado). */
export interface PluginProblemDto {
  id?: string | null;
  version?: string | null;
  code: string;
  message: string;
  folder?: string | null;
  step?: string | null;
}

/** Una carpeta donde se buscan plugins de carpeta, su procedencia y si existe ahora en disco. */
export interface PluginRootDto {
  path: string;
  origin: PluginScope;
  exists: boolean;
  /** La raíz heredada `<workspace>/extensions` de la época de las extensiones (su `extension.json` se lee como `plugin.json`, con aviso). */
  legacy?: boolean;
}

export interface TrustDependencyDto {
  id: string;
  version: string;
  sha512: string;
}

/** Lo que el escáner leyó del plugin sin cargarlo (§25.3). `hooks[].kind` llega como `Hook`, `StepValidator` o `ResultValidator`. */
export interface TrustContributionsDto {
  assemblies?: string[];
  steps?: { tag: string; type: string; tagged?: boolean }[];
  tools?: { type: string }[];
  toolSources?: { type: string }[];
  hooks?: { name: string; kind: string; type?: string; method?: string; description?: string | null }[];
  responseTypes?: { name: string; type?: string }[];
  templateSources?: { type: string }[];
  configuration?: { type: string } | null;
  /** Todas las clases `IExtension` públicas y concretas del plugin. */
  extensions?: string[];
  /** El punto de entrada: la única `IExtension` o la que nombra `plugin.json`; ausente si no hay (o hay varias y no se nombró ninguna: `multiple-extensions`). */
  extension?: { type: string } | null;
}

/** Lo que se cargaría y espera la confianza del usuario. `sha512` (y `closure`, en NuGet) se devuelven tal cual al aprobar. */
export interface TrustRequestDto {
  id: string;
  version: string;
  /** NuGet: del `.nupkg`; carpeta: del árbol entero. */
  sha512: string;
  closure: string;
  dependencies: TrustDependencyDto[];
  assemblies: string[];
  kind: 'install' | 'update' | 'changed';
  askedAtUtc: string;
  origin: PluginOrigin;
  folder?: string | null;
  contributions?: TrustContributionsDto | null;
  nativeLibraries?: string[] | null;
}

export interface RegisteredStepDto {
  tag: string;
  type: string;
}

/** `not-concrete`, `generic`, `not-public`, `type-load-failed`… */
export interface SkippedStepDto {
  type: string;
  reason: string;
  message: string;
}

export interface LoadReportDto {
  id: string;
  version: string;
  origin: PluginOrigin;
  folder?: string | null;
  approved: boolean;
  recorded: boolean;
  registered: RegisteredStepDto[];
  skipped: SkippedStepDto[];
  problems: PluginMessageDto[];
  notes: string[];
  restartRequired: boolean;
}

/** Un paquete del repositorio local de `.nupkg` y sus dependencias (`availableIn: 'local-repository'` si ya lo tiene). */
export interface NupkgDependencyDto {
  id: string;
  range: string;
  availableIn?: string | null;
}

/** `POST /plugins/files` (201): lo que se leyó del nuspec del archivo subido. Subir no instala ni carga nada. */
export interface AddNupkgResultDto {
  id: string;
  version: string;
  sha512: string;
  size: number;
  alreadyPresent: boolean;
  dependencies: NupkgDependencyDto[];
}

export interface NupkgPackageDto {
  id: string;
  version: string;
  sha512: string;
  size: number;
  dependencies: NupkgDependencyDto[];
}

/** `GET /plugins/repo`: la carpeta, sus paquetes y los ficheros que no son un paquete válido. */
export interface NupkgRepositoryDto {
  directory: string;
  packages: NupkgPackageDto[];
  problems: PluginMessageDto[];
}

export interface PluginListDto {
  /** Los registrados más las carpetas halladas que esperan confianza o fallaron. */
  plugins: PluginDto[];
  problems: PluginProblemDto[];
  /** Peticiones sin aprobar: un primer paso de instalación o un plugin que cambió desde que se aprobó. */
  pending: TrustRequestDto[];
  roots: PluginRootDto[];
  installDirectory: string;
  cacheDirectory: string;
  /** El repositorio local de `.nupkg` (siempre es un origen de los plugins). */
  repositoryDirectory: string;
  /** Los orígenes NuGet que lee una instalación, el repositorio local primero. */
  sources: string[];
  /** Sin orígenes remotos (https): se instala desde el repositorio local, carpetas y la caché. */
  offline: boolean;
  restartRequired: boolean;
}

/**
 * Cuerpo de `POST /plugins`: NuGet lleva `id` y `version`; una carpeta, `folder` (y `id` opcional). Sin `approved*` es el primer paso (202);
 * con ellos, el segundo.
 */
export interface InstallPluginRequest {
  origin?: PluginOrigin;
  id?: string;
  version?: string;
  folder?: string;
  approvedSha512?: string;
  approvedClosure?: string;
}

/** Resultado del `POST`, discriminado por estado: 200 `installed`, 202 `pending`, 409 `stale` (hay que volver a revisar), 422 `failed`. El 400 lanza `ApiError`. */
export type InstallPluginResult =
  | { kind: 'installed'; restartRequired: boolean; report: LoadReportDto }
  | { kind: 'pending'; pending: TrustRequestDto; report: LoadReportDto }
  | { kind: 'stale'; message: string; pending: TrustRequestDto; report?: LoadReportDto }
  | { kind: 'failed'; message: string; report?: LoadReportDto };

/** `DELETE /plugins/{id}`. */
export interface RemovePluginResult {
  id: string;
  removed: boolean;
  restartRequired: boolean;
  message: string;
}
