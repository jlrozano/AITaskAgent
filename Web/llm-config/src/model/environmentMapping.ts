// ÚNICO módulo que conoce los nombres de las claves de la sección AITaskAgent:LlmProviders (PascalCase, como el binder del
// framework). La lectura es tolerante a mayúsculas; la escritura usa siempre PascalCase. Lo que no se conoce se conserva (`extra`).
import type { Environment, JsonValue } from "../protocol.ts";
import { SECRET_MASK } from "../protocol.ts";
import type { EnvModel, FallbackRow, InferenceModel, ModelRow, OptionRow, ProviderModel, RoleDefaultsModel, RoleModel } from "./types.ts";

const K = {
  providers: "Providers",
  roles: "Roles",
  defaultRole: "DefaultRole",
  fallbackProviders: "FallbackProviders",
  roleDefaults: "RoleDefaults",
  serviceType: "ServiceType",
  baseUrl: "BaseUrl",
  apiVersion: "ApiVersion",
  apiKey: "ApiKey",
  inference: "Inference",
  models: "Models",
  name: "Name",
  inputPrice: "InputPricePerMillion",
  outputPrice: "OutputPricePerMillion",
  cachedInputPrice: "CachedInputPricePerMillion",
  provider: "Provider",
  model: "Model",
  systemPrompt: "SystemPrompt",
  fallbacks: "Fallbacks",
  temperature: "Temperature",
  topP: "TopP",
  maxTokens: "MaxTokens",
  useStreaming: "UseStreaming",
  jsonSupport: "JsonSupport",
  stop: "Stop",
  requestTimeoutSeconds: "RequestTimeoutSeconds",
  streamingInactivityTimeoutSeconds: "StreamingInactivityTimeoutSeconds",
  options: "Options",
} as const;

type Obj = { [k: string]: JsonValue };
const isObj = (v: unknown): v is Obj => typeof v === "object" && v !== null && !Array.isArray(v);

/** Lee claves sin distinguir mayúsculas y recuerda cuáles ha consumido para devolver el resto como `extra`. */
class Reader {
  private readonly used = new Set<string>();
  private readonly source: Obj;
  constructor(source: Obj) {
    this.source = source;
  }
  /** Lee la clave y la da por consumida solo si `accepts` el valor: un valor de otro tipo (`"${LLM_TEMP}"` en un número) queda en `extra`. */
  private take<T extends JsonValue>(logical: string, accepts: (v: JsonValue) => v is T): T | undefined {
    const wanted = logical.toLowerCase();
    for (const key of Object.keys(this.source)) {
      if (key.toLowerCase() !== wanted || this.used.has(key)) continue;
      const value = this.source[key]!;
      if (!accepts(value)) continue;
      this.used.add(key);
      return value;
    }
    return undefined;
  }
  /** Lectura sin tipo: el valor se da por consumido (quien llama lo conserva por su cuenta). */
  get(logical: string): JsonValue | undefined {
    return this.take(logical, (_v): _v is JsonValue => true);
  }
  str(logical: string): string {
    return this.take(logical, (v): v is string => typeof v === "string") ?? "";
  }
  num(logical: string): number | undefined {
    return this.take(logical, (v): v is number => typeof v === "number");
  }
  bool(logical: string): boolean | undefined {
    return this.take(logical, (v): v is boolean => typeof v === "boolean");
  }
  object(logical: string): Obj | undefined {
    return this.take(logical, (v): v is Obj => isObj(v));
  }
  list(logical: string): JsonValue[] {
    return this.take(logical, (v): v is JsonValue[] => Array.isArray(v)) ?? [];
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
  if (typeof value !== "string") return JSON.stringify(value);
  return typeof optionTextToValue(value) === "string" && !/^\s*"/.test(value) ? value : JSON.stringify(value);
}

/** Una referencia `${VARIABLE}` no es un secreto: se ve y se guarda tal cual. */
export const isApiKeyReference = (value: string): boolean => /^\$\{[^}]+\}$/.test(value);

/** El valor es la máscara que devuelve el servidor en lugar de un secreto guardado. */
export const isSecretMask = (value: unknown): boolean => value === SECRET_MASK;

// ---------------------------------------------------------------------------------------------------------------
// Servidor → modelo
// ---------------------------------------------------------------------------------------------------------------

function readInference(raw: Obj | undefined): InferenceModel {
  if (!isObj(raw)) return emptyInference();
  const r = new Reader(raw);
  const options: OptionRow[] = Object.entries(r.object(K.options) ?? {}).map(([key, value]) => ({ key, value: optionValueToText(value) }));
  return {
    temperature: r.num(K.temperature),
    topP: r.num(K.topP),
    maxTokens: r.num(K.maxTokens),
    useStreaming: r.bool(K.useStreaming),
    jsonSupport: r.bool(K.jsonSupport),
    stop: r.list(K.stop).filter((s): s is string => typeof s === "string"),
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
  // Un modelo puede venir como texto (solo el nombre) o como objeto con precios.
  if (typeof raw === "string") return { name: raw, extra: {} };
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
  return {
    uid: newUid("prov"),
    name,
    serviceType: r.str(K.serviceType),
    baseUrl: r.str(K.baseUrl),
    apiVersion: r.str(K.apiVersion),
    apiKey: r.str(K.apiKey),
    inference: readInference(r.object(K.inference)),
    models: r.list(K.models).map(readModel),
    extra: r.extra(),
  };
}

function readRole(name: string, raw: JsonValue): RoleModel {
  const r = new Reader(isObj(raw) ? raw : {});
  return {
    uid: newUid("role"),
    name,
    provider: r.str(K.provider),
    model: r.str(K.model),
    systemPrompt: r.str(K.systemPrompt),
    inference: readInference(r.object(K.inference)),
    fallbacks: r.list(K.fallbacks).map(readFallback),
    extra: r.extra(),
  };
}

function readRoleDefaults(raw: Obj | undefined): RoleDefaultsModel {
  const r = new Reader(raw ?? {});
  return { inference: readInference(r.object(K.inference)), extra: r.extra() };
}

export function fromWire(dto: Environment | null | undefined): EnvModel {
  const r = new Reader((dto ?? {}) as unknown as Obj);
  const entries = (logical: string) => Object.entries(r.object(logical) ?? {});
  return {
    providers: entries(K.providers).map(([name, raw]) => readProvider(name, raw)),
    roles: entries(K.roles).map(([name, raw]) => readRole(name, raw)),
    defaultRole: r.str(K.defaultRole),
    fallbackProviders: r.list(K.fallbackProviders).map(readFallback),
    roleDefaults: readRoleDefaults(r.object(K.roleDefaults)),
    extra: r.extra(),
  };
}

// ---------------------------------------------------------------------------------------------------------------
// Modelo → servidor (se omite lo vacío)
// ---------------------------------------------------------------------------------------------------------------

/** Escribe una clave quitando antes las que solo difieren en mayúsculas (conservadas en `extra`), para no duplicarla. */
function setKey(out: Obj, key: string, value: JsonValue): void {
  const wanted = key.toLowerCase();
  for (const k of Object.keys(out)) if (k !== key && k.toLowerCase() === wanted) delete out[k];
  out[key] = value;
}

function put(out: Obj, key: string, value: JsonValue | undefined): void {
  if (value !== undefined) setKey(out, key, value);
}

function writeInference(m: InferenceModel): Obj | undefined {
  const out: Obj = { ...m.extra };
  put(out, K.temperature, m.temperature);
  put(out, K.topP, m.topP);
  put(out, K.maxTokens, m.maxTokens);
  put(out, K.useStreaming, m.useStreaming);
  put(out, K.jsonSupport, m.jsonSupport);
  const stop = m.stop.filter((s) => s !== "");
  if (stop.length > 0) setKey(out, K.stop, stop);
  put(out, K.requestTimeoutSeconds, m.requestTimeoutSeconds);
  put(out, K.streamingInactivityTimeoutSeconds, m.streamingInactivityTimeoutSeconds);
  const options: Obj = {};
  for (const row of m.options) {
    if (row.key.trim() === "") continue;
    const value = optionTextToValue(row.value);
    // Una fila en blanco de una lista de textos (recién añadida, aún sin escribir) no se envía; si solo había eso, la opción tampoco.
    if (Array.isArray(value) && value.includes("")) {
      const kept = value.filter((v) => v !== "");
      if (kept.length > 0) options[row.key.trim()] = kept;
    } else options[row.key.trim()] = value;
  }
  if (Object.keys(options).length > 0) setKey(out, K.options, options);
  return Object.keys(out).length > 0 ? out : undefined;
}

function writeFallback(f: FallbackRow): Obj {
  const out: Obj = { ...f.extra };
  setKey(out, K.provider, f.provider);
  setKey(out, K.model, f.model);
  return out;
}

function writeModel(m: ModelRow): Obj {
  const out: Obj = { ...m.extra };
  setKey(out, K.name, m.name);
  put(out, K.inputPrice, m.inputPrice);
  put(out, K.outputPrice, m.outputPrice);
  put(out, K.cachedInputPrice, m.cachedInputPrice);
  return out;
}

function writeProvider(p: ProviderModel): Obj {
  const out: Obj = { ...p.extra };
  if (p.serviceType !== "") setKey(out, K.serviceType, p.serviceType);
  if (p.baseUrl !== "") setKey(out, K.baseUrl, p.baseUrl);
  if (p.apiVersion !== "") setKey(out, K.apiVersion, p.apiVersion);
  if (p.apiKey !== "") setKey(out, K.apiKey, p.apiKey);
  put(out, K.inference, writeInference(p.inference));
  if (p.models.length > 0) setKey(out, K.models, p.models.map(writeModel));
  return out;
}

function writeRole(r: RoleModel): Obj {
  const out: Obj = { ...r.extra };
  setKey(out, K.provider, r.provider);
  setKey(out, K.model, r.model);
  if (r.systemPrompt !== "") setKey(out, K.systemPrompt, r.systemPrompt);
  put(out, K.inference, writeInference(r.inference));
  if (r.fallbacks.length > 0) setKey(out, K.fallbacks, r.fallbacks.map(writeFallback));
  return out;
}

function writeRoleDefaults(m: RoleDefaultsModel): Obj | undefined {
  const out: Obj = { ...m.extra };
  put(out, K.inference, writeInference(m.inference));
  return Object.keys(out).length > 0 ? out : undefined;
}

export function toWire(model: EnvModel): Environment {
  const providers: Obj = {};
  for (const p of model.providers) providers[p.name] = writeProvider(p);
  const roles: Obj = {};
  for (const r of model.roles) roles[r.name] = writeRole(r);
  const out: Obj = { ...model.extra };
  setKey(out, K.providers, providers);
  setKey(out, K.roles, roles);
  if (model.defaultRole !== "") setKey(out, K.defaultRole, model.defaultRole);
  if (model.fallbackProviders.length > 0) setKey(out, K.fallbackProviders, model.fallbackProviders.map(writeFallback));
  put(out, K.roleDefaults, writeRoleDefaults(model.roleDefaults));
  return out as unknown as Environment;
}

/** Proveedor tal como lo espera `POST /providers/models` (el del formulario, aunque no esté guardado). */
export function providerToWire(provider: ProviderModel): Obj {
  return writeProvider(provider);
}

/** Huella del contenido (sin uids) para saber si hay cambios. */
export const fingerprint = (model: EnvModel): string => JSON.stringify(toWire(model));
