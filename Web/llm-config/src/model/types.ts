// Modelo interno de edición. No conoce los nombres de las claves del servidor (eso es de environmentMapping.ts): aquí todo es
// camelCase y las listas son arrays con `uid` estable para los formularios. Lo que el kit no conoce va en `extra`.
import type { JsonValue } from "../protocol.ts";

export interface OptionRow {
  key: string;
  /** Texto: se interpreta como JSON si lo es y, si no, como cadena. */
  value: string;
}

export interface InferenceModel {
  temperature?: number;
  topP?: number;
  maxTokens?: number;
  useStreaming?: boolean;
  jsonSupport?: boolean;
  stop: string[];
  requestTimeoutSeconds?: number;
  streamingInactivityTimeoutSeconds?: number;
  options: OptionRow[];
  /** Claves que el editor no conoce: se conservan tal cual. */
  extra: Record<string, JsonValue>;
}

export interface ModelRow {
  name: string;
  inputPrice?: number;
  outputPrice?: number;
  cachedInputPrice?: number;
  extra: Record<string, JsonValue>;
}

export interface ProviderModel {
  uid: string;
  name: string;
  serviceType: string;
  baseUrl: string;
  apiVersion: string;
  /** `${VARIABLE}`, vacío, la máscara (hay una clave guardada) o lo que se está tecleando. */
  apiKey: string;
  inference: InferenceModel;
  models: ModelRow[];
  extra: Record<string, JsonValue>;
}

export interface FallbackRow {
  provider: string;
  model: string;
  extra: Record<string, JsonValue>;
}

export interface RoleModel {
  uid: string;
  name: string;
  provider: string;
  model: string;
  /** Nombre de plantilla o texto. */
  systemPrompt: string;
  inference: InferenceModel;
  fallbacks: FallbackRow[];
  extra: Record<string, JsonValue>;
}

/** `RoleDefaults`: la inferencia que heredan todos los roles. Sin proveedor ni modelo. */
export interface RoleDefaultsModel {
  inference: InferenceModel;
  extra: Record<string, JsonValue>;
}

export interface EnvModel {
  providers: ProviderModel[];
  roles: RoleModel[];
  defaultRole: string;
  fallbackProviders: FallbackRow[];
  roleDefaults: RoleDefaultsModel;
  extra: Record<string, JsonValue>;
}
