# KitsDemo

[English](README.md) · **Español**

> [!NOTE]
> El framework está en desarrollo activo y todavía no está listo para producción. Las API y el comportamiento pueden cambiar sin previo aviso.

KitsDemo es el escaparate del framework AITaskAgent: una página web, servida por un anfitrión ASP.NET Core pequeño, en la
que un agente principal coordina subagentes en segundo plano, propone un plan y lo ejecuta mientras se ve el grafo, te
pregunta lo que necesita, crea agentes nuevos cuando se le piden, guarda ficheros para descargar y dibuja diagramas de
Excalidraw y Mermaid dentro del chat. Al lado están un chat con herramientas y el editor de configuración LLM, que son los
dos kits React del repositorio (`@jlrozano/aitaskagent-chat` y `@jlrozano/aitaskagent-llm-config`). Todo lo de la pestaña **Agentes**
funciona además **sin ningún modelo**, porque el modo simulado, activo por defecto, sustituye el LLM por uno de guion, de
modo que el recorrido completo no cuesta nada ni pide ninguna clave.

![Un plan en marcha en modo simulado: los dos investigadores han terminado, el redactor trabaja y el revisor espera, con el grafo en vivo y el panel de procesos](docs/images/plan-running-es.png)

## Contenido

- [Arranque rápido](#arranque-rápido)
- [Recorrido por las funcionalidades](#recorrido-por-las-funcionalidades)
- [Arquitectura en un vistazo](#arquitectura-en-un-vistazo)
- [Referencia](#referencia)
- [Pruebas](#pruebas)
- [Problemas frecuentes](#problemas-frecuentes)
- [En desarrollo](#en-desarrollo)
- [Límites (a propósito)](#límites-a-propósito)
- [Licencia](#licencia)

## Arranque rápido

Hace falta el **SDK de .NET 10**, porque el repositorio compila para `net10.0`, y **Node.js 22** con npm para el cliente, ya
que Vite 8 pide Node `^20.19.0 || >=22.12.0`. El cliente compilado (`wwwroot/`) no está en git, así que hay que generarlo una
vez antes del primer arranque:

```bash
cd Samples/KitsDemo/ClientApp
npm install          # una vez
npm run build        # typecheck + vite build en ../wwwroot
cd ..
dotnet run           # sirve http://127.0.0.1:5197
```

La dirección es fija, **http://127.0.0.1:5197** (`KitsDemoApp.Url`), y `?tab=agents` o `?tab=config` abren directamente esa
pestaña. Para trabajar en el cliente se deja `dotnet run` en marcha y se lanza `npm run dev` en `ClientApp/`, que sirve
http://localhost:5173 y hace de proxy de `/api` hacia el 5197.

**Sin modelo.** En la pestaña **Agentes** basta con escribir `Prepara una nota sobre energía solar y revísala`, que lanza al
investigador, al redactor y al revisor. El modelo de guion reconoce sus frases en español y en inglés sea cual sea el idioma de la interfaz, aunque contesta siempre en el de la
interfaz, y la lista completa está en *Frases del guion*, dentro de la [Referencia](#referencia). En la pestaña **Chat**,
`/demo` contesta sin llamar a ningún modelo, porque su respuesta está escrita de antemano en la demo.

**Con un modelo real.** En la pestaña **Configuración** se da de alta un proveedor y un perfil, se marca el perfil como
predeterminado y se guarda. El editor escribe `llm.json` en la carpeta del proyecto (otra si se fija `KitsDemo:DataDir`), un
fichero que git ignora y que el anfitrión crea, cuando no existe, con un proveedor `claude-code` y un perfil `default` sobre
`haiku`. Guardar recarga la configuración, de modo que el siguiente turno del chat o el siguiente flujo de agentes ya usan el
perfil nuevo. `llm.example.json` es una plantilla para copiar, con un proveedor de Claude Code en `ToolMode: InProcess` y otro
de Azure OpenAI cuya clave es `${AZURE_OPENAI_KEY}`, que se expande desde el entorno porque `ApiKey` admite `${VAR}` (ver
[Configuration](../../docs/guides/configuration.md#environment-variables-in-apikey)). Los tipos de servicio que ofrece el
editor son los que registra el anfitrión, es decir `claude-code`, `copilot-cli`, `openai`, `openai-responses`, `azure-openai`,
`azure-openai-responses`, `openrouter`, `ollama` y `gemini`.

Claude Code necesita su CLI instalada y con sesión iniciada, y en su `ToolMode` por defecto (`Native`) ejecuta sus propias
herramientas e ignora las del framework, de ahí que haya que poner `ToolMode` a `InProcess` o `Tags` para ver las herramientas
de la demo, algo que el coordinador de agentes exige. Para una prueba de extremo a extremo sin coste se compila
`ClaudeCodeLlmService.FakeClaude` y se pone su `claude-fake.exe` como `BaseUrl` del proveedor, con lo que el chat responde
`FAKE-OK: <tu texto>`.

## Recorrido por las funcionalidades

Cada parada dice qué escribir, qué mirar y qué pieza del framework hace el trabajo. Salvo que se diga otra cosa, los mensajes
van a la pestaña **Agentes** con el modo simulado activo.

### Un principal que delega en subagentes en segundo plano

**Prueba** `Prepara una nota sobre energía solar y revísala`. El principal lanza en paralelo a `researcher` y `writer`, y
también a `reviewer` porque el texto pide una revisión. El redactor te pregunta el tono con las opciones «Formal» y «Cercano»,
aunque el texto libre también vale, mientras que el revisor pregunta al coordinador y es el principal quien le contesta.
Durante el flujo puedes seguir escribiendo al principal, recargar la página, que reconstruye la vista desde el stream de
eventos, o abrir la misma sesión en otra pestaña con `?tab=agents&sid=<id>`. Todo dura unos 15 segundos más lo que tardes en
contestar.

**Verás** una línea por subagente vivo sobre el cuadro de mensaje, una tarjeta por proceso en el panel lateral con su
cronómetro, sus tokens y su salida en vivo, y la respuesta del principal cuando terminan los agentes.

**Lo mueve** `AgentCoordinatorStep`, de `AITaskAgent.Extensions.Agents`, que ejecuta en segundo plano agentes definidos como
ficheros Markdown (frontmatter más system prompt), mientras la demo lleva los eventos del coordinador al navegador por un SSE
por sesión. Ver [Agent coordinator](../../docs/guides/agent-coordinator.md).

### Planes con grafo en vivo y flujos de trabajo YAML

**Prueba** `Prepara un informe técnico sobre la computación sin servidor, investigando pros y contras`. El principal propone un
plan con dos investigadores en paralelo, después el redactor y por último el revisor, y espera a que elijas **Ejecutar** o
**Cambiar…**. Una vez confirmado, el plan se convierte en un proceso (`p-1`) con un proceso hijo por cada paso de agente
(`p-1.1`, `p-1.2`…), y cada paso recibe solo lo que produjo el paso anterior.

![El plan que propone el principal: el grafo del plan propuesto, una línea por paso y las opciones Ejecutar y Cambiar…](docs/images/plan-confirmation-es.png)

**Verás** la tarjeta del plan con sus pasos numerados (1a, 1b, 2, 3) y, plegado dentro, el grafo del plan, donde cada paso de
agente es una caja, las secuencias y los bloques en paralelo son marcos, y el estado de cada nodo se actualiza en vivo desde su
proceso. Pulsar un paso lleva el panel hasta su proceso. Al final el principal presenta el informe del redactor sin tocarlo,
con el veredicto del revisor en la introducción, y el diagrama de Excalidraw del informe se dibuja en el chat.

**Lo mueve** `run_plan`, una herramienta que el coordinador da al principal (no es un comando, ni una skill, ni un agente, así
que no sale en el menú `/`), que ejecuta el plan con el motor de pipelines del framework, junto con el `ask_user` del
coordinador para la confirmación. Un plan solo admite pasos de agente, secuencias y bloques en paralelo. Los planes también se
pueden escribir de antemano, porque cada `Agents/Prompts/workflows/*.yaml` es un flujo de trabajo que el principal ejecuta por
nombre, con los mismos tres tipos de paso; la demo trae `reviewed-note.yaml`, que redacta una nota y la revisa. Ver [Plans and workflows](../../docs/guides/agent-coordinator.md#plans-and-workflows).

### Preguntas en las dos direcciones

**Prueba** `Prepara una nota sobre energía solar, pero antes pregúntame el formato`. El principal pregunta en el acto con tres
opciones, no lanza nada y el flujo espera a que contestes, porque tu siguiente mensaje es la respuesta. Con
`…y pregúntame mientras lo que necesites`, en cambio, lanza los agentes y a la vez pregunta por el público.

**Lo mueven** `ask_user`, tanto el del principal, que añade el coordinador, como el de los subagentes, y `ask_coordinator`. Las
preguntas admiten plazo (`questionTimeoutSeconds`), y un flujo que solo te espera a ti queda en reposo hasta que tu siguiente
mensaje lo reanuda. Ver [Questions from the principal](../../docs/guides/agent-coordinator.md#questions-from-the-principal) y
[Rest, saved state and resuming](../../docs/guides/agent-coordinator.md#rest-saved-state-and-resuming).

### Parar agentes

**Prueba** «para al writer» a mitad de un flujo, o el botón **Detener** de cualquier tarjeta de proceso vivo. El principal tiene
`cancel_agent` y lo usa cuando se le pide en lenguaje natural, y el botón llama a la misma cancelación, de modo que lo que el
agente hizo se conserva y su tarjeta acaba como cancelada. **Cancelar flujo** lo para todo, mientras que **Nueva sesión**
empieza de cero solo en esa pestaña del navegador.

### Resultados que sobreviven entre flujos

**Prueba**, después de la nota anterior, `Rehazlo como informe con diagramas`. El principal lista los procesos de los flujos
anteriores, pasa sus resultados a un `writer` nuevo como `inputs` y publica lo que sale con `present_result`, sin que el modelo
lo reescriba. El redactor carga la skill `excalidraw-diagrams` y mantiene el tono que elegiste antes.

**Lo mueve** el almacén de resultados de agentes (`FileAgentResultStore`, que guarda un JSON por proceso en
`App_Data/agent-results`), gracias al cual los ids de proceso son de la conversación y no del flujo. Ver
[Handing results on](../../docs/guides/agent-coordinator.md#handing-results-on-inputs-and-present_result) y
[Results across flows](../../docs/guides/agent-coordinator.md#results-across-flows-the-result-store).

### Crear agentes y lanzarlos por su nombre

**Prueba** `/create-agent crea dos agentes: un redactor de avisos y un investigador web`. El creador diseña los dos (en modo
simulado, `redactor` e `investigador-web`), con sus herramientas, skills y prompt, y los guarda en la **biblioteca**, que es
una carpeta de ficheros de agente. Después,
`/redactor Escribe un aviso de corte de agua` lanza uno de ellos directamente, sin pasar por el principal. Si en cambio le
pides al principal `crea un agente que …`, el agente nuevo queda solo en la **conversación** hasta que `/save-agent <nombre>`
lo pasa a la biblioteca.

**Lo mueven** el creador de agentes del coordinador y `launch_agent`, y la creación se puede apagar por flujo o en la
configuración. Ver [Agents beyond the catalog](../../docs/guides/agent-coordinator.md#agents-beyond-the-catalog).

### Comandos y skills

**Prueba** a escribir `/` en el cuadro de mensaje, que abre un menú con los comandos (`/help`, `/agents`, `/create-agent`,
`/save-agent`, `/delete-agent`, `/cancel p-N`), las skills y los agentes, y un nombre gana en ese orden: comando, después
skill y después agente. `/excalidraw-diagrams un flujo de alta de cliente` envía `un flujo de alta de cliente` al principal
con esa skill cargada solo para esa activación (ver [Límites](#límites-a-propósito)), y la respuesta es un diagrama. Las dos
skills de serie son visibles para el modelo, así que los agentes a los que se conceden (`writer`, `reviewer`) las cargan por su
cuenta; el principal no tiene skills propias y solo recibe una cuando la llamas tú. `/writer <encargo>` lanza ese agente
directamente, sin pasar por el principal. Un `/nombre` mal escrito recibe una sugerencia en lugar de llegar al modelo. El menú reparte las
entradas en tres secciones, Comandos, Skills y Agentes, y dentro de la de agentes las agrupa por su origen (catálogo,
biblioteca y esta conversación); cada sección enseña como mucho cinco entradas y deja el resto tras una fila «N más», el
filtro busca en todas a la vez mientras escribes y el teclado pasa de una sección a otra. Solo aparece lo que puedes llamar,
de modo que una entrada apagada en la pestaña Configuración (ver más abajo) no sale y su `/nombre` se rechaza.

![El menú / sobre un plan en marcha: los comandos del coordinador con su uso y, después, las skills y los agentes](docs/images/slash-menu-es.png)

**Lo mueven** el enrutador de comandos del coordinador y el registro de skills del framework (`skills/*/SKILL.md`), y el menú es
el `slashEntries` del kit de chat. Ver [Commands and skills](../../docs/guides/commands-and-skills.md) y
[What the user types](../../docs/guides/agent-coordinator.md#what-the-user-types-commands-skills-and-agents).

### Ficheros para descargar

**Prueba** `dame un fichero con un resumen`, o `descárgalo` para guardar la última respuesta del principal. **Verás** una
tarjeta de fichero en el hilo y la lista de ficheros del panel lateral, donde cada uno tiene su enlace de descarga y su
papelera. En la pestaña Chat, `/demo fichero` (o `/demo file`) crea un fichero de ejemplo sin modelo, ya que lo guarda la propia
demo con `create_download`.

![La pestaña Chat tras /demo file: la tarjeta del fichero con su botón Descargar, la respuesta con el enlace y el fichero en el panel Funcionalidades](docs/images/chat-demo-file-es.png)

**Lo mueve** la herramienta `create_download` de la demo, que tienen el chat, el principal y todos los subagentes. Los ficheros
se conservan 24 horas desde que se crean o se descargan por última vez, y se borran con la sesión.

### Markdown enriquecido en el kit de chat

**Prueba** `/demo` en la pestaña **Chat**. La respuesta llega sin modelo y trae un bloque de razonamiento, una llamada a
herramienta simulada y una muestra larga de Markdown con tablas, cuatro diagramas Mermaid (uno pequeño, un flujo de 30 nodos,
una secuencia larga y uno de estados), código en una docena de lenguajes (JSON, YAML, SQL, C#, TypeScript, Python, Bash,
PowerShell, XML, HTML, CSS y diff) y tres bloques largos para probar el desplazamiento.

**Verás** Mermaid en el visor del kit (zoom, mover, pantalla completa, temas, descargas), el código resaltado con Shiki y
cargado por lenguaje, el JSON y el XML de una línea formateados, y los bloques ` ```excalidraw ` (o ` ```json ` que contengan
una escena) dibujados como diagrama con copiar, descargar `.excalidraw`, ver JSON y pantalla completa. Todo sale de
`loadRichMarkdown()`, en `@jlrozano/aitaskagent-chat/rich`. Ver [`Web/chat/README.md`](../../Web/chat/README.md#markdown-and-mermaid).

### Un chat con herramientas y un panel de casillas

**Prueba**, con un perfil real, `¿Qué hora es y qué dice la portada de https://example.com?`. El turno se ejecuta como un paso
del framework (`BaseLlmStep` dentro de un `Pipeline`) con su bucle de herramientas, y sus eventos llegan al navegador como
`chat-protocol/1`, con el texto y el razonamiento en streaming y las llamadas a herramientas con entrada, salida, tiempo y
error.

El panel **Funcionalidades** de la derecha enciende y apaga en caliente cada capacidad, desde cada herramienta (`get_current_time`, `web_fetch`,
`web_search`, `create_download` y las nueve de fichero, que salen desmarcadas) hasta el nivel de feedback, las llamadas a herramientas, el inspector y el razonamiento.
También controla los adjuntos, de los que las imágenes y los PDF van al modelo mientras que los ficheros de texto se pegan en
el mensaje, el selector de modelo, un selector de razonamiento que sustituye al del perfil solo en ese turno, y las opciones de
Markdown. Ver [LLM steps](../../docs/guides/llm-steps.md), [Tools](../../docs/guides/tools.md) y
[Attachments](../../docs/guides/attachments.md).

### El editor de configuración LLM

La subpestaña **Modelos** de la pestaña **Configuración** es el kit `@jlrozano/aitaskagent-llm-config` sobre los endpoints de
`AITaskAgent.Extensions.Llm.AspNetCore`, del framework, y edita proveedores, perfiles, valores comunes a todos los perfiles,
fallbacks y plantillas de prompt (`templates/`), con el formulario de ajustes propio de cada servicio, la consulta de modelos y
la validación antes de guardar. Ver [`Web/llm-config/README.md`](../../Web/llm-config/README.md) y
[Configuration](../../docs/guides/configuration.md).

### Observabilidad (opcional)

Con la variable estándar `OTEL_EXPORTER_OTLP_ENDPOINT` definida, la demo exporta por OTLP/gRPC las trazas del framework,
sus métricas y los logs (`DemoTelemetry.cs`); sin ella no cambia nada. El destino más rápido es el Aspire Dashboard en un contenedor:

```bash
docker run --rm -d --name aspire-dashboard -p 18888:18888 -p 4317:18889 \
  -e DOTNET_DASHBOARD_UNSECURED_ALLOW_ANONYMOUS=true mcr.microsoft.com/dotnet/aspire-dashboard:latest
OTEL_EXPORTER_OTLP_ENDPOINT=http://localhost:4317 dotnet bin/Debug/net10.0/KitsDemo.dll   # desde esta carpeta, tras compilar
```

Abre `http://localhost:18888`. Un flujo aparece como una sola traza, `Pipeline.agent-flow > Step.Coordinator > Agent.principal > Step.principal > LLM.Invoke / Tool.*`, con
un `Agent.<nombre>` por cada activación de un agente: si pregunta algo, el hueco hasta el siguiente es la espera de la respuesta.
Los tokens y el coste de cada llamada al modelo están en su `LLM.Invoke`. Los puntos sobre las barras son los logs escritos
dentro de ese span. Las respuestas, los prompts y los argumentos y resultados de las herramientas no van en los spans salvo con
`AITaskAgent__Observability__IncludeContent=true`, ni en los logs salvo en nivel `Trace` (`Logging__LogLevel__AITaskAgent=Trace`).
El dashboard no guarda nada al reiniciarse y el comando de arriba le quita la autenticación: solo para desarrollo.

### Quién puede llamar a skills, agentes y comandos

**Prueba** las subpestañas **Skills**, **Agentes** y **Comandos** de **Configuración**. Cada skill y cada agente tiene dos
interruptores: «En el menú / (el usuario puede llamarla)» corresponde a `user-invocable` y decide si el usuario puede
llamarlo con `/nombre`, mientras que «El modelo puede usarla» es el inverso de `disable-model-invocation` y significa que el
modelo puede cargar la skill o, en un agente, que el principal recibe una herramienta para lanzarlo o meterlo en un plan.
Los comandos tienen uno solo, «Habilitado». Una skill sin ninguno de los dos campos está en el menú y es visible para el
modelo, como en Claude Code; `invocation: explicit` (el primer formato) es la única forma de dejarla fuera de los índices del
modelo, el del principal incluido, sin impedir que se conceda a los agentes. Un agente con el menú apagado y el modelo
encendido es de uso interno: solo lo lanza el principal, también en planes. Con los dos apagados nadie puede usar el elemento,
y la pestaña lo avisa. Si apagas `/cancel` o el menú de `writer` y escribes `/` en un flujo nuevo de la pestaña Agentes, la
entrada ya no está y escribirla a mano recibe un rechazo, porque el cambio se aplica al siguiente flujo mientras que el que ya
corre conserva lo que tenía al arrancar.

Los elementos de serie (las skills de ejemplo, los agentes del catálogo y los comandos del coordinador) nunca se reescriben,
sino que los cambios van a `App_Data/invocation-overrides.json` y se superponen a lo que dicen sus ficheros; «Restaurar
valores por defecto» quita la modificación de un elemento. Los agentes de la biblioteca son tuyos, así que sus
interruptores, su descripción y su perfil se escriben en su propio `.md`, que conserva el resto de los campos.

Las mismas subpestañas editan también el contenido. En **Skills**, «Nueva skill» escribe un `SKILL.md` en
`App_Data/skills/<nombre>/` con el nombre, la descripción, la pista de argumentos, `user-invocable`,
`disable-model-invocation` como `false`, `true` o `invocation: explicit` y el cuerpo en Markdown con vista previa, y la skill aparece en el menú `/` y en el registro en la siguiente lectura, sin reiniciar. Una
skill de serie es de solo lectura, pero «Duplicar para editar» copia su carpeta a `App_Data/skills/`, la copia gana a la
original (marcada como «personalizada») y «Restaurar original» la borra. En **Agentes** la lista incluye `principal`
y `creator` con origen «Sistema», todos muestran su prompt de sistema y los interruptores que no tienen sentido para ellos
salen deshabilitados con el motivo en el tooltip. Un agente de la biblioteca se edita entero (descripción, perfil, prompt,
herramientas y skills elegidas de las listas de la demo), mientras que en uno del catálogo o del sistema la descripción, el
prompt y el perfil van a `App_Data/agent-overrides/<nombre>.md`, nunca al fichero de serie, y «Restaurar original» lo quita.
Un perfil fijado ahí hace que ese agente del catálogo, o el creador, corra en él en lugar del perfil del flujo, y la sección
«Avanzado» lista en solo lectura los prompts internos del coordinador y dice dónde se sustituyen. **Comandos**
indica cuáles son deterministas y cuáles usan el agente `creator`, con un enlace a su ficha.

**Lo mueven** los campos `user-invocable` y `disable-model-invocation` de las skills y de los ficheros de agente, y el
`DisabledCommands` del coordinador. Ver [Commands and skills](../../docs/guides/commands-and-skills.md#the-format) y
[Who can launch an agent](../../docs/guides/agent-coordinator.md#who-can-launch-an-agent).

### Interfaz bilingüe

**Prueba** el selector **EN**/**ES** de la cabecera, que cambia el idioma de toda la página en el acto, incluidos los dos kits,
porque sus valores por defecto están en inglés y `ClientApp/src/i18n/kitLabels.ts` les pasa en español el `labelsEs` de
cada kit. La primera visita toma el idioma del navegador (español para cualquier `es*`, inglés para lo demás) y lo que se elija
queda guardado en `localStorage` (`kitsdemo.lang`), de modo que la siguiente visita abre en ese idioma; los textos que el
hilo de Agentes ya ha escrito se quedan en el idioma en que se escribieron.

Cada petición al servidor lleva el idioma de la página en `Accept-Language`, que el servidor usa para escribir sus propios textos:
los errores y avisos, la respuesta de `/demo fichero`, las descripciones del menú `/`, la confirmación del plan del
coordinador y todo lo que dice el modelo de guion. Un flujo de la pestaña Agentes conserva el idioma del mensaje que lo
arrancó. Las instrucciones para los modelos están en inglés y al principal se le pide que conteste siempre en el idioma del
usuario, mientras que los subagentes escriben en el idioma de su encargo, así que con un modelo real las respuestas deberían
seguir el idioma en el que escribes, diga lo que diga el selector.

**Lo mueven** los diccionarios propios de la demo (`ClientApp/src/i18n/en.ts` y `es.ts`, con las mismas claves, que comprueba
el typecheck), `DemoLanguage.cs` en el servidor y los textos del coordinador por idioma de `Agents/Prompts/coordinator/en/` y
`coordinator/es/`.

## Arquitectura en un vistazo

| Pieza | Qué hace |
|---|---|
| `KitsDemoApp.cs`, `Program.cs` | El anfitrión: `AddAITaskAgent()`, los nueve servicios LLM, los endpoints de llm-config sobre `llm.json` y los de chat, agentes y ficheros |
| `ClaudeCodeDemoDefaults.cs` | El defecto de la demo bajo cada petición a `claude-code` (`InProcessMaxResultSizeChars`) |
| `ChatEndpoints.cs`, `Attachments.cs`, `DemoReply.cs` | La pestaña Chat: un paso del framework por turno, adjuntos, `/demo` |
| `DemoLanguage.cs` | El idioma de cada petición, sacado de su cabecera `Accept-Language` (`es*` es español; lo demás, inglés) |
| `Tools/` | `get_current_time`, `web_fetch` (con bloqueo anti-SSRF), `web_search` (Tavily o SearXNG), `create_download`; las herramientas de fichero vienen del proyecto `FileTools` |
| `FileEndpoints.cs`, `Tools/Downloads.cs` | Ficheros descargables: almacén, purga y `/api/files` |
| `Agents/` | La pestaña Agentes: sesiones y ejecución en segundo plano (`AgentFlowSessions`), registro de eventos y SSE, traducción de eventos, redacción de secretos, catálogo (`AgentsDemoCatalog`), modelo de guion (`SimulatedAgentsLlm`), quién puede llamar a qué (`InvocationOverrides`, `InvocationEndpoints`), skills del usuario (`DemoSkillStore`) y modificaciones de agentes (`AgentOverrides`) |
| `Agents/Prompts/` | Todas las instrucciones para los modelos, como ficheros `.md`; `workflows/*.yaml` son los planes que se ejecutan por nombre |
| `skills/` | Las skills de ejemplo (`SKILL.md`) |
| `templates/` | Plantillas de prompt que gestiona el editor de configuración |
| `ClientApp/` | Cliente React 19 + Vite: `ChatDemo.tsx`, `AgentsDemo.tsx` (con `useAgentFlow.ts` y el reductor `agentFlow.ts`), `InvocationSettings.tsx` (las subpestañas Skills, Agentes y Comandos, con `SkillsPanel.tsx`, `AgentsPanel.tsx` e `invocationParts.tsx`), `planGraph/`, `i18n/` (diccionarios, selector de idioma y `kitLabels.ts`, que elige las etiquetas de cada kit según el idioma de la interfaz) |

**Piezas del framework que consume** (referencias de proyecto en `KitsDemo.csproj`): `AITaskAgent.Extensions.Llm.AspNetCore`,
con los endpoints de configuración y que trae el núcleo, `AITaskAgent.Extensions.Agents`, con el coordinador, los comandos, las
skills, el creador y el almacén de resultados, `AITaskAgent.FileTools`, con las herramientas de fichero, y los proveedores `OpenAILLmService` (OpenAI, Azure OpenAI y OpenRouter),
`OllamaLlmService`, `GeminiLlmService`, `ClaudeCodeLlmService` y `CopilotCliLlmService`. En el cliente, los dos kits se toman
de su código fuente en `Web/chat` y `Web/llm-config` mediante alias de Vite (la demo se compila contra el código del repositorio, no contra los paquetes de npm), y el grafo del
plan usa `@xyflow/react` y `@dagrejs/dagre`. Los únicos paquetes NuGet de terceros de la propia demo son SmartReader y
ReverseMarkdown, que usa `web_fetch`.

**Los prompts viven en ficheros.** Ninguna instrucción para el modelo está en el código de la demo, ya que `Agents/Prompts/` se
copia a `agents/` en la carpeta de salida y se lee con el `FileTemplateProvider` del framework al primer uso, de modo que se
puede editar allí sin compilar. Las subcarpetas `coordinator/en/` y `coordinator/es/` sustituyen fichero a fichero los textos
propios del coordinador en el idioma de cada flujo, como la confirmación del plan, y `KitsDemo:Agents:PromptsDirectory` apunta
a otra carpeta si hace falta.

**Para añadir piezas:**

- **Un agente:** se crea `Agents/Prompts/catalog/<nombre>.md` con `name` (minúsculas, dígitos y guiones simples) y
  `description` en el frontmatter, las herramientas y skills que puede usar y sus instrucciones como cuerpo, y se reinicia la
  demo, porque el catálogo se lee una vez. Ver [Agent files and catalogs](../../docs/guides/agent-coordinator.md#agent-files-and-catalogs).
- **Una skill:** se crea en Configuración → Skills (va a `App_Data/skills/` y no pide reiniciar), o bien con una carpeta
  con su `SKILL.md` dentro de `skills/` (sin campos, está en el menú `/` y los agentes a los que se concede la cargan por su
  cuenta, como en Claude Code; `disable-model-invocation: true` para una que solo lanza el usuario con `/nombre`,
  `invocation: explicit` para una que solo reciben los agentes a los que se concede, `user-invocable: false` para dejarla
  fuera del menú `/`), citada en las `skills` de los agentes que pueden usarla.
- **Un flujo de trabajo:** un fichero YAML en `Agents/Prompts/workflows/` con pasos `AgentStep`, `GroupStep` y `ParallelStep`,
  como `reviewed-note.yaml`. Ver [YAML pipelines](../../docs/guides/yaml-pipelines.md).

## Referencia

Las secciones siguientes son el contrato detallado de la demo: herramientas, endpoints, eventos, opciones y límites.

<details>
<summary><strong>Pestaña Chat: el turno, las herramientas, la búsqueda web y los adjuntos</strong></summary>

#### El turno

`ChatEndpoints.cs` ejecuta cada turno como **un paso del framework** (`BaseLlmStep` + `Pipeline`) con su bucle de herramientas
(máx. `KitsDemo:Chat:MaxToolIterations` iteraciones, 100 por defecto, entre 1 y 1000; al tope se pide una respuesta final).
El mismo ajuste limita al principal, a los agentes y a los agentes creados de la pestaña Agentes. El panel de
características puede cambiarlo para el turno del chat (vacío: el del servidor). El turno del chat tiene además un tiempo
máximo, `KitsDemo:Chat:TurnTimeoutMinutes` (60 por defecto, entre 1 y 1440), que el panel también puede cambiar. Un turno
cortado por él, por el usuario o por un fallo conserva en la conversación las llamadas a herramientas que tienen resultado,
salvo con la memoria de pez. Los eventos del framework se traducen a `chat-protocol/1`:
`LlmResponseEvent` (streaming) a `text.delta`/`thinking.delta`, `ToolStartedEvent`/`ToolCompletedEvent` a
`tool.started`/`tool.completed` (con entrada, salida, tiempo y error). El paso hace streaming salvo que el perfil o el
proveedor digan `UseStreaming=false`.

Con `claude-code` en su `ToolMode` por defecto (`Native`), el servidor detecta que las herramientas del framework no llegarían
al modelo, avisa con un `notice` (`tools.unsupported`) y no las envía. Para usarlas con Claude Code hay que poner `ToolMode` a
`InProcess` o `Tags`; con OpenAI, Gemini, Ollama y los demás funcionan tal cual.

Las casillas del panel se guardan en `localStorage`. Lo que depende del servidor viaja en `MessageRequest.options` del turno y
el servidor lo respeta; lo demás son props del kit:

| Casilla | Qué hace | Dónde |
|---|---|---|
| Herramientas (una por una) | El servidor ofrece al modelo solo las marcadas: `options.tools = ["get_current_time", ...]` | servidor |
| Iteraciones de herramientas | Campo numérico, vacío por defecto y con el límite del servidor como texto de ejemplo (`maxToolIterations` de `GET /api/chat/models`); viaja como `options.maxToolIterations` y el servidor lo mantiene entre 1 y 1000 | ambos |
| Tiempo máximo (min) | Campo numérico, vacío por defecto y con el límite del servidor como texto de ejemplo (`turnTimeoutMinutes` de `GET /api/chat/models`); viaja como `options.turnTimeoutMinutes` y el servidor lo mantiene entre 1 y 1440 | ambos |
| Nivel de feedback, llamadas a herramientas, inspector, razonamiento | `feedbackLevel`, `showToolCalls`, `toolInspector`, `showThinking` de `ChatView` (con un nivel elegido, las tres casillas quedan desactivadas: un filtro explícito ganaría al nivel) | cliente |
| Adjuntos | Botón de clip del cuadro de mensaje («Adjuntar ficheros», el `attachments` de `ChatView`): sube a `POST .../attachments`; el turno lleva `options.attachments = [ids]` | ambos |
| Selector de modelo | Desplegable en la `toolbar` con los perfiles y los `Models` de cada proveedor; viaja como `options.profile` (`options.role` se acepta como alias) o `options.modelRef = { profileId, modelId }` (la misma forma que devuelve `turn.start`) | ambos |
| Selector de razonamiento | Desplegable junto al de modelo con los niveles de la opción que el servicio del perfil o proveedor elegido marca con `x-reasoning` (`GET /api/chat/models` devuelve por perfil y proveedor `reasoning = { key, levels, closed, value }`, con el valor efectivo); viaja como `options.reasoning` y el servidor lo pone en esa clave solo para ese turno, sin tocar la configuración | ambos |
| Markdown, Mermaid, resaltado de código | Activados por defecto con `loadRichMarkdown()` de `@jlrozano/aitaskagent-chat/rich`; Markdown apagado sustituye el renderizador `text` por texto plano. Mermaid usa el visor del kit (react-super-mermaid); las casillas de barra, tema, fondo y PNG transparente del visor fijan `mermaidViewer.toolbar`, `defaultTheme`, `defaultPattern` y `exportOptions.transparent` (lo elegido en el visor se guarda en `kitsdemo.mermaidTheme`, `.pattern` y `.png`); «Formatear JSON» y «Altura máx. de código» fijan `prettyJson` y `codeMaxHeight` | cliente |
| Etiquetas propias, estado vacío propio | `labels` y `emptyState` | cliente |

#### Herramientas (`Tools/`)

| Herramienta | Qué hace |
|---|---|
| `get_current_time` | Hora local y UTC del servidor. |
| `web_fetch(url)` | Descarga una página http(s) y devuelve su contenido principal en **Markdown**: [SmartReader](https://github.com/Strumenta/SmartReader) 0.12.0 (port de Mozilla Readability, Apache-2.0) elige el artículo y [ReverseMarkdown](https://github.com/mysticmind/reversemarkdown-net) 6.4.1 (MIT) lo convierte; sin artículo, pasa la página entera por ReverseMarkdown sin scripts ni estilos. Máx. 1 MB descargado, 15 s y `KitsDemo:WebFetch:MaxChars` caracteres de texto devueltos (12 000 por defecto); si corta, lo dice al final: `[Truncated: showing the first N of M characters.]` (`M+` si además la descarga se paró en 1 MB). |
| `web_search(query)` | Solo se ofrece si hay buscador configurado (ver abajo). |
| `create_download(name, content)` | Guarda un texto como fichero descargable de la sesión y devuelve solo JSON: `{"fileId","name","size","url"}` (`url` = `/api/files/{fileId}/{name}`). Ver *Ficheros descargables*. |
| `view_file`, `write_to_file`, `replace_file_content`, `multi_replace_file_content`, `list_dir`, `find_by_name`, `grep_search`, `view_file_outline`, `view_code_item` | Las herramientas de fichero de `AITaskAgent.FileTools`, confinadas a una carpeta. Ver *Herramientas de fichero*. |

**Herramientas de fichero**: `services.AddFileTools(carpeta)` las registra y el catálogo del chat las ofrece. La carpeta
es `App_Data/workspace` bajo la carpeta de datos (`KitsDemo:FileTools:Directory`, relativa a la carpeta de datos o
absoluta); las rutas relativas se resuelven contra ella y una ruta de fuera se rechaza, así que con la carpeta por
defecto `llm.json` queda fuera de su alcance. En la pestaña Chat salen desmarcadas porque leen y escriben en el disco
del servidor. Los agentes de serie no las tienen; sí un agente que las liste en sus `tools:` o uno creado con ellas. La
raíz es una por proceso (`FileToolsConfiguration` es estática): todas las sesiones y agentes comparten la carpeta.

**Ficheros enteros.** Aquí `view_file` lee un fichero entero en una llamada: `KitsDemo:FileTools:MaxViewLines` (líneas por
llamada) y `KitsDemo:FileTools:MaxLineChars` (caracteres por línea) valen 0, sin límite, por defecto; los del paquete son
800 y 2000. `KitsDemo:FileTools:MaxSearchLineChars`, los caracteres de cada línea que enseña `grep_search`, también vale 0
(el del paquete es 300). `view_file` lee además varios ficheros en una llamada (`AbsolutePaths`, un `.pas` y su `.dfm`,
por ejemplo). Para que lo ya leído siga en las peticiones del turno, la demo desactiva la ventana deslizante del framework
(`AITaskAgent:Conversation:UseSlidingWindow`, `true` en el framework, con 8192 tokens) salvo que la configuración diga otra
cosa: si se pasa del contexto del modelo, el proveedor responde con un error. Con `claude-code` en `ToolMode` `InProcess`, Claude
Code por sí solo no enseña al modelo un resultado de herramienta de más de unos 50 000 caracteres (lo guarda en un fichero
que aquí el modelo no puede abrir), así que la demo pone la opción del proveedor `InProcessMaxResultSizeChars` a 500 000, el
máximo que admite Claude Code, en cada petición que no la traiga; `llm.json` no se toca. Gana un valor puesto en el
proveedor o en el perfil, y `KitsDemo:ClaudeCode:MaxResultSizeChars` cambia el defecto de la demo (0: se queda el límite de
Claude Code). Un resultado de más de 500 000 caracteres, contando juntos los ficheros de una llamada a `view_file`, sigue
sin llegar: ver [File tools](../../docs/guides/file-tools.md#other-settings).

**Anti-SSRF de `web_fetch`**: solo http(s), sin credenciales en la URL; rechaza loopback, redes privadas (10/8, 172.16/12,
192.168/16, 100.64/10), link-local (169.254/16, incluida la metadata de la nube), multicast, reservadas e IPv6 equivalentes,
y los nombres `localhost`/`.local`/`.internal`. La comprobación se hace sobre la URL y otra vez sobre la dirección a la que
conecta el socket (anti DNS rebinding); las redirecciones se siguen a mano (máx. 5) y cada salto se valida. Sin proxy
(`UseProxy=false`): detrás de un proxy corporativo obligatorio `web_fetch` no podrá salir. `web_search` no lleva este
bloqueo, porque habla con el buscador que fija la configuración del servidor y no con URLs del modelo.

#### Búsqueda web: configuración

`web_search` es un proveedor enchufable (`ISearchProvider`) que se elige en `SearchProviderFactory`:

1. **Tavily** si hay clave: variable de entorno `TAVILY_API_KEY` o `KitsDemo:Search:TavilyApiKey`. Plan gratuito: 1000
   créditos al mes, con clave (https://tavily.com).
2. **SearXNG** si hay `KitsDemo:Search:SearxngUrl`: autoalojado, sin clave, API JSON (`GET /search?q=...&format=json`; hay
   que tener `json` en `search.formats` del `settings.yml` de la instancia). **Por defecto apunta a
   `http://127.0.0.1:8888`** (`appsettings.json`).
3. Si no hay ninguno (vacía las dos claves), la herramienta **no se ofrece** al modelo y la casilla sale desactivada.

`KitsDemo:Search:Provider` (`tavily` | `searxng`) fuerza uno. Para otro buscador, se implementa `ISearchProvider` y se cambia
la fábrica. Con la URL de SearXNG por defecto y la instancia parada, `web_search` se ofrece pero falla al llamarse (el modelo
recibe el error).

#### Adjuntos

`POST /api/chat/sessions/{id}/attachments` (multipart, campo `file`; `DELETE .../{attachmentId}` lo quita). Límites: 10 MB
por fichero, 5 pendientes por sesión, tipos por extensión: **imágenes** (png, jpg, webp, gif) y **PDF** viajan como
`MessageAttachment` del framework solo en ese turno (`OnConversationCreated`; ver
[Attachments](../../docs/guides/attachments.md), también para qué proveedores aceptan imagen o PDF); los **ficheros de texto**
(txt, md, csv, json, yaml, código…, UTF-8, hasta 100 000 caracteres) se pegan en el mensaje. Todo en memoria: se pierde al
reiniciar. Los adjuntos no se guardan en el historial de turnos siguientes. El kit no modela adjuntos en `send`, así que la
burbuja del usuario no los pinta; el servidor emite un `notice` con los nombres y `turn.start.attachments` con el número.

#### Endpoints del chat

`GET /api/chat/models`, `GET /api/chat/tools` y, bajo `/api/chat/sessions/{id}`, `POST /messages` (el turno, como stream SSE de
`chat-protocol/1`), `POST /cancel`, `POST /attachments` y `DELETE /attachments/{attachmentId}`. Los endpoints del editor de
configuración los monta `MapLlmConfigEndpoints()` bajo `/api/llm-config`.

</details>

<details>
<summary><strong>Ficheros descargables</strong></summary>

`create_download` la tienen el chat (casilla), el principal (`tools:` de `principal.md`) y todos los subagentes (herramienta
común, `SharedToolNames`). La sesión sale del contexto: la clave `DownloadStore.SessionMetadataKey` de `Metadata` (el chat pone
`chat:{sessionId}`) o, si no está, la clave de conversación de los agentes (el `sid` de la pestaña Agentes); sin sesión, la
herramienta falla. El fichero se guarda como `{id}.bin` (id = 16 bytes aleatorios en hex), creado nuevo y en UTF-8 sin BOM; el
índice (sesión, nombre, tamaño, fechas) vive en memoria, así que un reinicio olvida los ficheros y la purga borra después lo
que quede en disco sin tocar durante la retención. El nombre se sanea: sin carpeta (`/` ni `\`), sin caracteres de control ni
`<>:"|?*`, sin espacios ni puntos en los extremos, `_` delante de un nombre reservado de Windows (`CON`, `con.txt`, `COM1`…),
recortado conservando la extensión, y `fichero.txt` si no queda nada.

| Endpoint | Respuesta |
|---|---|
| `GET /api/files?sid=X` | `200 { files: [ { id, name, size, createdAt, url } ] }`, el más nuevo primero; `400` sin `sid` válido |
| `GET /api/files/{id}/{name}?sid=X` | El fichero, siempre como adjunto: `Content-Disposition: attachment` (con `filename*` UTF-8), `Content-Type: application/octet-stream`, `X-Content-Type-Options: nosniff`, `Cache-Control: no-store`, `Content-Security-Policy: sandbox`. `404` si el id no existe, es de otra sesión, el nombre no coincide o falta `sid`. Renueva la retención |
| `DELETE /api/files/{id}?sid=X` | `204` o `404` |
| `DELETE /api/files?sid=X` | `200 { deleted: n }` (el cliente lo llama en «Nueva sesión»); `400` sin `sid` válido |

`sid` = `^(chat:)?[A-Za-z0-9._-]{1,80}$`. Configuración (`KitsDemo:Downloads`): `Directory` (relativa a la carpeta de datos; por
defecto `%TEMP%/KitsDemo/downloads`), `MaxBytes` (5 MiB, en bytes UTF-8), `MaxNameLength` (100), `MaxFilesPerSession` (50),
`RetentionMinutes` (1440, deslizante, desde la creación o la última descarga) y `SweepMinutes` (60: la purga corre al arrancar
y luego cada intervalo). En el chat, tras el `tool.completed` de un `create_download` que funcionó llega un `notice` con
`code: "kd.file"` y el JSON de la herramienta en `message`; `/demo fichero` crea de verdad un `demo.md` de ejemplo sin modelo
(vale cualquier `/demo` cuyo texto lleve `fichero` o `file`). En modo simulado, «dame un fichero…» o «descárgalo» (este con la
última respuesta del principal como contenido), o sus equivalentes ingleses «give me a file…» y «download it», hacen que el
principal llame a `create_download` y conteste con el enlace.

En el cliente, cada fichero tiene una tarjeta en el hilo (nombre, tamaño y botón de descarga; «ya no está disponible» si se
borró) y una entrada en la lista de ficheros del panel lateral, con su papelera, en las dos pestañas. Todo enlace a
`/api/files/` lleva el `sid` de la pestaña (`chat:{sessionId}` en el chat), y el que escribe el modelo en su texto lo recibe al
pulsarlo, también con el botón central o el menú contextual. «Nueva sesión» (Agentes) y «Nueva conversación» (Chat) borran
los ficheros de la sesión que se deja.

</details>

<details>
<summary><strong>Pestaña Agentes: cómo funciona</strong></summary>

Demo del coordinador con subagentes ([guía del coordinador](../../docs/guides/agent-coordinator.md)) con el flujo **en
segundo plano**: cada POST devuelve 200 al instante y todo lo que pasa llega por **un SSE aparte, largo, por sesión**. Un
principal coordina tres subagentes: `researcher` (con `web_fetch` y, si hay buscador configurado, `web_search`), `writer` (con
las skills `excalidraw-diagrams` y `redaccion-concisa`; pregunta al usuario el tono con `ask_user`) y `reviewer` (con
`redaccion-concisa`; pregunta al coordinador con `ask_coordinator`). `get_current_time` y `create_download` son compartidas
(`SharedTools`): las tienen todos los subagentes, también los creados; el principal tiene `create_download` por su propio
fichero y nunca `get_current_time`. El principal coordina e integra, de modo que delega lo especializado o largo y hace él la
síntesis y el montaje final, o presenta tal cual el entregable de un agente con `present_result`. También puede preguntar al
usuario, con el `ask_user` que le añade el propio coordinador.

Entre el hilo y el cuadro de mensaje, la franja `activity` del kit muestra una línea por subagente vivo del último flujo (en
marcha o en reposo): trabajando, en cola, esperando al coordinador o esperando tu respuesta (resaltado, con la pregunta como
detalle), con su cronómetro, que en reposo se queda quieto. Los que terminan, fallan o se cancelan salen de la franja, y sin
ninguno no ocupa espacio. La casilla «Subagentes activos sobre el cuadro de mensaje» (grupo «Vista» del panel, marcada por
defecto, guardada en `localStorage`) la oculta; no viaja al servidor.

Cada tarjeta viva del panel de procesos tiene **Detener**, que pide confirmación en la misma tarjeta y llama a
`POST .../processes/{processId}/cancel`; la tarjeta queda en «Deteniendo…» hasta que llega su `agent.completed`. La franja
`activity` no lleva el botón porque el `ActivityItem` del kit no tiene hueco para acciones. **Nueva sesión** cancela el flujo
en marcha o descarta el que está en reposo y abre otra sesión **solo en esa pestaña**: el `sid` de cada pestaña vive en
`sessionStorage`, `localStorage` guarda el último, que es el que abre una pestaña nueva, y `?sid=<id>` abre esa sesión en la
pestaña sin cambiar la de las demás (al pulsar «Nueva sesión» el parámetro sale de la URL).

**Frases del guion.** El principal de guion decide qué hacer por las frases de tu mensaje, que reconoce en español y en inglés
sea cual sea el idioma de la interfaz y sin que cuenten mayúsculas ni acentos (`ask me`, `ask me while` y `redo` solo cuentan
como palabras completas). Lo que contesta, preguntas y opciones incluidas, sale en el idioma de la interfaz, y una petición
sin ninguna de estas frases lanza en paralelo a `researcher` y `writer`.

| Frase | También en inglés | Qué hace el principal de guion |
|---|---|---|
| `revis…` (`revisa`, `revísala`) | `review` | Añade a `reviewer` al lanzamiento |
| `pros y contras` | `pros and cons` | Propone un plan con `run_plan` (ver *Planes*) |
| `Cambiar…` (solo, tras un plan propuesto) | `Change…` | Pregunta qué cambiar; cualquier otra respuesta hace que proponga el plan de nuevo con ese cambio |
| `pregúntame` | `ask me` | Pregunta el formato antes de lanzar nada (ver abajo) |
| `pregúntame mientras` | `ask me while` | Lanza los agentes y pregunta por el público (ver abajo) |
| `rehaz…` (`rehazlo`) | `redo` | Un informe sobre lo que produjeron los flujos anteriores, con `inputs` y `present_result` |
| `dame un fichero` | `give me a file` | Llama a `create_download` con una nota de ejemplo y contesta con el enlace |
| `descárgalo` | `download it` | Llama a `create_download` con su última respuesta como contenido |
| `crea un agente` | `create an agent` | Pide al creador de agentes uno nuevo para la conversación |
| `usa el agente X para …` | `use the agent X to …` (o `for …`) | Lanza a X con `launch_agent` |
| `para` / `detén` / `cancela` (`al` \| `a la` \| `el`) X, al principio | `stop` / `cancel` (`the`) X | Detiene a X con `cancel_agent` (ver abajo) |

Dos de ellas, en el mensaje que arranca un flujo, hacen que el principal te pregunte con el `ask_user` del coordinador:

- **«pregúntame»** (sin «mientras» detrás), p. ej. «Prepara una nota sobre energía solar, pero antes pregúntame el formato»:
  el principal pregunta de inmediato «¿Qué formato prefieres para el resultado?» con tres opciones y no lanza ningún agente.
  El flujo **no termina**: se queda esperando solo esa respuesta. El siguiente mensaje es la respuesta (`delivery: posted`),
  que despierta al principal en ese mismo flujo; este sigue el guion normal sobre la petición original y los encargos de los
  agentes llevan lo elegido.
- **«pregúntame mientras»**, p. ej. «Prepara una nota sobre energía solar y pregúntame mientras lo que necesites»: lanza los
  agentes y, en esa misma activación, pregunta «¿A qué público va dirigido?» con dos opciones. La respuesta se envía como un
  mensaje normal con el flujo vivo (`delivery: posted`) y el principal la reconoce. La pregunta del `writer` sobre el tono
  sigue su camino aparte (`/answers`).

El mensaje que sigue a una pregunta del principal se toma siempre como su respuesta, así que en él las frases no cuentan.
También si el flujo que preguntó se canceló: entonces la respuesta arranca un flujo nuevo (`delivery: started`) sobre la
petición original.

**Parar un subagente se le pide al coordinador**, en lenguaje natural: «para al writer», «detén la investigación», «cancela al
revisor». El principal tiene la herramienta `cancel_agent` (por `processId` o por nombre de agente si solo tiene un proceso
vivo, con un motivo opcional) y su prompt le dice que la use cuando el usuario pide parar un agente. Es la misma cancelación
que `/cancel`: lo hecho se conserva y llega el `agent.completed` del proceso con `status: "cancelled"` y el motivo en `error`
(«cancelled by the coordinator: …»). Si el agente no tiene ningún proceso vivo, ya terminó o tiene varios, el principal lo
dice (con varios, pregunta cuál). Solo ve los procesos de su flujo y no puede parar los que lanzó un comando del usuario
(`/create-agent`). En modo simulado, un mensaje que **empieza** por «para / detén / cancela (al | a la | el) X», o por «stop /
cancel (the) X», es una orden de parada: X es el nombre del agente o «investigación», «redactor», «revisión»… («research»,
«writing», «review» en inglés); una palabra que no nombra ningún agente solo cuenta tras «agente» o «agent» («para al agente
foo»), así que «Para mañana, prepara…» sigue siendo una petición. Como primer mensaje de un flujo no encuentra nada que parar,
porque cada flujo tiene sus procesos, y no lanza agentes.

**Con un modelo real** se desmarca el modo simulado y se elige perfil. El principal y los subagentes usan ese perfil
(proveedor, modelo e inferencia; cada agente lleva sus propias instrucciones). El coordinador funciona con herramientas del
framework, así que con `claude-code` hace falta `ToolMode` `InProcess` o `Tags`; si no, el servidor rechaza el arranque con un
409 que lo explica. Un flujo real hace varias llamadas al modelo por agente.

#### Planes: `run_plan`

Cuando los pasos dependen unos de otros (investigar, redactar con lo investigado, revisar), el principal **planifica** en lugar
de lanzar todo a la vez: su prompt (`catalog/principal.md`) le pide investigar en paralelo lo que es independiente (los pros y
los contras a la vez), consolidar y redactar con todo ello y revisar al final, con `run_plan` (ver «Plans and workflows» en la
guía). `run_plan` es una herramienta del principal (`AgentToolNames.RunPlan`), no un comando, una skill ni un agente. El
coordinador ejecuta el plan con el motor del framework y pasa a cada paso solo los resultados del paso anterior. Un plan solo
tiene `AgentStep` (un agente y su encargo), `GroupStep` (pasos en secuencia) y `ParallelStep` (ramas a la vez), con 8 niveles
de anidamiento y 60 pasos como mucho. Un trabajo de un solo paso, o de pasos que nadie usa después, se lanza directamente como
siempre.

- **Confirmación.** Un plan de más de un paso de agente se propone antes con el `ask_user` del coordinador: la tarjeta de
  pregunta de siempre, con una línea por paso y las opciones **Ejecutar** y **Cambiar…**. Los textos de la demo están en
  `Agents/Prompts/coordinator/en/` y `coordinator/es/` (`plan-confirm-question.md`, `plan-outline-parallel.md`,
  `plan-option-run.md`, `plan-option-change.md`), que sustituyen a los del paquete en el idioma del flujo, de modo que en
  inglés las opciones son «Run» y «Change…». «Ejecutar» arranca el plan sin despertar al principal; cualquier
  otra respuesta le llega como respuesta a su pregunta, con una nota de que el plan no se aprobó, y propone otro.
  `principal.question` lleva además `plan` (el árbol del plan) y `GET .../state` lo devuelve en `principalQuestion.plan`.
- **Eventos.** El plan es un proceso (`p-N`, agente `plan`) y cada paso de agente otro (`p-N.M`): `agent.started` lleva
  `planId` y `planStep`, y `plan.started` (`processId`, `title`, `workflow`, `confirmed`, `plan` con `processId`, `title` y
  `root`, el árbol de pasos con el `processId` de cada paso de agente) llega tras el `agent.started` del plan. El fin del plan
  es su `agent.completed`.
- **Vista.** El hilo muestra una tarjeta del plan con sus pasos numerados como en la pregunta (1a, 1b, 2…) y el estado de cada
  proceso, y el panel agrupa los procesos de los pasos bajo el del plan («Detener» en el plan los detiene todos). Cada paso
  muestra la tarea que le da el plan, no la que compone el coordinador con el `brief`.
- **Grafo del plan.** La tarjeta del plan lleva además, plegable, el grafo del plan con el aspecto del lienzo del diseñador:
  cada paso de agente es una caja (agente, `processId` y estado), las secuencias y los bloques en paralelo son marcos que
  envuelven a sus hijos, y las flechas marcan el orden. El estado de cada nodo (pendiente, en cola, en curso, espera
  respuesta, completado, fallido, cancelado; «no se ejecutó» si el plan acabó sin llegar a él) sale en vivo de los eventos de
  sus procesos `p-N.M`, y el de un bloque, de sus hijos. Está desplegado mientras el plan corre (un plan que se pinta ya
  terminado empieza plegado). Pulsar un paso (o Intro sobre él) despliega el panel, lo lleva hasta su proceso y lo resalta.
  La tarjeta de confirmación muestra el mismo grafo, todo pendiente, antes de «Ejecutar» (sale del `plan` de
  `principal.question`, o de `principalQuestion.plan` de `GET .../state` tras una recarga). Un flujo de trabajo YAML se pinta
  igual. Sigue el tema claro u oscuro del sistema. Es una copia mínima de
  `Samples/WorkflowDesignerWeb/ClientApp/src/features/canvas` (`ClientApp/src/planGraph/`), con `@xyflow/react` 12.12.0 y
  `@dagrejs/dagre` 3.1.1, y se carga bajo demanda (`React.lazy`): su trozo solo se descarga la primera vez que hay un plan que
  pintar.
- **Flujos de trabajo.** `Agents/Prompts/workflows/*.yaml` se copia a `agents/workflows/` en la salida y es el
  `WorkflowsDirectory` del coordinador: planes escritos de antemano que el principal ejecuta por nombre (`run_plan` con
  `workflow`), con los mismos tres tipos de paso y los mismos límites; un fichero que no se analiza o que usa otro tipo de paso
  se deja fuera con un aviso. La demo trae `reviewed-note.yaml` (redactar una nota y revisarla).

En modo simulado, con «Cambiar…» el principal pregunta qué cambiar; con otro texto, propone el plan de nuevo con ese cambio.

#### Resultados entre flujos: `inputs` y `present_result`

Los procesos son de la **conversación**, no del flujo: la demo pone el `sid` como clave de conversación y registra un
`FileAgentResultStore` en `App_Data/agent-results` (`KitsDemo:Agents:ResultsDirectory`, relativo a la carpeta de datos;
ignorado por git), un JSON por proceso en una carpeta por conversación. Por eso los ids siguen de un flujo a otro (el segundo
flujo de una sesión empieza en `p-3` si el primero usó `p-1` y `p-2`), y el principal ve en `list_agents` los procesos
terminados de flujos anteriores (`earlierProcesses`): los lee, se los pasa a otro agente con `inputs` o los presenta con
`present_result`, pero no puede escribirles ni cancelarlos.

- **`inputs`** en `agent_<nombre>` y `launch_agent`: ids de procesos terminados cuyo resultado el coordinador añade a la tarea,
  tal cual, con una cabecera por proceso. Si pasan de `MaxInputCharacters` (60 000), el lanzamiento se rechaza con el tamaño
  de cada uno; no se trunca nada. `agent.started` lleva `inputs`.
- **`present_result(processId, intro?)`** publica el resultado como respuesta del principal, sin que el modelo lo reescriba, y
  cierra su turno. Llega al cliente como el texto (`text.delta`) de esa activación del principal, con su Markdown completo; la
  escena de Excalidraw que lleve (un bloque ` ```excalidraw `) la dibuja el kit de chat.

**Caducidad.** La purga del almacén borra una conversación cuando lleva `SessionIdleMinutes` (1440) sin actividad, el mismo
plazo con el que se retira la sesión; al retirar una sesión, la demo borra además sus resultados en ese momento. Un flujo nuevo
de una sesión viva siempre encuentra los anteriores.

#### Ficheros de agente

Los agentes de esta pestaña son ficheros de agente del paquete, con el formato de
[Agent files and catalogs](../../docs/guides/agent-coordinator.md#agent-files-and-catalogs). Están en
`Agents/Prompts/catalog/`, que se copia a `agents/catalog/` en la salida: `principal.md` (`mode: primary`), `researcher.md`,
`writer.md` y `reviewer.md` (`mode: subagent`) y `creator.md`, el creador de agentes. Cada fichero lleva un frontmatter (`name`,
`description`, `mode` y las `tools` y `skills` que puede usar) y el system prompt como cuerpo.

`AgentsDemoCatalog` lee la carpeta con `AgentCatalog.LoadDirectory` al primer uso y conserva ese catálogo mientras vive el
proceso, así que un cambio en un fichero pide reiniciar la demo. `creator` queda fuera del catálogo que ve el principal
(`Without`) y corre como `CreatorAgent` del coordinador. Todos los agentes corren en el perfil del flujo (el perfil elegido o
el modelo de guion) mediante `AgentResolution.ProfileFor`, salvo un agente del catálogo o `creator` cuya modificación
(Configuración → Agentes) nombre un perfil: corre en ese perfil si existe y puede llamar a herramientas, y en el del flujo si
no; el principal corre siempre en el del flujo, y con el modelo de guion lo hacen todos. Una herramienta o skill que la demo no ofrece (`web_search` sin
buscador, una skill sin registro de skills) se le quita al agente, no lo invalida.

#### Prompts

`principal-creation.md` (se añade con la creación de agentes activa) y `agent-tool-limit.md` (el aviso cuando un agente agota
sus llamadas a herramientas) son `.md` de `Agents/Prompts/` que se copian a la salida bajo `agents/` junto con los ficheros de
agente. Se leen con el `FileTemplateProvider` del framework, una vez al primer uso, y se cambian sin compilar en la carpeta de
salida; si falta uno, el error dice cuál. En las subcarpetas `coordinator/en/` y `coordinator/es/`, cada `.md` sustituye, en el
idioma del flujo, el texto del coordinador del mismo nombre (cabeceras del mensaje de despertar, bloque de `inputs`, instrucciones del creador…), que son plantillas del
framework con sintaxis `{{ nombre }}` renderizadas con un modelo tipado (ver «Prompt templates» en la guía); sin ella, se usan
los del paquete. La fuente es `Agents/Prompts` y no `agents/` porque en un sistema de ficheros sin mayúsculas sería la carpeta
de código `Agents`.

#### Comandos, skills y creación de agentes

Un mensaje que empieza por `/` no va al principal, porque lo enruta el coordinador. Al escribir `/` se abre el menú del kit
(`slashEntries`, ver `Web/chat/README.md`) con lo que ese flujo admite, que el cliente pide a `GET /api/agents/slash`:

- **Comandos** del paquete: `/help`, `/agents` (los agentes del catálogo, de esta conversación y de la biblioteca; el creador
  aparece en el catálogo), `/create-agent <qué debe hacer>`, `/save-agent <nombre>` (pasa un agente de la conversación a la
  biblioteca) y `/delete-agent <nombre>`. Un comando no despierta al principal: la respuesta llega como aviso en el hilo.
  Tampoco responde la pregunta abierta del principal, que solo responde un mensaje normal o una skill. `/cancel p-N` detiene
  un proceso, igual que el botón «Detener». El cliente pinta cada resultado **por su código** (`command.completed`: `code`,
  `args`, `data`): `/help` y `/agents` desde `data`, el resto con una frase por código; el `message` del paquete solo se
  muestra para un código que el cliente no conoce.
- **Skills** de ejemplo, en `skills/` (carpetas `SKILL.md`, copiadas a la salida): las dos son visibles para el modelo: los
  agentes que las citan (`writer` las dos, `reviewer` `redaccion-concisa`) las ven en su índice y las cargan con `load_skill`
  cuando les sirven; el principal no cita ninguna (`principal.md`), así que solo recibe la skill que llama el usuario.
  `excalidraw-diagrams` no lleva `disable-model-invocation` (el valor por defecto, `false`) y `redaccion-concisa` escribe
  `disable-model-invocation: false` de forma explícita. `/skill <argumentos>` envía los argumentos al principal como mensaje
  tuyo, con la skill en su system prompt solo para esa activación (sin argumentos, una nota breve de que llamaste a la skill);
  igual que un mensaje normal, responde la pregunta abierta del principal. Con `/excalidraw-diagrams <qué quieres dibujar>` el
  principal de guion responde con una escena de Excalidraw. La activación llega como `skill.activated` y el cliente la pinta
  como una nota.
- **Agentes**: `/nombre <encargo>` lanza ese agente con el encargo, sin pasar por el principal. Vale para los del catálogo
  (`/researcher …`, `/writer …`; el creador no, su entrada es `/create-agent`) y para los creados, de la conversación o de la
  biblioteca. Es un proceso normal: sale en la franja y en el panel con «por /nombre», su resultado va al almacén de
  resultados y, al terminar, despierta al principal, que lo presenta o lo integra como con los que lanza él (recibe una nota de
  que lo lanzaste tú). El comando acaba en cuanto el proceso arranca (`command.completed` con `code: "agent.launched"`,
  `args.name`, `args.processId` y `processId`). Sin encargo, `/nombre` da `command.usage` con el uso. El menú `/` los marca
  como **agente** con el uso `/nombre <encargo>`; `GET /api/agents/slash` lista los del catálogo y, con la creación activa, los
  de la biblioteca y, con `sid`, los de esa conversación, y el cliente lo vuelve a pedir cuando cambian los agentes de la
  sesión. `/help` también los lista.
- **Precedencia**: si un nombre es a la vez comando, skill y agente, gana el comando; entre skill y agente, la skill. El agente
  sigue pudiéndolo lanzar el principal por su nombre.
- Un `/nombre` que no puedes llamar (apagado en la pestaña Configuración, ver más abajo) se rechaza con `command.completed`,
  `status: "failed"`, `code: "command.notUserInvocable"`, `args.name` y `args.kind` (`command`, `skill` o `agent`), y no
  se ejecuta nada. El menú, `/help` y `GET /api/agents/slash` dejan fuera esas entradas.
- Un `/nombre` que no existe no llega al modelo ni responde la pregunta del principal: `command.unknown` lleva el código, las
  entradas válidas y, si hay un nombre parecido, `args.suggestion`; el cliente lo muestra con la lista.

**Creación de agentes.** Con la creación activa (por defecto; casilla «Creación de agentes» del panel, opción `creation` del
flujo), el catálogo lleva el **creador** y el principal recibe `launch_agent` para lanzar por nombre los agentes creados. Se
crea de dos maneras: tú con `/create-agent …`, que arranca el creador como proceso tuyo (sale con «por /create-agent») y guarda
el agente en la **biblioteca**; o el principal, cuando le pides «crea un agente que …», que lo deja en la **conversación**
(solo esta sesión; `/save-agent` lo pasa a la biblioteca). El creador puede dar al agente los perfiles configurados
(`profile`; en modo simulado, solo el de guion), las herramientas de la demo (`get_current_time`, `web_fetch`, `web_search`) y
las dos skills; una skill concedida le llega como automática, aunque su fichero diga `invocation: explicit` (una con
`disable-model-invocation: true` no se puede conceder). Cada creación emite `agent.created` y el hilo muestra
una tarjeta con modelo, herramientas, skills, prompt y lo que pediste y no se le pudo conceder. Un `/create-agent` puede crear
varios agentes (un equipo): el aviso del comando muestra una tarjeta por agente y `command.completed` los lista todos
(`args.name` es el primero, `args.names` todos separados por «, », `args.count` cuántos, y `data` la lista). La sección lateral
de agentes creados lista los de la conversación y los de la biblioteca (`createdAgents` de `GET .../state`).

En modo simulado, el guion reconoce `/create-agent` o «crea un agente que …» con «diagrama», «dibuja» o «esquema» (crea
`dibujante-excalidraw` con la skill de Excalidraw), con «investiga», «web» o «busca» (`investigador-web`, con las tres
herramientas) o con «redacta» o «escribe» (`redactor`, con `redaccion-concisa`); si no, un `agente-…` genérico. Las palabras
inglesas también valen («diagram», «chart», «draw», «sketch»; «research», «search»; «write», «text»), y con la interfaz en
inglés los agentes se llaman `excalidraw-artist`, `web-researcher`, `copywriter` y `agent-…`. Si pide varios («crea dos
agentes: un redactor de avisos y un investigador web», «un equipo de …»), crea uno por parte (separadas por comas, puntos y
comas, «y» o «and»), hasta seis. Si el encargo pide correo, base de datos o imágenes, la tarjeta lo marca como no concedido. «usa el agente X
para …» hace que el principal lo lance con `launch_agent`. Si el nombre ya existe, el creador prueba `-2`, `-3`…

La biblioteca es una carpeta de ficheros, en `App_Data/agent-library` bajo la carpeta de datos (`KitsDemo:DataDir`, o la raíz
del contenido), excluida de git. Configuración (`KitsDemo:Agents`): `SkillsDirectory` (`skills`, relativa a la salida),
`Creation:Enabled` (`true`; con `false` ningún flujo crea agentes, sea cual sea su opción), `Creation:LibraryDirectory`
(`App_Data/agent-library`), `UserSkillsDirectory` (`App_Data/skills`) y `AgentOverridesDirectory`
(`App_Data/agent-overrides`), estas tres relativas a la carpeta de datos.

**Quién puede llamar a qué (Configuración → Skills, Agentes, Comandos).** Las subpestañas leen y cambian los dos indicadores
de cada skill y de cada agente, y encienden o apagan los comandos. Los elementos de serie (las skills de `skills/`, los
agentes del catálogo, los comandos del coordinador y los del anfitrión) conservan sus ficheros, porque lo que cambia va a un
único JSON, `App_Data/invocation-overrides.json` bajo la carpeta de datos (`KitsDemo:InvocationOverridesFile`), que se
superpone a las skills en cada lectura del registro y a los agentes del catálogo y a los comandos (como `DisabledCommands`)
cada vez que se construye el coordinador de un flujo; de ahí que el siguiente flujo y el menú `/` vean el cambio sin
reiniciar. Si ese fichero no se puede leer, se registra el error y se trata como vacío.

Los agentes de la biblioteca no tienen modificación aparte, sino que un cambio reescribe su `.md` a través de la biblioteca y
conserva el resto de los campos. Son también los únicos a los que se puede cambiar la descripción (obligatoria, de 1000
caracteres como mucho) y el perfil, que debe existir en la configuración y sustituye al proveedor y modelo propios si los
tenían. «El modelo puede usarla» sale encendido en una skill salvo que su `disable-model-invocation` efectivo sea `true`:
apagarlo escribe `true` y encenderlo vuelve a lo que dice el fichero, de modo que una skill sin el campo
(`excalidraw-diagrams`) vuelve a estar en el índice de los agentes a los que se concede.

**Skills del usuario.** `DemoSkillStore` es el `ISkillRegistry` de la demo: lee `skills/` (las de serie) y `App_Data/skills/`
(las del usuario, `KitsDemo:Agents:UserSkillsDirectory`) y recarga las dos cuando un `SKILL.md` aparece, desaparece o cambia
de tamaño o de fecha, de modo que una skill creada, editada o borrada desde la pestaña o a mano se ve en la siguiente
lectura. Si dos comparten nombre gana la del usuario, que es la que ven `/api/agents/slash`, `load_skill` y las concesiones
de los agentes. Una skill del usuario no tiene modificación aparte, porque sus interruptores se escriben en su fichero
(volver a encender «El modelo puede usarla» escribe `disable-model-invocation: false`, y la opción «invocation: explicit»
del editor escribe ese campo del primer formato, la única forma de dejar una skill fuera del índice del principal sin
impedir que se conceda a los agentes). Cada escritura compone el fichero, lo analiza
con `SkillDefinition.Parse` del framework antes de tocar el disco y lo sustituye de forma atómica (fichero temporal y
movimiento); las demás claves del frontmatter se conservan y un cambio de nombre mueve la carpeta con sus recursos.

**Modificaciones de agentes.** Un agente del catálogo, `principal` o `creator` conserva su fichero de serie, y su
descripción, su prompt de sistema y su perfil van a `App_Data/agent-overrides/<nombre>.md`
(`KitsDemo:Agents:AgentOverridesDirectory`), un fichero de agente validado con `AgentSpecification.ParseMarkdown` que se
superpone al de serie cada vez que se construye un flujo. Si la modificación queda igual que el agente de serie, se borra en
vez de escribirse, y si deja de analizarse se registra y se ignora. El perfil del principal es el del flujo y no se puede
fijar, y los agentes del sistema no tienen interruptores, porque al principal no se le llama por su nombre y `creator` solo
corre para crear agentes, con `/create-agent` o cuando el principal pide uno. Los prompts que el anfitrión añade tras el del agente (`principal-creation` en el principal
cuando la creación está activa, la plantilla `creator` del coordinador en `creator`) se muestran, pero no se editan aquí.

| Método y ruta | Cuerpo | Respuesta |
|---|---|---|
| `GET /api/invocation` | — | `{ skills, agents, commands, profiles, tools }`, con las descripciones en el idioma de la petición. Skills y agentes llevan `name`, `description`, `userInvocable`, `modelInvocable`, `defaults` (lo que dice su fichero; `null` en un agente de la biblioteca) y `overridden`; las skills añaden `usage`, `origin` (`builtin` \| `user`), `customized` (una skill del usuario que tapa una de serie) y `editable`, y los agentes, `origin` (`system` \| `catalog` \| `library`), `role`, `profile`, `model`, `editable`, `contentOverridden`, `flagsApplicable` y `profileEditable`. Los comandos llevan `name`, `description`, `usage`, `runs` (`deterministic` \| `agent` \| `host`), `agent` (`creator` si usa uno), `enabled`, `defaults` y `overridden`, y `profiles` y `tools` son lo que puede nombrar un agente |
| `PUT /api/invocation/{section}/{name}` | `{ userInvocable?, modelInvocable?, enabled?, description?, profile?, systemPrompt?, tools?, skills? }` (`section` = `skills`, `agents` o `commands`) | El elemento tal como lo lista `GET`. En una skill del usuario los interruptores se escriben en su fichero; en un agente del catálogo o del sistema `description`, `systemPrompt` y `profile` van a su modificación, y un agente de la biblioteca lo admite todo. `400 request.invalid`, `400 invocation.notEditable` (contenido de una skill o de un comando, `tools`/`skills` de un agente que no es de la biblioteca), `400 invocation.flagsNotApplicable` (interruptores de un agente del sistema), `400 invocation.profileNotEditable` (el principal), `400 invocation.descriptionInvalid`, `400 invocation.promptInvalid` (vacío o de más de 64 K caracteres), `400 invocation.profileUnknown`, `400 invocation.toolUnknown`, `400 invocation.skillNotGrantable`, `400 invocation.invalid` (el fichero de agente no se analiza), `413 request.tooLarge` (cuerpo de más de 512 KB), `404 invocation.notFound` |
| `DELETE /api/invocation/{section}/{name}` | — | Restaura los interruptores de un elemento de serie y lo devuelve. `400 invocation.notRestorable` en un agente de la biblioteca, `400 invocation.flagsNotApplicable` en uno del sistema, `404 invocation.notFound` |
| `GET /api/invocation/skills/{name}` | — | El elemento más `file` (`name`, `description`, `argumentHint`, `userInvocable`, `disableModelInvocation`, `body`), `resources` (los demás ficheros de su carpeta, de solo lectura), `warnings` del analizador y `original` (el fichero de serie que tapa una skill personalizada) |
| `POST /api/invocation/skills` | `{ name, description, argumentHint?, userInvocable?, disableModelInvocation?, body }` | `201` con la ficha. `400 skills.invalid` (nombre fuera de minúsculas, dígitos y guiones simples, hasta 64; descripción vacía; fichero que el analizador rechaza), `409 skills.exists`, `413 skills.tooLarge` (`SKILL.md` de más de 256 KB) |
| `PUT /api/invocation/skills/{name}/content` | igual que `POST` | La ficha; un `name` distinto renombra la carpeta. `400 skills.notEditable` en una skill de serie, y `404`, `409` y `413` como arriba, y `500 skills.io` (no se pudo escribir la carpeta) |
| `DELETE /api/invocation/skills/{name}/content` | — | `{ deleted, item }`: borra la carpeta del usuario, e `item` es la skill de serie que tapaba, si la había (es «Restaurar original»). `400 skills.notEditable` en una skill de serie |
| `POST /api/invocation/skills/{name}/duplicate` | — | `201` con la ficha de la copia: la carpeta de serie (hasta 200 ficheros y 4 MB) copiada a la del usuario con los interruptores vigentes. `409 skills.exists` si ya está personalizada |
| `GET /api/invocation/agents/{name}` | — | El elemento más `systemPrompt`, `tools`, `skills`, `mode`, `original` (`description`, `systemPrompt` y `profile` del fichero de serie cuando hay modificación) y `addedPrompts` |
| `DELETE /api/invocation/agents/{name}/content` | — | Borra la modificación de un agente del catálogo o del sistema y lo devuelve como viene de serie; en otro caso, `404 invocation.notFound` |
| `GET /api/invocation/prompts` | — | `{ directory, problem, items }`: las plantillas del coordinador en el idioma de la petición (`source` vale `demo` cuando `agents/coordinator/<idioma>/` la sustituye y `framework` si no) y las del anfitrión (`principal-creation`, `agent-tool-limit`), con su texto; `directory` es donde se sustituyen |

Los errores son `{ code, message }`, con el mensaje en el idioma de la petición.

</details>

<details>
<summary><strong>Pestaña Agentes: endpoints, opciones y eventos SSE</strong></summary>

Una **sesión** (`sid`, la genera el cliente) es una conversación; un **flujo** es una ejecución del coordinador (`flowId` =
`CorrelationId` de la ejecución). Un mensaje con la sesión parada arranca un flujo, con un flujo en marcha va al principal y
con un flujo en reposo lo reanuda. La conversación del principal se conserva entre flujos de la sesión. Todo en memoria.

| Método y ruta (`/api/agents`) | Cuerpo | Respuesta |
|---|---|---|
| `GET /catalog` | — | Agentes del catálogo, valores por defecto de las opciones y `creationAvailable` (`Creation:Enabled`) |
| `GET /slash?creation=true\|false&sid=…` | — | `{ creation, entries }`: comandos, skills y agentes de un flujo arrancado ahora con esa opción (`true` si se omite), cada uno con `kind` (`command` \| `skill` \| `agent`), `name`, `description`, `usage` y `group` (en los agentes, `catalog`, `library` o `conversation`; en lo demás, `null`), y solo lo que el usuario puede llamar. Los agentes son los del catálogo y, con la creación, los de la biblioteca y los de la conversación `sid` (opcional); un comando o una skill del mismo nombre los tapa. Otro valor de `creation` o un `sid` no válido dan `400 request.invalid` |
| `POST /sessions/{sid}/messages` | `{ text, options? }` | `200 { flowId, delivery: "started" \| "posted" \| "resumed" }` sin esperar al modelo (`resumed`: había un flujo en reposo y este mensaje lo reanuda, con su mismo `flowId`); si el principal tenía una pregunta abierta, este mensaje la responde. Errores `{ code, message }` antes de arrancar nada: `request.invalid`, `agents.profileUnknown` (400); `agents.notConfigured`, `agents.configInvalid`, `agents.toolsUnsupported`, `flow.closing` (409) |
| `POST /sessions/{sid}/answers` | `{ processId, questionId, text }` | `200 { accepted: true }`; con el flujo en reposo la respuesta lo reanuda y el cuerpo es `{ accepted: true, delivery: "resumed" }` · `409 question.notPending` (con el flujo en reposo se decide por lo que quedó esperando, sin reanudarlo) · `409 flow.closing` (la pregunta sigue esperando, pero el coordinador está cerrando el flujo por tiempo y ahora no admite respuestas: se reenvía tras `flow.hibernated`) |
| `POST /sessions/{sid}/cancel` | — | `202 { cancelled }`; el final llega por el stream: cada subagente en marcha, en cola o esperando acaba con su `agent.completed` cancelado y después llega `flow.completed`. Con un flujo en reposo lo descarta: borra su contexto guardado, emite el `agent.completed` cancelado de cada proceso vivo (`error`: «cancelled: the flow at rest was discarded») y `flow.completed` con `reason: "cancelled"` |
| `POST /sessions/{sid}/processes/{processId}/cancel` | — | Detiene un proceso (`p-N`). `202 { cancelled: true, delivery: "cancelled" }` con el flujo en marcha (el final llega como `agent.completed` cancelado); con el flujo en reposo lo reanuda con `/cancel p-N` y devuelve `delivery: "resumed"`. `400 request.invalid` (id mal formado) · `409 process.notFound` (no existe o ya terminó) · `409 flow.none` (sin flujo) · `409 flow.closing` |
| `GET /sessions/{sid}/state` | — | No crea la sesión si no existe. `{ sessionId, running, flowId, lastSeq, snapshot, principalQuestion, hibernated, createdAgents }`. `createdAgents`: los agentes de la conversación y de la biblioteca, leídos de donde viven, con `unavailable` si el flujo actual no puede lanzarlos. `hibernated`: hay un flujo en reposo; entonces `running` es `false`, `flowId` es el de ese flujo y `snapshot` es el del momento en que se durmió, con `isClosed: true` y `closeReason` (`idle` o `stepTimeout`). `snapshot` = `AgentFlowSnapshot` del flujo en marcha, con las preguntas pendientes de los subagentes (`pendingQuestions`, cada una con sus `options`, `[]` si no ofrece ninguna) y, en su propio `principalQuestion`, la del principal según el coordinador. El `principalQuestion` de la sesión = `{ flowId, questionId, question, options, askedAt }` o `null`: la pregunta abierta del principal, que sobrevive al flujo |
| `GET /sessions/{sid}/events` | `Last-Event-ID` o `?after=<seq>` | SSE: reproduce el registro de la sesión desde ese `seq` y sigue en vivo; no termina con el flujo. Lo reproducido puede venir compactado (ver *Registro compactado*) |

`options` (solo al arrancar un flujo): `simulated`, `profile` (`role` se acepta como alias), `creation` (creación de agentes;
`true` por defecto, sin efecto si la configuración la apaga), `wakePolicy` (`EachCompletion` \| `AllCompleted`),
`resultDelivery` (`Reference` \| `Inline`), `maxConcurrentAgents` (1-16), `questionTimeoutSeconds` (0 = sin plazo; vale para las
preguntas al usuario de los subagentes y para la del principal), `idleTimeoutSeconds` (segundos que el flujo puede pasar solo
esperando al usuario antes de quedar en reposo; 0 = el de la configuración, `IdleTimeoutMinutes`), `coordinatorTimeoutSeconds`
(segundos que puede durar el paso coordinador en una ejecución antes de cerrar el flujo guardando su estado; 0 = el que calcula
el servidor, ver *Plazos*). `flow.started` devuelve en `options.idleTimeoutSeconds` y `options.coordinatorTimeoutSeconds` los
plazos que se aplican.

Cada evento SSE lleva `id: <seq>` (entero creciente por sesión), `event: <type>` y un JSON con `seq`, `type`, `ts` y `flowId`:

| `type` | Qué es |
|---|---|
| `flow.started` / `flow.completed` | Principio y fin de un flujo (`reason`: `completed`, `error`, `cancelled`) |
| `flow.hibernated` / `flow.resumed` | El flujo queda en reposo (su ejecución termina, el flujo no) y vuelve a ponerse en marcha con el mismo `flowId`. Entre los dos no hay eventos de ese flujo. `flow.hibernated` lleva `reason`: `idle` (solo esperaba al usuario) o `timeout` (se agotó el plazo del paso coordinador) |
| `user.message` | Texto del usuario aceptado (`delivery`: `started`, `posted` o `resumed`); el cliente pinta los mensajes del usuario solo desde aquí. Lleva `questionId` cuando responde la pregunta abierta del principal |
| `user.answer` | Respuesta del usuario aceptada (`processId`, `questionId`, `text`), antes del `agent.answered` que provoca |
| `principal.started` / `principal.event` / `principal.completed` | Una activación del principal y su tráfico: `event` con la forma de chat-protocol/1 (`text.delta`, `thinking.delta`, `tool.started`, `tool.completed`, `usage`). `principal.completed` lleva `questionId` cuando la activación terminó preguntando al usuario |
| `principal.question` | Pregunta del principal al usuario (`activation`, `questionId`, `question`, `options`: de 2 a 4 textos, o `[]` si es abierta) |
| `principal.question_timed_out` | La pregunta del principal venció sin respuesta (`questionId`) y deja de estar abierta; el principal sigue sin ella |
| `plan.started` | Un plan empieza a ejecutarse (ver *Planes*) |
| `agent.started` / `agent.completed` | Activación y fin de un proceso (`processId`, `agent`); `agent.started` se repite en cada reactivación y lleva `origin` (`catalog`, `conversation`, `library`) y, si lo lanzó un comando, `commandId` (`/create-agent`: responde al hilo) o `launchCommandId` (`/nombre <encargo>`: informa al principal) |
| `command.started` / `command.completed` | Un comando del usuario (`commandId`, `command`, `arguments`) y su fin (`status`: `succeeded` \| `failed`; `code`, p. ej. `help`, `agents.list`, `library.notFound`, `process.cancelled`, `command.usage`; `args` y `data` del resultado; `message`, el texto del paquete; y `processId` si lanzó un proceso, como `/create-agent` o `/nombre <encargo>` de un agente, cuyo `code` es `agent.launched`). Todo pasa por la redacción de secretos |
| `command.unknown` | `/nombre` que no es comando, skill ni agente (`name`, `code`, `args` con `name` y, si hay uno parecido, `suggestion`; `message`, `entries`: lo que sí vale) |
| `skill.activated` | Skills puestas en marcha (`skills`, `activation`) |
| `agent.created` | Un agente nuevo (`agent`, `description`, `origin`, `provider`, `model`, `tools`, `skills`, `systemPrompt`, `processId` del creador y `commandId` si vino de `/create-agent` o `/save-agent`) |
| `file.created` | Fichero creado con `create_download` (`fileId`, `name`, `size`, `url`, y `processId` del proceso que lo creó, `null` si fue el principal). Llega tras el `tool.completed` de esa llamada |
| `agent.event` | Tráfico LLM y de herramientas de un subagente, con su `processId` (sale de la ruta del paso que lleva el evento, `StepPath`); solo es `null` si el evento no trae ruta y hay varios procesos del mismo agente en marcha |
| `agent.question` / `agent.answered` / `agent.question_timed_out` | Pregunta de un subagente (`target`: `user` o `coordinator`) y su cierre. `agent.question` lleva `options`, siempre presente: de 2 a 4 textos cuando el subagente ofrece alternativas al usuario, o `[]` si la pregunta es abierta o va al coordinador. La respuesta (`POST .../answers`) sigue siendo texto libre: no se valida contra las opciones |
| `log.truncated` | Lo pedido no está: `trimmed` (anterior a lo que se conserva) o `ahead` (el servidor se reinició; el cliente tira lo pintado y vuelve a leer `GET .../state`) |

</details>

<details>
<summary><strong>Pestaña Agentes: registro compactado, secretos, sesiones y la pregunta del principal</strong></summary>

#### Registro compactado

El registro de cada sesión guarda hasta `EventLogCapacity` eventos (5000). Para que un flujo largo no se coma esa capacidad con
trocitos de texto, **los deltas seguidos de una misma corriente se juntan**: una corriente es la activación del principal o un
proceso de un agente, y el razonamiento y el texto van aparte. El evento unido conserva el `seq` y el sitio del primero y lleva
`merged: { to, count }` (último `seq` que incluye y cuántos junta), mientras que los demás eventos no cambian ni de orden ni de
`seq`. Mientras un lector conectado no ha pasado por esos deltas, no se juntan; una corriente larga y abierta se junta por
tramos, que van creciendo en el mismo evento. Un lector que reconecta a mitad de un tramo unido recibe solo lo que le falta,
con el mismo `merged.to`. La regla del cliente (`agentFlow.ts`) es que, por corriente, se descarta un delta cuyo `seq` no supera
el mayor `seq` o `merged.to` ya aplicado, de modo que recargar a mitad de flujo o al final da el mismo hilo que se vio en vivo.

#### Secretos

Nada de lo que sale al navegador lleva una clave: el texto de los eventos, el JSON anidado (argumentos y resultados de
herramientas, `data` de los comandos), los mensajes del usuario y `GET .../state` pasan por `AgentFlowRedactor`, que cambia por
`***` las `ApiKey` de los proveedores (también las de los `Fallbacks` de un perfil) y la clave de búsqueda. Una clave puede
llegar partida entre deltas, así que el final de un delta que podría ser el principio de una clave se retiene hasta el
siguiente delta de esa corriente o hasta que la corriente termina, y el texto unido del registro también se redacta.

#### Sesiones

Una sesión se crea con su primer mensaje o su primer stream; `GET .../state` no la crea. Se retira cuando lleva
`SessionIdleMinutes` (1440) sin usarse, sin flujo en marcha y sin ningún stream conectado; si tenía un flujo en reposo, se borra
su contexto guardado, y se borran los resultados de sus agentes (`App_Data/agent-results`). La limpieza se hace como mucho una
vez por minuto, al paso de otra petición.

#### La pregunta del principal

Cuando el principal necesita una decisión que solo puede tomar el usuario llama a `ask_user(question, options?)`; `options` son
de 2 a 4 alternativas cortas, y el texto libre siempre vale. La herramienta **es del coordinador** (`CoordinatorAskUserTool`, del
paquete `AITaskAgent.Extensions.Agents`; ver «Questions from the principal» en la guía): la demo no la define ni la asigna, solo
traduce sus eventos. **Cierra el turno** del principal, haya o no agentes trabajando, y no suspende nada, porque la pregunta es
la respuesta de esa activación y queda en su conversación. **El flujo espera**: mientras la pregunta está abierta no termina,
aunque no quede ningún agente en marcha.

- **Eventos de la activación que pregunta**, en este orden: `principal.started`, su tráfico (`principal.event`: razonamiento,
  uso, las herramientas que lanzara antes y el texto que el modelo escribiera junto a la llamada, si lo hay),
  `principal.question` y `principal.completed` con `ok: true` y el mismo `questionId`. Después no hay `flow.completed`: el flujo
  sigue vivo. El texto de la pregunta **solo** viaja en `principal.question`; no llega como `text.delta`, y `ask_user` no produce
  `tool.started` ni `tool.completed`.
- **El siguiente mensaje responde la pregunta abierta.** No hay endpoint de respuesta ni correlación: la sesión guarda como
  mucho una pregunta del principal (una nueva sustituye a la anterior) y el siguiente mensaje aceptado por `POST .../messages`
  la cierra, y su `user.message` lleva el `questionId`. Va al flujo en marcha (`posted`) y despierta al principal como
  `[User message]`. Un mensaje aceptado antes de que `principal.question` esté en el registro no la cierra. El
  `coordinator.answered` del paquete no se traduce: el cierre es ese `user.message`.
- **Plazo.** Con `questionTimeoutSeconds` mayor que 0, si nadie contesta a tiempo el coordinador retira la pregunta y despierta
  al principal con el aviso para que concluya con lo que tiene. Llega `principal.question_timed_out` con el `questionId`, que la
  cierra. Si un mensaje la cerró antes en la sesión, ese evento no se emite: una sola señal de cierre por pregunta. Sin plazo,
  la pregunta espera hasta que el flujo queda en reposo (y allí sigue abierta) o hasta el límite de la ejecución
  (`FlowTimeoutMinutes`).
- **`GET .../state`** devuelve la pregunta abierta en `principalQuestion`, también con el flujo terminado, para el cliente que
  conecta cuando el evento ya no está en el registro.
- **Si el flujo muere con la pregunta abierta** (cancelación, tiempo máximo, error), nadie ha respondido: la pregunta sigue
  abierta en la sesión tras `flow.completed`, y el siguiente mensaje arranca un flujo nuevo sobre la misma conversación
  (`started`) y la cierra con su `questionId`. `POST .../answers` es solo para las preguntas de los subagentes y no la cierra.

</details>

<details>
<summary><strong>Pestaña Agentes: reposo, reanudación y plazos</strong></summary>

Un flujo que **solo espera al usuario** (ningún agente trabajando ni en cola, el principal parado y sin nada pendiente, y una
pregunta abierta: la del principal o la de un subagente al usuario) durante `IdleTimeoutMinutes` (o el `idleTimeoutSeconds` del
arranque) no se queda ocupando una ejecución: el coordinador lo cierra de forma controlada, guarda su estado y la ejecución
termina. El plazo solo corre en reposo y se reinicia con cualquier cosa que pase, de modo que con un agente trabajando no
salta. Lo hace el paquete (`AgentCoordinatorOptions.IdleTimeout`; ver «Rest, saved state and resuming» en la guía); la demo
solo lo configura, recuerda el flujo dormido y lo reanuda.

- **Al dormirse** llega `flow.hibernated` (no `flow.completed`) y la sesión queda libre: `GET .../state` da `running: false`,
  `hibernated: true`, el `flowId` del flujo dormido y su `snapshot`. La pregunta abierta del principal sigue en
  `principalQuestion`.
- **Lo reanuda el siguiente mensaje** (`POST .../messages` devuelve `delivery: "resumed"`): llegan `flow.resumed` y
  `user.message` con `delivery: "resumed"` (y el `questionId` si responde la pregunta del principal), y el principal sigue en
  su siguiente activación, en el mismo flujo. Las `options` de ese mensaje no cuentan: el flujo es el que era.
- **O la respuesta a la pregunta de un subagente** (`POST .../answers`): llegan `flow.resumed` y `user.answer`, y el mismo
  proceso (`processId`) sigue con `agent.answered` y un `agent.started` con la activación siguiente. Una respuesta a una
  pregunta que no está esperando da `409 question.notPending` sin despertar el flujo.
- **`POST .../cancel`** con el flujo dormido lo descarta: sus procesos vivos acaban con `agent.completed` cancelado y llega
  `flow.completed` con `reason: "cancelled"`; el siguiente mensaje arranca un flujo nuevo.
- **Dos POST a la vez** sobre un flujo dormido: uno lo reanuda y el otro lo encuentra en marcha y entra por la cola (`posted`)
  o, si justo estaba cerrando, recibe `409 flow.closing`. Nunca dos reanudaciones.
- La numeración `seq` sigue, y los eventos `principal.*` y `agent.*` de después llevan el mismo `flowId` y los mismos
  `processId`.

Secuencia real de un flujo simulado que se duerme con la pregunta del principal abierta y se reanuda con el mensaje que la
responde (tráfico `principal.event` y `agent.event` omitido):

```text
  1 flow.started
  2 user.message          delivery=started
  3 principal.started     activation=1
  7 principal.question    activation=1 questionId=q-e7e2fba2
  8 principal.completed   activation=1 questionId=q-e7e2fba2 ok=true
  9 flow.hibernated
 10 flow.resumed
 11 user.message          delivery=resumed questionId=q-e7e2fba2
 12 principal.started     activation=2
 31 agent.started         processId=p-1 agent=researcher activation=1
 32 agent.started         processId=p-2 agent=writer activation=1
 33 principal.completed   activation=2 ok=true
 68 agent.question        processId=p-2 agent=writer questionId=q-d932c342
 69 principal.started     activation=3
 70 agent.completed       processId=p-1 agent=researcher status=completed
 74 user.answer           processId=p-2 questionId=q-d932c342
 77 agent.answered        processId=p-2 agent=writer questionId=q-d932c342
 79 agent.started         processId=p-2 agent=writer activation=2
100 agent.completed       processId=p-2 agent=writer status=completed
106 principal.completed   activation=3 ok=true
107 principal.started     activation=4
167 principal.completed   activation=4 ok=true
168 flow.completed        reason=completed
```

**Reposo por plazo del coordinador (`reason: "timeout"`).** El paso coordinador tiene un plazo propio, menor que el de la
ejecución (ver *Plazos*). Cuando se agota, el coordinador no corta nada: deja de arrancar trabajo (no reactiva al principal ni
lanza agentes), **espera a que termine lo que está en marcha** (la activación del principal y los agentes que trabajan, cada uno
con su `StepTimeoutMinutes`), guarda el estado completo del flujo, con los avisos que el principal no llegó a ver, y la
ejecución termina con `flow.hibernated` y `reason: "timeout"`. Lo hace el paquete (ver «The close when the step's time is up» en
la guía); la demo fija el plazo y reanuda. Si el flujo ya estaba solo esperando al usuario, se cierra en el momento.

- Se reanuda igual que cualquier flujo en reposo, con el mismo `flowId` y los mismos `processId`. **Puede no haber ninguna
  pregunta abierta**: entonces lo reanuda el siguiente mensaje (`POST .../messages`, `delivery: "resumed"`), y el principal
  recibe en esa activación el mensaje y los avisos que quedaron pendientes. Cada ejecución (también la reanudada) tiene el
  plazo entero otra vez.
- **Mientras espera a lo que está en marcha** el coordinador no admite mensajes ni respuestas. Un mensaje espera hasta 3 s a
  que la ejecución termine y entonces reanuda el flujo (`resumed`); si tarda más, `409 flow.closing`. Con una respuesta a una
  pregunta que sigue abierta pasa lo mismo: reanuda (`delivery: "resumed"`) o `409 flow.closing`. En los dos casos se reenvía
  después de `flow.hibernated`.
- Si al acabar lo que estaba en marcha no queda nada con lo que seguir (ni avisos pendientes, ni preguntas, ni
  reactivaciones), el flujo termina con `flow.completed` normal.

Secuencia real de un flujo simulado (`SimulatedDelayMs` 30, `coordinatorTimeoutSeconds` 2) al que se le agota el plazo con el
investigador trabajando, y que se reanuda con un mensaje (tráfico omitido salvo las lecturas de resultados; el plazo vence entre
el 63 y el 85):

```text
  1 flow.started
  2 user.message          delivery=started
  3 principal.started     activation=1
 12 agent.started         processId=p-1 agent=researcher activation=1
 13 agent.started         processId=p-2 agent=writer activation=1
 20 principal.completed   activation=1 ok=true
 26 agent.question        processId=p-2 agent=writer questionId=q-36a99413
 27 user.answer           processId=p-2 questionId=q-36a99413
 28 agent.answered        processId=p-2 agent=writer questionId=q-36a99413
 29 agent.started         processId=p-2 agent=writer activation=2
 49 agent.completed       processId=p-2 agent=writer status=completed
 50 principal.started     activation=2
 53 principal.event       read_agent_results ["p-2"]
 63 principal.completed   activation=2 ok=true
 85 agent.completed       processId=p-1 agent=researcher status=completed
 86 flow.hibernated       reason=timeout
 87 flow.resumed
 88 user.message          delivery=resumed
 89 principal.started     activation=3
 92 principal.event       read_agent_results ["p-1"]
145 principal.completed   activation=3 ok=true
146 flow.completed        reason=completed
```

**Dónde se guarda.** El contexto del flujo dormido lo guarda el pipeline en el `IPipelineContextStorage` que registra
`AddAITaskAgent()`: por defecto `InMemoryPipelineContextStorage` (en memoria, guarda el mismo objeto de contexto), o
`FilePipelineContextStorage` si `AITaskAgent:Storage:Context` elige fichero. Mientras la pregunta del principal está abierta y
el flujo vivo, el coordinador mantiene además ahí una copia del flujo, que borra cuando la pregunta se cierra; la demo borra lo
que quede cuando un flujo termina sin dormirse. Además del contexto, reanudar necesita el coordinador del flujo (sus pasos y su
modelo), que la sesión conserva en memoria: **un flujo dormido no sobrevive a un reinicio del servidor**, sea cual sea el
almacenamiento.

**Plazos.** `FlowTimeoutMinutes` es el límite de **cada ejecución** del flujo (la inicial y cada reanudación), y corta el flujo
esté como esté, sin guardarlo. Para que eso no ocurra con trabajo en marcha, el paso coordinador lleva un plazo propio que vence
antes: `FlowTimeoutMinutes` menos `StepTimeoutMinutes` (lo que aún puede tardar la activación más larga en marcha) menos 30 s de
margen para guardar, es decir 19,5 min con los valores por defecto; si no sale positivo, o el `coordinatorTimeoutSeconds`
pedido no es menor que el límite de la ejecución, la mitad de ese límite. Al vencer, el flujo queda en reposo con
`reason: "timeout"`. Si lo que estaba en marcha tarda más que lo que le queda a la ejecución, la corta el límite de la
ejecución, sin guardar. `IdleTimeoutMinutes` tiene que ser menor que el límite de la ejecución; si no lo es (o no lo es el
`idleTimeoutSeconds` pedido), la demo usa la mitad del límite de la ejecución. Aun así, un flujo que entra en reposo cuando a su
ejecución le queda menos que ese plazo lo corta el límite de la ejecución antes de dormirse.

Configuración (`KitsDemo:Agents`): `FlowTimeoutMinutes` (30, por ejecución), `IdleTimeoutMinutes` (10, reposo),
`StepTimeoutMinutes` (10, por activación del principal o de un agente), `SimulatedDelayMs` (100), `EventLogCapacity` (5000
eventos por sesión) y `SessionIdleMinutes` (1440).

#### El cliente

**El cliente no usa `useChat` ni `ChatClient`**, que son de un turno por POST: `useAgentFlow.ts` abre un `EventSource`, reduce
los eventos con `agentFlow.ts` y entrega a `ChatView` un objeto con la forma de `UseChat`. Del kit se reutilizan el reductor, la
lista de mensajes, los renderizadores y la tarjeta de pregunta, que aquí se puede contestar con varias abiertas a la vez y con
el principal escribiendo. La pregunta del principal usa esa misma tarjeta, dentro del turno que la hizo: se responde con un
mensaje normal (desde la tarjeta o desde el cuadro de mensaje), se cierra con el `user.message` que trae su `questionId` y ese
mensaje no pinta burbuja aparte, porque su texto queda en la tarjeta. Un flujo en reposo es para el cliente un tercer estado
(ni en marcha ni terminado): el panel lo marca «en reposo», las tarjetas abiertas y el cuadro de mensaje siguen sirviendo, y al
reanudarse continúan los mismos turnos y procesos. Al conectar se toma de `hibernated` en `GET .../state`, que no trae el
`reason`, y por eso el texto del panel distingue reposo por espera, por plazo del coordinador o sin motivo conocido. Un
`409 flow.closing` al contestar una tarjeta la deja abierta, con el error y un «Reintentar» que reenvía esa misma respuesta.

</details>

<details>
<summary><strong>Dónde mirar en el código</strong></summary>

| Qué | Dónde |
|---|---|
| Panel de casillas y chat | `ClientApp/src/ChatDemo.tsx`, `features.ts` |
| Markdown, Mermaid y resaltado listos | `@jlrozano/aitaskagent-chat/rich` (`Web/chat/src/rich.ts`; paquetes opcionales `react-super-mermaid` + `mermaid` + `svg-pan-zoom`, `@streamdown/mermaid` y `@streamdown/code`) |
| Bloques de Excalidraw | El kit de chat: `Web/chat/src/renderers/ExcalidrawBlock.tsx`, `excalidrawScene.ts`, `excalidrawRender.tsx` |
| Kit de configuración, cliente y servidor | `ClientApp/src/App.tsx`; `KitsDemoApp.cs` (`AddLlmConfigEndpoints` + `MapLlmConfigEndpoints`) |
| Turno, eventos, modelo elegido, adjuntos | `ChatEndpoints.cs`, `Attachments.cs`, `DemoReply.cs` |
| Herramientas y búsqueda | `Tools/` (ficheros descargables: `Tools/Downloads.cs` y `FileEndpoints.cs`) |
| Agentes: sesiones, ejecución en segundo plano, reposo y reanudación, registro de eventos | `Agents/AgentFlowSessions.cs`, `AgentFlowEventLog.cs`, `AgentFlowEndpoints.cs` |
| Agentes: eventos del framework al stream | `Agents/AgentFlowEventTranslator.cs` |
| Agentes: catálogo, prompts y modelo de guion | `Agents/AgentsDemoCatalog.cs`, `SimulatedAgentsLlm.cs` |
| Agentes: la pregunta del principal | La herramienta y sus eventos son del paquete (`AITaskAgent.Extensions.Agents/Tools/CoordinatorAskUserTool.cs`, `Events/AgentEvents.cs`); aquí, `AgentFlowEventTranslator.cs` (traducción) y `AgentFlowSessions.cs` (pregunta abierta de la sesión) |
| Agentes: cliente | `ClientApp/src/AgentsDemo.tsx`, `useAgentFlow.ts`, `agentFlow.ts`, `planGraph/` |
| Configuración → Skills, Agentes, Comandos | Cliente: `ClientApp/src/InvocationSettings.tsx`, `SkillsPanel.tsx`, `AgentsPanel.tsx`, `invocation.ts`; servidor: `Agents/InvocationEndpoints.cs`, `InvocationEndpoints.Editor.cs`, `InvocationOverrides.cs`, `DemoSkillStore.cs`, `AgentOverrides.cs` |
| Agentes: comandos, skills y creación | Enrutado, comandos y creador son del paquete (`AITaskAgent.Extensions.Agents`); aquí, `skills/`, `AgentsDemoCatalog.cs` (`CreationOptions`), `SimulatedAgentsLlm.cs` (guiones del creador y del agente creado), `AgentFlowEndpoints.cs` (`GET /slash`); el menú `/` es del kit (`Web/chat/src/components/SlashMenu.tsx`) |
| Cómo ve el chat el cambio de configuración | `llm.json` es una fuente de `IConfiguration` y el almacén recarga al guardar; `IOptionsSnapshot<LlmEnvironment>` resuelve el perfil en cada turno |
| Los kits, desde su código fuente | `ClientApp/vite.config.ts` y `tsconfig.json` (alias a `Web/chat/src`, `Web/chat/src/rich.ts` y `Web/llm-config/src`) |

</details>

## Pruebas

```bash
dotnet test Samples/KitsDemo.Tests/KitsDemo.Tests.csproj -p:WarningsNotAsErrors=NU1801
cd Samples/KitsDemo/ClientApp
npm run build        # typecheck + vite build
npm test             # pruebas del cliente (node --test)
```

Si el origen NuGet local del repositorio no existe, primero se restaura con
`dotnet restore Samples/KitsDemo.Tests/KitsDemo.Tests.csproj --ignore-failed-sources -p:WarningsNotAsErrors=NU1801` y se añade
`--no-restore` a `dotnet test`.

`npm test` empaqueta `tests/*.test.ts` con rolldown (el kit, desde `Web/chat/src`) y los pasa con `node --test`:

| Fichero | Qué cubre |
|---|---|
| `agentFlow.test.ts` | El hilo de Agentes: reproducción y recarga a mitad de flujo con el registro compactado, deltas parciales y repetidos, tarjetas de comando por código y `data`, el aviso de `/nombre` desconocido, los agentes creados tras un `ahead`, las tarjetas y los pasos del plan, la tarjeta de `file.created` |
| `planLayout.test.ts`, `planNodes.test.ts` | El grafo del plan: nodos, flechas solo en las secuencias, cajas dentro de sus bloques, el estado de cada nodo y de cada bloque |
| `i18n.test.ts` | Interpolación, plurales, las mismas claves y parámetros en los dos diccionarios, el idioma del navegador, la elección guardada, el formato de los números |
| `invocation.test.ts` | La parte pura de las subpestañas de Configuración: actualización de listas, comprobación de nombres y descripciones, borradores de skill, la elección de `disable-model-invocation`, la edición de agentes y la regla de «nadie puede usarlo» |

Las pruebas de .NET (`Samples/KitsDemo.Tests`, en modo simulado o con un modelo falso, sin LLM real):

| Fichero | Qué cubre |
|---|---|
| `KitsDemoTests.cs` | Pestaña Chat: SSE en orden, el cambio de `DefaultProfile`, un `llm.json` con las claves antiguas, el bucle y las casillas de herramientas, `web_search` con y sin buscador, modelo y razonamiento por turno, adjuntos y límites de subida, `/demo`, el bloqueo de `web_fetch` y la extracción a Markdown, el proveedor SearXNG |
| `WebFetchCapTests.cs`, `DownloadTests.cs` | El recorte de `web_fetch` y su nota; los ficheros descargables (saneado del nombre, topes de tamaño y número, sesiones, cabeceras, purga deslizante con reloj falso, `/demo fichero`, «dame un fichero» y «descárgalo») |
| `AgentFlowTests.cs` | Flujos en segundo plano: el stream de principio a fin, preguntas y respuestas, mensajes a mitad de flujo, `Last-Event-ID`, cancelación, un segundo flujo, la pregunta del principal, reposo y reanudación, el plazo del coordinador |
| `AgentFlowControlTests.cs`, `AgentFlowStopTests.cs` | Detener un proceso en marcha y en reposo, `cancel_agent` pedido en lenguaje natural, un comando que deja abierta la pregunta del principal, la retirada de sesiones |
| `AgentFlowEventLogTests.cs`, `AgentFlowAttributionTests.cs` | El registro compactado; a qué proceso pertenece un evento de agente |
| `AgentFlowPlanTests.cs`, `AgentFlowRedoTests.cs` | Un plan aprobado y otro no aprobado; resultados que pasan de un flujo a otro con `inputs` y `present_result` |
| `AgentCreationTests.cs` | `GET /slash`, `/create-agent` (un agente y un equipo), la biblioteca, `/save-agent`, `/delete-agent`, `/help`, `/agents`, `/nombre <encargo>`, `/skill`, nombres desconocidos con sugerencia, la creación apagada |
| `InvocationSettingsTests.cs`, `ConfigEditorTests.cs` | Las subpestañas de Configuración: modificaciones de skills, agentes y comandos, skills del usuario (crear, editar, renombrar, duplicar, restaurar), modificaciones de agentes, los agentes del sistema, los prompts del coordinador |
| `AgentFlowSecretsTests.cs` | Ninguna clave de proveedor, perfil, fallback o buscador en los eventos ni en el estado |
| `LanguageTests.cs` | `Accept-Language` de extremo a extremo: planes, flujos, errores y menú `/` en inglés, y «stop the research» frente a «Stop by tomorrow…» |

El vencimiento de la pregunta del principal lo cubren las pruebas del propio paquete (`AITaskAgent.Extensions.Agents.Tests`).

## Problemas frecuentes

- **La página sale en blanco o da 404.** El cliente no está compilado: `npm install` y `npm run build` en `ClientApp/` (la
  salida va a `wwwroot/`, que no está en git).
- **El puerto 5197 está ocupado.** La dirección es una constante (`KitsDemoApp.Url`); se cambia allí, y también el proxy de
  `ClientApp/vite.config.ts` si se usa `npm run dev`.
- **La pestaña Agentes responde 409 `agents.toolsUnsupported`.** El perfil no puede ejecutar las herramientas del framework:
  con `claude-code` hay que poner `ToolMode` a `InProcess` o `Tags`, quitar `ToolSupport=false` si el perfil o el proveedor lo
  declaran, o elegir otro perfil. El modo simulado no necesita nada de esto.
- **409 `agents.notConfigured`.** No hay perfil predeterminado: se crea un proveedor y un perfil en la pestaña Configuración y
  se marca como predeterminado, o se usa el modo simulado.
- **El chat muestra `tools.unsupported`.** Misma causa, con Claude Code en modo `Native`: el turno corre sin las herramientas
  de la demo.
- **`web_search` falla.** La URL de SearXNG por defecto (`http://127.0.0.1:8888`) no tiene instancia detrás: hay que arrancar
  una, poner una clave de Tavily o vaciar las dos claves para que la herramienta no se ofrezca.
- **`web_fetch` no llega a ningún sitio.** No usa proxy, a propósito, así que detrás de un proxy corporativo obligatorio no
  puede salir.
- **`npm` dice que no reconoce `node` aunque `node` funciona en tu terminal.** En Windows, un `PATH` muy largo puede romper el
  shell con el que npm lanza los scripts; se ejecuta el script directamente (`node tests/run.mjs`, o
  `npx tsc --noEmit -p tsconfig.json && npx vite build`).

## En desarrollo

Previsto para una versión futura (0.2). **Nada de esto está disponible todavía**, y los nombres y la forma pueden cambiar.

- **Chat en modo flujo de trabajo.** El chat podría ir ligado al coordinador genérico, como hoy, o a un flujo de trabajo YAML.
  En modo flujo cada mensaje del usuario entra en el flujo: un paso de intención con un esquema JSON de salida y un
  `SwitchStep` que enruta por su campo, la mejora del prompt, el contexto necesario al revisar y las preguntas al usuario
  mediante `SuspendStep`. Un proceso concreto queda mejor como flujo definido con pasos acotados (sus pasos LLM no crean
  subagentes) que improvisado por el coordinador cada vez; el coordinador se queda para las tareas abiertas. El primer ejemplo
  será un flujo de escritura de historias portado del ejemplo `Samples/AdvancedLlmPipeline`.
- **Flujos de trabajo como herramienta del coordinador.** El coordinador lanza un flujo con su propio contexto y recibe solo
  su respuesta final, de modo que los dos modos se combinan.
- **Entradas explícitas por paso de plan.** Hoy un paso solo ve los resultados del paso anterior.
- **Flujos guardados que se llaman con `/nombre args`**, sin un LLM por medio.
- **Un agente experto que escribe flujos YAML completos**, con los pasos disponibles en el framework y sus extensiones y la
  configuración de los proveedores y modelos disponibles.
- **Un kit compartido de vista de flujos** con el diseñador, y `create_download` y el grafo del plan trasladados al framework.

## Límites (a propósito)

La pestaña Chat guarda lo que devolvieron las herramientas y lo vuelve a enviar con cada mensaje de la conversación; la
casilla «Memoria de pez» del panel lo desactiva. Un turno cancelado o fallido solo guarda lo que se dijo.

En la pestaña Chat no hay propuestas, preguntas ni reanudación de turno (si el stream se corta, el kit informa
`connection.lost`). El historial vive en memoria por sesión. No se aplican
los `Fallbacks` del perfil: el turno corre solo en el proveedor del perfil (el circuito del proveedor, que vive en
`BaseLlmStep`, sí se aplica).

Una skill llamada con `/nombre` está en el prompt del principal solo durante esa activación. La siguiente activación (por
ejemplo, cuando terminan los agentes o cuando acaba un plan y despierta al principal) ya no la tiene.

En la pestaña Agentes no hay orden garantizado entre eventos de actores distintos (el arranque de la activación del principal
que despierta un fin de proceso puede llegar antes que ese fin); `ask_user` y `ask_coordinator` no producen eventos de
herramienta, solo `agent.question` (ni el `ask_user` del principal, solo `principal.question`); la respuesta a la pregunta del
principal no está correlacionada, es el siguiente mensaje; la sesión de la demo y el coordinador deciden cada uno con su cerrojo
si un mensaje responde la pregunta, y en la ventana entre que la herramienta la registra y que `principal.question` entra en el
registro pueden no coincidir (el coordinador la da por respondida y la sesión la deja abierta hasta el siguiente mensaje); si la
activación que pregunta falla o se cancela antes de terminar (`principal.completed` con `ok: false` y `questionId`), la
pregunta ya emitida sigue abierta aunque ese turno no quede en la conversación del principal; un lanzamiento rechazado por un
límite llega como herramienta correcta con el error en el texto, que es lo que lee el modelo; al cancelar, la activación
cortada del principal llega como `principal.completed` con `ok: false`; las sesiones viven en memoria y nada sobrevive a un
reinicio (tampoco un flujo en reposo); y un flujo en reposo cuyo contexto guardado ya no está termina con `flow.completed`
(`reason: "error"`) cuando se intenta reanudar, y si era con un mensaje, ese mensaje arranca un flujo nuevo.

Las herramientas de fichero comparten una carpeta entre todas las sesiones, y quien pueda abrir la página puede hacer
que el modelo lea y escriba en ella. No apuntes `KitsDemo:FileTools:Directory` a una carpeta con secretos, como la de
datos con su `llm.json`.

Los endpoints de configuración leen y escriben secretos y aquí no tienen autenticación: es un ejemplo local en 127.0.0.1.
Lo mismo vale para los editores de skills y agentes, que escriben ficheros desde el navegador. Solo escriben bajo
`App_Data/skills/<nombre>/` y `App_Data/agent-overrides/<nombre>.md` (y en la biblioteca, a través de su propio almacén), con
nombres limitados a minúsculas, dígitos y guiones simples y comprobados para que caigan justo dentro de esas carpetas, de modo
que un nombre no puede salirse de ellas; los cuerpos tienen tope (512 KB por petición, 256 KB por `SKILL.md` y 64 K caracteres
por prompt) y un fichero de serie no se reescribe nunca. El cuerpo de una skill le llega al modelo como instrucciones, así
que quien pueda abrir la página puede cambiar lo que se les dice a los agentes.

## Licencia

[MIT](https://github.com/jlrozano/AITaskAgent/blob/master/LICENSE) © 2026 Juan Luis Rozano Alba. Construido con Claude
(Anthropic).
