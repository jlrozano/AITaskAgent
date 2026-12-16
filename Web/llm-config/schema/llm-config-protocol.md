# llm-config-protocol/1

Contrato entre el kit React `@aitaskagent/llm-config` (`Web/llm-config`) y cualquier servidor que lo implemente.
La implementación de referencia en .NET es `AITaskAgent.Extensions.Llm.AspNetCore` (`MapLlmConfigEndpoints`).
Estado: borrador del 2026-12-14. Este documento manda sobre lo que digan el kit o el servidor.

## Principios

- **El servidor no tiene lista propia de proveedores.** Los tipos de servicio salen de los `ILlmService` registrados en DI,
  y cada uno se describe con `ILlmService.Describe()` (esquema, `CanListModels`, `AllowsCustomModel`). Un proveedor nuevo
  aparece en la pantalla con solo registrarlo.
- **La configuración viaja en el formato del framework**: el objeto de la sección `AITaskAgent:LlmProviders`
  (`Providers`, `Roles`, `DefaultRole`, `FallbackProviders`, `RoleDefaults`), con las claves en PascalCase.
  El servidor no inventa un formato intermedio. Las claves que no conoce se conservan tal cual al leer y al guardar.
- **Secretos.** Una propiedad es secreta cuando su esquema lleva `x-secret: true` (por ejemplo `ApiKey`). El servidor
  nunca devuelve el valor literal de un secreto: devuelve `"********"`. Al guardar, `"********"` significa «conserva el valor
  guardado». Una referencia `${VARIABLE}` no es secreta y se devuelve tal cual.
- **Precedencia de la inferencia** (decisión del usuario, 2026-12-14): gana lo más específico. Inference del proveedor <
  `RoleDefaults.Inference` < Inference del rol. Solo se aplican las claves que admite el esquema del proveedor del rol. La fusión es clave a clave: un valor del nivel más específico sustituye al del inferior, pero una lista (p. ej. `Stop`) se une con la del nivel inferior en lugar de sustituirla (comprobado en `LlmServiceCollectionExtensions` / `LlmProviderSchemaBinder.WithRoleDefaults`).
- **Razonamiento.** Como mucho una propiedad del esquema de cada servicio lleva `x-reasoning` (`LlmProviderSchema.MarkReasoning`):
  es la opción que controla cuánto razona el modelo con ese servicio (`reasoning_effort` en OpenAI y Azure, `Effort` en claude-code,
  `EnableThinking` en Gemini, `think` en Ollama). Su valor es `true` o la lista de niveles sugeridos, de menos a más; si el
  conjunto es cerrado, la propiedad trae además `enum`. Un booleano sin lista ofrece `false` y `true`. El servidor no añade nada:
  la marca llega dentro de `schema` en `GET /service-types`, y el kit la muestra destacada («Razonamiento») en el proveedor, en
  «Por defecto (todos los roles)» y en el rol, con lo que se hereda según la precedencia de arriba. Un anfitrión puede usarla también
  para cambiar el razonamiento de un turno sin tocar la configuración (lo hace `Samples/KitsDemo`).
- **Lo obligatorio lo declara cada proveedor** en el `required` de su esquema. Ni el kit ni el servidor añaden reglas por
  tipo de servicio.

## Recursos

Las rutas son relativas al prefijo que elija el anfitrión (por defecto `/api/llm-config`). Todo es JSON (UTF-8).
Los errores son `{ "error": string, "errors"?: string[] }` con 400 (validación), 404 (no existe) o 409 (conflicto).

| Método y ruta | Cuerpo | Respuesta |
|---|---|---|
| `GET /` | | `{ protocol: "llm-config-protocol/1", features: { templates: boolean } }` |
| `GET /service-types` | | `ServiceType[]`, ordenados por `name` |
| `GET /environment` | | `Environment` con los secretos enmascarados, más el `ETag` en la cabecera y en la clave reservada `etag` del cuerpo |
| `PUT /environment` | `Environment` (cabecera `If-Match` opcional) | `{ environment: Environment, warnings: string[], etag: string }` (con el mismo `ETag` también en la cabecera) o 400 con `errors`, o 409 si `If-Match` no coincide |
| `POST /environment/validate` | `Environment` | `{ errors: string[], warnings: string[] }`, no guarda nada |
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
defecto, una carpeta de ficheros de texto compatible con `FileTemplateProvider`). Un rol puede usar como `SystemPrompt`
el nombre de una plantilla o un texto.

## Tipos

```ts
type JsonValue = string | number | boolean | null | JsonValue[] | { [k: string]: JsonValue };

interface ServiceType {
  name: string;               // ILlmService.Name, el valor de ServiceType
  title?: string;             // opcional: Describe().Schema.Title, nombre corto y legible («OpenAI Responses»); falta si el servicio no lo declara
  description?: string;       // opcional: Describe().Schema.Description, qué es el servicio; falta si está vacía
  listsModels: boolean;       // Describe().CanListModels
  allowsCustomModel: boolean; // Describe().AllowsCustomModel
  schema: JsonSchema;         // Describe().Schema: plano, cada propiedad con x-path, x-scope (provider|role|step), x-secret y x-reasoning opcionales
}

interface Environment {
  Providers: Record<string, Provider>;
  Roles: Record<string, Role>;
  DefaultRole?: string;
  FallbackProviders?: { Provider: string; Model: string }[];
  RoleDefaults?: { Inference?: Inference; [k: string]: JsonValue | Inference | undefined };
  [k: string]: unknown;       // otras claves de la sección: se conservan
}

interface Provider { ServiceType?: string; BaseUrl?: string; ApiKey?: string; ApiVersion?: string; Models?: ModelSettings[]; Inference?: Inference; CircuitBreaker?: JsonValue; [k: string]: unknown }
// ServiceType: nombre exacto de un ILlmService; si falta, el binder usa el nombre del proveedor; un nombre parcial se acepta solo si coincide con un único servicio (el servidor lo avisa en warnings).
interface ModelSettings { Name: string; InputPricePerMillion?: number; OutputPricePerMillion?: number; CachedInputPricePerMillion?: number; Inference?: Inference }
// Role.Provider y Role.Model son obligatorios; DefaultRole vale "default" si falta y debe existir en Roles cuando hay roles.
interface Role { Provider: string; Model: string; SystemPrompt?: string; Inference?: Inference; Fallbacks?: { Provider: string; Model: string; Inference?: Inference }[]; [k: string]: unknown }
interface Inference { Options?: Record<string, JsonValue>; [k: string]: JsonValue | undefined }

interface ProviderModels {
  source: "api" | "cache" | "builtin"; // el servidor .NET solo emite "api" y "builtin" (LlmModelList.Source); "cache" lo puede emitir otro servidor
  models: { name: string; displayName?: string; contextWindow?: number;
            inputPricePerMillion?: number; outputPricePerMillion?: number; cachedInputPricePerMillion?: number }[];
}
```

Los nombres exactos de las claves de `Role` y `Fallbacks` son los que lee el binder del framework
(`AITaskAgent.Extensions.Llm/Configuration/LlmServiceCollectionExtensions.cs`, clases `Raw*`). Si este documento y el
binder discrepan, manda el binder y se corrige este documento.

## Notas de la implementación de referencia (.NET)

- `title` y `description` de `ServiceType` se añadieron sin cambiar la versión del protocolo: son opcionales, salen del `title` y la `description` del esquema y el servidor omite la clave cuando están vacías. Un cliente que no las encuentre usa `schema.title`/`schema.description` y, si tampoco están, solo el `name`.
- `etag` es una clave reservada de primer nivel en el cuerpo de `GET /environment`: el servidor la descarta de todo cuerpo que recibe (`PUT`, `validate`), así que nunca se guarda. Existe para los anfitriones con CORS que no exponen la cabecera `ETag` (`Access-Control-Expose-Headers: ETag`); un cliente usa la cabecera y, si falta, la clave del cuerpo.
- Un secreto enmascarado se restaura solo en el mismo sitio y con el mismo dueño: si el `Provider` de un rol o fallback cambia, o el tipo de servicio de un proveedor, es un error («enmascarado sin valor guardado») y hay que escribir el valor otra vez. Si una clave aparece con varias grafías (`ApiKey` y `apiKey`), se enmascaran todas.
- `DefaultRole` vacío es un error de validación (quitar la clave equivale a `"default"`).
- `ETag` es un hash del contenido guardado de la sección (con los secretos reales), no de la vista enmascarada. Guardar el mismo contenido deja el mismo ETag. `If-Match` acepta uno o varios ETag y `*`.
- `PUT /environment` sustituye la sección entera por lo recibido: lo que el cliente no envía se borra, lo que envía y el servidor no conoce se conserva.
- La validación es la del framework (`ILlmEnvironmentValidator`, las mismas reglas con las que el arranque enlaza la sección; los mensajes de error son los del arranque) con las referencias `${VARIABLE}` sin expandir: cuentan como valor presente y no se comprueba su tipo. Solo usa lo que los servicios describen: `required` del esquema del proveedor, propiedades de `Inference` obligatorias que el proveedor deja a los roles (se exigen en cada rol y fallback que lo usa, o en `RoleDefaults`), proveedor y modelo de cada rol y fallback, `DefaultRole`, forma de `RoleDefaults`. Un modelo fuera de `Models` es error si `allowsCustomModel` es false y aviso si es true. Las opciones que el esquema no declara (con `additionalProperties: false`), las claves de `Inference` que no son propiedades tipadas (fuera de `RoleDefaults`, donde son error) y un tipo de servicio resuelto por nombre parcial son aviso. Un valor tipado de `Inference` con el tipo equivocado es error en cualquier nivel.
- Plantillas: el fichero es `{name}.md` (un nombre que ya acaba en `.md` es el mismo fichero) y el listado devuelve el nombre sin extensión. Tamaño máximo de una plantilla: 1 MiB.
- Un error inesperado al listar modelos se devuelve como `models_failed` con un mensaje genérico, nunca con el texto de la excepción.
