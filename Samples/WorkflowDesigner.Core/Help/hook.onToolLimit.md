# onToolLimit

Decide qué hacer cuando el **bucle de herramientas** del step LLM termina sin una respuesta del modelo: porque se alcanzó `maxToolIterations` o porque el detector de repeticiones (o una herramienta) cortó el bucle.

## Cuándo y en qué orden

- Dentro del intento, cuando el bucle termina sin respuesta; antes de `parseResponse`.
- Sin hook: el límite de iteraciones es un error y el corte se toma como respuesta.

## Parámetros

| Miembro | Tipo (C#) | En JS | Acceso | Qué es |
|---|---|---|---|---|
| `Step` | `BaseLlmStep` | `step.name` | lectura | El step LLM. |
| `Context` | `PipelineContext` | `vars` | lectura (sus variables, escritura) | El estado del run. |
| `Reason` | `ToolLimitReason` | `reason` (`'IterationLimit'` o `'LoopCut'`) | lectura | Por qué terminó. |
| `Message` | `string` | `message` | lectura | El texto del límite o del corte. |
| `MaxToolIterations` | `int` | `maxToolIterations` | lectura | El límite del step. |
| — | — | `finalAnswerPrompt` | **escritura** | Solo en JS: un texto pide una respuesta final; `null` mantiene el comportamiento de siempre. |

En C# el hook **devuelve** su decisión:

- `ToolLimitDecision.Fail`: lo de siempre.
- `ToolLimitDecision.FinalAnswer(prompt)`: añade `prompt` como mensaje de usuario y pide al modelo una respuesta final sin herramientas.

En JavaScript la función no devuelve nada: escribe `args.finalAnswerPrompt` (es lo mismo que `FinalAnswer`) o lo deja en `null` (`Fail`).

## Si el hook falla

El step termina en error sin reintentar.

## Ejemplo en C#

```csharp
using AITaskAgent.LLM.Steps;

[Hook(Description = "Pide una respuesta con lo consultado")]
public static Task<ToolLimitDecision> Auditor_OnToolLimit(ToolLimitArgs args)
    => Task.FromResult(ToolLimitDecision.FinalAnswer("Responde ya con lo que has consultado."));
```

## Ejemplo en JavaScript

```javascript
exports.respuestaFinal = function (args) {
  if (args.reason === 'IterationLimit') {
    args.finalAnswerPrompt = 'Responde ya con lo que has consultado.';
  }
};
```
