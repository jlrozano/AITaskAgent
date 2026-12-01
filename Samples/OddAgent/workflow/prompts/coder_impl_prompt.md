Fase GREEN de la tarea {{ input.id }}: {{ input.title }}
Specs que cubre (id y texto literal):
{{ input.specLines ?? sin texto de S#: usa el título de la tarea }}
Rutas permitidas: {{ input.paths | json }}
Filtro del test enfocado: {{ input.testFilter }}
Repositorio: {{ context.repoRoot }}
Hallazgos del scout (dónde vive qué; son lecturas previas, no pruebas: contrástalos al leer los ficheros): {{ context.scout | json ?? ninguno }}
Salida del RED observado por el flujo (cola; el test falla por esto): {{ input.redTail ?? no disponible }}

El test ya existe y se ha observado fallar. Implementa lo mínimo para que pase, solo dentro de las rutas permitidas.
Si en la fase RED se dejó un esqueleto (cuerpo que lanza `NotImplementedException` o devuelve un valor neutro), complétalo: sustitúyelo por la lógica real sin cambiar su firma, y no dejes ningún `NotImplementedException` ni valor de relleno.
Cuando termines, di qué S# has cubierto y cuáles no has podido cubrir.

Respuesta a tu petición de permiso, si la hubo: {{ context.permissionReply ?? ninguna }}
Si te lo concedieron, repite el comando; si te lo denegaron, no lo pidas otra vez: busca otra vía o dilo.
