# onFinalize

Aviso que se ejecuta **una sola vez por ejecución del step**, después del último intento, con el **resultado final**: éxito o error. Sirve para registrar, avisar o dejar variables para los steps siguientes. No cambia el resultado.

## Cuándo y en qué orden

- Después de todos los reintentos y de la validación, tanto si el step acabó bien como si acabó en error (también tras un error fatal).
- Se dispara en el propio motor: ninguna clase derivada del step puede saltárselo.
- Antes de `enrichActivityAfter` y `enrichCompleted`.

## Parámetros

| Miembro | Tipo (C#) | En JS | Acceso | Qué es |
|---|---|---|---|---|
| `Step` | `StepBase` | `step.name` | lectura | El step. |
| `Result` | `IStepResult` | `result`, `hasError`, `error` | lectura | El resultado final. En C# mira `HasError` y `Error`. En JS, `result` es su valor (`null` si acabó en error), `hasError` un booleano y `error` el mensaje o `null`. |
| `Context` | `PipelineContext` | `vars` | lectura (sus variables, escritura) | El estado del run. |
| `CancellationToken` | `CancellationToken` | — | lectura | Cancelación del run. |

No tiene miembro de escritura: es una notificación.

## Si el hook falla

Una excepción (o un error en JS) hace fallar el step, aunque el resultado fuera bueno.

## Ejemplo en C#

```csharp
[Hook(Description = "Cuenta los pedidos fallidos")]
public static Task Pedido_OnFinalize(FinalizeArgs args)
{
    if (args.Result.HasError)
    {
        int fallos = args.Context.Metadata.TryGetValue("fallos", out object? n) && n is int i ? i : 0;
        args.Context.Metadata["fallos"] = fallos + 1;
    }

    return Task.CompletedTask;
}
```

## Ejemplo en JavaScript

```javascript
exports.alTerminar = function (args) {
  if (args.hasError) {
    args.vars.fallos = (args.vars.fallos || 0) + 1;
    console.warn('Falló ' + args.step.name + ': ' + args.error);
  }
};
```
