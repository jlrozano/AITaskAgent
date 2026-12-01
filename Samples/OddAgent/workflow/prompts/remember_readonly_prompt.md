Proyecto de memoria (primer nivel del `path` y valor de `project`): {{ context.projectName ?? sin determinar }}
conversationId (para `memory_session_summary`): {{ context.conversationId ?? sin determinar }}

Guarda la memoria del turno (solo lectura: no hubo cambios, ni tests, ni informe final).
Petición (literal): {{ context.userMessage }}
Hallazgos duraderos que declaró el modelo al responder (leídos con tools de lectura, NO probados por ejecución): {{ context.readonlyFindings | json }}
Respuesta que se dio al usuario: {{ context.readonlyResponse }}

Guarda esos hallazgos con la etiqueta «Hallazgos a revisar» (nunca como «Verificado»), cada uno con su `ruta:línea`.
