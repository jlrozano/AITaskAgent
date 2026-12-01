Escribe el documento de tarea en {{ context.docsRoot }}/tasks/ con el nombre indicado en `docName` del plan.

Plan:
{{ context.plan | json }}

Petición original (va literal tras `L1: `):
{{ context.userMessage }}

Problemas del intento anterior, si los hubo (corrígelos): {{ context.docProblems | json ?? ninguno }}
