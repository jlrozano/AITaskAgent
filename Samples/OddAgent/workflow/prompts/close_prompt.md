Petición (literal): {{ context.userMessage }}
Suposición de alto impacto del encuadre (puede ser vacía): {{ context.assumption ?? ninguna }}
Plan: {{ context.plan | json }}
Lo pedido ya se cumplía antes de empezar (alreadySatisfied del plan): {{ context.satisfied | json ?? false }}
Evidencia de que ya se cumplía, si aplica: {{ context.plan.evidence ?? ninguna }}
Tareas hechas: {{ context.done | json }}
La evidencia lista, por iteración y tarea, `redCommand`/`red` (comando y cola del RED), `greenCommand`/`green` (comando y cola del GREEN) y `regression` (comando, código de salida y cola de la regresión).
Evidencia: {{ context.evidence | json }}
Regresión completa (comando, código de salida y cola del resultado): {{ context.regression | json ?? no se ejecutó }}
Último veredicto del verificador: {{ context.lastVerdict | json ?? ninguno: el verificador no se ejecutó }}
Hallazgos del scout (lo leído antes de planificar): {{ context.scout | json ?? ninguno }}
