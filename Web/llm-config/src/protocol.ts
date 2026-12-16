// Tipos de llm-config-protocol/1 (schema/llm-config-protocol.md). El documento manda sobre este fichero.
// La configuración viaja en el formato del framework (sección AITaskAgent:LlmProviders, claves en PascalCase); lo que el kit
// no conoce se conserva tal cual al leer y al guardar.

export type JsonValue = string | number | boolean | null | JsonValue[] | { [k: string]: JsonValue };

export const PROTOCOL = "llm-config-protocol/1";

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
  /** `provider`, `role` y/o `step`. */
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
  ServiceType: string;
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

export interface Role {
  Provider: string;
  Model: string;
  SystemPrompt?: string;
  Inference?: Inference;
  Fallbacks?: Fallback[];
  [k: string]: unknown;
}

export interface Environment {
  Providers: Record<string, Provider>;
  Roles: Record<string, Role>;
  DefaultRole?: string;
  FallbackProviders?: Fallback[];
  RoleDefaults?: { Inference?: Inference; [k: string]: unknown };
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
