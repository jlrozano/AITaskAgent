# Validador del step (`validators:`)

Decide si el **resultado de un intento** vale. Es la validación «semántica» del step: reglas de negocio sobre un resultado que ya tiene la forma correcta.

## Cuándo y en qué orden

- En cada intento que terminó sin error, después de `postProcess` y de los validadores de resultado (`resultValidators` y el `outputSchema`).
- En el orden de la lista; el primero que rechaza decide.

## Parámetros

| Miembro | Tipo (C#) | En JS | Acceso | Qué es |
|---|---|---|---|---|
| `Step` | `StepBase` | `step.name` | lectura | El step. |
| `Result` | `IStepResult` | `result` | lectura | El resultado a validar (sin error). En JS, su valor. |
| `Context` | `PipelineContext` | `vars` | lectura (sus variables, escritura) | El estado del run. |
| `CancellationToken` | `CancellationToken` | — | lectura | Cancelación. |
| `As<T>()` | `T?` | — | método | El valor convertido a `T` (`ToObject` si es JSON). |

## Qué devuelve

- C#: `(true, null)` si vale; `(false, "motivo")` si no.
- JavaScript: `true`; `false`; un texto con el motivo (texto vacío = vale); o `{ isValid, error }`.

Un rechazo descarta el intento y el step **reintenta** con el motivo como error, si le quedan intentos (`maxRetries`). En un `ExecStep` o un `ScriptStep` eso repite el trabajo entero.

## Si el validador falla

Una excepción (o un error en JS, o devolver otra cosa) termina el step en error **sin reintentar**. Los cambios en `args.vars` solo se aplican si el validador devolvió una respuesta válida.

## Ejemplo en C#

```csharp
[Validator(Description = "El total cuadra con las líneas")]
public static Task<(bool IsValid, string? Error)> TotalCuadra(ValidateArgs args)
{
    JObject? pedido = args.As<JObject>();
    decimal suma = pedido?["lineas"]?.Sum(l => l.Value<decimal>("importe")) ?? 0;
    return Task.FromResult<(bool, string?)>(suma == pedido?.Value<decimal>("total")
        ? (true, null)
        : (false, $"El total no cuadra: las líneas suman {suma}."));
}
```

## Ejemplo en JavaScript

```javascript
exports.totalCuadra = function (args) {
  var r = args.result;
  var suma = r.lineas.reduce(function (s, l) { return s + l.importe; }, 0);
  return suma === r.total ? true : 'El total no cuadra: las líneas suman ' + suma + '.';
};
```
