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

/**
 * Una entrada de `Profiles`: proveedor, modelo, inferencia y fallbacks. Un perfil no tiene `SystemPrompt` ni `Skills` (son de un
 * agente): si el entorno los trae, quedan en `extra` y vuelven al JSON tal cual, sin editarse.
 */
export interface ProfileModel {
  uid: string;
  name: string;
  provider: string;
  model: string;
  inference: InferenceModel;
  fallbacks: FallbackRow[];
  extra: Record<string, JsonValue>;
}

/** `ProfileDefaults`: la inferencia que heredan todos los perfiles. Sin proveedor ni modelo. */
export interface ProfileDefaultsModel {
  inference: InferenceModel;
  extra: Record<string, JsonValue>;
}

export interface EnvModel {
  providers: ProviderModel[];
  profiles: ProfileModel[];
  defaultProfile: string;
  fallbackProviders: FallbackRow[];
  profileDefaults: ProfileDefaultsModel;
  extra: Record<string, JsonValue>;
}
