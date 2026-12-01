Petición: {{ context.userMessage }}
Preguntas que se hicieron al usuario tras la petición y sus respuestas (vacío si no hubo): {{ context.userAnswers | json }}

Ámbito: el repositorio de documentos md en {{ context.docsRoot }}, organizado en como máximo cuatro niveles (proyecto, área, funcionalidad, tarea).
Localiza las decisiones ya tomadas, las especificaciones y los documentos de tarea abiertos que afecten a la petición. Si un documento de tarea abierto ya la cubre, dilo en `summary`.

Lo que ya halló el scout (parte de ahí y no lo repitas): {{ context.scout | json }}
Memoria recordada: {{ context.memory }}
