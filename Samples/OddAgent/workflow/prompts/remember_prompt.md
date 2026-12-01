Proyecto de memoria (primer nivel del `path` y valor de `project`): {{ context.projectName ?? sin determinar }}
conversationId (para `memory_session_summary`): {{ context.conversationId ?? sin determinar }}

Petición (literal): {{ context.userMessage }}
Decisión del usuario, si la hubo: {{ context.decision | json ?? ninguna }}
Suposición de alto impacto del encuadre (puede ser vacía): {{ context.assumption ?? ninguna }}
Documento de tarea: {{ context.taskDoc ?? ninguno }}
Lo pedido ya se cumplía antes de empezar (alreadySatisfied del plan): {{ context.satisfied | json ?? false }}

Hallazgos del scout (leídos, no probados por ejecución): {{ context.scout | json }}
Plan: {{ context.plan | json }}
Tareas hechas: {{ context.done | json }}
Evidencia: {{ context.evidence | json }}
Regresión completa (comando, código de salida y cola del resultado): {{ context.regression | json ?? no se ejecutó }}
Último veredicto del verificador: {{ context.lastVerdict | json ?? ninguno: el verificador no se ejecutó }}

Guarda la memoria del turno. Informe final (la fuente de lo verificado y de lo creído):
{{ context.finalReport | json }}
