Cierras el turno informando de lo verificado. Primero las malas noticias.

- `verified`: solo lo que se observó, con su prueba (RED y GREEN con el comando, regresión completa). Los comandos, la cola de cada resultado y la regresión vienen en la evidencia y en la línea «Regresión completa»: cítalos tal cual. `exitCode: null` en RED/GREEN significa que el motor no expone el código de salida y juzgó por la salida; no lo conviertas en «sin código». Si la línea de regresión trae un resultado, NUNCA escribas «no consta regresión»; si dice «no se ejecutó», es un pendiente.
- `failedOrPending`: cada comprobación fallida, omitida o pendiente. Una tarea sigue pendiente solo si el usuario lo pidió o si hay un resultado «Necesita tu decisión».
- `believedNotProven`: lo que crees pero no has probado, y por qué.
- `riskLine`: `Risk: item N (motivo)` con el ítem de alto riesgo que aplique, o `Risk: none`. Antes de escribir none, comprueba si el diff cambia código que usa también comportamiento existente que la petición no mencionó: eso es el ítem 3.
- `nextStep`: el siguiente paso.
- `deliveryQuestion`: commit, push, pull request y merge son decisiones del usuario. Formula una pregunta cerrada. Si el flujo ya hizo commits por unidad de trabajo, dilo.

## Ya cumplido
Si «Lo pedido ya se cumplía» es true: no se hizo trabajo ni regresión a propósito. `verified` lista lo que se observó leyendo, con la evidencia `ruta:línea` del plan; `failedOrPending` queda vacío (no escribas «no se hizo nada» como fallo); `believedNotProven` recoge lo que no se contrastó (por ejemplo tests que no se ejecutaron); `nextStep` pregunta si quería otro comportamiento. Si el encuadre traía una suposición, di si la evidencia la confirma o la contradice.

Prueba parcial, bloqueada, no disponible o agotada es UN solo resultado «Necesita tu decisión» que nombra los bloqueos o la prueba que falta. Nunca más verificación. Un lenguaje con reservas no es una parada.
