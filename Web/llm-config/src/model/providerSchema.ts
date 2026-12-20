// Configuración de un tipo de servicio LLM a partir del JSON Schema que publica (`ServiceType.schema`): qué propiedades se
// muestran en cada sitio (proveedor, perfil, valores por defecto) y cómo se leen y escriben en el modelo del entorno según su `x-path`.
// Puro y sin React. Nada aquí conoce el nombre de un tipo de servicio: todo sale del esquema.
import type { JsonSchema, JsonSchemaType, JsonValue, ServiceType } from "../protocol.ts";
import { optionTextToValue, optionValueToText } from "./environmentMapping.ts";
import type { InferenceModel, OptionRow, ProviderModel } from "./types.ts";

export type SchemaScope = 'provider' | 'profile' | 'step';
const ALL_SCOPES: readonly SchemaScope[] = ['provider', 'profile', 'step'];
/** `x-scope` de llm-config-protocol/1 que se lee como el de /2 (`LlmProviderSchema.ScopesOf` hace lo mismo en el servidor). */
const SCOPE_ALIASES: ReadonlyMap<string, SchemaScope> = new Map([['role', 'profile']]);

export type PropKind = 'string' | 'number' | 'integer' | 'boolean' | 'stringList' | 'json';
/** `connection`: BaseUrl, ApiKey, ApiVersion; `inference`: claves tipadas de `Inference`; `options`: `Inference.Options.*`. */
export type PropSection = 'connection' | 'inference' | 'options';

export interface SchemaProp {
  /** Clave tal como se escribe en la configuración (`MaxTokens`, `reasoning_effort`...). */
  key: string;
  /** `x-path`: `BaseUrl`, `ApiKey`, `ApiVersion`, `Inference.<Clave>` o `Inference.Options.<Clave>`. */
  path: string;
  section: PropSection;
  kind: PropKind;
  /** Valores permitidos si el esquema trae `enum`. */
  options?: JsonValue[];
  defaultValue?: JsonValue;
  description?: string;
  min?: number;
  max?: number;
  secret: boolean;
  /** Obligatoria: está en `required` de la raíz y, si es de conexión, no tiene valor por defecto (las de `Inference` la exige el binder aunque lo tengan). */
  required: boolean;
  scopes: readonly SchemaScope[];
  /** La propiedad lleva `x-reasoning`: es la opción de razonamiento del servicio. */
  reasoning?: ReasoningInfo;
}

/** Valores que se ofrecen para la opción de razonamiento, de menos a más, ya con su tipo JSON. */
export interface ReasoningInfo {
  levels: JsonValue[];
  /** Solo valen esos valores (`enum` o booleano). */
  closed: boolean;
}

/** Un nivel escrito como texto en `x-reasoning`, con el tipo de la propiedad (`"true"` en un booleano o en un valor libre es `true`). */
function typedLevel(level: string, kind: PropKind): JsonValue {
  if ((kind === 'boolean' || kind === 'json') && (level === 'true' || level === 'false')) return level === 'true';
  if ((kind === 'integer' || kind === 'number') && level.trim() !== '' && !Number.isNaN(Number(level))) return Number(level);
  return level;
}

/** `x-reasoning` de una propiedad: sus niveles, si no su `enum`, si no `false`/`true` en un booleano. */
function reasoningOf(prop: JsonSchema, kind: PropKind): ReasoningInfo | undefined {
  const mark = prop['x-reasoning'];
  if (mark === undefined || mark === false) return undefined;
  const enumValues = Array.isArray(prop.enum) && prop.enum.length > 0 ? prop.enum : undefined;
  if (Array.isArray(mark) && mark.length > 0) return { levels: mark.map((l) => typedLevel(String(l), kind)), closed: enumValues !== undefined };
  if (enumValues) return { levels: enumValues, closed: true };
  if (kind === 'boolean') return { levels: [false, true], closed: true };
  return { levels: [], closed: false };
}

/** Las propiedades de razonamiento de una lista (normalmente una; en «Por defecto» puede haber una por servicio). */
export const reasoningProps = (props: readonly SchemaProp[]): SchemaProp[] => props.filter((p) => p.reasoning !== undefined);

const CONNECTION_PATHS = ['BaseUrl', 'ApiKey', 'ApiVersion'];
const INFERENCE_PREFIX = 'Inference.';
const OPTIONS_PREFIX = 'Inference.Options.';

function sectionOf(path: string): PropSection | null {
  if (CONNECTION_PATHS.includes(path)) return 'connection';
  if (path.startsWith(OPTIONS_PREFIX) && path.length > OPTIONS_PREFIX.length) return 'options';
  if (path.startsWith(INFERENCE_PREFIX) && path.length > INFERENCE_PREFIX.length) return 'inference';
  return null;
}

function kindOf(schema: JsonSchema): PropKind {
  const raw = schema.type === undefined ? [] : Array.isArray(schema.type) ? schema.type : [schema.type];
  const types = raw.filter((t: JsonSchemaType) => t !== 'null');
  if (types.length !== 1) return 'json';
  switch (types[0]) {
    case 'string':
      return 'string';
    case 'integer':
      return 'integer';
    case 'number':
      return 'number';
    case 'boolean':
      return 'boolean';
    case 'array':
      return schema.items?.type === 'string' && !schema.items.enum ? 'stringList' : 'json';
    default:
      return 'json';
  }
}

function scopesOf(schema: JsonSchema): readonly SchemaScope[] {
  const raw = schema['x-scope'];
  const list = typeof raw === 'string' ? [raw] : Array.isArray(raw) ? raw : undefined;
  if (!list) return ALL_SCOPES;
  const out: SchemaScope[] = [];
  for (const item of list) {
    if (typeof item !== 'string') continue;
    const scope = SCOPE_ALIASES.get(item) ?? item;
    if ((ALL_SCOPES as readonly string[]).includes(scope) && !out.includes(scope as SchemaScope)) out.push(scope as SchemaScope);
  }
  return out;
}

/**
 * Propiedades del esquema que se pueden mostrar (las que dicen dónde se escriben), en el orden del esquema; con `scope`, solo las
 * que valen para él. Una propiedad de conexión con valor por defecto no es obligatoria aunque esté en `required`; una de `Inference` sí
 * (el binder del framework no la exime: el valor por defecto lo aplica el servicio en cada petición).
 */
export function schemaProps(schema: JsonSchema | undefined, scope?: SchemaScope): SchemaProp[] {
  const required = new Set(schema?.required ?? []);
  const out: SchemaProp[] = [];
  for (const [key, prop] of Object.entries(schema?.properties ?? {})) {
    const path = typeof prop['x-path'] === 'string' ? prop['x-path'] : '';
    const section = sectionOf(path);
    if (!section) continue;
    const scopes = scopesOf(prop);
    if (scope && !scopes.includes(scope)) continue;
    const item: SchemaProp = {
      key,
      path,
      section,
      kind: kindOf(prop),
      secret: prop['x-secret'] === true || prop.format === 'password',
      required: required.has(key) && (section !== 'connection' || prop.default === undefined),
      scopes,
    };
    if (Array.isArray(prop.enum) && prop.enum.length > 0) item.options = prop.enum;
    if (prop.default !== undefined) item.defaultValue = prop.default;
    if (prop.description) item.description = prop.description;
    if (typeof prop.minimum === 'number') item.min = prop.minimum;
    if (typeof prop.maximum === 'number') item.max = prop.maximum;
    const reasoning = reasoningOf(prop, item.kind);
    if (reasoning) item.reasoning = reasoning;
    out.push(item);
  }
  return out;
}

/** El esquema no cierra la puerta a opciones que no declara (`additionalProperties` distinto de `false`). */
export const allowsFreeOptions = (schema: JsonSchema | undefined): boolean => schema?.additionalProperties !== false;

/** Unión por `x-path` (la primera gana) de las propiedades de varios esquemas, para el editor de valores por defecto. */
export function unionProps(schemas: readonly (JsonSchema | undefined)[], scope: SchemaScope): SchemaProp[] {
  const seen = new Set<string>();
  const out: SchemaProp[] = [];
  for (const schema of schemas) {
    for (const prop of schemaProps(schema, scope)) {
      const id = prop.path.toLowerCase();
      if (seen.has(id)) continue;
      seen.add(id);
      out.push({ ...prop, required: false });
    }
  }
  return out;
}

/**
 * El motor resuelve `ServiceType` por nombre exacto o, si no, por un nombre registrado que lo contenga y sea el único (sin mayúsculas).
 * `type` es el efectivo: el declarado o, si no, el nombre del proveedor.
 */
export function findServiceType(types: readonly ServiceType[], type: string): ServiceType | undefined {
  const wanted = type.trim().toLowerCase();
  if (wanted === '') return undefined;
  const exact = types.find((t) => t.name.toLowerCase() === wanted);
  if (exact) return exact;
  const partial = types.filter((t) => t.name.toLowerCase().includes(wanted));
  return partial.length === 1 ? partial[0] : undefined;
}

/** Nombre corto y legible de un tipo de servicio: `title` o, de un servidor que no lo envíe, `schema.title`. */
export function serviceTypeTitle(type: ServiceType | undefined): string | undefined {
  const text = type?.title ?? (typeof type?.schema?.title === 'string' ? type.schema.title : undefined);
  return text?.trim() || undefined;
}

/** Qué es un tipo de servicio: `description` o, de un servidor que no la envíe, `schema.description`. */
export function serviceTypeDescription(type: ServiceType | undefined): string | undefined {
  const text = type?.description ?? type?.schema?.description;
  return text?.trim() || undefined;
}

// ---------------------------------------------------------------------------------------------------------------
// Leer y escribir por x-path
// ---------------------------------------------------------------------------------------------------------------

/** Claves tipadas de `Inference` (sin mayúsculas) → campo del modelo. */
const TYPED = {
  temperature: 'temperature',
  topp: 'topP',
  maxtokens: 'maxTokens',
  usestreaming: 'useStreaming',
  jsonsupport: 'jsonSupport',
  stop: 'stop',
  requesttimeoutseconds: 'requestTimeoutSeconds',
  streaminginactivitytimeoutseconds: 'streamingInactivityTimeoutSeconds',
} as const;
type TypedField = (typeof TYPED)[keyof typeof TYPED];
const TYPED_KEY: Record<TypedField, string> = {
  temperature: 'Temperature',
  topP: 'TopP',
  maxTokens: 'MaxTokens',
  useStreaming: 'UseStreaming',
  jsonSupport: 'JsonSupport',
  stop: 'Stop',
  requestTimeoutSeconds: 'RequestTimeoutSeconds',
  streamingInactivityTimeoutSeconds: 'StreamingInactivityTimeoutSeconds',
};
const NUMERIC: readonly TypedField[] = ['temperature', 'topP', 'maxTokens', 'requestTimeoutSeconds', 'streamingInactivityTimeoutSeconds'];
const BOOLEAN: readonly TypedField[] = ['useStreaming', 'jsonSupport'];

const typedField = (key: string): TypedField | undefined => (TYPED as Record<string, TypedField>)[key.toLowerCase()];
const sameKey = (a: string, b: string): boolean => a.toLowerCase() === b.toLowerCase();

/** Vacío = sin valor: no se escribe. */
export function isEmptyValue(value: JsonValue | undefined): boolean {
  return value === undefined || value === null || value === '' || (Array.isArray(value) && value.length === 0) || (typeof value === 'number' && Number.isNaN(value));
}

/** Valor de una ruta de `Inference` (`Temperature`, `Options.TopK`, `Custom`); `undefined` si no hay. */
export function readInferencePath(inference: InferenceModel, sub: string): JsonValue | undefined {
  if (sub.startsWith('Options.')) {
    const key = sub.slice('Options.'.length);
    const row = inference.options.find((r) => sameKey(r.key.trim(), key));
    return row ? optionTextToValue(row.value) : undefined;
  }
  const field = typedField(sub);
  if (field) {
    const value = inference[field];
    if (!isEmptyValue(value as JsonValue | undefined)) return value as JsonValue;
    // Un valor de otro tipo (`"${LLM_TEMP}"` en un número) no cabe en el campo tipado y vive en `extra`: cuenta como valor.
  }
  const found = Object.keys(inference.extra).find((k) => sameKey(k, sub));
  return found === undefined ? undefined : inference.extra[found];
}

/** Escribe (o quita, si el valor está vacío) una ruta de `Inference` sin tocar nada más. */
export function writeInferencePath(inference: InferenceModel, sub: string, raw: JsonValue | undefined): InferenceModel {
  const value = isEmptyValue(raw) ? undefined : raw;
  if (sub.startsWith('Options.')) {
    const key = sub.slice('Options.'.length);
    const at = inference.options.findIndex((r) => sameKey(r.key.trim(), key));
    if (value === undefined) return at < 0 ? inference : { ...inference, options: inference.options.filter((_, i) => i !== at) };
    const row: OptionRow = { key: at < 0 ? key : inference.options[at]!.key, value: optionValueToText(value) };
    return { ...inference, options: at < 0 ? [...inference.options, row] : inference.options.map((r, i) => (i === at ? row : r)) };
  }
  const field = typedField(sub);
  if (field) {
    // Al escribir el campo tipado se retira la clave equivalente de `extra` (un valor de otro tipo que el usuario acaba de sustituir).
    const extra = Object.fromEntries(Object.entries(inference.extra).filter(([k]) => !sameKey(k, sub)));
    const base = { ...inference, extra };
    if (field === 'stop') return { ...base, stop: Array.isArray(value) ? value.filter((s): s is string => typeof s === 'string') : [] };
    if (NUMERIC.includes(field)) return { ...base, [field]: typeof value === 'number' ? value : undefined };
    if (BOOLEAN.includes(field)) return { ...base, [field]: typeof value === 'boolean' ? value : undefined };
  }
  const extra = { ...inference.extra };
  const found = Object.keys(extra).find((k) => sameKey(k, sub));
  if (found !== undefined) delete extra[found];
  if (value !== undefined) extra[found ?? sub] = value;
  return { ...inference, extra };
}

/** Rutas (`Inference.Temperature`, `Inference.Options.TopK`...) con valor en la inferencia, con la capitalización canónica de las tipadas. */
export function inferencePaths(inference: InferenceModel): string[] {
  const paths: string[] = [];
  for (const field of Object.values(TYPED)) {
    if (!isEmptyValue(inference[field] as JsonValue | undefined)) paths.push(`${INFERENCE_PREFIX}${TYPED_KEY[field]}`);
  }
  for (const row of inference.options) if (row.key.trim() !== '') paths.push(`${OPTIONS_PREFIX}${row.key.trim()}`);
  for (const key of Object.keys(inference.extra)) paths.push(`${INFERENCE_PREFIX}${key}`);
  return paths;
}

type ProviderPathFields = Pick<ProviderModel, 'baseUrl' | 'apiVersion' | 'apiKey' | 'inference'>;

/** Valor de una ruta de un proveedor (`BaseUrl`, `ApiKey`, `ApiVersion`, `Inference.*`). */
export function readProviderPath(provider: ProviderPathFields, path: string): JsonValue | undefined {
  switch (path) {
    case 'BaseUrl':
      return provider.baseUrl === '' ? undefined : provider.baseUrl;
    case 'ApiVersion':
      return provider.apiVersion === '' ? undefined : provider.apiVersion;
    case 'ApiKey':
      return provider.apiKey === '' ? undefined : provider.apiKey;
    default:
      return path.startsWith(INFERENCE_PREFIX) ? readInferencePath(provider.inference, path.slice(INFERENCE_PREFIX.length)) : undefined;
  }
}

/** Cambio del proveedor al escribir una ruta. `ApiKey` no pasa por aquí: tiene su propio campo (clave guardada, referencia). */
export function writeProviderPath(provider: ProviderPathFields, path: string, value: JsonValue | undefined): Partial<ProviderModel> {
  const text = typeof value === 'string' ? value : '';
  switch (path) {
    case 'BaseUrl':
      return { baseUrl: text };
    case 'ApiVersion':
      return { apiVersion: text };
    case 'ApiKey':
      return { apiKey: text };
    default:
      return path.startsWith(INFERENCE_PREFIX) ? { inference: writeInferencePath(provider.inference, path.slice(INFERENCE_PREFIX.length), value) } : {};
  }
}

/** Rutas de un proveedor con valor (conexión incluida), para avisar de lo que el esquema no muestra. */
export function providerPaths(provider: ProviderPathFields): string[] {
  const paths: string[] = [];
  if (provider.baseUrl !== '') paths.push('BaseUrl');
  if (provider.apiVersion !== '') paths.push('ApiVersion');
  if (provider.apiKey !== '') paths.push('ApiKey');
  return [...paths, ...inferencePaths(provider.inference)];
}

/** Rutas con valor que ninguna de las propiedades mostradas cubre. `extraShown`: las opciones libres que el formulario sí enseña. */
export function hiddenPaths(present: readonly string[], shown: readonly SchemaProp[], showFreeOptions: boolean): string[] {
  const covered = new Set(shown.map((p) => p.path.toLowerCase()));
  return present.filter((path) => !covered.has(path.toLowerCase()) && !(showFreeOptions && path.startsWith(OPTIONS_PREFIX)));
}

/** Campo de la incidencia «falta un valor obligatorio» de una propiedad. */
/** Campo de las incidencias de una propiedad (obligatoria que falta, número fuera de rango). */
export const propIssueField = (prop: SchemaProp): string => `prop.${prop.key}`;

/** `ServiceType` efectivo de un proveedor: el declarado o, si no, su nombre (así lo resuelve el motor). */
export const effectiveServiceType = (p: { serviceType: string; name: string }): string => (p.serviceType.trim() === '' ? p.name : p.serviceType);

/** El motor resuelve `ServiceType` por nombre exacto o, si no, por un nombre registrado que lo contenga (sin mayúsculas). */
export function isKnownServiceType(type: string, known: readonly string[]): boolean {
  const wanted = type.trim().toLowerCase();
  return known.some((k) => k.toLowerCase() === wanted) || known.filter((k) => k.toLowerCase().includes(wanted)).length === 1;
}
