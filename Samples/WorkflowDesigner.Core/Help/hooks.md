# Hooks y validadores: cómo funcionan

Un **hook** es código tuyo que el step ejecuta en un punto concreto (un *slot*: `postProcess`, `buildUserMessage`…). Un **validador** decide si el resultado de un intento vale. Los dos se enlazan por nombre en el YAML:

```yaml
- id: Pedido
  type: LlmStep
  hooks:
    postProcess: Hooks.Pedido_PostProcess      # C#, en csharp/shared.cs
    buildUserMessage: js:pedidos.mensaje       # JavaScript, en scripts/pedidos.js
  validators: [Hooks.TotalCuadra, js:pedidos.total]
  resultValidators: [schema:Pedido]
```

El nombre **es** la elección de lenguaje: `Clase.Método` es un método C# del paquete (o del host o de un plugin) y `js:<librería>.<función>` es una función que exporta una librería JavaScript.

## Un hook se ejecuta al final del método del step

Cada slot corresponde a un método del step. El step calcula primero su propio valor (el resultado del intento, el mensaje renderizado, el parseo de la respuesta…), lo deja en `args` y **después** llama a tu hook. Tu hook:

- lee lo que necesite de `args`;
- cambia el miembro de escritura de su slot (`args.Result`, `args.Message`, `args.Error`…) si quiere otro valor;
- en JavaScript no devuelve nada. En C# devuelve `Task`, salvo los slots síncronos que devuelven el valor que publican o envían: `enrichStarted` (el evento de inicio), `enrichCompleted` (el evento de fin) y `configureRequest` (la petición); `onToolLimit` devuelve `Task<ToolLimitDecision>` y `enrichActivityBefore` / `enrichActivityAfter` no devuelven nada (`void`).

Si no tocas el miembro de escritura, el step sigue con su valor por defecto. No hay `next` que llamar.

> Los hooks escritos antes con la forma *around* (`HookAround<TArgs, T>`, con `next`) se siguen aceptando; el diseñador ya no la ofrece.

## Orden dentro de un step

1. `enrichActivityBefore`, `enrichStarted` (observabilidad, antes de empezar).
2. Bucle de intentos (`maxRetries`), dentro del *timeout* del step:
   1. el step se ejecuta; en un `LlmStep`, la primera vez de cada ronda se elige la conversación (`selectConversation`, luego el aviso `onConversationCreated`) y se construyen los mensajes (`buildUserMessage`, `buildSystemMessage`, `configureRequest`) y en cada intento se parsea la respuesta (`parseResponse`; `onToolLimit` si el bucle de herramientas se agota);
   2. si el intento terminó sin error: `postProcess`;
   3. validación estructural: `resultValidators` (y el `outputSchema`);
   4. validación del step: `validators`, en orden; el primero que rechaza repite el step con su mensaje como error.
3. Una sola vez, con el resultado final (éxito o error): `onFinalize`.
4. `enrichActivityAfter`, `enrichCompleted`.

## Si algo falla

| Qué pasa | Efecto |
|---|---|
| Un hook o validador lanza una excepción | El step termina en error **sin reintentar** (`StepHookException`, que nombra el hook y el step). |
| Un validador devuelve «no válido» | El intento se descarta y el step **reintenta** con el mensaje como error, si le quedan intentos. |
| `parseResponse` deja `Error` con texto | Igual que un validador: el step reintenta. |
| Un hook de observabilidad (`enrich*`) lanza | Se registra en el log y se ignora. |

## JavaScript

Las funciones JavaScript se ejecutan en el proceso aislado de scripts de la ejecución (el mismo que los `ScriptStep`): cada llamada tiene su contexto nuevo, límite de tiempo y de memoria (`JsValidatorOptions`), y si se pasa el proceso se mata y la siguiente llamada arranca otro.

- `args` es una fachada sobre datos JSON: se lee como JavaScript normal (`args.result.lineas[0].qty`, `Object.keys`, `map`…).
- Los miembros de solo lectura lanzan `TypeError` al escribirlos, con el nombre de la propiedad.
- Los miembros de escritura (`args.result`, `args.message`…) se cambian por dentro (`args.result.total = 5`) o se reasignan (`args.message = '…'`): al terminar, los cambios vuelven como un parche que se aplica a los argumentos reales.
- `args.vars` son las variables del pipeline que son JSON; lo que escribas se aplica al terminar.
- No hay objetos con comportamiento (el step, la actividad, el token de cancelación, los servicios): solo datos (de la actividad, sus identificadores y etiquetas; de la petición al modelo, sus campos). Lo que el host o un plugin ofrece está en `host.<objeto>.<método>(args)`.
- Una función **hook** no puede devolver un valor; un **validador** sí (`true`, `false`, un texto o `{ isValid, error }`). Ninguna puede devolver una `Promise`: son síncronas.

Los slots **síncronos** (`enrich*`, `configureRequest`) también admiten JavaScript: el step espera al proceso de scripts como mucho el límite de la llamada más un margen, y si no responde el hook falla con la regla de su slot (en `enrich*` se registra y se ignora; en `configureRequest` el step termina en error). El único slot que solo admite C# es `onConversationCreated`: su argumento es la conversación misma, un objeto con métodos; para decidir la conversación desde JavaScript está `selectConversation`.
