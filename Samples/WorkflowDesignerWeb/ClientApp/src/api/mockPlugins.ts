// Plugins simulados (architecture.md §25.9): carpetas y paquetes NuGet con pasos, tools, hooks y configuración; el flujo de confianza en
// dos pasos del backend (202 → 200, 409 si lo aprobado no es lo mostrado); el repositorio local de `.nupkg` (subir no instala nada) y el
// catálogo vivo. Determinista y sin red: los hashes se derivan del id, la versión y el tamaño.
import { ApiError } from './client';
import { nugetHashOf, nugetVersionOf } from './mockPackages';
import type {
  AddNupkgResultDto,
  CatalogDto,
  ExtensionEntryDto,
  InstallPluginRequest,
  JsonSchema,
  LoadReportDto,
  NupkgDependencyDto,
  NupkgPackageDto,
  NupkgRepositoryDto,
  PluginDto,
  PluginHookDto,
  PluginListDto,
  PluginMessageDto,
  PluginOrigin,
  PluginProblemDto,
  PluginScope,
  PluginScriptObjectDto,
  RemovePluginResult,
  SkippedStepDto,
  StepTypeDto,
  TrustDependencyDto,
  TrustRequestDto,
} from './types';

export interface MockPluginOptions {
  /** Sin orígenes remotos (`offline: true`): el mock lo cuenta, y una dependencia que no esté en el repositorio local no se resuelve. */
  offline?: boolean;
  /** Paquetes NuGet del feed ya instalados al arrancar (`Acme.Steps`, `Plain.Steps`, `Clash.Steps`). */
  installed?: string[];
  /** Estado de demostración (`?mock=1`): plugins de los dos orígenes en varios estados, un repositorio con dos `.nupkg` y una carpeta pendiente. */
  demo?: boolean;
}

/** Lo que aporta un plugin, sea de carpeta o de NuGet. */
interface PluginSpec {
  id: string;
  description?: string;
  dependencies: { id: string; version: string }[];
  assemblies: string[];
  steps: { tag: string; type: string; description: string }[];
  tools: string[];
  hooks: PluginHookDto[];
  responseTypes: string[];
  hasTemplates: boolean;
  configurationSchema?: JsonSchema;
  rootSections: string[];
  /** Tipos que el cargador deja fuera (`not-public`, `type-load-failed`…; las bases abstractas o genéricas no se informan). */
  skipped: SkippedStepDto[];
  warnings: PluginMessageDto[];
  notes: string[];
  /** El plugin choca con otro dueño de un tag, de un hook o de un tool: el cargador lo para entero. */
  collision?: string;
  /** Objetos de script que registra (`host.<name>.<method>(args)`, §18.7). */
  scriptObjects?: PluginScriptObjectDto[];
  /** Librerías JS de su carpeta `js/`, con las funciones que exportan. */
  scriptLibraries?: Record<string, string[]>;
}

const base = (id: string, extra: Partial<PluginSpec> = {}): PluginSpec => ({
  id,
  dependencies: [],
  assemblies: [`${id}.dll`],
  steps: [],
  tools: [],
  hooks: [],
  responseTypes: [],
  hasTemplates: false,
  rootSections: [],
  skipped: [],
  warnings: [],
  notes: [],
  ...extra,
});

/** Los paquetes del feed NuGet: cualquier otro id es `nuget-not-found`. */
const FEED: PluginSpec[] = [
  base('Acme.Steps', {
    description: 'Pasos de ejemplo de Acme: eco y mayúsculas.',
    dependencies: [{ id: 'Acme.Core', version: '1.0.0' }],
    assemblies: ['Acme.Steps.dll', 'Acme.Core.dll'],
    steps: [
      { tag: 'AcmeEcho', type: 'Acme.Steps.EchoStep', description: 'Devuelve el texto recibido tal cual.' },
      { tag: 'AcmeUpper', type: 'Acme.Steps.UpperStep', description: 'Pasa el texto a mayúsculas.' },
    ],
    tools: ['acme_lookup'],
    hooks: [{ name: 'Acme.Audit', kind: 'hook', description: 'Anota el paso en el registro de Acme.' }],
    responseTypes: ['AcmeReply'],
    skipped: [{ type: 'Acme.Steps.StepHelpers', reason: 'not-public', message: 'Acme.Steps.StepHelpers is not public.' }],
  }),
  base('Plain.Steps', {
    steps: [{ tag: 'Plain.Steps.PlainStep', type: 'Plain.Steps.PlainStep', description: 'Paso sin [StepTag]: su tag es el nombre completo de la clase.' }],
    skipped: [{ type: 'Plain.Steps.InternalStep', reason: 'not-public', message: 'Plain.Steps.InternalStep is not public.' }],
  }),
  base('Clash.Steps', {
    dependencies: [{ id: 'Clash.Common', version: '3.1.0' }],
    assemblies: ['Clash.Steps.dll', 'Clash.Common.dll'],
    steps: [{ tag: 'ClashOk', type: 'Clash.Steps.OkStep', description: 'Un paso que no choca.' }],
    collision: "Step tag 'ScriptStep' of plugin 'Clash.Steps' 1.0.0 (nuget) is already registered by the host (AITaskAgent.Extensions.Script).",
  }),
];

const NUGET_KEY = (id: string) => id.toLowerCase();
const feedOf = (id: string) => FEED.find((p) => p.id.toLowerCase() === id.toLowerCase());

const SECRET_SCHEMA: JsonSchema = {
  type: 'object',
  properties: {
    CodebaseAnalysis: {
      type: 'object',
      properties: {
        Neo4jUrl: { type: 'string', default: 'bolt://localhost:7687', description: 'Dirección del grafo.' },
        Neo4jPassword: { type: 'string', 'x-secret': true, default: 'neo4j-demo', description: 'Contraseña del grafo.' },
        MaxFiles: { type: 'integer', default: 5000 },
      },
    },
    DotNetEnricher: { type: 'object', properties: { CliPath: { type: 'string', description: 'Ruta del CLI; por defecto, junto a la carpeta del plugin.' } } },
  },
};

/** Carpetas que el backend encontraría en sus raíces: se descubren con «Buscar de nuevo» (o ya están en el estado de demostración). */
interface FolderCandidate {
  folder: string;
  scope: PluginScope;
  version: string;
  spec: PluginSpec;
}

/** Los prompts (plantillas) que trae cada plugin con `hasTemplates`, por nombre sin extensión; el simulador solo los lee, como el servidor. */
const MOCK_PLUGIN_PROMPTS: Record<string, Record<string, string>> = {
  CodebaseAnalysis: {
    _common_rules: 'Responde siempre en español.\nCita cada afirmación con fichero:línea.\n',
    report_errores_system: 'Eres un auditor de código. Busca errores reales, no estilo.\n\n@[_common_rules.md]\n',
    report_errores_prompt: 'Analiza el repositorio {{ repo_name }} y lista los errores con su evidencia.\n\n@[_common_rules.md]\n',
  },
};

export const MOCK_PLUGIN_ROOT = 'C:\\mock\\workspace\\plugins';
const MOCK_REPOSITORY = 'C:\\mock\\data\\nuget-repo';
const MOCK_SOURCE = 'C:\\nuget\\feed';
const MOCK_ASKED = () => new Date(2026, 9, 21, 10, 0).toISOString();

const CANDIDATES: FolderCandidate[] = [
  {
    folder: `${MOCK_PLUGIN_ROOT}\\ExamplePlugin`,
    scope: 'workspace',
    version: '1.0.0',
    spec: base('ExamplePlugin', {
      description: 'Plugin de ejemplo: un paso que pasa a mayúsculas.',
      assemblies: ['ExamplePlugin.dll'],
      steps: [{ tag: 'ExampleUppercase', type: 'ExamplePlugin.UppercaseStep', description: 'Pasa el texto a mayúsculas y le añade un sufijo.' }],
      tools: ['example_clock'],
      hooks: [{ name: 'Example.Stamp', kind: 'hook', description: 'Marca el resultado con la hora.' }],
      responseTypes: ['ExampleReply'],
      configurationSchema: { type: 'object', properties: { Example: { type: 'object', properties: { Suffix: { type: 'string', default: '!' }, ApiKey: { type: 'string', 'x-secret': true } } } } },
      rootSections: [],
    }),
  },
  {
    folder: `${MOCK_PLUGIN_ROOT}\\Broken.Tools`,
    scope: 'workspace',
    version: '0.3.0',
    spec: base('Broken.Tools', {
      steps: [{ tag: 'GroupStep', type: 'Broken.Tools.GroupStep', description: '' }],
      collision: "Step tag 'GroupStep' of plugin 'Broken.Tools' 0.3.0 (folder) is already registered by the host (AITaskAgent.Core).",
    }),
  },
];

const DEMO_FOLDER: FolderCandidate = {
  folder: 'C:\\mock\\workspace\\plugins\\CodebaseAnalysis',
  scope: 'workspace',
  version: '1.0.0',
  spec: base('CodebaseAnalysis', {
    description: 'Análisis de repositorios: grafo, clasificación y auditorías.',
    assemblies: ['CodebaseAnalysis.Designer.dll'],
    steps: [
      { tag: 'AnalyzeRepo', type: 'CodebaseAnalysis.Designer.Steps.AnalyzeRepoStep', description: 'Analiza un repositorio y deja el grafo listo.' },
      { tag: 'ClassifyFiles', type: 'CodebaseAnalysis.Designer.Steps.ClassifyFilesStep', description: 'Clasifica los ficheros por capa.' },
      { tag: 'AuditSecurity', type: 'CodebaseAnalysis.Designer.Steps.AuditSecurityStep', description: 'Audita la seguridad con las tools del grafo.' },
    ],
    tools: ['analysis_graph', 'read_code_item', 'search_symbols'],
    hooks: [
      { name: 'CodebaseAnalysis.AuditorToolLimit', kind: 'hook', description: 'Pide una respuesta final al agotar las tools.' },
      { name: 'CodebaseAnalysis.NoDuplicateFindings', kind: 'validator', description: 'Rechaza hallazgos repetidos.' },
      { name: 'CodebaseAnalysis.FindingsShape', kind: 'resultValidator' },
    ],
    responseTypes: ['Finding', 'AnalysisSummary'],
    hasTemplates: true,
    configurationSchema: SECRET_SCHEMA,
    rootSections: ['CodebaseAnalysis', 'JavaAnalyzer', 'DotNetEnricher'],
    warnings: [{ code: 'legacy-manifest', message: 'extension.json was read as plugin.json; rename it.' }],
    notes: ['Ensamblados propios: CodebaseAnalysis.Designer.dll'],
    scriptObjects: [
      { name: 'analysis', type: 'CodebaseAnalysis.Designer.Scripting.AnalysisScriptObject', methods: ['fileCount', 'ping'], description: 'Consulta el grafo del análisis desde un script.' },
    ],
    scriptLibraries: { findings: ['hasEvidence', 'noDuplicates'] },
  }),
};

/** Un hash con la forma del real (`sha512-` + 86 de base64 + `==`), estable por id y versión. */
export function pluginHash(id: string, version: string): string {
  const seed = nugetHashOf(id, version).slice('sha512-'.length).replace(/[^A-Za-z0-9]/g, 'A');
  return `sha512-${seed.repeat(Math.ceil(86 / seed.length)).slice(0, 86)}==`;
}

const closureOf = (id: string, version: string): string => {
  const seed = nugetHashOf(`closure:${id}`, version).slice('sha512-'.length).replace(/[^A-Za-z0-9]/g, 'a').toLowerCase();
  return `sha256-${seed.repeat(Math.ceil(64 / seed.length)).replace(/[^0-9a-f]/g, 'e').slice(0, 64)}`;
};

/** Las reglas del servidor para id y versión (`NugetRequirement.Problem`), con sus mismos textos. */
export function pluginRequestProblems(id: string, version: string): string[] {
  const problems: string[] = [];
  if (!/^[A-Za-z0-9][A-Za-z0-9_.-]{0,127}$/.test(id)) problems.push(`'${id}' is not a valid NuGet id (letters, digits, '.', '_' and '-', starting with a letter or digit).`);
  if (version.length === 0) problems.push('A version is required (an exact version or a range, never floating).');
  else if (problems.length === 0 && version.includes('*')) problems.push(`Package '${id}': floating versions ('${version}') are not allowed; write an exact version or a range.`);
  return problems;
}

const report = (id: string, version: string, origin: PluginOrigin, extra: Partial<LoadReportDto> = {}): LoadReportDto => ({
  id,
  version,
  origin,
  approved: false,
  recorded: false,
  registered: [],
  skipped: [],
  problems: [],
  notes: [],
  restartRequired: false,
  ...extra,
});

/** `id.version.nupkg` → id y versión; otro nombre no es un paquete. */
const NUPKG_NAME = /^(.+?)\.(\d+\.\d+\.\d+(?:\.\d+)?(?:-[0-9A-Za-z.-]+)?)\.nupkg$/i;

export function createMockPlugins(options: MockPluginOptions = {}) {
  const plugins: PluginDto[] = [];
  /** Lo cargado en este proceso (sigue ahí aunque se quite el plugin, hasta reiniciar): alimenta el catálogo. */
  const loaded = new Map<string, { dto: PluginDto; version: string }>();
  const problems: PluginProblemDto[] = [];
  /** Peticiones mostradas y aún sin aprobar (clave `nuget:id@version` o `folder:<ruta>`). */
  const shown = new Map<string, TrustRequestDto>();
  const discovered = new Set<string>();
  const repo: NupkgPackageDto[] = [];
  let restartRequired = false;
  const keyOf = (origin: PluginOrigin, id: string, version: string, folder?: string | null) => (origin === 'folder' ? `folder:${folder}` : `nuget:${NUGET_KEY(id)}@${version}`);

  const dtoOf = (spec: PluginSpec, extra: Pick<PluginDto, 'version' | 'origin' | 'state'> & Partial<PluginDto>): PluginDto => ({
    id: spec.id,
    scope: null,
    folder: null,
    sha512: null,
    installedAtUtc: null,
    description: spec.description ?? null,
    error: null,
    loadedVersion: null,
    steps: spec.steps.map(({ tag, type }) => ({ tag, type })),
    tools: [],
    hooks: [],
    responseTypes: [],
    hasTemplates: false,
    configurationSchema: null,
    rootSections: spec.rootSections,
    warnings: spec.warnings,
    notes: spec.notes,
    // Sin cargar solo se conoce la clase (por metadatos): nada del plugin se ha ejecutado, así que no declara nada todavía.
    extension: { type: extensionType(spec), declared: [], registered: [], missing: [], extra: [] },
    ...extra,
  });

  /** La clase `IExtension` simulada de un plugin. */
  const extensionType = (spec: PluginSpec) => `${spec.id}.${spec.id.replace(/[^A-Za-z0-9]/g, '')}Extension`;

  /** Lo que `Info()` declararía y `Register` registraría para esta especificación (en la simulación coinciden). */
  const entriesOf = (spec: PluginSpec): ExtensionEntryDto[] => [
    ...spec.steps.map((s): ExtensionEntryDto => ({ kind: 'step', name: s.tag, type: s.type })),
    ...spec.tools.map((t): ExtensionEntryDto => ({ kind: 'tool', name: t, type: `${spec.id}.Tools.${t}` })),
    ...spec.hooks.map((h): ExtensionEntryDto => ({ kind: h.kind, name: h.name, description: h.description ?? null })),
    ...spec.responseTypes.map((name): ExtensionEntryDto => ({ kind: 'responseType', name })),
    ...(spec.hasTemplates ? [{ kind: 'templateSource', name: '', type: `${spec.id}.Templates` }] : []),
    ...spec.rootSections.map((name): ExtensionEntryDto => ({ kind: 'rootSection', name })),
  ];

  /** Lo que solo existe con el plugin cargado. */
  const loadedParts = (spec: PluginSpec): Partial<PluginDto> => ({
    tools: spec.tools,
    hooks: spec.hooks,
    responseTypes: spec.responseTypes,
    hasTemplates: spec.hasTemplates,
    configurationSchema: spec.configurationSchema ?? null,
    extension: { type: extensionType(spec), declared: entriesOf(spec), registered: entriesOf(spec), missing: [], extra: [] },
    // Solo los plugins que aportan JavaScript los llevan (como un servidor antiguo, los demás no los mandan).
    ...(spec.scriptObjects || spec.scriptLibraries
      ? { scriptObjects: structuredClone(spec.scriptObjects ?? []), scriptLibraries: Object.keys(spec.scriptLibraries ?? {}).sort((a, b) => a.localeCompare(b)) }
      : {}),
  });

  /** El hash de un paquete de NuGet: el del `.nupkg` del repositorio local cuando lo tiene (lo que se instala es ese archivo), si no el del feed simulado. */
  const nugetSha = (id: string, version: string) =>
    repo.find((p) => p.id.toLowerCase() === id.toLowerCase() && p.version === version)?.sha512 ?? pluginHash(id, version);

  const requestOf = (spec: PluginSpec, origin: PluginOrigin, version: string, folder?: string): TrustRequestDto => ({
    id: spec.id,
    version,
    sha512: origin === 'folder' ? pluginHash(`tree:${folder}`, version) : nugetSha(spec.id, version),
    closure: closureOf(spec.id, version),
    dependencies: spec.dependencies.map((d): TrustDependencyDto => ({ ...d, sha512: pluginHash(d.id, d.version) })),
    assemblies: spec.assemblies,
    kind: plugins.some((p) => p.id.toLowerCase() === spec.id.toLowerCase() && p.state !== 'pending-trust' && p.state !== 'error') ? 'update' : 'install',
    askedAtUtc: MOCK_ASKED(),
    origin,
    folder: folder ?? null,
    contributions: {
      assemblies: spec.assemblies.slice(0, 1),
      steps: spec.steps.map((s) => ({ tag: s.tag, type: s.type, tagged: s.tag !== s.type })),
      tools: spec.tools.map((t) => ({ type: `${spec.id}.Tools.${t}` })),
      toolSources: [],
      hooks: spec.hooks.map((h) => ({ name: h.name, kind: h.kind === 'hook' ? 'Hook' : h.kind === 'validator' ? 'StepValidator' : 'ResultValidator', description: h.description ?? null })),
      responseTypes: spec.responseTypes.map((name) => ({ name })),
      templateSources: spec.hasTemplates ? [{ type: `${spec.id}.Templates` }] : [],
      configuration: spec.configurationSchema ? { type: `${spec.id}.Configuration` } : null,
      extensions: [extensionType(spec)],
      extension: { type: extensionType(spec) },
    },
  });

  const at = () => new Date(2026, 9, 21, 10, 5).toISOString();

  /** Carga un plugin de NuGet: nuevo, otra versión (reinicio) o el mismo. */
  function registerNuget(spec: PluginSpec, version: string): LoadReportDto {
    const existing = plugins.find((p) => p.id.toLowerCase() === spec.id.toLowerCase());
    const registered = spec.steps.map(({ tag, type }) => ({ tag, type }));
    if (existing && existing.version !== version) {
      // Otra versión ya cargada en este proceso: se anota para el próximo arranque.
      existing.loadedVersion = existing.loadedVersion ?? existing.version;
      existing.version = version;
      existing.sha512 = nugetSha(spec.id, version);
      existing.installedAtUtc = at();
      existing.state = 'restart-required';
      restartRequired = true;
      return report(spec.id, version, 'nuget', { approved: true, recorded: true, restartRequired: true, notes: [`Otra versión (${existing.loadedVersion}) está cargada: la ${version} se carga al reiniciar.`] });
    }
    if (existing) return report(spec.id, version, 'nuget', { approved: true, recorded: true, notes: ['Ya estaba instalado: no se registra nada nuevo.'] });
    const dto = dtoOf(spec, { version, origin: 'nuget', state: 'loaded', sha512: nugetSha(spec.id, version), installedAtUtc: at(), ...loadedParts(spec) });
    plugins.push(dto);
    loaded.set(NUGET_KEY(spec.id), { dto, version });
    return report(spec.id, version, 'nuget', { approved: true, recorded: true, registered, skipped: spec.skipped, notes: spec.notes });
  }

  /** Carga una carpeta aprobada. */
  function registerFolder(c: FolderCandidate): LoadReportDto {
    const existing = plugins.find((p) => p.folder === c.folder);
    const dto = dtoOf(c.spec, { version: c.version, origin: 'folder', state: 'loaded', scope: c.scope, folder: c.folder, sha512: pluginHash(`tree:${c.folder}`, c.version), installedAtUtc: at(), ...loadedParts(c.spec) });
    if (existing) plugins.splice(plugins.indexOf(existing), 1, dto);
    else plugins.push(dto);
    loaded.set(NUGET_KEY(c.spec.id), { dto, version: c.version });
    return report(c.spec.id, c.version, 'folder', {
      folder: c.folder,
      approved: true,
      recorded: true,
      registered: c.spec.steps.map(({ tag, type }) => ({ tag, type })),
      skipped: c.spec.skipped,
      notes: c.spec.notes,
    });
  }

  /** Una carpeta hallada por el escaneo: nada se carga; espera confianza (o falla si choca). */
  function discover(c: FolderCandidate) {
    if (discovered.has(c.folder)) return;
    discovered.add(c.folder);
    if (c.spec.collision) {
      const error = { code: 'collision', message: c.spec.collision };
      plugins.push(dtoOf(c.spec, { version: c.version, origin: 'folder', state: 'error', scope: c.scope, folder: c.folder, error }));
      problems.push({ id: c.spec.id, version: c.version, code: error.code, message: error.message, folder: c.folder });
      return;
    }
    plugins.push(dtoOf(c.spec, { version: c.version, origin: 'folder', state: 'pending-trust', scope: c.scope, folder: c.folder, sha512: pluginHash(`tree:${c.folder}`, c.version), error: { code: 'not-approved', message: `Plugin '${c.spec.id}' needs your approval before it loads.` } }));
    shown.set(keyOf('folder', c.spec.id, c.version, c.folder), requestOf(c.spec, 'folder', c.version, c.folder));
  }

  const syntheticSpec = (id: string): PluginSpec =>
    base(id, { steps: [{ tag: `${id}.Step`, type: `${id}.Step`, description: 'Paso del paquete subido.' }] });

  const repoHas = (id: string) => repo.some((p) => p.id.toLowerCase() === id.toLowerCase());
  const dependenciesOf = (id: string): NupkgDependencyDto[] =>
    (feedOf(id)?.dependencies ?? []).map((d) => ({ id: d.id, range: `[${d.version}, )`, availableIn: repoHas(d.id) ? 'local-repository' : null }));

  function addToRepo(id: string, version: string, size: number): NupkgPackageDto {
    const pkg: NupkgPackageDto = { id, version, sha512: pluginHash(`nupkg:${id}:${size}`, version), size, dependencies: [] };
    repo.push(pkg);
    for (const p of repo) p.dependencies = dependenciesOf(p.id);
    return pkg;
  }

  // Estado inicial
  for (const id of options.installed ?? []) {
    const spec = feedOf(id);
    if (spec) registerNuget(spec, '1.0.0');
  }
  if (options.demo) {
    registerFolder(DEMO_FOLDER);
    discovered.add(DEMO_FOLDER.folder);
    const acme = feedOf('Acme.Steps')!;
    registerNuget(acme, '1.2.0');
    const plain = feedOf('Plain.Steps')!;
    registerNuget(plain, '1.0.0');
    registerNuget(plain, '1.1.0');
    for (const c of CANDIDATES) discover(c);
    addToRepo('Acme.Steps', '1.2.0', 18_432);
    addToRepo('Acme.Core', '1.0.0', 9_216);
  }

  function notFound(id: string, version: string, what = id): ApiError {
    const message = `Package '${what}' ${version} was not found in the configured NuGet sources.`;
    return new ApiError(422, message, [], { error: message, code: 'plugin_install_failed', report: report(id, version, 'nuget', { problems: [{ code: 'nuget-not-found', message }] }) });
  }

  function approval(body: InstallPluginRequest, key: string, current: TrustRequestDto): { stale: boolean } {
    const prior = shown.get(key);
    const matches = prior && prior.sha512 === body.approvedSha512 && (!body.approvedClosure || body.approvedClosure === prior.closure);
    if (!matches) {
      shown.set(key, current);
      return { stale: true };
    }
    shown.delete(key);
    return { stale: false };
  }

  const STALE = 'The plugin to approve is not the one you reviewed (or the review expired): review it again.';

  type InstallOutcome = { status: 200 | 202 | 409; body: Record<string, unknown> };

  function installFolder(body: InstallPluginRequest): InstallOutcome {
    const c = [...CANDIDATES, DEMO_FOLDER].find((x) => x.folder === body.folder);
    if (!c || !discovered.has(c.folder)) {
      const message = `The folder '${body.folder}' is not a plugin folder the backend knows (search the folders again).`;
      throw new ApiError(422, message, [], { error: message, code: 'plugin_install_failed', report: report(body.id ?? '', '', 'folder', { folder: body.folder, problems: [{ code: 'invalid-plugin', message }] }) });
    }
    const key = keyOf('folder', c.spec.id, c.version, c.folder);
    const current = requestOf(c.spec, 'folder', c.version, c.folder);
    if (body.approvedSha512) {
      if (approval(body, key, current).stale) {
        return { status: 409, body: { error: STALE, code: 'trust_stale', pending: current, report: report(c.spec.id, c.version, 'folder', { folder: c.folder, problems: [{ code: 'not-approved', message: STALE }] }) } };
      }
      const done = registerFolder(c);
      return { status: 200, body: { installed: true, restartRequired: done.restartRequired, report: done } };
    }
    shown.set(key, current);
    const message = `Plugin '${c.spec.id}' needs your approval before it loads.`;
    return { status: 202, body: { installed: false, restartRequired: false, report: report(c.spec.id, c.version, 'folder', { folder: c.folder, problems: [{ code: 'not-approved', message }] }), pending: current } };
  }

  function installNuget(body: InstallPluginRequest): InstallOutcome {
    const id = (body.id ?? '').trim();
    const requested = (body.version ?? '').trim();
    const invalid = pluginRequestProblems(id, requested);
    if (invalid.length > 0) throw new ApiError(400, invalid.join(' '), [], { error: invalid.join(' '), code: 'invalid_plugin', problems: invalid });
    const version = nugetVersionOf(requested);
    const spec = feedOf(id) ?? (repoHas(id) ? syntheticSpec(repo.find((p) => p.id.toLowerCase() === id.toLowerCase())!.id) : undefined);
    if (!spec) throw notFound(id, version);
    for (const d of spec.dependencies) if (options.offline && !repoHas(d.id)) throw notFound(spec.id, version, d.id);
    const existing = plugins.find((p) => p.id.toLowerCase() === spec.id.toLowerCase());
    if (existing?.version === version && existing.state !== 'error') return { status: 200, body: { installed: true, restartRequired: false, report: registerNuget(spec, version) } };

    const key = keyOf('nuget', spec.id, version);
    const current = requestOf(spec, 'nuget', version);
    if (spec.collision) throw new ApiError(422, spec.collision, [], { error: spec.collision, code: 'plugin_install_failed', report: report(spec.id, version, 'nuget', { problems: [{ code: 'collision', message: spec.collision }] }) });
    if (body.approvedSha512) {
      if (approval(body, key, current).stale) {
        return { status: 409, body: { error: STALE, code: 'trust_stale', pending: current, report: report(spec.id, version, 'nuget', { problems: [{ code: 'not-approved', message: STALE }] }) } };
      }
      const done = registerNuget(spec, version);
      return { status: 200, body: { installed: true, restartRequired: done.restartRequired, report: done } };
    }
    shown.set(key, current);
    const message = `Plugin '${spec.id}' ${version} needs your approval before it loads.`;
    return { status: 202, body: { installed: false, restartRequired: false, report: report(spec.id, version, 'nuget', { problems: [{ code: 'not-approved', message }] }), pending: current } };
  }

  return {
    list(): PluginListDto {
      return {
        plugins: plugins.map((p) => ({ ...p })),
        problems: [...problems],
        pending: [...shown.values()],
        roots: [
          { path: MOCK_PLUGIN_ROOT, origin: 'workspace', exists: discovered.size > 0 || options.demo === true },
          { path: MOCK_PLUGIN_ROOT.replace(/plugins$/, 'extensions'), origin: 'workspace', exists: false, legacy: true },
          { path: 'C:\\Program Files\\WorkflowDesigner\\plugins', origin: 'install', exists: false },
        ],
        installDirectory: 'C:\\mock\\data\\plugins',
        cacheDirectory: 'C:\\mock\\data\\nuget',
        repositoryDirectory: MOCK_REPOSITORY,
        sources: options.offline ? [MOCK_REPOSITORY] : [MOCK_REPOSITORY, MOCK_SOURCE],
        offline: options.offline === true,
        restartRequired,
      };
    },

    /** Resultado según el contrato: `status` es el HTTP que daría el servidor; los errores 400 y 422 son `ApiError`. */
    install(body: InstallPluginRequest): InstallOutcome {
      return body.origin === 'folder' || body.folder ? installFolder(body) : installNuget(body);
    },

    remove(id: string): RemovePluginResult {
      const index = plugins.findIndex((p) => p.id.toLowerCase() === id.toLowerCase() && p.error?.code !== 'removed');
      if (index < 0) throw new ApiError(404, `Plugin '${id}' is not installed.`, [], { error: `Plugin '${id}' is not installed.`, code: 'plugin_not_found' });
      const gone = plugins[index]!;
      for (const [k, p] of shown) if (p.id.toLowerCase() === id.toLowerCase()) shown.delete(k);
      const wasLoaded = gone.state === 'loaded' || gone.state === 'restart-required';
      if (wasLoaded) {
        // Como el servidor: un plugin cargado no se descarga hasta reiniciar, así que sigue en la lista, quitado del registro y con aviso.
        plugins[index] = { ...gone, state: 'restart-required', installedAtUtc: null, error: { code: 'removed', message: 'Se quitó; desaparecerá al reiniciar.' } };
        restartRequired = true;
      } else {
        plugins.splice(index, 1);
      }
      return {
        id: gone.id,
        removed: true,
        restartRequired: wasLoaded,
        message: `Plugin '${gone.id}' ${gone.version} is removed; its steps stay registered until the application restarts.`,
      };
    },

    /** Busca de nuevo en las carpetas: lo que no estaba registrado queda pendiente de confianza (o con error). */
    rescan(): void {
      for (const c of CANDIDATES) discover(c);
    },

    repository(): NupkgRepositoryDto {
      return { directory: MOCK_REPOSITORY, packages: repo.map((p) => ({ ...p, dependencies: p.dependencies.map((d) => ({ ...d })) })), problems: [] };
    },

    /** Lo que leería el servidor del nuspec: aquí, del nombre `id.version.nupkg` y el tamaño. */
    addFile(file: Blob): AddNupkgResultDto {
      const name = (file as File).name ?? '';
      const match = NUPKG_NAME.exec(name);
      if (!match || file.size === 0) {
        const message = `'${name || 'the upload'}' is not a valid .nupkg (a zip with one .nuspec at its root).`;
        throw new ApiError(400, message, [], { error: message, code: 'invalid_nupkg' });
      }
      const id = match[1]!;
      const version = nugetVersionOf(match[2]!);
      const prior = repo.find((p) => p.id.toLowerCase() === id.toLowerCase() && p.version === version);
      if (prior && prior.size !== file.size) {
        const message = `The repository already has ${id} ${version} with other content; replacing a version is not supported.`;
        throw new ApiError(409, message, [], { error: message, code: 'package_conflict' });
      }
      const pkg = prior ?? addToRepo(id, version, file.size);
      return { id: pkg.id, version: pkg.version, sha512: pkg.sha512, size: pkg.size, alreadyPresent: prior !== undefined, dependencies: dependenciesOf(pkg.id) };
    },

    removeFromRepository(id: string, version: string): void {
      const index = repo.findIndex((p) => p.id.toLowerCase() === id.toLowerCase() && p.version === version);
      if (index < 0) throw new ApiError(404, `The repository has no ${id} ${version}.`, [], { error: `The repository has no ${id} ${version}.`, code: 'package_not_found' });
      repo.splice(index, 1);
      for (const p of repo) p.dependencies = dependenciesOf(p.id);
    },

    /** Los prompts de un plugin cargado (solo lectura, `GET /plugins/{id}/prompts`). */
    prompts(id: string): string[] {
      const entry = loaded.get(NUGET_KEY(id));
      if (!entry) throw new ApiError(404, `Plugin '${id}' is not loaded.`, [], { error: `Plugin '${id}' is not loaded.`, code: 'plugin_not_found' });
      return entry.dto.hasTemplates ? Object.keys(MOCK_PLUGIN_PROMPTS[entry.dto.id] ?? {}).sort((a, b) => a.localeCompare(b)) : [];
    },

    prompt(id: string, name: string): { text: string } {
      const text = this.prompts(id).includes(name) ? MOCK_PLUGIN_PROMPTS[loaded.get(NUGET_KEY(id))!.dto.id]![name] : undefined;
      if (text === undefined) throw new ApiError(404, `Prompt '${name}' does not exist in plugin '${id}'.`, [], { error: `Prompt '${name}' does not exist in plugin '${id}'.`, code: 'not_found' });
      return { text };
    },

    /** El JavaScript de lo cargado: métodos de objetos de script (`host.<objeto>.<método>`) y funciones de sus librerías JS (`js:<lib>.<fn>`). */
    scripts(): { methods: { name: string; object: string; description: string | null }[]; functions: { library: string; function: string; plugin: string }[] } {
      const specs = [...FEED, ...CANDIDATES.map((c) => c.spec), DEMO_FOLDER.spec];
      const methods: { name: string; object: string; description: string | null }[] = [];
      const functions: { library: string; function: string; plugin: string }[] = [];
      for (const { dto } of loaded.values()) {
        const spec = specs.find((s) => s.id === dto.id);
        for (const o of spec?.scriptObjects ?? []) for (const m of o.methods) methods.push({ name: `${o.name}.${m}`, object: o.name, description: o.description ?? null });
        for (const [library, names] of Object.entries(spec?.scriptLibraries ?? {})) for (const f of names) functions.push({ library, function: f, plugin: dto.id });
      }
      return { methods, functions };
    },

    /** El catálogo base con los pasos de lo cargado (lo quitado se queda hasta reiniciar, como en el servidor) y los plugins cargados. */
    catalog(base: CatalogDto): CatalogDto {
      const extra: StepTypeDto[] = [];
      const known = new Set(base.steps.map((s) => s.tag));
      for (const { dto, version } of loaded.values()) {
        for (const step of dto.steps) {
          if (known.has(step.tag)) continue;
          const description = [...FEED.map((f) => f.steps), ...CANDIDATES.map((c) => c.spec.steps), DEMO_FOLDER.spec.steps].flat().find((s) => s.tag === step.tag)?.description;
          extra.push({
            tag: step.tag,
            description: description ?? '',
            category: 'other',
            parameters: { type: 'object', properties: { text: { type: 'string', description: 'Texto de entrada.' } }, additionalProperties: false },
            containers: [],
            structural: ['dependsOn'],
            plugin: { id: dto.id, version, origin: dto.origin },
          });
        }
      }
      const pluginProblems = problems.filter((p) => p.code !== 'not-approved');
      return {
        ...base,
        steps: extra.length === 0 ? base.steps : [...base.steps, ...extra],
        plugins: [...loaded.values()].map(({ dto }) => ({ ...dto })),
        ...(pluginProblems.length > 0 ? { pluginProblems } : {}),
      };
    },
  };
}

export type MockPlugins = ReturnType<typeof createMockPlugins>;
