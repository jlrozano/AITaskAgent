# parseResponse

Convierte la **respuesta del modelo** en el resultado del step. El step ya ha hecho su parseo (texto, o JSON del tipo o schema de salida) y te deja el resultado en `Result` (o el motivo del fallo en `Error`): cámbialos o déjalos.

## Cuándo y en qué orden

- En **cada intento**, una vez, con la respuesta final del bucle de herramientas (después de `onToolLimit` si el bucle de herramientas se agotó).
- Va antes de `postProcess` y de la validación.

## Parámetros

| Miembro | Tipo (C#) | En JS | Acceso | Qué es |
|---|---|---|---|---|
| `Step` | `BaseLlmStep` | `step.name` | lectura | El step LLM. |
| `Response` | `LlmResult` | `response` (`content`, `finishReason`, `model`, `tokensUsed`) | lectura | La respuesta del proveedor. |
| `Context` | `PipelineContext` | `vars` | lectura (sus variables, escritura) | El estado del run. |
| `Result` | `IStepResult?` | `result` | **escritura** | Lo que dio el parseo integrado; `null` si falló. En JS es su **valor**: al asignarlo se construye un resultado del tipo del step, con las métricas de la respuesta. |
| `Error` | `string?` | `error` | **escritura** | Por qué la respuesta no vale. `null` si el parseo fue bien. |

- Con `Error` con texto, o con `Result` en `null`, el intento termina en error **recuperable**: el step reintenta con ese mensaje (el modelo lo recibe para corregirse) si le quedan intentos.
- Si dejas los dos como están, sigue el parseo integrado.

## Si el hook falla

Una excepción (o un error en JS) termina el step en error **sin reintentar**.

## Ejemplo en C#

```csharp
using AITaskAgent.LLM.Steps;

[Hook(Description = "Rechaza respuestas sin referencia")]
public static Task Pedido_ParseResponse(ParseResponseArgs args)
{
    if (!args.Response.Content.Contains("REF-", StringComparison.Ordinal))
    {
        args.Result = null;
        args.Error = "La respuesta debe incluir la referencia del pedido (REF-...).";
    }

    return Task.CompletedTask;
}
```

## Ejemplo en JavaScript

```javascript
exports.conReferencia = function (args) {
  if (args.response.content.indexOf('REF-') < 0) {
    args.result = null;
    args.error = 'La respuesta debe incluir la referencia del pedido (REF-...).';
  }
};
```
