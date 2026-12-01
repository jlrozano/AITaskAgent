# postProcess

Se ejecuta **después de cada intento que terminó sin error** y **antes de validarlo**. Sirve para retocar o sustituir el resultado del intento: limpiar texto, calcular campos derivados, guardar un fichero, anotar variables.

## Cuándo y en qué orden

- Una vez por intento con éxito, dentro del bucle de reintentos. Si el step reintenta (por un error recuperable o porque un validador rechazó el resultado), `postProcess` vuelve a ejecutarse en el intento siguiente.
- Nunca con un resultado de error: si el intento falla, no se llama.
- Va antes de `resultValidators` (y del `outputSchema`) y de `validators`: los validadores ven lo que deje tu hook.
- Está dentro del *timeout* del step.

## Parámetros

| Miembro | Tipo (C#) | En JS | Acceso | Qué es |
|---|---|---|---|---|
| `Step` | `StepBase` | `step.name` | lectura | El step; `Name` es su id en el YAML. |
| `Input` | `IStepResult` | `input` | lectura | La entrada del step (el resultado del anterior). En JS, su valor. |
| `Result` | `IStepResult` | `result` | **escritura** | El resultado del intento. Es lo que sigue a la validación. |
| `Context` | `PipelineContext` | `vars` | lectura (sus variables, escritura) | El estado del run; `Context.Metadata` son las variables. |
| `Attempt` | `int` | `attempt` | lectura | Número de intento: 1 el primero. |
| `CancellationToken` | `CancellationToken` | — | lectura | Se cancela con el run o al vencer el *timeout*. |
| `IsSuspended` | `bool` | `isSuspended` | lectura | `true` si el resultado trae datos de suspensión (normalmente se deja pasar). |

`Result` lo fija el step antes de llamarte. Si lo dejas como está, sigue ese resultado. Si le asignas otro (C#), tiene que ser asignable al tipo de salida del step; si no, el step termina en error.

En JavaScript, `args.result` es el **valor** del resultado (el JSON de un resultado JSON, el texto de uno de texto). Puedes cambiarlo por dentro (`args.result.total = 5`) o asignar otro (`args.result = { … }`): al terminar se escribe en el mismo resultado, que conserva su tipo, sus métricas y sus validadores.

## Si el hook falla

Una excepción (C#) o un error (JS, incluido pasarse de tiempo o de memoria) termina el step en error **sin reintentar**: el mensaje nombra el hook y el step.

## Ejemplo en C#

```csharp
[Hook(Description = "Calcula el total del pedido")]
public static Task Pedido_PostProcess(PostProcessArgs args)
{
    if (args.IsSuspended || args.Result.Value is not JObject pedido)
    {
        return Task.CompletedTask;
    }

    pedido["total"] = pedido["lineas"]!.Sum(l => l.Value<decimal>("importe"));
    args.Context.Metadata["ultimoTotal"] = pedido["total"]!.Value<decimal>();
    return Task.CompletedTask;
}
```

## Ejemplo en JavaScript

```javascript
exports.total = function (args) {
  if (args.isSuspended) return;
  var r = args.result;
  r.total = r.lineas.reduce(function (s, l) { return s + l.importe; }, 0);
  args.vars.ultimoTotal = r.total;
};
```
