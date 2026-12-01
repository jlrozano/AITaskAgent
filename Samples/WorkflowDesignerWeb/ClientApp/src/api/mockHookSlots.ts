// Slots de hooks tal como los emite el servidor real (HookStubs.Describe, 2026-10-23; regenerado el 2026-10-24 con selectConversation y los slots síncronos abiertos a JavaScript): forma «after» sin next, firmas aceptadas,
// lenguajes, cabeceras con solo la estructura de args y miembros JS. Generado desde `workflow-designer list-steps --json`; si cambia
// el servidor, regenéralo igual (GroupStep: base; LlmStep: los suyos además).
import type { HookSlotDto } from './types';

export const MOCK_BASE_HOOK_SLOTS: HookSlotDto[] = [
  {
    "name": "postProcess",
    "signature": "Func<PostProcessArgs, Task>",
    "description": "After each successful attempt, before validation: may replace args.Result.",
    "returnType": "Task",
    "parameters": [
      {
        "type": "PostProcessArgs",
        "name": "args"
      }
    ],
    "unitCompatible": true,
    "header": "// args: PostProcessArgs\n//   Step: StepBase — solo lectura\n//   Input: IStepResult — solo lectura\n//   Context: PipelineContext — solo lectura\n//   Attempt: int — solo lectura\n//   CancellationToken: CancellationToken — solo lectura\n//   Result: IStepResult — lectura/escritura\n//   IsSuspended: bool — solo lectura",
    "signatures": [
      "Func<PostProcessArgs, Task>",
      "HookAround<PostProcessArgs, IStepResult>"
    ],
    "languages": [
      "csharp",
      "javascript"
    ],
    "jsHeader": "// args\n//   step: { name: string } — solo lectura\n//   attempt: number — solo lectura\n//   input: JSON — solo lectura\n//   result: JSON — lectura/escritura\n//   isSuspended: boolean — solo lectura\n//   vars: objeto — lectura/escritura",
    "jsMembers": [
      {
        "path": "args.step",
        "type": "{ name: string }",
        "access": "solo lectura",
        "meaning": "{ name }: el id del step en el YAML.",
        "resultValidator": true
      },
      {
        "path": "args.step.name",
        "type": "string",
        "access": "solo lectura",
        "meaning": "el id del step.",
        "resultValidator": true
      },
      {
        "path": "args.attempt",
        "type": "number",
        "access": "solo lectura",
        "meaning": "número de intento (1 en el primero).",
        "resultValidator": true
      },
      {
        "path": "args.input",
        "type": "JSON",
        "access": "solo lectura",
        "meaning": "el valor de la entrada del step (resultado del anterior).",
        "resultValidator": true
      },
      {
        "path": "args.result",
        "type": "JSON",
        "access": "lectura/escritura",
        "meaning": "el valor del resultado del intento; cámbialo por dentro o asigna otro.",
        "resultValidator": true
      },
      {
        "path": "args.isSuspended",
        "type": "boolean",
        "access": "solo lectura",
        "meaning": "true si el resultado trae datos de suspensión.",
        "resultValidator": true
      },
      {
        "path": "args.vars",
        "type": "objeto",
        "access": "lectura/escritura",
        "meaning": "variables del pipeline que son JSON; lo que escribas se aplica al terminar, como un parche.",
        "resultValidator": true
      }
    ],
    "help": "hook.postProcess"
  },
  {
    "name": "onFinalize",
    "signature": "Func<FinalizeArgs, Task>",
    "description": "Once, after the last attempt (success or error).",
    "returnType": "Task",
    "parameters": [
      {
        "type": "FinalizeArgs",
        "name": "args"
      }
    ],
    "unitCompatible": true,
    "header": "// args: FinalizeArgs\n//   Step: StepBase — solo lectura\n//   Result: IStepResult — solo lectura\n//   Context: PipelineContext — solo lectura\n//   CancellationToken: CancellationToken — solo lectura",
    "signatures": [
      "Func<FinalizeArgs, Task>"
    ],
    "languages": [
      "csharp",
      "javascript"
    ],
    "jsHeader": "// args\n//   step: { name: string } — solo lectura\n//   result: JSON — solo lectura\n//   hasError: boolean — solo lectura\n//   error: string | null — solo lectura\n//   vars: objeto — lectura/escritura",
    "jsMembers": [
      {
        "path": "args.step",
        "type": "{ name: string }",
        "access": "solo lectura",
        "meaning": "{ name }: el id del step en el YAML.",
        "resultValidator": true
      },
      {
        "path": "args.step.name",
        "type": "string",
        "access": "solo lectura",
        "meaning": "el id del step.",
        "resultValidator": true
      },
      {
        "path": "args.result",
        "type": "JSON",
        "access": "solo lectura",
        "meaning": "el valor del resultado final (null si acabó en error).",
        "resultValidator": true
      },
      {
        "path": "args.hasError",
        "type": "boolean",
        "access": "solo lectura",
        "meaning": "true si el step acabó en error.",
        "resultValidator": true
      },
      {
        "path": "args.error",
        "type": "string | null",
        "access": "solo lectura",
        "meaning": "el mensaje del error, o null.",
        "resultValidator": true
      },
      {
        "path": "args.vars",
        "type": "objeto",
        "access": "lectura/escritura",
        "meaning": "variables del pipeline que son JSON; lo que escribas se aplica al terminar, como un parche.",
        "resultValidator": true
      }
    ],
    "help": "hook.onFinalize"
  },
  {
    "name": "enrichActivityBefore",
    "signature": "Action<EnrichActivityArgs>",
    "description": "Adds OpenTelemetry tags before execution.",
    "returnType": "void",
    "parameters": [
      {
        "type": "EnrichActivityArgs",
        "name": "args"
      }
    ],
    "unitCompatible": true,
    "header": "// args: EnrichActivityArgs\n//   Step: StepBase — solo lectura\n//   Activity: Activity? — solo lectura\n//   Input: IStepResult? — solo lectura\n//   Result: IStepResult? — solo lectura\n//   Context: PipelineContext — solo lectura",
    "signatures": [
      "Action<EnrichActivityArgs>"
    ],
    "languages": [
      "csharp",
      "javascript"
    ],
    "jsHeader": "// args\n//   step: { name: string } — solo lectura\n//   activity: { traceId: string, spanId: string, parentSpanId: string | null, operationName: string } | null — solo lectura\n//   displayName: string | null — lectura/escritura\n//   tags: JSON — lectura/escritura\n//   input: JSON — solo lectura\n//   result: JSON — solo lectura\n//   vars: objeto — lectura/escritura",
    "jsMembers": [
      {
        "path": "args.step",
        "type": "{ name: string }",
        "access": "solo lectura",
        "meaning": "{ name }: el id del step en el YAML.",
        "resultValidator": true
      },
      {
        "path": "args.step.name",
        "type": "string",
        "access": "solo lectura",
        "meaning": "el id del step.",
        "resultValidator": true
      },
      {
        "path": "args.activity",
        "type": "{ traceId: string, spanId: string, parentSpanId: string | null, operationName: string } | null",
        "access": "solo lectura",
        "meaning": "el span del step (solo sus identificadores); null si nadie escucha las trazas.",
        "resultValidator": true
      },
      {
        "path": "args.activity.traceId",
        "type": "string",
        "access": "solo lectura",
        "meaning": "id de la traza.",
        "resultValidator": true
      },
      {
        "path": "args.activity.spanId",
        "type": "string",
        "access": "solo lectura",
        "meaning": "id del span del step.",
        "resultValidator": true
      },
      {
        "path": "args.activity.parentSpanId",
        "type": "string | null",
        "access": "solo lectura",
        "meaning": "id del span padre, o null.",
        "resultValidator": true
      },
      {
        "path": "args.activity.operationName",
        "type": "string",
        "access": "solo lectura",
        "meaning": "nombre de operación del span.",
        "resultValidator": true
      },
      {
        "path": "args.displayName",
        "type": "string | null",
        "access": "lectura/escritura",
        "meaning": "nombre visible del span; asígnale otro (null = el de operación).",
        "resultValidator": true
      },
      {
        "path": "args.tags",
        "type": "JSON",
        "access": "lectura/escritura",
        "meaning": "etiquetas del span { nombre: valor }; añade, cambia o borra: se aplican con SetTag.",
        "resultValidator": true
      },
      {
        "path": "args.input",
        "type": "JSON",
        "access": "solo lectura",
        "meaning": "el valor de la entrada; null en enrichActivityAfter.",
        "resultValidator": true
      },
      {
        "path": "args.result",
        "type": "JSON",
        "access": "solo lectura",
        "meaning": "el valor del resultado final; null antes de ejecutar o si acabó en error.",
        "resultValidator": true
      },
      {
        "path": "args.vars",
        "type": "objeto",
        "access": "lectura/escritura",
        "meaning": "variables del pipeline que son JSON; lo que escribas se aplica al terminar, como un parche.",
        "resultValidator": true
      }
    ],
    "help": "hook.enrichActivityBefore"
  },
  {
    "name": "enrichActivityAfter",
    "signature": "Action<EnrichActivityArgs>",
    "description": "Adds OpenTelemetry tags after execution.",
    "returnType": "void",
    "parameters": [
      {
        "type": "EnrichActivityArgs",
        "name": "args"
      }
    ],
    "unitCompatible": true,
    "header": "// args: EnrichActivityArgs\n//   Step: StepBase — solo lectura\n//   Activity: Activity? — solo lectura\n//   Input: IStepResult? — solo lectura\n//   Result: IStepResult? — solo lectura\n//   Context: PipelineContext — solo lectura",
    "signatures": [
      "Action<EnrichActivityArgs>"
    ],
    "languages": [
      "csharp",
      "javascript"
    ],
    "jsHeader": "// args\n//   step: { name: string } — solo lectura\n//   activity: { traceId: string, spanId: string, parentSpanId: string | null, operationName: string } | null — solo lectura\n//   displayName: string | null — lectura/escritura\n//   tags: JSON — lectura/escritura\n//   input: JSON — solo lectura\n//   result: JSON — solo lectura\n//   vars: objeto — lectura/escritura",
    "jsMembers": [
      {
        "path": "args.step",
        "type": "{ name: string }",
        "access": "solo lectura",
        "meaning": "{ name }: el id del step en el YAML.",
        "resultValidator": true
      },
      {
        "path": "args.step.name",
        "type": "string",
        "access": "solo lectura",
        "meaning": "el id del step.",
        "resultValidator": true
      },
      {
        "path": "args.activity",
        "type": "{ traceId: string, spanId: string, parentSpanId: string | null, operationName: string } | null",
        "access": "solo lectura",
        "meaning": "el span del step (solo sus identificadores); null si nadie escucha las trazas.",
        "resultValidator": true
      },
      {
        "path": "args.activity.traceId",
        "type": "string",
        "access": "solo lectura",
        "meaning": "id de la traza.",
        "resultValidator": true
      },
      {
        "path": "args.activity.spanId",
        "type": "string",
        "access": "solo lectura",
        "meaning": "id del span del step.",
        "resultValidator": true
      },
      {
        "path": "args.activity.parentSpanId",
        "type": "string | null",
        "access": "solo lectura",
        "meaning": "id del span padre, o null.",
        "resultValidator": true
      },
      {
        "path": "args.activity.operationName",
        "type": "string",
        "access": "solo lectura",
        "meaning": "nombre de operación del span.",
        "resultValidator": true
      },
      {
        "path": "args.displayName",
        "type": "string | null",
        "access": "lectura/escritura",
        "meaning": "nombre visible del span; asígnale otro (null = el de operación).",
        "resultValidator": true
      },
      {
        "path": "args.tags",
        "type": "JSON",
        "access": "lectura/escritura",
        "meaning": "etiquetas del span { nombre: valor }; añade, cambia o borra: se aplican con SetTag.",
        "resultValidator": true
      },
      {
        "path": "args.input",
        "type": "JSON",
        "access": "solo lectura",
        "meaning": "el valor de la entrada; null en enrichActivityAfter.",
        "resultValidator": true
      },
      {
        "path": "args.result",
        "type": "JSON",
        "access": "solo lectura",
        "meaning": "el valor del resultado final; null antes de ejecutar o si acabó en error.",
        "resultValidator": true
      },
      {
        "path": "args.vars",
        "type": "objeto",
        "access": "lectura/escritura",
        "meaning": "variables del pipeline que son JSON; lo que escribas se aplica al terminar, como un parche.",
        "resultValidator": true
      }
    ],
    "help": "hook.enrichActivityAfter"
  },
  {
    "name": "enrichStarted",
    "signature": "Func<EnrichStartedArgs, StepStartedEvent>",
    "description": "Transforms the step-started event.",
    "returnType": "global::AITaskAgent.Observability.Events.StepStartedEvent",
    "parameters": [
      {
        "type": "EnrichStartedArgs",
        "name": "args"
      }
    ],
    "unitCompatible": true,
    "header": "// args: EnrichStartedArgs\n//   Step: StepBase — solo lectura\n//   BaseEvent: StepStartedEvent — solo lectura\n//   Input: IStepResult — solo lectura\n//   Context: PipelineContext — solo lectura",
    "signatures": [
      "Func<EnrichStartedArgs, StepStartedEvent>"
    ],
    "languages": [
      "csharp",
      "javascript"
    ],
    "jsHeader": "// args\n//   step: { name: string } — solo lectura\n//   event: { eventType: string, stepName: string, stepPath: string | null, correlationId: string | null, timestamp: string, attemptNumber: number } — solo lectura\n//   additionalData: JSON — lectura/escritura\n//   suppressFromUser: boolean — lectura/escritura\n//   input: JSON — solo lectura\n//   vars: objeto — lectura/escritura",
    "jsMembers": [
      {
        "path": "args.step",
        "type": "{ name: string }",
        "access": "solo lectura",
        "meaning": "{ name }: el id del step en el YAML.",
        "resultValidator": true
      },
      {
        "path": "args.step.name",
        "type": "string",
        "access": "solo lectura",
        "meaning": "el id del step.",
        "resultValidator": true
      },
      {
        "path": "args.event",
        "type": "{ eventType: string, stepName: string, stepPath: string | null, correlationId: string | null, timestamp: string, attemptNumber: number }",
        "access": "solo lectura",
        "meaning": "el evento de inicio que se publicaría (solo lectura).",
        "resultValidator": true
      },
      {
        "path": "args.event.eventType",
        "type": "string",
        "access": "solo lectura",
        "meaning": "tipo del evento.",
        "resultValidator": true
      },
      {
        "path": "args.event.stepName",
        "type": "string",
        "access": "solo lectura",
        "meaning": "nombre del step en el evento.",
        "resultValidator": true
      },
      {
        "path": "args.event.stepPath",
        "type": "string | null",
        "access": "solo lectura",
        "meaning": "ruta del step en el árbol, o null.",
        "resultValidator": true
      },
      {
        "path": "args.event.correlationId",
        "type": "string | null",
        "access": "solo lectura",
        "meaning": "id de la ejecución, o null.",
        "resultValidator": true
      },
      {
        "path": "args.event.timestamp",
        "type": "string",
        "access": "solo lectura",
        "meaning": "fecha y hora del evento (ISO 8601).",
        "resultValidator": true
      },
      {
        "path": "args.event.attemptNumber",
        "type": "number",
        "access": "solo lectura",
        "meaning": "número de intento (1 en el primero).",
        "resultValidator": true
      },
      {
        "path": "args.additionalData",
        "type": "JSON",
        "access": "lectura/escritura",
        "meaning": "datos adicionales del evento (objeto o null); cámbialos: el evento se rehace con ellos.",
        "resultValidator": true
      },
      {
        "path": "args.suppressFromUser",
        "type": "boolean",
        "access": "lectura/escritura",
        "meaning": "true oculta el evento al usuario final.",
        "resultValidator": true
      },
      {
        "path": "args.input",
        "type": "JSON",
        "access": "solo lectura",
        "meaning": "el valor de la entrada del step.",
        "resultValidator": true
      },
      {
        "path": "args.vars",
        "type": "objeto",
        "access": "lectura/escritura",
        "meaning": "variables del pipeline que son JSON; lo que escribas se aplica al terminar, como un parche.",
        "resultValidator": true
      }
    ],
    "help": "hook.enrichStarted"
  },
  {
    "name": "enrichCompleted",
    "signature": "Func<EnrichCompletedArgs, IStepCompletedEvent>",
    "description": "Transforms the step-completed event.",
    "returnType": "global::AITaskAgent.Observability.Events.IStepCompletedEvent",
    "parameters": [
      {
        "type": "EnrichCompletedArgs",
        "name": "args"
      }
    ],
    "unitCompatible": true,
    "header": "// args: EnrichCompletedArgs\n//   Step: StepBase — solo lectura\n//   BaseEvent: IStepCompletedEvent — solo lectura\n//   Result: IStepResult — solo lectura\n//   Context: PipelineContext — solo lectura",
    "signatures": [
      "Func<EnrichCompletedArgs, IStepCompletedEvent>"
    ],
    "languages": [
      "csharp",
      "javascript"
    ],
    "jsHeader": "// args\n//   step: { name: string } — solo lectura\n//   event: { eventType: string, stepName: string, stepPath: string | null, correlationId: string | null, timestamp: string, success: boolean | null, durationMs: number, errorMessage: string | null } — solo lectura\n//   additionalData: JSON — lectura/escritura\n//   suppressFromUser: boolean — lectura/escritura\n//   result: JSON — solo lectura\n//   hasError: boolean — solo lectura\n//   vars: objeto — lectura/escritura",
    "jsMembers": [
      {
        "path": "args.step",
        "type": "{ name: string }",
        "access": "solo lectura",
        "meaning": "{ name }: el id del step en el YAML.",
        "resultValidator": true
      },
      {
        "path": "args.step.name",
        "type": "string",
        "access": "solo lectura",
        "meaning": "el id del step.",
        "resultValidator": true
      },
      {
        "path": "args.event",
        "type": "{ eventType: string, stepName: string, stepPath: string | null, correlationId: string | null, timestamp: string, success: boolean | null, durationMs: number, errorMessage: string | null }",
        "access": "solo lectura",
        "meaning": "el evento de fin que se publicaría (solo lectura).",
        "resultValidator": true
      },
      {
        "path": "args.event.eventType",
        "type": "string",
        "access": "solo lectura",
        "meaning": "tipo del evento.",
        "resultValidator": true
      },
      {
        "path": "args.event.stepName",
        "type": "string",
        "access": "solo lectura",
        "meaning": "nombre del step en el evento.",
        "resultValidator": true
      },
      {
        "path": "args.event.stepPath",
        "type": "string | null",
        "access": "solo lectura",
        "meaning": "ruta del step en el árbol, o null.",
        "resultValidator": true
      },
      {
        "path": "args.event.correlationId",
        "type": "string | null",
        "access": "solo lectura",
        "meaning": "id de la ejecución, o null.",
        "resultValidator": true
      },
      {
        "path": "args.event.timestamp",
        "type": "string",
        "access": "solo lectura",
        "meaning": "fecha y hora del evento (ISO 8601).",
        "resultValidator": true
      },
      {
        "path": "args.event.success",
        "type": "boolean | null",
        "access": "solo lectura",
        "meaning": "true si el step terminó bien; null en un evento que no es del motor.",
        "resultValidator": true
      },
      {
        "path": "args.event.durationMs",
        "type": "number",
        "access": "solo lectura",
        "meaning": "duración del step en milisegundos.",
        "resultValidator": true
      },
      {
        "path": "args.event.errorMessage",
        "type": "string | null",
        "access": "solo lectura",
        "meaning": "mensaje de error, o null.",
        "resultValidator": true
      },
      {
        "path": "args.additionalData",
        "type": "JSON",
        "access": "lectura/escritura",
        "meaning": "datos adicionales del evento (tokens, coste...); cámbialos: el evento se rehace con ellos.",
        "resultValidator": true
      },
      {
        "path": "args.suppressFromUser",
        "type": "boolean",
        "access": "lectura/escritura",
        "meaning": "true oculta el evento al usuario final.",
        "resultValidator": true
      },
      {
        "path": "args.result",
        "type": "JSON",
        "access": "solo lectura",
        "meaning": "el valor del resultado final (null si acabó en error).",
        "resultValidator": true
      },
      {
        "path": "args.hasError",
        "type": "boolean",
        "access": "solo lectura",
        "meaning": "true si el step acabó en error.",
        "resultValidator": true
      },
      {
        "path": "args.vars",
        "type": "objeto",
        "access": "lectura/escritura",
        "meaning": "variables del pipeline que son JSON; lo que escribas se aplica al terminar, como un parche.",
        "resultValidator": true
      }
    ],
    "help": "hook.enrichCompleted"
  }
];

export const MOCK_LLM_HOOK_SLOTS: HookSlotDto[] = [
  {
    "name": "buildUserMessage",
    "signature": "Func<BuildMessageArgs, Task>",
    "description": "Builds the user message: args.Message holds the step's own one; change it.",
    "returnType": "Task",
    "parameters": [
      {
        "type": "global::AITaskAgent.LLM.Steps.BuildMessageArgs",
        "name": "args"
      }
    ],
    "unitCompatible": true,
    "header": "// args: BuildMessageArgs\n//   Step: BaseLlmStep — solo lectura\n//   Input: IStepResult — solo lectura\n//   Context: PipelineContext — solo lectura\n//   Message: string? — lectura/escritura",
    "signatures": [
      "Func<BuildMessageArgs, Task>",
      "HookAround<BuildMessageArgs, string>"
    ],
    "languages": [
      "csharp",
      "javascript"
    ],
    "jsHeader": "// args\n//   step: { name: string } — solo lectura\n//   input: JSON — solo lectura\n//   message: string | null — lectura/escritura\n//   vars: objeto — lectura/escritura",
    "jsMembers": [
      {
        "path": "args.step",
        "type": "{ name: string }",
        "access": "solo lectura",
        "meaning": "{ name }: el id del step en el YAML.",
        "resultValidator": true
      },
      {
        "path": "args.step.name",
        "type": "string",
        "access": "solo lectura",
        "meaning": "el id del step.",
        "resultValidator": true
      },
      {
        "path": "args.input",
        "type": "JSON",
        "access": "solo lectura",
        "meaning": "el valor de la entrada del step.",
        "resultValidator": true
      },
      {
        "path": "args.message",
        "type": "string | null",
        "access": "lectura/escritura",
        "meaning": "el mensaje que se envía: trae el del step; asígnale otro texto (null = ninguno).",
        "resultValidator": true
      },
      {
        "path": "args.vars",
        "type": "objeto",
        "access": "lectura/escritura",
        "meaning": "variables del pipeline que son JSON; lo que escribas se aplica al terminar, como un parche.",
        "resultValidator": true
      }
    ],
    "help": "hook.buildUserMessage"
  },
  {
    "name": "buildSystemMessage",
    "signature": "Func<BuildMessageArgs, Task>",
    "description": "Builds the system message: args.Message holds the step's own one; change it.",
    "returnType": "Task",
    "parameters": [
      {
        "type": "global::AITaskAgent.LLM.Steps.BuildMessageArgs",
        "name": "args"
      }
    ],
    "unitCompatible": true,
    "header": "// args: BuildMessageArgs\n//   Step: BaseLlmStep — solo lectura\n//   Input: IStepResult — solo lectura\n//   Context: PipelineContext — solo lectura\n//   Message: string? — lectura/escritura",
    "signatures": [
      "Func<BuildMessageArgs, Task>",
      "HookAround<BuildMessageArgs, string>"
    ],
    "languages": [
      "csharp",
      "javascript"
    ],
    "jsHeader": "// args\n//   step: { name: string } — solo lectura\n//   input: JSON — solo lectura\n//   message: string | null — lectura/escritura\n//   vars: objeto — lectura/escritura",
    "jsMembers": [
      {
        "path": "args.step",
        "type": "{ name: string }",
        "access": "solo lectura",
        "meaning": "{ name }: el id del step en el YAML.",
        "resultValidator": true
      },
      {
        "path": "args.step.name",
        "type": "string",
        "access": "solo lectura",
        "meaning": "el id del step.",
        "resultValidator": true
      },
      {
        "path": "args.input",
        "type": "JSON",
        "access": "solo lectura",
        "meaning": "el valor de la entrada del step.",
        "resultValidator": true
      },
      {
        "path": "args.message",
        "type": "string | null",
        "access": "lectura/escritura",
        "meaning": "el mensaje que se envía: trae el del step; asígnale otro texto (null = ninguno).",
        "resultValidator": true
      },
      {
        "path": "args.vars",
        "type": "objeto",
        "access": "lectura/escritura",
        "meaning": "variables del pipeline que son JSON; lo que escribas se aplica al terminar, como un parche.",
        "resultValidator": true
      }
    ],
    "help": "hook.buildSystemMessage"
  },
  {
    "name": "configureRequest",
    "signature": "Func<ConfigureRequestArgs, LlmRequest>",
    "description": "Tweaks the LLM request before it is sent.",
    "returnType": "global::AITaskAgent.LLM.Models.LlmRequest",
    "parameters": [
      {
        "type": "global::AITaskAgent.LLM.Steps.ConfigureRequestArgs",
        "name": "args"
      }
    ],
    "unitCompatible": true,
    "header": "// args: ConfigureRequestArgs\n//   Step: BaseLlmStep — solo lectura\n//   Request: LlmRequest — solo lectura\n//   Context: PipelineContext — solo lectura",
    "signatures": [
      "Func<ConfigureRequestArgs, LlmRequest>"
    ],
    "languages": [
      "csharp",
      "javascript"
    ],
    "jsHeader": "// args\n//   step: { name: string } — solo lectura\n//   messages: JSON — solo lectura\n//   tools: JSON — solo lectura\n//   options: JSON — lectura/escritura\n//   model: string — lectura/escritura\n//   systemPrompt: string | null — lectura/escritura\n//   temperature: number | null — lectura/escritura\n//   topP: number | null — lectura/escritura\n//   maxTokens: number | null — lectura/escritura\n//   vars: objeto — lectura/escritura",
    "jsMembers": [
      {
        "path": "args.step",
        "type": "{ name: string }",
        "access": "solo lectura",
        "meaning": "{ name }: el id del step en el YAML.",
        "resultValidator": true
      },
      {
        "path": "args.step.name",
        "type": "string",
        "access": "solo lectura",
        "meaning": "el id del step.",
        "resultValidator": true
      },
      {
        "path": "args.messages",
        "type": "JSON",
        "access": "solo lectura",
        "meaning": "mensajes de la petición: role, content (y name, toolCallId, toolCalls si los hay).",
        "resultValidator": true
      },
      {
        "path": "args.tools",
        "type": "JSON",
        "access": "solo lectura",
        "meaning": "nombres de las herramientas que se ofrecen al modelo.",
        "resultValidator": true
      },
      {
        "path": "args.options",
        "type": "JSON",
        "access": "lectura/escritura",
        "meaning": "todas las opciones del proveedor; lo que dejes las sustituye.",
        "resultValidator": true
      },
      {
        "path": "args.model",
        "type": "string",
        "access": "lectura/escritura",
        "meaning": "el modelo; no puede quedar vacío.",
        "resultValidator": true
      },
      {
        "path": "args.systemPrompt",
        "type": "string | null",
        "access": "lectura/escritura",
        "meaning": "el mensaje de sistema (null = ninguno).",
        "resultValidator": true
      },
      {
        "path": "args.temperature",
        "type": "number | null",
        "access": "lectura/escritura",
        "meaning": "temperatura (número o null); gana sobre options.",
        "resultValidator": true
      },
      {
        "path": "args.topP",
        "type": "number | null",
        "access": "lectura/escritura",
        "meaning": "top-p (número o null); gana sobre options.",
        "resultValidator": true
      },
      {
        "path": "args.maxTokens",
        "type": "number | null",
        "access": "lectura/escritura",
        "meaning": "máximo de tokens de respuesta (número o null); gana sobre options.",
        "resultValidator": true
      },
      {
        "path": "args.vars",
        "type": "objeto",
        "access": "lectura/escritura",
        "meaning": "variables del pipeline que son JSON; lo que escribas se aplica al terminar, como un parche.",
        "resultValidator": true
      }
    ],
    "help": "hook.configureRequest"
  },
  {
    "name": "parseResponse",
    "signature": "Func<ParseResponseArgs, Task>",
    "description": "Parses the model response: args.Result / args.Error hold the built-in parsing; change them.",
    "returnType": "Task",
    "parameters": [
      {
        "type": "global::AITaskAgent.LLM.Steps.ParseResponseArgs",
        "name": "args"
      }
    ],
    "unitCompatible": true,
    "header": "// args: ParseResponseArgs\n//   Step: BaseLlmStep — solo lectura\n//   Response: LlmResult — solo lectura\n//   Context: PipelineContext — solo lectura\n//   Result: IStepResult? — lectura/escritura\n//   Error: string? — lectura/escritura",
    "signatures": [
      "Func<ParseResponseArgs, Task>",
      "HookAround<ParseResponseArgs, (IStepResult, string)>"
    ],
    "languages": [
      "csharp",
      "javascript"
    ],
    "jsHeader": "// args\n//   step: { name: string } — solo lectura\n//   response: { content: string, finishReason: string | null, model: string | null, tokensUsed: number | null } — solo lectura\n//   result: JSON — lectura/escritura\n//   error: string | null — lectura/escritura\n//   vars: objeto — lectura/escritura",
    "jsMembers": [
      {
        "path": "args.step",
        "type": "{ name: string }",
        "access": "solo lectura",
        "meaning": "{ name }: el id del step en el YAML.",
        "resultValidator": true
      },
      {
        "path": "args.step.name",
        "type": "string",
        "access": "solo lectura",
        "meaning": "el id del step.",
        "resultValidator": true
      },
      {
        "path": "args.response",
        "type": "{ content: string, finishReason: string | null, model: string | null, tokensUsed: number | null }",
        "access": "solo lectura",
        "meaning": "la respuesta del modelo: content, finishReason, model, tokensUsed.",
        "resultValidator": true
      },
      {
        "path": "args.response.content",
        "type": "string",
        "access": "solo lectura",
        "meaning": "el texto que devolvió el modelo.",
        "resultValidator": true
      },
      {
        "path": "args.response.finishReason",
        "type": "string | null",
        "access": "solo lectura",
        "meaning": "por qué terminó (Stop, Length, ToolCalls...).",
        "resultValidator": true
      },
      {
        "path": "args.response.model",
        "type": "string | null",
        "access": "solo lectura",
        "meaning": "el modelo que respondió.",
        "resultValidator": true
      },
      {
        "path": "args.response.tokensUsed",
        "type": "number | null",
        "access": "solo lectura",
        "meaning": "tokens usados, si el proveedor los da.",
        "resultValidator": true
      },
      {
        "path": "args.result",
        "type": "JSON",
        "access": "lectura/escritura",
        "meaning": "el valor que dio el parseo integrado (null si falló); cámbialo o asigna null.",
        "resultValidator": true
      },
      {
        "path": "args.error",
        "type": "string | null",
        "access": "lectura/escritura",
        "meaning": "motivo de rechazo: con texto el intento falla y el step reintenta.",
        "resultValidator": true
      },
      {
        "path": "args.vars",
        "type": "objeto",
        "access": "lectura/escritura",
        "meaning": "variables del pipeline que son JSON; lo que escribas se aplica al terminar, como un parche.",
        "resultValidator": true
      }
    ],
    "help": "hook.parseResponse"
  },
  {
    "name": "selectConversation",
    "signature": "Func<SelectConversationArgs, Task>",
    "description": "Decides whether the round uses the shared history (args.UseHistory) or a fresh empty conversation; must be idempotent.",
    "returnType": "Task",
    "parameters": [
      {
        "type": "global::AITaskAgent.LLM.Steps.SelectConversationArgs",
        "name": "args"
      }
    ],
    "unitCompatible": true,
    "header": "// args: SelectConversationArgs\n//   Step: BaseLlmStep — solo lectura\n//   Input: IStepResult — solo lectura\n//   Context: PipelineContext — solo lectura\n//   History: IReadOnlyList<Message> — solo lectura\n//   Attempt: int — solo lectura\n//   CancellationToken: CancellationToken — solo lectura\n//   UseHistory: bool — lectura/escritura",
    "signatures": [
      "Func<SelectConversationArgs, Task>"
    ],
    "languages": [
      "csharp",
      "javascript"
    ],
    "jsHeader": "// args\n//   step: { name: string } — solo lectura\n//   attempt: number — solo lectura\n//   input: JSON — solo lectura\n//   history: JSON — solo lectura\n//   useHistory: boolean — lectura/escritura\n//   vars: objeto — lectura/escritura",
    "jsMembers": [
      {
        "path": "args.step",
        "type": "{ name: string }",
        "access": "solo lectura",
        "meaning": "{ name }: el id del step en el YAML.",
        "resultValidator": true
      },
      {
        "path": "args.step.name",
        "type": "string",
        "access": "solo lectura",
        "meaning": "el id del step.",
        "resultValidator": true
      },
      {
        "path": "args.attempt",
        "type": "number",
        "access": "solo lectura",
        "meaning": "siempre 1: primer intento de la ronda.",
        "resultValidator": true
      },
      {
        "path": "args.input",
        "type": "JSON",
        "access": "solo lectura",
        "meaning": "el valor de la entrada del step.",
        "resultValidator": true
      },
      {
        "path": "args.history",
        "type": "JSON",
        "access": "solo lectura",
        "meaning": "mensajes de la conversación compartida: role, content (y name, toolCallId, toolCalls).",
        "resultValidator": true
      },
      {
        "path": "args.useHistory",
        "type": "boolean",
        "access": "lectura/escritura",
        "meaning": "true = conversación compartida; false = una nueva y vacía. Trae la elección del step.",
        "resultValidator": true
      },
      {
        "path": "args.vars",
        "type": "objeto",
        "access": "lectura/escritura",
        "meaning": "variables del pipeline que son JSON; lo que escribas se aplica al terminar, como un parche.",
        "resultValidator": true
      }
    ],
    "help": "hook.selectConversation"
  },
  {
    "name": "onConversationCreated",
    "signature": "Func<ConversationCreatedArgs, Task>",
    "description": "Notification after the conversation is chosen (first attempt of each round); must be idempotent.",
    "returnType": "Task",
    "parameters": [
      {
        "type": "global::AITaskAgent.LLM.Steps.ConversationCreatedArgs",
        "name": "args"
      }
    ],
    "unitCompatible": true,
    "header": "// args: ConversationCreatedArgs\n//   Step: BaseLlmStep — solo lectura\n//   Context: PipelineContext — solo lectura\n//   Conversation: ConversationContext — solo lectura\n//   Attempt: int — solo lectura",
    "signatures": [
      "Func<ConversationCreatedArgs, Task>"
    ],
    "languages": [
      "csharp"
    ],
    "jsUnsupported": "the slot 'onConversationCreated' is C#-only: its arguments (ConversationCreatedArgs) are objects with behaviour, not data a JavaScript function can receive.",
    "help": "hook.onConversationCreated"
  },
  {
    "name": "onToolLimit",
    "signature": "Func<ToolLimitArgs, Task<ToolLimitDecision>>",
    "description": "Decides what to do when the tool loop ends without an answer: fail or ask for a final answer.",
    "returnType": "Task<global::AITaskAgent.LLM.Steps.ToolLimitDecision>",
    "parameters": [
      {
        "type": "global::AITaskAgent.LLM.Steps.ToolLimitArgs",
        "name": "args"
      }
    ],
    "unitCompatible": true,
    "header": "// args: ToolLimitArgs\n//   Step: BaseLlmStep — solo lectura\n//   Context: PipelineContext — solo lectura\n//   Reason: ToolLimitReason — solo lectura\n//   Message: string — solo lectura\n//   MaxToolIterations: int — solo lectura",
    "signatures": [
      "Func<ToolLimitArgs, Task<ToolLimitDecision>>"
    ],
    "languages": [
      "csharp",
      "javascript"
    ],
    "jsHeader": "// args\n//   step: { name: string } — solo lectura\n//   reason: string — solo lectura\n//   message: string — solo lectura\n//   maxToolIterations: number — solo lectura\n//   finalAnswerPrompt: string | null — lectura/escritura\n//   vars: objeto — lectura/escritura",
    "jsMembers": [
      {
        "path": "args.step",
        "type": "{ name: string }",
        "access": "solo lectura",
        "meaning": "{ name }: el id del step en el YAML.",
        "resultValidator": true
      },
      {
        "path": "args.step.name",
        "type": "string",
        "access": "solo lectura",
        "meaning": "el id del step.",
        "resultValidator": true
      },
      {
        "path": "args.reason",
        "type": "string",
        "access": "solo lectura",
        "meaning": "'IterationLimit' o 'LoopCut'.",
        "resultValidator": true
      },
      {
        "path": "args.message",
        "type": "string",
        "access": "solo lectura",
        "meaning": "el texto del límite o del corte.",
        "resultValidator": true
      },
      {
        "path": "args.maxToolIterations",
        "type": "number",
        "access": "solo lectura",
        "meaning": "límite de iteraciones de herramientas.",
        "resultValidator": true
      },
      {
        "path": "args.finalAnswerPrompt",
        "type": "string | null",
        "access": "lectura/escritura",
        "meaning": "escribe un texto para pedir una respuesta final sin herramientas; null = fallar como siempre.",
        "resultValidator": true
      },
      {
        "path": "args.vars",
        "type": "objeto",
        "access": "lectura/escritura",
        "meaning": "variables del pipeline que son JSON; lo que escribas se aplica al terminar, como un parche.",
        "resultValidator": true
      }
    ],
    "help": "hook.onToolLimit"
  }
];
