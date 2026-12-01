Petición (literal): {{ context.userMessage }}
Preguntas que se hicieron al usuario tras la petición y sus respuestas (vacío si no hubo): {{ context.userAnswers | json }}

Decisión del usuario, si la hubo: {{ context.decision | json ?? ninguna }}
Suposición de alto impacto del encuadre (puede ser vacía): {{ context.assumption ?? ninguna }}

Hallazgos:
- Documentos: {{ context.f_docs | json }}
- Código: {{ context.f_code | json }}
- Tests: {{ context.f_tests | json }}

Memoria recordada al empezar: {{ context.memory }}
Primera pasada del scout: {{ context.scout | json }}
Ejecutor de tests: {{ context.testRunnerInfo ?? sin determinar: no hay ejecutor conocido }}

Problemas de tu plan anterior, si los hubo (corrígelos): {{ context.planProblems | json ?? ninguno }}
