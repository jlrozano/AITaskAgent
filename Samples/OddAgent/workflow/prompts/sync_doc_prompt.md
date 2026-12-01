Actualiza el documento de tarea {{ context.taskDoc }}:
- Cambia `[ ]` por `[x]` en las tareas hechas: {{ context.done | json }}.
- Añade al `## Log` la evidencia de esta vuelta: {{ context.evidence | json }}.
- No reescribas nada más. Un cambio de requisito reabre solo su tarea.
