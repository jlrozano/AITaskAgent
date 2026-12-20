// Servidor simulado de llm-config-protocol/2 (sin dependencias): cuatro tipos de servicio con esquemas distintos, entorno y
// plantillas en memoria, máscara de secretos, ETag/If-Match, errores de validación y la migración de las claves de /1 (`Roles`,
// `DefaultRole`, `RoleDefaults`) como `LlmEnvironmentMigrator` en el servidor .NET. Sirve a `npm run mock`, a la demo y a los tests.
import type { IncomingMessage, ServerResponse } from "node:http";
import { PROTOCOL, type Environment, type JsonSchema, type JsonValue, type ListedModel, type ServiceType } from "../src/protocol.ts";

type Obj = Record<string, any>; // eslint-disable-line @typescript-eslint/no-explicit-any

const MASK = "********";

const prop = (path: string, extra: JsonSchema = {}): JsonSchema => ({ "x-path": path, ...extra });
const providerOnly: JsonSchema = { "x-scope": ["provider"] };
const providerProfile: JsonSchema = { "x-scope": ["provider", "profile"] };
// Un servicio de antes de /2 que aún dice `role`: el kit lo lee como `profile`.
const providerRoleLegacy: JsonSchema = { "x-scope": ["provider", "role"] };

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
        Temperature: prop("Inference.Temperature", { type: "number", minimum: 0, maximum: 2, ...providerProfile }),
        MaxTokens: prop("Inference.MaxTokens", { type: "integer", minimum: 1, ...providerProfile }),
        UseStreaming: prop("Inference.UseStreaming", { type: "boolean", default: true, ...providerProfile }),
        reasoning_effort: prop("Inference.Options.reasoning_effort", { type: "string", enum: ["low", "medium", "high"], description: "Esfuerzo de razonamiento.", ...providerProfile }),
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
        MaxTokens: prop("Inference.MaxTokens", { type: "integer", minimum: 1, ...providerProfile }),
        permission_mode: prop("Inference.Options.permission_mode", { type: "string", enum: ["default", "plan", "acceptEdits"], default: "default", ...providerProfile }),
        max_turns: prop("Inference.Options.max_turns", { type: "integer", minimum: 1, description: "Turnos máximos del agente.", ...providerProfile }),
      },
    },
  },
  {
    // Con ApiVersion obligatoria además de BaseUrl y ApiKey.
    name: "azure-openai",
    title: "Azure OpenAI Chat Completions",
    description: "Azure OpenAI chat completions. El Model de un perfil es el nombre del despliegue.",
    listsModels: false,
    allowsCustomModel: true,
    schema: {
      type: "object",
      required: ["BaseUrl", "ApiKey", "ApiVersion"],
      properties: {
        BaseUrl: prop("BaseUrl", { type: "string", description: "https://<recurso>.openai.azure.com", ...providerOnly }),
        ApiKey: prop("ApiKey", { type: "string", "x-secret": true, ...providerOnly }),
        ApiVersion: prop("ApiVersion", { type: "string", description: "Por ejemplo 2024-10-21.", ...providerOnly }),
        Temperature: prop("Inference.Temperature", { type: "number", minimum: 0, maximum: 2, ...providerProfile }),
        Stop: prop("Inference.Stop", { type: "array", items: { type: "string" }, ...providerProfile }),
      },
    },
  },
  {
    // BaseUrl con valor por defecto (no obligatoria), sin ApiKey, con listas y números propios; su esquema aún dice `x-scope: "role"` (de /1).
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
        Temperature: prop("Inference.Temperature", { type: "number", minimum: 0, ...providerRoleLegacy }),
        num_ctx: prop("Inference.Options.num_ctx", { type: "integer", minimum: 256, description: "Tamaño del contexto.", ...providerRoleLegacy }),
        keep_alive: prop("Inference.Options.keep_alive", { type: "string", description: "Cuánto mantiene el modelo cargado.", ...providerRoleLegacy }),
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

/**
 * El «fichero» de partida, escrito aún con las claves de /1 (`Roles`, `DefaultRole`, `RoleDefaults`) y un `SystemPrompt` en un
 * perfil, como un llm.json de antes de 0.1: `GET /environment` lo devuelve migrado y el primer guardado lo deja con las claves de /2.
 */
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

/** Claves de /1 y su nombre en /2, en el orden en que las migra `LlmEnvironmentMigrator`. */
const RENAMES: readonly (readonly [string, string])[] = [
  ["Roles", "Profiles"],
  ["DefaultRole", "DefaultProfile"],
  ["RoleDefaults", "ProfileDefaults"],
];

/**
 * Migra en el sitio las claves de /1 (sin distinguir mayúsculas), conservando el orden; si están las dos, quita la antigua. Devuelve
 * las notas que el servidor pone al principio de `warnings` (claves descartadas y `SystemPrompt`/`Skills` que un perfil ignora).
 */
export function migrateEnvironment(env: Obj): string[] {
  const notes: string[] = [];
  for (const [former, current] of RENAMES) {
    const old = find(env, former);
    if (!old) continue;
    const now = find(env, current);
    if (now) {
      delete env[old[0]];
      notes.push(`'${old[0]}' was removed: '${now[0]}' is also present and is the one the startup uses.`);
    } else {
      const entries = Object.entries(env);
      for (const k of Object.keys(env)) delete env[k];
      for (const [k, v] of entries) env[k === old[0] ? current : k] = v;
    }
  }
  const profiles = find(env, "Profiles")?.[1];
  if (profiles && typeof profiles === "object" && !Array.isArray(profiles)) {
    for (const [name, entry] of Object.entries(profiles as Record<string, Obj>)) {
      if (!entry || typeof entry !== "object") continue;
      for (const field of ["SystemPrompt", "Skills"]) {
        const hit = find(entry, field);
        if (hit && hit[1] !== null) notes.push(`Profiles:${name}:${hit[0]} is kept but ignored: a profile has no ${field.toLowerCase()}. Move it to an agent definition (agents/<name>.md) that uses profile '${name}'.`);
      }
    }
  }
  return notes;
}

export interface MockOptions {
  /** Prefijo de las rutas; por defecto `/api/llm-config`. */
  prefix?: string;
  /** Sin plantillas: `features.templates` es false y las rutas responden 404. */
  templates?: boolean;
  /** Dónde envía el ETag: cabecera y cuerpo (por defecto), solo cabecera, solo cuerpo (cliente de otro origen sin `Expose-Headers`) o en ninguno. */
  etag?: "both" | "header" | "body" | "none";
  /** Protocolo que anuncia `GET /` (por defecto el del kit): sirve para probar un servidor de otra versión. */
  protocol?: string;
}

export interface MockHandler {
  (req: IncomingMessage, res: ServerResponse, next?: () => void): void;
  /** Lo guardado por cada PUT /environment aceptado, en orden (migrado y con los secretos restaurados). */
  saved: Environment[];
  /** Los cuerpos de esos mismos PUT tal como los envió el cliente (antes de migrarlos y de restaurar secretos). */
  received: Environment[];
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
  for (const [name, r] of Object.entries((env.Profiles ?? {}) as Record<string, Obj>)) {
    if (!(env.Providers as Obj | undefined)?.[r.Provider]) errors.push(`LLM profile '${name}' references provider '${String(r.Provider)}', which is not configured.`);
    if (!r.Model) errors.push(`LLM profile '${name}' does not declare a Model.`);
  }
  if (env.DefaultProfile && Object.keys(env.Profiles ?? {}).length > 0 && !(env.Profiles as Obj)[env.DefaultProfile]) errors.push(`Default LLM profile '${String(env.DefaultProfile)}' is not configured.`);
  if (Object.keys(env.Profiles ?? {}).length === 0) warnings.push("No hay perfiles definidos.");
  return { errors, warnings };
}

export function createMockHandler(options: MockOptions = {}): MockHandler {
  const prefix = (options.prefix ?? "/api/llm-config").replace(/\/+$/, "");
  const templatesOn = options.templates ?? true;
  const etagMode = options.etag ?? "both";
  const protocol = options.protocol ?? PROTOCOL;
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
        if (base === "" && method === "GET") return send(200, { protocol, features: { templates: templatesOn } });
        if (base === "/service-types" && method === "GET") return send(200, [...mockServiceTypes].sort((a, b) => a.name.localeCompare(b.name)));
        if (base === "/environment" && method === "GET") {
          // Se muestra migrado aunque el «fichero» diga Roles; el fichero no cambia hasta que se guarda.
          const view = mask(env);
          migrateEnvironment(view);
          return send(200, etagMode === "both" || etagMode === "body" ? { ...view, etag: etag() } : view, etagHeader());
        }
        if (base === "/environment/validate" && method === "POST") {
          const incoming = await readBody();
          const notes = migrateEnvironment(incoming);
          const result = validate(unmask(incoming));
          return send(200, { errors: result.errors, warnings: [...notes, ...result.warnings] });
        }
        if (base === "/environment" && method === "PUT") {
          const ifMatch = req.headers["if-match"];
          if (ifMatch && ifMatch !== etag()) return send(409, { error: "La configuración cambió en el servidor." });
          const received = await readBody();
          const asSent = JSON.parse(JSON.stringify(received)) as Environment;
          // Se guarda siempre con las claves de /2, aunque el cliente envíe las de /1.
          const notes = migrateEnvironment(received);
          const incoming = unmask(received);
          const result = validate(incoming);
          if (result.errors.length > 0) return send(400, { error: "Configuración no válida.", errors: result.errors });
          env = incoming;
          version++;
          (handler as MockHandler).saved.push(incoming as unknown as Environment);
          (handler as MockHandler).received.push(asSent);
          return send(200, { environment: mask(env), warnings: [...notes, ...result.warnings], ...(etagMode === "both" || etagMode === "body" ? { etag: etag() } : {}) }, etagHeader());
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
  handler.received = [];
  return handler;
}

export type { JsonValue };
