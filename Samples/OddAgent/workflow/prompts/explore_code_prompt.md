Petición: {{ context.userMessage }}
Preguntas que se hicieron al usuario tras la petición y sus respuestas (vacío si no hubo): {{ context.userAnswers | json }}

Ámbito: el código en {{ context.repoRoot }}.
Localiza dónde habría que tocar. Localiza también qué comportamiento existente usa el mismo código (opciones compartidas, parsers, helpers, validación) y qué función existente ya crea o modifica el estado compartido que la petición toca.

Lo que ya halló el scout (parte de ahí y no lo repitas): {{ context.scout | json }}
Memoria recordada: {{ context.memory }}
