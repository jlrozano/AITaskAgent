Petición: {{ context.userMessage }}
Preguntas que se hicieron al usuario tras la petición y sus respuestas (vacío si no hubo): {{ context.userAnswers | json }}

Ámbito: los tests en {{ context.repoRoot }}.
Localiza los tests que cubren el comportamiento afectado y el comando exacto para ejecutarlos enfocados y completos; ponlo en `testRunner`. Si no hay un test determinista ejecutable, dilo en `risks`.

Lo que ya halló el scout (parte de ahí y no lo repitas): {{ context.scout | json }}
Memoria recordada: {{ context.memory }}
