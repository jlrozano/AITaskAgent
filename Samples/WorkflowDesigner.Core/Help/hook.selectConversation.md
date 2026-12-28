# selectConversation

Decide **qué conversación usa** el step LLM en la ronda: la **compartida** del contexto (el historial de los steps anteriores, que además guarda el turno de este) o una **conversación nueva y vacía** (el step responde solo con su mensaje de sistema y el de usuario, sin historial).

## Qué decide y con qué valor por defecto

El step calcula primero su propia elección y la deja en `args.UseHistory` (`args.useHistory` en JavaScript); el hook la cambia o la deja:

- `LlmStep` del YAML: el valor de su propiedad `useConversationHistory` (por defecto `true`).
- Un step LLM escrito en C# que no decide nada: `true`.
- Un step que siempre trabaja sin historial (`StatelessTemplateLlmStep`): `false`.

Con `true` el step usa la conversación del contexto; con `false`, una conversación nueva con el mismo límite de tokens y el mismo contador que el historial (la misma que usa un `LlmStep` con `useConversationHistory: false`). Si el hook deja el valor como estaba, el step sigue con lo que eligió él.

## Cuándo y en qué orden

- En el **primer intento de cada ronda**, antes de todo lo demás del step: después de elegir el step su conversación y antes de marcar el punto de vuelta de la ronda, de `onConversationCreated`, de `buildUserMessage`/`buildSystemMessage` y de `configureRequest`.
- Los reintentos de la misma ronda (respuesta mal formada, validador que rechaza) **no** lo repiten: siguen en la conversación elegida.
- Tampoco se llama en un turno que se reanuda tras una suspensión: sigue en la conversación que ya tenía.
- **Se repite** si un fallo del proveedor hace que el step cambie al proveedor de respaldo (*fallback*): esa ronda empieza de nuevo y vuelve a preguntar. Por eso el hook tiene que ser **idempotente**: decide con la entrada, el historial y las variables, nunca con un contador propio. La conversación de la ronda fallida ya se ha devuelto a su estado anterior cuando el hook vuelve a correr.
- Se ejecuta en todos los steps LLM, también en los que cambian por código cómo eligen la conversación: lo llama el propio motor justo después de esa elección, no la elección.

## Parámetros

| Miembro | Tipo (C#) | En JS | Acceso | Qué es |
|---|---|---|---|---|
| `Step` | `BaseLlmStep` | `step.name` | lectura | El step LLM. |
| `Input` | `IStepResult` | `input` | lectura | La entrada del step (en JS, su valor como JSON). |
| `Context` | `PipelineContext` | `vars` | lectura (sus variables, escritura) | El estado del run. |
| `History` | `IReadOnlyList<Message>` | `history` | lectura | Los mensajes de la conversación del contexto, como datos: `role` (`user`, `assistant`, `tool`, `system`), `content` y, si los hay, `name`, `toolCallId` y `toolCalls` (`id`, `name`, `arguments`). |
| `Attempt` | `int` | `attempt` | lectura | Siempre 1 (primer intento de la ronda). |
| `CancellationToken` | `CancellationToken` | — | lectura | Se cancela con el run o al vencer el *timeout* del step. |
| `UseHistory` | `bool` | `useHistory` | **escritura** | `true`: la conversación del contexto; `false`: una nueva y vacía. Llega con la elección del step. |

No devuelve nada: la decisión es lo que quede en `UseHistory`.

## Si el hook falla

El step termina en error **sin reintentar** y sin cambiar de proveedor (`StepHookException`, que nombra el hook y el step). No se llama al modelo y el historial queda como estaba. En JavaScript, además: escribir un miembro de solo lectura (`args.history.push(…)`) lanza `TypeError`, y `args.useHistory` solo admite `true` o `false`.

## Ejemplo en C#

Usar el historial solo si la entrada lleva `followUp`:

```csharp
using AITaskAgent.LLM.Steps;

[Hook(Description = "Historial solo en las preguntas de seguimiento")]
public static Task Pedido_SelectConversation(SelectConversationArgs args)
{
    args.UseHistory = args.Input.Value is JObject input && input.Value<bool?>("followUp") == true;
    return Task.CompletedTask;
}
```

## Ejemplo en JavaScript

```javascript
exports.elegirConversacion = function (args) {
  // Seguimiento: con historial (si lo hay). Pregunta nueva: conversación vacía.
  args.useHistory = !!args.input.followUp && args.history.length > 0;
};
```

Otro uso: empezar de cero cuando el historial ya es largo.

```javascript
exports.historialCorto = function (args) {
  if (args.history.length > 40) args.useHistory = false;
};
```
