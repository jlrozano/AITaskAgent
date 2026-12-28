# configureRequest

Ajusta la **petición al modelo** (modelo, temperatura, opciones del proveedor…) justo antes de enviarla, antes de que el step aplique el formato de respuesta JSON.

## Cuándo y en qué orden

- Al construir la petición: en el primer intento de cada ronda (otra vez tras un cambio de proveedor), después de `selectConversation`, `buildSystemMessage` y `buildUserMessage`.
- Es síncrono: en C# **devuelve** la petición; en JavaScript cambia sus campos de escritura y el motor construye la petición nueva con ellos.

## Parámetros

| Miembro | Tipo (C#) | En JS | Acceso | Qué es |
|---|---|---|---|---|
| `Step` | `BaseLlmStep` | `step.name` | lectura | El step LLM. |
| `Request` | `LlmRequest` | — | lectura (el objeto se puede modificar) | La petición ya construida: modelo, conversación, opciones. |
| — | — | `messages` | lectura | Solo en JS: los mensajes de la conversación de la petición (`role`, `content` y, si los hay, `name`, `toolCallId`, `toolCalls`), ya con el mensaje de usuario de este step. |
| — | — | `tools` | lectura | Solo en JS: los nombres de las herramientas que se ofrecen al modelo. |
| — | — | `options` | **escritura** | Solo en JS: todas las opciones del proveedor como objeto (también `Temperature`, `MaxTokens`… tal como están guardadas). Lo que dejes sustituye a las opciones. |
| — | — | `model` | **escritura** | Solo en JS: el modelo (no puede quedar vacío). |
| — | — | `systemPrompt` | **escritura** | Solo en JS: el mensaje de sistema (`null` = ninguno). |
| — | — | `temperature`, `topP`, `maxTokens` | **escritura** | Solo en JS: números o `null` (quita el valor). |
| `Context` | `PipelineContext` | `vars` | lectura (sus variables, escritura) | El estado del run. |

En C# devuelve la petición a enviar: `args.Request` (modificada) u otra; `null` deja `args.Request`. En JavaScript no devuelve nada: los cambios se aplican en este orden, cada uno sobre una copia de la petición (la original no se toca): primero `options`, luego `model`, `systemPrompt`, `temperature`, `topP` y `maxTokens`. Como estos últimos también viven en las opciones, **ganan** sobre lo que escribas en `args.options` con el mismo nombre.

## Si el hook falla

El step termina en error sin reintentar (`StepHookException`). En JavaScript igual: un error, un límite superado, el proceso de scripts que muere o una escritura que no encaja (`args.temperature = 'alta'`, un `args.model` vacío).

## Ejemplo en C#

```csharp
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Steps;

[Hook(Description = "Fuerza el uso de herramientas")]
public static LlmRequest Pedido_ConfigureRequest(ConfigureRequestArgs args)
{
    args.Request.Options["tool_choice"] = "required";
    return args.Request;
}
```

## Ejemplo en JavaScript

```javascript
exports.ajustarPeticion = function (args) {
  args.options.tool_choice = 'required';
  if (args.messages.length > 20) args.temperature = 0.2;
};
```

El slot es síncrono, así que la llamada espera al proceso de scripts como mucho el tiempo de la llamada (`TimeoutMs`) más un margen; si no responde, el hook falla y el step termina en error.
