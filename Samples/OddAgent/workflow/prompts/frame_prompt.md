Petición (literal): {{ context.userMessage }}
Preguntas que se hicieron al usuario tras la petición y sus respuestas (vacío si no hubo): {{ context.userAnswers | json }}

Hallazgos de los exploradores:
- Documentos: {{ context.f_docs | json }}
- Código: {{ context.f_code | json }}
- Tests: {{ context.f_tests | json }}

Memoria recordada al empezar: {{ context.memory }}
Primera pasada del scout: {{ context.scout | json }}
