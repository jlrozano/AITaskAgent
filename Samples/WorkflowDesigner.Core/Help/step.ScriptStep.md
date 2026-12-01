# ScriptStep: el código JavaScript de un step

Un `ScriptStep` ejecuta JavaScript escrito en el propio workflow, sin modelo de por medio: transforma la entrada, calcula, valida, decide qué steps vienen después. El código corre en un **proceso aparte y limitado** (el *worker* de scripts de la ejecución), nunca en el proceso del diseñador.

```yaml
- id: totales
  type: ScriptStep
  script: |
    var subtotal = input.lineas.reduce(function (s, l) { return s + l.cantidad * l.precio; }, 0);
    return { cliente: input.cliente, subtotal: subtotal };
```

## Qué es el código

El texto de `script` es el **cuerpo de una función** `function (input, context) { … }`. No escribas la cabecera: solo lo de dentro.

- **Recibe** `input` (la entrada del step) y `context` (las variables del pipeline). Además tiene unas pocas funciones globales: `log`, `console`, `progress`, `require`, `host`, `nextStep` y las utilidades `hash`, `base64`, `uuid`, `date` y `path`.
- **Devuelve** el resultado con `return`. La última expresión **no** se devuelve sola: sin `return`, el resultado es `null`.
- **El valor devuelto es el resultado del step**, como JSON: es la entrada (`input`) del step siguiente. Solo sobrevive lo que es JSON (ver «Solo JSON»).
- **Es síncrono.** La función no es `async`: no hay `await`, y devolver una `Promise` no espera a nada (el resultado sería `{}`). El motor es un V8 «desnudo»: no hay `setTimeout`, `fetch`, ficheros, red ni procesos. Lo que no es JavaScript puro se pide al host (`host.…`).
- **Cada ejecución empieza limpia.** Cada llamada tiene un contexto nuevo: ninguna variable global sobrevive de un step a otro, ni de una iteración de un bucle a la siguiente. Para pasar datos usa el resultado o `context.set`.

### Solo JSON

El resultado se convierte con `JSON.stringify`, así que valen objetos, arrays, textos, números, booleanos y `null`:

- `undefined` (o no hacer `return`) se convierte en `null`;
- las propiedades con funciones o `undefined` se pierden; `NaN` e `Infinity` pasan a `null`; un `Date` pasa a su texto ISO; un `Map` o un `Set` pasan a `{}`;
- un `BigInt` o una estructura circular lanzan `TypeError` y el step termina en error.

## La entrada y las variables del pipeline

| Qué | Cómo | Notas |
|---|---|---|
| La entrada del step | `input` | El valor del resultado del step anterior (en el primer step, la entrada de la ejecución), ya convertido de JSON. Un texto sigue siendo un texto. Es una copia: cambiarla no cambia nada fuera. |
| Leer una variable | `context.get('clave')` | Devuelve una copia del valor, o `undefined` si no existe o si no es un valor JSON (los objetos .NET que otro step haya guardado no se exponen). |
| Escribir una variable | `context.set('clave', valor)` | Se guarda como JSON y la ven los steps siguientes (también los de C#, con `call.Get<T>`). `undefined` se guarda como `null`. |

`context.get` devuelve una copia: si cambias el objeto que te da, la variable no cambia hasta que hagas `context.set`. En una llamada se pueden escribir como mucho 1000 claves distintas y 16 MB.

## Log y eventos: lo que verás mientras se ejecuta

Hay dos formas de contar qué hace el código: **escribir en el log** e **informar del progreso**. Las dos se ven en el panel de ejecución del diseñador, en el visor de eventos y log, **mientras el workflow corre**, y cada línea va atribuida a este step.

### Escribir en el log

| Lo que escribo | Nivel | Lo que aparece en el visor de la ejecución |
|---|---|---|
| `log('texto', valor)` | información | Evento `log`, nivel `info`. |
| `console.log(…)`, `console.info(…)` | información | Evento `log`, nivel `info`. |
| `console.warn(…)` | aviso | Evento `log`, nivel `warning`. |
| `console.error(…)` | error | Evento `log`, nivel `error`. |
| `console.debug(…)` | depuración | **Nada**: el diseñador solo muestra de información hacia arriba. |

- Admiten varios argumentos, que se unen con un espacio. Lo que no es texto se escribe como JSON: `log('pedido', input)` deja `pedido {"cliente":…}`.
- Cada línea se corta a 8192 caracteres (termina en `...[truncated]`).
- El evento lleva `type: "log"`, `stepId` (el id de este step), `level`, `message` y `data.source: "script"`. El mensaje llega con el prefijo del step: `[ScriptStep totales] pedido {…}`.
- `console.error` **no** hace fallar el step: solo escribe. Para fallar, lanza un error (ver más abajo).

### Informar del progreso

```javascript
progress('Leyendo ficheros', 3, 10);   // mensaje, actual, total
progress('Casi está');                 // solo mensaje
```

`progress(mensaje, actual?, total?)` emite un evento de progreso del step:

| Lo que escribo | Lo que aparece en el visor de la ejecución |
|---|---|
| `progress('Leyendo', 3, 10)` | Evento `step.progress`, nivel `info`, mensaje `Leyendo`, `data.current: 3`, `data.total: 10`. El registro lo pinta como «Leyendo · 3/10». |
| `progress('Casi está')` | Evento `step.progress` con el mensaje y sin cifras. |
| `progress({ fase: 'carga' })` | El mensaje es el JSON del valor: `{"fase":"carga"}`. |

- `actual` y `total` son opcionales y tienen que ser números; si traen decimales se truncan. Otra cosa (un texto, `NaN`) lanza `TypeError: progress: current must be a number.` (o `total`).
- El evento lleva `type: "step.progress"`, `stepId`, `level: "info"`, `message` y `data` con `eventType: "progress"`, `current` y `total`.
- No devuelve nada y nunca hace fallar el step. El mensaje se corta a 8192 caracteres, como el log.
- Solo existe en el código de un step (y en las librerías que ese código llama). En un validador o un hook escrito en JavaScript `progress` no está definido.
- La ejecución guarda por defecto como mucho 20 000 eventos (los más antiguos se descartan): en un bucle de muchas vueltas informa cada cierto número, no en cada una.

### Lo que el motor emite por su cuenta

Sin que escribas nada, el step produce `step.started` al empezar y `step.completed` al terminar (con `data.success`, `data.durationMs` y, si falló, `data.error`). Si el script falla verás además una línea `log` de nivel `error` con el mensaje completo. Si el step se pasa de su límite de tiempo, `step.timeout`.

### Fuera del diseñador

En una aplicación que use el motor directamente, `log` y `console.*` escriben en el `ILogger` del step (categoría `AITaskAgent.Script.Steps.ScriptStep`, con los niveles de la tabla: `console.debug` es `Debug`) y `progress` envía un `StepProgressEvent` por el canal de eventos del contexto (`StepName` = el id del step, `EventType` = `progress`, `Message`, `CurrentProgress`, `TotalProgress`). Qué se ve de eso lo decide esa aplicación.

## Fallar a propósito y errores

- **Para fallar, lanza un error**: `throw new Error('El pedido no tiene líneas.');`. El step termina en error y el mensaje nombra el step y la línea: `ScriptStep 'totales' failed: script error: Error: El pedido no tiene líneas.` seguido de `at totales:3:9` (línea y columna de **tu** código).
- Cualquier excepción de JavaScript que no captures (`TypeError`, `ReferenceError`…) hace lo mismo.
- Si el step falla, **no se aplica** lo que encoló con `nextStep`. Lo que ya escribió con `context.set`, en el log o con `progress` sí queda.
- Puedes capturar errores con `try`/`catch` como en cualquier JavaScript, incluidos los que devuelve una función del host.

## Reintentos, tiempo y cancelación

- **Reintentos.** `maxRetries` (el número total de intentos) vale 1 por defecto: un script que falla es determinista y repetirlo daría el mismo fallo. Si lo subes, tras un error del script o el rechazo de un validador (`validators`) el script se ejecuta entero otra vez, con el mismo `input`, mientras queden intentos. El script no recibe el número de intento.
- **Tiempo del script.** `timeoutMs` (5000 ms por defecto, como mucho 3 600 000) es el límite de **una ejecución del script**. Al vencer, el motor lo interrumpe y el step termina con `the script exceeded the time limit of 5000 ms.`.
- **Tiempo del step.** Aparte está el límite general del step (`timeout`, o el de la pestaña «Tiempos»): si vence antes, la ejecución se corta con `Step totales exceeded its limit of N s` y un evento `step.timeout`.
- **Cancelación.** Si se cancela la ejecución, el proceso del script se mata y el step termina con `the execution was cancelled.`. No hay nada que comprobar desde el código.

## Límites y aislamiento

El script corre en un proceso propio de la ejecución, con V8 y nada más: no puede leer ficheros, abrir conexiones, lanzar procesos ni ver objetos del diseñador. Todo lo que sale o entra viaja como JSON.

| Límite | Propiedad | Por defecto | Rango |
|---|---|---|---|
| Tiempo por ejecución | `timeoutMs` | 5000 ms | 1 a 3 600 000 |
| Memoria (heap de V8) | `maxHeapMb` | 64 MB | 8 a 128 |
| Pila | `maxStackKb` | 512 KB | 64 a 2048 |
| Llamadas a funciones del host | `maxCalls` | 100 | 0 a 10 000 |
| KB intercambiados con el host | `maxCallKb` | 1024 KB | 0 a 8192 |
| Tamaño del resultado | — | 16 MB | fijo |
| Steps encolados con `nextStep` | — | 50 | fijo |
| Librerías de `uses` (en total) | — | 512 KB | fijo |

- Los límites son **por ejecución** del script. Un valor fuera de rango se rechaza (no se recorta).
- Pasarse del tiempo o de la memoria mata el proceso de scripts; la siguiente llamada arranca otro. El diseñador sigue en pie.
- Las llamadas de una misma ejecución van **en serie**: las ramas de un `ParallelStep` que ejecutan scripts los ejecutan una detrás de otra.
- **Se compila una vez por ejecución.** Al arrancar, todos los scripts del workflow y las librerías que usan se compilan juntos. Un error de sintaxis en cualquiera **detiene la ejecución antes de que corra ningún step**.

## Librerías: `uses` y `require`

Para compartir código entre steps, ponlo en una librería del paquete (`scripts/<nombre>.js`) y declárala en `uses`:

```yaml
- id: saludo
  type: ScriptStep
  uses: [textos]
  script: |
    var textos = require('textos');
    return textos.titulo(input.nombre);
```

- Una librería es un módulo CommonJS: exporta con `exports.nombre = …` o `module.exports = …`.
- `require` está **cerrado**: solo abre las librerías listadas en `uses`. Cualquier otro nombre lanza `module 'x' is not declared in 'uses'.`.
- Además de las del paquete, puede haber librerías del host o de un plugin instalado; se usan igual.
- Una librería puede hacer `require` de otra, si las dos están en `uses`.
- El código de la librería tiene los mismos globales que el step que la llama (`log`, `progress`, `context`…).

## El host: `host.<ns>.<fn>(args)`

Lo que JavaScript puro no puede hacer se pide al host. **Por defecto no hay nada**: una función existe en `host` solo si se cumplen tres cosas.

1. El step la lista en `allow` (`allow: [file.readText]`).
2. El paquete la pide (las funciones de host del paquete).
3. El host la concede, y **solo en una ejecución de un paquete de confianza**.

Las funciones incluidas reciben un texto:

| Función | Qué hace |
|---|---|
| `host.config.get('nombre')` | Lee un valor de configuración (texto) que el host expone a los scripts; `null` si no existe. En el diseñador son los valores de `Script.Config` de la configuración del paquete. |
| `host.file.readText('ruta')` | Lee un fichero de texto UTF-8 bajo las carpetas que el host permite (como mucho 1 MiB). Si no hay carpetas configuradas, siempre falla. |
| `host.file.exists('ruta')` | Dice si existe un fichero bajo esas carpetas (fuera de ellas: `false`). |

Un plugin puede ofrecer **objetos**: sus métodos aparecen como `host.<objeto>.<método>(args)` y también se listan en `allow`; no necesitan más concesión que estar instalados.

- Cada llamada recibe **un** argumento JSON y devuelve un valor JSON; es una ida y vuelta al host y cuenta para `maxCalls` y `maxCallKb`.
- Si la función falla, la llamada lanza un `Error` con el motivo (`file.readText: …`), que puedes capturar.
- Si la función no está en `allow`, `host.file` ni siquiera existe: la llamada es un `TypeError` de JavaScript.

## Utilidades incluidas

Sin declarar nada, el script tiene estas funciones puras (sin entrada ni salida):

| Función | Devuelve |
|---|---|
| `hash.sha256(texto)`, `hash.sha1(texto)`, `hash.md5(texto)` | El resumen en hexadecimal (minúsculas) del texto en UTF-8. |
| `base64.encode(texto)`, `base64.decode(texto)` | Base64 del texto UTF-8, y la vuelta. |
| `uuid.v4()` | Un GUID aleatorio, en minúsculas y con guiones. |
| `date.format(valor, formato?, zona?)` | Un instante (texto ISO 8601 o milisegundos desde 1970) con un formato de fecha de .NET (`yyyy-MM-dd HH:mm`); sin formato, ISO completo. |
| `date.parse(texto, formato?, zona?)` | El instante en UTC, como `2026-01-31T10:00:00.000Z`. |
| `path.join(…)`, `path.basename(p)`, `path.dirname(p)`, `path.extname(p)`, `path.normalize(p)` | Manejo de rutas como texto, con `/`. No tocan el disco. |

`zona` es `UTC`, un desplazamiento (`+02:00`) o un identificador de zona horaria del sistema.

## Encolar steps: `nextStep`

```javascript
nextStep({ type: 'ScriptStep', id: 'resumen', script: 'return { visto: input };' });
return { ok: true };
```

`nextStep({ type, id, … })` encola un step con la misma forma que en el YAML (`type`, `id` y sus propiedades). Si el script termina bien, el motor crea esos steps y los ejecuta después de este; reciben como entrada el resultado de este step. Como mucho 50 por ejecución; los ids no se pueden repetir.

## Propiedades del step que afectan al código

| Propiedad | Qué es |
|---|---|
| `script` | El código: el cuerpo de la función. |
| `timeoutMs` | Límite de tiempo de una ejecución del script, en milisegundos (5000). |
| `maxHeapMb` | Tope de memoria, en MB (64; de 8 a 128). |
| `maxStackKb` | Tope de pila, en KB (512; de 64 a 2048). |
| `uses` | Las librerías que el script puede abrir con `require`. |
| `allow` | Las funciones del host que el script puede llamar. |
| `maxCalls` | Máximo de llamadas a funciones del host por ejecución (100). |
| `maxCallKb` | KB intercambiados con funciones del host por ejecución (1024). |
| `maxRetries` | Intentos del step (1). |
| `timeout` | Límite de tiempo del step entero (vacío: el de la pestaña «Tiempos»). |

Como cualquier step, admite también `validators`, `resultValidators` y `hooks`.

## Ejemplos

### Transformar la entrada

```javascript
var subtotal = input.lineas.reduce(function (s, l) { return s + l.cantidad * l.precio; }, 0);
return {
  cliente: input.cliente,
  subtotal: subtotal,
  total: Math.round(subtotal * 1.21 * 100) / 100
};
```

### Validar y fallar

```javascript
if (!Array.isArray(input.lineas) || input.lineas.length === 0) {
  console.warn('Pedido sin líneas', input);
  throw new Error('El pedido no tiene líneas.');
}
return input;
```

### Un bucle que informa del progreso

```javascript
var hechos = [];
for (var i = 0; i < input.ficheros.length; i++) {
  var fichero = input.ficheros[i];
  progress('Procesando ' + fichero, i + 1, input.ficheros.length);
  hechos.push({ fichero: fichero, extension: path.extname(fichero), id: hash.sha1(fichero) });
}
context.set('procesados', hechos.length);
log('Terminado', { total: hechos.length });
return hechos;
```

En el visor verás una línea `step.progress` por fichero («Procesando a.txt · 1/3»…) y al final la línea `log`.

### Log a varios niveles

```javascript
log('Empiezo con', input);                 // info
console.warn('Falta el campo opcional');   // warning
console.error('Dato sospechoso', input);   // error (el step sigue)
console.debug('detalle interno');          // no se ve en el diseñador
return input;
```

### Usar una librería

```javascript
// scripts/textos.js
exports.titulo = function (texto) {
  return texto.length === 0 ? texto : texto.charAt(0).toUpperCase() + texto.slice(1);
};
```

```javascript
var textos = require('textos');            // el step declara uses: [textos]
return { nombre: textos.titulo(input.nombre) };
```

### Leer un fichero a través del host

```javascript
var plantilla = host.file.readText('plantillas/aviso.txt');   // el step declara allow: [file.readText]
return plantilla.replace('{nombre}', input.nombre);
```

### Guardar y leer variables

```javascript
var visitas = (context.get('visitas') || 0) + 1;
context.set('visitas', visitas);
return { visitas: visitas, clave: uuid.v4(), fecha: date.format(Date.now(), 'yyyy-MM-dd') };
```

## Errores frecuentes

| Mensaje | Qué pasa |
|---|---|
| `The JavaScript of this run does not compile, so no step was run:` | Un script o una librería tiene un error de sintaxis. Debajo viene cada uno: `ScriptStep 'id': script error: SyntaxError: …` con su línea. «Validar» y «Comprobar» lo avisan antes. |
| `the 'script' property is empty.` | El step no tiene código. |
| `script error: ReferenceError: x is not defined` | Usas un nombre que no existe. Recuerda que nada global sobrevive entre ejecuciones y que `progress`, `context` y `nextStep` solo existen en el código de un step. |
| `the script exceeded the time limit of 5000 ms.` | Se pasó de `timeoutMs`. |
| `the script exceeded the heap limit of 64 MB.` | Se pasó de `maxHeapMb` (también puede salir como `the script was interrupted (heap limit of 64 MB exceeded?).` o como que el proceso de scripts terminó sin resultado). |
| `module 'x' is not declared in 'uses'.` | Haces `require('x')` y `x` no está en `uses`. |
| `the library 'x' listed in 'uses' is not known to this host.` | `uses` nombra una librería que no existe en el paquete, en el host ni en un plugin. |
| `the host function 'x' listed in 'allow' does not exist.` | `allow` nombra una función que este host no conoce. |
| `the host function 'x' listed in 'allow' is not granted by the host (default deny).` | La función existe pero no está concedida: el paquete no la pide, el host no la permite o la ejecución no es de confianza. |
| `the script exceeded its budget of 100 host calls.` | Demasiadas llamadas a `host.…` (`maxCalls`). |
| `the script's result exceeded the budget of 16 MB.` | El resultado es demasiado grande. |
| `TypeError: progress: current must be a number.` | Pasaste a `progress` algo que no es un número como `actual` (o `total`). |
| `nextStep takes a step definition object: { type, id, ... }.` | `nextStep` recibe un objeto, no un texto ni un array. |
| `next step #1 ('id', type 'X') could not be created: …` | El step encolado no se puede construir (tipo desconocido, propiedad mal escrita). |
| `the script does not stay inside its function…` | El código cierra la función antes de tiempo (una `}` de más) y declara código fuera. |
| `the execution was cancelled.` | La ejecución se canceló mientras el script corría. |
