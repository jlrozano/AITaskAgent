// Modelo interno de edición del entorno. No conoce los nombres de las claves del fichero (eso es de
// environmentMapping.ts): aquí todo es camelCase y las listas son arrays con `uid` estable para los formularios.
import type { JsonValue } from '../../../api/types';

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
  /** Espera máxima al siguiente fragmento de una respuesta en streaming (segundos; 0 lo desactiva). */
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
  /** `${VARIABLE}`, vacío, el centinela (si `apiKeyMasked`: hay una clave guardada) o lo que se está tecleando. */
  apiKey: string;
  apiKeyMasked: boolean;
  inference: InferenceModel;
  models: ModelRow[];
  extra: Record<string, JsonValue>;
}

export interface FallbackRow {
  provider: string;
  model: string;
  extra: Record<string, JsonValue>;
}

export interface ProfileModel {
  uid: string;
  name: string;
  provider: string;
  model: string;
  inference: InferenceModel;
  fallbacks: FallbackRow[];
  /** Claves que el editor no conoce, entre ellas `SystemPrompt`/`Skills` de una configuración antigua: se conservan tal cual. */
  extra: Record<string, JsonValue>;
}

/** Tipos de almacén: contexto = memory | file; conversación = memory | file | yaml. */
export type StoreType = 'memory' | 'file' | 'yaml';

export interface StoreModel {
  type: string;
  /** Obligatoria si `type` no es `memory`; relativa = contra el workspace. */
  directory: string;
  extra: Record<string, JsonValue>;
}

export interface StorageModel {
  context: StoreModel;
  conversation: StoreModel;
  extra: Record<string, JsonValue>;
}

export interface FileToolsModel {
  enabled: boolean;
  /** Vacío = carpeta desde la que se ejecuta el servidor. */
  rootDirectory: string;
  additionalDirectories: string[];
  extra: Record<string, JsonValue>;
}

/** Variable de entorno o cabecera de un servidor MCP: el valor es un secreto (como la clave API). */
export interface SecretRow {
  uid: string;
  key: string;
  /** `${VARIABLE}`, vacío, el centinela (si `masked`) o lo que se está tecleando. */
  value: string;
  masked: boolean;
}

export interface McpServerModel {
  uid: string;
  name: string;
  transport: string;
  command: string;
  arguments: string[];
  workingDirectory: string;
  url: string;
  timeoutSeconds?: number;
  environment: SecretRow[];
  headers: SecretRow[];
  extra: Record<string, JsonValue>;
}

/**
 * Límites de tiempo en segundos (sección `Timeouts`). Vacío = el valor por defecto del diseñador. Los números se guardan tal cual
 * se teclean (aunque no valgan) para que la validación los señale; al escribir solo van los que están definidos.
 */
export interface TimeoutsModel {
  /** Todo el proceso (`DefaultWorkflowTimeout`). */
  workflow?: number;
  /** Un step sin valor más específico (`DefaultStepTimeout`). */
  step?: number;
  /** Una llamada a una herramienta (`DefaultToolTimeout`); vacío = sin límite. */
  tool?: number;
  /** Por tipo de step (tag → segundos). Incluye tags que el catálogo no conoce: se conservan. */
  steps: Record<string, number | undefined>;
  extra: Record<string, JsonValue>;
}

/** `ProfileDefaults`: la inferencia que heredan todos los perfiles. Sin proveedor ni modelo. */
export interface ProfileDefaultsModel {
  inference: InferenceModel;
  /** Claves de `ProfileDefaults` que el editor no conoce: se conservan tal cual. */
  extra: Record<string, JsonValue>;
}

export interface EnvModel {
  providers: ProviderModel[];
  profiles: ProfileModel[];
  defaultProfile: string;
  fallbackProviders: FallbackRow[];
  profileDefaults: ProfileDefaultsModel;
  storage: StorageModel;
  fileTools: FileToolsModel;
  mcp: McpServerModel[];
  timeouts: TimeoutsModel;
  extra: Record<string, JsonValue>;
}
