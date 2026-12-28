# CSharpStep: el código C# de un step

Un `CSharpStep` ejecuta C# escrito en el propio workflow, con la API completa del motor: el contexto del pipeline, el resultado anterior, los servicios de la ejecución y la posibilidad de encolar steps. El código corre **dentro del proceso del diseñador**, sin aislamiento: por eso solo se ejecuta en paquetes de confianza.

```yaml
- id: Normalizar
  type: CSharpStep
  code: |
    var nombre = call.InputAs<string>() ?? "";
    return call.Ok(new { nombre = nombre.Trim() });
```

## Qué es el código

El texto de `code` es el **cuerpo de un método** que el motor genera para el step:

```
public static async Task<IStepResult> Normalizar(StepCall call)
{
    // …aquí va tu código…
}
```

No escribas la cabecera: solo lo de dentro.

- **Recibe** `call` (un `StepCall`): la entrada, el contexto, el intento, los servicios, el token de cancelación y los atajos para construir el resultado.
- **Tiene que devolver** un `IStepResult` por todos los caminos: `return call.Ok(valor);` o `return call.Fail("motivo");`. Devolver `null` es un error (`the code returned null: return call.Ok(...) or call.Fail(...).`).
- **El resultado** de `call.Ok(valor)` es un resultado JSON con ese valor: es la entrada del step siguiente. `call.Ok()` sin valor deja `null`.
- **Es asíncrono.** El método es `async`: puedes usar `await` (o no usarlo; no hace falta ningún `await`).
- **Se compila con el paquete.** Los cuerpos de todos los `CSharpStep` del workflow, el fichero `csharp/shared.cs` y una clase por cada schema del paquete se compilan juntos en una sola unidad. Un error de compilación en cualquiera **impide ejecutar**.

Lo que el código ve sin escribir `using`: `System`, `System.Collections.Generic`, `System.Linq`, `System.Threading`, `System.Threading.Tasks`, `Newtonsoft.Json`, `Newtonsoft.Json.Linq` (`JObject`, `JArray`, `JToken`), `AITaskAgent.Core.Abstractions`, `AITaskAgent.Core.Models`, `AITaskAgent.Core.Hooks`, `AITaskAgent.CSharp` y `Workflow`. Dentro de un cuerpo no se pueden escribir directivas `using`: lo demás se nombra completo (`Microsoft.Extensions.Logging.LogLevel.Warning`, `System.IO.File`).

## Los miembros de `call`

| Miembro | Tipo | Qué es |
|---|---|---|
| `call.Input` | `IStepResult` | El resultado del step anterior; su valor está en `call.Input.Value`. |
| `call.InputAs<T>()` | `T?` | El valor de la entrada convertido a `T` (si es JSON, con `ToObject<T>()`); `default` si es `null`. |
| `call.Context` | `PipelineContext` | El estado de la ejecución: `Metadata` (las variables), `SendEventAsync` (eventos), `CorrelationId`. |
| `call.Get<T>(clave)` | `T?` | Una variable del pipeline convertida a `T`; `default` si no existe. |
| `call.Set(clave, valor)` | — | Escribe una variable del pipeline, guardada como JSON. |
| `call.Ok(valor)` | `IStepResult` | Resultado correcto con el valor como JSON. |
| `call.Ok(valor, nextSteps)` | `IStepResult` | Lo mismo, y pide ejecutar esos steps después. |
| `call.Fail(mensaje, excepcion)` | `IStepResult` | Resultado de error; la excepción es opcional. |
| `call.CreateStep(tag, id, config)` | `IStep` | Crea un step del registro (`tag` = el `type` del YAML; `config` = sus propiedades) para pasarlo a `call.Ok(valor, nextSteps)`. |
| `call.Log(mensaje, nivel)` | — | Escribe en el log del step. El nivel es opcional: información. |
| `call.Progress(mensaje, actual, total)` | — | Informa del progreso del step. Las cifras son opcionales. |
| `call.ProgressAsync(mensaje, actual, total, eventType)` | `Task` | Lo mismo con `await`, y con un `eventType` propio. |
| `call.Attempt` | `int` | Número de intento: 1 el primero. |
| `call.LastResult` | `IStepResult?` | El resultado del intento anterior de este step cuando se reintenta; `null` en el primero. |
| `call.Step`, `call.StepName` | `CSharpStep`, `string` | El step que se ejecuta y su id. |
| `call.Services` | `IServiceProvider` | Los servicios de la ejecución. |
| `call.CancellationToken` | `CancellationToken` | Se cancela si se cancela la ejecución o vence el límite de tiempo del step. |

El editor completa estos miembros al escribir `call.`.

## La entrada y las variables del pipeline

- `call.InputAs<JObject>()` da la entrada como JSON para leerla campo a campo; `call.InputAs<MiClase>()` la convierte a una clase tuya (de `shared.cs` o de un schema); `call.InputAs<string>()` vale cuando el step anterior devolvió un texto.
- `call.Get<T>` y `call.Set` leen y escriben las **variables del pipeline** (`call.Context.Metadata`). `Set` las guarda como JSON, así que un `ScriptStep` las lee con `context.get` y las que escribió un script se leen aquí con `call.Get<T>`.
- **Solo JSON por esta vía.** `call.Set` y `call.Ok` convierten el valor con `JToken.FromObject`: valen clases, anónimos, listas, diccionarios, textos y números. Algo que no se puede serializar lanza una excepción y el step termina en error.
- Si necesitas guardar un objeto .NET tal cual (no JSON) para otro `CSharpStep` o un hook, escríbelo directamente en `call.Context.Metadata["clave"]`. Los scripts no lo verán.

## Log y eventos: lo que verás mientras se ejecuta

Hay dos formas de contar qué hace el código: **escribir en el log** e **informar del progreso**. Las dos se ven en el panel de ejecución del diseñador, en el visor de eventos y log, **mientras el workflow corre**, y cada línea va atribuida a este step.

### Escribir en el log

```csharp
call.Log("Empiezo");                                                       // información
call.Log("Faltan datos", Microsoft.Extensions.Logging.LogLevel.Warning);   // aviso
return call.Ok();
```

| Lo que escribo | Lo que aparece en el visor de la ejecución |
|---|---|
| `call.Log("texto")` | Evento `log`, nivel `info`. |
| `call.Log("texto", …LogLevel.Information)` | Evento `log`, nivel `info`. |
| `call.Log("texto", …LogLevel.Warning)` | Evento `log`, nivel `warning`. |
| `call.Log("texto", …LogLevel.Error)` o `Critical` | Evento `log`, nivel `error`. |
| `call.Log("texto", …LogLevel.Debug)` o `Trace` | **Nada**: el diseñador solo muestra de información hacia arriba. |

- El evento lleva `type: "log"`, `stepId` (el id de este step), `level`, `message` (tu texto, tal cual) y `data.source: "csharp"`.
- `call.Log` con nivel `Error` **no** hace fallar el step: solo escribe. Para fallar, devuelve `call.Fail(…)` o lanza una excepción.
- El texto es literal: no es una plantilla. Para incluir valores, interpola: `call.Log($"Leídas {n} filas")`.

### Informar del progreso

```csharp
call.Progress("Leyendo ficheros", 3, 10);            // mensaje, actual, total
call.Progress("Casi está");                          // solo mensaje
await call.ProgressAsync("Fila importada", 3, 10, "import.fila");   // con await y un eventType propio
return call.Ok();
```

| Lo que escribo | Lo que aparece en el visor de la ejecución |
|---|---|
| `call.Progress("Leyendo", 3, 10)` | Evento `step.progress`, nivel `info`, mensaje `Leyendo`, `data.current: 3`, `data.total: 10`. El registro lo pinta como «Leyendo · 3/10». |
| `call.Progress("Casi está")` | Evento `step.progress` con el mensaje y sin cifras. |
| `await call.ProgressAsync("Fila", 3, 10, "import.fila")` | Lo mismo, con `data.eventType: "import.fila"`. |

- El evento lleva `type: "step.progress"`, `stepId`, `level: "info"`, `message` y `data` con `eventType` (`progress` si no das otro), `current` y `total`.
- `Progress` y `ProgressAsync` hacen lo mismo; `Progress` espera a que el evento esté enviado y no necesita `await`.
- Nunca hacen fallar el step: si no hay a quién enviar el evento, no pasa nada.
- La ejecución guarda por defecto como mucho 20 000 eventos (los más antiguos se descartan): en un bucle de muchas vueltas informa cada cierto número, no en cada una.

### Enviar el evento a mano

`call.Progress` es un atajo de esto, que además admite metadatos:

```csharp
await call.Context.SendEventAsync(new AITaskAgent.Observability.Events.StepProgressEvent
{
    StepName = call.StepName,
    EventType = "import.resumen",
    Message = "Importación terminada",
    CurrentProgress = 10,
    TotalProgress = 10,
    Metadata = new Dictionary<string, object?> { ["origen"] = "csv" },
});
return call.Ok();
```

El diseñador lo muestra igual que los anteriores (`step.progress` con `eventType`, `current` y `total`); los `Metadata` no llegan al visor.

### Lo que el motor emite por su cuenta

Sin que escribas nada, el step produce `step.started` al empezar y `step.completed` al terminar (con `data.success`, `data.durationMs` y, si falló, `data.error`). Si el step se pasa de su límite de tiempo, `step.timeout`.

### Fuera del diseñador

En una aplicación que use el motor directamente, `call.Log` escribe en el `ILogger` de categoría `CSharpStep.<id del step>` con el nivel que le des, y `call.Progress` envía un `StepProgressEvent` por el canal de eventos del contexto (`StepName` = el id del step, `EventType`, `Message`, `CurrentProgress`, `TotalProgress`). Qué se ve de eso lo decide esa aplicación.

## Fallar a propósito y excepciones

| Qué hago | Qué pasa |
|---|---|
| `return call.Fail("motivo");` | El step termina en error con ese mensaje. Si quedan intentos (`maxRetries`), **se reintenta**. |
| `return call.Fail("motivo", ex);` | Error con la excepción dentro. **No se reintenta.** |
| `throw new InvalidOperationException("motivo");` | El motor la captura: error `CSharpStep 'id' failed: InvalidOperationException: motivo (workflow.yaml, line N)`, con la línea del YAML donde saltó. **No se reintenta.** |
| Devolver `null` | Error: `the code returned null: return call.Ok(...) or call.Fail(...).` |

Aunque el step falle, lo que ya escribió con `call.Set`, en el log o con `call.Progress` queda.

## Reintentos, tiempo y cancelación

- **Reintentos.** `maxRetries` (el número total de intentos) vale 1 por defecto: un cuerpo que falla es determinista. Si lo subes, el código vuelve a ejecutarse tras un `call.Fail("…")` sin excepción o tras el rechazo de un validador (`validators`); `call.Attempt` dice en qué intento vas y `call.LastResult` trae el resultado del anterior.
- **Tiempo.** El límite es el del step (`timeout`, o el de la pestaña «Tiempos»). Al vencer, `call.CancellationToken` se cancela y, si el cuerpo atiende el token (o termina en error), la ejecución termina con `Step id exceeded its limit of N s` y un evento `step.timeout`. Un cuerpo que ignora el token y devuelve `call.Ok(…)` conserva su éxito.
- **La cancelación es cooperativa.** Nadie puede interrumpir tu código: pasa `call.CancellationToken` a todo lo que tarde (`await Task.Delay(100, call.CancellationToken)`) o comprueba `call.CancellationToken.ThrowIfCancellationRequested()` dentro de los bucles. Un bucle sin fin que no mira el token **no se puede parar**.

## Confianza y aislamiento

- **No está aislado.** El código corre en el proceso del diseñador con sus permisos: ficheros, memoria, entorno. Un `Environment.Exit` cierra el diseñador.
- **Hace falta confianza.** Un paquete con C# solo se ejecuta si confías en él. Sin confianza el step termina con `the package is not trusted to run C# code in this run.` (y los hooks y validadores C# del paquete tampoco se enlazan).
- **Las referencias son una lista cerrada**: la biblioteca base de .NET (colecciones, LINQ, texto, JSON, tareas, `System.IO`, criptografía), el motor (los ensamblados `AITaskAgent.Abstractions`, `AITaskAgent.Core`, `AITaskAgent.Extensions.CSharp` y, en el diseñador, `AITaskAgent.Extensions.Llm`), `Newtonsoft.Json`, `NJsonSchema` y las abstracciones de `Microsoft.Extensions` (inyección de dependencias, logging, configuración). No están `System.Net.Http`, `System.Console` ni `System.Diagnostics.Process`: usarlos es un error de compilación. Es una barrera contra descuidos, no contra código malicioso.
- Compilar y cargar la unidad no ejecuta nada tuyo: el código solo corre cuando el step se ejecuta.

## Tipos propios, librerías y servicios

- **`csharp/shared.cs`** es el sitio de las clases y métodos que comparten los steps (y de los hooks y validadores). Lo que declares ahí se usa por su nombre desde cualquier cuerpo. Ahí sí puedes escribir `using`.
- **Schemas.** Cada schema del paquete es una clase con su nombre: `new Persona { Nombre = "Ana" }`, `call.InputAs<Persona>()`.
- **NuGet.** Los paquetes NuGet que declare el paquete del workflow se añaden a las referencias de la unidad.
- **Servicios.** `call.Services` es el `IServiceProvider` de la ejecución. Dentro de un cuerpo, pide un servicio con `call.Services.GetService(typeof(IStepRegistry))` (el método genérico `GetService<T>()` necesita `global using Microsoft.Extensions.DependencyInjection;` en `shared.cs`: un `using` normal solo vale para su propio fichero, no para los cuerpos de los steps).
- **No declares tipos en el cuerpo de un step**: un cuerpo que cierra su método y declara otras clases se rechaza (`WFCS008`). Las clases van en `shared.cs`.

## Encolar steps: `call.Ok(valor, nextSteps)`

```csharp
var resumen = call.CreateStep("ScriptStep", "resumen", new JObject { ["script"] = "return { visto: input };" });
return call.Ok(new { ok = true }, new[] { resumen });
```

`call.CreateStep(tag, id, config)` construye un step como lo haría el YAML (`tag` es el `type`, `config` sus propiedades). El pipeline ejecuta los `nextSteps` después de este step, con su resultado como entrada.

## Propiedades del step que afectan al código

| Propiedad | Qué es |
|---|---|
| `code` | El código: el cuerpo del método. |
| `maxRetries` | Intentos del step (1). |
| `timeout` | Límite de tiempo del step (vacío: el de la pestaña «Tiempos»). |

Como cualquier step, admite también `validators`, `resultValidators` y `hooks`.

## Ejemplos

### Transformar la entrada

```csharp
var pedido = call.InputAs<JObject>() ?? new JObject();
var lineas = pedido["lineas"] as JArray ?? new JArray();
decimal subtotal = lineas.Sum(l => l.Value<decimal>("cantidad") * l.Value<decimal>("precio"));
return call.Ok(new
{
    cliente = pedido.Value<string>("cliente"),
    subtotal,
    total = Math.Round(subtotal * 1.21m, 2),
});
```

### Validar y fallar

```csharp
var pedido = call.InputAs<JObject>();
if (pedido?["lineas"] is not JArray { Count: > 0 })
{
    call.Log("Pedido sin líneas", Microsoft.Extensions.Logging.LogLevel.Warning);
    return call.Fail("El pedido no tiene líneas.");
}

return call.Ok(pedido);
```

### Un bucle que informa del progreso

```csharp
var ficheros = call.InputAs<List<string>>() ?? new List<string>();
var hechos = new List<object>();
for (int i = 0; i < ficheros.Count; i++)
{
    call.CancellationToken.ThrowIfCancellationRequested();
    call.Progress($"Procesando {ficheros[i]}", i + 1, ficheros.Count);
    await Task.Delay(10, call.CancellationToken);
    hechos.Add(new { fichero = ficheros[i], extension = System.IO.Path.GetExtension(ficheros[i]) });
}

call.Set("procesados", hechos.Count);
call.Log($"Terminado: {hechos.Count} ficheros");
return call.Ok(hechos);
```

En el visor verás una línea `step.progress` por fichero («Procesando a.txt · 1/3»…) y al final la línea `log`.

### Log a varios niveles

```csharp
call.Log("Empiezo");                                                         // info
call.Log("Falta el campo opcional", Microsoft.Extensions.Logging.LogLevel.Warning);   // warning
call.Log("Dato sospechoso", Microsoft.Extensions.Logging.LogLevel.Error);    // error (el step sigue)
call.Log("detalle interno", Microsoft.Extensions.Logging.LogLevel.Debug);    // no se ve en el diseñador
return call.Ok(call.Input.Value);
```

### Usar código de `shared.cs`

```csharp
// csharp/shared.cs
public static class Textos
{
    public static string Titulo(string texto)
        => texto.Length == 0 ? texto : char.ToUpperInvariant(texto[0]) + texto[1..];
}
```

```csharp
return call.Ok(new { nombre = Textos.Titulo(call.InputAs<string>() ?? "") });
```

### Reintentar con el intento a la vista

```csharp
if (call.Attempt > 1)
{
    call.Log($"Intento {call.Attempt}; el anterior falló con: {call.LastResult?.Error?.Message}");
}

int n = call.Get<int>("visitas") + 1;
call.Set("visitas", n);
return n < 3 ? call.Fail("Aún no") : call.Ok(new { visitas = n });
```

Con `maxRetries: 3` el step termina bien al tercer intento.

### Pedir un servicio de la ejecución

```csharp
var registro = (IStepRegistry?)call.Services.GetService(typeof(IStepRegistry));
return call.Ok(new { hayRegistro = registro != null });
```

## Errores frecuentes

| Mensaje | Qué pasa |
|---|---|
| `Step 'id': CS0103: The name 'x' does not exist in the current context` | Error de compilación en el cuerpo del step (cualquier `CSxxxx`), con su línea. «Validar» y «Comprobar» lo avisan; con errores la ejecución no arranca. |
| `CS0161 … (in the method generated for the step: does every path of the code return an IStepResult?)` | Algún camino del código no devuelve nada. Termina con `return call.Ok(…);`. |
| `WFCS008: The code of a step must stay inside its method…` | El cuerpo cierra el método (una `}` de más) y declara otros miembros o tipos. Los tipos van en `shared.cs`. |
| `the package is not trusted to run C# code in this run.` | El paquete no es de confianza: confía en él y vuelve a ejecutar. |
| `the code returned null: return call.Ok(...) or call.Fail(...).` | El cuerpo devolvió `null`. |
| `CSharpStep 'id' failed: NullReferenceException: … (workflow.yaml, line N)` | Una excepción sin capturar; `N` es la línea del YAML. |
| `CSharpStep 'id' failed: JsonSerializationException: …` | El valor de `call.Ok` o `call.Set` no se puede convertir a JSON. |
| `there is no compiled C# unit…` | Quien ejecuta el workflow no compiló el código del paquete (no ocurre al ejecutar desde el diseñador). |
| `Step id exceeded its limit of N s` | Venció el límite de tiempo del step. Pasa `call.CancellationToken` a lo que tarde para que tu código se entere. |
| `NuGet: …` | No se pudieron preparar los paquetes NuGet del paquete, y sin ellos no hay unidad. |
