// Datos de la API simulada: catálogo con los steps de v1, dos workflows con layout, entorno, schemas y prompts.
// Los parámetros imitan lo que devolverá `IStepRegistry.Describe(tag)` (propiedades públicas en camelCase).
import { MOCK_BASE_HOOK_SLOTS, MOCK_LLM_HOOK_SLOTS } from './mockHookSlots';
import type { CatalogDto, EnvironmentDto, HookInfoDto, JsonSchema, JsonValue, ProviderModelDto, ToolDto, WorkflowDocumentDto, WorkflowLayoutDto } from './types';

// Esquemas de configuración de los tipos de servicio LLM (`llm.serviceTypes[].schema`): propiedades por clave de la configuración,
// con `x-path` (dónde se escribe), `x-scope` (dónde se ofrece) y `x-secret`. Los reales traen más propiedades.
type SchemaProp = Record<string, JsonValue>;
const ALL_SCOPES = ['provider', 'profile', 'step'];
const prop = (key: string, path: string, type: JsonValue, description: string, scope: string[], extra: SchemaProp = {}): [string, SchemaProp] => [
  key,
  { type, description, 'x-path': path, 'x-scope': scope, ...extra },
];
const baseUrlProp = (def?: string, description = 'URL base de la API del servicio.'): [string, SchemaProp] =>
  prop('BaseUrl', 'BaseUrl', 'string', description, ['provider'], def === undefined ? {} : { default: def });
const apiVersionProp = (): [string, SchemaProp] => prop('ApiVersion', 'ApiVersion', 'string', 'Versión de la API.', ['provider']);
const apiKeyProp = (): [string, SchemaProp] =>
  prop('ApiKey', 'ApiKey', ['null', 'string'], 'Clave de la API (se guarda cifrada) o una referencia ${VARIABLE}.', ['provider'], { format: 'password', 'x-secret': true });
const temperatureProp = (): [string, SchemaProp] => prop('Temperature', 'Inference.Temperature', ['null', 'number'], 'Aleatoriedad del muestreo.', ALL_SCOPES, { minimum: 0 });
const topPProp = (): [string, SchemaProp] => prop('TopP', 'Inference.TopP', ['null', 'number'], 'Muestreo por núcleo (0 a 1).', ALL_SCOPES, { minimum: 0, maximum: 1 });
const maxTokensProp = (): [string, SchemaProp] => prop('MaxTokens', 'Inference.MaxTokens', ['null', 'integer'], 'Tokens de salida como máximo.', ALL_SCOPES, { minimum: 1 });
const stopProp = (): [string, SchemaProp] => prop('Stop', 'Inference.Stop', ['null', 'array'], 'Secuencias que detienen la generación.', ALL_SCOPES, { items: { type: 'string' } });
const streamingProp = (): [string, SchemaProp] => prop('UseStreaming', 'Inference.UseStreaming', ['null', 'boolean'], 'Respuesta en streaming.', ALL_SCOPES);
const jsonProp = (): [string, SchemaProp] => prop('JsonSupport', 'Inference.JsonSupport', ['null', 'boolean'], 'Pide salida JSON al modelo.', ALL_SCOPES);
const timeoutProp = (): [string, SchemaProp] =>
  prop('RequestTimeoutSeconds', 'Inference.RequestTimeoutSeconds', ['null', 'number'], 'Timeout por intento, en segundos (0 lo desactiva).', ALL_SCOPES, { minimum: 0 });
const inactivityProp = (): [string, SchemaProp] =>
  prop('StreamingInactivityTimeoutSeconds', 'Inference.StreamingInactivityTimeoutSeconds', ['null', 'number'], 'Espera máxima al siguiente fragmento en streaming (0 la desactiva).', ALL_SCOPES, { minimum: 0 });
const optionProp = (key: string, type: string, description: string, scope: string[], values?: string[]): [string, SchemaProp] =>
  prop(key, `Inference.Options.${key}`, ['null', type], description, scope, {
    ...(type === 'array' ? { items: { type: 'string' } } : {}),
    ...(values ? { enum: values } : {}),
  });
function serviceSchema(props: [string, SchemaProp][], required: string[], open: boolean): JsonSchema {
  return { type: 'object', properties: Object.fromEntries(props), required, ...(open ? {} : { additionalProperties: false }) } as JsonSchema;
}

export const mockCatalog: CatalogDto = {
  steps: [
    {
      tag: 'GroupStep',
      description: 'Ejecuta sus steps en secuencia dentro del mismo contexto y entrega el resultado del último.',
      category: 'flow',
      parameters: { type: 'object', properties: {}, additionalProperties: false },
      containers: [{ name: 'steps', kind: 'list', description: 'Steps en el orden de ejecución.', execution: 'sequential' }],
      structural: ['dependsOn'],
    },
    {
      tag: 'LoopStep',
      description: 'Repite sus steps hasta maxIterations o hasta que un BreakStep salga.',
      category: 'flow',
      parameters: {
        type: 'object',
        properties: {
          maxIterations: { type: 'integer', minimum: 1, default: 50, description: 'Tope de vueltas.' },
          outputIterationToMetadata: {
            type: ['string', 'null'],
            description: 'Variable de contexto donde se publica la vuelta actual (1..n).',
          },
        },
        additionalProperties: false,
      },
      containers: [{ name: 'steps', kind: 'list', description: 'Cuerpo del bucle; la salida de una vuelta entra en la siguiente.', execution: 'sequential' }],
      structural: ['dependsOn'],
    },
    {
      tag: 'ParallelStep',
      description: 'Ejecuta sus ramas a la vez; el resultado es un ParallelResult por id de rama.',
      category: 'flow',
      parameters: {
        type: 'object',
        properties: {
          maxDegreeOfParallelism: { type: 'integer', minimum: 0, default: 0, description: '0 = sin límite.' },
        },
        additionalProperties: false,
      },
      containers: [{ name: 'branches', kind: 'list', description: 'Cada elemento es una rama.', execution: 'parallel' }],
      structural: ['dependsOn'],
    },
    {
      tag: 'SwitchStep',
      description: 'Evalúa `on` con el motor de plantillas y ejecuta los steps del caso que coincide o los de default.',
      category: 'flow',
      parameters: {
        type: 'object',
        properties: {
          on: { type: 'string', description: 'Expresión de plantilla, p. ej. input.type.', 'x-editor': 'template' },
        },
        required: ['on'],
        additionalProperties: false,
      },
      containers: [
        { name: 'cases', kind: 'map', description: 'Clave = valor esperado (sin mayúsculas ni espacios en los extremos).', execution: 'sequential' },
        { name: 'default', kind: 'list', description: 'Si ningún caso coincide.', execution: 'sequential' },
      ],
      structural: ['dependsOn'],
    },
    {
      tag: 'BreakStep',
      description: 'Sale del bucle si `when` es verdadero; sin `when` sale siempre.',
      category: 'flow',
      parameters: {
        type: 'object',
        properties: { when: { type: ['string', 'null'], description: 'Expresión de plantilla.', 'x-editor': 'template' } },
        additionalProperties: false,
      },
      containers: [],
      structural: ['dependsOn'],
    },
    {
      tag: 'SuspendStep',
      description: 'Suspende la ejecución y espera información de una persona u otro sistema; la respuesta se valida con su outputSchema.',
      category: 'flow',
      parameters: {
        type: 'object',
        properties: {
          message: { type: 'string', description: 'Qué se pide a quien responde.', 'x-editor': 'multiline' },
          marker: { type: ['string', 'null'], description: 'Marcador estable para localizar este punto de suspensión; sin él, el id del step.' },
          dataToReview: { type: ['string', 'null'], description: 'Expresión de plantilla con los datos que debe revisar quien responde.', 'x-editor': 'template' },
        },
        required: ['message'],
        additionalProperties: false,
      },
      containers: [],
      structural: ['dependsOn', 'outputSchema'],
    },
    {
      tag: 'LlmStep',
      description: 'Llamada a un LLM con un perfil del entorno y prompts de plantilla.',
      category: 'llm',
      parameters: {
        type: 'object',
        properties: {
          profileName: { type: ['string', 'null'], description: 'Perfil LLM del entorno (o agente); sin él, el DefaultProfile.' },
          systemPrompt: { type: ['string', 'null'], description: 'Se añade al del agente, si lo hay.', 'x-editor': 'multiline' },
          userPrompt: { type: ['string', 'null'], description: 'Sin él se envía la entrada como JSON.', 'x-editor': 'multiline' },
          useConversationHistory: { type: 'boolean', default: true, description: 'false empieza con una conversación limpia.' },
          tools: {
            type: ['array', 'null'],
            items: { type: 'string' },
            description: 'Nombres de las tools que puede invocar el modelo (las que expone el entorno).',
            'x-editor': 'tools',
          },
        },
        additionalProperties: false,
      },
      containers: [],
      structural: ['dependsOn', 'inputSchema', 'outputSchema'],
    },
    {
      tag: 'ScriptStep',
      description: 'Ejecuta JavaScript en un proceso aislado (V8) con `input`, `context` y `log`.',
      category: 'script',
      parameters: {
        type: 'object',
        properties: {
          script: { type: 'string', description: 'Cuerpo del script; return devuelve la salida.', 'x-editor': 'code:javascript' },
          timeoutMs: { type: 'integer', minimum: 1, default: 5000 },
          maxHeapMb: { type: 'integer', minimum: 8, maximum: 128, default: 64 },
          maxStackKb: { type: 'integer', minimum: 64, maximum: 2048, default: 512 },
          uses: { type: ['array', 'null'], items: { type: 'string' }, description: 'Librerías JS del paquete que el script puede cargar con require().', 'x-editor': 'script-libraries' },
          allow: { type: ['array', 'null'], items: { type: 'string' }, description: 'Funciones del host que el script puede llamar (host.ns.fn(args)); el host debe concederlas.', 'x-editor': 'script-host' },
          maxCalls: { type: 'integer', minimum: 0, maximum: 10000, default: 100 },
          maxCallKb: { type: 'integer', minimum: 0, maximum: 8192, default: 1024 },
        },
        required: ['script'],
        additionalProperties: false,
      },
      containers: [],
      structural: ['dependsOn'],
    },
    {
      tag: 'CSharpStep',
      description: 'Runs C# in the host process; the code is the body of a method that receives the StepCall (context, previous result) and returns an IStepResult.',
      category: 'csharp',
      parameters: {
        type: 'object',
        properties: {
          code: { type: 'string', description: 'Body of the step method: receives call (StepCall) and must return an IStepResult, e.g. return call.Ok(value);', 'x-editor': 'code:csharp' },
        },
        required: ['code'],
        additionalProperties: false,
      },
      containers: [],
      structural: ['dependsOn'],
    },
    {
      tag: 'ExecStep',
      description: 'Runs an external executable or batch file (.exe, .bat, .cmd), without a shell, and returns the text of its standard output.',
      category: 'system',
      parameters: {
        type: 'object',
        properties: {
          executable: { type: 'string', description: 'Executable or batch file (.exe, .bat, .cmd). Literal: no templates.', 'x-literal': true },
          args: { type: 'array', items: { type: 'string' }, description: 'Arguments: a list, each item rendered with {{ input.x }}/{{ context.x }} and passed as ONE argument.' },
          workingDirectory: { type: 'string', description: "Working directory; templates allowed. Default: the host process's." },
          env: { type: 'object', additionalProperties: { type: 'string' }, description: 'Environment variables to set (values accept templates).' },
          inheritEnvironment: {
            type: 'string',
            enum: ['minimal', 'all'],
            default: 'minimal',
            description: "minimal (default): only PATH, SystemRoot, TEMP and the like, plus env. all: the host's whole environment.",
          },
          stdin: { type: 'string', description: 'Text sent to stdin (template); stdin is closed afterwards. Never logged.' },
          timeoutMs: { type: 'integer', description: 'Wall-clock limit in milliseconds (default 60000). The step timeout of the pipeline also applies.' },
          okExitCodes: { type: 'array', items: { type: 'integer' }, description: 'Exit codes that count as success (default [0]).' },
          maxOutputChars: { type: 'integer', description: 'Most characters accepted from stdout and from stderr, each (default 1000000). Going over fails the step.' },
          encoding: { type: 'string', description: 'Encoding of stdin/stdout/stderr (default utf-8), e.g. windows-1252 or ibm850.' },
        },
        required: ['executable'],
        additionalProperties: false,
      },
      containers: [],
      structural: ['dependsOn'],
    },
  ],
  plugins: [],
  llm: {
    serviceTypes: [
      {
        name: 'openai',
        listsModels: true,
        allowsCustomModel: true,
        schema: serviceSchema(
          [
            baseUrlProp('https://api.openai.com/v1'),
            apiKeyProp(),
            temperatureProp(),
            topPProp(),
            maxTokensProp(),
            stopProp(),
            streamingProp(),
            jsonProp(),
            timeoutProp(),
            inactivityProp(),
            optionProp('MaxConcurrentRequests', 'integer', 'Llamadas simultáneas como máximo a este proveedor.', ['provider']),
            optionProp('RetryMaxAttempts', 'integer', 'Intentos como máximo ante un fallo transitorio.', ['provider', 'profile']),
          ],
          [],
          true,
        ),
      },
      {
        name: 'openrouter',
        listsModels: true,
        allowsCustomModel: true,
        schema: serviceSchema([baseUrlProp(), apiKeyProp(), temperatureProp(), topPProp(), maxTokensProp(), stopProp(), streamingProp(), jsonProp(), timeoutProp(), inactivityProp()], ['BaseUrl'], true),
      },
      {
        name: 'azure-openai',
        listsModels: false,
        allowsCustomModel: true,
        schema: serviceSchema(
          [
            baseUrlProp(),
            apiVersionProp(),
            apiKeyProp(),
            temperatureProp(),
            topPProp(),
            maxTokensProp(),
            stopProp(),
            streamingProp(),
            jsonProp(),
            timeoutProp(),
            inactivityProp(),
          ],
          ['BaseUrl', 'ApiVersion'],
          true,
        ),
      },
      {
        name: 'gemini',
        listsModels: true,
        allowsCustomModel: false,
        schema: serviceSchema(
          [
            baseUrlProp('https://generativelanguage.googleapis.com'),
            apiKeyProp(),
            temperatureProp(),
            topPProp(),
            maxTokensProp(),
            stopProp(),
            streamingProp(),
            jsonProp(),
            timeoutProp(),
            inactivityProp(),
            optionProp('TopK', 'integer', 'Considera solo los K tokens más probables.', ['provider', 'profile']),
            optionProp('ThinkingBudget', 'integer', 'Tokens que el modelo puede gastar razonando (0 lo desactiva).', ['provider', 'profile']),
          ],
          [],
          false,
        ),
      },
      {
        name: 'claude-code',
        listsModels: true,
        allowsCustomModel: true,
        schema: serviceSchema(
          [
            baseUrlProp('claude', 'Ejecutable de Claude Code (nombre o ruta).'),
            maxTokensProp(),
            streamingProp(),
            jsonProp(),
            timeoutProp(),
            optionProp('Tools', 'array', 'Herramientas que Claude Code puede usar.', ['provider', 'profile']),
            optionProp('MaxTurns', 'integer', 'Turnos como máximo por llamada.', ['provider', 'profile']),
            optionProp('MaxBudgetUsd', 'number', 'Gasto máximo por llamada, en dólares.', ['provider', 'profile']),
            optionProp('MaxConcurrentRequests', 'integer', 'Procesos de Claude Code simultáneos como máximo.', ['provider']),
            optionProp('ToolMode', 'string', 'Cómo se exponen las herramientas del framework.', ['provider', 'profile'], ['native', 'tags']),
            optionProp('SessionMode', 'string', 'Si las llamadas de una conversación comparten sesión.', ['provider', 'profile'], ['none', 'conversation']),
          ],
          [],
          false,
        ),
      },
    ],
  },
  timeouts: { defaultWorkflowSeconds: 1800, defaultStepSeconds: 300, maxSeconds: 86400, containerTags: ['GroupStep', 'LoopStep', 'ParallelStep', 'SwitchStep'] },
};

// El `timeout` de cualquier step (StepBase.Timeout, un TimeSpan en el framework): el catálogo real lo expone como segundos enteros.
// En el documento se guarda en segundos; el YAML lleva la duración (`hh:mm:ss`) y el Core convierte en los dos sentidos.
for (const step of mockCatalog.steps) {
  step.parameters.properties = {
    ...step.parameters.properties,
    timeout: {
      type: 'integer',
      minimum: 1,
      description: 'Límite de tiempo del step, en segundos (entero, mínimo 1). Vacío: usa el de la pestaña «Tiempos».',
      'x-editor': 'seconds',
    },
  };
}

// Hooks (§14): todo step que deriva de StepBase acepta `hooks`, `validators` y `resultValidators`; los slots son los de StepHooks y,
// en los steps LLM, los de LlmStepHooks, copiados de la salida real del servidor (./mockHookSlots.ts: forma sin `next`, firmas aceptadas,
// lenguajes, cabeceras con la estructura de `args`).
for (const step of mockCatalog.steps) {
  step.structural = [...step.structural, 'hooks', 'validators', 'resultValidators'];
  step.hookSlots = structuredClone([...MOCK_BASE_HOOK_SLOTS, ...(step.category === 'llm' ? MOCK_LLM_HOOK_SLOTS : [])]);
}

/** El tipo de `args` de una firma (`Func<PostProcessArgs, Task>` → `PostProcessArgs`). */
const argsTypeOf = (signature: string) => /<([\w.]+)/.exec(signature)?.[1] ?? '';

const ALL_SLOTS = [...MOCK_BASE_HOOK_SLOTS, ...MOCK_LLM_HOOK_SLOTS];

/** Firma con la que encaja un método de `shared.cs` según el tipo de su primer parámetro (la que escribe el diseñador: sin `next`). */
export const mockSignatureByArgsType: Record<string, string> = {
  ...Object.fromEntries(ALL_SLOTS.map((s) => [argsTypeOf(s.signature), s.signature])),
  ValidateArgs: 'Func<ValidateArgs, Task<(bool IsValid, string? Error)>>',
  ResultValidateArgs: 'Func<ResultValidateArgs, Task<(bool IsValid, string? Error)>>',
};

/** La firma antigua (con `next`) de los slots «alrededor», por tipo de `args`: la de un método con dos parámetros. */
export const mockAroundSignatureByArgsType: Record<string, string> = Object.fromEntries(
  ALL_SLOTS.flatMap((s) => (s.signatures ?? []).filter((x) => x.startsWith('HookAround<')).map((x) => [argsTypeOf(x), x])),
);

/** Hooks y validadores que ofrece la API simulada (el servidor real lista los registrados por el host, por DI o por una unidad). */
export const mockHooks: HookInfoDto[] = [
  { name: 'Audit.Tag', kind: 'hook', signature: 'HookAround<PostProcessArgs, IStepResult>', description: 'Añade la procedencia al resultado.', source: 'host' },
  { name: 'Audit.End', kind: 'hook', signature: 'Func<FinalizeArgs, Task>', description: 'Anota el final del step.', source: 'host' },
  { name: 'Limits.Final', kind: 'hook', signature: 'Func<ToolLimitArgs, Task<ToolLimitDecision>>', description: 'Pide una respuesta final al agotar las tools.', source: 'host' },
  { name: 'Findings.NoDuplicates', kind: 'stepValidator', signature: 'Func<ValidateArgs, Task<(bool IsValid, string? Error)>>', description: 'Rechaza hallazgos repetidos.', source: 'host' },
  { name: 'Len.Limit', kind: 'stepValidator', signature: 'IStepValidator', source: 'di' },
  { name: 'Findings.Check', kind: 'resultValidator', signature: 'Func<ResultValidateArgs, Task<(bool IsValid, string? Error)>>', description: 'Comprueba la forma del resultado.', source: 'host' },
];

/** Lo que devolvería el proveedor al listar sus modelos (la API simulada no sale a ninguna red). */
export function mockProviderModels(serviceType: string): ProviderModelDto[] {
  if (serviceType === 'gemini') {
    return [
      { name: 'gemini-2.5-flash', displayName: 'Gemini 2.5 Flash', contextWindow: 1048576 },
      { name: 'gemini-2.5-pro', displayName: 'Gemini 2.5 Pro', contextWindow: 1048576 },
    ];
  }
  if (serviceType === 'claude-code') {
    return [{ name: 'haiku' }, { name: 'opus' }, { name: 'sonnet' }];
  }
  if (serviceType === 'openrouter') {
    return [
      { name: 'openai/gpt-oss-20b', contextWindow: 131072, inputPricePerMillion: 0.03, outputPricePerMillion: 0.14 },
      { name: 'z-ai/glm-5.2:free', displayName: 'GLM 5.2 (free)', contextWindow: 200000, inputPricePerMillion: 0, outputPricePerMillion: 0 },
      { name: 'meta-llama/llama-3.3-70b-instruct:free', contextWindow: 131072, inputPricePerMillion: 0, outputPricePerMillion: 0 },
      { name: 'mistralai/mistral-small-3.2', contextWindow: 128000, inputPricePerMillion: 0.1, outputPricePerMillion: 0.3, cachedInputPricePerMillion: 0.05 },
    ];
  }
  return [
    { name: 'openai/gpt-oss-20b' },
    { name: 'z-ai/glm-5.2:free', displayName: 'GLM 5.2 (free)' },
    { name: 'meta-llama/llama-3.3-70b-instruct:free' },
    { name: 'mistralai/mistral-small-3.2' },
  ];
}

export const mockWorkflows: Record<string, { document: WorkflowDocumentDto; layout: WorkflowLayoutDto }> = {
  'classify-and-route': {
    document: {
      name: 'classify-and-route',
      steps: [
        {
          id: 'classify',
          type: 'LlmStep',
          outputSchema: 'Classification',
          properties: { profileName: 'Classifier', userPrompt: 'Classify the request: {{input.text}}' },
        },
        {
          id: 'route',
          type: 'SwitchStep',
          properties: { on: 'input.type' },
          containers: {
            cases: {
              invoice: [{ id: 'extract_invoice', type: 'LlmStep', properties: { userPrompt: 'Extract amount, vendor and date.' } }],
              report: [{ id: 'summarize_report', type: 'LlmStep', properties: { userPrompt: 'Summarize the report.' } }],
            },
            default: [{ id: 'other', type: 'LlmStep', properties: { userPrompt: 'Describe it.' } }],
          },
        },
        {
          id: 'totals',
          type: 'ScriptStep',
          properties: { script: 'return { ok: true, input };', timeoutMs: 2000 },
        },
      ],
    },
    layout: {
      version: 1,
      positions: { classify: { x: 0, y: 0 }, totals: { x: 0, y: 420 } },
      viewport: { x: 40, y: 40, zoom: 1 },
    },
  },
  // Conversación: la entrada es un solo texto (propiedad `message`), así que en una sesión se usa el cuadro de texto simple.
  'support-chat': {
    document: {
      name: 'support-chat',
      steps: [
        { id: 'reply', type: 'LlmStep', inputSchema: 'Message', properties: { userPrompt: 'Answer the user: {{input.message}}' } },
        { id: 'remember', type: 'ScriptStep', properties: { script: 'context.set("lastMessage", input.message); return input;' } },
      ],
    },
    layout: { version: 1, positions: {} },
  },
  'refine-loop': {
    document: {
      name: 'refine-loop',
      steps: [
        { id: 'prepare', type: 'ScriptStep', properties: { script: 'return { draft: input.text ?? "" };' } },
        {
          id: 'refine',
          type: 'LoopStep',
          properties: { maxIterations: 3, outputIterationToMetadata: 'iteration' },
          containers: {
            steps: [
              {
                id: 'improve',
                type: 'LlmStep',
                outputSchema: 'Review',
                properties: { profileName: 'Writer', userPrompt: 'Iteration {{context.iteration}}: improve it' },
              },
              { id: 'stop', type: 'BreakStep', properties: { when: 'input.done' } },
            ],
          },
        },
        {
          id: 'fan',
          type: 'ParallelStep',
          properties: { maxDegreeOfParallelism: 2 },
          containers: {
            branches: [
              { id: 'tone', type: 'LlmStep', properties: { userPrompt: 'Check tone' } },
              {
                id: 'facts',
                properties: {},
                containers: {
                  steps: [
                    { id: 'facts1', type: 'LlmStep', properties: { userPrompt: 'List claims' } },
                    { id: 'facts2', type: 'LlmStep', properties: { userPrompt: 'Verify them' } },
                  ],
                },
              },
            ],
          },
        },
      ],
    },
    layout: { version: 1, positions: {}, collapsed: [] },
  },
  // Suspende en `approve` hasta que alguien responda `{ "approved": true }` (outputSchema `Verdict`).
  'approval-flow': {
    document: {
      name: 'approval-flow',
      steps: [
        { id: 'draft', type: 'LlmStep', properties: { userPrompt: 'Draft a reply to: {{input.text}}' } },
        {
          id: 'approve',
          type: 'SuspendStep',
          outputSchema: 'Verdict',
          properties: { message: 'Revisa el borrador y responde con { "approved": true }.', marker: 'approval', dataToReview: '{{input}}' },
        },
        { id: 'publish', type: 'ScriptStep', properties: { script: 'return { published: true };' } },
      ],
    },
    layout: { version: 1, positions: {} },
  },
  // YAML heredado con dependsOn (el único del mock): escrito fetch, summarize(dependsOn fetch), audit; el motor ejecuta
  // fetch, audit, summarize. Sirve para el aviso del lienzo y «Normalizar».
  'legacy-depends-on': {
    document: {
      name: 'legacy-depends-on',
      steps: [
        { id: 'fetch', type: 'ScriptStep', properties: { script: 'return { text: input.text ?? "" };' } },
        { id: 'summarize', type: 'LlmStep', dependsOn: ['fetch'], properties: { userPrompt: 'Summarize: {{input.text}}' } },
        { id: 'audit', type: 'ScriptStep', properties: { script: 'return { ok: true };' } },
      ],
    },
    layout: { version: 1, positions: {} },
  },
};

/** Valor con el que el servidor representa «hay una clave guardada» (GET) y «sin cambios» (PUT). */
export const API_KEY_SENTINEL = '********';

export const mockEnvironment: EnvironmentDto = {
  DefaultProfile: 'Classifier',
  Providers: {
    OpenRouterBase: {
      ServiceType: 'openai',
      BaseUrl: 'https://openrouter.ai/api/v1',
      ApiKey: '${OPENROUTER_API_KEY}',
      Inference: { JsonSupport: true },
    },
  },
  Profiles: {
    Classifier: {
      Provider: 'OpenRouterBase',
      Model: 'openai/gpt-oss-20b',
      Inference: { Temperature: 0.2, MaxTokens: 1000, JsonSupport: true },
    },
    Writer: {
      Provider: 'OpenRouterBase',
      Model: 'z-ai/glm-5.2:free',
      Inference: { Temperature: 0.7, MaxTokens: 4000 },
    },
  },
  FallbackProviders: [{ Provider: 'OpenRouterBase', Model: 'openai/gpt-oss-20b' }],
  Storage: {
    Context: { Type: 'file', Directory: 'runs/context' },
    Conversation: { Type: 'memory', Directory: '' },
  },
  FileTools: { Enabled: true, RootDirectory: '', AdditionalAllowedDirectories: ['${HOME}/docs'] },
  Mcp: [
    {
      Name: 'docs',
      TransportType: 'Stdio',
      Command: 'npx',
      Arguments: ['-y', '@example/docs-mcp'],
      WorkingDirectory: '',
      EnvironmentVariables: { DOCS_TOKEN: '********', REGION: '${DOCS_REGION}' },
      TimeoutSeconds: 30,
    },
  ],
};

const emptyParams = (properties: Record<string, JsonValue>, required: string[] = []) =>
  ({ type: 'object', properties, required, additionalProperties: false }) as ToolDto['parameters'];

/** Tools de FileTools que expone el mock cuando `FileTools.Enabled` es true. */
export const mockFileTools: ToolDto[] = [
  { name: 'read_file', description: 'Lee un fichero de texto de las carpetas permitidas.', source: 'FileTools', qualifiedName: 'FileTools:read_file', parameters: emptyParams({ path: { type: 'string' } }, ['path']) },
  { name: 'write_file', description: 'Escribe un fichero de texto en las carpetas permitidas.', source: 'FileTools', qualifiedName: 'FileTools:write_file', parameters: emptyParams({ path: { type: 'string' }, content: { type: 'string' } }, ['path', 'content']) },
  { name: 'list_directory', description: 'Lista el contenido de una carpeta permitida.', source: 'FileTools', qualifiedName: 'FileTools:list_directory', parameters: emptyParams({ path: { type: 'string' } }, ['path']) },
  { name: 'search_files', description: 'Busca ficheros por patrón en las carpetas permitidas.', source: 'FileTools', qualifiedName: 'FileTools:search_files', parameters: emptyParams({ pattern: { type: 'string' } }, ['pattern']) },
];

/** Una tool de ejemplo por servidor MCP configurado. */
export const mockMcpTool = (server: string): ToolDto => ({
  name: `${server}_search`,
  description: `Busca en el servidor MCP «${server}».`,
  source: `Mcp:${server}`,
  qualifiedName: `Mcp:${server}:${server}_search`,
  parameters: emptyParams({ query: { type: 'string' } }, ['query']),
});

export const mockSchemas: Record<string, JsonValue> = {
  Classification: {
    $schema: 'http://json-schema.org/draft-07/schema#',
    type: 'object',
    properties: { type: { type: 'string' }, confidence: { type: 'number' } },
    required: ['type', 'confidence'],
    additionalProperties: false,
  },
  Message: {
    $schema: 'http://json-schema.org/draft-07/schema#',
    type: 'object',
    properties: { message: { type: 'string' } },
    required: ['message'],
    additionalProperties: false,
  },
  Verdict: {
    $schema: 'http://json-schema.org/draft-07/schema#',
    type: 'object',
    properties: { approved: { type: 'boolean' }, comment: { type: 'string' } },
    required: ['approved'],
    additionalProperties: false,
  },
  Review: {
    $schema: 'http://json-schema.org/draft-07/schema#',
    type: 'object',
    properties: { done: { type: 'boolean' }, text: { type: 'string' } },
    required: ['done', 'text'],
    additionalProperties: false,
  },
};

export const mockPrompts: Record<string, string> = {
  classify: 'Classify the following request.\n\n{{input.text}}\n\nReturn "type" and "confidence".',
  summarize: 'Summarize in three bullet points:\n\n{{input}}',
};
