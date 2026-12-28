# enrichStarted

Transforma el **evento de inicio** del step (el que ven la interfaz y los suscriptores de eventos) antes de publicarlo.

## Cuándo y en qué orden

- Una vez por ejecución del step, al empezar. Los reintentos publican su propio evento de inicio sin pasar por este hook.
- Es síncrono: en C# **devuelve** el evento a publicar; en JavaScript cambia sus campos de escritura y el motor rehace el evento con ellos.

## Parámetros

| Miembro | Tipo (C#) | En JS | Acceso | Qué es |
|---|---|---|---|---|
| `Step` | `StepBase` | `step.name` | lectura | El step. |
| `BaseEvent` | `StepStartedEvent` | `event` (`eventType`, `stepName`, `stepPath`, `correlationId`, `timestamp`, `attemptNumber`) | lectura | El evento que se publicaría, ya enriquecido por el propio step. |
| — | — | `additionalData` | **escritura** | Solo en JS: los datos adicionales del evento, un objeto o `null`. Una entrada que no cambies conserva su valor original; poner una a `null` la quita. |
| — | — | `suppressFromUser` | **escritura** | Solo en JS: `true` oculta el evento al usuario final (solo queda en el log). |
| `Input` | `IStepResult` | `input` | lectura | La entrada del step (en JS, su valor). |
| `Context` | `PipelineContext` | `vars` | lectura (sus variables, escritura) | El estado del run. |

En C# devuelve el evento a publicar: `args.BaseEvent` u otro (por ejemplo `args.BaseEvent with { … }`); `null` publica `BaseEvent`. En JavaScript la función no devuelve nada: si no tocas nada se publica `BaseEvent`; si cambias `additionalData` o `suppressFromUser`, se publica `BaseEvent` con esos campos cambiados (el resto, igual).

## Si el hook falla

Se registra en el log y se publica `BaseEvent`. En JavaScript igual: un error, un límite superado o una escritura que no encaja (`args.suppressFromUser = 'sí'`) se registran y se publica el evento sin cambios.

## Ejemplo en C#

```csharp
using AITaskAgent.Observability.Events;

[Hook(Description = "Añade el cliente al evento de inicio")]
public static StepStartedEvent Pedido_EnrichStarted(EnrichStartedArgs args)
    => args.BaseEvent with
    {
        AdditionalData = new Dictionary<string, object>(args.BaseEvent.AdditionalData ?? []) { ["cliente"] = "ACME" },
    };
```

## Ejemplo en JavaScript

```javascript
exports.inicioConCliente = function (args) {
  args.additionalData = args.additionalData || {};
  args.additionalData.cliente = args.vars.cliente;
};
```
