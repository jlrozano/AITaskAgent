{{ context.userMessage }}

Preguntas que se hicieron al usuario tras la petición y sus respuestas (vacío si no hubo): {{ context.userAnswers | json }}

Repositorio: {{ context.repoRoot }}
Documentos del proyecto: {{ context.docsRoot }}

Memoria recordada al empezar (puede estar vacía; contrástala con lo que leas): {{ context.memory }}
Tienes `memory_search` y `memory_context` para consultar más memoria.
