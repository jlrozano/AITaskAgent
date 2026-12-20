// ÚNICO módulo que conoce los nombres de las claves de environment.json y su estilo (PascalCase como la sección
// `AITaskAgent:LlmProviders`, supuesto del agente de cimientos; si el backend confirma camelCase basta cambiar
// KEY_STYLE). La lectura es tolerante a mayúsculas; la escritura usa siempre el estilo pedido (KEY_STYLE).
import type { EnvironmentDto, JsonValue } from '../../../api/types';
import type {
  EnvModel,
  FallbackRow,
  FileToolsModel,
  InferenceModel,
  McpServerModel,
  ModelRow,
  OptionRow,
  ProviderModel,
  ProfileDefaultsModel,
  ProfileModel,
  SecretRow,
  StorageModel,
  StoreModel,
  TimeoutsModel,
} from './types';

export type KeyStyle = 'Pascal' | 'camel';
export const KEY_STYLE: KeyStyle = 'Pascal';

/** Claves lógicas (en Pascal); `wireKey` las adapta al estilo. */
const K = {
  providers: 'Providers',
  profiles: 'Profiles',
  defaultProfile: 'DefaultProfile',
  fallbackProviders: 'FallbackProviders',
  profileDefaults: 'ProfileDefaults',
  serviceType: 'ServiceType',
  baseUrl: 'BaseUrl',
  apiVersion: 'ApiVersion',
  apiKey: 'ApiKey',
  inference: 'Inference',
  models: 'Models',
  name: 'Name',
  inputPrice: 'InputPricePerMillion',
  outputPrice: 'OutputPricePerMillion',
  cachedInputPrice: 'CachedInputPricePerMillion',
  provider: 'Provider',
  model: 'Model',
  fallbacks: 'Fallbacks',
  temperature: 'Temperature',
  topP: 'TopP',
  maxTokens: 'MaxTokens',
  useStreaming: 'UseStreaming',
  jsonSupport: 'JsonSupport',
  stop: 'Stop',
  requestTimeoutSeconds: 'RequestTimeoutSeconds',
  options: 'Options',
  storage: 'Storage',
  context: 'Context',
  conversation: 'Conversation',
  type: 'Type',
  directory: 'Directory',
  fileTools: 'FileTools',
  enabled: 'Enabled',
  rootDirectory: 'RootDirectory',
  additionalDirectories: 'AdditionalAllowedDirectories',
  mcp: 'Mcp',
  transport: 'TransportType',
  command: 'Command',
  arguments: 'Arguments',
  workingDirectory: 'WorkingDirectory',
  environmentVariables: 'EnvironmentVariables',
  url: 'Url',
  headers: 'Headers',
  timeoutSeconds: 'TimeoutSeconds',
  streamingInactivityTimeoutSeconds: 'StreamingInactivityTimeoutSeconds',
  timeouts: 'Timeouts',
  defaultWorkflowTimeout: 'DefaultWorkflowTimeout',
  defaultStepTimeout: 'DefaultStepTimeout',
  defaultToolTimeout: 'DefaultToolTimeout',
  steps: 'Steps',
} as const;

/**
 * Nombres de antes de 0.1 que se leen como alias de las claves nuevas (el backend ya devuelve el entorno migrado; esto cubre un
 * fichero o una respuesta antiguos). Si están las dos, gana la nueva y la antigua se descarta. Al escribir van siempre las nuevas.
 */
const LEGACY_KEYS: Record<string, string> = {
  [K.profiles]: 'Roles',
  [K.defaultProfile]: 'DefaultRole',
  [K.profileDefaults]: 'RoleDefaults',
};

export function wireKey(logical: string, style: KeyStyle = KEY_STYLE): string {
  return style === 'Pascal' ? logical : logical.charAt(0).toLowerCase() + logical.slice(1);
}

type Obj = { [k: string]: JsonValue };
const isObj = (v: unknown): v is Obj => typeof v === 'object' && v !== null && !Array.isArray(v);

/** Lee claves sin distinguir mayúsculas y recuerda cuáles ha consumido para devolver el resto como `extra`. */
class Reader {
  private readonly used = new Set<string>();
  constructor(private readonly source: Obj) {}
  get(logical: string): JsonValue | undefined {
    const legacy = LEGACY_KEYS[logical];
    if (legacy !== undefined) {
      // Las dos se marcan como leídas: la antigua no vuelve como `extra` (se escribiría junto a la nueva).
      const current = this.find(logical);
      const old = this.find(legacy);
      return current !== undefined ? current : old;
    }
    return this.find(logical);
  }
  private find(logical: string): JsonValue | undefined {
    const wanted = logical.toLowerCase();
    for (const key of Object.keys(this.source)) {
      if (key.toLowerCase() === wanted) {
        this.used.add(key);
        return this.source[key];
      }
    }
    return undefined;
  }
  str(logical: string): string {
    const v = this.get(logical);
    return typeof v === 'string' ? v : '';
  }
  num(logical: string): number | undefined {
    const v = this.get(logical);
    return typeof v === 'number' ? v : undefined;
  }
  bool(logical: string): boolean | undefined {
    const v = this.get(logical);
    return typeof v === 'boolean' ? v : undefined;
  }
  object(logical: string): Obj | undefined {
    const v = this.get(logical);
    return isObj(v) ? v : undefined;
  }
  list(logical: string): JsonValue[] {
    const v = this.get(logical);
    return Array.isArray(v) ? v : [];
  }
  extra(): Record<string, JsonValue> {
    const rest: Record<string, JsonValue> = {};
    for (const [k, v] of Object.entries(this.source)) if (!this.used.has(k)) rest[k] = v;
    return rest;
  }
}

let uidCounter = 0;
export const newUid = (prefix: string): string => `${prefix}-${++uidCounter}`;

export const emptyInference = (): InferenceModel => ({ stop: [], options: [], extra: {} });

// ---------------------------------------------------------------------------------------------------------------
// Opciones (objeto libre) ↔ filas de texto
// ---------------------------------------------------------------------------------------------------------------

export function optionTextToValue(text: string): JsonValue {
  try {
    return JSON.parse(text) as JsonValue;
  } catch {
    return text;
  }
}

/** Un texto que se leería como número, booleano, etc. se guarda entre comillas para que vuelva a ser una cadena. */
export function optionValueToText(value: JsonValue): string {
  if (typeof value !== 'string') return JSON.stringify(value);
  return typeof optionTextToValue(value) === 'string' && !/^\s*"/.test(value) ? value : JSON.stringify(value);
}

/** Contrato con el servidor: GET devuelve esto si hay una clave guardada; PUT con esto significa «sin cambios». */
export const API_KEY_SENTINEL = '********';

export const isApiKeyReference = (value: string): boolean => /^\$\{[^}]+\}$/.test(value);

// ---------------------------------------------------------------------------------------------------------------
// Fichero → modelo
// ---------------------------------------------------------------------------------------------------------------

function readInference(raw: JsonValue | undefined): InferenceModel {
  if (!isObj(raw)) return emptyInference();
  const r = new Reader(raw);
  const options: OptionRow[] = Object.entries(r.object(K.options) ?? {}).map(([key, value]) => ({ key, value: optionValueToText(value) }));
  return {
    temperature: r.num(K.temperature),
    topP: r.num(K.topP),
    maxTokens: r.num(K.maxTokens),
    useStreaming: r.bool(K.useStreaming),
    jsonSupport: r.bool(K.jsonSupport),
    stop: r.list(K.stop).filter((s): s is string => typeof s === 'string'),
    requestTimeoutSeconds: r.num(K.requestTimeoutSeconds),
    streamingInactivityTimeoutSeconds: r.num(K.streamingInactivityTimeoutSeconds),
    options,
    extra: r.extra(),
  };
}

function readFallback(raw: JsonValue): FallbackRow {
  const r = new Reader(isObj(raw) ? raw : {});
  return { provider: r.str(K.provider), model: r.str(K.model), extra: r.extra() };
}

function readModel(raw: JsonValue): ModelRow {
  const r = new Reader(isObj(raw) ? raw : {});
  return {
    name: r.str(K.name),
    inputPrice: r.num(K.inputPrice),
    outputPrice: r.num(K.outputPrice),
    cachedInputPrice: r.num(K.cachedInputPrice),
    extra: r.extra(),
  };
}

function readProvider(name: string, raw: JsonValue): ProviderModel {
  const r = new Reader(isObj(raw) ? raw : {});
  const stored = r.str(K.apiKey);
  // Lo que no es referencia es una clave guardada: nunca se conserva su valor, solo el centinela.
  const masked = stored !== '' && !isApiKeyReference(stored);
  const apiKey = masked ? API_KEY_SENTINEL : stored;
  return {
    uid: newUid('prov'),
    name,
    serviceType: r.str(K.serviceType),
    baseUrl: r.str(K.baseUrl),
    apiVersion: r.str(K.apiVersion),
    apiKey,
    apiKeyMasked: masked,
    inference: readInference(r.get(K.inference)),
    models: r.list(K.models).map(readModel),
    extra: r.extra(),
  };
}

function readProfile(name: string, raw: JsonValue): ProfileModel {
  const r = new Reader(isObj(raw) ? raw : {});
  return {
    uid: newUid('profile'),
    name,
    provider: r.str(K.provider),
    model: r.str(K.model),
    inference: readInference(r.get(K.inference)),
    fallbacks: r.list(K.fallbacks).map(readFallback),
    extra: r.extra(),
  };
}

function readProfileDefaults(raw: JsonValue | undefined): ProfileDefaultsModel {
  const r = new Reader(isObj(raw) ? raw : {});
  return { inference: readInference(r.get(K.inference)), extra: r.extra() };
}

function readStore(raw: JsonValue | undefined): StoreModel {
  const r = new Reader(isObj(raw) ? raw : {});
  const type = r.str(K.type).trim().toLowerCase();
  return { type: type === '' ? 'memory' : type, directory: r.str(K.directory), extra: r.extra() };
}

function readStorage(raw: JsonValue | undefined): StorageModel {
  const r = new Reader(isObj(raw) ? raw : {});
  return { context: readStore(r.get(K.context)), conversation: readStore(r.get(K.conversation)), extra: r.extra() };
}

function readTimeouts(raw: JsonValue | undefined): TimeoutsModel {
  const r = new Reader(isObj(raw) ? raw : {});
  const steps: Record<string, number | undefined> = {};
  for (const [tag, value] of Object.entries(r.object(K.steps) ?? {})) if (typeof value === 'number') steps[tag] = value;
  return { workflow: r.num(K.defaultWorkflowTimeout), step: r.num(K.defaultStepTimeout), tool: r.num(K.defaultToolTimeout), steps, extra: r.extra() };
}

function readFileTools(raw: JsonValue | undefined): FileToolsModel {
  const r = new Reader(isObj(raw) ? raw : {});
  return {
    enabled: r.bool(K.enabled) ?? true,
    rootDirectory: r.str(K.rootDirectory),
    additionalDirectories: r.list(K.additionalDirectories).filter((d): d is string => typeof d === 'string'),
    extra: r.extra(),
  };
}

/** Un valor que no es referencia es un secreto guardado: nunca se conserva, solo el centinela. */
function readSecrets(raw: JsonValue | undefined): SecretRow[] {
  return Object.entries(isObj(raw) ? raw : {}).map(([key, value]) => {
    const text = typeof value === 'string' ? value : '';
    const masked = text !== '' && !isApiKeyReference(text);
    return { uid: newUid('secret'), key, value: masked ? API_KEY_SENTINEL : text, masked };
  });
}

function readMcpServer(raw: JsonValue): McpServerModel {
  const r = new Reader(isObj(raw) ? raw : {});
  return {
    uid: newUid('mcp'),
    name: r.str(K.name),
    transport: r.str(K.transport) || 'Stdio',
    command: r.str(K.command),
    arguments: r.list(K.arguments).filter((a): a is string => typeof a === 'string'),
    workingDirectory: r.str(K.workingDirectory),
    url: r.str(K.url),
    timeoutSeconds: r.num(K.timeoutSeconds),
    environment: readSecrets(r.get(K.environmentVariables)),
    headers: readSecrets(r.get(K.headers)),
    extra: r.extra(),
  };
}

export function fromWire(dto: EnvironmentDto | null | undefined): EnvModel {
  const r = new Reader((dto ?? {}) as unknown as Obj);
  const entries = (logical: string) => Object.entries(r.object(logical) ?? {});
  return {
    providers: entries(K.providers).map(([name, raw]) => readProvider(name, raw)),
    profiles: entries(K.profiles).map(([name, raw]) => readProfile(name, raw)),
    defaultProfile: r.str(K.defaultProfile),
    fallbackProviders: r.list(K.fallbackProviders).map(readFallback),
    profileDefaults: readProfileDefaults(r.get(K.profileDefaults)),
    storage: readStorage(r.get(K.storage)),
    fileTools: readFileTools(r.get(K.fileTools)),
    mcp: r.list(K.mcp).map(readMcpServer),
    timeouts: readTimeouts(r.get(K.timeouts)),
    extra: r.extra(),
  };
}

// ---------------------------------------------------------------------------------------------------------------
// Modelo → fichero (se omite lo vacío)
// ---------------------------------------------------------------------------------------------------------------

type Writer = (logical: string) => string;

function put(out: Obj, key: string, value: JsonValue | undefined): void {
  if (value !== undefined) out[key] = value;
}

function writeInference(m: InferenceModel, w: Writer): Obj | undefined {
  const out: Obj = { ...m.extra };
  put(out, w(K.temperature), m.temperature);
  put(out, w(K.topP), m.topP);
  put(out, w(K.maxTokens), m.maxTokens);
  put(out, w(K.useStreaming), m.useStreaming);
  put(out, w(K.jsonSupport), m.jsonSupport);
  const stop = m.stop.filter((s) => s !== '');
  if (stop.length > 0) out[w(K.stop)] = stop;
  put(out, w(K.requestTimeoutSeconds), m.requestTimeoutSeconds);
  put(out, w(K.streamingInactivityTimeoutSeconds), m.streamingInactivityTimeoutSeconds);
  const options: Obj = {};
  for (const row of m.options) {
    if (row.key.trim() === '') continue;
    const value = optionTextToValue(row.value);
    // Una fila en blanco de una lista de textos (recién añadida, aún sin escribir) no se envía; si solo había eso, la opción tampoco.
    if (Array.isArray(value) && value.includes('')) {
      const kept = value.filter((v) => v !== '');
      if (kept.length > 0) options[row.key.trim()] = kept;
    } else options[row.key.trim()] = value;
  }
  if (Object.keys(options).length > 0) out[w(K.options)] = options;
  return Object.keys(out).length > 0 ? out : undefined;
}

function writeFallback(f: FallbackRow, w: Writer): Obj {
  return { ...f.extra, [w(K.provider)]: f.provider, [w(K.model)]: f.model };
}

function writeModel(m: ModelRow, w: Writer): Obj {
  const out: Obj = { ...m.extra, [w(K.name)]: m.name };
  put(out, w(K.inputPrice), m.inputPrice);
  put(out, w(K.outputPrice), m.outputPrice);
  put(out, w(K.cachedInputPrice), m.cachedInputPrice);
  return out;
}

function writeProvider(p: ProviderModel, w: Writer): Obj {
  const out: Obj = { ...p.extra };
  if (p.serviceType !== '') out[w(K.serviceType)] = p.serviceType;
  if (p.baseUrl !== '') out[w(K.baseUrl)] = p.baseUrl;
  if (p.apiVersion !== '') out[w(K.apiVersion)] = p.apiVersion;
  if (p.apiKey !== '') out[w(K.apiKey)] = p.apiKey;
  put(out, w(K.inference), writeInference(p.inference, w));
  if (p.models.length > 0) out[w(K.models)] = p.models.map((m) => writeModel(m, w));
  return out;
}

function writeProfile(r: ProfileModel, w: Writer): Obj {
  const out: Obj = { ...r.extra, [w(K.provider)]: r.provider, [w(K.model)]: r.model };
  put(out, w(K.inference), writeInference(r.inference, w));
  if (r.fallbacks.length > 0) out[w(K.fallbacks)] = r.fallbacks.map((f) => writeFallback(f, w));
  return out;
}

function writeProfileDefaults(m: ProfileDefaultsModel, w: Writer): Obj | undefined {
  const out: Obj = { ...m.extra };
  put(out, w(K.inference), writeInference(m.inference, w));
  return Object.keys(out).length > 0 ? out : undefined;
}

function writeStore(m: StoreModel, w: Writer): Obj {
  const out: Obj = { ...m.extra, [w(K.type)]: m.type };
  if (m.type !== 'memory' && m.directory.trim() !== '') out[w(K.directory)] = m.directory.trim();
  return out;
}

/** Lo que es por defecto (todo en memoria, sin extras) no se escribe. */
function writeStorage(m: StorageModel, w: Writer): Obj | undefined {
  const isDefault = m.context.type === 'memory' && m.conversation.type === 'memory' && Object.keys({ ...m.extra, ...m.context.extra, ...m.conversation.extra }).length === 0;
  if (isDefault) return undefined;
  return { ...m.extra, [w(K.context)]: writeStore(m.context, w), [w(K.conversation)]: writeStore(m.conversation, w) };
}

function writeFileTools(m: FileToolsModel, w: Writer): Obj | undefined {
  const dirs = m.additionalDirectories.map((d) => d.trim()).filter((d) => d !== '');
  const isDefault = m.enabled && m.rootDirectory.trim() === '' && dirs.length === 0 && Object.keys(m.extra).length === 0;
  if (isDefault) return undefined;
  const out: Obj = { ...m.extra, [w(K.enabled)]: m.enabled };
  if (m.rootDirectory.trim() !== '') out[w(K.rootDirectory)] = m.rootDirectory.trim();
  if (dirs.length > 0) out[w(K.additionalDirectories)] = dirs;
  return out;
}

/** Solo van los límites definidos: una sección sin nada no se escribe (valen los de por defecto). */
function writeTimeouts(m: TimeoutsModel, w: Writer): Obj | undefined {
  const out: Obj = { ...m.extra };
  put(out, w(K.defaultWorkflowTimeout), m.workflow);
  put(out, w(K.defaultStepTimeout), m.step);
  put(out, w(K.defaultToolTimeout), m.tool);
  const steps: Obj = {};
  for (const [tag, seconds] of Object.entries(m.steps)) if (seconds !== undefined) steps[tag] = seconds;
  if (Object.keys(steps).length > 0) out[w(K.steps)] = steps;
  return Object.keys(out).length > 0 ? out : undefined;
}

function writeSecrets(rows: SecretRow[]): Obj {
  const out: Obj = {};
  for (const row of rows) if (row.key.trim() !== '') out[row.key.trim()] = row.masked ? API_KEY_SENTINEL : row.value;
  return out;
}

function writeMcpServer(m: McpServerModel, w: Writer): Obj {
  const out: Obj = { ...m.extra, [w(K.name)]: m.name, [w(K.transport)]: m.transport };
  if (m.command !== '') out[w(K.command)] = m.command;
  if (m.arguments.length > 0) out[w(K.arguments)] = m.arguments;
  if (m.workingDirectory !== '') out[w(K.workingDirectory)] = m.workingDirectory;
  if (m.url !== '') out[w(K.url)] = m.url;
  put(out, w(K.timeoutSeconds), m.timeoutSeconds);
  const environment = writeSecrets(m.environment);
  if (Object.keys(environment).length > 0) out[w(K.environmentVariables)] = environment;
  const headers = writeSecrets(m.headers);
  if (Object.keys(headers).length > 0) out[w(K.headers)] = headers;
  return out;
}

export function toWire(model: EnvModel, style: KeyStyle = KEY_STYLE): EnvironmentDto {
  const w: Writer = (logical) => wireKey(logical, style);
  const providers: Obj = {};
  for (const p of model.providers) providers[p.name] = writeProvider(p, w);
  const profiles: Obj = {};
  for (const r of model.profiles) profiles[r.name] = writeProfile(r, w);
  const out: Obj = { ...model.extra, [w(K.providers)]: providers, [w(K.profiles)]: profiles };
  if (model.defaultProfile !== '') out[w(K.defaultProfile)] = model.defaultProfile;
  if (model.fallbackProviders.length > 0) out[w(K.fallbackProviders)] = model.fallbackProviders.map((f) => writeFallback(f, w));
  put(out, w(K.profileDefaults), writeProfileDefaults(model.profileDefaults, w));
  put(out, w(K.storage), writeStorage(model.storage, w));
  put(out, w(K.fileTools), writeFileTools(model.fileTools, w));
  if (model.mcp.length > 0) out[w(K.mcp)] = model.mcp.map((s) => writeMcpServer(s, w));
  put(out, w(K.timeouts), writeTimeouts(model.timeouts, w));
  return out as unknown as EnvironmentDto;
}

/** Huella del contenido (sin uids) para saber si hay cambios. */
export const fingerprint = (model: EnvModel): string => JSON.stringify(toWire(model));
