// Tipos de llm-config-protocol/2 (schema/llm-config-protocol.md). El documento manda sobre este fichero.
// La configuración viaja en el formato del framework (sección AITaskAgent:LlmProviders, claves en PascalCase); lo que el kit
// no conoce se conserva tal cual al leer y al guardar.

export type JsonValue = string | number | boolean | null | JsonValue[] | { [k: string]: JsonValue };

export const PROTOCOL = "llm-config-protocol/2";

/**
 * Cómo es el protocolo que anuncia el servidor (`GET /` → `protocol`) frente al que habla este kit (`PROTOCOL`):
 * `same`; `older` (p. ej. `/1`, que guarda `Roles`: guardar desde aquí corrompería la configuración, el editor no la carga);
 * `newer` o `unknown` (otro texto): se edita con un aviso.
 */
export type ProtocolCompatibility = "same" | "older" | "newer" | "unknown";

const protocolVersion = (text: string): number | undefined => {
  const m = /^llm-config-protocol\/(\d+)$/.exec(text.trim());
  return m ? Number(m[1]) : undefined;
};

export function protocolCompatibility(protocol: string | null | undefined): ProtocolCompatibility {
  const theirs = typeof protocol === "string" ? protocolVersion(protocol) : undefined;
  const ours = protocolVersion(PROTOCOL)!;
  if (theirs === undefined) return "unknown";
  return theirs === ours ? "same" : theirs < ours ? "older" : "newer";
}

/** Lo que el servidor devuelve en lugar del valor de un secreto; al guardar significa «conserva el valor guardado». */
export const SECRET_MASK = "********";

export type JsonSchemaType = "string" | "number" | "integer" | "boolean" | "array" | "object" | "null";

/** Subconjunto de JSON Schema que publica `ILlmService.Describe()`: plano, con `x-path`, `x-scope` y `x-secret` por propiedad. */
export interface JsonSchema {
  type?: JsonSchemaType | JsonSchemaType[];
  properties?: Record<string, JsonSchema>;
  required?: string[];
  items?: JsonSchema;
  enum?: JsonValue[];
  default?: JsonValue;
  description?: string;
  minimum?: number;
  maximum?: number;
  format?: string;
  additionalProperties?: boolean | JsonSchema;
  /** Dónde se escribe: `BaseUrl`, `ApiKey`, `ApiVersion`, `Inference.<Clave>` o `Inference.Options.<Clave>`. */
  "x-path"?: string;
  /** `provider`, `profile` y/o `step` (`role`, de `/1`, se lee como `profile`). */
  "x-scope"?: string | string[];
  "x-secret"?: boolean;
  /** La opción que controla el razonamiento del servicio (una por esquema): `true` o los niveles sugeridos, de menos a más. */
  "x-reasoning"?: boolean | string[];
  [k: string]: unknown;
}

export interface ServiceType {
  /** `ILlmService.Name`: el valor de `ServiceType`. */
  name: string;
  /** Opcional: nombre corto y legible del servicio (`title` del esquema), p. ej. «OpenAI Responses». */
  title?: string;
  /** Opcional: qué es el servicio (`description` del esquema). */
  description?: string;
  listsModels: boolean;
  allowsCustomModel: boolean;
  schema: JsonSchema;
}

export interface Inference {
  Options?: Record<string, JsonValue>;
  [k: string]: JsonValue | undefined;
}

export interface Provider {
  /** Exact name of an `ILlmService`; when missing the engine uses the provider's name (protocol: optional). */
  ServiceType?: string;
  BaseUrl?: string;
  ApiKey?: string;
  ApiVersion?: string;
  Models?: JsonValue;
  Inference?: Inference;
  [k: string]: unknown;
}

export interface Fallback {
  Provider: string;
  Model: string;
  Inference?: Inference;
  [k: string]: unknown;
}

/**
 * Una entrada de `Profiles`: proveedor, modelo, inferencia y fallbacks. No tiene `SystemPrompt` ni `Skills` (son de un agente);
 * si llegan, el kit los conserva tal cual en el JSON sin editarlos y el framework los ignora con aviso.
 */
export interface Profile {
  Provider: string;
  Model: string;
  Inference?: Inference;
  Fallbacks?: Fallback[];
  [k: string]: unknown;
}

/** `ProfileDefaults`: la inferencia que heredan todos los perfiles. */
export interface ProfileDefaults {
  Inference?: Inference;
  [k: string]: unknown;
}

/**
 * La sección `AITaskAgent:LlmProviders`. El kit escribe siempre `Profiles`, `DefaultProfile` y `ProfileDefaults`; al leer acepta
 * también las claves de `/1` (`Roles`, `DefaultRole`, `RoleDefaults`) como alias (si están las dos, gana la nueva).
 */
export interface Environment {
  Providers: Record<string, Provider>;
  Profiles: Record<string, Profile>;
  DefaultProfile?: string;
  FallbackProviders?: Fallback[];
  ProfileDefaults?: ProfileDefaults;
  [k: string]: unknown;
}

/**
 * `GET /environment`: el `Environment` con los secretos enmascarados y, además de la cabecera `ETag`, la clave `etag` en el cuerpo
 * (la cabecera no es legible desde otro origen si el servidor no expone `ETag` en CORS). Si hay las dos, manda la cabecera.
 */
export type EnvironmentBody = Environment & { etag?: string };

/** `PUT /environment`: igual que el GET, `etag` va en la cabecera y también en el cuerpo. */
export interface SaveEnvironmentBody {
  environment: Environment;
  warnings?: string[];
  etag?: string;
}

export interface ListedModel {
  name: string;
  displayName?: string;
  contextWindow?: number;
  inputPricePerMillion?: number;
  outputPricePerMillion?: number;
  cachedInputPricePerMillion?: number;
}

export interface ProviderModels {
  source: "api" | "cache" | "builtin";
  models: ListedModel[];
}

export interface LlmConfigInfo {
  protocol: string;
  features: { templates: boolean };
}

export interface ValidationResult {
  errors: string[];
  warnings: string[];
}

export interface TemplateInfo {
  name: string;
  size: number;
}

/** Nombres de plantilla: `[A-Za-z0-9._-]{1,80}`, sin `..`. */
export function isValidTemplateName(name: string): boolean {
  return /^[A-Za-z0-9._-]{1,80}$/.test(name) && !name.includes("..");
}
