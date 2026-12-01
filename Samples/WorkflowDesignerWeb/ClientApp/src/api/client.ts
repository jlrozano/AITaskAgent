// Única capa que habla con el backend (§6 y especificación de paquetes §9.2). El resto de la aplicación recibe un
// `WorkflowApi` por contexto (state/api), de modo que la API real y la simulada (mock.ts) son intercambiables.
import { isValidResourceName } from '../domain/ids';
import { connectResumableSse, type SseConnectionStatus } from './sse';
import type {
  ApiErrorBody,
  ApplyConfigResultDto,
  ApplyMode,
  CatalogDto,
  CreateLibraryConfigRequest,
  CreatePackageRequest,
  CreateTemplateRequest,
  CreateSessionRequest,
  EnvironmentDto,
  HookInfoDto,
  AddNupkgResultDto,
  InstallPluginRequest,
  InstallPluginResult,
  LoadReportDto,
  NupkgRepositoryDto,
  PluginListDto,
  RemovePluginResult,
  TrustRequestDto,
  PackageHooksDto,
  ConfigSectionDto,
  NugetCacheInfoDto,
  NugetRequirementDto,
  NugetSettingsDto,
  NugetSourceProbeDto,
  SaveNugetSettingsRequest,
  NugetStateDto,
  PackageScriptsDto,
  ScriptCatalogDto,
  CodeCompleteRequest,
  CodeCheckRequest,
  CodeCheckResponse,
  StepCodeCheckRequest,
  CodeCompleteResponse,
  CodeSnippetsDto,
  HelpTopicDto,
  SharedCSharpDto,
  InstantiateTemplateRequest,
  InstantiateTemplateResult,
  JsonValue,
  LibraryItemDto,
  LibraryKind,
  MigrationReportDto,
  OpenPackageRequest,
  OpenWorkspaceRequest,
  OpenPackageResult,
  PackageExportDto,
  PackageSummaryDto,
  PromptDto,
  ProviderModelsDto,
  RunEventDto,
  RunInfoDto,
  SavePackageRequest,
  SavePackageResult,
  SaveWorkflowRequest,
  SecretsMode,
  SecretsStatusDto,
  SessionDto,
  SessionSummaryDto,
  StartRunRequest,
  StartRunResponse,
  StartTurnResponse,
  SuggestTemplateRequest,
  SuspendedRunDto,
  TemplateContentDto,
  TemplateDetailDto,
  TemplateOriginDto,
  TemplateSelectionDto,
  ToolDto,
  TrustDto,
  ValidationErrorDto,
  ValidationResultDto,
  WorkspaceInfoDto,
  WorkflowDocumentDto,
  WorkflowFileDto,
  YamlDto,
} from './types';
import { TERMINAL_RUN_EVENTS } from './types';

/** Límite del zip de un paquete (RN-04); se comprueba antes de subirlo. */
export const MAX_PACKAGE_BYTES = 20 * 1024 * 1024;

/** Error de la API: `message` es el `{error}` del backend cuando lo hay; `errors` el detalle de un 422. */
export class ApiError extends Error {
  readonly status: number;
  readonly errors: ValidationErrorDto[];
  /** Resto del cuerpo del error (`code`, `conflict`, `savedAt`…). */
  readonly body: ApiErrorBody;

  constructor(status: number, message: string, errors: ValidationErrorDto[] = [], body: ApiErrorBody = {}) {
    super(message);
    this.name = 'ApiError';
    this.status = status;
    this.errors = errors;
    this.body = body;
  }

  /** `status` 0: no hubo respuesta (servidor caído, red). */
  get isNetwork(): boolean {
    return this.status === 0;
  }

  /** Código de máquina del backend (`secrets_locked`, `untrusted`…), si lo hay. */
  get code(): string | undefined {
    return this.body.code;
  }
}

/** 423 `secrets_locked`: hace falta la contraseña maestra y el servidor no la tiene. */
export function isSecretsLocked(error: unknown): error is ApiError {
  return error instanceof ApiError && error.code === 'secrets_locked';
}

/** 422 `wrong_master_key`: la contraseña no abre el verificador del paquete (o de ningún paquete conocido). */
export function isWrongMasterKey(error: unknown): error is ApiError {
  return error instanceof ApiError && error.code === 'wrong_master_key';
}

/** Errores `{ parameter, message }` de un 422 `invalid_parameters` (el cuerpo trae `errors`; `parameter` vacío = el objeto entero). */
export function parameterErrors(error: unknown): { parameter: string; message: string }[] {
  if (!(error instanceof ApiError) || error.code !== 'invalid_parameters') return [];
  return (error.errors as unknown as { parameter?: string; message?: string }[]).map((e) => ({ parameter: e.parameter ?? '', message: e.message ?? '' }));
}

/** Mensajes de un 422 `invalid_template` (`errors` es una lista de textos). */
export function templateErrors(error: unknown): string[] {
  if (!(error instanceof ApiError) || error.code !== 'invalid_template') return [];
  return (error.errors as unknown as (string | { message?: string })[]).map((e) => (typeof e === 'string' ? e : (e.message ?? ''))).filter(Boolean);
}

export interface RunSubscription {
  onEvent: (event: RunEventDto) => void;
  onStatus?: (status: SseConnectionStatus) => void;
  signal: AbortSignal;
  /** Último `seq` ya recibido: se reanuda a partir del siguiente. */
  after?: number;
}

/**
 * Contrato que implementan la API HTTP y la simulada. Todo lo que es de un paquete lleva su `id` (32 hex de
 * `manifest.id`) y exige que esté abierto (404 si no, §9.2).
 */
export interface WorkflowApi {
  getCatalog(): Promise<CatalogDto>;

  // --- Paquetes -------------------------------------------------------------------------------------------------
  listPackages(): Promise<PackageSummaryDto[]>;
  createPackage(request: CreatePackageRequest): Promise<PackageSummaryDto>;
  /** Sube el zip (`application/zip`); RN-01..05 incumplidas son 422. */
  importPackage(zip: Blob, name?: string): Promise<PackageSummaryDto>;
  /** Con una copia de trabajo huérfana responde `recoverable` sin abrir; se repite con `recovery`. */
  openPackage(id: string, request?: OpenPackageRequest): Promise<OpenPackageResult>;
  /**
   * 409 con `body.conflict` si el zip cambió desde que se abrió; `force` sobrescribe. 423 `read_only` si el paquete es de solo
   * lectura y 423 `secrets_locked` si guardar exige cifrar y no hay contraseña. Devuelve los avisos (recifrado, sin contraseña…).
   */
  savePackage(id: string, request?: SavePackageRequest): Promise<SavePackageResult>;
  /** Id nuevo; la sesión de edición pasa a editar el nuevo zip. */
  saveAsPackage(id: string, name: string): Promise<PackageSummaryDto>;
  /** 409 si hay cambios y no se pide `discard`. */
  closePackage(id: string, discard: boolean): Promise<void>;
  renamePackage(id: string, name: string): Promise<void>;
  deletePackage(id: string): Promise<void>;
  /** El zip guardado; `strip` cambia cada clave por `${WD_<SERVIDOR>_<CLAVE>}` y devuelve las variables a aportar. */
  exportPackage(id: string, secrets: SecretsMode): Promise<PackageExportDto>;
  /** `workflow.yaml` de la copia de trabajo. */
  getPackageYaml(id: string): Promise<string>;
  /** Asigna un id nuevo a una copia con id duplicado (`POST /packages/new-id`, por nombre de fichero: el id es ambiguo). */
  assignNewPackageId(name: string): Promise<PackageSummaryDto>;
  /** Qué puede hacer la configuración del paquete y si ya se confía en ella (§8). */
  getTrust(id: string): Promise<TrustDto>;
  /** Confía en lo mostrado (con su `hash`): permite ejecutarlo y listar sus tools. 409 `trust_stale` si cambió (trae el `trust` actual). */
  trustPackage(id: string, hash?: string, document?: WorkflowDocumentDto): Promise<TrustDto>;

  // --- Contenido del paquete abierto ------------------------------------------------------------------------------
  getWorkflow(id: string): Promise<WorkflowFileDto>;
  saveWorkflow(id: string, body: SaveWorkflowRequest): Promise<YamlDto>;
  /** Sin estado: no necesita paquete. */
  toYaml(document: WorkflowDocumentDto): Promise<YamlDto>;
  /** Un 422 llega como `ApiError` con `errors`. Sin estado. */
  fromYaml(yaml: string): Promise<{ document: WorkflowDocumentDto }>;
  validate(id: string, document: WorkflowDocumentDto): Promise<ValidationResultDto>;
  /** `config.json` del paquete (claves enmascaradas). */
  getConfig(id: string): Promise<EnvironmentDto>;
  /** Devuelve los avisos del guardado (p. ej. «sin contraseña maestra»); 423 `secrets_locked` si exige cifrar y está bloqueado. */
  saveConfig(id: string, config: EnvironmentDto): Promise<string[]>;
  listSchemas(id: string): Promise<string[]>;
  getSchema(id: string, name: string): Promise<JsonValue>;
  saveSchema(id: string, name: string, content: JsonValue): Promise<void>;
  deleteSchema(id: string, name: string): Promise<void>;
  listPrompts(id: string): Promise<string[]>;
  getPrompt(id: string, name: string): Promise<PromptDto>;
  savePrompt(id: string, name: string, text: string): Promise<void>;
  deletePrompt(id: string, name: string): Promise<void>;
  /** Nombres de los prompts que trae un plugin cargado (`GET /plugins/{id}/prompts`, solo lectura); 404 `plugin_not_found` si no está cargado. */
  listPluginPrompts(id: string): Promise<string[]>;
  /** El texto de un prompt de un plugin (`GET /plugins/{id}/prompts/{name}`); no hay forma de escribirlo. */
  getPluginPrompt(id: string, name: string): Promise<PromptDto>;
  /** Tools activas con la configuración del paquete (`GET /packages/{id}/tools`). */
  getTools(id: string): Promise<ToolDto[]>;
  /** Hooks y validadores registrados en el servidor (`GET /hooks`, §14.5). */
  getHooks(): Promise<HookInfoDto[]>;
  /** Los del servidor más los de la unidad C# del paquete abierto (`GET /packages/{id}/hooks`, §15.6). */
  getPackageHooks(id: string): Promise<PackageHooksDto>;
  /** `csharp/shared.cs` del paquete abierto (`GET /packages/{id}/csharp/shared`); `text` null si no lo tiene. */
  getSharedCSharp(id: string): Promise<SharedCSharpDto>;
  /** Escribe `csharp/shared.cs` (y el zip, solo esa entrada); un texto vacío lo borra. */
  saveSharedCSharp(id: string, text: string): Promise<void>;
  /** Paquetes NuGet del paquete abierto (`GET /packages/{id}/nuget`): lo declarado, el lock y su estado (§16.5). */
  getNuget(id: string): Promise<NugetStateDto>;
  /** Guarda lo declarado (`PUT`); 400 `invalid_nuget_requirement` si alguna entrada no vale. El lock se conserva solo si sigue siendo el de estas declaraciones. */
  saveNuget(id: string, requires: NugetRequirementDto[]): Promise<NugetStateDto>;
  /** Resuelve y descarga (`POST .../nuget/restore`): exige confianza (403 `untrusted_package`); 502 `nuget_restore_failed` si no se encuentra un paquete. `force` resuelve de nuevo aunque haya lock. */
  restoreNuget(id: string, force?: boolean): Promise<NugetStateDto>;
  // --- Plugins del workspace (architecture.md §25.9): se instalan en dos pasos -------------------------------------------
  /** Los plugins (cargados, pendientes de confianza, con error), sus problemas, las carpetas donde se buscan y las rutas de instalación (`GET /plugins`). */
  getPlugins(): Promise<PluginListDto>;
  /**
   * Instala un plugin (NuGet por id y versión, o una carpeta). Sin `approved*` el servidor no carga nada y responde `pending` (202) con lo que
   * cargaría; con el `sha512` mostrado instala (`installed`). `stale` (409 `trust_stale`) trae lo que hay que revisar de nuevo; `failed`
   * (422 `plugin_install_failed`) trae el informe. El 400 `invalid_plugin` lanza `ApiError` (`body.problems`).
   */
  installPlugin(body: InstallPluginRequest): Promise<InstallPluginResult>;
  /** Quita el plugin de la lista; sus pasos siguen cargados hasta reiniciar el backend. 404 `plugin_not_found`. */
  removePlugin(id: string): Promise<RemovePluginResult>;
  /** Busca de nuevo en las carpetas de plugins (`POST /plugins/rescan`): lo nuevo queda pendiente de confianza. */
  rescanPlugins(): Promise<void>;
  /**
   * Sube UN `.nupkg` al repositorio local (`POST /plugins/files`, cuerpo crudo `application/octet-stream`). No instala ni carga nada.
   * 400 `invalid_nupkg`, 409 `package_conflict` (mismo id y versión con otros bytes), 413 y 415.
   */
  addPluginFile(file: Blob): Promise<AddNupkgResultDto>;
  /** Los `.nupkg` del repositorio local (`GET /plugins/repo`). */
  getPluginRepository(): Promise<NupkgRepositoryDto>;
  /** Quita un `.nupkg` del repositorio local (`DELETE /plugins/repo/{id}/{version}`); no toca lo instalado. */
  removeFromPluginRepository(id: string, version: string): Promise<void>;
  /** Ajustes NuGet de la aplicación (`GET /nuget/sources`, §20.2): orígenes con su procedencia y carpeta de caché. */
  getNugetSettings(): Promise<NugetSettingsDto>;
  /** Guarda los orígenes y la caché en el fichero de ajustes del usuario y los aplica al backend en marcha; 400 `invalid_nuget_settings` con `problems`. */
  saveNugetSettings(request: SaveNugetSettingsRequest): Promise<NugetSettingsDto>;
  /** «Probar» un origen: una carpeta debe existir, una URL https contesta a un GET (5 s). */
  testNugetSource(source: string): Promise<NugetSourceProbeDto>;
  /** «Ver tamaño»: ficheros, paquetes y bytes de la caché en uso. */
  getNugetCache(): Promise<NugetCacheInfoDto>;
  /** Funciones del host y librerías que ofrece este host a los scripts (`GET /script/catalog`, §18.5). */
  getScriptCatalog(): Promise<ScriptCatalogDto>;
  /** Propuestas de C# de Roslyn sobre la unidad del paquete (`POST /code/complete`); `signal` corta la petición si ya no sirve. */
  completeCode(body: CodeCompleteRequest, signal?: AbortSignal): Promise<CodeCompleteResponse>;
  /** «Comprobar» el texto de un editor de código sin guardarlo (`POST /packages/{id}/code/check`): C# compila la unidad con ese `shared.cs`, JavaScript compila la librería en el worker. */
  checkCode(id: string, body: CodeCheckRequest, signal?: AbortSignal): Promise<CodeCheckResponse>;
  /** «Comprobar» el código de un step de código sin guardarlo (`POST /packages/{id}/code/check-step`, propuesta: ver `StepCodeCheckRequest`). 400/404/405 = el servidor no lo ofrece. */
  checkStepCode(id: string, body: StepCodeCheckRequest, signal?: AbortSignal): Promise<CodeCheckResponse>;
  /** Métodos de ejemplo de `csharp/shared.cs` con su cabecera de parámetros (`GET /code/snippets`). */
  getCodeSnippets(): Promise<CodeSnippetsDto>;
  /** Ayuda de un hook o validador en Markdown (`GET /help/{topic}`; 404 si el tema no existe). */
  getHelp(topic: string): Promise<HelpTopicDto>;
  /** Las librerías JS del paquete abierto y las funciones del host que pide (`GET /packages/{id}/scripts`). */
  getPackageScripts(id: string): Promise<PackageScriptsDto>;
  /** Escribe `scripts/<name>.js` (y el zip, solo esa entrada); un texto vacío la borra. 400 `invalid_script_name` si el nombre no vale. */
  savePackageScript(id: string, name: string, text: string): Promise<void>;
  /** Borra la librería (404 si no existe). */
  deletePackageScript(id: string, name: string): Promise<void>;
  /** Las funciones del host que el paquete pide (`PUT /packages/{id}/script-host`); 400 `unknown_host_function` si alguna no existe. Pedir cambia la confianza que exige el paquete. */
  savePackageScriptHost(id: string, hostFunctions: string[]): Promise<string[]>;
  /**
   * Los modelos que el proveedor `name` del paquete dice tener (`POST /packages/{id}/providers/{name}/models`). El servidor pregunta al
   * proveedor con la clave GUARDADA (nunca viaja): 404 sin ese proveedor guardado, 423 `secrets_locked`, 422 `models_not_supported` /
   * `models_no_key` / `models_bad_config`, 502 `models_unauthorized` / `models_unreachable` / `models_failed`.
   */
  listProviderModels(id: string, name: string): Promise<ProviderModelsDto>;

  // --- Claves, biblioteca y migración -----------------------------------------------------------------------------
  getSecretsStatus(): Promise<SecretsStatusDto>;
  /** La contraseña maestra viaja solo en este cuerpo; el servidor la guarda en memoria. 422 `wrong_master_key` si no abre ningún verificador. */
  unlockSecrets(password: string): Promise<SecretsStatusDto>;
  /** El servidor olvida la contraseña (también la de la variable de entorno, hasta reiniciar). */
  lockSecrets(): Promise<SecretsStatusDto>;
  /** Configuraciones de la biblioteca del workspace (`/library/configs`). */
  listLibraryConfigs(): Promise<LibraryItemDto[]>;
  /** Una configuración con las claves enmascaradas, como la de un paquete. */
  getLibraryConfig(name: string): Promise<EnvironmentDto>;
  /** Devuelve los avisos del guardado. */
  saveLibraryConfig(name: string, config: EnvironmentDto): Promise<string[]>;
  deleteLibraryConfig(name: string): Promise<void>;
  /** «Guardar como configuración»: 409 `library_name_conflict` si el nombre existe. */
  createLibraryConfig(request: CreateLibraryConfigRequest): Promise<LibraryItemDto>;
  /** Aplica la configuración a la copia de trabajo del paquete (queda sin guardar). */
  applyLibraryConfig(name: string, request: { package: string; mode: ApplyMode; sections?: string[] }): Promise<ApplyConfigResultDto>;
  /** `POST /library/configs/from-package`: como aplicar, pero el origen es la configuración guardada de otro paquete (`fromPackage` = su id). */
  importConfigFromPackage(request: { package: string; fromPackage: string; mode: ApplyMode; sections?: string[] }): Promise<ApplyConfigResultDto>;
  /** Las secciones que tiene una configuración de la biblioteca (`GET /library/configs/{n}/sections`): los checkboxes de «Aplicar configuración…». */
  getLibraryConfigSections(name: string): Promise<ConfigSectionDto[]>;
  /** Las del `config.json` guardado de otro paquete (`GET /library/configs/from-package/{id}/sections`). */
  getPackageConfigSections(id: string): Promise<ConfigSectionDto[]>;
  renameLibraryItem(kind: LibraryKind, name: string, newName: string): Promise<void>;
  /** Sube un zip a la biblioteca (`application/zip`); RN-01..05 incumplidas son 422. */
  importLibraryItem(kind: LibraryKind, zip: Blob, name?: string): Promise<LibraryItemDto>;
  /** El zip de un elemento; en `configs`, `strip` cambia las claves por variables y devuelve cuáles (cabecera `X-Required-Variables`). */
  exportLibraryItem(kind: LibraryKind, name: string, secrets?: SecretsMode): Promise<PackageExportDto>;
  /** Borra un elemento de la biblioteca (configuración o plantilla); ningún paquete cambia. */
  deleteLibraryItem(kind: LibraryKind, name: string): Promise<void>;

  // --- Plantillas de steps (P3b) ----------------------------------------------------------------------------------
  listLibraryTemplates(): Promise<LibraryItemDto[]>;
  getTemplate(name: string): Promise<TemplateDetailDto>;
  /** Reemplaza todo el contenido de la plantilla (RF-24/25): lo que no se envía se pierde. 422 `invalid_template` con `errors`. */
  saveTemplate(name: string, content: TemplateContentDto): Promise<LibraryItemDto>;
  /** «Guardar como plantilla», paso 1: candidatos a parámetro de una selección. 422 `invalid_selection`. */
  suggestTemplate(request: SuggestTemplateRequest): Promise<TemplateSelectionDto>;
  /** Paso 2: crea `library/templates/<n>.zip` con los parámetros elegidos. 409 `library_name_conflict` sin `overwrite`. */
  createTemplate(request: CreateTemplateRequest): Promise<LibraryItemDto>;
  /**
   * Valida los valores, sustituye, remapea ids y copia schemas y prompts a la copia de trabajo del paquete (que queda con cambios);
   * devuelve los steps para que el cliente los inserte. 422 `invalid_parameters` con `errors: [{ parameter, message }]`.
   */
  instantiateTemplate(name: string, request: InstantiateTemplateRequest): Promise<InstantiateTemplateResult>;
  /** De qué plantillas vienen los steps del paquete y si han cambiado desde entonces. */
  getTemplateOrigins(packageId: string): Promise<TemplateOriginDto[]>;

  /** `dryRun` solo informa; sin él, migra el workspace antiguo a paquetes (§11). */
  migrateWorkspace(dryRun: boolean): Promise<MigrationReportDto>;
  /** El workspace abierto, los recientes y si está dentro de un repositorio git (`GET /workspace`). */
  getWorkspace(): Promise<WorkspaceInfoDto>;
  /**
   * Abre otro workspace (`POST /workspace/open`). 400 `invalid_path`, `not_a_workspace`, `not_empty` o `nested_workspace`;
   * 409 `runs_active` (hay una ejecución en curso) o `unsaved_changes` (con `packages`; se repite con `discard`).
   */
  openWorkspace(request: OpenWorkspaceRequest): Promise<WorkspaceInfoDto>;

  // --- Ejecuciones y sesiones -------------------------------------------------------------------------------------
  startRun(request: StartRunRequest): Promise<StartRunResponse>;
  getRun(runId: string): Promise<RunInfoDto>;
  cancelRun(runId: string): Promise<void>;
  /** Ejecuciones suspendidas, también las que sobreviven a un reinicio (`GET /runs/suspended`). */
  listSuspended(): Promise<SuspendedRunDto[]>;
  /** Descarta una ejecución suspendida: borra su registro y su contexto en el servidor (`DELETE /runs/suspended/{id}`; 404 si no existe, 409 si está en curso). */
  discardSuspended(runId: string): Promise<void>;
  /** Reanuda con la respuesta; devuelve el runId NUEVO. 409 si el contexto no se conservó (almacén en memoria). */
  resumeRun(runId: string, response: JsonValue): Promise<StartRunResponse>;
  /** Sesiones del paquete (`GET /sessions?package=`), las más recientes primero. */
  listSessions(packageId?: string): Promise<SessionSummaryDto[]>;
  createSession(request: CreateSessionRequest): Promise<SessionDto>;
  getSession(id: string): Promise<SessionDto>;
  /** Borra el historial y, con `conversation`, también su conversación (`DELETE /sessions/{id}?conversation=`). */
  deleteSession(id: string, options?: { conversation?: boolean }): Promise<void>;
  /** Lanza un turno (ejecución nueva en el servidor, sobre el paquete guardado). 409 si hay un turno en curso o suspendido sin resolver. */
  startTurn(id: string, input: JsonValue): Promise<StartTurnResponse>;
  /** Escucha los eventos de una ejecución (con replay) hasta el evento terminal o hasta abortar `signal`. */
  subscribeRun(runId: string, subscription: RunSubscription): Promise<void>;
}

const NETWORK_MESSAGE = 'No se puede contactar con el servidor. Comprueba que WorkflowDesignerWeb está arrancado en 127.0.0.1:5190.';

async function toApiError(response: Response): Promise<ApiError> {
  let body: ApiErrorBody | null = null;
  try {
    body = (await response.json()) as ApiErrorBody;
  } catch {
    body = null;
  }
  const message = body?.error ?? body?.errors?.[0]?.message ?? `Error HTTP ${response.status}`;
  return new ApiError(response.status, message, body?.errors ?? [], body ?? {});
}

const seg = encodeURIComponent;

/** Nombre de fichero de `Content-Disposition` (`filename*=UTF-8''…` o `filename=…`), o `fallback`. */
export function fileNameFromDisposition(header: string | null, fallback: string): string {
  if (!header) return fallback;
  const star = /filename\*\s*=\s*(?:UTF-8'')?([^;]+)/i.exec(header);
  if (star?.[1]) {
    try {
      return decodeURIComponent(star[1].trim().replace(/^"|"$/g, ''));
    } catch {
      // cae al nombre simple
    }
  }
  const plain = /filename\s*=\s*"?([^";]+)"?/i.exec(header);
  return plain?.[1]?.trim() || fallback;
}

/** El cuerpo de `POST /plugins`: el servidor distingue NuGet y carpeta por `version` y `folder`, no por `origin` (que solo usa el simulador). */
function wireBody(body: InstallPluginRequest): Omit<InstallPluginRequest, 'origin'> {
  const { origin: _origin, ...wire } = body;
  return wire;
}

export function createHttpApi(fetchImpl: typeof fetch = (...args) => fetch(...args), baseUrl = '/api'): WorkflowApi {
  async function send(method: string, path: string, init: { headers?: Record<string, string>; body?: BodyInit; accept?: string; signal?: AbortSignal } = {}): Promise<Response> {
    let response: Response;
    try {
      response = await fetchImpl(`${baseUrl}${path}`, {
        method,
        headers: { Accept: init.accept ?? 'application/json', ...init.headers },
        body: init.body,
        ...(init.signal ? { signal: init.signal } : {}),
      });
    } catch {
      throw new ApiError(0, NETWORK_MESSAGE);
    }
    if (!response.ok) throw await toApiError(response);
    return response;
  }

  async function request<T>(method: string, path: string, body?: unknown): Promise<T> {
    const response = await send(method, path, body === undefined ? {} : { headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) });
    if (response.status === 204) return undefined as T;
    const text = await response.text();
    return (text ? JSON.parse(text) : undefined) as T;
  }

  const pkg = (id: string) => `/packages/${seg(id)}`;
  /** Nombre de un elemento de la biblioteca en la ruta (misma regla que los recursos del paquete). */
  const libraryItem = (kind: LibraryKind, name: string) => {
    if (!isValidResourceName(name)) throw new ApiError(400, `El nombre «${name}» no es válido: usa letras, números, «.», «_» o «-».`);
    return `/library/${kind}/${seg(name)}`;
  };
  /** Avisos de un guardado: `{ warnings: [...] }`, o nada (204). */
  const warningsOf = (body: unknown): string[] => {
    const warnings = (body as { warnings?: unknown } | undefined)?.warnings;
    return Array.isArray(warnings) ? warnings.map(String) : [];
  };
  const download = async (path: string, fallback: string): Promise<PackageExportDto> => {
    const response = await send('GET', path, { accept: 'application/zip' });
    const required = response.headers.get('X-Required-Variables');
    return {
      blob: await response.blob(),
      fileName: fileNameFromDisposition(response.headers.get('Content-Disposition'), fallback),
      requiredVariables: required ? required.split(',').map((v) => v.trim()).filter(Boolean) : [],
    };
  };
  const upload = async (path: string, zip: Blob): Promise<LibraryItemDto> => {
    const response = await send('POST', path, { headers: { 'Content-Type': 'application/zip' }, body: zip });
    return (await response.json()) as LibraryItemDto;
  };
  /** Nombre de schema o prompt en la ruta: el cliente HTTP normaliza `..` y `.` antes de enviar, así que no se envían. */
  const resource = (id: string, kind: 'schemas' | 'prompts', name: string) => {
    if (!isValidResourceName(name)) throw new ApiError(400, `El nombre «${name}» no es válido: usa letras, números, «.», «_» o «-».`);
    return `${pkg(id)}/${kind}/${seg(name)}`;
  };

  return {
    getCatalog: () => request('GET', '/catalog'),

    listPackages: () => request('GET', '/packages'),
    createPackage: (body) => request('POST', '/packages', body),
    importPackage: async (zip, name) => {
      const response = await send('POST', `/packages/import${name === undefined ? '' : `?name=${seg(name)}`}`, {
        headers: { 'Content-Type': 'application/zip' },
        body: zip,
      });
      return (await response.json()) as PackageSummaryDto;
    },
    openPackage: (id, body) => request('POST', `${pkg(id)}/open`, body ?? {}),
    savePackage: async (id, body) => ({ warnings: warningsOf(await request('POST', `${pkg(id)}/save`, body ?? {})) }),
    saveAsPackage: (id, name) => request('POST', `${pkg(id)}/save-as`, { name }),
    closePackage: (id, discard) => request('POST', `${pkg(id)}/close`, { discard }),
    renamePackage: (id, name) => request('POST', `${pkg(id)}/rename`, { name }),
    deletePackage: (id) => request('DELETE', pkg(id)),
    exportPackage: (id, secrets) => download(`${pkg(id)}/export?secrets=${secrets}`, 'paquete.zip'),
    getPackageYaml: async (id) => {
      const response = await send('GET', `${pkg(id)}/yaml`, { accept: 'text/yaml, application/json' });
      const text = await response.text();
      if (!(response.headers.get('Content-Type') ?? '').includes('json')) return text;
      try {
        const parsed = JSON.parse(text) as { yaml?: string };
        return typeof parsed.yaml === 'string' ? parsed.yaml : text;
      } catch {
        return text;
      }
    },
    assignNewPackageId: (name) => request('POST', '/packages/new-id', { name }),
    getTrust: (id) => request('GET', `${pkg(id)}/trust`),
    trustPackage: (id, hash, document) => request('POST', `${pkg(id)}/trust`, { ...(hash === undefined ? {} : { hash }), ...(document ? { document } : {}) }),

    getWorkflow: (id) => request('GET', `${pkg(id)}/workflow`),
    saveWorkflow: (id, body) => request('PUT', `${pkg(id)}/workflow`, body),
    toYaml: (document) => request('POST', '/workflows/to-yaml', { document }),
    fromYaml: (yaml) => request('POST', '/workflows/from-yaml', { yaml }),
    validate: (id, document) => request('POST', `${pkg(id)}/validate`, { document }),
    getConfig: (id) => request('GET', `${pkg(id)}/config`),
    saveConfig: async (id, config) => warningsOf(await request('PUT', `${pkg(id)}/config`, config)),
    listSchemas: (id) => request('GET', `${pkg(id)}/schemas`),
    getSchema: async (id, name) => request('GET', resource(id, 'schemas', name)),
    saveSchema: async (id, name, content) => request('PUT', resource(id, 'schemas', name), content),
    deleteSchema: async (id, name) => request('DELETE', resource(id, 'schemas', name)),
    listPrompts: (id) => request('GET', `${pkg(id)}/prompts`),
    getPrompt: async (id, name) => request('GET', resource(id, 'prompts', name)),
    savePrompt: async (id, name, text) => request('PUT', resource(id, 'prompts', name), { text }),
    deletePrompt: async (id, name) => request('DELETE', resource(id, 'prompts', name)),
    getTools: (id) => request('GET', `${pkg(id)}/tools`),
    getHooks: async () => (await request<{ hooks: HookInfoDto[] }>('GET', '/hooks')).hooks,
    getPackageHooks: (id) => request('GET', `${pkg(id)}/hooks`),
    getSharedCSharp: (id) => request('GET', `${pkg(id)}/csharp/shared`),
    saveSharedCSharp: async (id, text) => request('PUT', `${pkg(id)}/csharp/shared`, { text }),
    getNuget: (id) => request('GET', `${pkg(id)}/nuget`),
    saveNuget: (id, requires) => request('PUT', `${pkg(id)}/nuget`, { requires }),
    restoreNuget: (id, force) => request('POST', `${pkg(id)}/nuget/restore`, force ? { force: true } : undefined),
    getPlugins: () => request('GET', '/plugins'),
    listPluginPrompts: (id) => request('GET', `/plugins/${seg(id)}/prompts`),
    getPluginPrompt: (id, name) => request('GET', `/plugins/${seg(id)}/prompts/${seg(name)}`),
    installPlugin: async (body) => {
      try {
        const response = await request<{ restartRequired?: boolean; report: LoadReportDto; pending?: TrustRequestDto; installed?: boolean }>('POST', '/plugins', wireBody(body));
        return response.installed
          ? { kind: 'installed', restartRequired: response.restartRequired === true, report: response.report }
          : { kind: 'pending', pending: response.pending!, report: response.report };
      } catch (e) {
        if (e instanceof ApiError && e.code === 'trust_stale' && e.body.pending) return { kind: 'stale', message: e.message, pending: e.body.pending, report: e.body.report };
        if (e instanceof ApiError && e.code === 'plugin_install_failed') return { kind: 'failed', message: e.message, report: e.body.report };
        throw e;
      }
    },
    removePlugin: (id) => request('DELETE', `/plugins/${seg(id)}`),
    rescanPlugins: async () => {
      await request('POST', '/plugins/rescan');
    },
    addPluginFile: async (file) => {
      const response = await send('POST', '/plugins/files', { headers: { 'Content-Type': 'application/octet-stream' }, body: file });
      return (await response.json()) as AddNupkgResultDto;
    },
    getPluginRepository: () => request('GET', '/plugins/repo'),
    removeFromPluginRepository: (id, version) => request('DELETE', `/plugins/repo/${seg(id)}/${seg(version)}`),
    getNugetSettings: () => request('GET', '/nuget/sources'),
    saveNugetSettings: (body) => request('PUT', '/nuget/sources', body),
    testNugetSource: (source) => request('POST', '/nuget/sources/test', { source }),
    getNugetCache: () => request('GET', '/nuget/cache'),
    getScriptCatalog: () => request('GET', '/script/catalog'),
    completeCode: async (body, signal) => {
      const response = await send('POST', '/code/complete', { headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body), signal });
      return (await response.json()) as CodeCompleteResponse;
    },
    checkCode: async (id, body, signal) => {
      const response = await send('POST', `${pkg(id)}/code/check`, { headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body), signal });
      return (await response.json()) as CodeCheckResponse;
    },
    checkStepCode: async (id, body, signal) => {
      const response = await send('POST', `${pkg(id)}/code/check-step`, { headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body), signal });
      return (await response.json()) as CodeCheckResponse;
    },
    getCodeSnippets: () => request('GET', '/code/snippets'),
    getHelp: (topic) => request('GET', `/help/${encodeURIComponent(topic)}`),
    getPackageScripts: (id) => request('GET', `${pkg(id)}/scripts`),
    savePackageScript: async (id, name, text) => request('PUT', `${pkg(id)}/scripts/${encodeURIComponent(name)}`, { text }),
    deletePackageScript: async (id, name) => request('DELETE', `${pkg(id)}/scripts/${encodeURIComponent(name)}`),
    savePackageScriptHost: async (id, hostFunctions) =>
      (await request<{ hostFunctions: string[] }>('PUT', `${pkg(id)}/script-host`, { hostFunctions })).hostFunctions,
    listProviderModels: (id, name) => request('POST', `${pkg(id)}/providers/${encodeURIComponent(name)}/models`),

    getSecretsStatus: () => request('GET', '/secrets/status'),
    // El servidor puede contestar con el estado nuevo o sin cuerpo (204): en ese caso se pregunta.
    unlockSecrets: async (password) => (await request<SecretsStatusDto | undefined>('POST', '/secrets/unlock', { password })) ?? (await request<SecretsStatusDto>('GET', '/secrets/status')),
    lockSecrets: async () => (await request<SecretsStatusDto | undefined>('POST', '/secrets/lock')) ?? (await request<SecretsStatusDto>('GET', '/secrets/status')),
    listLibraryConfigs: () => request('GET', '/library/configs'),
    getLibraryConfig: async (name) => request('GET', libraryItem('configs', name)),
    saveLibraryConfig: async (name, config) => warningsOf(await request('PUT', libraryItem('configs', name), config)),
    deleteLibraryConfig: async (name) => request('DELETE', libraryItem('configs', name)),
    createLibraryConfig: (body) => request('POST', '/library/configs', body),
    applyLibraryConfig: async (name, body) => {
      const result = await request<Partial<ApplyConfigResultDto> | undefined>('POST', `${libraryItem('configs', name)}/apply`, body);
      return { ...result, conflicts: result?.conflicts ?? [], reenter: result?.reenter ?? [], warnings: result?.warnings ?? [] };
    },
    getLibraryConfigSections: (name) => request('GET', `${libraryItem('configs', name)}/sections`),
    getPackageConfigSections: (id) => request('GET', `/library/configs/from-package/${seg(id)}/sections`),
    importConfigFromPackage: async (body) => {
      const result = await request<Partial<ApplyConfigResultDto> | undefined>('POST', '/library/configs/from-package', body);
      return { ...result, conflicts: result?.conflicts ?? [], reenter: result?.reenter ?? [], warnings: result?.warnings ?? [] };
    },
    renameLibraryItem: async (kind, name, newName) => request('POST', `${libraryItem(kind, name)}/rename`, { name: newName }),
    importLibraryItem: (kind, zip, name) => upload(`/library/${kind}/import${name === undefined ? '' : `?name=${seg(name)}`}`, zip),
    exportLibraryItem: async (kind, name, secrets) => download(`${libraryItem(kind, name)}/export${secrets === 'strip' ? '?secrets=strip' : ''}`, `${name}.zip`),
    deleteLibraryItem: async (kind, name) => request('DELETE', libraryItem(kind, name)),
    listLibraryTemplates: () => request('GET', '/library/templates'),
    getTemplate: async (name) => request('GET', libraryItem('templates', name)),
    saveTemplate: async (name, content) => request('PUT', libraryItem('templates', name), content),
    suggestTemplate: (body) => request('POST', '/library/templates/suggest', body),
    createTemplate: (body) => request('POST', '/library/templates', body),
    instantiateTemplate: async (name, body) => request('POST', `${libraryItem('templates', name)}/instantiate`, body),
    getTemplateOrigins: (packageId) => request('GET', `${pkg(packageId)}/template-origins`),
    migrateWorkspace: (dryRun) => request('POST', '/workspace/migrate', { dryRun }),
    getWorkspace: () => request('GET', '/workspace'),
    openWorkspace: (body) => request('POST', '/workspace/open', body),

    startRun: (body) => request('POST', '/runs', body),
    getRun: (runId) => request('GET', `/runs/${seg(runId)}`),
    cancelRun: (runId) => request('POST', `/runs/${seg(runId)}/cancel`),
    listSuspended: () => request('GET', '/runs/suspended'),
    discardSuspended: (runId) => request('DELETE', `/runs/suspended/${seg(runId)}`),
    resumeRun: (runId, response) => request('POST', `/runs/${seg(runId)}/resume`, { response }),
    listSessions: (packageId) => request('GET', `/sessions${packageId === undefined ? '' : `?package=${seg(packageId)}`}`),
    createSession: (body) => request('POST', '/sessions', body),
    getSession: (id) => request('GET', `/sessions/${seg(id)}`),
    deleteSession: (id, options) => request('DELETE', `/sessions/${seg(id)}?conversation=${options?.conversation ? 'true' : 'false'}`),
    startTurn: (id, input) => request('POST', `/sessions/${seg(id)}/turns`, { input }),
    subscribeRun: (runId, { onEvent, onStatus, signal, after }) => {
      let done = false;
      return connectResumableSse({
        url: (lastId) => {
          const from = lastId ?? (after !== undefined ? String(after) : null);
          return `${baseUrl}/runs/${seg(runId)}/events${from !== null ? `?after=${seg(from)}` : ''}`;
        },
        initialLastEventId: after !== undefined ? String(after) : null,
        signal,
        fetchImpl,
        isComplete: () => done,
        onStatus,
        onMessage: (message) => {
          if (message.event !== 'run') return;
          let event: RunEventDto;
          try {
            event = JSON.parse(message.data) as RunEventDto;
          } catch {
            return;
          }
          if (TERMINAL_RUN_EVENTS.has(event.type)) done = true;
          onEvent(event);
        },
      });
    },
  };
}

/** ¿Hay que usar la API simulada? `?mock=1` en la URL o `VITE_MOCK=1` al compilar. */
export function isMockRequested(search: string, env: Record<string, unknown>): boolean {
  return new URLSearchParams(search).get('mock') === '1' || env.VITE_MOCK === '1';
}
