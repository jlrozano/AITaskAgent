# enrichActivityAfter

Añade etiquetas a la traza OpenTelemetry del step (su *span*) **después de ejecutarlo**, con el resultado final.

## Cuándo y en qué orden

- Una vez por ejecución del step, al terminar: después del último intento, de la validación y de `onFinalize`. No se llama si el step termina con una excepción (por ejemplo, si `onFinalize` lanza): el motor publica entonces un evento de fin sin enriquecer.
- Es síncrono: el step espera a que termine.

## Parámetros

| Miembro | Tipo (C#) | En JS | Acceso | Qué es |
|---|---|---|---|---|
| `Step` | `StepBase` | `step.name` | lectura | El step. |
| `Activity` | `Activity?` | `activity` (`traceId`, `spanId`, `parentSpanId`, `operationName`) | lectura | El *span* del step (`SetTag` en C#); `null` si nadie escucha las trazas. |
| — | — | `displayName` | **escritura** | Solo en JS: el nombre visible del *span*. |
| — | — | `tags` | **escritura** | Solo en JS: las etiquetas del *span* como objeto; lo que cambies se aplica con `SetTag` al terminar. |
| `Input` | `IStepResult?` | `input` | lectura | Siempre `null` aquí. |
| `Result` | `IStepResult?` | `result` | lectura | El resultado final del step (en JS, su valor; `null` si terminó en error). |
| `Context` | `PipelineContext` | `vars` | lectura (sus variables, escritura) | El estado del run. |

No devuelve nada. Las reglas de `tags` son las de `enrichActivityBefore`.

## Si el hook falla

Se registra en el log y se ignora, también en JavaScript.

## Ejemplo en C#

```csharp
[Hook(Description = "Etiqueta si hubo error")]
public static void Pedido_EnrichActivityAfter(EnrichActivityArgs args)
{
    args.Activity?.SetTag("pedido.error", args.Result?.HasError == true);
}
```

## Ejemplo en JavaScript

```javascript
exports.etiquetarResultado = function (args) {
  args.tags['pedido.error'] = args.result === null;
  if (args.result && args.result.total !== undefined) args.tags['pedido.total'] = args.result.total;
};
```
