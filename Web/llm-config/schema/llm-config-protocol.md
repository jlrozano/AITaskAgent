# llm-config-protocol/2

Contrato entre el kit React `@jlrozano/aitaskagent-llm-config` (`Web/llm-config`) y cualquier servidor que lo implemente.
La implementación de referencia en .NET es `AITaskAgent.Extensions.Llm.AspNetCore` (`MapLlmConfigEndpoints`).
Estado: borrador del 2026-12-19 (`/1` era del 2026-12-14). Este documento manda sobre lo que digan el kit o el servidor.

## Cambios respecto a /1

`/2` cambia el rol por el **perfil**: una entrada de configuración con proveedor, modelo, inferencia y fallbacks, sin
`SystemPrompt` ni `Skills` (las instrucciones son de un agente, `agents/<nombre>.md`, que usa un perfil).

| /1 | /2 |
|---|---|
| `GET /` → `protocol: "llm-config-protocol/1"` | `protocol: "llm-config-protocol/2"` |
| `Roles` | `Profiles` |
| `DefaultRole` | `DefaultProfile` |
| `RoleDefaults` | `ProfileDefaults` |
| entrada de `Roles` con `SystemPrompt`/`Skills` | entrada de `Profiles` sin ellos (si llegan, se conservan e ignoran) |
| `x-scope: "role"` | `x-scope: "profile"` |
| `Empty()` = `{ Providers: {}, Roles: {} }` | `{ Providers: {}, Profiles: {} }` |

Migración, que hace el servidor (`LlmEnvironmentMigrator.Migrate` en .NET) y no el cliente:

- **Lectura** (`GET /environment`): el entorno se devuelve migrado a las claves de `/2` aunque el fichero guardado diga
  `Roles`; el fichero no cambia hasta el siguiente guardado.
- **Escritura** (`PUT /environment`) y **validación** (`POST /environment/validate`): se aceptan las claves de `/1` y se
  migran antes de validar y de guardar; se guarda siempre con las de `/2`. Las notas de la migración van **al principio** de
  `warnings`.
- La migración renombra en el sitio sin distinguir mayúsculas y conserva el orden de las claves. Si están la antigua y la nueva,
  gana la nueva y la antigua se elimina con una nota (`'Roles' was removed: 'Profiles' is also present...`). Un `SystemPrompt`
  o `Skills` dentro de un perfil se deja donde está, con una nota (`Profiles:x:SystemPrompt is kept but ignored...`): el
  framework lo ignora; para usarlo hay que pasarlo a un agente.
- `x-scope: "role"` en un esquema se lee como `"profile"` (`LlmProviderSchema.ScopesOf` en .NET; el kit hace lo mismo).
- Hasta 1.0, el framework también lee `Roles`/`DefaultRole`/`RoleDefaults` directamente de la configuración, con aviso.

Compatibilidad entre versiones:

- Un **cliente `/2`** lee las claves de `/1` como alias (por si un servidor o un fichero se las da) y escribe siempre las de
  `/2`. Frente a un **servidor `/1`** (lo anuncia `GET /`) **no carga el editor**: lo que escribiría (`Profiles`) el servidor
  no lo entiende y guardarlo perdería la configuración. Frente a un servidor de una versión posterior, o que anuncia un
  protocolo desconocido, carga con un aviso.
- Un **cliente `/1`** frente a un servidor `/2` puede guardar: el servidor migra lo que recibe. Lo que lee ya viene con
  `Profiles`, que un cliente `/1` no conoce y conserva como clave desconocida; no ve los perfiles como roles.

## Principios

- **El servidor no tiene lista propia de proveedores.** Los tipos de servicio salen de los `ILlmService` registrados en DI,
  y cada uno se describe con `ILlmService.Describe()` (esquema, `CanListModels`, `AllowsCustomModel`). Un proveedor nuevo
  aparece en la pantalla con solo registrarlo.
- **La configuración viaja en el formato del framework**: el objeto de la sección `AITaskAgent:LlmProviders`
  (`Providers`, `Profiles`, `DefaultProfile`, `FallbackProviders`, `ProfileDefaults`), con las claves en PascalCase.
  El servidor no inventa un formato intermedio. Las claves que no conoce se conservan tal cual al leer y al guardar.
- **Secretos.** Una propiedad es secreta cuando su esquema lleva `x-secret: true` (por ejemplo `ApiKey`). El servidor
  nunca devuelve el valor literal de un secreto: devuelve `"********"`. Al guardar, `"********"` significa «conserva el valor
  guardado». Una referencia `${VARIABLE}` no es secreta y se devuelve tal cual.
- **Precedencia de la inferencia** (decisión del usuario, 2026-12-14): gana lo más específico. Inference del proveedor <
  `ProfileDefaults.Inference` < Inference del perfil. Solo se aplican las claves que admite el esquema del proveedor del perfil. La fusión es clave a clave: un valor del nivel más específico sustituye al del inferior, pero una lista (p. ej. `Stop`) se une con la del nivel inferior en lugar de sustituirla (comprobado en `LlmServiceCollectionExtensions` / `LlmProviderSchemaBinder.WithProfileDefaults`).
- **Razonamiento.** Como mucho una propiedad del esquema de cada servicio lleva `x-reasoning` (`LlmProviderSchema.MarkReasoning`):
  es la opción que controla cuánto razona el modelo con ese servicio (`reasoning_effort` en OpenAI y Azure, `Effort` en claude-code,
  `EnableThinking` en Gemini, `think` en Ollama). Su valor es `true` o la lista de niveles sugeridos, de menos a más; si el
  conjunto es cerrado, la propiedad trae además `enum`. Un booleano sin lista ofrece `false` y `true`. El servidor no añade nada:
  la marca llega dentro de `schema` en `GET /service-types`, y el kit la muestra destacada («Razonamiento») en el proveedor, en
  «Por defecto (todos los perfiles)» y en el perfil, con lo que se hereda según la precedencia de arriba. Un anfitrión puede usarla también
  para cambiar el razonamiento de un turno sin tocar la configuración (lo hace `Samples/KitsDemo`).
- **Lo obligatorio lo declara cada proveedor** en el `required` de su esquema. Ni el kit ni el servidor añaden reglas por
  tipo de servicio.

## Recursos

Las rutas son relativas al prefijo que elija el anfitrión (por defecto `/api/llm-config`). Todo es JSON (UTF-8).
Los errores son `{ "error": string, "errors"?: string[] }` con 400 (validación), 404 (no existe) o 409 (conflicto).

| Método y ruta | Cuerpo | Respuesta |
|---|---|---|
| `GET /` | | `{ protocol: "llm-config-protocol/2", features: { templates: boolean } }` |
| `GET /service-types` | | `ServiceType[]`, ordenados por `name` |
| `GET /environment` | | `Environment` migrado a las claves de `/2`, con los secretos enmascarados, más el `ETag` en la cabecera y en la clave reservada `etag` del cuerpo |
| `PUT /environment` | `Environment` (acepta las claves de `/1`; cabecera `If-Match` opcional) | `{ environment: Environment, warnings: string[], etag: string }` (con el mismo `ETag` también en la cabecera; las notas de migración al principio de `warnings`) o 400 con `errors`, o 409 si `If-Match` no coincide |
| `POST /environment/validate` | `Environment` (acepta las claves de `/1`) | `{ errors: string[], warnings: string[] }` (notas de migración al principio de `warnings`), no guarda nada |
| `POST /providers/models` | `{ name: string, provider: Provider }` | `ProviderModels` o 400 `{ error, code }` |
| `GET /templates` | | `{ name: string, size: number }[]`. Solo si `features.templates` |
| `GET /templates/{name}` | | `{ name, text }` |
| `PUT /templates/{name}` | `{ text }` | `{ name, size }` |
| `DELETE /templates/{name}` | | 204 |

`POST /providers/models` recibe el proveedor tal como está en el formulario, aunque no se haya guardado, para poder listar
modelos mientras se rellena. Si `provider.ApiKey` es `"********"`, el servidor usa la clave guardada del proveedor `name`, pero solo si el proveedor guardado apunta al mismo sitio: la `BaseUrl` (expandida) y el tipo de servicio resuelto deben coincidir con los guardados. Si no, responde 400 `models_no_key` («cambiaste la URL o el servicio: vuelve a introducir la clave»); una clave guardada nunca viaja a un destino que el usuario no ha guardado. Las referencias `${VARIABLE}` (solo `\w+`) se expanden únicamente si el valor es idéntico al guardado del mismo proveedor y propiedad, o si el anfitrión permite la variable (`LlmConfigOptions.ExpandableVariables`); en cualquier otro caso, y si la variable no existe, se dejan literales como hace el framework.
El código de error es el de `LlmModelListException` (`models_not_supported`, `models_no_key`, `models_bad_config`,
`models_unauthorized`, `models_unreachable`, `models_failed`).

Nombres de plantilla: `[A-Za-z0-9._-]{1,80}`, sin `..`. El almacenamiento es del anfitrión (`ILlmTemplateStore`; por
defecto, una carpeta de ficheros de texto compatible con `FileTemplateProvider`). Son plantillas de prompt que cargan por su
nombre los steps que trabajan con plantillas; un perfil no las usa (no tiene `SystemPrompt`).

## Tipos

```ts
type JsonValue = string | number | boolean | null | JsonValue[] | { [k: string]: JsonValue };

interface ServiceType {
  name: string;               // ILlmService.Name, el valor de ServiceType
  title?: string;             // opcional: Describe().Schema.Title, nombre corto y legible («OpenAI Responses»); falta si el servicio no lo declara
  description?: string;       // opcional: Describe().Schema.Description, qué es el servicio; falta si está vacía
  listsModels: boolean;       // Describe().CanListModels
  allowsCustomModel: boolean; // Describe().AllowsCustomModel
  schema: JsonSchema;         // Describe().Schema: plano, cada propiedad con x-path, x-scope (provider|profile|step; "role" se lee como "profile"), x-secret y x-reasoning opcionales
}

interface Environment {
  Providers: Record<string, Provider>;
  Profiles: Record<string, Profile>;
  DefaultProfile?: string;
  FallbackProviders?: { Provider: string; Model: string }[];
  ProfileDefaults?: { Inference?: Inference; [k: string]: JsonValue | Inference | undefined };
  [k: string]: unknown;       // otras claves de la sección: se conservan
  // Claves de /1 (Roles, DefaultRole, RoleDefaults): el servidor las acepta en PUT y validate y las migra; nunca las devuelve.
}

interface Provider { ServiceType?: string; BaseUrl?: string; ApiKey?: string; ApiVersion?: string; Models?: ModelSettings[]; Inference?: Inference; CircuitBreaker?: JsonValue; [k: string]: unknown }
// ServiceType: nombre exacto de un ILlmService; si falta, el binder usa el nombre del proveedor; un nombre parcial se acepta solo si coincide con un único servicio (el servidor lo avisa en warnings).
// (El tipo `Provider` del kit, en src/protocol.ts, lo declara obligatorio.)
interface ModelSettings { Name: string; InputPricePerMillion?: number; OutputPricePerMillion?: number; CachedInputPricePerMillion?: number; Inference?: Inference }
// Profile.Provider y Profile.Model son obligatorios; DefaultProfile vale "default" si falta y debe existir en Profiles cuando hay perfiles.
// Un perfil no tiene SystemPrompt ni Skills: si llegan, se conservan tal cual y el framework los ignora con aviso.
interface Profile { Provider: string; Model: string; Inference?: Inference; Fallbacks?: { Provider: string; Model: string; Inference?: Inference }[]; [k: string]: unknown }
interface Inference { Options?: Record<string, JsonValue>; [k: string]: JsonValue | undefined }

interface ProviderModels {
  source: "api" | "cache" | "builtin"; // el servidor .NET solo emite "api" y "builtin" (LlmModelList.Source); "cache" lo puede emitir otro servidor
  models: { name: string; displayName?: string; contextWindow?: number;
            inputPricePerMillion?: number; outputPricePerMillion?: number; cachedInputPricePerMillion?: number }[];
}
```

Los nombres exactos de las claves de `Profile` y `Fallbacks` son los que lee el binder del framework
(`AITaskAgent.Extensions.Llm/Configuration/LlmServiceCollectionExtensions.cs`, clases `*Raw`, p. ej. `LlmProfileRaw`). Si este documento y el
binder discrepan, manda el binder y se corrige este documento.

## Notas de la implementación de referencia (.NET)

- `title` y `description` de `ServiceType` se añadieron sin cambiar la versión del protocolo: son opcionales, salen del `title` y la `description` del esquema y el servidor omite la clave cuando están vacías. Un cliente que no las encuentre usa `schema.title`/`schema.description` y, si tampoco están, solo el `name`.
- `etag` es una clave reservada de primer nivel en el cuerpo de `GET /environment`: el servidor la descarta de todo cuerpo que recibe (`PUT`, `validate`), así que nunca se guarda. Existe para los anfitriones con CORS que no exponen la cabecera `ETag` (`Access-Control-Expose-Headers: ETag`); un cliente usa la cabecera y, si falta, la clave del cuerpo.
- Un secreto enmascarado se restaura solo en el mismo sitio y con el mismo dueño (también cuando el fichero guardado dice `Roles` y el cliente envía `Profiles`): si el `Provider` de un perfil o fallback cambia, o el tipo de servicio de un proveedor, es un error («enmascarado sin valor guardado») y hay que escribir el valor otra vez. Si una clave aparece con varias grafías (`ApiKey` y `apiKey`), se enmascaran todas.
- `DefaultProfile` vacío es un error de validación (`DefaultProfile is empty. Remove the key to use 'default' or name a profile.`); quitar la clave equivale a `"default"`.
- `ETag` es un hash del contenido guardado de la sección (con los secretos reales), no de la vista enmascarada. Guardar el mismo contenido deja el mismo ETag. `If-Match` acepta uno o varios ETag y `*`.
- `PUT /environment` sustituye la sección entera por lo recibido: lo que el cliente no envía se borra, lo que envía y el servidor no conoce se conserva.
- La validación es la del framework (`ILlmEnvironmentValidator`, las mismas reglas con las que el arranque enlaza la sección; los mensajes de error son los del arranque) con las referencias `${VARIABLE}` sin expandir: cuentan como valor presente y no se comprueba su tipo. Solo usa lo que los servicios describen: `required` del esquema del proveedor, propiedades de `Inference` obligatorias que el proveedor deja a los perfiles (se exigen en cada perfil y fallback que lo usa, o en `ProfileDefaults`), proveedor y modelo de cada perfil y fallback, `DefaultProfile`, forma de `ProfileDefaults`. Un modelo fuera de `Models` es error si `allowsCustomModel` es false y aviso si es true. Las opciones que el esquema no declara (con `additionalProperties: false`), las claves de `Inference` que no son propiedades tipadas (fuera de `ProfileDefaults`, donde son error) y un tipo de servicio resuelto por nombre parcial son aviso. Un valor tipado de `Inference` con el tipo equivocado es error en cualquier nivel.
- Plantillas: el fichero es `{name}.md` (un nombre que ya acaba en `.md` es el mismo fichero) y el listado devuelve el nombre sin extensión. Tamaño máximo de una plantilla: 1 MiB.
- Un error inesperado al listar modelos se devuelve como `models_failed` con un mensaje genérico, nunca con el texto de la excepción.
