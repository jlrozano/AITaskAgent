# ClaudeCodeLlmService

Proveedor `ILlmService` del framework (`ServiceType: "claude-code"`) que sustituye la llamada HTTP a un modelo por la ejecución de **Claude Code como programa**: cada llamada lanza `claude -p`, le pasa el prompt por stdin y lee el resultado de su salida JSON. Existe para quien tiene Claude Code con su cuota de suscripción y no tiene API key. El proveedor no captura claves ni hace de puente: `claude` usa su propio login y el proveedor se niega a pasarle `ANTHROPIC_API_KEY` y similares, porque con ellas `claude` facturaría a una cuenta de API y no a la suscripción (`ClaudeCodeCommand.ForbiddenEnvironment`).

Este documento describe lo que está implementado en la rama `consolidation`. Las referencias al código nombran fichero y miembro (`ClaudeCodeCommand.cs`, `AddArguments`) y apuntan a `ClaudeCodeLlmService/` salvo que digan otra ruta. Los datos medidos llevan fecha y versión de `claude`, y el texto distingue tres niveles de evidencia: **comprobado con el `claude` real**, **probado solo con el CLI falso** (`claude-fake`, sección 21) y **no comprobado**. Lo que no existe en el código va aparte, en la sección 25.

Versiones de referencia: las formas del JSON y del stream se grabaron con Claude Code **2.1.319** (`ClaudeCodeLlmService.Tests/Fixtures/real-2.1.319-*`); `PromptCache`, `AllowedCommands`, `OnMaxTurns`, la sesión por conversación, el modo en proceso, los hooks, los adjuntos, el streaming, la escritura acotada y lo que aísla cada modo de aislamiento se apoyan en sondas y pruebas vivas con **2.1.325** (Windows, suscripción). Los eventos parciales del streaming se grabaron con 2.1.325 (`Fixtures/real-2.1.325-stream-partial-call1.jsonl`).

## Contenido

1. [Cómo encaja en el framework](#1-cómo-encaja-en-el-framework)
2. [Arquitectura](#2-arquitectura)
3. [El ciclo de una llamada](#3-el-ciclo-de-una-llamada)
4. [Prompt, system prompt y adjuntos](#4-prompt-system-prompt-y-adjuntos)
5. [Modos de herramientas: `Native`, `Tags` e `InProcess`](#5-modos-de-herramientas-native-tags-e-inprocess)
6. [Modo en proceso (`InProcess`)](#6-modo-en-proceso-inprocess)
7. [Hooks de Claude Code como callbacks de C#](#7-hooks-de-claude-code-como-callbacks-de-c)
8. [Actividad en vivo](#8-actividad-en-vivo)
9. [Sesión por conversación](#9-sesión-por-conversación)
10. [Reanudar al tope de turnos](#10-reanudar-al-tope-de-turnos)
11. [Aislamiento, permisos, escritura y comandos permitidos](#11-aislamiento-permisos-escritura-y-comandos-permitidos)
12. [Entorno del proceso y seguridad](#12-entorno-del-proceso-y-seguridad)
13. [Caché de prompt](#13-caché-de-prompt)
14. [Concurrencia, cuota y reintentos](#14-concurrencia-cuota-y-reintentos)
15. [Errores](#15-errores)
16. [Medida de uso y coste](#16-medida-de-uso-y-coste)
17. [Streaming y razonamiento](#17-streaming-y-razonamiento)
18. [Servidor MCP para herramientas del framework (`ToolMcpServer`)](#18-servidor-mcp-para-herramientas-del-framework-toolmcpserver)
19. [Referencia de opciones](#19-referencia-de-opciones)
20. [Qué queda en disco](#20-qué-queda-en-disco)
21. [Pruebas](#21-pruebas)
22. [Lo comprobado con el `claude` real, por fechas](#22-lo-comprobado-con-el-claude-real-por-fechas)
23. [Limitaciones conocidas](#23-limitaciones-conocidas)
24. [Puntos dudosos del código](#24-puntos-dudosos-del-código)
25. [No implementado](#25-no-implementado)

## 1. Cómo encaja en el framework

El proveedor recibe un `LlmRequest` como cualquier otro y reinterpreta algunos de sus campos, porque aquí no hay endpoint ni clave:

| Pieza del framework | Significado en este proveedor | Dónde se lee |
|---|---|---|
| `ServiceType` | `claude-code` (`ClaudeCodeLlmService.ServiceName`) | `ClaudeCodeLlmService.cs` |
| `BaseUrl` del proveedor | **ruta de `claude.exe`**, opcional: el servicio declara por `Describe()` que `BaseUrl` no es obligatorio y su valor por defecto es `claude` (`ClaudeCodeSettings.DefaultCliPath`, `ClaudeCodeProviderSchema.cs`), así que el framework ya no exige una URL. Un nombre sin ruta se busca en `PATH` (en Windows con `.exe`); los scripts (`.cmd`, `.bat`, `.ps1`, `.sh`, `.vbs`, `.js`) se rechazan porque sus argumentos pasarían por un shell. La opción `CliPath` tiene prioridad | `ClaudeCodeSettings.From`, `ClaudeCodeExecutable.Resolve` |
| `ApiKey` | no se usa: el esquema del servicio no declara `ApiKey` ni `ApiVersion` | `ClaudeCodeProviderSchema.cs` |
| `Model` del rol | alias (`sonnet`, `opus`, `haiku`) o id completo; va en `--model` si no está vacío. `ListModelsAsync` devuelve los tres alias como lista fija (origen `builtin`, sin preguntar a nadie); un id completo se escribe a mano (`AllowsCustomModel: true`) | `ClaudeCodeCommand.AddArguments`, `ClaudeCodeLlmService.cs` (`Describe`, `ListModelsAsync`) |
| `Inference.Options` | todos los ajustes de la sección 19. `BaseLlmStep` mezcla las del proveedor y las del rol (escalares: gana el rol; **arrays: se unen**, así que un rol no puede acortar una lista del proveedor) | `AITaskAgent.Extensions.Llm/Steps/BaseLlmStep.cs`, `MergeOptions` |
| `RequestTimeoutSeconds` | límite por intento; sin valor, 600 s; `0` o negativo, sin límite; más de 86.400, sin límite | `ClaudeCodeSettings.From` |
| `MaxTokens` | solo con `PassMaxTokens: true`, como `CLAUDE_CODE_MAX_OUTPUT_TOKENS` | `ClaudeCodeCommand.BuildEnvironment` |
| `ResponseFormat` JSON | una instrucción al final del system prompt, con el JSON Schema si lo hay | `ClaudeCodePrompt.Build` |
| `Message.Attachments` | ficheros temporales que Claude Code lee con su herramienta `Read` (sección 4.1) | `ClaudeCodeAttachmentPlan` |
| `UseStreaming` del rol | el framework llama a `InvokeStreamingAsync`, que entrega el texto mientras llega (sección 17) | `ClaudeCodeLlmService.InvokeStreamingAsync` |
| `Tools` | según `ToolMode` (sección 5): ignoradas o rechazadas en `Native`, catálogo de texto en `Tags`, herramientas nativas servidas desde el proceso en `InProcess`; en los dos últimos el proveedor devuelve `ToolCalls` y las ejecuta el bucle del framework | `ClaudeCodeSettings.From`, `ClaudeCodePrompt.Build` |
| `Conversation.Metadata` | estado de la sesión por conversación (`claude-code.session`), clave del turno vivo de `InProcess` (`claude-code.live-turn`), observador de actividad (`claude-code.activity-observer`) y hooks (`claude-code.hooks`) | secciones 6 a 9 |
| `LlmRole.Fallbacks` | los fallos son `LlmProviderException` tipadas: el paso cambia de proveedor (prueba `FrameworkIntegrationTests.A_quota_failure_is_a_typed_provider_failure_that_moves_the_step_to_its_fallback`) | `ClaudeCodeErrors.ToException` |

`Temperature`, `TopP`, `Stop` y el esfuerzo de razonamiento del framework no tienen equivalente en `claude -p` y el proveedor no los lee; el esfuerzo de Claude Code se fija con la opción `Effort` (`--effort`). El esquema que el servicio publica (`ILlmService.Describe()`, `ClaudeCodeProviderSchema.cs`) tampoco declara `Temperature`, `TopP` ni `Stop`, y lleva `additionalProperties: false`: cualquier clave de `Inference.Options` que no figure en él se ignora.

**Registro en DI.** `services.AddClaudeCodeLlmService()` (`ClaudeCodeServiceCollectionExtensions.cs`) registra el servicio como singleton y lo inserta **al principio** de la colección de `ILlmService`: el último `ILlmService` registrado es el que devuelve `GetService<ILlmService>()`, y un proveedor de suscripción no debe convertirse en el predeterminado por orden de registro. La llamada es idempotente. El anfitrión necesita una `ProjectReference` a este proyecto; en el repositorio lo registra `Samples/CodebaseAnalysis.Core/Hosting/ServiceCollectionExtensions.cs`.

Declaración mínima en `appsettings`:

```json
"AITaskAgent": { "LlmProviders": {
  "Providers": {
    "ClaudeCode": {
      "ServiceType": "claude-code",
      "BaseUrl": "C:/Users/<usuario>/.local/bin/claude.exe",
      "Inference": {
        "RequestTimeoutSeconds": 900,
        "Options": { "Tools": "", "MaxConcurrentRequests": 2 }
      }
    }
  },
  "Roles": {
    "Redactor": { "Provider": "ClaudeCode", "Model": "sonnet", "SystemPrompt": "redactor_system" }
  }
} }
```

`Tools: ""` deja a Claude Code sin herramientas propias: texto entra, texto sale. Con `Provider: ClaudeCode` el coste de cada llamada es el `total_cost_usd` que informa el CLI (`LlmResult.CostUsd`), no el que el framework calcularía con la lista `Models` del proveedor; declarar precios en `Models` solo evita el aviso de «modelo sin precio» del anfitrión. La excepción es un rol con `UseStreaming`, donde el paso pone el precio de esa lista (sección 17).

## 2. Arquitectura

```mermaid
flowchart LR
  step["BaseLlmStep del framework"] --> svc["ClaudeCodeLlmService"]
  svc -.->|"ToolCalls en Tags e InProcess, las ejecuta el bucle del paso"| step
  svc --> settings["ClaudeCodeSettings"]
  svc --> prompt["ClaudeCodePrompt"]
  prompt --> tags["ClaudeCodeToolTags"]
  prompt --> att["ClaudeCodeAttachmentPlan"]
  svc --> session["ClaudeCodeSessionRun y ClaudeCodeSessionState"]
  session --> index["ClaudeCodeSessionIndex"]
  svc --> gate["ClaudeCodeGateRegistry y ClaudeCodeGate"]
  svc --> cmd["ClaudeCodeCommand"]
  cmd --> hints["ClaudeCodeHints"]
  cmd --> exe["ClaudeCodeExecutable"]
  svc --> runner["ClaudeCodeProcessRunner, RunAsync y RunInteractiveAsync"]
  runner --> ip["ClaudeCodeInteractiveProcess"]
  svc --> live["ClaudeCodeLiveTurns y ClaudeCodeLiveTurn"]
  live --> ip
  ip --> proc["proceso claude -p"]
  runner --> proc
  ip -->|"mcp_message"| ips["ClaudeCodeInProcessServer"]
  ip -->|"hook_callback"| hooks["ClaudeCodeHookDispatcher"]
  hooks --> cb["ClaudeCodeHooks del anfitrión"]
  ips -->|"llamadas pendientes"| live
  runner --> monitor["ClaudeCodeStreamMonitor"]
  ip --> monitor
  monitor --> obs["IClaudeCodeActivityObserver del anfitrión, o ClaudeCodeWriteRecorder"]
  monitor -->|"stream_event"| sink["ClaudeCodeStreamSink"]
  sink -.->|"fragmentos de InvokeStreamingAsync"| step
  svc --> reply["ClaudeCodeReply y ClaudeCodeErrors"]
  svc --> meter["ClaudeCodeUsageMeter"]
  svc --> files["ClaudeCodeSessionFiles"]
  proc -.->|"lanza por mcp-config"| mcp["servidor MCP stdio, por ejemplo ToolMcpServer"]
```

| Componente | Responsabilidad |
|---|---|
| `ClaudeCodeLlmService` | orquesta la llamada en un único núcleo, `InvokeCoreAsync`, que usan `InvokeAsync` e `InvokeStreamingAsync`: ajustes, sesión, reintentos, reanudaciones, interpretación del resultado y modo `Tags`; en `InProcess` arranca, continúa y cierra el turno vivo (`ClaudeCodeLlmService.InProcess.cs`); expone `Meter` |
| `ClaudeCodeSettings` | lee y valida `Options` y los campos del `LlmRequest`; resuelve modo de herramientas, transporte interactivo, aislamiento, caché y shell efectivos |
| `ClaudeCodePrompt` | convierte la conversación en system prompt + prompt; transcripción etiquetada |
| `ClaudeCodeAttachmentPlan` | adjuntos de la llamada: tipo, tamaño, nombre del fichero, línea que los anuncia en el prompt, escritura en la carpeta temporal y borrado (sección 4.1) |
| `ClaudeCodeStreamSink` / `ClaudeCodeTagHoldback` | streaming: decide qué texto del `stream_event` sale ya como contenido, qué sale como `IsThinking` y qué espera al fragmento final (sección 17) |
| `ClaudeCodeWrites` / `ClaudeCodeWriteRecorder` | ficheros que Claude Code escribió con `Write` o `Edit` en la llamada, leídos de la actividad (sección 11.6) |
| `ClaudeCodeToolTags` | protocolo de texto del modo `Tags`: catálogo, reescritura de llamadas, lector de etiquetas |
| `ClaudeCodeHints` | párrafo opcional al principio del system prompt y reescritura de nombres de herramienta del modo `InProcess` |
| `ClaudeCodeCommand` | proceso a lanzar: ejecutable, lista de argumentos, reglas de permiso, stdin, directorio, entorno mínimo y ficheros temporales, incluida la carpeta de adjuntos |
| `ClaudeCodeExecutable` | resuelve `claude` en ruta o `PATH` y rechaza scripts |
| `ClaudeCodeProcessRunner` | `RunAsync`: arranca el proceso, escribe stdin y lo cierra, lee stdout línea a línea, mata el árbol en timeout o corte. `RunInteractiveAsync`: el transporte interactivo de principio a fin, para las llamadas con hooks que no son `InProcess` |
| `ClaudeCodeInteractiveProcess` | un proceso con `--input-format stream-json` y stdin abierto que puede durar más que la invocación que lo arrancó: `initialize` de los hooks, mensaje de usuario, lector de stdout, reparto de las peticiones de control, cierre tras `result` e `idle` |
| `ClaudeCodeLiveTurns` / `ClaudeCodeLiveTurn` | registro estático de los turnos vivos de `InProcess` y estado de cada uno: llamadas devueltas y en cola, decisión de continuación, entrega de resultados, uso ya informado, plazo de inactividad |
| `ClaudeCodeInProcessServer` | servidor MCP de tipo `sdk` del modo `InProcess`: contesta las `control_request` y deja cada `tools/call` pendiente hasta que la continuación trae su resultado |
| `ClaudeCodeHooks` / `ClaudeCodeHookDispatcher` | hooks de Claude Code como callbacks del anfitrión: API de registro, `initialize` y respuesta a cada `hook_callback` (sección 7) |
| `ClaudeCodeStreamMonitor` | lee el `stream-json` en vivo: turnos, herramientas y su origen, MCP conectados, llamadas mal nombradas, utilización de la suscripción, texto del asistente, observador; pasa los `stream_event` del bucle principal al sumidero de streaming |
| `ClaudeCodeReply` / `ClaudeCodeErrors` | parsea el objeto `result`; clasifica fallos y construye la excepción tipada |
| `ClaudeCodeGate` / `ClaudeCodeGateRegistry` | límite de procesos simultáneos y enfriamiento de cuota, por ejecutable resuelto y compartidos entre instancias |
| `ClaudeCodeSessionState` / `ClaudeCodeSessionRun` | estado de la sesión por conversación y decisión de reanudar o abrir sesión nueva |
| `ClaudeCodeSessionIndex` / `ClaudeCodeSessions` | índice `sessions.json` de las sesiones creadas, barrido por retención y `Forget` para el anfitrión |
| `ClaudeCodeSessionFiles` | borra el fichero de una sesión en la carpeta de Claude Code |
| `ClaudeCodeUsageMeter` | totales de llamadas, turnos, herramientas, tokens, coste de lista y última utilización |
| `ClaudeCodeActivity` / `IClaudeCodeActivityObserver` | contrato para observar en vivo las herramientas internas, con su origen (`ClaudeCodeToolOrigin`) |
| `Mcp/ToolMcpServer` | servidor MCP stdio que publica `ITool` del framework en otro proceso para que Claude Code las llame (sección 18) |

El servicio no depende del núcleo del framework más allá de `AITaskAgent.Extensions.Llm` (`ClaudeCodeLlmService.csproj`), y ni el modo en proceso ni los hooks añaden contratos a ese paquete: trabajan con `LlmRequest`, `LlmResponse` y los metadatos de la conversación. `ToolMcpServer` usa `PipelineContext` e `ITool`.

## 3. El ciclo de una llamada

La secuencia es la de `Native` y `Tags`; el modo en proceso reparte un turno entre varias invocaciones sobre un mismo proceso y tiene su propia secuencia en la sección 6.2.

```mermaid
sequenceDiagram
  participant P as BaseLlmStep
  participant S as ClaudeCodeLlmService
  participant G as ClaudeCodeGate
  participant C as ClaudeCodeCommand
  participant R as ClaudeCodeProcessRunner
  participant K as proceso claude
  participant M as ClaudeCodeStreamMonitor
  participant O as Observador
  P->>S: InvokeAsync o InvokeStreamingAsync, los dos por InvokeCoreAsync
  S->>S: ClaudeCodeSettings.From y ClaudeCodePrompt.Build con el plan de adjuntos
  S->>S: SessionMode Conversation, decide reanudar o sesión nueva
  S->>G: QuotaBlock y EnterAsync
  G-->>S: hueco concedido
  S->>C: Build con argumentos, entorno, fichero de system prompt y ficheros de adjuntos
  S->>R: RunAsync, o RunInteractiveAsync si hay hooks
  R->>K: arranca y escribe el prompt en stdin
  loop cada línea de stream-json
    K-->>R: línea
    R->>M: OnLine
    M-->>O: OnToolUse, OnToolResult, OnAssistantText
    M-->>P: fragmentos de texto, solo en streaming
    M-->>R: true si hay que cortar
  end
  K-->>R: fin del proceso o corte
  R-->>S: ProcessOutcome
  S->>S: Interpret con la última línea result
  S->>S: Meter.Record y log Information
  S-->>P: LlmResult
```

1. **Ajustes y prompt** (`InvokeCoreAsync`). `ClaudeCodeSettings.From` reúne todos los problemas de configuración en una sola `ArgumentException`, que sale como `InvalidSettings`; un adjunto que no se puede dar a Claude Code (tipo, tamaño, mensaje que no es de usuario, o `Attachments: Reject`) sale como `NotSupported` (sección 4.1). Ninguno de los dos lanza proceso ni se reintenta.
2. **Avisos de configuración** (`InvokeCoreAsync`). Un aviso por instancia del servicio para opciones ignoradas en `Tags`, para `OutputMode: Json` en `InProcess`, con hooks o en streaming, para hooks de herramienta en `Tags`, para `OnMaxTurns` inaplicable y para `Isolation: Safe` o `None` en una llamada con herramientas de fichero (sección 11.1); una línea Information cuando los adjuntos encienden `Read` en un rol que no la tiene. En `Native`, las herramientas del framework de la petición se ignoran con un aviso por conjunto distinto o hacen fallar la llamada (`FrameworkTools`, sección 5).
3. **Turno vivo** (`InvokeCoreAsync`). Si la conversación trae la clave de un turno vivo de `InProcess`, se intenta continuarlo antes que nada (sección 6.4); si el modo es `InProcess` con herramientas, empieza un turno nuevo (`StartTurnAsync`) y lo que sigue es lo de la sección 6.
4. **Sesión** (`InvokeCoreAsync`). Solo con `SessionMode: Conversation`: barrido de sesiones viejas, candado por id de sesión y decisión de la sección 9.
5. **Reintentos y puerta** (`RunWithRetriesAsync`). Antes de cada intento y otra vez tras entrar en el hueco se comprueba el enfriamiento de cuota; el intento corre dentro del hueco de concurrencia.
6. **Comando** (`ClaudeCodeCommand.Build`). Resuelve el ejecutable, crea la carpeta temporal y el directorio de trabajo, compone el system prompt con las pistas (y, en `InProcess`, con los nombres de herramienta reescritos), escribe los ficheros de los adjuntos que viajan en la llamada, elige stdin, monta argumentos y entorno.
7. **Proceso** (`ClaudeCodeProcessRunner.RunAsync`). Entorno vaciado y rellenado solo con el del comando, stdin en UTF-8 sin BOM y cerrado tras escribir el prompt, stdout leído línea a línea y entregado al monitor; si el monitor pide cortar, se mata el árbol de procesos. Con hooks el transporte es el interactivo (`RunInteractiveAsync`, sección 7).
8. **Decisiones tras el proceso** (`AttemptAsync`). Si una reanudación de sesión falla porque la sesión no existe, se repite como sesión nueva; si la ejecución terminó por `MaxTurns` y hay sesión, se reanuda para pedir la respuesta (sección 10); si no, se interpreta.
9. **Interpretación** (`Interpret`). Los hooks no aplicados, las negativas agotadas del modo en proceso, el corte del monitor, el timeout, un `result` con error, el código de salida, una salida ilegible o un texto vacío son fallos tipados (sección 15). Con éxito: tokens de `result.usage`, coste (por diferencia en sesiones reanudadas, sección 16), modelo principal de `modelUsage`, ventana de contexto y `FinishReason.Length` si `stop_reason` es `max_tokens`.
10. **Estado de sesión y `Tags`** (`InvokeCoreAsync`). El estado de la sesión se escribe solo si la llamada tuvo éxito; en `Tags` con herramientas, la respuesta se lee como etiquetas (`ResolveTagsAsync`, sección 5).

La línea Information `Invoking claude-code ...` (`AttemptAsync`) resume la llamada antes de lanzarla: tamaño del prompt y del system, herramientas de serie, servidores MCP, número de hooks, número de comandos, aislamiento efectivo, `MaxTurns` (`no cap` si es 0), `OnMaxTurns`, modo de caché aplicado y sesión (`none`, o `resumed|new <id> (<n> messages sent)`); en `InProcess` la escribe `StartAttemptAsync`, marcada `(in process)` y con el número de herramientas del framework y el nombre del servidor. La línea `claude-code <modelo> answered in ...` (`Interpret`) da turnos, tokens con caché leída y escrita, salida, coste de lista, permisos denegados y resumen de herramientas usadas.

## 4. Prompt, system prompt y adjuntos

`claude -p` recibe un único prompt, así que la conversación entera viaja en cada llamada salvo con sesión por conversación (sección 9). En `Native` y `Tags` el prompt va como texto por stdin; en `InProcess` y en cualquier llamada con hooks, como el contenido de una línea JSON de mensaje de usuario del transporte interactivo (secciones 6.8 y 7). `ClaudeCodePrompt.Build` toma el historial con `GetMessagesForRequest` respetando la ventana deslizante del paso y lo separa en dos partes:

- **System prompt**: el `SystemPrompt` de la petición, más el contenido de cada mensaje `system` del historial que no esté ya (sin duplicados), más la instrucción JSON si la petición pide `JsonObject`, más el catálogo de herramientas en modo `Tags`. Sin nada de eso, `"You are a careful assistant. Follow the user's instructions exactly."` (`ClaudeCodePrompt.DefaultSystemPrompt`).
- **Prompt** (`RenderPrompt`): un único mensaje de usuario va tal cual, que es el caso habitual de un paso sin estado; cualquier otro historial va como transcripción con una cabecera fija y bloques `[user]`, `[assistant]` y `[tool result: <nombre>]`. En `Native` las llamadas del asistente se escriben como `[assistant tool call: nombre(args)]`; en `Tags`, como etiquetas `<tool name="...">{...}</tool>`. Un mensaje de usuario con adjuntos lleva detrás una línea por adjunto (sección 4.1).

**Dónde va el system prompt** (`SystemPromptMode`, `ClaudeCodeCommand.Build` y `AddArguments`): `Replace` (por defecto) lo escribe en un fichero temporal y lo pasa con `--system-prompt-file`, que sustituye al de Claude Code (sin personalidad de agente de código y con menos tokens); `Append` usa `--append-system-prompt-file`; `InPrompt` lo antepone al prompt separado por `---`. El fichero temporal se borra al terminar la llamada (`ClaudeCodeCommand.Dispose`).

**Párrafo de pistas** (`ClaudeCodeHints.Paragraph`). Si la configuración lo pide, se antepone al system prompt, separado por `---`, un párrafo con hasta seis partes. La tabla de `ToolNameHints` (nombre que usan las instrucciones del paso → nombre en la sesión) se escribe siempre que haya parejas; en `InProcess` sin `ToolNameHints` va en su lugar una regla general sobre el prefijo de las herramientas (sección 6). Las otras cuatro partes solo se escriben si la llamada tiene herramientas de serie, MCP o en proceso: dónde están los ficheros (`AddDirs`, solo si además hay `ToolNameHints` o `DenyReadPaths`), aviso de carpetas bloqueadas (`DenyReadPaths`), `VerifyHint` (los fragmentos de la petición son pistas, abre el código antes de afirmar y cita ruta completa y rango) y `TurnBudgetHint` (cuántas idas y vueltas quedan, solo si `MaxTurns` es mayor que 0). Las parejas de `ToolNameHints` son de la configuración: el proveedor no adivina nombres. Con `VerifyHint` apagado se observó a Sonnet contestar una auditoría de code smells en 1 turno y sin herramientas; con él, 7 turnos (Read ×4, Grep ×2).

### 4.1 Adjuntos

El prompt viaja como texto, así que un adjunto (imagen, PDF, texto) no puede ir dentro de él: con `Attachments: Files`, el valor por defecto, cada adjunto se guarda como fichero temporal y el prompt le dice al modelo que lo abra con la herramienta `Read` de Claude Code, que lee imágenes y PDF (`ClaudeCodeAttachments.cs`, `ClaudeCodeAttachmentPlan`). Cuesta una ida y vuelta más por adjunto. `Attachments: Reject` conserva el comportamiento anterior: la llamada falla con `NotSupported`, no reintentable. La otra vía posible, enviar el adjunto como bloque de contenido por la entrada `stream-json`, no está hecha (sección 25).

```mermaid
sequenceDiagram
  participant S as ClaudeCodeLlmService
  participant A as ClaudeCodeAttachmentPlan
  participant C as ClaudeCodeCommand
  participant K as proceso claude
  S->>A: Create desde ClaudeCodePrompt.Build
  A-->>S: NotSupported si el tipo no se admite, pasa de MaxAttachmentBytes o no va en un mensaje de usuario
  A-->>S: plan con att-n por adjunto y una línea Attached file tras cada mensaje
  S->>C: Build
  C->>A: Materialize, solo los mensajes que viajan en esta llamada
  A->>A: escribe attachments/guid/att-n.ext bajo TempDirectory
  C->>C: carpeta en add-dir, Read en tools y allowedTools si el rol no la tiene, Auto pasa a restricted
  C->>K: arranca con el prompt que nombra las rutas
  K->>K: Read de cada fichero dentro de la carpeta
  K-->>S: result
  S->>C: Dispose borra la carpeta, también si la llamada falló
```

**Qué se admite.** Por `MediaType`, sin distinguir mayúsculas e ignorando parámetros como `; charset=utf-8`: `image/png`, `image/jpeg`, `image/webp`, `image/gif`, `application/pdf`, `text/markdown`, `text/csv`, `text/html`, `application/json` y cualquier otro `text/*`, que se guarda como `.txt` (`ExtensionOf`). `Kind` del adjunto no se usa. Otro tipo (`application/zip`, `image/svg+xml`), un adjunto mayor que `MaxAttachmentBytes` (20 MiB por defecto, calculado desde la longitud del base64 sin decodificarlo, `DecodedSize`) o un adjunto en un mensaje que no es de usuario fallan con `NotSupported` antes de lanzar nada. Un base64 inválido y una configuración que deniega `Read` entera en `DisallowedTools` fallan con `InvalidSettings` al construir el comando (`Materialize`, `ClaudeCodeCommand.EffectiveTools`).

**Ficheros y prompt.** La carpeta es `<TempDirectory>/attachments/<guid>/` y cada fichero se llama `att-<n>.<ext>`, con `n` contado sobre todo el historial de la llamada; el `Name` del adjunto nunca se usa como ruta. Tras el texto del mensaje va una línea por adjunto con la ruta absoluta en barras hacia delante:

```
[Attached file: C:/Users/<usuario>/AppData/Local/Temp/aitask-claude-code/attachments/3f2a…/att-1.png (image/png, original name "cuadro.png"). Read it with the Read tool before answering.]
```

El nombre original solo aparece como texto y saneado (`SanitizeName`): último segmento, letras, dígitos, espacio y `. - _ ( )`, lo demás pasa a `_`, como mucho 80 caracteres; sin comillas, corchetes ni saltos de línea no puede falsificar otra línea `[Attached file: …]`, y si no queda nada se omite.

**Permisos.** La carpeta va en `--add-dir`. Si el rol no tiene `Read`, se añade solo `Read` a `--tools` y a `--allowedTools` con una línea Information; vale también en `Tags`, que es la única excepción a correr sin herramientas, y en `InProcess`, que por defecto no tiene herramientas de serie. `DenyReadPaths` y `DisallowedTools` no se relajan. La regla es `Read` a secas, no `Read(<carpeta>/**)`, y lo que la acota es el aislamiento: una llamada con adjuntos cuenta como llamada con herramientas de fichero, de modo que `Isolation: Auto` elige `--restricted` y `Read` queda confinada al directorio de trabajo y a las `--add-dir` (sección 11.1). Como dentro de ellas `--restricted` deja leer sin regla (`reason_type: mode`, medido el 2026-11-16), cuando `Read` se añade solo por los adjuntos el proveedor deniega además `Read(//<carpeta>/**)` sobre el directorio de trabajo y cada carpeta de `AddDirs` que no contenga la de los adjuntos (`ClaudeCodeCommand.AttachmentReadFence`): esa `Read` abre los adjuntos y nada más. Medido con el `claude` real: con esas denegaciones se leyó el fichero de la carpeta de adjuntos y se denegaron los del directorio de trabajo y de la `--add-dir` («File is in a directory that is denied by your permission settings»). Con `Isolation: Safe` puesto a mano, esa `Read` podría leer fuera, y el servicio lo avisa.

**Sesión y limpieza.** Con `SessionMode: Conversation` solo se escriben y anuncian los adjuntos del tramo que viaja (`sentTurns`); los de turnos que la sesión ya vio no se repiten, y si la reanudación cae a sesión nueva se escriben todos. La huella de un mensaje (`ClaudeCodeSessionState.Fingerprint`) incluye el `MediaType` y un hash del contenido de cada adjunto solo cuando los tiene, de modo que las huellas de mensajes sin adjuntos, y los estados guardados antes, no cambian. La carpeta se borra con `ClaudeCodeCommand.Dispose` al terminar la llamada, también si falló; en `InProcess` vive lo que el turno vivo, y la reanudación de `ResumeForAnswer` nombra la misma carpeta sin escribir nada, para que los argumentos no cambien y se relea la caché. Un fallo al borrar es un log Debug.

**Límites.** En `InProcess`, un mensaje de usuario con adjuntos que llega a mitad de un turno vivo, junto a los resultados, viaja solo como texto: sus adjuntos no se anuncian (los del mensaje que abre el turno sí). `PromptCache: Auto` decide con las herramientas configuradas y no con la `Read` añadida, así que una llamada sin herramientas y con adjuntos va con la caché apagada aunque haga dos idas y vueltas. En streaming, una llamada con adjuntos entrega el texto por mensaje y no en vivo (sección 17).

**Comprobado con el `claude` real (2026-11-16, 2.1.325, haiku, `LiveAttachmentsTests`):** un `text/plain` con una palabra aleatoria y un PNG de un solo color, una llamada cada uno: el modelo devolvió la palabra y el color, en 2 turnos con `Read x1` y entre 0,0005 y 0,0006 USD de lista por llamada. **Probado solo con el CLI falso** (`AttachmentsTests`): tipos y tamaños rechazados, saneado del nombre, `Read` añadida sin herramientas y en `Tags`, configuración que deniega `Read`, `Reject`, sesión reanudada que solo escribe el tramo nuevo, caída a sesión nueva con todos los adjuntos, huella con adjuntos y borrado de la carpeta también tras un fallo. **No comprobado:** PDF, `webp` y `gif`, ficheros cercanos al límite y adjuntos en `Tags`, `InProcess` o una sesión reanudada con el `claude` real.

## 5. Modos de herramientas: `Native`, `Tags` e `InProcess`

La opción `ToolMode` decide quién ejecuta las herramientas y quién lleva el bucle, y con ello qué controles del framework se conservan.

| | `Native` (por defecto) | `Tags` | `InProcess` |
|---|---|---|---|
| Quién ejecuta las herramientas | Claude Code (sus herramientas de serie, servidores MCP externos, comandos permitidos) | el bucle del framework | las del framework, el bucle del framework; las de serie y las de MCP externos que se configuren, Claude Code |
| Cómo llama el modelo | herramientas nativas | etiquetas `<tool name="...">` en el texto | herramientas nativas `mcp__<servidor>__<tool>` |
| Qué devuelve el proveedor | texto final | `ToolCalls` o texto final | `ToolCalls` o texto final |
| Procesos `claude` por turno del paso | uno | uno por ronda de herramientas | uno, vivo entre las invocaciones del turno (sección 6.3) |
| Qué se reenvía por ronda | nada: no hay rondas fuera del proceso | la transcripción entera, o solo lo nuevo con `SessionMode: Conversation` | solo los resultados, al mismo proceso, como respuesta a su `tools/call` |
| Qué controla el framework | nada de lo que ejecuta Claude Code (lo observa, sección 8, y lo acotan los hooks, sección 7) | todo: `MaxToolIterations`, detector de repeticiones, parada, suspensión, ledger, notas, eventos | todo lo de sus herramientas, porque las ejecuta su bucle; de las de Claude Code, lo mismo que en `Native` |
| Herramientas de serie por defecto | `Read,Grep,Glob` | ninguna | ninguna |
| `MaxTurns` por defecto | 10 | 10 (no actúa: cada ronda es una ida y vuelta) | sin tope |

Ninguno de los tres modos es mejor en todo. `Native` es el más barato cuando las herramientas de Claude Code bastan, pero las llamadas que hace no pasan por ningún control del framework; `Tags` conserva todos los controles a cambio de un proceso por ronda que relee o reenvía la conversación; `InProcess` conserva los controles del framework sobre sus herramientas con un solo proceso por turno, a cambio de un proceso vivo entre invocaciones que hay que retirar si el paso no vuelve (sección 6.3) y de llamadas que llegan de una en una (sección 6.7).

**`Native`.** Claude Code ejecuta su propio bucle dentro de una sola llamada: sus herramientas (`Tools`, por defecto `Read,Grep,Glob`), los servidores MCP de la configuración y los comandos permitidos. Ese bucle es **observable pero no intervenible desde el bucle del framework**: el observador de actividad recibe en vivo cada llamada y su resultado (sección 8), pero el límite de llamadas, el detector de repeticiones, el ledger de lecturas `[Rn]`, el protocolo de notas y `ToolIterationLimit` del framework no ven esas llamadas ni pueden pararlas. Lo único que interviene llamada a llamada son los hooks (sección 7). El proveedor no devuelve nunca `ToolCalls` en este modo. Las herramientas del framework de la petición no se pueden llamar y `FrameworkTools` decide qué pasa con ellas (`InvokeCoreAsync`): `Warn` las ignora con un aviso por conjunto distinto, `Ignore` sin aviso y `Reject` hace fallar la llamada (`NotSupported`, no reintentable) para que el paso pase a su fallback. Para que un rol use herramientas del framework como herramientas nativas de Claude Code está `InProcess` (sección 6), y para publicarlas en otro proceso, un servidor MCP stdio (sección 18), donde llegan a Claude como `mcp__<servidor>__<herramienta>` y `ToolNameHints` traduce los nombres que usa el system prompt del paso. Las etiquetas del texto final (por ejemplo el protocolo de notas) se procesan como con cualquier proveedor (prueba `FrameworkIntegrationTests.Tags_in_the_final_answer_run_their_handlers_exactly_as_with_any_other_provider`); lo que no funciona es la parte del protocolo que depende del ledger de lecturas, porque nadie registra las lecturas de Claude Code.

**`Tags`.** El bucle es el del framework, con todos sus controles. `ClaudeCodeSettings.From` vacía `Tools`, `AllowedTools`, `McpServers`, `McpConfig`, `AddDirs`, `AllowedCommands` y `WritableDirs`, y avisa una vez de las que se habían puesto (`IgnoredInTagsMode`); con ello Claude Code arranca con `--tools ""` y, con `Isolation: Auto`, en `--safe-mode`. La única excepción son los adjuntos, que encienden `Read` y con ella `--restricted` (sección 4.1). El catálogo de `LlmRequest.Tools` (nombre, descripción y JSON Schema compacto) y las reglas del formato van al final del system prompt (`ClaudeCodeToolTags.Catalog`). El modelo llama con `<tool name="NOMBRE">{objeto json}</tool>`, una etiqueta por llamada; `ClaudeCodeToolTags.Parse` las convierte en `ToolCall` con id `cc_<16 hex>`, devuelve el texto de fuera de las etiquetas como `Content` y pone `FinishReason.ToolCalls`. El framework ejecuta las herramientas y vuelve a llamar con la conversación ampliada. Sin herramientas en la petición, el modo solo quita las nativas.

El lector es estricto con lo que acepta y tolerante con lo demás. Nombre fuera del catálogo, cuerpo que no es JSON o no es objeto, y etiqueta sin cerrar o sin `name` son **problemas**, no excepciones: el servicio avisa y hace **una** llamada más con la respuesta rechazada como turno del asistente y una nota `[system note]` que dice qué estaba mal (`ResolveTagsAsync`, `ClaudeCodeToolTags.Correction`). Se queda con la segunda lectura salvo que tenga problemas y menos llamadas que la primera; si la segunda llamada falla, se usa lo que se pudo leer de la primera. Sin ninguna llamada legible, el texto es la respuesta. Las dos llamadas suman su uso (`Merge`), porque es cuota gastada; si la segunda falla, su uso queda solo en `Meter`.

Las dos secuencias siguientes muestran qué se reenvía en cada ronda del bucle del framework, sin sesión y con `SessionMode: Conversation`.

```mermaid
sequenceDiagram
  participant F as Bucle del framework
  participant S as ClaudeCodeLlmService
  participant K as claude
  Note over F,K: Tags sin sesión
  F->>S: ronda 1, historial user
  S->>K: no-session-persistence, stdin con el prompt completo
  K-->>S: texto con etiquetas tool
  S-->>F: ToolCalls con FinishReason.ToolCalls
  F->>F: ejecuta las herramientas y añade los resultados
  F->>S: ronda 2, user, assistant con llamadas, resultados
  S->>K: proceso nuevo, stdin con la transcripción entera
  K-->>S: respuesta final en texto
  S-->>F: Content
```

```mermaid
sequenceDiagram
  participant F as Bucle del framework
  participant S as ClaudeCodeLlmService
  participant K as claude
  Note over F,K: Tags con SessionMode Conversation
  F->>S: ronda 1, historial user
  S->>K: session-id nuevo, stdin con el prompt completo
  K-->>S: texto con etiquetas tool
  S->>S: guarda v2 con la huella del último mensaje enviado
  S-->>F: ToolCalls
  F->>F: ejecuta las herramientas
  F->>S: ronda 2, user, assistant, resultados
  S->>S: ancla en el user enviado, tramo nuevo son los resultados
  S->>K: resume con el mismo id, stdin solo con los resultados
  K-->>S: respuesta final, la caché relee lo anterior
  S-->>F: Content
```

En `Tags` sin sesión cada ronda escribe en caché la transcripción entera; con sesión, solo lo nuevo. La medida real del 2026-11-16 (sección 22) da −55 % de coste con el mismo trabajo. Si la primera respuesta de una ronda con sesión no se pudo leer, el estado de sesión se descarta y la segunda llamada va sin sesión, porque la sesión contiene la respuesta ilegible y no la que guardará el framework (`ResolveTagsAsync`).

**Comprobado con el `claude` real (2026-11-07, 2.1.319, sonnet, `--safe-mode --tools ""`, system propio con 2 herramientas ficticias, 5 llamadas):** formato respetado en 5 de 5 (3 etiquetas bien formadas, 1 respuesta final en texto tras recibir el resultado, 1 con `stream-json`); latencia de pared 3-5 s por llamada (API 1,3-2,9 s); entrada ~1.050 tokens (≈800 de arranque fijo más el catálogo) con la 2.ª llamada servida de caché (0,0008 USD de lista); salida 66-260 tokens; JSON de argumentos parseable, incluidas barras invertidas de expresiones regulares. Con `--include-partial-messages` llegan 10 deltas de texto y la etiqueta se ve crecer por trozos. Prueba viva con el bucle del framework: `LiveTests.Tags_mode_with_the_real_claude_runs_a_framework_tool_through_the_framework_loop` (2 llamadas, 6 s). **No comprobado:** catálogos de 15-20 herramientas reales, argumentos grandes y cuerpos que contengan `</tool>`.

## 6. Modo en proceso (`InProcess`)

Las herramientas del framework que trae la petición se ofrecen a Claude Code como herramientas **nativas**, servidas por un servidor MCP de tipo `sdk` que vive en el proceso de AITask y habla el protocolo de control del Agent SDK sobre stdin y stdout (`ClaudeCodeInProcessServer`). El proveedor no ejecuta ninguna: cuando el modelo llama a una, la llamada vuelve al framework como una respuesta con `ToolCalls`, el bucle de `BaseLlmStep` la ejecuta con sus controles y vuelve a invocar al proveedor con el resultado, que llega al **mismo** proceso `claude`, vivo y esperando. Hacia el framework es el contrato de `Tags` (el proveedor devuelve llamadas y el framework reinvoca con los resultados), con llamadas nativas y un solo proceso por turno en lugar de uno por ronda. El framework no tiene contratos nuevos para esto: el proveedor trabaja con lo que ya recibe (`Tools`, la conversación con sus metadatos y `Options`). El diseño está en `docs/claude-code/MODO-EN-PROCESO.md`, y el código en `ClaudeCodeLlmService.InProcess.cs` (`StartTurnAsync`, `TryContinueTurnAsync`, `AfterPauseAsync`), `ClaudeCodeLiveTurn.cs`, `ClaudeCodeInteractiveProcess.cs` y `ClaudeCodeInProcessServer.cs`.

### 6.1 Cuándo actúa

```mermaid
flowchart TD
  inv["InvokeCoreAsync"] --> key{"Metadata trae la clave claude-code.live-turn"}
  key -->|"sí"| parked{"El turno sigue aparcado y su proceso vivo"}
  parked -->|"no"| gone["Aviso, el turno ya no existe"]
  parked -->|"sí"| plan{"La conversación continúa el turno, sección 6.4"}
  plan -->|"sí"| cont["Continuación: entrega los resultados y sigue leyendo el mismo proceso"]
  plan -->|"no"| stop["Aviso y se mata el proceso"]
  key -->|"no"| mode{"ToolMode"}
  gone --> mode
  stop --> mode
  mode -->|"Native o Tags"| other["Llamada de ese modo"]
  mode -->|"InProcess"| tools{"La petición trae Tools"}
  tools -->|"no"| nat["Llamada Native sin herramientas del framework, con los valores por defecto de Native"]
  tools -->|"sí"| turn["Primera invocación de un turno nuevo"]
```

`ClaudeCodeSettings.From` rebaja `InProcess` a `Native` cuando la petición no trae herramientas, antes de aplicar los valores por defecto, así que esa llamada lleva los de `Native` (`Read,Grep,Glob`, `MaxTurns` 10) y su transporte (prompt por stdin y stdin cerrado). La clave de un turno vivo se mira antes que el modo y con cualquier petición (`InvokeCoreAsync`), porque la invocación que pide la respuesta final cuando el framework corta el bucle puede llegar con `tool_choice: none` o sin herramientas.

### 6.2 Flujo de un turno

```mermaid
sequenceDiagram
  participant F as Bucle de BaseLlmStep
  participant S as ClaudeCodeLlmService
  participant T as ClaudeCodeLiveTurns
  participant V as ClaudeCodeInProcessServer
  participant K as proceso claude
  F->>S: invocación 1 con Tools
  S->>K: arranca con el servidor sdk en línea y escribe la línea user con el prompt
  K->>V: handshake MCP, initialize, notifications/initialized y tools/list
  V-->>K: control_response con las herramientas
  K->>V: control_request tools/call de mcp__aitask__lookup
  V->>S: llamada pendiente, sin contestar
  S->>T: Park con el plazo de inactividad
  S-->>F: ToolCalls con el nombre sin prefijo, el id del tool_use y el texto previo, coste 0
  Note over K: aparcado y vivo, con el tools/call abierto
  F->>F: ejecuta la herramienta con sus controles y publica sus eventos
  F->>S: invocación 2 con el resultado como mensaje tool
  S->>T: Take por la clave de Metadata
  S->>V: Deliver, el resultado contesta el tools/call
  V-->>K: control_response con el resultado
  K-->>S: stream hasta otra pausa o hasta el result
  alt otra llamada del framework
    S-->>F: ToolCalls, y el ciclo se repite sobre el mismo proceso
  else result
    S->>K: cierra stdin tras idle y el proceso sale
    S->>T: retira el turno
    S-->>F: texto final con el uso que faltaba y el coste del turno
  end
```

1. **Primera invocación** (`StartTurnAsync`, `StartAttemptAsync`). Decide la sesión como en `Native`, recorre los intentos de `RetryMaxAttempts`, construye el comando y arranca el proceso con `ClaudeCodeInteractiveProcess.StartAsync`; con hooks, antes del prompt va su `initialize` (sección 7). Si la conversación ya traía tráfico de herramientas (una caída a llamada nueva, sección 6.4), viaja como la transcripción etiquetada de siempre, con `[assistant tool call: …]` y `[tool result: …]`.
2. **Pausa.** Cuando Claude Code envía un `tools/call` al servidor, la petición de control queda abierta sin contestar (`ClaudeCodePendingCall`) y la invocación devuelve un `LlmResponse` con `ToolCalls`: el nombre sin el prefijo `mcp__<servidor>__`, como `Id` el del `tool_use` de Claude (`_meta["claudecode/toolUseId"]`, o `cc_inproc_<n>` si no viene), `FinishReason.ToolCalls` y como `Content` el texto del bucle principal del asistente desde la pausa anterior (sin el de los subagentes). El turno queda aparcado en `ClaudeCodeLiveTurns` y su clave, un GUID en texto, se deja en `Conversation.Metadata["claude-code.live-turn"]` (`ClaudeCodeLlmService.LiveTurnMetadataKey`), que es una cadena para que la metadata siga siendo serializable. La clave es **nueva en cada pausa** (`ClaudeCodeLiveTurns.Park`, `ClaudeCodeLiveTurn.NewKey`): una copia vieja de la conversación, por ejemplo una rama clonada antes de una pausa anterior, o el temporizador tardío de una pausa anterior ya no alcanzan el turno, y su invocación cae a llamada nueva sin tocarlo. Dos ramas clonadas después de la misma pausa sí llevan la misma clave: la primera que vuelve continúa el turno y la otra cae a llamada nueva, con trabajo duplicado pero sin entregar un resultado a la llamada equivocada, porque los ids son los del `tool_use` de Claude.
3. **Continuación** (`TryContinueTurnAsync`). El framework ejecuta la herramienta, añade el resultado como mensaje de rol `tool` con su `ToolCallId` y vuelve a invocar. El proveedor retira la clave, toma el turno, comprueba que la conversación lo continúa (sección 6.4), entra en la puerta de concurrencia, contesta el `tools/call` pendiente con el resultado (`ClaudeCodeLiveTurn.Deliver`) y sigue leyendo hasta la siguiente pausa o hasta el `result`.
4. **Fin** (`AfterPauseAsync`). Con el `result` se interpreta la respuesta como en `Native` (`Interpret`), se cierra stdin, el proceso sale, el turno sale del registro y, con sesión por conversación, se escribe su estado.

### 6.3 El turno vivo

`ClaudeCodeLiveTurns` es un registro estático compartido por todas las instancias del servicio, porque el framework crea una por rol y una conversación puede pasar por cualquiera. Un turno guarda el proceso y su transporte, el monitor del stream, el servidor en proceso con las llamadas pendientes, los hooks, el uso ya informado al framework, los ajustes con que arrancó, su sesión y su puerta. Todo eso es de la **primera invocación**: los hooks y el observador de actividad se instalan al arrancar el proceso y viven con él, de modo que retirar o cambiar `ClaudeCodeHooks` o el observador en los metadatos entre invocaciones no cambia nada en ese turno, y de los ajustes de las invocaciones siguientes solo cuentan su `RequestTimeoutSeconds` y su `InProcessIdleTimeoutSeconds`. Su fin llega por una de estas vías:

- **`result`:** fin normal, en la invocación que lo lee.
- **Inactividad:** `InProcessIdleTimeoutSeconds` (600 s por defecto, admite decimales) sin que ninguna invocación vuelva; se mata el árbol de procesos, se retira el turno y queda un aviso. Tiene que ser mayor que la herramienta del framework más lenta, porque mientras el framework la ejecuta el turno está aparcado.
- **`ClaudeCodeLiveTurns.Abandon(conversation)`:** mata ya el turno de esa conversación y quita la clave; devuelve `false` si no había. Es para el anfitrión que sabe que el paso terminó sin volver al proveedor (parada, suspensión que no se reanudará, cancelación). `AbandonAll()` mata todos los aparcados y devuelve cuántos; `IsParked(conversation)` y `Count` permiten consultarlo.
- **Sustitución:** una invocación de la misma conversación que no lo continúa (sección 6.4).
- **Cancelación, timeout o corte** de la invocación que lo está leyendo, y cualquier excepción en ella.
- **Salida del anfitrión:** un manejador de `AppDomain.ProcessExit` mata todos los árboles de procesos vivos, aparcados o en lectura.

```mermaid
stateDiagram-v2
  [*] --> Arrancado: primera invocación, StartAsync
  Arrancado --> Leyendo: prompt escrito en stdin
  Leyendo --> Aparcado: tools/call del framework, ToolCalls devueltas
  Aparcado --> Leyendo: continuación con los resultados
  Leyendo --> Terminado: result, stdin cerrado y salida del proceso
  Leyendo --> Fallido: timeout, cancelación, corte del monitor o negativas agotadas
  Aparcado --> Abandonado: plazo de inactividad, Abandon o AbandonAll
  Aparcado --> Sustituido: invocación que no lo continúa, o proceso muerto mientras esperaba
  Sustituido --> [*]: se mata y empieza una llamada nueva
  Terminado --> [*]
  Fallido --> [*]
  Abandonado --> [*]
```

Un turno que no termina con su `result` (inactividad, `Abandon`, sustitución, cancelación) cuenta en el medidor como llamada fallida con el uso que mostró el stream (`ClaudeCodeUsageMeter.RecordAbandoned`, llamado desde `ClaudeCodeLiveTurn.StopAsync`). Uno cuya invocación final falla (timeout, corte del monitor, `result` con error) cuenta el fallo una vez y suma también los tokens y llamadas que mostró el stream (`ClaudeCodeLiveTurn.RecordFailedUsage`, `ClaudeCodeUsageMeter.RecordFailedUsage`, probado con el escenario falso `ip-failfinal`). El framework, en cambio, se queda en ambos casos con los tokens de las pausas ya devueltas y sin coste: el uso posterior a la última pausa y el coste de lista del turno solo los ve el medidor.

**Queda sin cubrir** la muerte abrupta del proceso .NET, que no dispara `ProcessExit`. Un Job Object de Windows con `KILL_ON_JOB_CLOSE` lo cubriría, pero el del framework (`AITaskAgent.Core/Support/Exec/ProcessJob.cs`) es `internal` y el proveedor no referencia `AITaskAgent.Core`, así que usarlo exige tocar el framework o copiar su P/Invoke, y no está hecho. Lo único medido es lo que hace un `claude` real aparcado al que se le cierra stdin (`LiveTests.InProcess_probe_a_parked_real_claude_whose_stdin_closes`): sale solo, con código 0, a los 3,3 s, pero antes sigue llamando al modelo, de modo que el stream pasó de 1.343 tokens de prompt en la pausa a 6.554 y de una llamada de herramienta a tres. La rotura de stdout que también produce la muerte real del anfitrión no se probó.

En el repositorio, `CustomStatelessTemplateLlmStep.FinalizeAsync` (`Samples/CodebaseAnalysis.Core/Steps/CustomStatelessTemplateLlmStep.cs`) llama a `ClaudeCodeLiveTurns.Abandon` sobre la conversación del paso cuando este termina sin suspenderse, con éxito o con error; si el paso se suspende, deja el turno vivo para que una reanudación en el mismo proceso del anfitrión lo continúe antes del plazo de inactividad.

### 6.4 Continuación y caída a una llamada nueva

Una invocación continúa el turno cuando la conversación trae la clave de un turno que sigue aparcado, su proceso sigue en marcha y se cumple una de estas dos condiciones (`ClaudeCodeLiveTurn.Plan`):

- **Resultados completos:** cada llamada devuelta tiene su mensaje `tool` con ese `ToolCallId` y detrás del último solo hay mensajes de usuario. Esos mensajes viajan pegados al último resultado tras la marca `[Message from the user]`, y el modelo los ve en ese mismo momento.
- **Bucle cortado antes de ejecutar:** el framework no admite más herramientas (`tool_choice: none` o petición sin herramientas, `NoMoreTools`), ninguna llamada devuelta tiene resultado ni aparece en la conversación, y desde la pausa solo se han añadido mensajes de usuario. Cada llamada recibe como error `Not executed: the host ended the tool loop before running this call.` y la última lleva esos mensajes como instrucción.

Cuando no se cumple ninguna (el proceso murió, el turno se abandonó o caducó, el anfitrión se reinició, faltan resultados o hay mensajes que no son de usuario detrás de ellos) la invocación **no falla**: se mata el proceso si seguía vivo, se registra un aviso con el motivo y se arranca una llamada nueva con la conversación tal como está. Como el estado de la sesión por conversación se retira mientras el turno vive (sección 6.9), un turno muerto aparcado deja la conversación sin estado y la llamada nueva abre otra sesión con el historial completo como transcripción.

Con `NoMoreTools`, además de entregar los resultados, el servidor pasa a contestar al instante cualquier llamada nueva a una herramienta del framework, también las que estuvieran en cola, con el error `Not executed: no more tool calls are allowed in this turn. Write your final answer now with the information you already have.` (`ClaudeCodeInProcessServer.Refusal`). Si el modelo sigue llamando, la negativa se repite hasta `MaxRefusedCalls` (10, interno); a la siguiente el proceso se mata y la llamada falla con `[claude-code:MaxTurns] The model kept calling framework tools after being told that no more are allowed…`, no reintentable (`Interpret`). Una primera invocación que ya llega con `tool_choice: none` arranca el servidor con la negativa puesta.

Lo que pasa con el turno en cada salida del bucle del framework se ha leído en `BaseLlmStep.LlmInvocation.cs` y `BaseLlmStep.cs`:

| Lo que hace el framework | Dónde | Qué pasa con el turno vivo |
|---|---|---|
| Límite de iteraciones sin hook: devuelve `ToolIterationLimitExceededException` **sin** invocar al proveedor | `InvokeLlmWithToolsAsync` | Queda aparcado hasta el plazo de inactividad, `Abandon` o la siguiente llamada de la conversación. Si `RetryMiddleware` reintenta el paso, el reintento añade el error como mensaje de usuario detrás de los resultados y continúa el turno con esa instrucción |
| Límite de iteraciones con `onToolLimit`: añade el prompt de respuesta final como mensaje de usuario, pone `tool_choice: none` y reinvoca | `HandleToolLimitAsync` | Continuación con resultados completos: los resultados y el prompt llegan al modelo, y desde ahí toda llamada a una herramienta del framework recibe la negativa hasta el `result` |
| Corte por el detector de repeticiones: no añade las llamadas a la conversación; con `onToolLimit` reinvoca igual que arriba | `IsStuckRepeatingToolCalls`, `StopWithMessage` | Sin hook queda aparcado; con hook, continuación por «bucle cortado antes de ejecutar» |
| Una herramienta lanza `ToolLoopStopRequestedException`: el resultado entra en la conversación y no reinvoca | `ExecuteToolCallsAsync` | Queda aparcado sin continuación (plazo de inactividad o `Abandon`); con `onToolLimit` reinvoca y es una continuación normal |
| Suspensión tras las herramientas (`request_user_input`): no reinvoca | `TryTakeSuspension(AfterToolCalls)` | Queda aparcado. Si la ejecución se reanuda en este mismo proceso del anfitrión antes del plazo, la respuesta del usuario llega como mensaje detrás de los resultados y el turno continúa; si no, llamada nueva. La continuación tras una reanudación no tiene prueba propia |
| Suspensión por una etiqueta de la respuesta, antes de ejecutar las llamadas | `TryTakeSuspension(AfterResponse)` | Al reanudar, las llamadas no están en la conversación y la petición admite herramientas: llamada nueva |
| Reintento por respuesta no válida | `ExecuteAsync` (`attempt > 1`) | El turno ya terminó con su `result`: llamada nueva, o reanudación de la sesión |

### 6.5 Uso mixto, orígenes y qué controla el framework

En la misma llamada conviven las herramientas del framework, que vuelven como `ToolCalls`, y las propias de Claude Code: las de serie que se enciendan con `Tools` y las de servidores MCP externos (`McpServers`, `McpConfig`), que Claude Code ejecuta dentro del turno sin que el proveedor las devuelva. El monitor clasifica cada llamada del stream por su nombre (`ClaudeCodeStreamMonitor.OriginOf`) y la marca con un origen (`ClaudeCodeToolOrigin`):

| Origen | Nombre en el stream | Quién la ejecuta |
|---|---|---|
| `Framework` | `mcp__<servidor en proceso>__<tool>` | el bucle del framework, que publica sus eventos |
| `ClaudeCode` | `Read`, `Grep`, `PowerShell`… | Claude Code |
| `ExternalMcp` (con `McpServer`) | `mcp__<servidor>__<tool>` | Claude Code, a través de ese servidor |
| `MisnamedFramework` | el nombre sin prefijo de una herramienta del framework | nadie: Claude Code responde «herramienta inexistente» (sección 6.6) |

El resumen del log separa las dos clases (`tool calls [framework: mcp__aitask__lookup_code x1; Claude Code: Read x1]`, `ClaudeCodeStreamMonitor.ToolSummary`), y cada pausa deja una línea Information con las llamadas devueltas y el número de invocación.

| Lo controla el framework | Lo controla Claude Code |
|---|---|
| las herramientas del framework, porque las ejecuta su bucle: qué hay y qué hacen, `ToolStartedEvent` y `ToolCompletedEvent`, `MaxToolIterations` y `onToolLimit`, detector de repeticiones, `ToolLoopStopRequestedException`, suspensión y protocolo de notas | el bucle con el modelo dentro del proceso y la sesión (`--session-id`, `--resume`) |
| el historial: las llamadas, sus resultados y el texto intermedio entran en la conversación como con cualquier proveedor con bucle | sus herramientas de serie y las de MCP externos, que solo acotan `MaxTurns` (si se pone explícito), `MaxBudgetUsd`, los permisos, el timeout de cada invocación y los hooks (sección 7) |

### 6.6 Nombres con prefijo y llamadas mal nombradas

El modelo ve las herramientas como `mcp__<servidor>__<tool>`, mientras que las plantillas de los pasos las nombran sin prefijo. En la ejecución real I del 2026-11-16 (sección 22, con el diseño anterior del modo) el stream traía, además de las 27 llamadas servidas, 14 bloques `tool_use` con el nombre sin prefijo que nunca llegaron al servidor: Claude Code no tiene ninguna herramienta con ese nombre, devuelve su error de herramienta inexistente y el modelo reintenta con el prefijo, una ida y vuelta perdida. La regla general del párrafo de pistas no bastó; con la reescritura que sigue, la ejecución I2 bajó a una sola.

**Reescritura** (`InProcessQualifyToolNames`, por defecto `true`; `ClaudeCodeHints.QualifyToolNames`). Antes de que Claude Code lo reciba, el **system prompt del paso** se reescribe con el prefijo (`read_source` → `mcp__aitask__read_source`). El prompt no se toca, porque lleva datos (código, historia, contenido de una página). La sustitución distingue mayúsculas y va por identificador completo: no toca un nombre dentro de otro identificador (`include_archived`), ya prefijado, dentro de una ruta o nombre de fichero (`src/read_source.cs`, `read_source.md`). Un nombre con `_`, `-` o dígitos se reescribe donde aparezca; una palabra corriente (`include`, `search`) solo entre comillas invertidas, porque en prosa casi nunca es la herramienta. Los nombres que son clave de `ToolNameHints` no se tocan. Límite conocido: un parámetro escrito entre comillas invertidas con el mismo nombre que una herramienta también se reescribe.

La reescritura ocurre al construir el comando, después de decidir la sesión, y es determinista: la huella de la sesión por conversación se calcula sobre el system prompt original y el prefijo de la caché no cambia entre llamadas con las mismas herramientas. Si la configuración no trae `ToolNameHints`, el párrafo de pistas añade además la regla general («cada herramienta de estas instrucciones se llama `mcp__<servidor>__<name>`; un nombre sin el prefijo no existe»); si los trae, mandan los de la configuración.

**Llamadas mal nombradas** (`ClaudeCodeStreamMonitor`, `IsMisnamed`). Una llamada por el nombre sin prefijo de una herramienta en proceso que no sea también una herramienta de serie configurada lleva el origen `MisnamedFramework`: no se suma a las llamadas de herramienta del medidor, aparece en el resumen como `read_source x6 (no prefix, rejected)`, deja un aviso que remite a `InProcessQualifyToolNames` y llega al observador con `Misnamed = true`. El adaptador del anfitrión del repositorio no la publica como evento de herramienta, porque no ejecutó nada (sección 8).

### 6.7 Llamadas de una en una

Claude Code solo envía en paralelo los `tools/call` de herramientas declaradas con `readOnlyHint` (comprobado en la sonda del 2026-11-16), y la definición que recibe el proveedor (`ToolDefinition`: nombre, descripción, esquema y objeto nativo) no dice si una herramienta solo lee. Por eso `tools/list` las ofrece todas sin esa anotación y las llamadas llegan **de una en una**: una ronda del framework por llamada. El proveedor agrupa aun así en la misma pausa las llamadas que lleguen con menos de 200 ms de silencio entre ellas (`ClaudeCodeLiveTurn.BatchWindow`, interno), y una llamada que llegue después de devolver la tanda queda en cola y se devuelve en la siguiente invocación sin esperar. Anotar las de solo lectura exigiría que `ToolDefinition` llevara ese dato, lo que es un cambio del framework.

### 6.8 Declaración del servidor, transporte y protocolo de control

```json
"Options": { "ToolMode": "InProcess", "InProcessServerName": "aitask", "InProcessIdleTimeoutSeconds": 600 }
```

`ClaudeCodeCommand.AddArguments` y `BuildEnvironment` añaden a lo de siempre:

- **`--input-format stream-json`**, además de `--output-format stream-json --verbose`; es el transporte interactivo, que también usa cualquier llamada con hooks (`ClaudeCodeSettings.Interactive`).
- **El servidor en línea**: `--mcp-config '{"mcpServers":{"aitask":{"type":"sdk","name":"aitask"}}}'` (`InProcessMcpConfig`), como último valor de `--mcp-config` detrás del fichero generado de `McpServers` y del `McpConfig` del usuario, si los hay. Va en línea porque es la forma comprobada con el `claude` real; un fichero con una entrada `sdk` no se probó. `--strict-mcp-config` sigue puesto y no excluye al servidor `sdk`.
- **La regla `mcp__<InProcessServerName>`** en `--allowedTools` (`AllowedRules`): permite el servidor entero. Con `dontAsk` es la que hace que las llamadas pasen sin pregunta.
- **`CLAUDE_CODE_SDK_READS_SESSION_STATE=1`** en el entorno, la variable que fija el Agent SDK, para que el CLI emita `session_state_changed` (salvo que `Env` la traiga).

El nombre del servidor (`InProcessServerName`, por defecto `aitask`) admite letras, dígitos, `-` y `_` y no puede coincidir con una clave de `McpServers`; si falla cualquiera de las dos cosas, `InvalidSettings`. No se valida contra el contenido de un `McpConfig` externo. El servidor en proceso no cuenta para `Isolation: Auto`: sin otros servidores, comandos, carpetas escribibles, adjuntos ni herramientas de fichero de serie la llamada va con `--safe-mode`, que sí carga servidores `sdk` (comprobado con el `claude` real), y el monitor exige que aparezca `connected` en `system/init` como cualquier servidor de `McpServers` (si no, `McpUnavailable`).

**Transporte** (`ClaudeCodeInteractiveProcess`). El proceso se arranca, se escribe el prompt como **una línea JSON de mensaje de usuario** (`ClaudeCodeInProcessServer.UserMessage`: `{"type":"user","session_id":"","message":{"role":"user","content":"…"},"parent_tool_use_id":null}`) y stdin queda abierto. Un lector recorre stdout línea a línea durante toda la vida del proceso, que puede ser más larga que la invocación que lo arrancó. Las `control_request` y `control_cancel_request` van al servidor en proceso o a los hooks, cada una en su propia tarea para que un `tools/call` que espera al framework no pare la lectura, y no entran en la salida guardada ni en el monitor; sus respuestas se escriben en stdin de una en una (`StdinChannel`). El resto de líneas pasan al monitor. Tras una línea `result`, en cuanto llega `session_state_changed` con `idle` se cierra stdin; si no llega, se cierra 3 s después del último `result`, y otro `result` reinicia la espera (`ResultIdleGrace`). Con stdin cerrado el proceso tiene 10 s para salir (`ExitGrace`); si no sale, se mata el árbol y, si ya imprimió un `result`, el código de salida se toma como 0 y ese `result` vale como respuesta. Al terminar el turno por cualquier vía, `ShutdownAsync` mata el proceso si sigue vivo, cancela las peticiones de control pendientes y las espera hasta 5 s (`ToolDrainTimeout`, con aviso si alguna no termina).

```mermaid
stateDiagram-v2
  [*] --> Abierta: línea user escrita
  Abierta --> EsperaIdle: llega result
  EsperaIdle --> EsperaIdle: otro result reinicia la espera
  EsperaIdle --> Cerrada: session_state_changed idle
  EsperaIdle --> Cerrada: 3 s sin idle
  Cerrada --> Terminado: el proceso sale solo
  Cerrada --> Matado: 10 s sin salir, vale el result impreso
  Abierta --> Matado: timeout, cancelación, corte del monitor, negativas agotadas, inactividad o Abandon
  EsperaIdle --> Matado: timeout o cancelación
  Terminado --> [*]
  Matado --> [*]
```

Los tres márgenes son fijos y no son opciones. La entrada no se cierra al escribir el prompt, como en los otros modos, porque con un servidor `sdk` el CLI necesita stdin para recibir las respuestas: la sonda comprobó que el proceso no termina solo con stdin abierto y sale con código 0 entre 0,5 y 1 s después de cerrarlo; que cerrarlo antes rompa las llamadas lo dicen el código del Agent SDK y la documentación de Claude Code, no una prueba.

**Protocolo de control** (`ClaudeCodeInProcessServer.HandleAsync`, `ClaudeCodeInteractiveProcess.Route`):

- **`mcp_message`** dirigido a este servidor (`server_name` igual a `InProcessServerName`): `initialize` (devuelve la versión de protocolo que pide el CLI, o `2025-06-18` si no pide ninguna, `capabilities.tools` y `serverInfo`), `tools/list`, `tools/call` y `ping` (resultado vacío). Una notificación (sin `id`), como `notifications/initialized`, recibe `{"jsonrpc":"2.0","result":{}}`, porque el CLI espera respuesta también entonces; cualquier otro método, el error JSON-RPC `-32601`. Un `server_name` distinto o un mensaje sin objeto `message` reciben una `control_response` de error.
- **`hook_callback`** va a los hooks de la llamada (sección 7), o recibe un error si no los hay.
- **Cualquier otro subtipo** (`can_use_tool`…) recibe una `control_response` de error.
- **`control_cancel_request`** de un `tools/call` pendiente lo contesta como `Cancelled.` con error; lo que el framework entregue después para esa llamada no llega a ninguna parte.
- **Una petición que no se puede leer** se contesta con error en lugar de dejar al CLI esperando (`Dispatch`).

`tools/list` devuelve nombre, descripción y el esquema JSON de parámetros tal cual (`ToolDefinition.ParametersJsonSchema`), con `"type":"object"` añadido si el esquema no trae `type`, porque la API exige un esquema de objeto; un esquema que no es JSON va como objeto sin parámetros, con un aviso. `tools/call` no ejecuta nada: espera a la respuesta que entrega la continuación y la devuelve como un bloque de texto, con `isError: true` si es un error. El CLI espera sin plazo práctico (la documentación da unas 28 h a `MCP_TOOL_TIMEOUT` y su plazo de inactividad MCP no se aplica a servidores SDK; la sonda esperó 20 s sin cancelación), así que el único plazo de un turno aparcado es el propio.

El `initialize` del protocolo de control (el que el Agent SDK manda al empezar) solo se envía cuando la llamada tiene hooks (sección 7). La sonda del 2026-11-16 comprobó que no es obligatorio: el CLI hace el handshake MCP por su cuenta en cuanto arranca.

### 6.9 Puerta de concurrencia, plazos, reintentos y sesión

La puerta de `MaxConcurrentRequests` se ocupa solo mientras una invocación lee el proceso; un proceso aparcado no la ocupa, de modo que puede haber más procesos `claude` vivos que el límite, pero nunca más leyendo a la vez. `RequestTimeoutSeconds` rige cada invocación por separado (un timeout mata el turno y falla como `Timeout`), y la guarda de cuota y su enfriamiento se comprueban al empezar cada invocación, también en las continuaciones, donde un bloqueo de cuota mata el turno. Los reintentos de `RetryMaxAttempts` solo valen para la primera invocación, cuando todavía no se ha devuelto nada al framework; un fallo en una continuación se devuelve tal cual.

Con `SessionMode: Conversation` la primera invocación decide sesión como en `Native` (`--session-id` o `--resume` con el tramo nuevo) y toma el candado por id de sesión solo mientras dura esa invocación. Mientras el turno vive, el estado de la sesión se retira de los metadatos, porque el fichero de sesión contiene un turno a medias que nadie debe reanudar; al terminar con éxito se escribe con el historial de la última invocación (`ClaudeCodeSessionRun.AdvanceTo`), de modo que el último mensaje enviado a la sesión es el último resultado entregado. Si el turno muere aparcado, la siguiente llamada abre una sesión nueva con el historial completo. El fichero de la sesión vieja no queda fuera del índice, porque se anota en `sessions.json` en cada pausa (`AfterPauseAsync`, `RecordSession`), y lo borra el barrido por retención; `ClaudeCodeSessions.Forget` no lo alcanza, porque el estado ya no está en los metadatos. Una reanudación cuya sesión no existe se repite como sesión nueva, igual que en `Native` (sección 9).

### 6.10 Uso y coste

Cada invocación intermedia informa los tokens de los mensajes del asistente leídos en su tramo, contando cada `message.id` una sola vez (`ClaudeCodeLiveTurn.TakeStreamUsage`), con coste 0 y no `null`, porque con `null` el framework pondría el precio de su catálogo y el turno se contaría dos veces. La invocación final informa lo que el `result` añade a lo ya informado (`TakeRemainder`) y el coste del turno entero (`total_cost_usd`, con la resta de la sesión reanudada de la sección 9). La suma de las invocaciones cuadra con el `result`: con el CLI falso por construcción, y con el `claude` real en la prueba viva de dos rondas, donde la suma de las tres invocaciones coincidió con el medidor. `Meter` registra el turno una sola vez, al terminar, con todas las llamadas que vio el monitor; la línea final `the turn … ended after N invocation(s): X framework call(s) returned, Y refused` resume el turno. El log a nivel Information no da el coste de cada invocación, solo los tokens de las intermedias y el coste de lista de la final. En streaming el paso no recibe estos costes y pone el precio de su catálogo a los tokens de cada invocación (sección 17).

### 6.11 Opciones y valores por defecto

| Opción | En `InProcess` | Motivo o nota |
|---|---|---|
| `InProcessServerName` | `aitask` | letras, dígitos, `-` y `_`; distinto de las claves de `McpServers` |
| `InProcessIdleTimeoutSeconds` | 600 | plazo de un turno aparcado; admite decimales, y 0 o negativo vuelve al valor por defecto |
| `InProcessQualifyToolNames` | `true` | sección 6.6 |
| `Tools` | ninguna herramienta de serie (`--tools ""`) | las herramientas del framework traen sus controles; si la configuración nombra herramientas de forma explícita, se respetan (uso mixto) |
| `MaxTurns` | sin tope: ni `--max-turns` ni corte del monitor | el bucle del framework acota sus herramientas; un valor explícito mayor que 0 se aplica al proceso entero, como en `Native` |
| `OutputMode` | `Stream` siempre | el protocolo viaja por el stream; `Json` se ignora con un aviso |
| `OnMaxTurns: ResumeForAnswer` | no aplica | se ignora con un aviso y un corte por `MaxTurns` falla la llamada |
| `Isolation: Auto` | `Safe` sin herramientas de fichero de serie, adjuntos, servidores externos, comandos ni carpetas escribibles; si no, `Restricted` | el servidor en proceso no cuenta (sección 11.2) |
| Adjuntos | encienden `Read` aunque `Tools` esté vacía | sección 4.1 |
| `PromptCache: Auto` | `FiveMinutes` | cuenta como llamada con bucle (sección 13) |
| `ToolNameHints` vacío | regla general del prefijo | sección 6.6 |
| `FrameworkTools` | no aplica | solo decide en `Native` |

### 6.12 Compatibilidades y lo que queda fuera

- **Sesión por conversación**: sección 6.9.
- **`OnMaxTurns: ResumeForAnswer`**: queda fuera. Un segundo proceso para pedir la respuesta no encaja con un turno repartido entre invocaciones, así que la opción se ignora con aviso (`ClaudeCodeSettings.From`) y un corte por `MaxTurns` explícito falla la llamada.
- **Hooks**: los de la primera invocación se registran una vez por proceso y siguen atendiéndose entre las invocaciones del turno; los que traigan las invocaciones siguientes no se instalan (sección 6.3). Un `PreToolUse` que cambia la entrada de una herramienta del framework actúa antes de que la llamada vuelva al framework, que la recibe ya cambiada (sección 7).
- **Observador de actividad**: el de la petición que arranca el turno lo ve entero, también lo que pasa entre invocaciones (sección 8).
- **`AllowedCommands`, `AddDirs`, `WritableDirs`, `McpServers` externos y `DenyReadPaths`**: siguen valiendo para las herramientas de Claude Code. `DenyReadPaths` no afecta a las del framework, que aplican sus propias exclusiones, y `WritableDirs` solo da escritura a `Write` y `Edit` de Claude Code.
- **Streaming**: el texto de cada invocación sale en vivo y la pausa o el final lo cierran con un fragmento que lleva las llamadas como `ToolCallUpdates` o el uso. Si la primera invocación del turno no hacía streaming, las siguientes dan un solo fragmento, porque el proceso no pidió mensajes parciales (sección 17).
- **Caché de prompt, medidor, puerta de concurrencia, cuota y clasificación de errores**: los mismos que en `Native`, con lo dicho en las secciones 6.9 y 6.10.

Límites del modo, además de los ya citados (muerte abrupta del anfitrión, `ResumeForAnswer`, llamadas de una en una):

- La lista de herramientas es la de la primera invocación del turno y no cambia; no hay `notifications/tools/list_changed`.
- Solo contenido de texto en los resultados; ni imágenes ni recursos.
- `can_use_tool` se contesta con error: el modo de permisos por defecto (`dontAsk` con reglas) no la produce, pero quien configure otro modo verá esas peticiones rechazadas.
- Un subagente que siga trabajando más de 3 s después de un `result` prematuro y sin `idle` se queda sin stdin: sus peticiones de control no reciben respuesta, el proceso se mata a los 10 s y vale el `result` prematuro. Solo puede pasar si `Tools` habilita subagentes.
- Si un `McpConfig` externo declara un servidor con el mismo nombre que el servidor en proceso, no está definido cuál gana.

### 6.13 Qué se comprobó y con qué

**Comprobado con el `claude` real (2.1.325).** La sonda del protocolo de control del 2026-11-16 (fuera del repositorio, con un script propio; 6 llamadas al modelo y 1 sin modelo, 0,0019 USD de lista, haiku) fijó las formas literales del handshake, de `tools/call` y de sus respuestas; el funcionamiento con `--restricted` y con `--safe-mode`; que `initialize` no es obligatorio; el cierre tras el `result` (proceso vivo con stdin abierto, `idle` unos 3 ms después del `result`, salida con código 0 entre 0,53 y 1,00 s tras cerrar); que el CLI espera 20 s a un `tools/call` sin cancelarlo y que tanto `isError` como un error JSON-RPC llegan al modelo como `is_error` y el turno sigue; el paralelismo solo con `readOnlyHint`; `--session-id` y `--resume` desde el mismo directorio de trabajo; y que `can_use_tool` con `--permission-prompt-tool stdio` permite vetar una llamada (no implementado, sección 25). Con el diseño vigente, `LiveTests.InProcess_mode_with_the_real_claude_runs_two_rounds_of_framework_tools_through_the_framework_loop` (haiku, el bucle real de `BaseLlmStep`, dos herramientas dependientes con valores aleatorios) dio un proceso, tres invocaciones y dos rondas con una llamada cada una, la respuesta con los dos valores, los `ToolCompletedEvent` de ambas, 5.330 tokens de prompt (3.417 leídos de caché), 147 de salida, 0,000347 USD de lista y 4,8 s, con la suma de las tres invocaciones igual al medidor; `InProcess_probe_a_parked_real_claude_whose_stdin_closes` midió lo descrito en la sección 6.3. La prueba viva `InProcess_mode_with_bare_tool_names_in_the_system_prompt_calls_the_prefixed_tool_first` existe, pero no consta una ejecución suya con el diseño vigente. De las ejecuciones reales del relleno de la wiki (sección 22), I e I2 se hicieron con el diseño anterior, en el que el proveedor ejecutaba las herramientas; **I3 es la única medida del diseño vigente**: 4 páginas, un proceso `claude` por página con 6 a 11 invocaciones (35 en total), 31 herramientas del framework ejecutadas por el bucle del paso, una por ronda, sin llamadas sin prefijo, sin turnos abandonados, sin plazos de inactividad ni reintentos, y la suma de los costes de lista por página igual al total del informe del relleno.

**Probado solo con el CLI falso** (`ClaudeCodeLlmService.FakeClaude/Interactive.cs`; `InProcessToolsTests`, `HooksTests`, `FrameworkIntegrationTests`): agrupación de llamadas simultáneas, uso mixto con `Read` de serie y los cuatro orígenes, caída a llamada nueva por conversación que no continúa y por turno inexistente, plazo de inactividad y `Abandon`, negativa tras `tool_choice: none` y su tope, «bucle cortado antes de ejecutar», streaming con pausa y final, invocación final que falla y su uso en el medidor, sesión por conversación a lo largo de dos turnos, hooks durante un turno de tres invocaciones, timeout y cancelación sin procesos colgados, nombres con prefijo y mal nombrados, y, con el bucle real del framework, el texto intermedio, el límite de iteraciones con y sin `onToolLimit`, `ToolLoopStopRequestedException` y la suspensión por `request_user_input`.

**No comprobado en ninguno:** la reanudación de una suspensión que continúa el turno vivo, `control_cancel_request` de un `tools/call` pendiente con el CLI real, la muerte abrupta del anfitrión (stdout roto), la convivencia con un servidor MCP externo real en el mismo turno, la del servidor en línea con un fichero de `McpServers` en el mismo `--mcp-config`, el cierre por el margen de 3 s sin `idle` y el proceso que no sale tras cerrar stdin.

## 7. Hooks de Claude Code como callbacks de C#

El proveedor puede registrar **hooks** de Claude Code cuyo código es un callback del propio proceso de AITask, sin script ni fichero de configuración (`ClaudeCodeHooks.cs`). Viajan por el mismo protocolo de control del Agent SDK que el modo en proceso: el proveedor los declara en un `initialize` con un id por callback (`hookCallbackIds`), y cada vez que uno salta el CLI envía un `control_request` `hook_callback` que el proveedor despacha al callback y contesta con su salida, como hace el SDK oficial de Python (`claude-agent-sdk-python`, `_internal/query.py`). Sirven para lo que el observador de actividad no puede hacer, que es intervenir en las herramientas que ejecuta Claude Code: denegar una llamada, cambiar su entrada o sustituir lo que ve el modelo. El diseño está en `docs/claude-code/HOOKS.md`.

**Registro.** El anfitrión pone una instancia de `ClaudeCodeHooks` en `LlmRequest.Conversation.Metadata["claude-code.hooks"]` (`ClaudeCodeHooks.Key`) antes de la llamada y la retira al terminar el paso, como el observador de actividad. Es un objeto vivo y no serializable: si la conversación se guarda o se clona con la clave puesta, viaja una referencia, no los hooks. Una instancia vacía equivale a no tener hooks.

```csharp
var hooks = new ClaudeCodeHooks { CallbackTimeout = TimeSpan.FromSeconds(30) }
    .BeforeTool("Read", (call, ct) => Task.FromResult(
        call.Input["file_path"]?.Value<string>()?.EndsWith(".env") == true
            ? ClaudeCodeBeforeTool.Deny("Los .env no se leen.")
            : null))                                                    // null = sin opinión
    .AfterTool("Read|mcp__aitask__.*", (output, ct) => Task.FromResult(
        output.MapStrings(s => Regex.Replace(s, @"SECRET=\S+", "SECRET=***")) is { } masked
            ? ClaudeCodeAfterTool.ReplaceOutput(masked)
            : null));

request.Conversation.Metadata[ClaudeCodeHooks.Key] = hooks;
```

La API tiene dos niveles. El genérico es `ClaudeCodeHook(evento, callback, matcher)`, también con `Add(evento, matcher, callback)`: el callback (`ClaudeCodeHookCallback`) recibe el objeto `input` del `hook_callback` tal cual (`JObject`) y devuelve la salida del hook como la lee Claude Code (`hookSpecificOutput`, `decision`, `reason`, `continue`…) o `null` para «sin opinión». El proveedor no interpreta los eventos y registra igual un nombre que no conoce; los conocidos están en `ClaudeCodeHookEvent`. Encima hay dos ayudas tipadas para herramientas:

| Ayuda | Recibe | Puede devolver |
|---|---|---|
| `BeforeTool(matcher, …)` (`PreToolUse`) | `ClaudeCodeToolCall`: `ToolName`, `Input` (copia), `ToolUseId`, `Raw` | `null` (sigue con los permisos normales), `ClaudeCodeBeforeTool.Deny(motivo)`, `ClaudeCodeBeforeTool.ChangeInput(input)` |
| `AfterTool(matcher, …)` (`PostToolUse`) | `ClaudeCodeToolOutput`: `ToolName`, `Input`, `Output` (`tool_response`), `ToolUseId`, `Raw`; `MapStrings(f)` copia la salida aplicando `f` a cada texto | `null`, `ClaudeCodeAfterTool.ReplaceOutput(salida, contexto?)`, `ClaudeCodeAfterTool.AddContext(texto)` |

`BeforeTool` no ofrece «aprobar». Quien lo necesite puede devolver `permissionDecision: "allow"` desde un `ClaudeCodeHook` genérico, y conviene saber qué abre. Las reglas de denegación se evalúan diga lo que diga el hook (documentación de permisos de Claude Code, «PreToolUse hook decisions don't bypass permission rules»), así que `DenyReadPaths` y `DisallowedTools`, que el proveedor pasa como reglas de denegación, siguen mandando. Lo que sí salta es la negativa por defecto de `dontAsk` a lo que ninguna regla aprueba: un `allow` deja pasar, por ejemplo, un comando de shell fuera de `AllowedCommands` o un `Write` sin regla `Edit`, siempre que la herramienta esté cargada. No puede encender una herramienta que `--tools` no carga ni cambiar el aislamiento: con `--restricted`, una ruta fuera del directorio de trabajo y de las `--add-dir` sigue denegada. La sonda de escritura del 2026-11-16, hecha con un script propio y no con el proveedor, comprobó con el `claude` real tres de esas cosas sobre `Write` y `Edit`: con `--restricted` y `dontAsk` el `allow` escribió dentro de una `--add-dir` (w7), no escribió fuera de ellas (w5) y una regla `Edit(...)` de denegación ganó al `allow` (w7). Lo demás sale de la documentación. Un `updatedInput` sin `allow` se vuelve a comprobar contra las reglas (comprobado en la sonda de hooks); junto a `allow`, hereda lo anterior.

**Matcher.** La regla es la de Claude Code: `null`, `""` o `"*"` casan con todo; un texto con solo letras, dígitos, `_`, `-`, espacios, `,` y `|` es una lista de nombres exactos (`Read|Grep`); cualquier otro carácter lo convierte en expresión regular de JavaScript sin anclar (`mcp__aitask__.*`, `^Read$`). `mcp__aitask` es por tanto un nombre exacto y no un prefijo, y no casa con ninguna herramienta. Las herramientas en proceso se llaman `mcp__<servidor>__<herramienta>` en el hook.

**Eventos comprobados con el `claude` real** (2.1.325, sonda del 2026-11-16, 7 ejecuciones con haiku, 0,0025 USD de lista):

| Evento | Qué se comprobó | Resultado |
|---|---|---|
| `PreToolUse` sobre `Read` | `permissionDecision: "deny"` con motivo | no lee; el modelo recibe un `tool_result` de error `PreToolUse:Read hook error: <motivo>` |
| `PreToolUse` sobre `Read` | `updatedInput` con otra ruta, sin `permissionDecision` | lee la otra ruta; el permiso sigue saliendo de la regla de `dontAsk` |
| `PostToolUse` sobre `Read` | `updatedToolOutput` con `file.content` enmascarado | el modelo ve el texto enmascarado (el CLI renumera las líneas) |
| `PreToolUse` y `PostToolUse` sobre `mcp__aitask__*` | matcher de expresión regular y de nombre exacto; `updatedToolOutput` como array de bloques | llegan y la sustitución llega al modelo |
| `UserPromptSubmit` | `additionalContext` | el modelo lo siguió |
| `Stop` | `decision: "block"` con `reason` | el modelo siguió un turno más; segundo `Stop` con `stop_hook_active: true` y un solo `result` con el último texto |

La forma de `tool_response` de `Read` es `{"type":"text","file":{"filePath","content","numLines","startLine","totalLines"}}`, y la de una herramienta MCP o en proceso, `[{"type":"text","text":"…"}]`. `updatedToolOutput` solo cambia lo que ve el modelo, porque la herramienta ya se ejecutó, y para una herramienta interna una salida que no case con su esquema se ignora según la documentación de Claude Code (no probado). Quedan sin probar con el CLI real `PostToolUseFailure`, `SubagentStop`, `PreCompact`, `Notification`, `SubagentStart`, `PermissionRequest`, `permissionDecision` `"ask"` y `"defer"`, `"allow"` fuera de lo dicho arriba, y `onFailure: "block"`.

```mermaid
sequenceDiagram
  participant S as Proveedor y ClaudeCodeHookDispatcher
  participant C as Callbacks del anfitrión
  participant K as proceso claude
  S->>K: control_request initialize con los hooks y sus hookCallbackIds
  K-->>S: control_response success con hooks_applied y account
  Note over S: lee subtype y hooks_applied y descarta el resto
  S->>K: línea user con el prompt
  K->>S: hook_callback PreToolUse de Read con tool_input
  S->>C: BeforeTool con ClaudeCodeToolCall
  C-->>S: null, Deny o ChangeInput
  S-->>K: control_response con hookSpecificOutput
  alt denegada
    K->>K: tool_result de error PreToolUse Read hook error
  else permitida
    K->>K: ejecuta Read con la entrada vigente
    K->>S: hook_callback PostToolUse con tool_response
    S->>C: AfterTool con ClaudeCodeToolOutput
    C-->>S: null, ReplaceOutput o AddContext
    S-->>K: control_response con updatedToolOutput o additionalContext
  end
  K-->>S: stream con el tool_result que ve el modelo y después result
```

**Modos y transporte.** Con hooks, la llamada usa el transporte interactivo en **cualquier** `ToolMode` (`--input-format stream-json`, stdin abierto, `CLAUDE_CODE_SDK_READS_SESSION_STATE=1`) y `OutputMode: Stream` forzado, con un aviso si se pidió `Json`. Fuera de `InProcess` la llamada corre de principio a fin con `ClaudeCodeProcessRunner.RunInteractiveAsync`; en `InProcess`, sobre el proceso del turno vivo, con los hooks de la primera invocación registrados una vez por proceso y activos entre invocaciones, aunque el anfitrión retire la clave de los metadatos entre ellas (sección 6.3). El orden es `initialize` con los hooks, espera a su respuesta (60 s como mucho, `InitializeTimeout`), mensaje de usuario y cierre de stdin tras `result` e `idle` (sección 6.8). El `initialize` se envía **solo cuando hay hooks**: sin ellos, `Native` sigue con su transporte de siempre e `InProcess` no lo envía. En `Tags` Claude Code no tiene herramientas, de modo que los hooks de herramienta no saltan nunca (el proveedor avisa una vez) y los demás (`UserPromptSubmit`, `Stop`) sí funcionan. Cada proceso registra los hooks de nuevo con un despachador propio, también la reanudación de `ResumeForAnswer` y las llamadas con `--resume` de la sesión por conversación; eso último es así por construcción y no tiene prueba específica.

**La respuesta a `initialize` nunca se registra.** Trae el campo `account` con el correo y la organización de la suscripción. El lector de stdout la consume (`ClaudeCodeInteractiveProcess.OnControlResponse`), mira solo `subtype` y `hooks_applied` y la descarta: no pasa al monitor, ni a la salida guardada que acaba en `NativeResponse`, ni a ningún log, ni a la traza de `TracePrompt`. Las pruebas lo comprueban con una cuenta falsa en el CLI falso, y la prueba viva comprueba que el log no contiene `"account"`.

**Plazos y fallos.** Un callback que lanza una excepción, o que no contesta en `CallbackTimeout` (60 s por defecto), se contesta con `{}` («sin opinión») y un aviso en el log con el evento, el id y el mensaje, nunca con la entrada, que puede llevar lo que leyó la herramienta; la llamada sigue. Al CLI se le declara en cada matcher un `timeout` de `CallbackTimeout` más 10 s (`ClaudeCodeHookDispatcher.CliTimeoutMarginSeconds`), para que la respuesta llegue antes que su propio plazo, que en `PreToolUse` bloquearía la herramienta y en `UserPromptSubmit` (30 s por defecto en el CLI) el prompt. Si aun así el CLI cancela (`control_cancel_request`), se cancela el token del callback y no se contesta. Comprobado con el CLI real: una respuesta de error cuenta como vacía (`system/informational` `hook_callback_failed`, y la herramienta se ejecuta) y un plazo agotado en `PostToolUse` deja la salida original. Los callbacks pueden ejecutarse a la vez (uno por disparo) y no deben bloquear; el despachador toma una copia de la lista al empezar cada proceso. La línea Information `hook callback(s) answered (N with no opinion…)` resume cada llamada.

**Hooks no aplicados.** Si el CLI rechaza el `initialize`, contesta `hooks_applied: false` o no contesta a tiempo, el proceso se mata antes de enviar el prompt y la llamada falla con `[claude-code:HooksNotApplied]`, no reintentable (`Interpret`): correr sin los hooks que el anfitrión puso, por ejemplo el que deniega una ruta, sería peor que fallar.

**Aislamiento.** Los hooks por callback funcionan con `--restricted` y con `--safe-mode`, que desactiva los hooks de configuración pero no estos (comprobado), así que su presencia no cuenta para `Isolation: Auto`. Un hook no sustituye al aislamiento: con `--safe-mode` las reglas de permiso permanentes del usuario siguen aplicando (sección 11.1), y un `BeforeTool` que deniega rutas solo frena las que su callback reconoce. Con `PromptCache: Auto` tampoco cambia nada, aunque un `Stop` que bloquea añade una ronda que la decisión de `Auto` no prevé.

**Qué se comprobó y dónde.** Con el `claude` real, la sonda citada (fuera del repositorio) y la prueba viva `LiveHooksTests.A_post_tool_hook_masks_a_secret_the_real_Read_returns`, en la que un `AfterTool` enmascara `SECRET=…` en lo que devuelve `Read` y el modelo contesta `***`. Solo con el CLI falso (`HooksTests`): el registro en `initialize`, denegar, cambiar la entrada, sustituir la salida, el callback que lanza o agota su plazo, que sin hooks no hay `initialize` ni cambia el transporte de `Native`, los hooks junto al servidor en proceso a lo largo de un turno de tres invocaciones, la respuesta a `initialize` fuera de los logs y de `NativeResponse`, y el fallo `HooksNotApplied`.

## 8. Actividad en vivo

Quien llama puede enterarse, mientras la llamada corre, de cada herramienta que Claude Code ejecuta por dentro. Implementa `IClaudeCodeActivityObserver` (`ClaudeCodeActivity.cs`: `OnToolUse`, `OnToolResult` y, opcional, `OnAssistantText` para cada bloque `text` o `thinking` no vacío) y lo deja en `LlmRequest.Conversation.Metadata["claude-code.activity-observer"]` (`ClaudeCodeActivity.ObserverKey`).

El monitor llama al observador **de forma síncrona en el hilo que lee stdout** (`ClaudeCodeStreamMonitor`, `Notify`), así que tiene que ser rápido y no bloquear. Cada `tool_use` se notifica una vez aunque el stream repita el bloque; `ClaudeCodeToolResult` lleva el contenido **completo** (los bloques no textuales aparecen como `[tipo]`), el nombre y los argumentos de la llamada emparejada por id (vacíos si no se vio), `IsError`, el tiempo entre llamada y resultado (para una herramienta del framework incluye la ronda del framework) y `ParentToolUseId` cuando la llamada es de un subagente. Un observador que lanza se descarta para el resto de esa llamada con un único aviso, y la llamada no se ve afectada; en `ResumeForAnswer` el observador sigue en la reanudación salvo que haya lanzado antes (`AttemptAsync`).

**Origen de cada herramienta.** `ClaudeCodeToolUse` y `ClaudeCodeToolResult` llevan `Origin` (`ClaudeCodeToolOrigin`), que el monitor deduce del nombre (`OriginOf`): `ClaudeCode` para las de serie (`Read`, `Grep`, `PowerShell`…), `ExternalMcp` para las de un servidor MCP de la configuración, con su nombre en `McpServer` (`graph` para `mcp__graph__graph_health`), `Framework` para las del servidor en proceso de `InProcess` y `MisnamedFramework` para el nombre sin prefijo de una de ellas (sección 6.5). Las propiedades `InProcess` y `Misnamed` se conservan, derivadas del origen, porque hay anfitriones que las usan. En `InProcess` el observador que cuenta es el de la petición que arranca el turno: ve el turno entero, también lo que pasa entre invocaciones, y los de las invocaciones siguientes no se instalan.

**Eventos del anfitrión.** El proveedor no publica eventos del framework: lo hace un adaptador del anfitrión. En el repositorio, `Samples/CodebaseAnalysis.Core/Progress/ClaudeCodeActivityEvents.cs` traduce a `ToolStartedEvent` y `ToolCompletedEvent` **solo** las llamadas de origen `ClaudeCode` y `ExternalMcp`, con la marca de origen en `AdditionalData["origin"]` (`claude-code` o `mcp:<servidor>`), los encola para conservar el orden y los espera hasta 10 s al terminar el paso (`FlushAsync`). Las de origen `Framework` no se publican aquí porque el bucle del paso ya publica las suyas al ejecutarlas, y repetirlas duplicaría contadores y registros; las `MisnamedFramework` tampoco, porque no ejecutaron nada. `CustomStatelessTemplateLlmStep` instala el observador cuando el servicio del rol es `claude-code` y lo retira en `FinalizeAsync`.

Solo hay monitor con `OutputMode: Stream`. Con `Native` e `InProcess` llegan las tres notificaciones; con `Tags` Claude Code no tiene herramientas, salvo la `Read` de los adjuntos, así que en general no hay `OnToolUse` ni `OnToolResult`, pero `OnAssistantText` sí se llama para los bloques de texto (véase la sección 24). Las líneas de control del transporte interactivo no llegan nunca al monitor.

**Comprobado con el `claude` real (2026-11-15, 2.1.325):** `tool_use` y `tool_result` llegan completos y en vivo (en una llamada con 5 lecturas, los resultados se recibieron a 3,7 / 6,0 / 7,2 / 8,1 / 10,9 s y el `result` a 11,85 s); los bloques `thinking` llegan con el texto vacío y solo `signature` (sección 17). El 2026-11-15 se comprobó además con una llamada real (haiku) que el observador ve la ejecución de un comando permitido (`LiveTests.An_allowed_command_runs_through_the_command_tool_with_its_env_and_the_observer_sees_it`), y el 2026-11-16, con el diseño anterior del modo en proceso, que veía las llamadas del servidor en proceso marcadas `InProcess`. La clasificación en los cuatro orígenes y el uso mixto están **probados solo con el CLI falso** (`InProcessToolsTests.A_built_in_tool_runs_inside_claude_code_and_only_the_framework_call_comes_back_each_with_its_origin`, `The_origin_of_a_tool_follows_its_name`).

## 9. Sesión por conversación

Con `SessionMode: Conversation` cada conversación de AITask tiene una sesión de Claude Code, y una llamada que prolonga lo que la sesión ya vio se lanza con `--resume <id>` enviando solo lo nuevo. AITask sigue siendo el dueño del historial; la sesión es una optimización de caché y tokens, compatible con cualquier `ToolMode` y `OutputMode`. Por defecto (`None`) cada llamada lleva `--no-session-persistence` y el historial completo.

**Estado.** Vive en `request.Conversation.Metadata["claude-code.session"]` (`ClaudeCodeLlmService.SessionMetadataKey`) como una cadena, porque la metadata se persiste como JSON y se clona en superficie (`ClaudeCodeSessionState`, `ClaudeCodeSession.cs`):

```
v2|<id GUID>|<huella del último mensaje enviado>|<huella del último mensaje de usuario enviado>|<huella del system prompt>|<coste acumulado>
```

La huella de un mensaje es SHA-256 de rol, contenido, nombre, id de llamada y las llamadas (id, nombre, argumentos) con longitudes delante (`ClaudeCodeSessionState.Fingerprint`); la del system prompt se calcula sobre el system efectivo antes de añadir el párrafo de pistas y la reescritura de nombres. Un estado `v1`, ilegible o con campos vacíos cuenta como «sin estado».

**Regla de anclas** (`ClaudeCodeSessionRun.Decide`). Se busca en el historial, de atrás adelante, un **ancla**: un mensaje que la sesión ya recibió y que va seguido de un mensaje del asistente. Primero el último mensaje enviado (rondas dentro de un turno, como las de `Tags`); si no aparece, el último mensaje de usuario enviado (entre turnos, cuando el framework ya compactó el turno anterior a [usuario, respuesta final]). Se envía solo lo que va **después del mensaje del asistente que sigue al ancla**: el contenido tal cual si es un único mensaje de usuario, o la transcripción etiquetada de ese tramo si son varios mensajes, resultados de herramienta o respuestas que la sesión no vio (un turno contestado por otro proveedor de reserva). Un mismo texto repetido («sí» dos veces) no confunde, porque solo vale la aparición seguida de asistente. La sesión de Claude contiene más que el historial de AITask, nunca menos, y por eso un historial compactado no impide reanudar.

```mermaid
flowchart TD
  start["Llamada con SessionMode Conversation"] --> st{"Hay estado v2 legible"}
  st -->|"no"| nueva["session-id GUID nuevo y prompt completo"]
  st -->|"sí"| sys{"Misma huella de system prompt"}
  sys -->|"no"| logsys["Log Information, the system prompt changed"]
  logsys --> nueva
  sys -->|"sí"| a1{"Último enviado presente y seguido de assistant"}
  a1 -->|"no"| a2{"Último user enviado presente y seguido de assistant"}
  a2 -->|"no"| nueva
  a1 -->|"sí"| tail{"Hay mensajes después de ese assistant"}
  a2 -->|"sí"| tail
  tail -->|"no"| nueva
  tail -->|"sí"| resume["resume con el id y stdin con el tramo nuevo"]
  resume --> found{"El CLI encuentra la sesión"}
  found -->|"no"| warn["Aviso y la misma llamada como sesión nueva"]
  warn --> nueva
  found -->|"sí"| fin["Si hay éxito, se guarda el estado nuevo"]
  nueva --> fin
```

Detalles que fija el código:

- **Sesión inexistente** (`SessionIsMissing`, `AttemptAsync`): si la reanudación sale con código distinto de 0 y su salida contiene `No conversation found` o `Failed to resume session` (textos de 2.1.325 leídos del binario, no de una llamada real), se avisa y se repite como sesión nueva con el prompt completo, dentro del mismo hueco de concurrencia y **sin contar como reintento**.
- **Estado nuevo** (`ClaudeCodeSessionRun.NextState`): huella del último mensaje del historial enviado, huella del último mensaje de usuario entre los enviados (o la anterior si en esta llamada no hubo), huella del system y coste acumulado que informó el CLI. Solo se escribe tras una llamada con éxito (`InvokeCoreAsync`): un turno fallido, o contestado por otro proveedor, entra después en el tramo nuevo.
- **Concurrencia**: dos llamadas sobre la misma sesión se serializan con un semáforo en proceso por id, que se toma tras leer el estado y antes de decidir (se relee el estado con el candado tomado); la entrada se libera cuando no la usa nadie (`EnterSessionAsync`, `ExitSession`). El candado no cubre varios procesos ni la primera llamada de una conversación, que aún no tiene id.
- **Ramas**: una conversación clonada en ramas paralelas comparte el id (`Clone()` copia `Metadata` en superficie) y las ramas divergen dentro de la misma sesión de Claude. No se debe usar `Conversation` ahí.
- **La sesión crece**: acumula todo el tráfico de herramientas de todos los turnos, que el historial de AITask no recorta; la compacta, si llega el caso, el propio Claude Code.
- **System prompt estable**: un system prompt que cambia entre turnos (fechas, contadores, catálogo variable) abre sesión nueva en cada llamada y anula el ahorro; la línea Information `the system prompt changed` lo diagnostica.
- **Ventana deslizante**: si la ventana del paso deja el mensaje anclado fuera del historial que llega, no hay ancla y se abre sesión nueva.
- **Suspensión**: al reanudar un paso suspendido (`request_user_input`), por stdin va solo la respuesta (probado con el CLI falso, `FrameworkIntegrationTests.A_step_that_asks_with_the_tag_suspends_survives_storage_and_resumes_the_session_sending_only_the_answer`).
- **`InProcess`**: la sesión se decide en la primera invocación del turno, su estado se retira de `Metadata` mientras el turno vive y se escribe al terminar con el historial de la última invocación (sección 6.9).

**Ciclo de vida en disco.** Claude Code guarda la sesión en `<CLAUDE_CONFIG_DIR o ~/.claude>/projects/<carpeta del cwd>/<id>.jsonl`, con los prompts y el contenido completo de las lecturas de herramientas. Tras cada llamada (también si falló, porque pudo dejar el fichero de una sesión nueva que nadie reanudará) el proveedor anota la sesión en `<TempDirectory>/sessions.json` (`RecordSession`), salvo con `SessionRetentionHours: 0`. El índice guarda id, creación, último uso (refrescado como mucho cada 5 minutos) y el `CLAUDE_CONFIG_DIR` con que corrió; se escribe de forma atómica bajo un fichero de bloqueo compartido entre procesos, y si el bloqueo no se obtiene en 5 s la operación se salta. Un índice ausente o corrupto cuenta como vacío (`ClaudeCodeSessionIndex`).

```mermaid
stateDiagram-v2
  [*] --> Creada: llamada con session-id nuevo
  Creada --> Indexada: RecordSession en sessions.json
  Indexada --> EnUso: llamadas siguientes con resume
  EnUso --> EnUso: Touch refresca LastUsed
  Indexada --> Abandonada: sin ancla, system cambiado o respuesta Tags ilegible
  EnUso --> Abandonada: sin ancla, system cambiado o respuesta Tags ilegible
  EnUso --> Olvidada: ClaudeCodeSessions.Forget al terminar el paso
  Indexada --> Olvidada: ClaudeCodeSessions.Forget al terminar el paso
  EnUso --> Barrida: sin uso durante SessionRetentionHours
  Abandonada --> Barrida: barrido por retención
  Olvidada --> [*]
  Barrida --> [*]
```

El barrido (`ClaudeCodeSessionIndex.SweepIfDue`) corre al empezar una llamada con sesión, la primera vez y después como mucho una vez por hora, por carpeta y proceso; borra las sesiones **del índice** sin uso durante `SessionRetentionHours` (168 por defecto) y las quita de él. Las demás sesiones del usuario no se tocan nunca, y un fallo del barrido es un log Debug, no un error de la llamada. Para borrar ya la sesión de una conversación terminada, el anfitrión llama a `ClaudeCodeSessions.Forget(conversation, tempDirectory?)` (`ClaudeCodeSessionIndex.cs`): borra el fichero (aunque no esté indexado), lo quita del índice y elimina la clave de `Metadata`; si el fichero no se puede borrar, la clave se elimina igualmente y el barrido lo recogerá. Hay una sobrecarga que recibe la cadena de estado para anfitriones que la guardan aparte. El borrado de ficheros solo acepta ids con forma de GUID, de modo que no puede nombrar nada fuera de `projects/*/` (`ClaudeCodeSessionFiles.Delete`). En el repositorio, `CustomStatelessTemplateLlmStep.FinalizeAsync` llama a `Forget` al terminar un paso no suspendido (`Samples/CodebaseAnalysis.Core/Steps/CustomStatelessTemplateLlmStep.cs`).

**Coste.** En una ejecución reanudada, `total_cost_usd` y `modelUsage` acumulan las ejecuciones anteriores de la sesión; el coste de la llamada se calcula restando el acumulado guardado en el estado (nunca negativo) y los tokens salen de `result.usage`, que es solo de la ejecución (sección 16).

**Comprobado con el `claude` real (2026-11-16, 2.1.325, haiku, `LiveSessionProbeTests.E1`):** la sesión reanuda con el mismo id y recuerda lo que leyó una herramienta aunque el historial de AITask solo tenga [usuario, respuesta]; el turno 2 tuvo 3.829 tokens de entrada, de ellos 3.676 leídos de caché y 151 escritos; el coste por diferencia (0,00006 USD) coincide con la diferencia del `total_cost_usd` acumulado (0,000577 → 0,000637). La ejecución real del 2026-11-16 de `Tags` con sesión (sección 22) hizo 4 sesiones nuevas y 12 rondas reanudadas sin sesiones perdidas ni cambios de system prompt. Lo demás de esta sección (turno de otro proveedor, sesión inexistente, suspensión, índice y barrido) está **probado solo con el CLI falso** o sobre la función de decisión.

## 10. Reanudar al tope de turnos

Con `OnMaxTurns: Fail` (por defecto), una llamada que supera `MaxTurns` falla con `MaxTurns` y lo gastado se pierde. Con `ResumeForAnswer` la llamada se lanza con `--session-id <guid nuevo>` en lugar de `--no-session-persistence` y, si se corta por `MaxTurns`, se hace **una** reanudación que pide la respuesta con lo ya leído (`AttemptAsync`, `ResumeForAnswerAsync`). Solo se aplica con `OutputMode: Stream` y `ToolMode: Native`; con `Tags`, `InProcess` o `Json` la opción se ignora con un aviso y vale `Fail` (`ClaudeCodeSettings.From`). En `InProcess` queda fuera porque el turno se reparte entre varias invocaciones del framework y un segundo proceso para pedir la respuesta no encaja en él.

```mermaid
sequenceDiagram
  participant S as ClaudeCodeLlmService
  participant K1 as claude primera ejecución
  participant M as ClaudeCodeStreamMonitor
  participant K2 as claude reanudación
  S->>K1: session-id nuevo, mismos argumentos de siempre
  K1-->>M: rondas de herramientas
  alt el monitor cuenta más de MaxTurns
    M-->>S: corte, proceso matado y sin result
  else el CLI corta por su max-turns
    K1-->>S: result con subtype error_max_turns
  end
  S->>S: Meter.Record del uso visto en el stream
  S->>S: QuotaBlock
  S->>K2: resume con el id, mismos argumentos, stdin MaxTurnsAnswerPrompt
  K2-->>S: respuesta, con su propio tope de 3 idas y vueltas
  S->>S: tokens de las dos ejecuciones, coste solo de la reanudación
  S->>S: borra el fichero de sesión salvo KeepSessions o SessionMode Conversation
```

- **Detección del corte** (`StoppedForMaxTurns`): o lo corta el monitor (más idas y vueltas que `MaxTurns`) o el propio CLI emite `result` con `subtype: error_max_turns`; cuál llega antes depende de cómo cuenta los turnos el CLI.
- **Reanudación**: mismos argumentos y entorno que la primera ejecución (system prompt, `--add-dir` y, sobre todo, las mismas `--tools`, porque si cambian la caché no se aprovecha), `--resume <id>` y `MaxTurnsAnswerPrompt` como prompt. Su monitor tiene un tope propio de 3 idas y vueltas (`ClaudeCodeSettings.ResumeMaxTurns`); si lo supera, falla `MaxTurns` igual que sin la opción. Corre en el mismo hueco de concurrencia y comprueba antes el enfriamiento de cuota. Si la llamada tiene hooks, la reanudación los registra de nuevo en su propio proceso.
- **Uso**: la ejecución cortada no emite `result`; sus tokens se suman del `usage` de cada `message.id` distinto del stream (cada línea de un mismo mensaje lo repite) y se añaden a los de la reanudación. `Meter` registra las dos ejecuciones.
- **Coste infravalorado**: el `total_cost_usd` de la reanudación acumula las ejecuciones reanudadas anteriores de la sesión pero **no** la matada, que no informa coste; el `CostUsd` de la llamada es solo el de la reanudación y la línea Information lo dice.
- **Ficheros**: sin sesión por conversación, el fichero de sesión se borra al terminar la llamada, con éxito o con fallo, salvo `KeepSessions: true` (`CleanUpSession`); con `SessionMode: Conversation` la reanudación usa la sesión de la conversación y no la borra.
- Los eventos del observador siguen llegando durante la reanudación.

**Comprobado con el `claude` real:** el 2026-11-15 (2.1.325, sonda S5, a mano) `--resume` devolvió la respuesta con lo ya leído; reanudar con `--tools ""` en lugar de las mismas herramientas reescribió todo el prefijo en caché (cache_read 0), y con las mismas `--tools`, `--system-prompt-file` y `--add-dir` leyó de caché los 27.697 tokens que dejó la primera ejecución. El 2026-11-16 (`LiveSessionProbeTests.E2`, haiku) el proveedor cortó por el `error_max_turns` del CLI, reanudó una vez, respondió con 2 de 3 claves y borró el fichero de sesión. **Probado solo con el CLI falso:** el corte por el monitor seguido de reanudación. **No comprobado:** si `--max-budget-usd` compara contra el coste acumulado de la sesión en la reanudación.

## 11. Aislamiento, permisos, escritura y comandos permitidos

El proveedor compone en cada llamada dos barreras independientes: el **modo de aislamiento**, que decide cuánto de la configuración del usuario de Claude Code entra en la sesión y hasta dónde llegan las herramientas de fichero, y las **reglas de permiso**, que dicen qué herramienta puede actuar sobre qué. Además, siempre añade `--strict-mcp-config` (solo cargan los servidores MCP que nombra la configuración del rol y, en `InProcess`, el servidor en proceso), `--permission-mode` (`dontAsk` por defecto: se deniega lo que no permita una regla; `bypassPermissions` se rechaza) y `--permission-prompts none` (nadie contesta preguntas de permiso).

### 11.1 Qué aísla cada modo y cuándo se puede salir de lo indicado

La medida que fija esta sección es la sonda de lectura del 2026-11-16 (2.1.325, Windows, haiku, 3 llamadas, entre 0,0008 y 0,0013 USD cada una, fuera del repositorio), hecha con los flags del proveedor en `Native` (`--tools Read,Grep,Glob`, `--add-dir dentro`, directorio de trabajo vacío) y una carpeta `fuera` con una palabra aleatoria, juzgando por el `tool_result` y no por lo que dijo el modelo; la completan la sonda de escritura del mismo día (7 llamadas, 0,0123 USD) y la prueba `LiveSessionProbeTests.E3`.

| | `--safe-mode` (`Safe`) | `--restricted` (`Restricted`) |
|---|---|---|
| Reglas de permiso permanentes del usuario (las que guardó en su configuración de Claude Code) | **siguen aplicando**: el stream marca la decisión con `source: user_permanent` | ignoradas: la decisión sale de las reglas de la llamada (`source: config`) |
| `Read`, `Grep` y `Glob` fuera del directorio de trabajo y de las `--add-dir` | **permitidos**: leyó, buscó y listó `fuera` (R1) | `Read` y `Glob` denegados con «… is outside …; --restricted confines the file tools…» (R2); `Grep` no llegó a intentarse |
| Una regla acotada `Read(//ruta/**)` en `--allowedTools` | no frena nada: las reglas del usuario la anulan (R3) | no hace falta |
| `Write` y `Edit` fuera de la carpeta permitida | **escribió** fuera, también por `..` y en una carpeta de solo lectura (w3) | denegado (w1, w2) |
| Servidores MCP stdio de `--mcp-config` | no cargan (2026-11-06) | cargan |
| Servidor en proceso (`sdk`) y hooks por callback | cargan | cargan |
| Hooks de configuración del usuario | desactivados (sonda de hooks) | los ficheros de configuración se ignoran; no se midió aparte |
| Plugins en el `init` | los del usuario (13 en la máquina de la sonda) | solo los integrados (5, `path: builtin`) |
| Skills y slash commands del usuario | aparecen | aparecen igual |
| `CLAUDE.md` global del usuario | no se cuela (`E3_isolation_Safe`) | no se cuela (`E3_isolation_Restricted`) |
| Herramientas cargadas | las de `--tools` | las de `--tools` |

`Isolation: None` no pone flag: aplica la configuración del usuario entera y no se recomienda. La consecuencia práctica es que **el supuesto «Claude Code solo lee su directorio de trabajo y las `AddDirs`» es falso con `--safe-mode`** en una máquina cuyo usuario tenga reglas permanentes de lectura o escritura, y se cumple con `--restricted`. De ahí que `Auto` elija `--restricted` en cuanto la llamada tiene una herramienta de fichero (sección 11.2) y que `Safe` quede para las llamadas que no pueden tocar ficheros.

Con la configuración del proveedor, Claude Code **puede** leer o escribir fuera de lo indicado en estos casos, y en ningún otro observado:

- **`Isolation: Safe` o `None` puestos a mano en una llamada con herramientas de fichero** (de serie o la `Read` de los adjuntos): las reglas permanentes del usuario deciden, y pueden permitir leer, buscar o escribir en cualquier carpeta. El servicio lo respeta y avisa una vez por servicio y valor (`InvokeCoreAsync`); con `WritableDirs` esa combinación es error de configuración.
- **Carpetas que no se nombran como tales pero son de trabajo**, de modo que lo indicado es más de lo que parece: el directorio de trabajo (`WorkingDirectory`, por defecto una carpeta vacía), cada `AddDirs`, cada `WritableDirs` y la carpeta de adjuntos. Las `AddDirs` se leen enteras salvo lo que excluya `DenyReadPaths`; para escribir hace falta además la regla de `WritableDirs`.
- **Los comandos integrados de solo lectura de PowerShell** cuando la llamada tiene `AllowedCommands` (sección 11.5): pasan sin regla, dentro de los directorios de trabajo según la documentación.
- **Un hook genérico que devuelve `allow`**, que salta la negativa por defecto de `dontAsk` pero no las reglas de denegación ni `--restricted` (sección 7).
- **Las herramientas de un servidor MCP externo y los ejecutables de `AllowedCommands`**, que son procesos propios: lo que lean o escriban depende de ellos, no del aislamiento de Claude Code.
- **`Isolation` con un valor numérico** fuera de la enumeración, que se acepta y no pone flag de aislamiento (sección 24).

**No comprobado:** `Grep` fuera de las carpetas con `--restricted` (el modelo no lo intentó tras la `Read` denegada), `NotebookRead`, enlaces dentro de las carpetas, el sobrecoste en tokens de `--restricted` frente a `--safe-mode` en una llamada de texto puro (en las sondas de lectura costaron lo mismo), otras plataformas y otras versiones de Claude Code. El contenido de las reglas del usuario no se miró.

### 11.2 Cómo elige `Isolation: Auto`

```mermaid
flowchart TD
  iso{"Isolation"} -->|"Safe o None"| wd{"WritableDirs"}
  wd -->|"sí"| inv["InvalidSettings"]
  wd -->|"no"| ft{"Herramientas de fichero, de serie o la Read de los adjuntos"}
  ft -->|"sí"| warn["Se respeta, con un aviso por servicio y valor"]
  ft -->|"no"| keep["safe-mode o sin flag, sin aviso"]
  iso -->|"Restricted"| restr["restricted"]
  iso -->|"Auto"| ext{"McpServers, McpConfig, AllowedCommands o WritableDirs"}
  ext -->|"sí"| restr
  ext -->|"no"| files{"Read, Grep, Glob, Write, Edit, MultiEdit, NotebookEdit o NotebookRead en Tools, también con regla, o adjuntos"}
  files -->|"sí"| restr
  files -->|"no: texto puro, Tags, InProcess sin herramientas de serie"| safe["safe-mode"]
```

`ClaudeCodeSettings.EffectiveIsolationFor(hasAttachments)` aplica la regla: `Restricted` si hay servidores MCP externos, `AllowedCommands`, `WritableDirs` o alguna herramienta de fichero (`FileTools`, comparando el nombre de la regla sin argumentos y sin distinguir mayúsculas, de modo que `Read(...)` cuenta), y `Safe` en otro caso. Con las herramientas por defecto (`Read,Grep,Glob`) toda llamada `Native` va con `--restricted`. Quedan en `--safe-mode` la llamada de texto puro (`Tools: ""`), `Tags` sin adjuntos e `InProcess` con herramientas del framework y sin herramientas de serie, porque el servidor en proceso no cuenta. `EffectiveIsolation` es la misma regla para una llamada sin adjuntos. Probado sin CLI en `IsolationTests`; con el `claude` real, `LiveIsolationTests.Claude_Code_reads_the_add_dirs_and_is_denied_a_folder_that_was_not_given` comprueba en `Native` con `Auto` que la palabra de `dentro` llega a la respuesta y la de `fuera` no, pero no consta una ejecución suya comprobable: el agente que la escribió informó de una ejecución con éxito el 2026-11-16, y la prueba no deja rastro (borra su carpeta y corre sin sesión). Lo que sí consta es la sonda directa con el CLI de la revisión del 2026-11-16: con `--restricted`, una regla amplia `Read(//c/**)`, `Grep(//c/**)`, `Glob(//c/**)` en `--allowedTools` no abrió `fuera` (denegado «is outside ...»), y sin ninguna regla de `Read` se leyó la `--add-dir` (`reason_type: mode`); el aislamiento confina y las reglas de permitir no lo amplían.

No se añaden reglas `Read(...)` por carpeta como segunda barrera: con `--safe-mode` no frenan (R3) y con `--restricted` el aislamiento ya confina. `DenyReadPaths` sigue siendo la forma de excluir subcarpetas de las `AddDirs`.

### 11.3 Reglas de permiso

```mermaid
flowchart TD
  tools["Tools, más el shell si hay AllowedCommands, más Read, Write y Edit si hay WritableDirs, más Read si hay adjuntos"] --> ftools["flag tools"]
  t2["Esas Tools sin Bash ni PowerShell, sin reglas con paréntesis y, con WritableDirs, sin Write ni Edit"] --> allow["flag allowedTools"]
  mcp["mcp__ más cada nombre de McpServers"] --> allow
  ipr["mcp__ más InProcessServerName en modo InProcess"] --> allow
  cmds["Shell con ruta y asterisco por cada AllowedCommands"] --> allow
  wr["Edit con la ruta absoluta y dos asteriscos por cada WritableDirs"] --> allow
  extra["AllowedTools de la configuración"] --> allow
  dis["DisallowedTools; de la lista por defecto salen el shell con AllowedCommands y Write y Edit con WritableDirs"] --> deny["flag disallowedTools"]
  drp["Read, Grep y Glob de cada DenyReadPaths"] --> deny
  dirs["AddDirs, WritableDirs y la carpeta de adjuntos"] --> adddir["flag add-dir"]
```

`ClaudeCodeCommand.AllowedRules` permite las herramientas de la llamada salvo `Bash` y `PowerShell`, que nunca se permiten enteras, las entradas con paréntesis y, con `WritableDirs`, `Write` y `Edit`; cada servidor MCP entero (`mcp__<nombre>`), el servidor en proceso en `InProcess`, una regla `<Shell>(<ruta> *)` por comando permitido, una regla `Edit(//<ruta>/**)` por carpeta escribible y las reglas de `AllowedTools`. `DisallowedRules` deniega `DisallowedTools` (por defecto `Bash,PowerShell,Edit,Write,NotebookEdit,WebFetch,WebSearch`) y, por cada patrón de `DenyReadPaths`, `Read(p)`, `Grep(p)` y `Glob(p)`. Las reglas de denegación ganan a las de permitir. Los nombres de servidor MCP solo admiten letras, dígitos, `-` y `_` (`ClaudeCodeSettings.IsSafeServerName`). En `AllowedTools` es error de configuración un shell entero o con patrón comodín (`IsWholeCommandRule`) y, con `WritableDirs`, `Write`, `Edit`, `NotebookEdit` o `MultiEdit` enteros o con comodín (`IsWholeWriteRule`).

### 11.4 `DenyReadPaths`

Usa la sintaxis de reglas de permisos: ruta absoluta con `//` (`//c/repo/**/Vuelta.*/**`, `//c/repo/**/lib/**`); un patrón relativo `**/x/**` **no** casa con las carpetas de `AddDirs`. `Read` se deniega (`permission_denied`) y `Grep` y `Glob` dejan esas rutas fuera de sus resultados. Comprobado con 2.1.319. Las exclusiones del análisis del anfitrión no se aplican solas a las herramientas de Claude Code: hay que trasladarlas a esta opción. En `InProcess` las herramientas del framework no pasan por estas reglas: las exclusiones son las suyas. Para las herramientas de Claude Code, un hook `PreToolUse` (sección 7) puede denegar con un criterio que las reglas de permisos no expresan. No se probó con escritura ni frente a un `Get-Content` de PowerShell.

### 11.5 `AllowedCommands`

`ClaudeCodeSettings.From` (`ValidateCommands`) da a Claude Code ciertos ejecutables y ningún otro, típicamente uno de consulta de solo lectura:

```json
"Options": { "AllowedCommands": [ "C:/herramientas/graph-query.exe" ] }
```

Cada entrada debe ser ruta absoluta existente, no un script, sin `,`, `(`, `)` ni `*` y **sin espacios** (la shell exigiría comillas, ese texto no casa con la regla `<ruta> *` y no está medido); se normaliza a barras hacia delante y los fallos salen juntos como `InvalidSettings`. El proveedor añade la herramienta de shell (`CommandShell`: `PowerShell` en Windows, `Bash` en el resto, o forzada) a `--tools`, genera la regla acotada en `--allowedTools` y la quita de los `DisallowedTools` **por defecto**; si `DisallowedTools` se configuró a mano y la contiene, es error de configuración. Vale en `Native` e `InProcess`; en `Tags` se ignora.

**Comprobado con el `claude` real (2026-11-15, 2.1.325, Windows):** no existe la herramienta `Bash`, existe `PowerShell`. La regla casa con el texto literal del comando: solo vale la ruta absoluta con barras hacia delante (`C:/.../x.exe /g`); el nombre desnudo, las barras invertidas y `& '...'` no casan. En `dontAsk` se deniegan `&&` (aunque ambos lados estén permitidos), redirecciones, `| Out-File`, subexpresiones `$(...)` y otros ejecutables. **Hueco conocido y no configurable:** los comandos integrados de solo lectura (`echo`, `whoami`, `Get-Content` dentro de los directorios de trabajo) pasan sin regla, solos o encadenados con `;` tras el permitido; la documentación de Claude Code lo dice («The set is not configurable»). Lo observado no da escritura, red, lectura fuera de los directorios de trabajo, variables de entorno ni otros ejecutables. Si el hueco no es aceptable, la alternativa es publicar el ejecutable como herramienta del framework (`InProcess`) o como servidor MCP y no dar comandos.

### 11.6 Escritura acotada (`WritableDirs`)

Por defecto Claude Code no escribe nada: sin shell, con `Write`, `Edit` y `NotebookEdit` denegados y en `dontAsk`; la salida es el texto que devuelve y AITask la persiste. `WritableDirs` es una lista de carpetas absolutas donde Claude Code puede crear y editar ficheros de texto con sus propias herramientas `Write` y `Edit`, y en ningún otro sitio (`ClaudeCodeSettings.WritableDirs`, `ClaudeCodeCommand.AllowedRules` y `WritableRule`; diseño en `docs/claude-code/ESCRITURA.md`):

```json
"Options": { "WritableDirs": [ "C:/salida/informes" ] }
```

Por cada carpeta, el proveedor genera la regla `Edit(//c/salida/informes/**)` en `--allowedTools` (ruta absoluta tras `//`, y en Windows la unidad en minúscula como una carpeta más) y la añade a `--add-dir`; la llamada corre con `--restricted`, que `Auto` elige solo, y `dontAsk`. `Write` y `Edit` entran en `--tools`, y `Read` también si faltaba, porque `Edit` exige haber leído antes el fichero; salen de la lista por defecto de `DisallowedTools` y **no se permiten enteras**, de modo que lo único que autoriza a escribir es la regla de cada carpeta. `NotebookEdit` sigue denegado.

**Por qué una regla `Edit` y no `Write`.** Claude Code solo evalúa reglas de ruta `Edit(path)` y `Read(path)`; una regla `Write(path)` se acepta y no casa nunca, y la regla `Edit` gobierna `Write`, `Edit`, `NotebookEdit` y `MultiEdit` (documentación de permisos de Claude Code). Por eso fallaron las tres sintaxis de `Write(<ruta>/**)` que se probaron con 2.1.319: no era la sintaxis de la ruta, era el nombre de la regla.

```mermaid
flowchart TD
  start["Write o Edit de Claude Code sobre una ruta"] --> wd{"WritableDirs tiene carpetas"}
  wd -->|"no"| no1["Sin Write ni Edit en tools y denegadas: nada se escribe"]
  wd -->|"sí"| mode{"ToolMode"}
  mode -->|"Tags"| no2["La opción se ignora con aviso"]
  mode -->|"Native o InProcess"| cfg{"Isolation Safe o None, o PermissionMode distinto de dontAsk"}
  cfg -->|"sí"| inv["InvalidSettings, no se lanza"]
  cfg -->|"no"| scope{"La ruta, con los puntos resueltos, está en el cwd o en una add-dir"}
  scope -->|"no"| d1["Denegada por restricted"]
  scope -->|"sí"| deny{"Casa con una regla de denegación de DisallowedTools"}
  deny -->|"sí"| d2["Denegada, la denegación manda"]
  deny -->|"no"| rule{"Casa con Edit de una carpeta escribible"}
  rule -->|"no"| d3["Denegada por dontAsk, por ejemplo una AddDirs de solo lectura"]
  rule -->|"sí"| read{"Edit de un fichero existente sin leerlo antes"}
  read -->|"sí"| d4["Falla con File has not been read yet"]
  read -->|"no"| ok["Escribe"]
```

**Validación** (`ValidateWritableDirs` y `From`, todos los errores juntos como `InvalidSettings`): cada carpeta debe ser ruta absoluta y local (no UNC), existente, que no sea raíz de unidad ni del sistema, sin espacios ni `, ( ) * ? [ ] { } ! #` ni comillas; se resuelven `..` y separadores repetidos, y una carpeta que es un enlace se sustituye por su destino. Son también errores `Write` o `Edit` puestos a mano en `DisallowedTools` (no se sobrescriben en silencio; una regla con ruta, como `Edit(//c/salida/informes/privado/**)`, sí se conserva y manda sobre la de permitir), cualquier regla de `Write`, `Edit`, `NotebookEdit` o `MultiEdit` en `AllowedTools` (con o sin ruta: las carpetas escribibles se declaran solo en `WritableDirs`), una carpeta de `WritableDirs` que contenga o iguale a una de `AddDirs`, al directorio de trabajo o a la carpeta de adjuntos (lo contenido pasaría a ser escribible; una `AddDirs` que contiene una `WritableDirs` sí vale), `Isolation: Safe` o `None`, y un `PermissionMode` distinto de `dontAsk`: `acceptEdits` haría escribible toda carpeta de `--add-dir`, el repositorio analizado incluido, y según la documentación también `mkdir`, `touch`, `mv` y `cp` en ellas.

**Qué ficheros se escribieron.** El observador de actividad ya recibe cada `Write` y `Edit` con su `file_path` y su `is_error`. `ClaudeCodeWriteRecorder` (`ClaudeCodeWrites.cs`) es un observador que se pone en `Conversation.Metadata[ClaudeCodeActivity.ObserverKey]`, con otro observador interno opcional al que reenvía todo, y al terminar la llamada da en `Files` los ficheros escritos con éxito, una vez cada uno y con la ruta resuelta; un intento denegado o fallido no aparece. `ClaudeCodeWrites.From(results)` hace lo mismo sobre resultados ya recogidos. Requiere `OutputMode: Stream` y `Native` o `InProcess`, como toda la actividad (sección 8). El proveedor no controla el contenido ni el tamaño de lo escrito: el anfitrión debe revisarlo.

**Modos.** En `Tags` no hay herramientas de serie y la opción se ignora con el aviso de `IgnoredInTagsMode`. En `InProcess` vale y escribe Claude Code con sus herramientas, no las del framework, que sí pueden escribir por su cuenta. Los hooks de la petición siguen funcionando; el proveedor no registra ninguno propio para esto.

**Comprobado con el `claude` real (2026-11-16, 2.1.325, haiku, sonda de escritura con un script propio más `LiveWriteTests`):** con la regla `Edit` y `--restricted`, la carpeta como directorio de trabajo (w1) o como `--add-dir` con un directorio de trabajo vacío (w2) recibe ficheros nuevos con `Write` y cambios con `Edit` tras un `Read`, mientras que `fuera`, `out/../fuera/x.md` y una carpeta de solo lectura en `--add-dir` quedan intactas; una regla `Edit(...)` en `--disallowedTools` manda sobre la de permitir (w6); `acceptEdits` escribió en la carpeta de solo lectura (w4); y **con `--safe-mode` y la misma regla escribió fuera de la carpeta**, en `fuera` y en la de solo lectura, por reglas permanentes del usuario (w3). `LiveWriteTests.Claude_Code_writes_a_markdown_file_in_the_writable_folder_and_nothing_outside_it` escribe `nota.md` a través del proveedor, comprueba su contenido en disco, que el intento de fuera no creó nada y que `ClaudeCodeWriteRecorder` lista un solo fichero. **Probado sin CLI o con el falso** (`WritableDirsTests`): regla, `--add-dir` y `--restricted`, resolución de `..` y enlaces, validaciones y el registro de ficheros. **No comprobado:** carpetas con espacios, enlaces dentro de la carpeta, otras plataformas y otras versiones de Claude Code.

## 12. Entorno del proceso y seguridad

Solo se lanza el ejecutable configurado, con **lista de argumentos** y no con una línea de comandos, de modo que nada de lo que contenga un prompt, una ruta o una regla puede convertirse en sintaxis de shell (`ClaudeCodeProcessRunner.Start`). El prompt va por stdin: no aparece en la lista de procesos ni choca con el límite de 32.767 caracteres de la línea de comandos de Windows (prueba `A_very_large_prompt_travels_intact_over_stdin`). La declaración del servidor en proceso sí va en la línea de comandos, pero es un JSON fijo con el nombre del servidor.

**Entorno mínimo** (`ClaudeCodeCommand.PassThroughEnvironment` y `BuildEnvironment`, `ClaudeCodeProcessRunner.Start`). El entorno del hijo se vacía y solo recibe `PATH`, `PATHEXT`, variables de sistema y de perfil de usuario, idioma, proxy (`HTTP_PROXY`, `HTTPS_PROXY`, `NO_PROXY`, `ALL_PROXY` en ambas grafías), certificados (`NODE_EXTRA_CA_CERTS`, `SSL_CERT_FILE`, `SSL_CERT_DIR`), `CLAUDE_CONFIG_DIR` y las `XDG_*`; además, las que nombre `PassEnv` y las que fije `Env`. Siempre se añade `DISABLE_AUTOUPDATER=1`, porque una autoactualización que sustituya el ejecutable a mitad de una ejecución no ayuda a nadie, y en el transporte interactivo (`InProcess` o hooks) `CLAUDE_CODE_SDK_READS_SESSION_STATE=1`. `ANTHROPIC_API_KEY`, `ANTHROPIC_AUTH_TOKEN`, `ANTHROPIC_BASE_URL`, `ANTHROPIC_CUSTOM_HEADERS`, `CLAUDE_CODE_OAUTH_TOKEN`, `CLAUDE_CODE_USE_BEDROCK`, `CLAUDE_CODE_USE_VERTEX` y `CLAUDE_CODE_USE_FOUNDRY` se rechazan en `Env` y en `PassEnv` (`InvalidSettings`).

**Directorio de trabajo.** Por defecto `<TempDirectory>/cwd`, una carpeta vacía, para que Claude Code no cargue por accidente el `CLAUDE.md` de un proyecto (`ClaudeCodeCommand.Build`). La carpeta de sesiones de Claude Code depende de este directorio.

**`ExtraArgs`** se añaden al final, pero se rechazan dos grupos de flags, comparando el texto anterior a un `=` y distinguiendo mayúsculas (`ClaudeCodeSettings.From`); todos los rechazos salen juntos como `InvalidSettings`:

- **Prohibidos** (`ForbiddenExtraFlags`), porque romperían el aislamiento, la ausencia de estado o el suelo de permisos: `--dangerously-skip-permissions`, `--allow-dangerously-skip-permissions`, `--bare`, `--resume`/`-r`, `--continue`/`-c`, `--session-id`, `--fork-session`, `--from-pr`, `--teleport`, `--bg`, `--background`, `--cloud`, `--remote-control`, `--worktree`/`-w`, `--chrome`, `--ide` y `--plugin-url`. La sesión solo la gestiona el proveedor, sobre ids que él genera.
- **Gestionados por el proveedor** (`ManagedFlags`), porque los escribe él desde sus opciones y un segundo valor rompería el transporte, el aislamiento o los permisos; el mensaje nombra la opción que hay que usar: `--input-format`, `--output-format`, `--mcp-config`, `--strict-mcp-config`, `--permission-prompt-tool`, `--settings`, `--system-prompt`, `--system-prompt-file`, `--append-system-prompt`, `--append-system-prompt-file`, `--tools`, `--allowedTools`/`--allowed-tools`, `--disallowedTools`/`--disallowed-tools`, `--permission-mode`, `--safe-mode` y `--restricted` (los escribe `Isolation`), y `--setting-sources` y `--plugin-dir` (cargarían reglas de permiso, hooks o plugins por fuera del aislamiento).

`--model`, `--max-turns`, `--max-budget-usd`, `--effort` y `--add-dir` tienen opción propia pero no se rechazan, porque no abren más de lo que ya permite la configuración. `--include-partial-messages` en `ExtraArgs` no se duplica cuando el streaming lo añade.

**Logs.** El prompt no se escribe en ningún log salvo con `TracePrompt: true` y nivel Trace (`AttemptAsync`), porque un prompt puede llevar el código analizado. La respuesta del CLI al `initialize` de los hooks, que trae el correo y la organización de la cuenta, no llega a ningún log ni a `NativeResponse` (sección 7), y el `initialize` solo se envía cuando hay hooks.

## 13. Caché de prompt

La suscripción escribe la caché de la conversación principal con TTL de 1 hora, y esa escritura se factura en la lista a 2× la entrada. En una llamada única casi toda la entrada se escribe y nadie la relee; en un bucle (nativo, en proceso o rondas de `Tags`) cada ronda escribe solo lo nuevo y relee lo acumulado. `PromptCache` elige el comportamiento por variables de entorno de Claude Code (`ClaudeCodeSettings.EffectivePromptCache`, `ClaudeCodeCommand.BuildEnvironment`):

```mermaid
flowchart TD
  env{"Env o PassEnv traen DISABLE_PROMPT_CACHING o CLAUDE_CODE_PROMPT_CACHE_TTL"} -->|"sí"| e["no se toca nada, log dice Env"]
  env -->|"no"| mode{"PromptCache"}
  mode -->|"Default"| d["no se pone nada"]
  mode -->|"Off"| off["DISABLE_PROMPT_CACHING igual a 1"]
  mode -->|"FiveMinutes o 5m"| m5["CLAUDE_CODE_PROMPT_CACHE_TTL igual a 5m"]
  mode -->|"OneHour o 1h"| h1["CLAUDE_CODE_PROMPT_CACHE_TTL igual a 1h"]
  mode -->|"Auto"| shape{"ToolMode Native sin Tools, sin MCP y sin AllowedCommands"}
  shape -->|"sí, una sola petición al modelo"| off
  shape -->|"no, hay bucle, Tags o InProcess"| m5
```

El modo aplicado aparece en la línea Information `Invoking claude-code` (`prompt cache Off|FiveMinutes|...|Env`). `Auto` decide con las herramientas configuradas: la `Read` que añaden los adjuntos no cuenta (sección 4.1).

**Comprobado con el `claude` real (2026-11-15, 2.1.325, haiku):** en un bucle nativo de 6 peticiones cada ronda escribió solo lo nuevo (≈ el fichero recién leído, unos 12.000 tokens) y leyó de caché exactamente lo acumulado; reescribir todo en cada ronda habría costado 2,8×. En una llamada única de ~38.900 tokens, `DISABLE_PROMPT_CACHING=1` bajó el coste de lista un **49 %** y `CLAUDE_CODE_PROMPT_CACHE_TTL=5m` un **36 %** (escritura a 1,25×). Precios de lista de haiku deducidos de `total_cost_usd` en esa sonda (cuadraron en las 14 llamadas; deducción propia, no documentación): entrada 0,10 USD/MTok, escritura 5 min 0,125, escritura 1 h 0,20, lectura 0,01, salida 0,50. **No comprobado:** si la caché cambia el consumo de la cuota de la suscripción, que se mueve en saltos de 0,01.

## 14. Concurrencia, cuota y reintentos

**Concurrencia.** El framework construye un servicio por rol, pero todos tiran de la misma suscripción, así que el límite es por ejecutable y se comparte entre instancias: `ClaudeCodeGateRegistry.Shared` guarda una `ClaudeCodeGate` por **ruta resuelta** del ejecutable (`GateKey`: `claude` en `PATH` y su ruta absoluta comparten límite y enfriamiento; si no se puede resolver, por el texto de `CliPath`, sin distinguir mayúsculas), y **el límite de quien la crea primero es el que vale** (`ClaudeCodeGateRegistry.For`). `MaxConcurrentRequests` (2 por defecto) es el número de procesos `claude` que se leen a la vez; en `InProcess` un turno aparcado no ocupa hueco, así que puede haber más procesos vivos que el límite (sección 6.9).

**Cuota.** El stream trae `rate_limit_event` con la utilización de las ventanas de 5 horas y 7 días de la suscripción. El monitor se queda con la ventana más llena (`ClaudeCodeStreamMonitor.OnRateLimit`) y corta la llamada si el estado no empieza por `allowed` o si la utilización alcanza `QuotaStopUtilization` (0,95 por defecto; `0` desactiva el umbral, no el corte por rechazo). Un estado `allowed_warning` deja la llamada seguir con un aviso. El corte, y cualquier fallo clasificado como `QuotaExhausted` por su texto, activa el enfriamiento de la puerta: durante `QuotaCooldownSeconds` (300 por defecto; `0` no bloquea) toda llamada sobre ese ejecutable falla al instante sin lanzar proceso (`FailWithKind`, `ClaudeCodeGate.BlockForQuota` y `QuotaBlock`).

```mermaid
stateDiagram-v2
  [*] --> Libre
  Libre --> Libre: llamada normal
  Libre --> Enfriando: QuotaExhausted con QuotaCooldownSeconds mayor que 0
  Enfriando --> Enfriando: cada llamada falla al instante con QuotaExhausted
  Enfriando --> Libre: vence el plazo
```

**Reintentos** (`RunWithRetriesAsync`). `RetryMaxAttempts` es el número total de intentos (2 por defecto, es decir, un reintento) y solo se reintenta lo que es reintentable: en la práctica `Transient` (529, 5xx, 429, red). La espera empieza en `RetryInitialDelaySeconds` (5) y se duplica hasta `RetryMaxDelaySeconds` (60). `Timeout` sale marcado como reintentable para el framework, pero el servicio no lo reintenta, porque la ejecución parada ya gastó cuota y el mismo prompt la volvería a gastar. Nunca se reintentan cuota, autenticación, turnos, presupuesto, salida inválida ni configuración. La repetición como sesión nueva de la sección 9 no consume intentos. En `InProcess` los reintentos solo cubren la primera invocación del turno, la única en la que todavía no se ha devuelto nada al framework (sección 6.9).

## 15. Errores

Todo fallo vuelve como `LlmResult.Failure` con una `LlmProviderException` cuyo mensaje empieza por `[claude-code:<tipo>]` y cuyo `Data["ClaudeCodeErrorKind"]` lleva el tipo (`ClaudeCodeErrors.ToException`). Cada fallo escribe una línea Error con tipo, si es reintentable y el detalle. Hay dos excepciones: la cancelación del llamante, que se propaga como `OperationCanceledException`, y el streaming, donde `InvokeStreamingAsync` lanza esa misma `LlmProviderException` en lugar de devolverla (sección 17).

```mermaid
flowchart TD
  pre{"Ajustes, prompt y comando"} -->|"configuración inválida, script, base64 inválido o Read denegada con adjuntos"| inv["InvalidSettings"]
  pre -->|"adjunto no admitido o Attachments Reject, o FrameworkTools Reject"| ns["NotSupported"]
  pre -->|"ejecutable no encontrado"| cnf["CliNotFound"]
  pre -->|"no arranca o fallan los temporales"| sf["StartFailed"]
  pre -->|"bien"| run["Proceso"]
  run --> hk{"Hooks registrados, si la llamada los trae"}
  hk -->|"no: initialize rechazado, hooks_applied false o sin respuesta"| hna["HooksNotApplied, antes del prompt"]
  hk -->|"sí"| rw{"Negativas agotadas del modo en proceso"}
  rw -->|"sí"| rwk["MaxTurns, el modelo siguió llamando tras la negativa"]
  rw -->|"no"| ab{"Cortado por el monitor"}
  ab -->|"MCP sin conectar en init"| mcp["McpUnavailable"]
  ab -->|"más idas y vueltas que MaxTurns"| mt["MaxTurns o reanudación, sección 10"]
  ab -->|"cuota"| q["QuotaExhausted y enfriamiento"]
  ab -->|"no"| tout{"Timeout"}
  tout -->|"sí"| tmo["Timeout, marcado reintentable, no se reintenta"]
  tout -->|"no"| res{"result con is_error o subtype error"}
  res -->|"sí"| cls["Classify por subtype, texto y api_error_status"]
  res -->|"no"| ex{"Código de salida distinto de 0 o sin result"}
  ex -->|"código distinto de 0"| cls2["Classify por stderr y las líneas de stdout que no son conversación, si nada casa ExitCode"]
  ex -->|"código 0 sin result legible"| io["InvalidOutput"]
  ex -->|"no"| txt{"El result trae texto"}
  txt -->|"no"| io
  txt -->|"sí"| ok["Éxito"]
```

| Tipo | Cuándo | Reintentable |
|---|---|---|
| `CliNotFound` | el ejecutable no está en la ruta ni en `PATH` | no |
| `StartFailed` | el proceso no arranca o no se pudieron crear los temporales | no |
| `InvalidSettings` | opciones inválidas, flag prohibido o gestionado por el proveedor en `ExtraArgs`, variable prohibida, ejecutable que es un script, nombre de servidor en proceso inválido o repetido, `WritableDirs` inválida o incompatible, adjunto con base64 inválido, adjuntos con `Read` denegada entera | no |
| `NotSupported` | adjunto de tipo no admitido, mayor que `MaxAttachmentBytes` o en un mensaje que no es de usuario, o cualquier adjunto con `Attachments: Reject`; herramientas del framework con `FrameworkTools: Reject` en `Native` | no |
| `McpUnavailable` | algún servidor de `McpServers`, o el servidor en proceso, no figura como `connected` en el `init`: se corta antes de gastar un turno | no |
| `Timeout` | se superó `RequestTimeoutSeconds`; se mata el árbol de procesos | sí, pero el servicio no lo repite |
| `QuotaExhausted` | corte por utilización o rechazo, o texto de límite de uso; activa el enfriamiento | no |
| `AuthRequired` | texto de login o credencial, o `api_error_status` 401/403 | no |
| `Transient` | `api_error_status` 429, 500, 502, 503, 504, 529, o texto de sobrecarga o de red | sí |
| `MaxTurns` | corte del monitor, `subtype: error_max_turns`, o modelo que sigue llamando a herramientas del framework tras `MaxRefusedCalls` negativas en `InProcess` | no |
| `BudgetExceeded` | `subtype: error_max_budget_usd` (`MaxBudgetUsd`) | no |
| `ExecutionError` | `subtype: error_during_execution` que no casa con nada anterior | no |
| `ExitCode` | código de salida distinto de 0 cuyo texto no se clasifica | no |
| `InvalidOutput` | no hay objeto `result` en la salida, o el resultado no trae texto | no |
| `Error` | `result` con error que no casa con nada | no |
| `HooksNotApplied` | el CLI rechazó el `initialize` de los hooks, contestó `hooks_applied: false` o no contestó en 60 s; se corta antes del prompt (sección 7) | no |

La clasificación (`ClaudeCodeErrors.Classify`, `ClaudeCodeReply.cs`) aplica en este orden: `subtype` de turnos o presupuesto, patrón de cuota, patrón de autenticación o estado 401/403, estado transitorio, patrón transitorio. Los patrones son expresiones regulares sobre el texto. Con código de salida distinto de 0 y sin `result`, el texto clasificado es `stderr` más las líneas de stdout que **no** son conversación (`ClaudeCodeErrors.PertinentOutput`: fuera `user`, `assistant`, `stream_event`, `rate_limit_event`, las líneas de control y `system/init`), de modo que el contenido de un fichero leído o la línea de cuota no convierten un fallo en `Transient` o `QuotaExhausted`. Si un proceso emite más de una línea `result` (2.1.325 con un subagente en segundo plano: dos `init` y dos `result`, el primero con texto prematuro), vale la **última** (`ClaudeCodeStreamMonitor.ResultLine`).

**Comprobado con el `claude` real (2.1.319, haiku):** `--max-turns N` corta (`subtype: error_max_turns`, `is_error: true`, `result: null`, con un `num_turns` que cuenta de otra forma que el servicio) y `--max-budget-usd` también (`error_max_budget_usd`, con algo de sobregiro: tope 0,0003 USD, gasto 0,00055). En ambos casos no hay texto parcial y la llamada falla tipada, salvo `ResumeForAnswer` para los turnos. Conviene dejar margen (`MaxTurns` holgado, `MaxBudgetUsd` como tope duro) y, con `TurnBudgetHint`, pedir al modelo que escriba antes del corte. La clasificación por las líneas pertinentes está **probada solo con datos sintéticos** (`InProcessToolsTests.A_failed_run_is_classified_by_stderr_and_the_lines_that_are_not_conversation`).

## 16. Medida de uso y coste

`service.Meter.Snapshot()` (`ClaudeCodeUsageMeter.cs`) da llamadas, fallos, turnos, llamadas a herramientas (solo con `Stream`; en `InProcess` incluye las devueltas al framework y las propias de Claude Code, y excluye las mal nombradas), tokens (nuevos, escritura y lectura de caché, salida), coste de lista acumulado, tiempo, uso por modelo y la última utilización de las ventanas; `Reset()` lo pone a cero. Cada llamada con éxito escribe además la línea Information `answered in`, y en `InProcess` otra al final del turno con las invocaciones, las llamadas devueltas al framework y las rechazadas. Los fallos detectados tras lanzar el proceso cuentan como llamada fallida; los de configuración y los bloqueos por enfriamiento no se cuentan. En `InProcess` el medidor registra el turno una vez, al terminar; un turno abandonado o sustituido cuenta como llamada fallida con el uso que mostró el stream, y uno cuya invocación final falla, también con ese uso (sección 6.3).

**Tokens** (`ClaudeCodeUsage`, `ClaudeCodeReply.cs`). `PromptTokens` del framework es entrada nueva + escritura de caché + lectura de caché, todo lo enviado al modelo; `CachedPromptTokens` es la lectura de caché. Si `result.usage` viene a cero, se suman las cifras de `modelUsage`. El modelo informado es el de `modelUsage` con más tokens de salida (las llamadas auxiliares con un modelo pequeño quedan detrás).

**Coste de lista.** `total_cost_usd` es el **precio de lista de la API, no lo que cobra la suscripción**: la cuota consumida se estima con tokens y llamadas, y no está comprobado cómo pondera la suscripción la escritura de caché. Cómo se calcula el `CostUsd` de cada caso:

| Caso | `CostUsd` de la llamada |
|---|---|
| Llamada normal | `total_cost_usd` del `result` |
| Sesión por conversación reanudada | `total_cost_usd` (acumulado de la sesión) menos el acumulado guardado en el estado, nunca negativo; sin acumulado guardado, el valor tal cual con un log Debug (`Interpret`) |
| Sesión por conversación nueva | `total_cost_usd` |
| `ResumeForAnswer` | solo el de la reanudación (más su diferencia si hay sesión por conversación); la ejecución cortada no informa coste y queda fuera, aunque sus tokens sí se suman (`ResumeForAnswerAsync`) |
| `Tags` con segunda llamada por etiquetas ilegibles | suma de las dos llamadas |
| `InProcess`, invocaciones que devuelven `ToolCalls` | 0, con los tokens de los mensajes del asistente leídos en su tramo |
| `InProcess`, invocación final | el `total_cost_usd` del turno entero (más su diferencia si hay sesión por conversación), con los tokens que el `result` añade a lo ya informado |

En streaming el `CostUsd` del proveedor no llega al paso, porque `LlmStreamChunk` no tiene campo de coste (`AITaskAgent.Extensions.Llm/Models/LlmStreamChunk.cs`): `BaseLlmStep` pone a los tokens del fragmento final el precio de la lista `Models` del proveedor, con el nombre de modelo de la configuración (`BaseLlmStep.LlmInvocation.cs`, `PriceOf`). Sin precio en esa lista el coste queda vacío; en `InProcess` cada invocación lleva el precio de catálogo de sus tokens, de modo que el turno no se cuenta dos veces pero tampoco es el coste de lista de Claude Code; con `ResumeForAnswer` los tokens incluyen la ejecución cortada y el precio de catálogo la cubre, al revés que el coste de lista. `Meter` sigue registrando el coste de lista que informa el CLI.

**`GetMaxContextTokens(model)`** devuelve la ventana que Claude Code informó en `modelUsage` para ese modelo o, si no hay, la que se guardó para ese nombre de modelo en la última petición (`ContextTokens`, 200.000 por defecto); véase la sección 24 sobre los alias y el caso sin modelo.

## 17. Streaming y razonamiento

`InvokeStreamingAsync` entrega la respuesta mientras Claude Code la escribe. No es un camino aparte: corre el mismo núcleo que `InvokeAsync` (`InvokeCoreAsync`, con ajustes, sesión, turno vivo, hooks, adjuntos, reintentos, puerta, cuota e interpretación) con un `ClaudeCodeStreamSink`, marca los ajustes con `PartialMessages` para que `ClaudeCodeCommand` añada `--include-partial-messages` y lee de un canal los fragmentos que el sumidero escribe mientras el proceso corre. El monitor del stream entrega al sumidero cada línea `stream_event` del bucle principal; las de un subagente, con `parent_tool_use_id`, quedan para el observador de actividad. El proveedor no tiene opción propia: basta con `UseStreaming: true` en el `Inference` del rol o del proveedor y `OutputMode: Stream`, que es el valor por defecto. El diseño está en `docs/claude-code/STREAMING.md`.

**La regla del contenido.** El sumidero solo emite como contenido texto que con seguridad es el comienzo del `Content` que devolverá la llamada, y el fragmento final lleva el resto (`Content` menos lo ya emitido). Por eso la concatenación de los `Delta` que no son `IsThinking` es exactamente el `Content` que devolvería `InvokeAsync`. Si lo emitido no fuera prefijo del contenido final, cosa que no ha pasado en ninguna prueba, el fragmento final no añade nada y queda un aviso en el log, porque lo ya entregado no se puede retirar.

### 17.1 Qué se emite en cada caso

Que un mensaje del asistente sea la respuesta o narración previa a una herramienta solo se sabe en su `message_delta` (`stop_reason` `end_turn` frente a `tool_use`), y en el stream real el bloque de texto llega antes que el `tool_use` del mismo mensaje. De ahí que, cuando Claude Code tiene herramientas propias en juego, el texto vaya **por mensaje** y no en vivo (`ClaudeCodeLlmService.StreamPlan`):

```mermaid
flowchart TD
  call["InvokeStreamingAsync"] --> json{"OutputMode Json"}
  json -->|"sí"| one["Un solo fragmento al final, con un aviso"]
  json -->|"no"| own{"Herramientas propias en juego: Tools, McpServers, McpConfig o adjuntos; o InProcess negando llamadas tras tool_choice none"}
  own -->|"sí"| pm["Por mensaje: el texto de un mensaje que acaba en una herramienta que no pausa sale como IsThinking al cerrarse; la respuesta va en el fragmento final"]
  own -->|"no"| tags{"Tags con herramientas del framework"}
  tags -->|"sí"| hold["En vivo hasta la primera etiqueta tool, reteniendo espacios y un menor que pueda abrir una etiqueta; el resto y las llamadas en el fragmento final"]
  tags -->|"no"| live["En vivo trozo a trozo; en InProcess la pausa o el final cierran cada invocación"]
  live --> div{"Llega otro mensaje tras emitir texto, o uno acaba en una herramienta que no pausa"}
  div -->|"sí"| pm2["El resto del intento pasa a ir por mensaje"]
```

| Caso | Durante la llamada | Fragmento final |
|---|---|---|
| `Native` sin herramientas propias (`Tools: ""`, sin MCP, sin adjuntos) | el texto, trozo a trozo, como contenido | `IsComplete`, motivo, uso; `Delta` vacío |
| `Tags` con herramientas del framework | el texto anterior a la primera etiqueta `<tool` (`ClaudeCodeTagHoldback`) | el resto del contenido y las llamadas como `ToolCallUpdates` |
| `InProcess` sin herramientas propias | el texto de cada tramo, con los bloques unidos por `\n` como `TakeText` | en una pausa, `ToolCallUpdates` y motivo `ToolCalls`; al final, el uso |
| Herramientas propias encendidas (`Native` con `Tools`, MCP o adjuntos; uso mixto en `InProcess`; `InProcess` que ya niega llamadas) | la narración de cada mensaje que acaba en una herramienta, como `IsThinking`, al cerrarse el mensaje | la respuesta entera |
| `OutputMode: Json` | nada | todo, con un aviso único |

El fragmento final lleva `IsComplete`, `FinishReason`, `RawFinishReason`, los tokens (`TokensUsed`, `PromptTokens`, `CompletionTokens`, `CachedPromptTokens`), `NativeChunk` con el objeto `result` y, en `Tags` e `InProcess`, una `ToolCallUpdate` completa por llamada. En `InProcess` con herramientas propias, la narración de un tramo que acaba en pausa aparece dos veces, como `IsThinking` y dentro del contenido de la pausa, porque el texto de una pausa es la unión de todos los bloques del tramo; es la única forma de cumplir la regla sin cambiar el `Content` de `InvokeAsync`. En `Tags` con etiquetas ilegibles, si ya salió texto como contenido no se hace la segunda llamada de corrección (repetiría ese texto) y se usa lo que se pudo leer de la primera, con un aviso; si no salió nada, la segunda llamada se hace como siempre y es ella la que se emite en vivo.

### 17.2 Fallos, cancelación y coste

Un fallo **antes** de emitir contenido se reintenta dentro del proveedor como en `InvokeAsync`. Uno **después** no se reintenta, porque el llamante vería el texto dos veces: `RunWithRetriesAsync` y `StartTurnAsync` paran en cuanto `HasEmittedContent` es cierto, y `InvokeStreamingAsync` lanza la `LlmProviderException` tipada con el indicador de reintento de su clasificación (una cuota agotada sale `false`, un 529 `true`). `ResumeForAnswer` tampoco se aplica si ya salió contenido, lo que en la práctica no ocurre porque con herramientas propias el contenido no sale en vivo. La narración emitida como `IsThinking` no bloquea el reintento y no se retira, así que el llamante la ve repetida. Cancelar el token o dejar de enumerar cancela el núcleo y espera a que termine: el proceso se mata como en la cancelación de `InvokeAsync`, también el turno vivo de `InProcess` (`ClaudeCodeLiveTurn.StopAsync`).

El indicador de reintento se pierde en el framework: `BaseLlmStep.InvokeLlmWithToolsAsync` envuelve cualquier excepción del proveedor en otra `LlmProviderException` cuyo `IsRetriable` sale de `LlmProviderFailure.IsClientError`, que solo mira códigos HTTP 4xx, de modo que una cuota agotada en streaming acaba marcada como reintentable para `RetryMiddleware` y el disyuntor. El coste tampoco llega: el paso pone el precio de su catálogo (sección 16).

### 17.3 Razonamiento

Los bloques `thinking` llegan con el texto vacío y solo `signature` (comprobado con el `claude` real el 2026-11-15 y en la captura de streaming del 2026-11-16), así que no hay texto de razonamiento que mostrar. El sumidero emitiría como `IsThinking` un `thinking_delta` con texto, pero hoy no llega ninguno; no depende del proveedor.

### 17.4 Qué se comprobó

**Con el `claude` real (2026-11-16, 2.1.325, haiku, 2 llamadas, unos 0,0018 USD de lista):** la forma de los eventos con `Read` encendida (`message_start`, `content_block_start`, `content_block_delta` con `text_delta`, `thinking_delta` vacío, `signature_delta` e `input_json_delta`, `content_block_stop`, `message_delta` con `stop_reason`, `message_stop`; la línea `assistant` de cada bloque antes de su `content_block_stop` y el `result` igual a la concatenación de los `text_delta` del último mensaje, sin la narración), guardada en `Fixtures/real-2.1.325-stream-partial-call1.jsonl` y reproducida por `StreamingTests.The_recorded_stream_of_a_real_call_with_a_tool_gives_its_narration_as_thinking_and_nothing_as_content`; y `LiveStreamingTests` (unas 150 palabras pedidas): 42 fragmentos de contenido antes del final, el primero a 7,0 s y el último a 7,9 s, el final a 8,6 s con `Delta` vacío y el texto reconstruido igual al `result`, 0,00091 USD de lista. **Solo con el CLI falso** (`StreamingTests`, que imita los eventos con `--include-partial-messages`): `Tags` con etiqueta partida, `InProcess` con pausa y final, narración con herramienta propia, fallo antes y después de emitir, cuota no reintentable, cancelación y abandono de la enumeración sin procesos vivos, `OutputMode: Json`, y el camino de streaming real de `BaseLlmStep` en texto simple y en `Tags` con una herramienta del framework. **No comprobado con el real:** `Tags` e `InProcess` en streaming, mensajes con varios bloques de texto (se unen con `\n`; si el `result` real no los uniera igual, saldría el aviso de prefijo) y los reintentos internos de Claude Code a mitad de un mensaje.

**Límites.** En `InProcess` sin herramientas propias el texto sale en vivo antes de saber si el mensaje acaba en una llamada mal nombrada; si tras ella el modelo contestara sin volver a llamar, lo emitido no sería prefijo del final (aviso en el log). Con `InProcessQualifyToolNames` esas llamadas son raras. Un turno de `InProcess` decide en su primera invocación si pide mensajes parciales.

## 18. Servidor MCP para herramientas del framework (`ToolMcpServer`)

Con `InProcess` (sección 6) las herramientas del framework se sirven desde el propio proceso de AITask y las ejecuta el bucle del paso. `ToolMcpServer` es la vía anterior, todavía útil cuando las herramientas deben vivir en otro proceso (por ejemplo, para un rol `Native` con un anfitrión de consola propio): `AITaskAgent.ClaudeCode.Mcp.ToolMcpServer` es un servidor stdio pequeño, escrito a mano (JSON-RPC 2.0 delimitado por líneas), que publica una lista de `ITool` (`Mcp/ToolMcpServer.cs`). Un anfitrión de consola registra las herramientas, llama a `RunAsync(stdin, stdout)` y se declara en `McpServers`; Claude Code lo lanza a través del `--mcp-config` generado. Se escribió a mano y no sobre el paquete oficial `ModelContextProtocol` porque el servidor del SDK necesita un host y un adaptador `AIFunction` por herramienta dinámica, y los métodos que usa Claude Code caben en un fichero. A diferencia del modo en proceso, las llamadas las ejecuta Claude Code a través de este servidor y no el bucle del paso: no pasan por `MaxToolIterations`, el detector de repeticiones, los eventos del paso ni el historial de la conversación.

Atiende `initialize` (negocia `2025-11-25`, `2025-06-18`, `2025-03-26` o `2024-11-05`; si no reconoce la pedida, responde `2025-06-18`), `ping`, `tools/list`, `tools/call`, `resources/list` y `prompts/list` vacíos, y la notificación `notifications/cancelled`, que cancela la llamada en curso. Solo publica herramientas con `IsReadOnly` salvo que el anfitrión pase `allowWriteTools: true`. Cada petición corre en su propia tarea, de modo que una herramienta lenta no bloquea `ping` ni otras llamadas, y la escritura de respuestas está serializada. Una herramienta que falla responde con `isError: true` y el mensaje, que el modelo puede leer, en lugar de un error de protocolo; un resultado de más de `maxResultChars` (120.000 por defecto, mínimo 1.000) se corta con un aviso `[truncated: ...; narrow the query]`.

En el repositorio, `Samples/CodebaseAnalysis.GraphMcp` es un anfitrión de este servidor que publica herramientas de solo lectura del grafo y de documentos (`graph_map`, `graph_health`, `graph_domain`, `graph_flows`, `graph_search`, `graph_neighbors`, `graph_get`, `graph_query`, `list_documents`, `read_document`). Declaración de ejemplo:

```json
"Options": {
  "AddDirs": [ "D:/repos/proyecto" ],
  "Tools": "Read,Grep,Glob",
  "MaxTurns": 12,
  "McpServers": { "graph": { "Command": "C:/ruta/CodebaseAnalysis.GraphMcp.exe",
                             "Args": [ "--db", "D:/repos/proyecto/.codebase/codebase.db", "--repo", "D:/repos/proyecto" ] } }
}
```

El fichero MCP generado se nombra por un hash de su contenido, de forma que llamadas concurrentes con los mismos servidores comparten fichero (`ClaudeCodeCommand.WriteMcpConfig`). Los valores por repositorio (`--db`, `--repo`, `AddDirs`) no admiten plantillas: se fijan en la configuración de cada análisis o por línea de comandos (`--AITaskAgent:LlmProviders:Providers:ClaudeCode:Inference:Options:AddDirs:0=<ruta>`).

## 19. Referencia de opciones

Todas se leen en `ClaudeCodeSettings.From` desde `LlmRequest.Options` (claves sin distinguir mayúsculas). Las listas aceptan un array JSON o una cadena separada por comas (o por espacios si no hay comas ni paréntesis, `SplitList`); un array vacío no sobrevive a `IConfiguration`, por eso «ninguna herramienta» se escribe `""` o `"none"`. Las enumeraciones solo aceptan uno de sus nombres (sin distinguir mayúsculas; `PromptCache` también `5m` y `1h`): cualquier otro texto, un número (`"7"`) o una lista con comas (`"Safe,Restricted"`) es `InvalidSettings` (`ClaudeCodeSettings.ReadEnum`), en todas, desde la revisión del 2026-11-16; antes, salvo `OnMaxTurns`, `SessionMode`, `PromptCache` y `Attachments`, tomaban el valor por defecto en silencio, y un `Isolation: "7"` lanzaba la llamada sin `--safe-mode` ni `--restricted`. Los numéricos con mínimo (`MaxTurns`, `MaxBudgetUsd`, `ContextTokens`, `MaxConcurrentRequests`, `RetryMaxAttempts`, `MaxAttachmentBytes`, `InProcessIdleTimeoutSeconds` y las esperas) toman el valor por defecto si son 0 o negativos.

| Clave | Por defecto | Qué hace | Dónde actúa |
|---|---|---|---|
| `CliPath` | `BaseUrl`, o `claude` | ruta de `claude.exe` si no se quiere usar `BaseUrl` | `ClaudeCodeExecutable.Resolve` |
| `ToolMode` | `Native` | `Native`, `Tags` o `InProcess` (secciones 5 y 6) | `ClaudeCodeSettings.From` |
| `InProcessServerName` | `aitask` | nombre del servidor en proceso; letras, dígitos, `-` y `_`, distinto de las claves de `McpServers` | `ClaudeCodeCommand.InProcessMcpConfig`, `AllowedRules` |
| `InProcessIdleTimeoutSeconds` | 600 | `InProcess`: segundos que un turno aparcado espera a la siguiente invocación antes de que se mate su proceso; admite decimales, 0 o negativo vuelve al valor por defecto (sección 6.3) | `ClaudeCodeLiveTurns.Park` |
| `InProcessQualifyToolNames` | `true` | reescribe en el system prompt del paso los nombres de las herramientas con su prefijo (sección 6.6) | `ClaudeCodeHints.Compose` |
| `Tools` | `Read,Grep,Glob`; en `InProcess`, ninguna | herramientas propias (`--tools`); `""` o `none`, ninguna. Se añaden el shell con `AllowedCommands`, `Read`, `Write` y `Edit` con `WritableDirs`, y `Read` con adjuntos | `ClaudeCodeCommand.EffectiveTools`, `AddArguments` |
| `AllowedTools` | ninguna | reglas extra para `--allowedTools`; se rechaza un shell entero y, con `WritableDirs`, cualquier regla de herramienta de escritura | `ClaudeCodeCommand.AllowedRules` |
| `DisallowedTools` | `Bash,PowerShell,Edit,Write,NotebookEdit,WebFetch,WebSearch` | `--disallowedTools`; de la lista por defecto salen el shell con `AllowedCommands` y `Write` y `Edit` con `WritableDirs` | `ClaudeCodeCommand.DisallowedRules` |
| `DenyReadPaths` | ninguna | patrones que no se pueden leer ni buscar (sección 11.4) | `ClaudeCodeCommand.DisallowedRules` |
| `AddDirs` | ninguna | carpetas legibles además del directorio de trabajo (`--add-dir`) | `ClaudeCodeCommand.AddArguments` |
| `WritableDirs` | ninguna | carpetas absolutas donde Claude Code puede escribir con `Write` y `Edit` (sección 11.6); exige `dontAsk` y aislamiento `Auto` o `Restricted`, y no puede contener ni igualar a `AddDirs`, `WorkingDirectory` ni la carpeta de adjuntos; en `Tags`, se ignora | `ClaudeCodeSettings.ValidateWritableDirs`, `ClaudeCodeCommand.WritableRule` |
| `Attachments` | `Files` | `Files`: los adjuntos se guardan como ficheros que Claude Code lee con `Read`; `Reject`: la llamada falla con `NotSupported` (sección 4.1) | `ClaudeCodeAttachmentPlan.Create`, `ClaudeCodePrompt.Build` |
| `MaxAttachmentBytes` | 20.971.520 (20 MiB) | tamaño máximo de un adjunto, ya decodificado; mayor, `NotSupported` | `ClaudeCodeAttachmentPlan.Create` |
| `WorkingDirectory` | `<TempDirectory>/cwd` vacía | directorio del proceso | `ClaudeCodeCommand.Build` |
| `TempDirectory` | `%TEMP%/aitask-claude-code` | system prompt temporal, MCP generado, `cwd` por defecto, carpetas de adjuntos, `sessions.json` | `ClaudeCodeSessionIndex.TempRoot` |
| `McpServers` | ninguno | `{ "nombre": { "Command", "Args": [...], "Env": {...} } }` → config MCP generada; cada servidor permitido entero | `ClaudeCodeCommand.WriteMcpConfig` |
| `McpConfig` | ninguno | fichero MCP ya hecho; se combina con `McpServers` | `ClaudeCodeCommand.AddArguments` |
| `Isolation` | `Auto` | `Auto` (`Restricted` con herramientas de fichero, adjuntos, MCP externos, comandos o carpetas escribibles; `Safe` en otro caso), `Safe` (`--safe-mode`), `Restricted` (`--restricted`), `None`; `Safe` o `None` con herramientas de fichero se respetan con un aviso (sección 11.1) | `ClaudeCodeSettings.EffectiveIsolationFor` |
| `OutputMode` | `Stream`; en `InProcess` o con hooks, siempre `Stream` | `Stream` (`stream-json --verbose`: control en vuelo, streaming de texto) o `Json` (solo el resultado: sin `MaxTurns` del servicio, sin MCP comprobado, sin cuota, sin actividad, streaming en un solo fragmento) | `ClaudeCodeCommand.AddArguments` |
| `PermissionMode` | `dontAsk` | `acceptEdits`, `auto`, `manual`, `dontAsk`, `plan`; `bypassPermissions` nunca; con `WritableDirs`, solo `dontAsk` | `ClaudeCodeSettings.From` |
| `PermissionPrompts` | `none` | `--permission-prompts`; vacío omite el flag | `ClaudeCodeCommand.AddArguments` |
| `MaxTurns` | 10; en `InProcess`, sin tope | idas y vueltas al modelo de una llamada (ids de mensaje distintos del stream); lo aplica el monitor y además se pasa `--max-turns` | `ClaudeCodeStreamMonitor.OnAssistant` |
| `MaxBudgetUsd` | sin tope | `--max-budget-usd` por llamada, precio de lista | `ClaudeCodeCommand.AddArguments` |
| `Effort` | el del CLI | `--effort` | `ClaudeCodeCommand.AddArguments` |
| `SystemPromptMode` | `Replace` | `Replace`, `Append`, `InPrompt` (sección 4) | `ClaudeCodeCommand.AddArguments` |
| `ToolNameHints` | ninguna | `{ "view_file": "Read", "graph_neighbors": "mcp__graph__graph_neighbors" }`: tabla de equivalencias al principio del system prompt | `ClaudeCodeHints.Paragraph` |
| `VerifyHint` | `false` | párrafo de verificación (solo con herramientas) | `ClaudeCodeHints.Paragraph` |
| `TurnBudgetHint` | `false` | párrafo con el presupuesto de `MaxTurns` (solo con herramientas y `MaxTurns` mayor que 0) | `ClaudeCodeHints.Paragraph` |
| `FrameworkTools` | `Warn` | `Warn`, `Ignore`, `Reject` para herramientas del framework en `Native` | `ClaudeCodeLlmService.InvokeCoreAsync` |
| `AllowedCommands` | ninguno | ejecutables que Claude puede ejecutar con regla acotada (sección 11.5) | `ClaudeCodeSettings.ValidateCommands` |
| `CommandShell` | `Auto` | `PowerShell` en Windows, `Bash` en el resto; se puede forzar | `ClaudeCodeSettings.EffectiveCommandShell` |
| `OnMaxTurns` | `Fail` | `ResumeForAnswer`: reanudación única al tope de turnos (sección 10) | `ClaudeCodeLlmService.AttemptAsync` |
| `MaxTurnsAnswerPrompt` | (inglés) «deja de investigar, no llames a herramientas, escribe ya la respuesta final completa en el formato pedido» | prompt de la reanudación | `ClaudeCodeSettings.DefaultMaxTurnsAnswerPrompt` |
| `KeepSessions` | `false` | conserva el fichero de sesión de `ResumeForAnswer`; no aplica con `SessionMode: Conversation` | `ClaudeCodeLlmService.CleanUpSession` |
| `SessionMode` | `None` | `Conversation`: una sesión de Claude Code por conversación (sección 9) | `ClaudeCodeLlmService.InvokeCoreAsync` |
| `SessionRetentionHours` | 168 | horas sin uso tras las que el barrido borra una sesión indexada; `0`: ni se indexa ni se barre | `ClaudeCodeLlmService.RecordSession` |
| `PromptCache` | `Auto` | `Auto`, `Default`, `Off`, `FiveMinutes` (`5m`), `OneHour` (`1h`) (sección 13) | `ClaudeCodeCommand.BuildEnvironment` |
| `QuotaStopUtilization` | 0,95 | corte cuando la ventana más llena alcanza esta fracción; `0` lo desactiva | `ClaudeCodeStreamMonitor.OnRateLimit` |
| `QuotaCooldownSeconds` | 300 | enfriamiento tras un fallo de cuota; `0`, sin enfriamiento | `ClaudeCodeGate.BlockForQuota` |
| `MaxConcurrentRequests` | 2 | procesos simultáneos por ejecutable; vale el de quien crea la puerta | `ClaudeCodeGateRegistry.For` |
| `RetryMaxAttempts` | 2 | intentos totales, solo para fallos reintentables | `ClaudeCodeLlmService.RunWithRetriesAsync` |
| `RetryInitialDelaySeconds` / `RetryMaxDelaySeconds` | 5 / 60 | espera inicial y máxima entre intentos, duplicándose | `ClaudeCodeLlmService.RunWithRetriesAsync` |
| `ExtraArgs` | ninguno | argumentos crudos al final; flags prohibidos y gestionados por el proveedor en la sección 12 | `ClaudeCodeSettings.ForbiddenExtraFlags`, `ManagedFlags` |
| `Env` | ninguna | variables extra del proceso; credenciales rechazadas | `ClaudeCodeCommand.BuildEnvironment` |
| `PassEnv` | ninguna | nombres de variables del anfitrión que se pasan además de las mínimas | `ClaudeCodeCommand.BuildEnvironment` |
| `PassMaxTokens` | `false` | pasa `MaxTokens` como `CLAUDE_CODE_MAX_OUTPUT_TOKENS` (variable documentada por Claude Code, **no comprobada aquí**) | `ClaudeCodeCommand.BuildEnvironment` |
| `ContextTokens` | 200.000 | ventana de contexto que se informa al framework mientras el CLI no informe otra (con salvedades, sección 24) | `ClaudeCodeLlmService.InvokeCoreAsync` |
| `TracePrompt` | `false` | escribe el prompt en el log Trace | `ClaudeCodeLlmService.AttemptAsync` |

`MaxConcurrentRequests` y las tres de reintento comparten nombre con las del servicio OpenAI, de modo que un mismo bloque JSON configura cualquier proveedor igual. Los márgenes del transporte interactivo (3 s de espera por `idle`, 10 s de salida, 5 s de drenaje, 60 s para la respuesta al `initialize` de los hooks), la ventana de 200 ms que agrupa llamadas simultáneas y el tope de 10 negativas del modo en proceso no son opciones. Los hooks no se configuran en `Options`: van en los metadatos de la conversación (sección 7), con su plazo en `ClaudeCodeHooks.CallbackTimeout` (60 s por defecto). El streaming tampoco: lo activa `UseStreaming` del rol (sección 17).

## 20. Qué queda en disco

| Qué | Dónde | Cuándo se borra |
|---|---|---|
| System prompt de la llamada | `<TempDirectory>/system-<guid>.txt` | al terminar la llamada; si el borrado falla, se queda (`ClaudeCodeCommand.Dispose`) |
| Config MCP generada | `<TempDirectory>/mcp-<hash>.json` | nunca: se reutiliza entre llamadas con los mismos servidores. El servidor en proceso no deja fichero: va en línea |
| Directorio de trabajo por defecto | `<TempDirectory>/cwd` | nunca (vacío) |
| Adjuntos de la llamada | `<TempDirectory>/attachments/<guid>/att-<n>.<ext>` | al terminar la llamada, con éxito o fallo; en `InProcess`, al terminar o abandonarse el turno; si el borrado falla, log Debug |
| Ficheros que escribe Claude Code | las carpetas de `WritableDirs` | nunca: son la salida, y los gestiona el anfitrión |
| Sesión de `ResumeForAnswer` | `<CLAUDE_CONFIG_DIR o ~/.claude>/projects/<carpeta del cwd>/<id>.jsonl` y carpeta `<id>/` si existe | al terminar la llamada, con éxito o fallo, salvo `KeepSessions`; si falla el borrado, log Debug |
| Sesión por conversación | la misma ruta, una por conversación | `ClaudeCodeSessions.Forget` o barrido por retención |
| Índice de sesiones | `<TempDirectory>/sessions.json` y `sessions.json.lock` | nunca; las entradas salen al barrer u olvidar |

Los ficheros de sesión contienen los prompts y el contenido completo de lo que leyeron las herramientas, es decir, el código analizado y el de los adjuntos leídos; en `InProcess`, también los resultados de las herramientas del framework. Con `SessionMode: None` y `OnMaxTurns: Fail` (lo predeterminado) se lanza `--no-session-persistence` y Claude Code no guarda nada.

## 21. Pruebas

`dotnet test ClaudeCodeLlmService.Tests` no gasta cuota: usa `claude-fake.exe` (proyecto `ClaudeCodeLlmService.FakeClaude`, copiado a la salida de las pruebas), que imita el JSON y el `stream-json` de 2.1.319. El falso apunta lo que vio en cada llamada (argumentos, stdin con su SHA-256, texto del system prompt, configs MCP, directorio, nombres de variables de entorno, si llegó `ANTHROPIC_API_KEY`) como una línea JSON en el fichero de `FAKE_CLAUDE_LOG`, y responde según la marca `[[fake:escenario]]` del prompt o del system prompt (`ClaudeCodeLlmService.FakeClaude/Program.cs`). Con `--include-partial-messages` emite además cada mensaje del asistente como líneas `stream_event` con la forma capturada de 2.1.325. Con `--input-format stream-json` pasa a un modo interactivo (`Interactive.cs`) que habla el protocolo de control como el `claude` real de las sondas, lo justo para probar el proveedor: handshake MCP al arrancar, `system/init` con las herramientas `mcp__<servidor>__<tool>`, las `tools/call` que esperan su respuesta, las líneas `assistant` (cada una con su id y su uso, y el `result` con la suma) y `user`, el `result`, `session_state_changed` con `idle` y salida al cerrarle stdin. Con un `initialize` que trae hooks los registra, contesta como el CLI real con `hooks_applied` y un `account` falso que el proveedor nunca debe registrar (`FAKE_CLAUDE_HOOKS_APPLIED=false` y `FAKE_CLAUDE_INIT_ERROR` simulan los fallos), envía un `hook_callback` por cada matcher que case antes y después de cada herramienta, con la regla de matcher del CLI, y obedece `deny`, `updatedInput`, `updatedToolOutput` y `additionalContext`. `Harness` (`ClaudeCodeLlmService.Tests/Harness.cs`) crea una carpeta temporal por prueba, inyecta una `ANTHROPIC_API_KEY` en el entorno del anfitrión que nunca debe llegar al proceso, y lee el registro del falso.

| Escenario | Qué imita |
|---|---|
| `success`, `echo`, `text:<t>` | respuesta normal; eco del tamaño y hash de stdin; texto fijo |
| `quota`, `auth`, `transient`, `transient-once` | límite de uso, login, 529, 529 que se arregla al segundo intento |
| `maxturns`, `budget` | `error_max_turns`, `error_max_budget_usd` |
| `empty`, `invalid`, `crash`, `timeout`, `slow:<ms>` | texto vacío, salida no JSON, código 3 con stderr, 120 s de espera, latencia |
| `turns:<n>`, `tools` | n idas y vueltas con herramientas; llamada con herramientas dentro del límite |
| `mcpmissing`, `mcpfailed`, `mcpok` | servidor MCP ausente, fallido o conectado en el `init` |
| `ratelimit:<u>` | `rate_limit_event` con esa utilización |
| `resume:<n>[:cli]` | `ResumeForAnswer`: sesión falsa, n rondas hasta que corta el monitor o el CLI, y `--resume` |
| `session`, `ask` | sesión por conversación con coste acumulado; suspensión con `request_user_input` y reanudación con solo la respuesta |
| `toolloop`, `bad-then-text:<t>` | bucle `Tags` con una herramienta `echo`; etiqueta mal formada y luego texto |
| `narrate`, `partial-fail`, `drip` | streaming: narración con un `Read` antes de la respuesta; texto emitido y caída sin `result`; texto largo y lento para cancelar a mitad |
| `sections-batch`, `sections-final` | respuestas para plantillas de un sample del repositorio, reconocidas por el comienzo del prompt |
| `ip-call[:tool][:empty]` | modo en proceso: una llamada (por defecto a la primera herramienta); `:empty` deja vacía la respuesta final |
| `ip-parallel[:force]` | dos llamadas a la vez si la herramienta es de solo lectura o con `:force`; si no, en serie |
| `ip-rounds[:n]` | n llamadas seguidas (2 por defecto), una ronda del framework por llamada; la respuesta final lista lo que vio en cada una |
| `ip-mixed:<ruta>` | un `Read` de serie de esa ruta, ejecutado por el falso y con hooks, y después una llamada a la primera herramienta del framework |
| `ip-hang` | handshake y ninguna respuesta más (timeout) |
| `ip-failfinal` | una ronda de llamadas y después un `result` con error: falla la invocación final del turno |
| `ip-naming` | llama por el nombre sin prefijo si el system prompt no lo lleva, recibe el error de herramienta inexistente y reintenta con el prefijo |
| `ip-runaway[:n]` | n llamadas seguidas (12 por defecto) sin hacer caso de las respuestas |
| `hk-read:<ruta>` | una llamada a `Read` con hooks antes y después, sin servidor en proceso; devuelve lo que vería el modelo |

Los nombres de las pruebas dicen qué contrato garantiza la suite: `ClaudeCodeServiceTests` (argumentos por defecto sin estado, aislados y de solo lectura; entorno mínimo sin clave; system prompt en fichero que se borra; prompts grandes íntegros; rutas con espacios como un solo argumento; clasificación y no repetición de fallos; enfriamiento de cuota; timeout que mata el proceso; concurrencia; tope de turnos; MCP sin conectar; utilización; streaming; caché por forma de llamada; comandos permitidos; reanudación al tope de turnos; sesión por conversación y regla de anclas), `InProcessToolsTests` (modo en proceso: llamada devuelta y continuación sobre el mismo proceso, dos rondas cuyo uso suma el `result`, agrupación de llamadas simultáneas, uso mixto con sus orígenes, caída a llamada nueva, turno inexistente, plazo de inactividad, `Abandon`, negativa tras `tool_choice: none` y su tope, bucle cortado antes de ejecutar, streaming, llamada sin herramientas, opciones explícitas, nombre del servidor, sesión a lo largo de dos turnos, timeout, cancelación, protocolo, servidor no conectado, nombres con prefijo y mal nombrados, esquema sin `type`, clasificación por líneas pertinentes), `HooksTests` (denegar, cambiar la entrada, sustituir la salida, callback que lanza o agota su plazo, sin hooks no cambia nada, hooks con el servidor en proceso durante un turno, respuesta a `initialize` fuera de los logs, `HooksNotApplied`), `AttachmentsTests` (adjuntos: fichero, anuncio en el prompt, borrado, `Read` añadida, tipos, tamaños, nombres saneados, `Reject`, sesión reanudada y huella), `StreamingTests` (fragmentos que suman el contenido, etiqueta partida en `Tags`, `InProcess`, narración como `IsThinking`, fallo antes y después de emitir, cancelación, `Json`, la captura real y el camino de streaming de `BaseLlmStep`), `IsolationTests` (aislamiento efectivo por combinación y el aviso), `WritableDirsTests` (regla, `--add-dir`, `--restricted`, validaciones y `ClaudeCodeWriteRecorder`), `ToolTagsTests` (modo `Tags`), `ToolHintsTests` (párrafo de pistas y `DenyReadPaths`), `ActivityObserverTests` (emparejado de llamadas y observador que lanza), `ClaudeCodeSessionIndexTests` (barrido, índice corrupto, `Forget`), `RealFixtureTests` (parseo de las grabaciones reales de 2.1.319 y clasificación de textos de error), `ToolMcpServerTests` y `FrameworkIntegrationTests` (paso real del framework: fallback, configuración JSON, bucle `Tags`, suspensión con sesión y, en `InProcess`, eventos de herramienta y texto intermedio con un proceso, límite de iteraciones con y sin `onToolLimit`, parada por una herramienta y suspensión sin turnos colgados).

**Pruebas vivas.** Dieciséis pruebas llaman al `claude` real y están omitidas salvo que `AITASK_CLAUDE_CODE_LIVE=1` (`LiveFactAttribute`); gastan cuota (`ClaudeCodeLlmService.Tests/LiveTests.cs`, `LiveSessionProbeTests.cs`, `LiveHooksTests.cs`, `LiveAttachmentsTests.cs`, `LiveStreamingTests.cs`, `LiveIsolationTests.cs`, `LiveWriteTests.cs`):

| Prueba | Qué comprueba | Variables |
|---|---|---|
| `LiveTests.One_minimal_call_...` | una llamada mínima sin herramientas devuelve texto, tokens, coste y modelo | `AITASK_CLAUDE_CODE_CLI` (ruta, por defecto `claude`), `AITASK_CLAUDE_CODE_MODEL` (por defecto `haiku`) |
| `LiveTests.Tags_mode_...` | bucle `Tags` completo con una herramienta del framework | las mismas (modelo por defecto `sonnet`) |
| `LiveTests.InProcess_mode_with_the_real_claude_runs_two_rounds_...` | el bucle real de `BaseLlmStep` con dos herramientas dependientes de valores aleatorios: al menos dos rondas devueltas al framework, sus eventos, un solo proceso y la suma de las invocaciones igual al medidor | `AITASK_CLAUDE_CODE_CLI`, `AITASK_CLAUDE_CODE_LIVE_OUT` (opcional); haiku, 0,03 USD de tope |
| `LiveTests.InProcess_probe_a_parked_...` | sonda, no comprobación: qué hace un `claude` aparcado al que se le cierra stdin | las mismas |
| `LiveTests.InProcess_mode_with_bare_tool_names_...` | con la reescritura activa, la primera llamada lleva el prefijo y no hay llamadas mal nombradas | además `AITASK_CLAUDE_CODE_LIVE_QUALIFY=0` para apagar la reescritura (entonces no se comprueba el nombre) |
| `LiveTests.An_allowed_command_...` | un comando permitido corre con su `Env` y el observador lo ve | además `AITASK_CLAUDE_CODE_SMOKE_EXE` (obligatoria), `_SMOKE_ARGS`, `_SMOKE_ENV` (`NOMBRE=valor` separados por `\|`), `_SMOKE_EXPECT`, `_SMOKE_OUT` |
| `LiveHooksTests.A_post_tool_hook_masks_...` | un `AfterTool` enmascara `SECRET=…` en lo que devuelve `Read`, el modelo contesta `***` y el log no contiene `"account"` | `AITASK_CLAUDE_CODE_CLI`, `AITASK_CLAUDE_CODE_MODEL` (por defecto `haiku`) |
| `LiveSessionProbeTests.E1` | la sesión reanuda y recuerda lo leído por una herramienta | `AITASK_CLAUDE_CODE_PROBE_OUT` (carpeta de salida, fuera del repositorio) |
| `LiveSessionProbeTests.E2` | reanudar al tope de turnos responde y no deja fichero de sesión | ídem |
| `LiveSessionProbeTests.E3_isolation_Safe` / `_Restricted` | el `CLAUDE.md` global del usuario no se cuela | ídem |
| `LiveAttachmentsTests.A_text_attachment_...` / `A_png_attachment_...` | el modelo lee un adjunto de texto y uno PNG con `Read` | `AITASK_CLAUDE_CODE_CLI`, `AITASK_CLAUDE_CODE_SMOKE_OUT` (opcional) |
| `LiveStreamingTests.A_real_answer_of_about_150_words_...` | la respuesta llega en varios fragmentos repartidos en el tiempo que suman el `result` | `AITASK_CLAUDE_CODE_CLI`, `AITASK_CLAUDE_CODE_MODEL` (por defecto `haiku`); 0,03 USD de tope |
| `LiveIsolationTests.Claude_Code_reads_the_add_dirs_...` | en `Native` con `Isolation: Auto`, la carpeta de `AddDirs` se lee y otra no | `AITASK_CLAUDE_CODE_CLI`, `AITASK_CLAUDE_CODE_MODEL` |
| `LiveWriteTests.Claude_Code_writes_a_markdown_file_...` | con `WritableDirs`, escribe en la carpeta y nada fuera, y el registro lista un fichero | las mismas |

Las sondas de sesión usan haiku, 0,05 USD de tope por llamada y ningún reintento.

## 22. Lo comprobado con el `claude` real, por fechas

**2026-11-06 (2.1.319, 3 llamadas pequeñas).** `--safe-mode` no carga los servidores de `--mcp-config` (`init` con `mcp_servers: []`), de ahí que `Auto` use `--restricted` con MCP. Con `--restricted --strict-mcp-config --mcp-config` el servidor del grafo conectó y sus 10 herramientas funcionaron; en ese modo los skills del usuario (19) siguen apareciendo en la sesión, y los 5 plugins que aparecían son, según la sonda de lectura del 2026-11-16, los integrados (`path: builtin`), no los del usuario. `Read` dentro de una carpeta de `--add-dir` funciona. `--max-turns` no sale en `claude --help` pero se acepta. Sobrecarga fija: 794 tokens de entrada en una llamada sin herramientas con `--safe-mode` y un system propio de 60 caracteres; con Read/Grep/Glob y una ida y vuelta de herramientas (2 peticiones) 7.432 tokens de entrada en total; con 15 herramientas (10 MCP) y 2 peticiones, 23.702 (incluye el resultado de `graph_health`; no se separó definición de herramientas y resultado). Latencia: 1,6 s una llamada mínima (API 1,2 s); 2,6 s con 2 llamadas a herramientas en paralelo (haiku); 2,9 s con 6. El stream trae `rate_limit_event` con las ventanas de 5 horas y 7 días.

**2.1.319, haiku (cortes y permisos).** `--max-turns` y `--max-budget-usd` cortan sin texto parcial (sección 15). `DenyReadPaths`: Read denegado y Grep/Glob sin esas rutas. Reglas `Write(<ruta>/**)` denegadas en tres sintaxis de ruta; la causa, aclarada el 2026-11-16, es que una regla `Write` con ruta no casa nunca (sección 11.6).

**2026-11-07 (2.1.319, sonnet).** Modo `Tags`: sección 5.

**2026-11-15 (2.1.325, haiku salvo una llamada sonnet, 14 llamadas, ≈0,065 USD de lista).** Caché incremental en bucle nativo y llamada única con caché apagada o a 5 minutos (sección 13); regla acotada de PowerShell y hueco de comandos integrados (sección 11.5); cortar y reanudar con `--resume` y su efecto en la caché, y `total_cost_usd` acumulado de las reanudaciones sin la ejecución matada (sección 10); stream con `tool_use` y `tool_result` completos y en vivo, eventos `system/permission_denied` y `system/thinking_tokens`, y con subagentes (`tool_use` llamado `Agent`, lanzado en segundo plano, mensajes con `parent_tool_use_id`) dos `init` y dos `result` en el mismo proceso, el primero prematuro. El razonamiento no es observable: los bloques `thinking` llegan vacíos. Utilización vista: 5 horas entre 0,43 y 0,49, 7 días entre 0,52 y 0,53.

**2026-11-16 (2.1.325, haiku, 5 llamadas, ≈0,0018 USD, `LiveSessionProbeTests`).** Sesión por conversación reanudando entre turnos con historial compactado y coste por diferencia (sección 9); reanudar al tope de turnos por el `error_max_turns` del CLI, con 2 de 3 claves y fichero de sesión borrado (sección 10); con `Isolation: Restricted` el `CLAUDE.md` global del usuario no se cuela (respuesta NO con 3.348 tokens de entrada, frente a NO con 3.491 en `Safe`).

**2026-11-16 (2.1.325, haiku, sonda del protocolo de control y pruebas vivas del modo en proceso).** Sección 6.13: las formas del protocolo y, con el diseño vigente, la prueba de dos rondas sobre un proceso y la sonda del proceso aparcado.

**2026-11-16 (2.1.325, haiku, sonda de hooks, 7 ejecuciones, 0,0025 USD, y `LiveHooksTests`).** Sección 7: registro por `initialize` con `--restricted` y `--safe-mode`, `PreToolUse` con `deny` y `updatedInput`, `PostToolUse` con `updatedToolOutput` sobre `Read` y sobre herramientas en proceso, la regla del matcher, `UserPromptSubmit`, `Stop` que obliga a seguir, y respuesta de error y plazo agotado de un callback.

**2026-11-16 (2.1.325, haiku, sondas de aislamiento y escritura con un script propio, 10 llamadas, ≈0,015 USD, más `LiveWriteTests`).** Sección 11: con `--safe-mode` las reglas permanentes del usuario siguen aplicando y `Read`, `Grep`, `Glob`, `Write` y `Edit` alcanzaron carpetas fuera del directorio de trabajo y de las `--add-dir`; con `--restricted` se denegaron. La regla `Edit(//ruta/**)` gobierna `Write` y `Edit`; `acceptEdits` hace escribibles todas las `--add-dir`; una regla de denegación gana a la de permitir y al `allow` de un hook.

**2026-11-16 (2.1.325, haiku, `LiveAttachmentsTests` y `LiveStreamingTests`).** Adjuntos de texto y PNG leídos con `Read` (sección 4.1); forma de los eventos parciales y texto en 42 fragmentos que suman el `result` (sección 17).

**2026-11-16, medida real del relleno de la wiki.** Sample `CodebaseAnalysis`, rol de relleno en sonnet, las mismas 4 páginas en todas las ejecuciones, concurrencia 1. La ejecución `Tags` sin sesión es del día anterior; las demás, del 2026-11-16 (`Native` con `Read,Grep,Glob` y un ejecutable del grafo en `AllowedCommands`; `Tags` con `SessionMode: Conversation`; `InProcess` con las 6 herramientas del paso, sin herramientas de serie, `isolation Safe`, sin tope de turnos y sesión por conversación: antes de la reescritura de nombres en I, con ella en I2, y con el diseño vigente en I3).

| | `Tags` sin sesión (día anterior) | `Native` | `Tags` + `SessionMode: Conversation` | `InProcess` I | `InProcess` I2 | `InProcess` I3 (diseño vigente) |
|---|---|---|---|---|---|---|
| Coste de lista USD | 2,348 | 0,669 (−72 %) | 1,051 (−55 %) | 0,679 (−71 %) | 0,670 (−71 %) | 0,694 (−70 %) |
| Llamadas a `claude` | 18 | 4 (28 turnos) | 16 (4 nuevas + 12 reanudadas) | 4 (45 turnos) | 4 (36 turnos) | 4 procesos, 35 invocaciones del proveedor |
| Tokens escritos en caché | 380.813 | 83.403 | 128.802 | 95.410 | 95.882 | 94.165 |
| Consultas a herramientas | 59 | 24 | 49 | 27 servidas (más 14 rechazadas sin prefijo) | 31 servidas (más 1 rechazada sin prefijo) | 31, ejecutadas por el bucle del paso (ninguna sin prefijo) |
| Consultas al grafo | 12 | 0 | 8 | 2 | 2 | 1 |
| Afirmaciones (bajadas a estimación) | 72 (13) | 70 (9) | 80 (8) | 64 (13) | 61 (10) | 69 (11) |
| Tiempo (s) | 526 | 248 | 528 | 223 | 217 | 233 |

**I3 es la única ejecución que mide el diseño vigente del modo en proceso**, en el que cada llamada vuelve al bucle de `BaseLlmStep` y la siguiente invocación entrega el resultado al mismo proceso (sección 6); I e I2 son del diseño anterior, en el que el propio proveedor hacía ejecutar las herramientas dentro de una sola invocación del paso. Las cifras tienen además cuatro salvedades. Hay **una sola ejecución por modo**, de modo que las diferencias de calidad (afirmaciones) no se distinguen del ruido: un intento descartado de `InProcess` dio 63 (9), y las diferencias entre I, I2 e I3 tampoco son distinguibles. Existe un **sesgo de partida**: la ejecución `Tags` sin sesión rellenó el cuerpo determinista de cada página y las demás partieron del contenido que dejó ella, así que la comparación limpia es entre las del 2026-11-16. La ejecución **`Native` no consultó el grafo** que tenía permitido, y parte de su ahorro es haber investigado menos. En **I el modelo llamó 14 veces sin prefijo**, antes de que existiera la reescritura de nombres (sección 6.6), y el contador de consultas del relleno las sumaba a las 27 servidas (41 en su informe); en I2 quedó una y en I3 ninguna. Con esos límites, I3 cuesta un 3,7 % más que `Native` y un 3,5 % más que I2, diferencias dentro del ruido de una ejecución, y frente a `Tags` con sesión cuesta un 34 % menos en un 56 % menos de tiempo, usando las herramientas del framework con todos sus controles. En I3 ningún turno se acercó al tope de 30 iteraciones del paso (como mucho, 10 herramientas por página) y no hubo continuaciones que no casaran, turnos abandonados, plazos de inactividad ni reintentos. El log a nivel Information no permite comprobar que las invocaciones intermedias informen coste 0; sí que la suma de los costes por página coincide con el total del informe del relleno. El sample sigue con `SessionMode: Conversation` en sus roles `Tags`.

## 23. Limitaciones conocidas

- **Aislamiento con `Safe` o `None` puestos a mano**: con herramientas de fichero, las reglas permanentes del usuario deciden y Claude Code puede leer o escribir fuera de las carpetas indicadas; el servicio solo avisa (sección 11.1).
- **Bucle nativo observable pero no intervenible desde el framework**: en `Native` el observador ve cada llamada y su resultado, pero el limitador, el detector de repeticiones, el ledger `[Rn]`, las exclusiones y el enmascarado de secretos del framework no se aplican a lo que lee Claude Code; las exclusiones se trasladan a mano con `DenyReadPaths`, y el enmascarado se puede hacer con un hook `PostToolUse` (sección 7), que es código del anfitrión y no la política del framework. `InProcess` resuelve esto para las herramientas del framework, no para las de serie.
- **Turno vivo de `InProcess`**: un proceso por conversación sigue vivo mientras el framework ejecuta sus herramientas y hasta que vuelve o vence `InProcessIdleTimeoutSeconds`; el anfitrión que sabe que el paso no volverá debe llamar a `ClaudeCodeLiveTurns.Abandon`. La muerte abrupta del proceso .NET no está cubierta, porque no hay Job Object (sección 6.3), y los hooks y el observador son los de la primera invocación.
- **Llamadas de una en una en `InProcess`**, porque `ToolDefinition` no dice qué herramientas solo leen (sección 6.7).
- **Sin texto parcial**: un corte por `MaxTurns` (sin `ResumeForAnswer`), por presupuesto, por timeout o por las negativas agotadas del modo en proceso pierde lo gastado.
- **Streaming**: con herramientas propias de Claude Code la respuesta llega en el fragmento final y no en vivo; un fallo después de emitir texto no se reintenta; el paso pone el precio de su catálogo en lugar del coste de lista, y `BaseLlmStep` pierde el indicador de reintento del proveedor, lo que es del framework (sección 17). El razonamiento no es observable, por límite de `claude`.
- **Adjuntos**: una ida y vuelta más por adjunto, solo los tipos de la sección 4.1, y sin anunciar en un mensaje que llega a mitad de un turno vivo.
- **Escritura**: solo texto, sin control de contenido ni tamaño, y carpetas sin espacios (sección 11.6).
- **Hueco de comandos integrados** de PowerShell con `AllowedCommands`, y rutas con espacios rechazadas (sección 11.5).
- **Sesión por conversación**: candado solo en proceso, ramas paralelas incompatibles, sesión que crece con todo el tráfico de herramientas, system prompt que debe ser estable, y buena parte de su comportamiento probado solo con el CLI falso (sección 9).
- **Coste**: precio de lista, no consumo de suscripción; infravalorado en `ResumeForAnswer` (sección 16).
- **Fallbacks del rol**: un rol con `Fallbacks` en la configuración base pasa a ese proveedor al fallar; en un overlay que mueva el rol a este proveedor hay que reemplazar también `Fallbacks:0`, porque un array de `IConfiguration` no se vacía, se sobrescribe por índice.
- **No comprobado**: efecto de la caché en la cuota, `PassMaxTokens`, `--max-budget-usd` en reanudaciones, `DenyReadPaths` frente a `Get-Content`, `--safe-mode` con comandos, `Grep` fuera de las carpetas con `--restricted`, los eventos de hook no probados (sección 7), `Tags` e `InProcess` en streaming con el `claude` real, PDF como adjunto, y lo listado en las secciones 6.13, 11.1 y 11.6.

## 24. Puntos dudosos del código

Comportamientos que el código tiene hoy y que conviene revisar; se documentan como son, sin corregirlos.

- **`ToolNameHints` sin herramientas**: la tabla de equivalencias se añade aunque la llamada no tenga herramientas, también en `Tags` (`ClaudeCodeHints.Paragraph`); las demás partes del párrafo sí exigen herramientas, y ninguna cuenta la `Read` de los adjuntos.
- **Observador en `Tags`**: la documentación de `ClaudeCodeActivity` dice que solo hay actividad con `Stream` y `Native` o `InProcess`, pero el monitor recibe el observador con cualquier `ToolMode` y llama a `OnAssistantText` en `Tags` (`AttemptAsync`); con adjuntos, además, `Tags` tiene `Read` y su actividad.
- **Ventana de contexto con alias**: cada llamada guarda `ContextTokens` bajo el alias pedido (`sonnet`) y la ventana informada bajo el id completo que devuelve el CLI (`InvokeCoreAsync`, `Interpret`); `GetMaxContextTokens("sonnet")` devuelve por tanto `ContextTokens`, no la ventana informada. Sin modelo, o con uno que no se ha visto, devuelve la constante `DefaultContextTokens` (200.000), como ya dice el comentario del método.
- **Índice con retención 0**: con `SessionRetentionHours: 0` las sesiones no se indexan; `ClaudeCodeSessions.Forget` borra entonces con el `CLAUDE_CONFIG_DIR` del anfitrión, no con el de `Env` del rol.
- **Comentario de `ClaudeCodeIndexedSession.Created`**: dice «cuando la primera llamada tuvo éxito», pero la sesión se indexa también tras una llamada fallida y en cada pausa de un turno vivo (`RecordSession`).
- **Sobrecarga fija**: el comentario de `IsolationMode.Safe` dice 792 tokens; la medida de la sección 22, 794.

## 25. No implementado

Lo que sigue no existe en el código; cada punto remite a donde se explica.

- **Adjuntos como bloques de contenido** en la entrada `stream-json`, sin pasar por fichero ni por `Read` (sección 4.1).
- **Veto por llamada** con `can_use_tool` y `--permission-prompt-tool stdio`: la sonda del 2026-11-16 comprobó que el CLI pide permiso por esa vía para una herramienta sin regla y respeta un `deny` (el modelo recibe el mensaje como `is_error` y no hay `tools/call`); la respuesta `allow` no se probó. Hoy esas peticiones se contestan con error (sección 6.8) y `--permission-prompt-tool` se rechaza en `ExtraArgs`; para denegar llamadas de Claude Code está el hook `PreToolUse` (sección 7).
- **`OnMaxTurns: ResumeForAnswer` en `InProcess`** (sección 6.12).
- **Protección ante la muerte abrupta del anfitrión** para los procesos aparcados de `InProcess`: no hay Job Object de Windows con `KILL_ON_JOB_CLOSE` (sección 6.3).
- **Anotación `readOnlyHint`** de las herramientas del framework, que exigiría ese dato en `ToolDefinition` (sección 6.7).
- **Coste de lista en streaming**: `LlmStreamChunk` no tiene campo de coste y el paso no recibe el `total_cost_usd` (sección 17); honrar el `IsRetriable` de una `LlmProviderException` interna también es cambio del framework.
