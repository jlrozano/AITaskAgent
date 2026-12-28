# buildSystemMessage

Construye el **mensaje de sistema** que el step LLM envía al modelo. El step ya ha calculado el suyo (el `systemPrompt` del agente más el del step, renderizados) y te lo deja en `Message`: cámbialo o déjalo. Si lo reemplazas, se pierden los dos.

## Cuándo y en qué orden

- Una vez por invocación del step: en el primer intento de cada ronda (otra vez si un cambio de proveedor reinicia la invocación). Los reintentos reutilizan el mensaje ya construido.
- El mensaje de sistema se construye junto con la petición, después del de usuario; `configureRequest` va detrás de los dos.
- Está dentro del *timeout* del step.

## Parámetros

| Miembro | Tipo (C#) | En JS | Acceso | Qué es |
|---|---|---|---|---|
| `Step` | `BaseLlmStep` | `step.name` | lectura | El step LLM. |
| `Input` | `IStepResult` | `input` | lectura | La entrada del step. En JS, su valor. |
| `Context` | `PipelineContext` | `vars` | lectura (sus variables, escritura) | El estado del run. |
| `Message` | `string?` | `message` | **escritura** | El mensaje que se envía. Llega con el del step; lo que dejes es lo que se envía. `null` o vacío: el step no aporta texto de sistema propio; aun así se envía un mensaje de sistema si se añade algo después (pautas de las herramientas, skills, etiquetas o el esquema JSON). |

## Si el hook falla

El step termina en error **sin reintentar** (ni cambia de proveedor).

## Ejemplo en C#

```csharp
using AITaskAgent.LLM.Steps;

[Hook(Description = "Añade el idioma al mensaje")]
public static Task Pregunta_BuildSystemMessage(BuildMessageArgs args)
{
    string idioma = args.Context.Metadata.GetValueOrDefault("idioma") as string ?? "es";
    args.Message = $"{args.Message}\n\nResponde en '{idioma}'.";
    return Task.CompletedTask;
}
```

## Ejemplo en JavaScript

```javascript
exports.conIdioma = function (args) {
  var idioma = args.vars.idioma || 'es';
  args.message = args.message + '\n\nResponde en ' + idioma + '.';
};
```
