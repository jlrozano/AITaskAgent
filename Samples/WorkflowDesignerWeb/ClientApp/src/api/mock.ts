// API simulada en memoria: implementa `WorkflowApi` entero para desarrollar y probar sin backend.
// Se activa con `?mock=1` en la URL o `VITE_MOCK=1` (véase main.tsx). Sin LLM ni red: los costes son inventados.
import { ApiError, type RunSubscription, type WorkflowApi } from './client';
import { configHasSecrets, storeConfig } from './mockConfig';
import { API_KEY_SENTINEL, mockCatalog, mockFileTools, mockHooks, mockMcpTool, mockProviderModels } from './mockData';
import { createMockLibrary, describeSections } from './mockLibrary';
import { createMockPlugins, type MockPluginOptions } from './mockPlugins';
import { createMockTemplates } from './mockTemplates';
import { createMockWorkspace, type MockWorkspaceOptions } from './mockWorkspace';
import {
  createMockPackages,
  MOCK_HOST_FUNCTIONS,
  mockPackageId,
  nugetHashOf,
  nugetProblem,
  nugetVersionOf,
  responseTypesOf,
  scriptFunctionsOf,
  unitDiagnosticsOf,
  unitHooksOf,
  type MockPackageControls,
  type MockPackageOptions,
  type PackageContent,
} from './mockPackages';
import {
  TERMINAL_RUN_EVENTS,
  type EnvironmentDto,
  type HookInfoDto,
  type PackageHooksDto,
  type NugetCacheInfoDto,
  type NugetNoteDto,
  type NugetSettingsDto,
  type NugetSourceEntryDto,
  type NugetSourceProbeDto,
  type SaveNugetSettingsRequest,
  type NugetStateDto,
  type NugetStatus,
  type PackageScriptsDto,
  type ScriptCatalogDto,
  type SharedCSharpDto,
  type JsonValue,
  type LoadReportDto,
  type TrustRequestDto,
  type MigrationReportDto,
  type ProviderModelsDto,
  type SecretsStatusDto,
  type RunContextDto,
  type RunEventDto,
  type RunInfoDto,
  type StepNodeDto,
  type SuspendedRunDto,
  type ToolDto,
  type ValidationErrorDto,
  type WorkflowDocumentDto,
} from './types';
import { emitYaml } from './mockYaml';
import { MOCK_CODE_SNIPPETS, mockCheckCode, mockCheckStepCode, mockCompleteCode, mockHelp } from './mockCode';
import { createMockSessions, type TurnObserver } from './mockSessions';
import { isValidResourceName } from '../domain/ids';
import { executionOrder, hasDependsOn, validateDocument } from '../domain/validation';
import { allSteps, slotsOf } from '../domain/documentTree';

export interface MockApiOptions extends MockPackageOptions {
  /** Latencia de cada petición (ms). Por defecto 120; los tests usan 0. */
  latencyMs?: number;
  /** Pausa entre eventos de una ejecución (ms). Por defecto 300. */
  eventDelayMs?: number;
  /** Id de step que falla en todas las ejecuciones. También vale `{"$failAt": "<id>"}` en la entrada. */
  failStepId?: string;
  /** El workspace trae un `environment.json` o `workflows/*.yaml` antiguos: `migrateWorkspace` informa de que hay que migrar. */
  legacyWorkspace?: boolean;
  /** Plugins (§25.9): sin orígenes remotos (`offline`), con paquetes del feed ya instalados o el estado de demostración (`demo`). */
  plugins?: MockPluginOptions;
  /**
   * Estado de las claves (`GET /secrets/status`). Por defecto desbloqueado por variable de entorno y sin claves cifradas.
   * `password` es la contraseña maestra que acepta `unlock` (por defecto «maestra»); con `firstTime`, la primera que se envíe pasa a serlo.
   */
  secrets?: SecretsStatusDto & { password?: string };
  /** Ejecuciones suspendidas «de una sesión anterior» (sobreviven a un reinicio); se reanudan con el workflow actual. */
  /** Workspace abierto y vecinos (`GET /workspace`, `POST /workspace/open`). Por defecto, el de ejemplo en la ubicación por defecto. */
  workspace?: MockWorkspaceOptions;
  seedSuspended?: { runId?: string; workflow: string; stepId: string; message?: string; dataToReview?: JsonValue; suspendedAt?: string }[];
}

type EventDraft = Omit<RunEventDto, 'seq' | 'runId' | 'ts'>;

/** Registro de una suspensión: lo que `GET /runs/suspended` expone más lo necesario para reanudar. */
interface SuspensionRecord extends SuspendedRunDto {
  packageId: string;
  document: WorkflowDocumentDto;
  input: JsonValue;
  /** Viene de una sesión anterior: con el contexto en memoria no se puede reanudar (409). */
  fromPreviousSession: boolean;
}

interface MockRun {
  packageId: string;
  document: WorkflowDocumentDto;
  input: JsonValue;
  info: RunInfoDto;
  events: RunEventDto[];
  pending: EventDraft[];
  listeners: Set<(event: RunEventDto) => void>;
  timer: ReturnType<typeof setTimeout> | null;
  /** Sesión: actualiza el turno con cada evento (y puede fijar el resultado de la ejecución). */
  observer?: TurnObserver;
}

class SimulatedFailure extends Error {}
/** El plan termina aquí: la ejecución queda suspendida (el evento `run.suspended` ya está en el plan). */
class SuspendSignal extends Error {}

export interface PlanOptions {
  input?: JsonValue;
  context?: RunContextDto;
  /** Reanudación: se salta lo ya ejecutado hasta el SuspendStep y se completa con `response` (o se rechaza). */
  resume?: { stepId: string; response: JsonValue; requiredKeys: string[]; resumedFrom: string };
}

function containsId(step: StepNodeDto, id: string): boolean {
  return slotsOf(step).some((slot) => slot.steps.some((child) => child.id === id || containsId(child, id)));
}

function findStep(steps: StepNodeDto[], id: string): StepNodeDto | undefined {
  for (const step of steps) {
    if (step.id === id) return step;
    const inner = findStep(
      slotsOf(step).flatMap((slot) => slot.steps),
      id,
    );
    if (inner) return inner;
  }
  return undefined;
}

/** Motivo del rechazo si la respuesta no es un objeto con todas las claves pedidas; null si vale. */
export function rejectionOf(response: JsonValue, requiredKeys: string[]): string | null {
  if (requiredKeys.length === 0) return null;
  const isObject = response !== null && typeof response === 'object' && !Array.isArray(response);
  const missing = requiredKeys.filter((key) => !isObject || !(key in (response as Record<string, JsonValue>)));
  if (missing.length === 0) return null;
  return `La respuesta debe ser un objeto con ${missing.length === 1 ? 'la clave' : 'las claves'} ${missing.map((k) => `«${k}»`).join(', ')}.`;
}

const clone = <T>(value: T): T => structuredClone(value);

function sleep(ms: number): Promise<void> {
  return new Promise((resolve) => setTimeout(resolve, ms));
}

function checkName(name: string): void {
  if (!isValidResourceName(name)) throw new ApiError(400, `El nombre «${name}» no es válido: usa letras, números, «.», «_» o «-».`);
}

/** Plan de eventos de una ejecución: recorre el documento como lo haría el motor (simplificado). */
export function planRun(document: WorkflowDocumentDto, failAt: string | undefined, options: PlanOptions = {}): EventDraft[] {
  const { resume, context } = options;
  const started: EventDraft = { type: 'run.started', level: 'info', message: `Ejecutando ${document.name}` };
  if (context?.conversationId) started.data = { conversationId: context.conversationId };
  const events: EventDraft[] = [started];
  if (resume) events.push({ type: 'run.resumed', level: 'info', message: `Reanudada desde ${resume.resumedFrom}`, data: { resumedFrom: resume.resumedFrom } });
  let tokenSeed = 0;
  let reached = resume === undefined;

  const runStep = (step: StepNodeDto, path: string) => {
    // Reanudando: lo anterior al SuspendStep ya se ejecutó en la ejecución suspendida.
    if (resume && !reached && step.id !== resume.stepId && !containsId(step, resume.stepId)) return;
    const stepPath = path ? `${path}/${step.id}` : step.id;
    const base = { stepId: step.id, stepPath };
    events.push({ ...base, type: 'step.started' });
    try {
      runBody(step, stepPath);
    } catch (error) {
      if (error instanceof SimulatedFailure) {
        events.push({ ...base, type: 'step.completed', level: 'error', data: { success: false, durationMs: 5, error: error.message } });
      }
      throw error;
    }
    if (step.id === failAt) {
      const message = `Fallo simulado en «${step.id}».`;
      events.push({ ...base, type: 'step.completed', level: 'error', data: { success: false, durationMs: 12, error: message } });
      throw new SimulatedFailure(message);
    }
    events.push({ ...base, type: 'step.completed', data: { success: true, durationMs: 40 + (step.id.length * 37) % 400 } });
  };

  const runBody = (step: StepNodeDto, stepPath: string) => {
    const slots = slotsOf(step);
    switch (step.type) {
      case 'LlmStep': {
        tokenSeed++;
        const promptTokens = 120 + tokenSeed * 31;
        const completionTokens = 60 + tokenSeed * 17;
        events.push({
          type: 'llm.response',
          stepId: step.id,
          stepPath,
          data: { model: 'mock/model', promptTokens, completionTokens, costUsd: Number(((promptTokens + completionTokens) * 0.000002).toFixed(6)) },
        });
        return;
      }
      case 'SuspendStep': {
        const text = (key: string) => (typeof step.properties[key] === 'string' && step.properties[key] !== '' ? (step.properties[key] as string) : undefined);
        const data: Record<string, JsonValue> = {
          stepId: step.id,
          stepPath,
          marker: text('marker') ?? step.id,
          message: text('message') ?? 'Esperando información.',
          dataToReview: options.input ?? null,
        };
        if (resume && !reached && step.id === resume.stepId) {
          reached = true;
          const problem = rejectionOf(resume.response, resume.requiredKeys);
          if (problem === null) return;
          data.rejectionReason = problem;
        }
        events.push({ type: 'run.suspended', stepId: step.id, stepPath, level: 'warning', message: `Suspendida en «${step.id}»`, data });
        throw new SuspendSignal();
      }
      case 'ScriptStep':
        events.push({ type: 'log', stepId: step.id, stepPath, level: 'info', message: 'script ejecutado' });
        return;
      case 'ParallelStep':
        for (const slot of slots) {
          for (const branch of slot.steps) {
            events.push({ type: 'branch.started', stepId: branch.id, stepPath: `${stepPath}/${branch.id}` });
            runStep(branch, stepPath);
            events.push({ type: 'branch.completed', stepId: branch.id, stepPath: `${stepPath}/${branch.id}` });
          }
        }
        return;
      case 'SwitchStep': {
        const chosen = slots.find((s) => s.ref.key !== undefined && s.steps.length > 0) ?? slots.find((s) => s.ref.container === 'default');
        for (const child of chosen?.steps ?? []) runStep(child, stepPath);
        return;
      }
      default:
        // GroupStep, LoopStep (una vuelta), implícitos y tags desconocidos con hijos: secuencia.
        for (const slot of slots) for (const child of slot.steps) runStep(child, stepPath);
    }
  };

  try {
    const byId = new Map(document.steps.map((s) => [s.id, s]));
    for (const id of executionOrder(document)) runStep(byId.get(id)!, '');
    events.push({ type: 'run.completed', level: 'info', message: 'Ejecución terminada' });
  } catch (error) {
    if (error instanceof SuspendSignal) return events;
    if (!(error instanceof SimulatedFailure)) throw error;
    events.push({ type: 'run.failed', level: 'error', message: error.message });
  }
  return events;
}

function failAtFromInput(input: JsonValue): string | undefined {
  if (input && typeof input === 'object' && !Array.isArray(input) && typeof input.$failAt === 'string') return input.$failAt;
  return undefined;
}

const LOCKED_MESSAGE = 'Claves bloqueadas: introduce la contraseña maestra.';
const NO_PASSWORD_WARNING = 'Sin contraseña maestra: las claves se guardaron cifradas solo para este usuario y no serán portables hasta guardar con la contraseña desbloqueada.';

/** El estado NuGet de un paquete: lo declarado, el lock (si es el de lo declarado) y su estado. */
function nugetState(content: PackageContent): NugetStateDto {
  const requires = content.nuget ?? [];
  const lock = content.nugetLock;
  const status: NugetStatus = requires.length === 0 ? 'none' : lock === undefined ? 'notRestored' : 'ready';
  return {
    requires: structuredClone(requires),
    lock: lock === undefined ? null : { packages: structuredClone(lock), provided: [], stale: false },
    status,
    sources: ['C:\nuget\feed'],
  };
}

/** Resumen de una librería (no es un SHA-256 de verdad, pero cambia con el texto). */
function scriptSha(text: string): string {
  return mockPackageId(text).padEnd(64, '0');
}

function failure(status: number, code: string, message: string): ApiError {
  return new ApiError(status, message, [], { error: message, code });
}

/** ¿Algún step (también anidado) es un `LlmStep`? Solo esos leen las claves cifradas (caso 18 de la especificación). */
function usesLlm(steps: StepNodeDto[]): boolean {
  return steps.some((step) => step.type === 'LlmStep' || usesLlm(slotsOf(step).flatMap((slot) => slot.steps)));
}

/** ¿Trae `next` una clave literal nueva (ni el centinela ni `${VAR}`)? Cifrarla exige la contraseña maestra. */
function addsLiteralSecret(next: EnvironmentDto): boolean {
  const literal = (value: string | undefined) => value !== undefined && value !== '' && value !== API_KEY_SENTINEL && !value.startsWith('${');
  if (Object.values(next.Providers ?? {}).some((p) => literal(p.ApiKey))) return true;
  return (next.Mcp ?? []).some((s) => [...Object.values(s.Headers ?? {}), ...Object.values(s.EnvironmentVariables ?? {})].some(literal));
}

/** La API simulada y, aparte, las palancas para provocar en un test lo que el backend haría por su cuenta. */
export type MockApi = WorkflowApi & { controls: MockPackageControls };

export function createMockApi(options: MockApiOptions = {}): MockApi {
  const latency = options.latencyMs ?? 120;
  const eventDelay = options.eventDelayMs ?? 300;
  // Todo lo que cuelga de la raíz del workspace se rehace al abrir otro (como los servicios del backend, §13.5).
  let library = createMockLibrary();
  let templates = createMockTemplates();
  let plugins = createMockPlugins(options.plugins);
  let pkgs = createMockPackages(options, { configFor: library.configCopy });
  const workspace = createMockWorkspace(options.workspace);
  const runs = new Map<string, MockRun>();
  const suspensions = new Map<string, SuspensionRecord>();
  let runCounter = 0;
  /** Ajustes NuGet del usuario (§20.2): uno de la configuración del host (solo lectura) y los que se editan. */
  const hostNugetSource = 'C:\\nuget\\feed';
  let nugetEntries: NugetSourceEntryDto[] = [];
  let nugetCache: string | null = null;
  const nugetDefaultCache = 'C:\\Users\\mock\\WorkflowDesigner\\data\\nuget';
  const describeNugetSettings = (): NugetSettingsDto => ({
    sources: [hostNugetSource, ...nugetEntries.filter((e) => e.enabled).map((e) => e.source)],
    entries: [
      { name: hostNugetSource, source: hostNugetSource, enabled: true, origin: 'appsettings', editable: false },
      ...nugetEntries.map((e) => ({ ...e, origin: 'settings' as const, editable: true })),
    ],
    cacheDirectory: nugetCache ?? nugetDefaultCache,
    cacheOrigin: nugetCache ? 'settings' : 'default',
    cacheSetting: nugetCache,
    settingsFile: 'C:\\Users\\mock\\AppData\\Local\\WorkflowDesigner\\settings.json',
  });
  const nugetProblems = (request: SaveNugetSettingsRequest): string[] => {
    const problems: string[] = [];
    const names = new Set<string>();
    request.sources.forEach((entry, i) => {
      const label = entry.name.trim() ? `Origen «${entry.name.trim()}»` : `Origen ${i + 1}`;
      if (!entry.name.trim()) problems.push(`${label}: falta el nombre.`);
      else if (names.has(entry.name.trim().toLowerCase())) problems.push(`${label}: el nombre está repetido.`);
      names.add(entry.name.trim().toLowerCase());
      const source = entry.source.trim();
      if (!source) problems.push(`${label}: falta la carpeta o la URL.`);
      else if (source.toLowerCase().startsWith('http://')) problems.push(`${label}: solo se admiten URL https:// (o una carpeta).`);
      else if (/^https:[/][/][^/]*@/i.test(source)) problems.push(`${label}: la URL no puede llevar usuario ni contraseña: los orígenes con autenticación no están soportados.`);
      else if (!source.toLowerCase().startsWith('https://') && !/^([a-z]:[\\/]|[/])/i.test(source)) problems.push(`${label}: la carpeta debe ser una ruta absoluta.`);
    });
    return problems;
  };
  let legacyWorkspace = options.legacyWorkspace ?? false;
  const { password: initialPassword, ...initialSecrets } = options.secrets ?? { unlocked: true, source: 'environment' as const, hasEncryptedSecrets: false };
  let secrets: SecretsStatusDto = initialSecrets;
  let masterPassword: string | undefined = initialPassword ?? (initialSecrets.firstTime ? undefined : 'maestra');
  /** Hay claves cifradas y no hay contraseña: lo que se lee con ellas (ejecutar, validar) da 423. */
  const secretsLocked = () => !secrets.unlocked && secrets.hasEncryptedSecrets;
  const requireSecrets = (document: WorkflowDocumentDto) => {
    if (secretsLocked() && usesLlm(document.steps)) throw failure(423, 'secrets_locked', LOCKED_MESSAGE);
  };
  /** Con `RequireMasterKeyForNewSecrets`, cifrar una clave nueva sin contraseña es 423 (el diálogo de desbloqueo la fija la primera vez). */
  const requireKeyForNewSecrets = (next: EnvironmentDto) => {
    if (!secrets.unlocked && addsLiteralSecret(next)) throw failure(423, 'secrets_locked', 'Hace falta la contraseña maestra para cifrar las claves nuevas.');
  };
  const makeSessions = () => createMockSessions({
    documentOf: (packageId) => pkgs.savedDocument(packageId),
    nameOf: (packageId) => pkgs.nameOf(packageId),
    discardRun: (runId) => suspensions.delete(runId),
    launch: (packageId, document, input, observer) => {
      const runId = launch(packageId, document, input, failAtFromInput(input) ?? options.failStepId, { input });
      runs.get(runId)!.observer = observer;
      return runId;
    },
  });
  let sessions = makeSessions();

  async function respond<T>(produce: () => T): Promise<T> {
    if (latency > 0) await sleep(latency);
    return clone(produce());
  }

  function notFound(what: string): never {
    throw new ApiError(404, `No existe ${what}.`);
  }

  /** §8: ejecutar y listar tools exigen confiar en un paquete que trae MCP o carpetas ajenas (403 `untrusted_package`). */
  function requireTrust(packageId: string, document?: WorkflowDocumentDto): void {
    const trust = pkgs.trustOf(packageId, document);
    if (trust.trusted) return;
    const message = 'El paquete no es de confianza: confía en él antes de ejecutarlo.';
    throw new ApiError(403, message, [], { error: message, code: 'untrusted_package', trust });
  }

  /** Configuración del paquete de una suspensión; si el paquete ya no existe, la vacía (almacén en memoria). */
  function configOf(packageId: string): EnvironmentDto {
    try {
      return pkgs.contentOf(packageId).config;
    } catch {
      return { Providers: {}, Profiles: {} };
    }
  }

  for (const seed of options.seedSuspended ?? []) {
    const pkg = pkgs.byName(seed.workflow) ?? notFound(`el workflow «${seed.workflow}»`);
    const document = pkg.saved.document;
    const step = findStep(document.steps, seed.stepId) ?? notFound(`el step «${seed.stepId}»`);
    const runId = seed.runId ?? `run-prev-${suspensions.size + 1}`;
    suspensions.set(runId, {
      runId,
      packageId: pkg.id,
      workflow: seed.workflow,
      stepId: seed.stepId,
      marker: typeof step.properties.marker === 'string' ? step.properties.marker : step.id,
      message: seed.message ?? (typeof step.properties.message === 'string' ? step.properties.message : 'Esperando información.'),
      dataToReview: seed.dataToReview ?? null,
      suspendedAt: seed.suspendedAt ?? new Date(2026, 9, 17, 18, 30).toISOString(),
      document: clone(document),
      input: {},
      fromPreviousSession: true,
    });
  }

  /** Crea la ejecución con su plan de eventos y programa el primero. */
  function launch(packageId: string, document: WorkflowDocumentDto, input: JsonValue, failAt: string | undefined, plan: PlanOptions): string {
    const runId = `run-${++runCounter}`;
    const run: MockRun = {
      packageId,
      document,
      input,
      info: { runId, status: 'running', startedAt: new Date().toISOString() },
      events: [],
      pending: planRun(document, failAt, plan),
      listeners: new Set(),
      timer: null,
    };
    runs.set(runId, run);
    run.timer = setTimeout(() => pump(run), eventDelay);
    return runId;
  }

  function pump(run: MockRun) {
    const next = run.pending.shift();
    if (!next) return;
    const event: RunEventDto = { ...next, seq: run.events.length + 1, runId: run.info.runId, ts: new Date().toISOString() };
    run.events.push(event);
    if (event.type === 'run.completed') run.info = { ...run.info, status: 'completed', finishedAt: event.ts, result: { ok: true } };
    if (event.type === 'run.failed') run.info = { ...run.info, status: 'failed', finishedAt: event.ts, error: event.message };
    if (event.type === 'run.cancelled') run.info = { ...run.info, status: 'cancelled', finishedAt: event.ts };
    if (event.type === 'run.suspended') {
      run.info = { ...run.info, status: 'suspended' };
      const data = event.data ?? {};
      suspensions.set(run.info.runId, {
        runId: run.info.runId,
        packageId: run.packageId,
        workflow: run.document.name,
        stepId: String(data.stepId ?? event.stepId ?? ''),
        marker: String(data.marker ?? ''),
        message: String(data.message ?? ''),
        dataToReview: data.dataToReview,
        suspendedAt: event.ts,
        document: run.document,
        input: run.input,
        fromPreviousSession: false,
      });
    }
    const result = run.observer?.(event);
    if (result !== undefined) run.info = { ...run.info, result };
    for (const listener of run.listeners) listener(event);
    run.timer = run.pending.length > 0 ? setTimeout(() => pump(run), eventDelay) : null;
  }

  function getRunOrThrow(runId: string): MockRun {
    return runs.get(runId) ?? notFound(`la ejecución «${runId}»`);
  }

  const api: WorkflowApi = {
    getCatalog: () => respond(() => plugins.catalog(mockCatalog)),
    listPackages: () => respond(() => pkgs.list()),
    createPackage: (request) => respond(() => pkgs.create(request)),
    importPackage: (zip, name) => respond(() => pkgs.importZip(zip.size, name)),
    openPackage: (id, request) => respond(() => pkgs.open(id, request)),
    savePackage: (id, request) =>
      respond(() => {
        pkgs.save(id, request?.force);
        return { warnings: !secrets.unlocked && configHasSecrets(pkgs.contentOf(id).config) ? [NO_PASSWORD_WARNING] : [] };
      }),
    saveAsPackage: (id, name) => respond(() => pkgs.saveAs(id, name)),
    closePackage: (id, discard) => respond(() => pkgs.close(id, discard)),
    renamePackage: (id, name) => respond(() => pkgs.rename(id, name)),
    deletePackage: (id) => respond(() => pkgs.remove(id)),
    exportPackage: async (id, secretsMode) => {
      if (latency > 0) await sleep(latency);
      return pkgs.exportPackage(id, secretsMode);
    },
    getPackageYaml: (id) => respond(() => pkgs.yaml(id)),
    assignNewPackageId: (name) => respond(() => pkgs.assignNewId(name)),
    getTrust: (id) => respond(() => pkgs.trustOf(id)),
    trustPackage: (id, hash, document) => respond(() => pkgs.trust(id, hash, document)),

    getWorkspace: () => respond(() => workspace.info()),
    openWorkspace: (request) =>
      respond(() =>
        workspace.open(request, {
          hasRunningRun: () => [...runs.values()].some((run) => run.info.status === 'running'),
          unsavedPackages: () => pkgs.unsaved(),
          switchedTo: () => {
            for (const run of runs.values()) if (run.timer) clearTimeout(run.timer);
            runs.clear();
            suspensions.clear();
            library = createMockLibrary();
            templates = createMockTemplates();
            plugins = createMockPlugins(options.plugins);
            pkgs = createMockPackages({}, { configFor: library.configCopy });
            sessions = makeSessions();
          },
        }),
      ),

    getWorkflow: (id) =>
      respond(() => {
        const w = pkgs.working(id);
        return { document: w.document, layout: w.layout, yaml: emitYaml(w.document) };
      }),
    saveWorkflow: (id, body) =>
      respond(() => {
        const w = pkgs.writable(id);
        w.document = clone(body.document);
        w.layout = clone(body.layout);
        pkgs.persist(id, (saved) => ((saved.document = clone(body.document)), (saved.layout = clone(body.layout))));
        return { yaml: emitYaml(body.document) };
      }),
    toYaml: (document) => respond(() => ({ yaml: emitYaml(document) })),
    fromYaml: (yaml) =>
      respond(() => {
        try {
          return { document: JSON.parse(yaml) as WorkflowDocumentDto };
        } catch {
          throw new ApiError(422, 'La API simulada solo lee YAML escrito como JSON.', [
            { message: 'La API simulada solo lee YAML escrito como JSON.', line: 1, column: 1 },
          ]);
        }
      }),
    validate: (id, document) =>
      respond(() => {
        pkgs.working(id);
        const known = new Set(plugins.catalog(mockCatalog).steps.map((s) => s.tag));
        const errors: ValidationErrorDto[] = validateDocument(document).map(({ message, stepId }) => ({ message, stepId }));
        if (secretsLocked() && usesLlm(document.steps)) errors.push({ message: LOCKED_MESSAGE, code: 'secrets_locked' });
        const visit = (steps: StepNodeDto[]) => {
          for (const step of steps) {
            if (step.type !== undefined && !known.has(step.type)) errors.push({ message: `«${step.id}» tiene un tipo desconocido «${step.type}».`, stepId: step.id });
            for (const slot of slotsOf(step)) visit(slot.steps);
          }
        };
        visit(document.steps);
        // El mock no compila C#: reconoce un identificador que no existe («nope») y lo sitúa como lo haría el compilador.
        for (const step of allSteps(document).map(({ step: s }) => s)) {
          if (step.type !== 'CSharpStep' || typeof step.properties.code !== 'string') continue;
          const lines = step.properties.code.split('\n');
          const index = lines.findIndex((l) => /\bnope\b/.test(l));
          if (index >= 0) {
            errors.push({
              message: `Step '${step.id}': CS0103: The name 'nope' does not exist in the current context`,
              stepId: step.id,
              line: 10 + index,
              column: lines[index]!.search(/\bnope\b/) + 1,
              codeLine: index + 1,
            });
          }
        }
        const warnings = hasDependsOn(document) ? [{ message: 'El workflow usa dependsOn heredado: el orden de ejecución puede no ser el escrito.' }] : [];
        return { ok: errors.length === 0, errors, warnings };
      }),
    getConfig: (id) => respond(() => pkgs.working(id).config),
    saveConfig: (id, next) =>
      respond((): string[] => {
        const w = pkgs.writable(id);
        requireKeyForNewSecrets(next);
        // Contrato del servidor: una clave que no es `${VAR}` se guarda cifrada y GET devuelve solo el centinela;
        // el centinela en un PUT significa «sin cambios».
        w.config = storeConfig(next, w.config);
        // Como el servidor: la configuración guardada también va al zip (solo ella; lo demás sigue sin guardar).
        pkgs.persist(id, (saved, working) => (saved.config = clone(working.config)));
        return !secrets.unlocked && configHasSecrets(w.config) ? [NO_PASSWORD_WARNING] : [];
      }),
    listSchemas: (id) => respond(() => Object.keys(pkgs.working(id).schemas).sort()),
    getSchema: (id, name) => respond(() => pkgs.working(id).schemas[name] ?? notFound(`el schema «${name}»`)),
    saveSchema: (id, name, content) =>
      respond(() => {
        const w = pkgs.writable(id);
        checkName(name);
        w.schemas[name] = clone(content);
        pkgs.persist(id, (saved) => (saved.schemas[name] = clone(content)));
      }),
    deleteSchema: (id, name) =>
      respond(() => {
        const w = pkgs.writable(id);
        if (!(name in w.schemas)) notFound(`el schema «${name}»`);
        delete w.schemas[name];
        pkgs.persist(id, (saved) => delete saved.schemas[name]);
      }),
    listPrompts: (id) => respond(() => Object.keys(pkgs.working(id).prompts).sort()),
    getPrompt: (id, name) => respond(() => ({ text: pkgs.working(id).prompts[name] ?? notFound(`el prompt «${name}»`) })),
    savePrompt: (id, name, text) =>
      respond(() => {
        const w = pkgs.writable(id);
        checkName(name);
        w.prompts[name] = text;
        pkgs.persist(id, (saved) => (saved.prompts[name] = text));
      }),
    deletePrompt: (id, name) =>
      respond(() => {
        const w = pkgs.writable(id);
        if (!(name in w.prompts)) notFound(`el prompt «${name}»`);
        delete w.prompts[name];
        pkgs.persist(id, (saved) => delete saved.prompts[name]);
      }),
    listProviderModels: (id, name) =>
      respond((): ProviderModelsDto => {
        const provider = pkgs.working(id).config.Providers[name] ?? notFound(`el proveedor «${name}»`);
        const type = (provider.ServiceType || name).toLowerCase();
        const listing = mockCatalog.llm?.serviceTypes.find((t) => t.name === type);
        if (!listing?.listsModels) {
          throw new ApiError(422, `El diseñador no sabe listar los modelos de «${provider.ServiceType}».`, [], { code: 'models_not_supported' });
        }
        if (!provider.ApiKey && type === 'gemini') throw new ApiError(422, `El proveedor «${name}» no tiene clave.`, [], { code: 'models_no_key' });
        return { models: mockProviderModels(type), source: type === 'claude-code' ? 'builtin' : 'api' };
      }),
    getTools: (id) =>
      respond((): ToolDto[] => {
        const environment = pkgs.working(id).config;
        requireTrust(id);
        return [
          ...(environment.FileTools?.Enabled === false ? [] : mockFileTools),
          ...(environment.Mcp ?? []).filter((server) => server.Name).map((server) => mockMcpTool(server.Name!)),
        ];
      }),

    getHooks: () => respond((): HookInfoDto[] => structuredClone(mockHooks)),
    getPackageHooks: (id) =>
      respond((): PackageHooksDto => {
        const content = pkgs.working(id);
        return {
          hooks: [...structuredClone(mockHooks), ...unitHooksOf(content.csharp, pkgs.nameOf(id))],
          diagnostics: unitDiagnosticsOf(content.csharp),
          responseTypes: responseTypesOf(content.csharp),
          ...scriptFunctionsOf(content.scripts, plugins.scripts().functions),
        };
      }),
    getSharedCSharp: (id) => respond((): SharedCSharpDto => ({ text: pkgs.working(id).csharp ?? null })),
    saveSharedCSharp: (id, text) =>
      respond(() => {
        const w = pkgs.writable(id);
        if (text === '') delete w.csharp;
        else w.csharp = text;
        pkgs.persist(id, (saved) => {
          if (text === '') delete saved.csharp;
          else saved.csharp = text;
        });
      }),

    getPlugins: () => respond(() => plugins.list()),
    listPluginPrompts: (id) => respond(() => plugins.prompts(id)),
    getPluginPrompt: (id, name) => respond(() => plugins.prompt(id, name)),
    installPlugin: (body) =>
      respond(() => plugins.install(body)).then(({ status, body: response }) => {
        const report = response.report as LoadReportDto;
        if (status === 200) return { kind: 'installed', restartRequired: response.restartRequired === true, report };
        if (status === 202) return { kind: 'pending', pending: response.pending as TrustRequestDto, report };
        return { kind: 'stale', message: String(response.error), pending: response.pending as TrustRequestDto, report };
      }, (e: unknown) => {
        if (e instanceof ApiError && e.code === 'plugin_install_failed') return { kind: 'failed', message: e.message, report: e.body.report };
        throw e;
      }),
    removePlugin: (id) => respond(() => plugins.remove(id)),
    rescanPlugins: () => respond(() => plugins.rescan()),
    addPluginFile: (file) => respond(() => plugins.addFile(file)),
    getPluginRepository: () => respond(() => plugins.repository()),
    removeFromPluginRepository: (id, version) => respond(() => plugins.removeFromRepository(id, version)),
    getNugetSettings: () => respond(describeNugetSettings),
    saveNugetSettings: (request) =>
      respond((): NugetSettingsDto => {
        const problems = nugetProblems(request);
        if (problems.length > 0) throw new ApiError(400, problems.join(' '), [], { error: problems.join(' '), code: 'invalid_nuget_settings', problems });
        nugetEntries = request.sources.map((e) => ({ name: e.name.trim(), source: e.source.trim(), enabled: e.enabled }));
        nugetCache = request.cacheDirectory?.trim() ? request.cacheDirectory.trim() : null;
        return describeNugetSettings();
      }),
    testNugetSource: (source) =>
      respond((): NugetSourceProbeDto => {
        if (source.toLowerCase().startsWith('https://')) return { ok: true, kind: 'url', message: 'Responde (200).', packages: null };
        return /nope|missing|inexistente/i.test(source)
          ? { ok: false, kind: 'folder', message: 'La carpeta no existe.', packages: null }
          : { ok: true, kind: 'folder', message: 'La carpeta existe y tiene 3 paquete(s) .nupkg.', packages: 3 };
      }),
    getNugetCache: () => respond((): NugetCacheInfoDto => ({ directory: describeNugetSettings().cacheDirectory, exists: true, files: 42, packages: 7, bytes: 12_582_912 })),
    getNuget: (id) => respond((): NugetStateDto => nugetState(pkgs.working(id))),
    saveNuget: (id, requires) =>
      respond((): NugetStateDto => {
        const problem = nugetProblem(requires);
        if (problem) throw failure(400, 'invalid_nuget_requirement', problem);
        const clean = requires.map((r) => ({ id: r.id.trim(), version: r.version.trim() }));
        const apply = (content: PackageContent) => {
          const same = JSON.stringify(content.nuget ?? []) === JSON.stringify(clean);
          if (clean.length === 0) delete content.nuget;
          else content.nuget = clean;
          if (clean.length === 0 || !same) delete content.nugetLock;
        };
        apply(pkgs.writable(id));
        pkgs.persist(id, (saved) => apply(saved));
        return nugetState(pkgs.working(id));
      }),
    restoreNuget: (id, force) =>
      respond((): NugetStateDto => {
        requireTrust(id);
        const content = pkgs.writable(id);
        const requires = content.nuget ?? [];
        const notes: NugetNoteDto[] = [];
        const keep = !force && content.nugetLock !== undefined && content.nugetLock.length > 0;
        if (!keep) {
          const ghost = requires.find((r) => /^(Ghost|NotFound)/i.test(r.id));
          if (ghost) {
            const message = `Package '${ghost.id}' was not found in the NuGet sources (mock).`;
            throw new ApiError(502, message, [], { error: message, code: 'nuget_restore_failed', reason: 'not_found' });
          }
          const lock = requires.map((r) => {
            const version = nugetVersionOf(r.version);
            return { id: r.id, version, hash: nugetHashOf(r.id, version), direct: true };
          });
          content.nugetLock = lock;
          pkgs.persist(id, (saved) => {
            saved.nuget = structuredClone(requires);
            saved.nugetLock = structuredClone(lock);
          });
        }
        if (requires.length === 0) delete content.nugetLock;
        return { ...nugetState(content), notes, resolved: !keep };
      }),

    completeCode: (body) => respond(() => mockCompleteCode(body)),
    checkCode: (id, body) =>
      respond(() => {
        pkgs.working(id);
        return mockCheckCode(body);
      }),
    checkStepCode: (id, body) =>
      respond(() => {
        pkgs.working(id);
        return mockCheckStepCode(body);
      }),
    getCodeSnippets: () => respond(() => structuredClone(MOCK_CODE_SNIPPETS)),
    getHelp: (topic) =>
      respond(() => {
        const help = mockHelp(topic);
        if (!help) notFound(`el tema de ayuda «${topic}»`);
        return help;
      }),
    getScriptCatalog: () =>
      respond((): ScriptCatalogDto => {
        const fromPlugins = plugins.scripts();
        return {
          hostFunctions: [
            ...MOCK_HOST_FUNCTIONS.map((f) => ({ name: f.name, description: f.description, argsSchema: structuredClone(f.argsSchema), grantable: true })),
            // Métodos de los objetos de script de los plugins cargados: los concede el plugin.
            ...fromPlugins.methods.map((m) => ({ name: m.name, description: m.description, argsSchema: null, grantable: true, object: m.object })),
          ],
          libraries: [...new Map(fromPlugins.functions.map((f) => [f.library, { name: f.library, description: null, source: `plugin:${f.plugin}` }])).values()],
        };
      }),
    getPackageScripts: (id) =>
      respond((): PackageScriptsDto => {
        const content = pkgs.working(id);
        return {
          libraries: Object.entries(content.scripts ?? {})
            .sort(([a], [b]) => a.localeCompare(b))
            .map(([name, text]) => ({ name, text, sha256: scriptSha(text) })),
          hostFunctions: [...(content.scriptHost ?? [])].sort(),
        };
      }),
    savePackageScript: (id, name, text) =>
      respond(() => {
        if (!/^[A-Za-z0-9._-]+$/.test(name)) throw failure(400, 'invalid_script_name', `'${name}' is not a valid library name (letters, digits, '-' and '_').`);
        const apply = (content: PackageContent) => {
          if (text === '') {
            delete content.scripts?.[name];
            if (content.scripts && Object.keys(content.scripts).length === 0) delete content.scripts;
          } else {
            content.scripts = { ...(content.scripts ?? {}), [name]: text };
          }
        };
        apply(pkgs.writable(id));
        pkgs.persist(id, apply);
      }),
    deletePackageScript: (id, name) =>
      respond(() => {
        if (pkgs.working(id).scripts?.[name] === undefined) throw failure(404, 'not_found', `The library '${name}' does not exist.`);
        const apply = (content: PackageContent) => {
          if (content.scripts) {
            delete content.scripts[name];
            if (Object.keys(content.scripts).length === 0) delete content.scripts;
          }
        };
        apply(pkgs.writable(id));
        pkgs.persist(id, apply);
      }),
    savePackageScriptHost: (id, hostFunctions) =>
      respond((): string[] => {
        const names = [...new Set(hostFunctions.map((n) => n.trim()).filter((n) => n.length > 0))].sort();
        const unknown = names.filter((n) => !MOCK_HOST_FUNCTIONS.some((f) => f.name === n));
        if (unknown.length > 0) throw failure(400, 'unknown_host_function', `Unknown host function(s): ${unknown.join(', ')}.`);
        const apply = (content: PackageContent) => {
          if (names.length === 0) delete content.scriptHost;
          else content.scriptHost = names;
        };
        apply(pkgs.writable(id));
        pkgs.persist(id, apply);
        return names;
      }),

    getSecretsStatus: () => respond(() => secrets),
    unlockSecrets: (password) =>
      respond(() => {
        if (secrets.firstTime) {
          masterPassword = password;
          secrets = { ...secrets, unlocked: true, source: 'session', firstTime: false };
        } else if (password !== masterPassword) {
          throw failure(422, 'wrong_master_key', 'Contraseña maestra incorrecta para este paquete.');
        } else {
          secrets = { ...secrets, unlocked: true, source: 'session' };
        }
        return secrets;
      }),
    lockSecrets: () =>
      respond(() => {
        secrets = { ...secrets, unlocked: false, source: null };
        return secrets;
      }),
    listLibraryConfigs: () => respond(() => library.listConfigs()),
    getLibraryConfig: (name) => respond(() => library.getConfig(name)),
    saveLibraryConfig: (name, config) =>
      respond((): string[] => {
        const before = library.getConfig(name);
        requireKeyForNewSecrets(config);
        library.saveConfig(name, config);
        return !secrets.unlocked && configHasSecrets(library.getConfig(name)) && configHasSecrets(before) ? [NO_PASSWORD_WARNING] : [];
      }),
    deleteLibraryConfig: (name) => respond(() => library.removeConfig(name)),
    createLibraryConfig: (request) => respond(() => library.createConfig(request, pkgs.working(request.fromPackage))),
    applyLibraryConfig: (name, request) =>
      respond(() => {
        const result = library.applyConfig(name, request.mode, pkgs.writable(request.package), secrets.unlocked, undefined, request.sections);
        // El servidor no registra confianza al aplicar: si la configuración trae MCP o carpetas, el paquete deja de ser confiable.
        pkgs.controls.setUntrusted(request.package, true);
        return result;
      }),
    getLibraryConfigSections: (name) => respond(() => library.sectionsOf(name)),
    getPackageConfigSections: (id) => respond(() => describeSections(pkgs.savedContent(id).config)),
    importConfigFromPackage: (request) =>
      respond(() => {
        const result = library.applyConfig('', request.mode, pkgs.writable(request.package), secrets.unlocked, pkgs.savedContent(request.fromPackage), request.sections);
        pkgs.controls.setUntrusted(request.package, true);
        return result;
      }),
    renameLibraryItem: (kind, name, newName) => respond(() => (kind === 'templates' ? templates.rename(name, newName) : library.renameItem(kind, name, newName))),
    importLibraryItem: (kind, zip, name) => respond(() => (kind === 'templates' ? templates.importItem(zip.size, name) : library.importItem(kind, zip.size, name))),
    exportLibraryItem: async (kind, name, secretsMode) => {
      if (latency > 0) await sleep(latency);
      return kind === 'templates' ? templates.exportItem(name) : library.exportItem(kind, name, secretsMode);
    },
    deleteLibraryItem: (kind, name) => respond(() => (kind === 'templates' ? templates.remove(name) : library.removeConfig(name))),
    listLibraryTemplates: () => respond(() => templates.list()),
    getTemplate: (name) => respond(() => templates.get(name)),
    saveTemplate: (name, content) => respond(() => templates.save(name, content)),
    suggestTemplate: (request) => respond(() => templates.suggest(pkgs.working(request.package), request)),
    createTemplate: (request) => respond(() => templates.createFromSelection(pkgs.working(request.fromPackage), request)),
    instantiateTemplate: (name, request) =>
      respond(() => {
        const working = pkgs.writable(request.package);
        const trusted = pkgs.isTrusted(request.package);
        // Con el paquete no confiable no se listan las tools (listar arranca servidores MCP): no se comprueban.
        const tools = trusted ? [...(working.config.FileTools?.Enabled === false ? [] : mockFileTools), ...(working.config.Mcp ?? []).filter((s) => s.Name).map((s) => mockMcpTool(s.Name!))].map((t) => t.name) : undefined;
        return templates.instantiate(name, working, request, tools);
      }),
    getTemplateOrigins: (packageId) => respond(() => templates.origins(pkgs.working(packageId))),
    migrateWorkspace: (dryRun) =>
      respond((): MigrationReportDto => {
        const report: MigrationReportDto = {
          dryRun,
          needed: legacyWorkspace,
          packages: legacyWorkspace ? [{ name: 'workflow-antiguo', created: !dryRun }] : [],
          warnings: legacyWorkspace ? ['Un Storage relativo cambia de significado: ahora cuelga de la carpeta de datos del paquete.'] : [],
          errors: [],
        };
        if (legacyWorkspace && !dryRun) {
          legacyWorkspace = false;
          pkgs.create({ name: 'workflow-antiguo' });
        }
        return report;
      }),

    startRun: (request) =>
      respond(() => {
        requireTrust(request.package, request.document);
        const document = request.document ?? (request.source === 'saved' ? pkgs.savedDocument(request.package) : pkgs.working(request.package).document);
        requireSecrets(document);
        return {
          runId: launch(request.package, clone(document), request.input, failAtFromInput(request.input) ?? options.failStepId, {
            input: request.input,
            context: request.context,
          }),
        };
      }),
    listSuspended: () =>
      respond(() =>
        [...suspensions.values()]
          .map(({ document: _document, input: _input, fromPreviousSession, packageId, ...dto }) => ({
            ...dto,
            resumable: !(fromPreviousSession && (configOf(packageId).Storage?.Context?.Type ?? 'memory') === 'memory'),
          }))
          .sort((a, b) => b.suspendedAt.localeCompare(a.suspendedAt)),
      ),
    discardSuspended: (runId) =>
      respond(() => {
        if (!suspensions.has(runId)) notFound(`la ejecución suspendida «${runId}»`);
        suspensions.delete(runId);
        sessions.discarded(runId);
      }),
    resumeRun: (runId, response) =>
      respond(() => {
        const record = suspensions.get(runId) ?? notFound(`la ejecución suspendida «${runId}»`);
        const contextType = configOf(record.packageId).Storage?.Context?.Type ?? 'memory';
        if (record.fromPreviousSession && contextType === 'memory') {
          throw new ApiError(409, 'El contexto de esta ejecución estaba en memoria y se perdió al reiniciar; no se puede reanudar.');
        }
        const step = findStep(record.document.steps, record.stepId);
        let schema: JsonValue | undefined;
        try {
          schema = step?.outputSchema ? pkgs.contentOf(record.packageId).schemas[step.outputSchema] : undefined;
        } catch {
          schema = undefined;
        }
        const required = schema && typeof schema === 'object' && !Array.isArray(schema) && Array.isArray(schema.required) ? schema.required.map(String) : [];
        suspensions.delete(runId);
        const next = launch(record.packageId, record.document, record.input, options.failStepId, {
          input: record.input,
          resume: { stepId: record.stepId, response, requiredKeys: required, resumedFrom: runId },
        });
        const observer = sessions.resumed(runId, next);
        if (observer) runs.get(next)!.observer = observer;
        return { runId: next };
      }),
    listSessions: (packageId) => respond(() => sessions.list(packageId)),
    createSession: (request) =>
      respond(() => {
        requireSecrets(pkgs.savedDocument(request.package));
        return sessions.create(request);
      }),
    getSession: (id) => respond(() => sessions.get(id)),
    deleteSession: (id) => respond(() => sessions.remove(id)),
    startTurn: (id, input) =>
      respond(() => {
        const packageId = sessions.get(id).packageId;
        if (packageId) requireSecrets(pkgs.savedDocument(packageId));
        return sessions.startTurn(id, input);
      }),
    getRun: (runId) => respond(() => getRunOrThrow(runId).info),
    cancelRun: (runId) =>
      respond(() => {
        const run = getRunOrThrow(runId);
        if (run.info.status !== 'running') throw new ApiError(409, 'La ejecución ya no está en curso.');
        if (run.timer) clearTimeout(run.timer);
        run.pending = [{ type: 'run.cancelled', level: 'warning', message: 'Cancelada por el usuario' }];
        pump(run);
      }),
    subscribeRun: (runId, subscription: RunSubscription) =>
      new Promise<void>((resolve, reject) => {
        const run = runs.get(runId);
        if (!run) {
          reject(new ApiError(404, `No existe la ejecución «${runId}».`));
          return;
        }
        const { onEvent, onStatus, signal, after = 0 } = subscription;
        const finish = () => {
          run.listeners.delete(listener);
          signal.removeEventListener('abort', finish);
          onStatus?.('closed');
          resolve();
        };
        const listener = (event: RunEventDto) => {
          onEvent(event);
          if (TERMINAL_RUN_EVENTS.has(event.type)) finish();
        };
        if (signal.aborted) {
          resolve();
          return;
        }
        signal.addEventListener('abort', finish, { once: true });
        onStatus?.('open');
        for (const event of run.events) {
          if (event.seq <= after) continue;
          listener(event);
          if (TERMINAL_RUN_EVENTS.has(event.type)) return;
        }
        run.listeners.add(listener);
      }),
  };
  return {
    ...api,
    // Las palancas son las del workspace abierto: al abrir otro, los paquetes son otros.
    get controls() {
      return pkgs.controls;
    },
  };
}
