# Validador de resultado (`resultValidators:`)

Comprueba el **contrato de la respuesta**: que el valor tiene la forma que se espera. Va antes que los validadores del step. `schema:<Nombre>` valida contra un schema del paquete sin escribir código.

## Cuándo y en qué orden

- En cada intento que terminó sin error, después de `postProcess` y del `outputSchema`, antes de `validators`.
- En el orden de la lista; el primero que rechaza decide.

## Parámetros

| Miembro | Tipo (C#) | En JS | Acceso | Qué es |
|---|---|---|---|---|
| `Result` | `IStepResult` | `result` | lectura | El resultado a validar. En JS, su valor. |
| `Context` | `PipelineContext` | `vars` | lectura (sus variables, escritura) | El estado del run. |
| `CancellationToken` | `CancellationToken` | — | lectura | Nunca se cancela (vale `CancellationToken.None`): cancelar el run no llega a un validador de resultado. Una comprobación lenta va en un validador del step (`validators`), que sí recibe el token del step. |
| `Value` | `object?` | — | lectura | Atajo de `Result.Value`. |
| `As<T>()` | `T?` | — | método | El valor convertido a `T`. |

No recibe el step: un validador de resultado solo mira el valor.

## Qué devuelve

Lo mismo que un validador del step: `(true, null)` / `(false, "motivo")` en C#; `true`, `false`, un texto o `{ isValid, error }` en JavaScript. Un rechazo hace reintentar el step.

## Si el validador falla

Una excepción (o un error en JS) termina el step en error sin reintentar.

## Ejemplo en C#

```csharp
[ResultValidator(Description = "Hay al menos una línea")]
public static Task<(bool IsValid, string? Error)> ConLineas(ResultValidateArgs args)
    => Task.FromResult<(bool, string?)>(args.As<JObject>()?["lineas"] is JArray { Count: > 0 }
        ? (true, null)
        : (false, "El pedido no tiene líneas."));
```

## Ejemplo en JavaScript

```javascript
exports.conLineas = function (args) {
  return Array.isArray(args.result.lineas) && args.result.lineas.length > 0
    ? true
    : 'El pedido no tiene líneas.';
};
```
