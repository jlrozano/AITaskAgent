# enrichActivityBefore

Añade etiquetas a la traza OpenTelemetry del step (su *span*) **antes de ejecutarlo**.

## Cuándo y en qué orden

- Una vez por ejecución del step, al empezar, antes del *timeout* y del bucle de reintentos.
- Es síncrono: el step espera a que termine.

## Parámetros

| Miembro | Tipo (C#) | En JS | Acceso | Qué es |
|---|---|---|---|---|
| `Step` | `StepBase` | `step.name` | lectura | El step. |
| `Activity` | `Activity?` | `activity` (`traceId`, `spanId`, `parentSpanId`, `operationName`) | lectura | El *span* del step. En C# se le añaden etiquetas con `SetTag`; en JS sus identificadores son solo lectura. `null` si nadie escucha las trazas. |
| — | — | `displayName` | **escritura** | Solo en JS: el nombre visible del *span* (`null` o vacío = su nombre de operación). |
| — | — | `tags` | **escritura** | Solo en JS: las etiquetas del *span* como objeto `{ nombre: valor }`. Añade, cambia o borra (`delete args.tags.x`) y al terminar se aplica con `SetTag`. |
| `Input` | `IStepResult?` | `input` | lectura | La entrada del step (en JS, su valor como JSON). |
| `Result` | `IStepResult?` | `result` | lectura | Siempre `null` aquí (es de `enrichActivityAfter`). |
| `Context` | `PipelineContext` | `vars` | lectura (sus variables, escritura) | El estado del run. |

No devuelve nada.

En `tags`, un valor que no cambies conserva su tipo original; uno nuevo o cambiado se guarda como número, texto o booleano, y un objeto o una lista como su texto JSON. Sin *span* (`activity` es `null`), `tags` llega vacío y lo que escribas no tiene efecto.

## Si el hook falla

La excepción se registra en el log y **se ignora**: la observabilidad nunca hace fallar un step. En JavaScript es lo mismo: un error, un límite superado o un proceso de scripts que muere se registran y el step sigue.

## Ejemplo en C#

```csharp
[Hook(Description = "Etiqueta el cliente en la traza")]
public static void Pedido_EnrichActivityBefore(EnrichActivityArgs args)
{
    args.Activity?.SetTag("pedido.cliente", args.Context.Metadata.GetValueOrDefault("cliente"));
}
```

## Ejemplo en JavaScript

```javascript
exports.etiquetarCliente = function (args) {
  args.tags['pedido.cliente'] = args.vars.cliente;
  args.tags['pedido.lineas'] = args.input.lineas ? args.input.lineas.length : 0;
};
```

El slot es síncrono, así que la llamada espera al proceso de scripts como mucho el tiempo de la llamada (`TimeoutMs`) más un margen; si no responde, el hook falla (y, como cualquier fallo de este slot, se ignora).
