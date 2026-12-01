Fase RED de la tarea {{ input.id }}: {{ input.title }}
Specs que cubre (id y texto literal):
{{ input.specLines ?? sin texto de S#: usa el título de la tarea }}
Rutas permitidas: {{ input.paths | json }}
Filtro del test enfocado: {{ input.testFilter }}
Repositorio: {{ context.repoRoot }}
Hallazgos del scout (dónde vive qué; son lecturas previas, no pruebas: contrástalos al leer los ficheros): {{ context.scout | json ?? ninguno }}

Escribe el test, con ese filtro, de modo que falle EN EJECUCIÓN por la razón correcta. No implementes la lógica todavía.
Si el test usa un símbolo que no existe (método, clase, propiedad), crea PRIMERO su esqueleto mínimo compilable en el fichero de producción (dentro de las rutas permitidas): firma definitiva y cuerpo que lanza `NotImplementedException` o devuelve un valor neutro incorrecto, sin lógica real. Después escribe el test. Un test que no compila no es un RED: el flujo lo rechaza.
Si no puedes crear el esqueleto dentro de las rutas permitidas, para y dilo en lugar de escribir un test que no compila.

Veredicto previo del verificador, si rechazó esta tarea: {{ context.lastVerdict | json ?? ninguno }}
Si la tarea fue rechazada, el test debe reproducir ese fallo antes de arreglarlo.

Respuesta a tu petición de permiso, si la hubo: {{ context.permissionReply ?? ninguna }}
Si te lo concedieron, repite el comando; si te lo denegaron, no lo pidas otra vez: busca otra vía o dilo.
