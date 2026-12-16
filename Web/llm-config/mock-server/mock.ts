// Servidor simulado de llm-config-protocol/1 (sin dependencias): cuatro tipos de servicio con esquemas distintos, entorno y
// plantillas en memoria, máscara de secretos, ETag/If-Match y errores de validación. Sirve a `npm run mock`, a la demo y a los tests.
import type { IncomingMessage, ServerResponse } from "node:http";
import type { Environment, JsonSchema, JsonValue, ListedModel, ServiceType } from "../src/protocol.ts";

type Obj = Record<string, any>; // eslint-disable-line @typescript-eslint/no-explicit-any

const MASK = "********";

const prop = (path: string, extra: JsonSchema = {}): JsonSchema => ({ "x-path": path, ...extra });
const providerOnly: JsonSchema = { "x-scope": ["provider"] };
const providerRole: JsonSchema = { "x-scope": ["provider", "role"] };

/** Los tipos de servicio de ejemplo. El kit no sabe nada de ellos: todo lo que muestra sale de estos esquemas. */
export const mockServiceTypes: ServiceType[] = [
  {
    // Con ApiKey y BaseUrl obligatorias, parámetros tipados y opciones propias.
    name: "openai",
    title: "OpenAI Chat Completions",
    description: "API de chat completions compatible con OpenAI (OpenAI, Groq, LM Studio...).",
    listsModels: true,
    allowsCustomModel: true,
    schema: {
      type: "object",
      required: ["BaseUrl", "ApiKey"],
      properties: {
        BaseUrl: prop("BaseUrl", { type: "string", description: "Endpoint compatible con OpenAI.", ...providerOnly }),
        ApiKey: prop("ApiKey", { type: "string", "x-secret": true, description: "Clave o ${VARIABLE}.", ...providerOnly }),
        Temperature: prop("Inference.Temperature", { type: "number", minimum: 0, maximum: 2, ...providerRole }),
        MaxTokens: prop("Inference.MaxTokens", { type: "integer", minimum: 1, ...providerRole }),
        UseStreaming: prop("Inference.UseStreaming", { type: "boolean", default: true, ...providerRole }),
        reasoning_effort: prop("Inference.Options.reasoning_effort", { type: "string", enum: ["low", "medium", "high"], description: "Esfuerzo de razonamiento.", ...providerRole }),
      },
    },
  },
  {
    // Sin ApiKey ni BaseUrl (lo ejecuta una CLI local) y sin opciones libres; el modelo se elige de una lista cerrada.
    name: "claude-code",
    title: "Claude Code (CLI)",
    description: "Claude Code como programa (claude -p): sin endpoint ni clave API; usa el login del programa instalado.",
    listsModels: true,
    allowsCustomModel: false,
    schema: {
      type: "object",
      additionalProperties: false,
      properties: {
        MaxTokens: prop("Inference.MaxTokens", { type: "integer", minimum: 1, ...providerRole }),
        permission_mode: prop("Inference.Options.permission_mode", { type: "string", enum: ["default", "plan", "acceptEdits"], default: "default", ...providerRole }),
        max_turns: prop("Inference.Options.max_turns", { type: "integer", minimum: 1, description: "Turnos máximos del agente.", ...providerRole }),
      },
    },
  },
  {
    // Con ApiVersion obligatoria además de BaseUrl y ApiKey.
    name: "azure-openai",
    title: "Azure OpenAI Chat Completions",
    description: "Azure OpenAI chat completions. El Model de un rol es el nombre del despliegue.",
    listsModels: false,
    allowsCustomModel: true,
    schema: {
      type: "object",
      required: ["BaseUrl", "ApiKey", "ApiVersion"],
      properties: {
        BaseUrl: prop("BaseUrl", { type: "string", description: "https://<recurso>.openai.azure.com", ...providerOnly }),
        ApiKey: prop("ApiKey", { type: "string", "x-secret": true, ...providerOnly }),
        ApiVersion: prop("ApiVersion", { type: "string", description: "Por ejemplo 2024-10-21.", ...providerOnly }),
        Temperature: prop("Inference.Temperature", { type: "number", minimum: 0, maximum: 2, ...providerRole }),
        Stop: prop("Inference.Stop", { type: "array", items: { type: "string" }, ...providerRole }),
      },
    },
  },
  {
    // BaseUrl con valor por defecto (no obligatoria), sin ApiKey, con listas y números propios.
    name: "ollama",
    // Sin título: el desplegable muestra solo el nombre técnico; la descripción va como ayuda.
    description: "API nativa de Ollama (/api/chat).",
    listsModels: true,
    allowsCustomModel: true,
    schema: {
      type: "object",
      required: ["BaseUrl"],
      properties: {
        BaseUrl: prop("BaseUrl", { type: "string", default: "http://localhost:11434", ...providerOnly }),
        Temperature: prop("Inference.Temperature", { type: "number", minimum: 0, ...providerRole }),
        num_ctx: prop("Inference.Options.num_ctx", { type: "integer", minimum: 256, description: "Tamaño del contexto.", ...providerRole }),
        keep_alive: prop("Inference.Options.keep_alive", { type: "string", description: "Cuánto mantiene el modelo cargado.", ...providerRole }),
      },
    },
  },
];

const modelsOf = (service: string): ListedModel[] => {
  switch (service) {
    case "openai":
      return [
        { name: "gpt-4o", displayName: "GPT-4o", contextWindow: 128000, inputPricePerMillion: 2.5, outputPricePerMillion: 10 },
        { name: "gpt-4o-mini", contextWindow: 128000, inputPricePerMillion: 0.15, outputPricePerMillion: 0.6 },
        { name: "o3-mini", contextWindow: 200000 },
      ];
    case "claude-code":
      return [{ name: "sonnet" }, { name: "opus" }, { name: "haiku" }];
    default:
      return [{ name: "llama3.1:8b", contextWindow: 131072 }, { name: "qwen2.5-coder:7b" }];
  }
};

const initialEnvironment = (): Environment =>
  ({
    Providers: {
      Main: { ServiceType: "openai", BaseUrl: "https://api.openai.com/v1", ApiKey: "sk-demo-secret", Inference: { Temperature: 0.2 }, Models: [{ Name: "gpt-4o", InputPricePerMillion: 2.5, OutputPricePerMillion: 10 }], CircuitBreaker: { FailureThreshold: 3 } },
      Code: { ServiceType: "claude-code" },
    },
    Roles: {
      default: { Provider: "Main", Model: "gpt-4o", SystemPrompt: "planner" },
      coder: { Provider: "Code", Model: "sonnet", Inference: { Options: { permission_mode: "plan" } } },
    },
    DefaultRole: "default",
    RoleDefaults: { Inference: { Temperature: 0.3 } },
    CustomSection: { Note: "una clave que el kit no conoce y debe conservar" },
  }) as unknown as Environment;

export interface MockOptions {
  /** Prefijo de las rutas; por defecto `/api/llm-config`. */
  prefix?: string;
  /** Sin plantillas: `features.templates` es false y las rutas responden 404. */
  templates?: boolean;
  /** Dónde envía el ETag: cabecera y cuerpo (por defecto), solo cabecera, solo cuerpo (cliente de otro origen sin `Expose-Headers`) o en ninguno. */
  etag?: "both" | "header" | "body" | "none";
}

export interface MockHandler {
  (req: IncomingMessage, res: ServerResponse, next?: () => void): void;
  /** Cuerpos recibidos por PUT /environment, en orden. */
  saved: Environment[];
}

const find = (obj: Obj, key: string): [string, unknown] | undefined => Object.entries(obj).find(([k]) => k.toLowerCase() === key.toLowerCase());

/** Validación del servidor: lo obligatorio sale del `required` del esquema de cada tipo de servicio. */
function validate(env: Obj): { errors: string[]; warnings: string[] } {
  const errors: string[] = [];
  const warnings: string[] = [];
  for (const [name, p] of Object.entries((env.Providers ?? {}) as Record<string, Obj>)) {
    const type = mockServiceTypes.find((t) => t.name.toLowerCase() === String(p.ServiceType ?? name).toLowerCase());
    if (!type) {
      errors.push(`El proveedor «${name}» usa un ServiceType desconocido «${String(p.ServiceType ?? name)}».`);
      continue;
    }
    for (const key of type.schema.required ?? []) {
      const def = type.schema.properties?.[key];
      const path = String(def?.["x-path"] ?? key);
      if (def?.default === undefined && !p[path]) errors.push(`El proveedor «${name}» no declara ${path}.`);
    }
  }
  for (const [name, r] of Object.entries((env.Roles ?? {}) as Record<string, Obj>)) {
    if (!(env.Providers as Obj | undefined)?.[r.Provider]) errors.push(`El rol «${name}» referencia el proveedor «${String(r.Provider)}», que no existe.`);
    if (!r.Model) errors.push(`El rol «${name}» no declara Model.`);
  }
  if (env.DefaultRole && Object.keys(env.Roles ?? {}).length > 0 && !(env.Roles as Obj)[env.DefaultRole]) errors.push(`DefaultRole «${String(env.DefaultRole)}» no existe.`);
  if (Object.keys(env.Roles ?? {}).length === 0) warnings.push("No hay roles definidos.");
  return { errors, warnings };
}

export function createMockHandler(options: MockOptions = {}): MockHandler {
  const prefix = (options.prefix ?? "/api/llm-config").replace(/\/+$/, "");
  const templatesOn = options.templates ?? true;
  const etagMode = options.etag ?? "both";
  let env = initialEnvironment() as unknown as Obj;
  let version = 1;
  const templates = new Map<string, string>([["planner", "Eres un planificador.\nDivide el trabajo en pasos pequeños y verificables.\n"]]);

  const mask = (value: Obj): Obj => {
    const copy = JSON.parse(JSON.stringify(value)) as Obj;
    for (const p of Object.values((copy.Providers ?? {}) as Record<string, Obj>)) {
      const key = find(p, "ApiKey");
      if (key && typeof key[1] === "string" && key[1] !== "" && !/^\$\{[^}]+\}$/.test(key[1])) p[key[0]] = MASK;
    }
    return copy;
  };
  /** «********» al guardar significa «conserva el valor guardado». */
  const unmask = (incoming: Obj): Obj => {
    const copy = JSON.parse(JSON.stringify(incoming)) as Obj;
    for (const [name, p] of Object.entries((copy.Providers ?? {}) as Record<string, Obj>)) {
      if (p.ApiKey === MASK) {
        const old = (env.Providers as Obj | undefined)?.[name]?.ApiKey;
        if (typeof old === "string") p.ApiKey = old;
        else delete p.ApiKey;
      }
    }
    return copy;
  };

  const handler = ((req, res, next) => {
    const url = new URL(req.url ?? "/", "http://mock");
    const path = decodeURIComponent(url.pathname);
    const base = path.startsWith(prefix) ? path.slice(prefix.length).replace(/\/+$/, "") : null;
    if (base === null) {
      if (next) return next();
      res.statusCode = 404;
      return void res.end();
    }
    const send = (status: number, body?: unknown, headers: Record<string, string> = {}) => {
      res.statusCode = status;
      if (body !== undefined) res.setHeader("Content-Type", "application/json; charset=utf-8");
      res.setHeader("Access-Control-Allow-Origin", "*");
      res.setHeader("Access-Control-Expose-Headers", "ETag");
      for (const [k, v] of Object.entries(headers)) res.setHeader(k, v);
      res.end(body === undefined ? undefined : JSON.stringify(body));
    };
    const readBody = (): Promise<Obj> =>
      new Promise((resolve, reject) => {
        let data = "";
        req.on("data", (c) => (data += String(c)));
        req.on("end", () => {
          try {
            resolve(data === "" ? {} : (JSON.parse(data) as Obj));
          } catch (e) {
            reject(e);
          }
        });
      });
    const etag = () => `"v${version}"`;
    const etagHeader = (): Record<string, string> => (etagMode === "both" || etagMode === "header" ? { ETag: etag() } : {});
    const method = req.method ?? "GET";

    void (async () => {
      try {
        if (method === "OPTIONS") {
          return send(204, undefined, { "Access-Control-Allow-Methods": "GET,POST,PUT,DELETE", "Access-Control-Allow-Headers": "Content-Type,If-Match" });
        }
        if (base === "" && method === "GET") return send(200, { protocol: "llm-config-protocol/1", features: { templates: templatesOn } });
        if (base === "/service-types" && method === "GET") return send(200, [...mockServiceTypes].sort((a, b) => a.name.localeCompare(b.name)));
        if (base === "/environment" && method === "GET") return send(200, etagMode === "both" || etagMode === "body" ? { ...mask(env), etag: etag() } : mask(env), etagHeader());
        if (base === "/environment/validate" && method === "POST") return send(200, validate(unmask(await readBody())));
        if (base === "/environment" && method === "PUT") {
          const ifMatch = req.headers["if-match"];
          if (ifMatch && ifMatch !== etag()) return send(409, { error: "La configuración cambió en el servidor." });
          const incoming = unmask(await readBody());
          const result = validate(incoming);
          if (result.errors.length > 0) return send(400, { error: "Configuración no válida.", errors: result.errors });
          env = incoming;
          version++;
          (handler as MockHandler).saved.push(incoming as unknown as Environment);
          return send(200, { environment: mask(env), warnings: result.warnings, ...(etagMode === "both" || etagMode === "body" ? { etag: etag() } : {}) }, etagHeader());
        }
        if (base === "/providers/models" && method === "POST") {
          const body = await readBody();
          const p = (body.provider ?? {}) as Obj;
          const service = String(p.ServiceType ?? body.name).toLowerCase();
          const type = mockServiceTypes.find((t) => t.name === service);
          if (!type?.listsModels) return send(400, { error: "Este servicio no permite listar modelos.", code: "models_not_supported" });
          if (service === "openai" && !p.ApiKey) return send(400, { error: "Falta la clave API.", code: "models_no_key" });
          if (service === "ollama" && String(p.BaseUrl ?? "").includes("down")) return send(400, { error: "No se pudo conectar con el servidor.", code: "models_unreachable" });
          return send(200, { source: service === "claude-code" ? "builtin" : "api", models: modelsOf(service) });
        }
        const m = /^\/templates(?:\/([^/]+))?$/.exec(base);
        if (m) {
          if (!templatesOn) return send(404, { error: "Plantillas no disponibles." });
          const name = m[1];
          if (name === undefined && method === "GET") return send(200, [...templates].map(([n, t]) => ({ name: n, size: t.length })));
          if (name !== undefined) {
            if (!/^[A-Za-z0-9._-]{1,80}$/.test(name) || name.includes("..")) return send(400, { error: "Nombre de plantilla no válido." });
            if (method === "GET") return templates.has(name) ? send(200, { name, text: templates.get(name) }) : send(404, { error: "No existe." });
            if (method === "PUT") {
              const text = String((await readBody()).text ?? "");
              templates.set(name, text);
              return send(200, { name, size: text.length });
            }
            if (method === "DELETE") return templates.delete(name) ? send(204) : send(404, { error: "No existe." });
          }
        }
        return send(404, { error: "Ruta desconocida." });
      } catch (e) {
        send(400, { error: e instanceof Error ? e.message : String(e) });
      }
    })();
  }) as MockHandler;
  handler.saved = [];
  return handler;
}

export type { JsonValue };
