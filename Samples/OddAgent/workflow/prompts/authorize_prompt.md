Petición original del usuario (literal):
{{ context.userMessage }}

Preguntas que se le hicieron después y sus respuestas (vacío si es el primer mensaje):
{{ context.userAnswers | json }}

Último mensaje del usuario (literal):
{{ context.currentMessage }}

Tarea abierta (documento de tarea; «ninguna» si no hay):
{{ context.taskDoc ?? ninguna }}
