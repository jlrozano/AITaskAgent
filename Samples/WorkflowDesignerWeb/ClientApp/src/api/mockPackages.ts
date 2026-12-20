// Paquetes simulados (especificación §4 y §9.2): cada paquete guarda su contenido «en el zip» (`saved`) y, abierto,
// una copia de trabajo aparte (`working`) sobre la que escriben los endpoints de workflow, config, schemas y prompts.
// Imita lo que el backend hará: 404 si no está abierto, 423 en solo lectura, 409 al guardar si el zip cambió por fuera.
import { allSteps } from '../domain/documentTree';
import { isValidResourceName } from '../domain/ids';
import { ApiError } from './client';
import { configHasSecrets, stripConfig } from './mockConfig';
import { mockAroundSignatureByArgsType, mockEnvironment, mockPrompts, mockSchemas, mockSignatureByArgsType, mockWorkflows } from './mockData';
import { emitYaml } from './mockYaml';
import type {
  CreatePackageRequest,
  EnvironmentDto,
  HookInfoDto,
  JsonValue,
  OpenPackageRequest,
  OpenPackageResult,
  PackageExportDto,
  PackageSummaryDto,
  ScriptFunctionDto,
  SecretsMode,
  NugetLockPackageDto,
  NugetRequirementDto,
  TrustCSharpDto,
  TrustNugetDto,
  TrustScriptsDto,
  TrustDto,
  TrustExecDto,
  TrustPluginDto,
  WorkflowDocumentDto,
  WorkflowLayoutDto,
} from './types';

const clone = <T>(value: T): T => structuredClone(value);

/** Id de 32 hex derivado del nombre: estable entre ejecuciones para que los tests puedan nombrar un paquete del mock. */
export function mockPackageId(name: string): string {
  let out = '';
  for (let lane = 0; lane < 4; lane++) {
    let h = 2166136261 ^ (lane * 16777619);
    for (let i = 0; i < name.length; i++) h = Math.imul(h ^ name.charCodeAt(i), 16777619) >>> 0;
    out += h.toString(16).padStart(8, '0');
  }
  return out;
}

/** Una entrada de `manifest.templates`: de qué plantilla vienen steps insertados (informativo, §7.7). */
export interface TemplateOriginRecord {
  template: string;
  templateId: string;
  sha256: string;
  insertedAt: string;
  stepIds: string[];
}

/** Lo que guarda un paquete: lo que hay en el zip, o en la copia de trabajo mientras se edita. */
export interface PackageContent {
  document: WorkflowDocumentDto;
  layout: WorkflowLayoutDto;
  config: EnvironmentDto;
  schemas: Record<string, JsonValue>;
  prompts: Record<string, string>;
  /** `manifest.templates`: se anota al insertar una plantilla. */
  templates?: TemplateOriginRecord[];
  /** `csharp/shared.cs`: las declaraciones compartidas de la unidad C# del paquete. */
  csharp?: string;
  /** `manifest.requires.nuget`: los paquetes NuGet que declara (§16). */
  nuget?: NugetRequirementDto[];
  /** `nuget.lock.json`: el lock hecho para esas declaraciones; falta si no se restauró. */
  nugetLock?: NugetLockPackageDto[];
  /** `scripts/<name>.js`: las librerías JS del paquete (§18). */
  scripts?: Record<string, string>;
  /** `manifest.requires.hostFunctions`: las funciones del host que el paquete pide (§18.4). */
  scriptHost?: string[];
}

/** Las funciones del host que el simulador conoce y su descripción (las tres del backend). */
export const MOCK_HOST_FUNCTIONS: { name: string; description: string; argsSchema: { type: 'string'; description: string } }[] = [
  { name: 'config.get', description: 'Lee un valor de configuración de solo lectura que el host expone a los scripts.', argsSchema: { type: 'string', description: 'Nombre del valor.' } },
  { name: 'file.exists', description: 'Dice si un fichero existe bajo las carpetas que el host permite.', argsSchema: { type: 'string', description: 'Ruta del fichero.' } },
  { name: 'file.readText', description: 'Lee un fichero de texto UTF-8 bajo las carpetas que el host permite (máx. 1 MiB).', argsSchema: { type: 'string', description: 'Ruta del fichero.' } },
];

/**
 * Las funciones JS que valen como validador (`js:<librería>.<función>`, §18.7): las que exportan las librerías del paquete (`exports.x = function…`,
 * leído con una expresión regular; el servidor las enumera ejecutando la librería) y las de las librerías de los plugins cargados.
 */
export function scriptFunctionsOf(
  scripts: Record<string, string> | undefined,
  plugin: readonly { library: string; function: string; plugin: string }[] = [],
): { scriptFunctions: ScriptFunctionDto[]; scriptProblems: string[] } {
  const scriptFunctions: ScriptFunctionDto[] = [];
  const scriptProblems: string[] = [];
  for (const [library, text] of Object.entries(scripts ?? {}).sort(([a], [b]) => a.localeCompare(b))) {
    const names = [...text.matchAll(/\b(?:module\.)?exports\.([A-Za-z_$][\w$]*)\s*=\s*(?:function\b|\()/g)].map((m) => m[1]!);
    if (names.length === 0) scriptProblems.push(`scripts/${library}.js: no exporta ninguna función.`);
    for (const fn of [...new Set(names)]) scriptFunctions.push({ name: `js:${library}.${fn}`, library, function: fn, source: 'package' });
  }
  for (const f of plugin) scriptFunctions.push({ name: `js:${f.library}.${f.function}`, library: f.library, function: f.function, source: `plugin:${f.plugin}` });
  return { scriptFunctions, scriptProblems };
}

/** El JavaScript de un paquete como lo enseña el diálogo de confianza. */
export function scriptsTrustOf(scripts: Record<string, string> | undefined, requested: string[] | undefined): TrustScriptsDto | undefined {
  const libraries = Object.entries(scripts ?? {})
    .sort(([a], [b]) => a.localeCompare(b))
    .map(([name, code]) => ({ name, code, lineCount: lineCount(code), sha256: fakeSha(code) }));
  const hostFunctions = [...(requested ?? [])]
    .sort((a, b) => a.localeCompare(b))
    .map((name) => ({
      name,
      description: MOCK_HOST_FUNCTIONS.find((f) => f.name === name)?.description ?? null,
      granted: MOCK_HOST_FUNCTIONS.some((f) => f.name === name),
    }));
  return libraries.length === 0 && hostFunctions.length === 0 ? undefined : { libraries, hostFunctions };
}

interface EditSession {
  editId: string;
  working: PackageContent;
  /** Revisión del zip cuando se abrió: si cambia por fuera, guardar da 409. */
  baseRevision: number;
  readOnly: boolean;
  recovered: boolean;
}

interface MockPackage {
  id: string;
  name: string;
  description?: string;
  updatedAt: string;
  saved: PackageContent;
  /** Sube con cada guardado y con `touchSaved` (el zip modificado por fuera). */
  revision: number;
  edit?: EditSession;
  /** Copia de trabajo huérfana de una sesión anterior (con cambios sin guardar). */
  orphan?: PackageContent;
  untrusted: boolean;
  locked: boolean;
}

export interface MockPackageOptions {
  /** Nombres de paquete que arrancan sin confiar (§8). */
  untrusted?: string[];
  /** Nombres con una copia de trabajo huérfana: al abrirlos hay que elegir recuperar o descartar. */
  recoverable?: string[];
  /** Nombres abiertos por otro proceso (solo lectura). */
  locked?: string[];
  /** Nombres que salen con `problems: ['duplicate-id']` (una copia hecha a mano comparte id con otro). */
  duplicateIds?: string[];
}

/** Palancas para provocar en un test lo que el backend haría por su cuenta. */
export interface MockPackageControls {
  /** Simula que el zip cambió por fuera tras abrirlo: el siguiente guardado sin `force` da 409. */
  touchSaved(id: string): void;
  /** Marca el paquete como ajeno sin confirmar (solo pide confianza si su configuración trae MCP o carpetas). */
  setUntrusted(id: string, untrusted: boolean): void;
  /** Marca los paquetes de esos nombres con `problems: ['duplicate-id']` en la lista. */
  setDuplicateIds(names: string[]): void;
}

export const emptyConfig = (): EnvironmentDto => ({ Providers: {}, Profiles: {} });

function summaryOf(p: MockPackage): PackageSummaryDto {
  const hasSecrets = configHasSecrets(p.saved.config);
  return {
    id: p.id,
    name: p.name,
    file: `${p.name}.zip`,
    updatedAt: p.updatedAt,
    ...(p.description ? { description: p.description } : {}),
    hasSecrets,
    open: p.edit !== undefined,
    ...(p.locked ? { readOnly: true } : {}),
    problems: [],
  };
}

const isTemplate = (text: string) => text.includes('{{');

/** Un resumen que no es un SHA-256 de verdad (el mock no tiene criptografía a mano) pero cambia con el texto. */
function fakeSha(text: string): string {
  return mockPackageId(text).padEnd(64, '0');
}

const lineCount = (text: string) => (text === '' ? 0 : text.replace(/\n+$/, '').split('\n').length);

/** El C# de un documento (los `CSharpStep`, anidados incluidos) y del fichero compartido, como el backend lo enseña. */
export function csharpOf(document: WorkflowDocumentDto, shared: string | undefined): TrustCSharpDto | undefined {
  const steps = allSteps(document)
    .map(({ step }) => step)
    .filter((step) => step.type === 'CSharpStep')
    .map((step) => {
      const code = typeof step.properties.code === 'string' ? step.properties.code : '';
      return { stepId: step.id, code, lineCount: lineCount(code), sha256: fakeSha(code) };
    });
  const text = shared?.trim() ? shared : undefined;
  if (steps.length === 0 && text === undefined) return undefined;
  return { steps, shared: text === undefined ? null : { stepId: null, code: text, lineCount: lineCount(text), sha256: fakeSha(text) } };
}

/**
 * Steps de un plugin que el simulador conoce (§25.9): el tag y el plugin que lo aporta. Basta para que el diálogo de confianza enseñe el
 * plugin de un workflow que use `ExampleUppercase`; el catálogo base del simulador no los lista.
 */
const MOCK_PLUGIN_STEPS: Record<string, { id: string; version: string; origin: 'folder' | 'nuget'; scope: 'explicit' | 'workspace' | 'install'; folder: string }> = {
  ExampleUppercase: { id: 'ExamplePlugin', version: '1.0.0', origin: 'folder', scope: 'explicit', folder: 'C:/plugins/ExamplePlugin' },
};

/** Los plugins cuyos steps usa el documento (anidados incluidos), con los ids de los steps que los usan; el SHA-512 es el del simulador. */
export function pluginsOf(document: WorkflowDocumentDto): TrustPluginDto[] {
  const byId = new Map<string, TrustPluginDto>();
  for (const { step } of allSteps(document)) {
    const known = step.type ? MOCK_PLUGIN_STEPS[step.type] : undefined;
    if (!known) continue;
    const item = byId.get(known.id) ?? { ...known, sha512: `sha512-${fakeSha(`${known.id}@${known.version}`)}`, steps: [] };
    item.steps.push(step.id);
    byId.set(known.id, item);
  }
  return [...byId.values()].sort((a, b) => a.id.localeCompare(b.id));
}

/** Convierte un rango de NuGet en la versión exacta que resolvería el simulador. */
export function nugetVersionOf(range: string): string {
  const found = /\d+(?:\.\d+){0,3}/.exec(range)?.[0] ?? '0.0.0';
  const parts = found.split('.');
  while (parts.length < 3) parts.push('0');
  return parts.join('.');
}

/** El hash (no criptográfico, solo estable) que el simulador pone a un paquete del lock. */
export function nugetHashOf(id: string, version: string): string {
  return `sha512-${btoa(mockPackageId(`${id}@${version}`)).replace(/=+$/, '').padEnd(24, 'A')}`;
}

/** Un NuGet declarado no es válido: el texto que daría el servidor, o null. */
export function nugetProblem(requires: NugetRequirementDto[]): string | null {
  const seen = new Set<string>();
  for (const r of requires) {
    const id = r.id.trim();
    if (!/^[A-Za-z0-9][A-Za-z0-9_.-]{0,127}$/.test(id)) return `'${r.id}' is not a valid NuGet package id.`;
    if (r.version.trim() === '') return `Package '${id}' has no version.`;
    if (r.version.includes('*')) return `Package '${id}': floating versions ('${r.version}') are not allowed; write an exact version or a range.`;
    if (seen.has(id.toLowerCase())) return `Package '${id}' is declared more than once.`;
    seen.add(id.toLowerCase());
  }
  return null;
}

/** Lo que el diálogo de confianza lista de NuGet: el lock si es el de lo declarado, y si no lo declarado (sin hash). */
export function nugetTrustOf(requires: NugetRequirementDto[] | undefined, lock: NugetLockPackageDto[] | undefined): TrustNugetDto[] {
  if (!requires || requires.length === 0) return [];
  if (lock && lock.length > 0) return lock.map((p) => ({ id: p.id, version: p.version, hash: p.hash, direct: p.direct }));
  return requires.map((r) => ({ id: r.id, version: r.version, hash: null, direct: true }));
}

/** Los nombres de schema de las clases `[ResponseType]` / `[ResponseType("Nombre")]` de un `shared.cs`. */
export function responseTypesOf(text: string | undefined): string[] {
  if (!text) return [];
  const names: string[] = [];
  let pending: string | null | undefined;
  for (const line of text.split('\n')) {
    const attribute = /\[ResponseType(?:\("([^"]*)"\))?\]/.exec(line);
    if (attribute) pending = attribute[1] ?? null;
    const cls = /\bclass\s+(\w+)/.exec(line);
    if (cls && pending !== undefined) {
      names.push(pending ?? cls[1]!);
      pending = undefined;
    }
  }
  return names;
}

/** Los hooks, validadores y validadores de resultado que declara un `shared.cs` (lectura por líneas de los atributos, no un compilador). */
export function unitHooksOf(text: string | undefined, packageName: string): HookInfoDto[] {
  if (!text) return [];
  const kinds: Record<string, HookInfoDto['kind']> = { Hook: 'hook', Validator: 'stepValidator', ResultValidator: 'resultValidator' };
  const found: HookInfoDto[] = [];
  let owner = '';
  let pending: HookInfoDto['kind'] | null = null;
  for (const line of text.split('\n')) {
    const cls = /\bclass\s+(\w+)/.exec(line);
    if (cls) owner = cls[1]!;
    const attribute = /\[(Hook|Validator|ResultValidator)\b/.exec(line);
    if (attribute) pending = kinds[attribute[1]!]!;
    const method = /public static\s+(.*?)\s(\w+)\s*\(([^()]*(?:\([^()]*\)[^()]*)*)\)\s*(?:=>|\{|$)/.exec(line);
    if (method && pending) {
      // La firma del delegado a la que encaja el método, por el tipo de su primer parámetro (el servidor real compara tipos de delegado):
      // con un segundo parámetro (`next`), la forma antigua «alrededor» del slot; si no, la que escribe el diseñador.
      const argsType = /^\s*(?:global::)?(?:[\w]+\.)*(\w+)/.exec(method[3]!)?.[1] ?? '';
      const around = method[3]!.includes(',') ? mockAroundSignatureByArgsType[argsType] : undefined;
      found.push({ name: `${owner}.${method[2]}`, kind: pending, signature: around ?? mockSignatureByArgsType[argsType] ?? 'Func<...>', source: `unit:${packageName}` });
      pending = null;
    }
  }
  return found;
}

/** Un error de compilación de juguete: llaves sin cerrar en `shared.cs` (el servidor real compila con Roslyn). */
export function unitDiagnosticsOf(text: string | undefined): { message: string; line?: number; file: string }[] {
  if (!text) return [];
  const balance = [...text].reduce((n, c) => n + (c === '{' ? 1 : c === '}' ? -1 : 0), 0);
  if (balance === 0) return [];
  return [{ file: 'csharp/shared.cs', line: text.split('\n').length, message: balance > 0 ? "Se esperaba '}'." : "Se esperaba una declaración, no '}'." }];
}

/** Los `ExecStep` de un documento (anidados incluidos), como el backend los enseña: sin valores de entorno ni stdin. */
function execOf(document: WorkflowDocumentDto): TrustExecDto[] {
  return allSteps(document)
    .map(({ step }) => step)
    .filter((step) => step.type === 'ExecStep')
    .map((step) => {
      const props = step.properties;
      const args = (Array.isArray(props.args) ? props.args : []).map((a) => ({ text: String(a), dynamic: isTemplate(String(a)) }));
      const workingDirectory = typeof props.workingDirectory === 'string' && props.workingDirectory !== '' ? props.workingDirectory : undefined;
      const env = props.env !== null && typeof props.env === 'object' && !Array.isArray(props.env) ? Object.keys(props.env).sort() : [];
      return {
        stepId: step.id,
        executable: typeof props.executable === 'string' ? props.executable : '',
        args,
        dynamicArgumentCount: args.filter((a) => a.dynamic).length,
        ...(workingDirectory ? { workingDirectory } : {}),
        workingDirectoryDynamic: workingDirectory !== undefined && isTemplate(workingDirectory),
        envNames: env,
        inheritsAllEnvironment: props.inheritEnvironment === 'all',
      };
    });
}

/**
 * Lo que el diálogo de confianza enseña (§8): servidores MCP, carpetas de FileTools y comandos externos (`ExecStep`) del workflow
 * (el `document` de la petición si lo trae, si no el de la copia de trabajo o el guardado); `required` si hay algo.
 */
function trustOf(pkg: MockPackage, document?: WorkflowDocumentDto): TrustDto {
  const content = pkg.edit?.working ?? pkg.saved;
  const config = content.config;
  const exec = execOf(document ?? content.document);
  const mcp = (config.Mcp ?? []).map((s) => ({
    name: s.Name ?? '',
    transportType: s.TransportType ?? 'Stdio',
    ...(s.Command ? { command: s.Command } : {}),
    arguments: s.Arguments ?? [],
    ...(s.Url ? { url: s.Url } : {}),
  }));
  const tools = config.FileTools;
  const enabled = tools?.Enabled !== false;
  const root = enabled ? tools?.RootDirectory?.trim() || undefined : undefined;
  const fileToolsDirectories = enabled ? [...(tools?.AdditionalAllowedDirectories ?? [])] : [];
  const csharp = csharpOf(document ?? content.document, content.csharp);
  const nuget = nugetTrustOf(content.nuget, content.nugetLock);
  const plugins = pluginsOf(document ?? content.document);
  const scripts = scriptsTrustOf(content.scripts, content.scriptHost);
  const required =
    mcp.length > 0 || fileToolsDirectories.length > 0 || root !== undefined || exec.length > 0 || csharp !== undefined || nuget.length > 0 || plugins.length > 0 || (scripts?.hostFunctions.length ?? 0) > 0;
  return {
    trusted: !pkg.untrusted || !required,
    required,
    hash: JSON.stringify([mcp, root, fileToolsDirectories, exec, csharp?.steps.map((s) => [s.stepId, s.sha256]), csharp?.shared?.sha256, nuget.map((n) => [n.id, n.version, n.hash]), plugins.map((e) => [e.id, e.sha512]), (scripts?.hostFunctions.length ?? 0) > 0 ? [scripts?.libraries.map((l) => [l.name, l.sha256]), scripts?.hostFunctions.map((f) => f.name)] : null]),
    mcp,
    ...(root ? { fileToolsRoot: root } : {}),
    fileToolsDirectories,
    ...(exec.length > 0 ? { exec } : {}),
    ...(csharp ? { csharp } : {}),
    ...(nuget.length > 0 ? { nuget } : {}),
    ...(plugins.length > 0 ? { plugins } : {}),
    ...(scripts ? { scripts } : {}),
  };
}

function signature(content: PackageContent): string {
  return JSON.stringify([content.document, content.layout, content.config, content.schemas, content.prompts, content.templates ?? [], content.csharp ?? null, content.nuget ?? null, content.nugetLock ?? null, content.scripts ?? null, content.scriptHost ?? null]);
}

/** Lo que el paquete simulado pide al resto del mock (la biblioteca). */
export interface MockPackageHooks {
  /** Copia de una configuración de la biblioteca (`fromConfig`); lanza 404 si no existe. */
  configFor?: (name: string) => EnvironmentDto;
}

export function createMockPackages(options: MockPackageOptions = {}, hooks: MockPackageHooks = {}) {
  const packages = new Map<string, MockPackage>();
  let created = 0;
  let editCounter = 0;
  let duplicates = new Set<string>(options.duplicateIds);

  for (const [name, wf] of Object.entries(clone(mockWorkflows))) {
    packages.set(mockPackageId(name), {
      id: mockPackageId(name),
      name,
      updatedAt: new Date(2026, 9, 1).toISOString(),
      saved: { document: wf.document, layout: wf.layout, config: clone(mockEnvironment), schemas: clone(mockSchemas), prompts: { ...mockPrompts } },
      revision: 1,
      untrusted: options.untrusted?.includes(name) ?? false,
      locked: options.locked?.includes(name) ?? false,
      ...(options.recoverable?.includes(name)
        ? { orphan: { document: { ...clone(wf.document), name: `${name} (recuperado)` }, layout: clone(wf.layout), config: clone(mockEnvironment), schemas: clone(mockSchemas), prompts: { ...mockPrompts } } }
        : {}),
    });
  }

  const notFound = (id: string): never => {
    throw new ApiError(404, `No existe el paquete «${id}».`);
  };
  const find = (id: string): MockPackage => packages.get(id) ?? notFound(id);

  function checkName(name: string): void {
    if (!isValidResourceName(name)) throw new ApiError(400, `El nombre «${name}» no es válido: usa letras, números, «.», «_» o «-».`);
    if ([...packages.values()].some((p) => p.name.toLowerCase() === name.toLowerCase())) throw new ApiError(409, `Ya existe un paquete llamado «${name}».`);
  }

  function add(name: string, content: PackageContent, untrusted: boolean): MockPackage {
    const id = mockPackageId(`${name}:${++created}`);
    const pkg: MockPackage = { id, name, updatedAt: new Date().toISOString(), saved: content, revision: 1, untrusted, locked: false };
    packages.set(id, pkg);
    return pkg;
  }

  /** La sesión de edición del paquete: 404 si no está abierto (§9.2). */
  function session(id: string): EditSession {
    const pkg = find(id);
    if (!pkg.edit) throw new ApiError(404, `El paquete «${pkg.name}» no está abierto.`);
    return pkg.edit;
  }

  return {
    list: (): PackageSummaryDto[] => [...packages.values()].map((p) => (duplicates.has(p.name) ? { ...summaryOf(p), problems: ['duplicate-id'] } : summaryOf(p))),
    byName: (name: string): MockPackage | undefined => [...packages.values()].find((p) => p.name === name),
    nameOf: (id: string): string => find(id).name,
    savedDocument: (id: string): WorkflowDocumentDto => find(id).saved.document,
    /** Contenido vigente: la copia de trabajo si está abierto y, si no, el zip. */
    contentOf: (id: string): PackageContent => {
      const pkg = find(id);
      return pkg.edit?.working ?? pkg.saved;
    },
    trustOf: (id: string, document?: WorkflowDocumentDto): TrustDto => trustOf(find(id), document),
    isTrusted: (id: string): boolean => trustOf(find(id)).trusted,
    isDirty: (id: string): boolean => {
      const pkg = find(id);
      return pkg.edit !== undefined && signature(pkg.edit.working) !== signature(pkg.saved);
    },

    /** Paquetes abiertos con cambios sin guardar (lo que el backend cuenta antes de cambiar de workspace). */
    unsaved: (): { id: string; name: string }[] =>
      [...packages.values()].filter((p) => p.edit !== undefined && !p.edit.readOnly && signature(p.edit.working) !== signature(p.saved)).map((p) => ({ id: p.id, name: p.name })),

    create(request: CreatePackageRequest): PackageSummaryDto {
      checkName(request.name);
      const config = request.fromConfig ? (hooks.configFor ? hooks.configFor(request.fromConfig) : clone(mockEnvironment)) : emptyConfig();
      const pkg = add(request.name, { document: { name: request.name, steps: [] }, layout: { version: 1, positions: {} }, config, schemas: {}, prompts: {} }, false);
      return summaryOf(pkg);
    },

    /** El mock no lee zips: un zip no vacío da un paquete vacío (de otro, sin confiar). Vacío = 422, como un zip ilegible. */
    importZip(size: number, name: string | undefined): PackageSummaryDto {
      if (size === 0) throw new ApiError(422, 'El fichero no es un zip válido (RN-05): falta manifest.json.');
      const finalName = name ?? 'importado';
      checkName(finalName);
      return summaryOf(add(finalName, { document: { name: finalName, steps: [] }, layout: { version: 1, positions: {} }, config: emptyConfig(), schemas: {}, prompts: {} }, true));
    },

    open(id: string, request: OpenPackageRequest = {}): OpenPackageResult {
      const pkg = find(id);
      if (pkg.edit) {
        return {
          editId: pkg.edit.editId,
          readOnly: pkg.edit.readOnly,
          ...(pkg.edit.readOnly ? { lockedBy: 'pid 4242 on OTRO-EQUIPO' } : {}),
          recovered: pkg.edit.recovered,
          dirty: signature(pkg.edit.working) !== signature(pkg.saved),
          trust: trustOf(pkg),
        };
      }
      if (pkg.orphan && request.recovery === undefined) return { readOnly: false, recoverable: true };
      const recovered = pkg.orphan !== undefined && request.recovery === 'recover';
      const working = recovered ? clone(pkg.orphan!) : clone(pkg.saved);
      pkg.orphan = undefined;
      pkg.edit = { editId: `edit-${++editCounter}`, working, baseRevision: pkg.revision, readOnly: pkg.locked, recovered };
      return {
        editId: pkg.edit.editId,
        readOnly: pkg.locked,
        ...(pkg.locked ? { lockedBy: 'pid 4242 on OTRO-EQUIPO' } : {}),
        ...(recovered ? { recovered: true } : {}),
        trust: trustOf(pkg),
      };
    },

    working(id: string): PackageContent {
      return session(id).working;
    },
    /** El contenido guardado de un paquete, abierto o no (el origen de «importar de otro paquete»). */
    savedContent(id: string): PackageContent {
      return find(id).saved;
    },
    /** Escribir en una sesión de solo lectura es 423. */
    writable(id: string): PackageContent {
      const edit = session(id);
      if (edit.readOnly) throw new ApiError(423, 'El paquete está abierto en solo lectura: lo tiene otro proceso.');
      return edit.working;
    },

    save(id: string, force = false): void {
      const edit = session(id);
      const pkg = find(id);
      if (edit.readOnly) throw new ApiError(423, 'El paquete está abierto en solo lectura: lo tiene otro proceso.');
      if (pkg.revision !== edit.baseRevision && !force) {
        throw new ApiError(409, 'El paquete ha cambiado en el disco desde que lo abriste.', [], { error: 'El paquete ha cambiado en el disco desde que lo abriste.', conflict: 'modified', savedAt: pkg.updatedAt });
      }
      pkg.saved = clone(edit.working);
      pkg.revision += 1;
      pkg.updatedAt = new Date().toISOString();
      edit.baseRevision = pkg.revision;
      edit.recovered = false;
    },

    /**
     * Guardado parcial (cada PUT/DELETE del workflow, la configuración, un schema o un prompt actualiza el zip solo con su
     * entrada): `copy` pasa de la copia de trabajo al zip únicamente lo que ese endpoint escribió; lo demás se queda como está.
     * 409 si el zip cambió por fuera (la escritura ya está en la copia de trabajo); sin cambio no escribe.
     */
    persist(id: string, copy: (saved: PackageContent, working: PackageContent) => void, force = false): void {
      const edit = session(id);
      const pkg = find(id);
      if (edit.readOnly) throw new ApiError(423, 'El paquete está abierto en solo lectura: lo tiene otro proceso.');
      if (pkg.revision !== edit.baseRevision && !force) {
        throw new ApiError(409, 'El paquete ha cambiado en el disco desde que lo abriste.', [], { error: 'El paquete ha cambiado en el disco desde que lo abriste.', conflict: 'modified', savedAt: pkg.updatedAt });
      }
      const next = clone(pkg.saved);
      copy(next, edit.working);
      if (signature(next) === signature(pkg.saved)) return;
      pkg.saved = next;
      pkg.revision += 1;
      pkg.updatedAt = new Date().toISOString();
      edit.baseRevision = pkg.revision;
    },

    saveAs(id: string, name: string): PackageSummaryDto {
      const edit = session(id);
      checkName(name);
      const copy = add(name, clone(edit.working), false);
      copy.edit = { ...edit, baseRevision: copy.revision, recovered: false };
      find(id).edit = undefined;
      return summaryOf(copy);
    },

    close(id: string, discard: boolean): void {
      const pkg = find(id);
      if (!pkg.edit) return;
      if (!discard && signature(pkg.edit.working) !== signature(pkg.saved)) throw new ApiError(409, 'El paquete tiene cambios sin guardar.');
      pkg.edit = undefined;
    },

    rename(id: string, name: string): void {
      const pkg = find(id);
      if (pkg.locked) throw new ApiError(423, 'El paquete está bloqueado por otro proceso.');
      if (pkg.name !== name) checkName(name);
      pkg.name = name;
    },

    remove(id: string): void {
      find(id);
      packages.delete(id);
    },

    exportPackage(id: string, secrets: SecretsMode): PackageExportDto {
      const pkg = find(id);
      if (secrets === 'strip') {
        // §5.6: cada clave pasa a `${WD_<SERVIDOR>_<CLAVE>}` y se lista lo que el destinatario debe definir.
        const { config, variables } = stripConfig(pkg.saved.config);
        return { blob: new Blob([JSON.stringify({ ...pkg.saved, config })], { type: 'application/zip' }), fileName: `${pkg.name}.zip`, requiredVariables: variables };
      }
      return { blob: new Blob([JSON.stringify(pkg.saved)], { type: 'application/zip' }), fileName: `${pkg.name}.zip`, requiredVariables: [] };
    },

    yaml: (id: string): string => emitYaml(session(id).working.document),

    /** Confía en lo mostrado. 409 `trust_stale` si la configuración cambió desde que se mostró (`hash`). */
    trust(id: string, hash?: string, document?: WorkflowDocumentDto): TrustDto {
      const pkg = find(id);
      if (hash !== undefined && hash !== trustOf(pkg, document).hash) {
        const message = 'La configuración del paquete ha cambiado: revisa lo nuevo y confirma de nuevo.';
        throw new ApiError(409, message, [], { error: message, code: 'trust_stale', trust: trustOf(pkg, document) });
      }
      pkg.untrusted = false;
      return trustOf(pkg, document);
    },

    /** Una copia con id duplicado recibe uno nuevo (por nombre: el id es ambiguo). */
    assignNewId(name: string): PackageSummaryDto {
      const pkg = [...packages.values()].find((p) => p.name === name) ?? notFound(name);
      packages.delete(pkg.id);
      pkg.id = mockPackageId(`${name}:${++created}`);
      packages.set(pkg.id, pkg);
      return summaryOf(pkg);
    },

    controls: {
      touchSaved: (id) => {
        find(id).revision += 1;
      },
      setUntrusted: (id, untrusted) => {
        find(id).untrusted = untrusted;
      },
      setDuplicateIds: (names) => {
        duplicates = new Set(names);
      },
    } satisfies MockPackageControls,
  };
}

export type MockPackages = ReturnType<typeof createMockPackages>;
