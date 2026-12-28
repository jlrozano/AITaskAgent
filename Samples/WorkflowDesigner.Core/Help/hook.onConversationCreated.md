# onConversationCreated

Aviso **después de elegir la conversación** que va a usar el step LLM, en el primer intento de cada ronda. Sirve para añadir a la conversación contexto que solo vale para este turno.

## Cuándo y en qué orden

- En el primer intento de la invocación del step, después de `selectConversation` y antes de construir los mensajes.
- **Se repite** si un cambio de proveedor reinicia la invocación: tiene que ser idempotente.
- **No** se llama en un turno que se reanuda tras una suspensión.
- Lo que añadas a la conversación se descarta al terminar el turno (el step la devuelve al punto marcado antes del aviso).
- **Puedes vaciarla** (`Conversation.History.Clear()`): el turno empieza entonces en lo que el aviso deje, y lo que añadas después de vaciarla se queda en la conversación. Para usar una conversación vacía sin tocar la compartida, `selectConversation`.

## Parámetros

| Miembro | Tipo | Acceso | Qué es |
|---|---|---|---|
| `Step` | `BaseLlmStep` | lectura | El step LLM. |
| `Context` | `PipelineContext` | lectura | El estado del run. |
| `Conversation` | `ConversationContext` | lectura (el objeto se puede modificar) | La conversación (historial) que va a usar el step. |
| `Attempt` | `int` | lectura | El intento en que se avisa. |

No devuelve nada.

## Si el hook falla

El step termina en error sin reintentar.

## Ejemplo en C#

```csharp
using AITaskAgent.LLM.Steps;

[Hook(Description = "Anota que la conversación está lista")]
public static Task Pedido_OnConversationCreated(ConversationCreatedArgs args)
{
    args.Context.Metadata["conversacionLista"] = true;
    return Task.CompletedTask;
}
```

## JavaScript

Este slot es **solo C#** y es el único que sigue así: su argumento es la propia conversación (`ConversationContext`), un objeto con métodos que el hook cambia en el sitio (añadir mensajes, marcadores), y eso no se puede pasar a una función JavaScript como datos y aplicar después como un parche.

Para **decidir** qué conversación usa el step (la compartida o una vacía) con JavaScript está `selectConversation`, que recibe el historial como datos y se ejecuta justo antes que este aviso.
