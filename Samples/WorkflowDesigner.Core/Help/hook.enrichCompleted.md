# enrichCompleted

Transforma el **evento de fin** del step antes de publicarlo.

## Cuándo y en qué orden

- Una vez por ejecución del step, al terminar, después de `onFinalize` y `enrichActivityAfter`. No se llama si el step termina con una excepción (por ejemplo, si `onFinalize` lanza): el motor publica entonces un evento de fin sin enriquecer.
- Es síncrono: en C# **devuelve** el evento a publicar; en JavaScript cambia sus campos de escritura y el motor rehace el evento con ellos.

## Parámetros

| Miembro | Tipo (C#) | En JS | Acceso | Qué es |
|---|---|---|---|---|
| `Step` | `StepBase` | `step.name` | lectura | El step. |
| `BaseEvent` | `IStepCompletedEvent` | `event` (`eventType`, `stepName`, `stepPath`, `correlationId`, `timestamp`, `success`, `durationMs`, `errorMessage`) | lectura | El evento que se publicaría. |
| — | — | `additionalData` | **escritura** | Solo en JS: los datos adicionales del evento. Una entrada que no cambies conserva su valor original. |
| — | — | `suppressFromUser` | **escritura** | Solo en JS: `true` oculta el evento al usuario final. |
| `Result` | `IStepResult` | `result`, `hasError` | lectura | El resultado final (en JS, su valor, `null` si terminó en error, y `hasError`). |
| `Context` | `PipelineContext` | `vars` | lectura (sus variables, escritura) | El estado del run. |

En C# devuelve el evento a publicar; `null` publica `BaseEvent`. En JavaScript no devuelve nada: se publica `BaseEvent` con lo que hayas cambiado.

**Limitación:** el motor solo sabe rehacer su propio evento de fin (`StepCompletedEvent`), que es el que publican todos sus steps. Si un step de un host publica otro tipo de evento de fin, en JavaScript sus campos se pueden leer pero no cambiar: escribirlos hace fallar el hook (y, como en todo `enrich*`, se registra y se publica el evento sin cambios).

## Si el hook falla

Se registra en el log y se publica `BaseEvent`, también en JavaScript.

## Ejemplo en C#

```csharp
using AITaskAgent.Observability.Events;

[Hook(Description = "Marca el evento de fin")]
public static IStepCompletedEvent Pedido_EnrichCompleted(EnrichCompletedArgs args)
{
    if (args.BaseEvent is StepCompletedEvent completed)
    {
        return completed with { AdditionalData = new(completed.AdditionalData) { ["revisado"] = true } };
    }

    return args.BaseEvent;
}
```

## Ejemplo en JavaScript

```javascript
exports.finConResumen = function (args) {
  args.additionalData.revisado = true;
  if (!args.hasError && args.result && args.result.total !== undefined) args.additionalData.total = args.result.total;
};
```
