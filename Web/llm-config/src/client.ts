// Cliente de llm-config-protocol/1. `LlmConfigClient` es lo único que el editor necesita del servidor; `createHttpClient` lo
// implementa sobre fetch. Un anfitrión puede sustituirlo por cualquier otra cosa (un mock, IPC...).
import type { Environment, EnvironmentBody, LlmConfigInfo, Provider, ProviderModels, SaveEnvironmentBody, ServiceType, TemplateInfo, ValidationResult } from "./protocol.ts";

export interface EnvironmentResult {
  environment: Environment;
  /** `ETag` de GET /environment (cabecera o, si falta, clave `etag` del cuerpo): se devuelve al guardar (`If-Match`). Sin él no hay control de conflictos. */
  etag?: string;
}

export interface SaveResult {
  environment: Environment;
  warnings: string[];
  /** Si el servidor lo envía en la respuesta del guardado (cabecera o clave `etag` del cuerpo). */
  etag?: string;
}

export interface TemplatesClient {
  list(): Promise<TemplateInfo[]>;
  get(name: string): Promise<{ name: string; text: string }>;
  save(name: string, text: string): Promise<TemplateInfo>;
  remove(name: string): Promise<void>;
}

export interface LlmConfigClient {
  getInfo(): Promise<LlmConfigInfo>;
  getServiceTypes(): Promise<ServiceType[]>;
  getEnvironment(): Promise<EnvironmentResult>;
  saveEnvironment(environment: Environment, etag?: string): Promise<SaveResult>;
  validate(environment: Environment): Promise<ValidationResult>;
  /** `provider` es el del formulario (aunque no esté guardado); con `ApiKey` enmascarada el servidor usa la guardada de `name`. */
  listModels(name: string, provider: Provider): Promise<ProviderModels>;
  /** Opcional: sin él no hay pestaña de plantillas. */
  templates?: TemplatesClient;
}

/** Error de un recurso: `status` HTTP, `errors` (validación) y `code` (p. ej. `models_unreachable`). */
export class LlmConfigError extends Error {
  readonly status: number;
  readonly errors: string[];
  readonly code?: string;
  constructor(message: string, status: number, errors: string[] = [], code?: string) {
    super(message);
    this.name = "LlmConfigError";
    this.status = status;
    this.errors = errors;
    this.code = code;
  }
}

export interface HttpClientOptions {
  /** URL base sin barra final, p. ej. `/api/llm-config`. */
  baseUrl: string;
  /** Cabeceras fijas (autenticación del anfitrión). */
  headers?: Record<string, string>;
  fetch?: typeof fetch;
}

export function createHttpClient(options: HttpClientOptions): LlmConfigClient {
  const base = options.baseUrl.replace(/\/+$/, "");
  const doFetch = (input: string, init?: RequestInit): Promise<Response> => (options.fetch ?? globalThis.fetch.bind(globalThis))(input, init);

  async function request(path: string, method: string, body?: unknown, extra?: Record<string, string>): Promise<Response> {
    const headers: Record<string, string> = { Accept: "application/json", ...options.headers, ...extra };
    if (body !== undefined) headers["Content-Type"] = "application/json";
    const res = await doFetch(`${base}${path}`, { method, headers, body: body === undefined ? undefined : JSON.stringify(body) });
    if (res.ok) return res;
    let message = `${res.status} ${res.statusText}`.trim();
    let errors: string[] = [];
    let code: string | undefined;
    try {
      const data = (await res.json()) as { error?: unknown; errors?: unknown; code?: unknown };
      if (typeof data.error === "string") message = data.error;
      if (Array.isArray(data.errors)) errors = data.errors.filter((e): e is string => typeof e === "string");
      if (typeof data.code === "string") code = data.code;
    } catch {
      /* sin cuerpo JSON: vale el texto del estado */
    }
    throw new LlmConfigError(message, res.status, errors, code);
  }
  const json = async <T>(path: string, method = "GET", body?: unknown, extra?: Record<string, string>): Promise<{ data: T; res: Response }> => {
    const res = await request(path, method, body, extra);
    return { data: (await res.json()) as T, res };
  };

  const templates: TemplatesClient = {
    list: async () => (await json<TemplateInfo[]>("/templates")).data,
    get: async (name) => (await json<{ name: string; text: string }>(`/templates/${encodeURIComponent(name)}`)).data,
    save: async (name, text) => (await json<TemplateInfo>(`/templates/${encodeURIComponent(name)}`, "PUT", { text })).data,
    remove: async (name) => {
      await request(`/templates/${encodeURIComponent(name)}`, "DELETE");
    },
  };

  return {
    getInfo: async () => (await json<LlmConfigInfo>("")).data,
    getServiceTypes: async () => (await json<ServiceType[]>("/service-types")).data,
    getEnvironment: async () => {
      const { data, res } = await json<EnvironmentBody>("/environment");
      // `etag` es del protocolo, no de la configuración: no debe llegar al editor como una clave más (acabaría en «extra» y se guardaría).
      const { etag: bodyEtag, ...environment } = data;
      return { environment: environment as Environment, etag: res.headers.get("ETag") ?? (typeof bodyEtag === "string" ? bodyEtag : undefined) };
    },
    saveEnvironment: async (environment, etag) => {
      const { data, res } = await json<SaveEnvironmentBody>("/environment", "PUT", environment, etag ? { "If-Match": etag } : undefined);
      return { environment: data.environment, warnings: data.warnings ?? [], etag: res.headers.get("ETag") ?? (typeof data.etag === "string" ? data.etag : undefined) };
    },
    validate: async (environment) => {
      const { data } = await json<Partial<ValidationResult>>("/environment/validate", "POST", environment);
      return { errors: data.errors ?? [], warnings: data.warnings ?? [] };
    },
    listModels: async (name, provider) => (await json<ProviderModels>("/providers/models", "POST", { name, provider })).data,
    templates,
  };
}

export const errorText = (e: unknown): string => (e instanceof Error ? e.message : String(e));
