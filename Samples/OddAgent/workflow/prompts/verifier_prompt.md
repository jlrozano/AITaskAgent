Documento de tarea: {{ context.taskDoc ?? ninguno }}
(Si pone «ninguno», la especificación es la petición literal: {{ context.userMessage }})

Plan: {{ context.plan | json }}

Evidencia del escritor (RED y GREEN por lote, con comandos y cola de salida): {{ context.evidence | json }}
Regresión completa (comando, código de salida y cola del resultado): {{ context.regression | json ?? no se ejecutó }}

Devuelve un veredicto por cada S# y, en `failedTasks`, las tareas con un blocker.
