# KitsDemo

Una página que enseña dos kits del repositorio: el **chat** (`Web/chat`, `@aitaskagent/chat`, protocolo `chat-protocol/1`) y el **editor de configuración LLM** (`Web/llm-config`, `@aitaskagent/llm-config`, con su servidor `AITaskAgent.Extensions.Llm.AspNetCore`). Dos pestañas: **Chat** y **Configuración**. Sin login ni router.

La pestaña Chat es una **demo de funcionalidades**: a la derecha hay un panel de casillas que activa y quita cada capacidad en caliente (se guardan en `localStorage`). Lo que depende del servidor viaja en `MessageRequest.options` del turno y el servidor lo respeta; lo demás son props del kit.

| Casilla | Qué hace | Dónde |
|---|---|---|
| Herramientas (una por una) | El servidor ofrece al modelo solo las marcadas: `options.tools = ["get_current_time", ...]` | servidor |
| Nivel de feedback, llamadas a herramientas, inspector, razonamiento | `feedbackLevel`, `showToolCalls`, `toolInspector`, `showThinking` de `ChatView` (con un nivel elegido, las tres casillas quedan desactivadas: un filtro explícito ganaría al nivel) | cliente |
| Adjuntos | Botón «Adjuntar» en la barra del chat (`toolbar`): sube a `POST .../attachments`; el turno lleva `options.attachments = [ids]` | ambos |
| Selector de modelo | Desplegable en la `toolbar` con los roles y los `Models` de cada proveedor; viaja como `options.role` o `options.modelRef = { profileId, modelId }` (la misma forma que devuelve `turn.start`) | ambos |
| Selector de razonamiento | Desplegable junto al de modelo con los niveles de la opción que el servicio del rol o proveedor elegido marca con `x-reasoning` (`GET /api/chat/models` devuelve por rol y proveedor `reasoning = { key, levels, closed, value }`, con el valor efectivo); viaja como `options.reasoning` y el servidor lo pone en esa clave solo para ese turno, sin tocar la configuración. «Del rol (X)» = lo configurado | ambos |
| Markdown, Mermaid, resaltado de código | Activados por defecto con `loadRichMarkdown()` de `@aitaskagent/chat/rich`; Markdown apagado sustituye el renderizador `text` por texto plano. Mermaid usa el visor del kit (react-super-mermaid: zoom, mover, pantalla completa, temas, descargas); «Barra del visor Mermaid», «Tema Mermaid», «Fondo Mermaid» y «PNG transparente» fijan `mermaidViewer.toolbar`, `defaultTheme`, `defaultPattern` y `exportOptions.transparent` (lo elegido en el visor se guarda en `kitsdemo.mermaidTheme`, `.pattern` y `.png`); «Formatear JSON» y «Altura máx. de código» fijan `prettyJson` y `codeMaxHeight` | cliente |
| Etiquetas propias, estado vacío propio | `labels` y `emptyState` | cliente |

**Prueba sin modelo**: escribe `/demo`. El servidor contesta (sin llamar a ningún modelo) con un razonamiento, una llamada a herramienta **simulada** y un Markdown fijo con tablas, listas, cuatro diagramas Mermaid (uno pequeño con `classDef`, un flujo grande de 30 nodos, una secuencia larga y uno de estados, para probar ajuste, zoom y mover), json, yaml, sql, csharp, typescript, python, bash, powershell, xml, html, css y diff, y tres bloques largos para probar el desplazamiento y el formato: un JSON y un XML que llegan en una línea y un CSS de 70 líneas.

## Arrancar

Requisitos: .NET 10 y Node 22. Dirección fija: http://127.0.0.1:5197.

```bash
cd Samples/KitsDemo/ClientApp && npm install     # una vez
npm run build                                    # deja el cliente en ../wwwroot
cd .. && dotnet run                              # http://127.0.0.1:5197 sirve wwwroot

# desarrollo del cliente: en otra terminal, con `dotnet run` en marcha
cd ClientApp && npm run dev                      # http://localhost:5173, proxy de /api a 5197
```

`llm.json` (en la carpeta del proyecto; cámbiala con `KitsDemo:DataDir`) parte con un proveedor `claude-code` y un rol `default` con modelo `haiku`, sin secretos; las plantillas van en `templates/`. **Prueba sin coste**: compila `ClaudeCodeLlmService.FakeClaude` y pon su `claude-fake.exe` como `BaseUrl` del proveedor; el chat responderá `FAKE-OK: <tu texto>`.

## El turno

`ChatEndpoints.cs` ejecuta cada turno como **un paso del framework** (`BaseLlmStep` + `Pipeline`) con su bucle de herramientas (máx. 6 iteraciones; al tope se pide una respuesta final). Los eventos del framework se traducen a `chat-protocol/1`: `LlmResponseEvent` (streaming) a `text.delta`/`thinking.delta`, `ToolStartedEvent`/`ToolCompletedEvent` a `tool.started`/`tool.completed` (con entrada, salida, tiempo y error). El paso hace streaming salvo que el rol o el proveedor digan `UseStreaming=false`.

Un detalle de `claude-code`: en su modo por defecto (`ToolMode` Native) ejecuta **sus** herramientas y no las del framework; el servidor lo detecta, avisa con un `notice` (`tools.unsupported`) y no las envía. Para ver las herramientas con Claude Code pon `ToolMode` a `InProcess` o `Tags` en el proveedor; con OpenAI, Gemini, Ollama, etc. funcionan tal cual.

### Herramientas (`Tools/`)

| Herramienta | Qué hace |
|---|---|
| `get_current_time` | Hora local y UTC del servidor. |
| `web_fetch(url)` | Descarga una página http(s) y devuelve su contenido principal en **Markdown**: [SmartReader](https://github.com/Strumenta/SmartReader) 0.12.0 (port de Mozilla Readability, Apache-2.0) elige el artículo y [ReverseMarkdown](https://github.com/mysticmind/reversemarkdown-net) 6.4.1 (MIT) lo convierte; sin artículo, pasa la página entera por ReverseMarkdown sin scripts ni estilos. Máx. 1 MB descargado, 15 s, 12 000 caracteres devueltos. |
| `web_search(query)` | Solo se ofrece si hay buscador configurado (ver abajo). |

**Anti-SSRF de `web_fetch`**: solo http(s), sin credenciales en la URL; rechaza loopback, redes privadas (10/8, 172.16/12, 192.168/16, 100.64/10), link-local (169.254/16, incluida la metadata de la nube), multicast, reservadas e IPv6 equivalentes, y los nombres `localhost`/`.local`/`.internal`. La comprobación se hace sobre la URL y otra vez sobre la dirección a la que conecta el socket (anti DNS rebinding); las redirecciones se siguen a mano (máx. 5) y cada salto se valida. Sin proxy (`UseProxy=false`): detrás de un proxy corporativo obligatorio `web_fetch` no podrá salir. `web_search` no lleva este bloqueo: habla con el buscador que fija la configuración del servidor, no con URLs del modelo.

### Búsqueda web: configuración

`web_search` es un proveedor enchufable (`ISearchProvider`). Se elige en `SearchProviderFactory`:

1. **Tavily** si hay clave: variable de entorno `TAVILY_API_KEY` o `KitsDemo:Search:TavilyApiKey`. Plan gratuito: 1000 créditos al mes, con clave (https://tavily.com).
2. **SearXNG** si hay `KitsDemo:Search:SearxngUrl`: autoalojado, sin clave, API JSON (`GET /search?q=...&format=json`; hay que tener `json` en `search.formats` del `settings.yml` de la instancia). **Por defecto apunta a `http://127.0.0.1:8888`** (`appsettings.json`).
3. Si no hay ninguno (vacía las dos claves), la herramienta **no se ofrece** al modelo y la casilla sale desactivada.

`KitsDemo:Search:Provider` (`tavily` | `searxng`) fuerza uno. Para otro buscador, implementa `ISearchProvider` y cambia la fábrica. Con la URL de SearXNG por defecto y la instancia parada, `web_search` se ofrece pero falla al llamarse (el modelo recibe el error).

## Adjuntos

`POST /api/chat/sessions/{id}/attachments` (multipart, campo `file`; `DELETE .../{attachmentId}` lo quita). Límites: 10 MB por fichero, 5 pendientes por sesión, tipos por extensión: **imágenes** (png, jpg, webp, gif) y **PDF** viajan como `MessageAttachment` del framework solo en ese turno (`OnConversationCreated`; ver `docs/guides/attachments.md`, también para qué proveedores aceptan imagen o PDF); los **ficheros de texto** (txt, md, csv, json, yaml, código…, UTF-8, hasta 100 000 caracteres) se pegan en el mensaje. Todo en memoria: se pierde al reiniciar. Los adjuntos no se guardan en el historial de turnos siguientes. El kit no modela adjuntos en `send`, así que la burbuja del usuario no los pinta; el servidor emite un `notice` con los nombres y `turn.start.attachments` con el número.

## Dónde mirar

| Qué | Dónde |
|---|---|
| Panel de casillas y chat | `ClientApp/src/ChatDemo.tsx`, `features.ts` |
| Markdown, Mermaid y resaltado listos | `@aitaskagent/chat/rich` (`Web/chat/src/rich.ts`; paquetes opcionales `react-super-mermaid` + `mermaid` + `svg-pan-zoom`, `@streamdown/mermaid` y `@streamdown/code`) |
| Kit de configuración, cliente y servidor | `ClientApp/src/App.tsx`; `KitsDemoApp.cs` (`AddLlmConfigEndpoints` + `MapLlmConfigEndpoints`) |
| Turno, eventos, modelo elegido, adjuntos | `ChatEndpoints.cs`, `Attachments.cs`, `DemoReply.cs` |
| Herramientas y búsqueda | `Tools/` |
| Cómo ve el chat el cambio de configuración | `llm.json` es una fuente de `IConfiguration` y el almacén recarga al guardar; `IOptionsSnapshot<LlmEnvironment>` resuelve el rol en cada turno |
| Los kits, desde su código fuente | `ClientApp/vite.config.ts` y `tsconfig.json` (alias a `Web/chat/src`, `Web/chat/src/rich.ts` y `Web/llm-config/src`) |

## Pruebas

```bash
dotnet restore Samples/KitsDemo.Tests/KitsDemo.Tests.csproj --ignore-failed-sources -p:WarningsNotAsErrors=NU1801   # si el origen NuGet local no existe
dotnet test Samples/KitsDemo.Tests/KitsDemo.Tests.csproj --no-restore    # 22 pruebas
cd Samples/KitsDemo/ClientApp && npm run build                          # typecheck + vite build
```

Las pruebas cubren: SSE en orden, cambio de `DefaultRole`, bucle de herramientas con eventos en orden, herramientas ofrecidas según las casillas, `web_search` ausente sin configuración, modelo/rol elegido en el turno, adjunto (imagen y texto) que llega a la petición del modelo, límites de subida, `/demo`, `web_fetch` (rechazo de direcciones privadas y de redirecciones a ellas, extracción a Markdown) y el proveedor SearXNG.

## Límites (a propósito)

Sin propuestas, preguntas ni reanudación de turno (si el flujo se corta, el kit informa `connection.lost`). El historial vive en memoria por sesión y guarda solo el texto (no el tráfico de herramientas). No se aplican los `Fallbacks` ni el circuito del rol: se llama al servicio del rol directamente. Los endpoints de configuración leen y escriben secretos y aquí no tienen autenticación: es un ejemplo local en 127.0.0.1.
