// Simulador de las rutas del editor de código (core-api.md «Code editor»): sin Roslyn no hay símbolos (el editor usa lo estático), los
// snippets de validadores copian el formato del servidor (Engine/HookDocs.cs desde 2026-10-23: cabecera con solo la estructura de `args`,
// atributo y método que compila) y la ayuda (`GET /help/{topic}`) es un Markdown corto por tema (el real vive en WorkflowDesigner.Core/Help).
import type { CodeCheckDiagnosticDto, CodeCheckRequest, CodeCheckResponse, StepCodeCheckRequest, CodeCompleteRequest, CodeCompleteResponse, CodeSnippetDto, CodeSnippetsDto, HelpTopicDto, JsMemberDto } from './types';
import { MOCK_BASE_HOOK_SLOTS, MOCK_LLM_HOOK_SLOTS } from './mockHookSlots';

export function mockCompleteCode(body: CodeCompleteRequest): CodeCompleteResponse {
  return { from: body.caret, to: body.caret, items: [] };
}

/**
 * «Comprobar» de juguete (el servidor compila con Roslyn o con el worker de scripts): llaves y paréntesis sin cerrar al final del texto, y el
 * identificador `nope` como nombre que no existe (con su línea y columna). En JavaScript lista los `exports.<fn> =` y exige `function`.
 */
export function mockCheckCode(body: CodeCheckRequest): CodeCheckResponse {
  const text = body.text.replace(/\r\n/g, '\n');
  const lines = text.split('\n');
  const diagnostics: CodeCheckDiagnosticDto[] = [];
  const balance = (open: string, close: string) => [...text].reduce((n, c) => n + (c === open ? 1 : c === close ? -1 : 0), 0);
  const js = body.language === 'javascript';
  if (balance('{', '}') !== 0 || balance('(', ')') !== 0) {
    diagnostics.push(
      js
        ? { severity: 'error', message: 'SyntaxError: Unexpected end of input', line: lines.length, column: 1, code: 'script_syntax' }
        : { severity: 'error', message: "CS1513: Se esperaba '}'.", line: lines.length, column: 1, code: 'CS1513' },
    );
  }
  lines.forEach((line, i) => {
    const at = /\bnope\b/.exec(line);
    if (at) {
      diagnostics.push(
        js
          ? { severity: 'error', message: 'Falla al cargar la librería: ReferenceError: nope is not defined', line: i + 1, column: at.index + 1, code: 'js_load' }
          : { severity: 'error', message: "CS0103: El nombre 'nope' no existe en el contexto actual", line: i + 1, column: at.index + 1, code: 'CS0103' },
      );
    }
  });
  if (!js) return { ok: diagnostics.length === 0, diagnostics };
  const exports = [...text.matchAll(/\b(?:module\.)?exports\.([A-Za-z_$][\w$]*)\s*=/g)].map((m) => m[1]!).sort();
  if (body.function && diagnostics.length === 0 && !exports.includes(body.function)) {
    diagnostics.push({ severity: 'error', message: `La librería no exporta la función '${body.function}' (exporta: ${exports.join(', ') || 'ninguna'}).`, code: 'js_function' });
  }
  return { ok: diagnostics.length === 0, diagnostics, ...(diagnostics.some((d) => d.code !== 'js_function') ? {} : { exports }) };
}

/** «Comprobar» el código de un step: las mismas reglas de juguete que `mockCheckCode`, sin librería ni funciones exportadas. */
export function mockCheckStepCode(body: StepCodeCheckRequest): CodeCheckResponse {
  const { ok, diagnostics } = mockCheckCode({ language: body.language, text: body.text });
  return { ok, diagnostics };
}

const validatorHeader = [
  '// args: ValidateArgs',
  '//   Step: StepBase — solo lectura',
  '//   Result: IStepResult — solo lectura',
  '//   Context: PipelineContext — solo lectura',
  '//   CancellationToken: CancellationToken — solo lectura',
  '//   As<T>(): T? — método',
].join('\n');

const resultValidatorHeader = [
  '// args: ResultValidateArgs',
  '//   Result: IStepResult — solo lectura',
  '//   Context: PipelineContext — solo lectura',
  '//   CancellationToken: CancellationToken — solo lectura',
  '//   Value: object? — solo lectura',
  '//   As<T>(): T? — método',
].join('\n');

const method = (header: string, attribute: string, args: string) =>
  `${header}\n[${attribute}(Description = "Describe qué comprueba")]\npublic static Task<(bool IsValid, string? Error)> Nombre(${args} args)\n{\n    return Task.FromResult<(bool IsValid, string? Error)>((true, null));\n}`;

// Validadores JavaScript (§18.7): mismo formato que Engine/JsValidatorDocs.cs (estructura de `args` + `exports.Nombre = function (args) {…}`).
const VARS: JsMemberDto = { path: 'args.vars', type: 'objeto', access: 'lectura/escritura', meaning: 'variables del pipeline que son JSON; lo que escribas se aplica al terminar, como un parche.', resultValidator: true };
const JS_MEMBERS: JsMemberDto[] = [
  { path: 'args.result', type: 'JSON', access: 'solo lectura', meaning: 'el valor del resultado que se valida.', resultValidator: true },
  { path: 'args.step', type: '{ name: string }', access: 'solo lectura', meaning: '{ name }: el id del step en el YAML.', resultValidator: false },
  { path: 'args.step.name', type: 'string', access: 'solo lectura', meaning: 'el id del step.', resultValidator: false },
  VARS,
];

const jsHeader = (result: boolean) =>
  ['// args', '//   result: JSON — solo lectura', ...(result ? [] : ['//   step: { name: string } — solo lectura']), '//   vars: objeto — lectura/escritura'].join('\n');

const jsSnippet = (result: boolean): CodeSnippetDto => ({
  name: result ? 'jsResultValidator' : 'jsValidator',
  kind: result ? 'resultValidator' : 'stepValidator',
  description: result ? 'Validador de resultado en JavaScript (resultValidators: js:<librería>.<función>).' : 'Validador en JavaScript (validators: js:<librería>.<función>).',
  header: jsHeader(result),
  code: `${jsHeader(result)}\nexports.Nombre = function (args) {\n  return true;\n};`,
  language: 'javascript',
  members: JS_MEMBERS.filter((m) => !result || m.resultValidator),
  help: result ? 'resultValidator' : 'validator',
});

export const MOCK_CODE_SNIPPETS: CodeSnippetsDto = {
  snippets: [
    {
      name: 'validator',
      kind: 'stepValidator',
      description: 'Validador del step (validators:)',
      header: validatorHeader,
      code: method(validatorHeader, 'Validator', 'ValidateArgs'),
      help: 'validator',
    },
    {
      name: 'resultValidator',
      kind: 'resultValidator',
      description: 'Validador del resultado (resultValidators:)',
      header: resultValidatorHeader,
      code: method(resultValidatorHeader, 'ResultValidator', 'ResultValidateArgs'),
      help: 'resultValidator',
    },
    jsSnippet(false),
    jsSnippet(true),
  ],
};

/** Los temas de ayuda del servidor: la vista general, uno por slot y los dos validadores. */
export const MOCK_HELP_TOPICS: string[] = [
  'step.CSharpStep',
  'step.ScriptStep',
  'hooks',
  'validator',
  'resultValidator',
  ...new Set([...MOCK_BASE_HOOK_SLOTS, ...MOCK_LLM_HOOK_SLOTS].map((s) => s.help ?? `hook.${s.name}`)),
].sort();

/** Ayuda de relleno de los dos steps de código (el texto real lo da el servidor, `WorkflowDesigner.Core/Help/step.*.md`). */
function stepHelp(topic: string): string {
  const js = topic === 'step.ScriptStep';
  return [
    `# ${js ? 'ScriptStep (JavaScript)' : 'CSharpStep (C#)'}`,
    '',
    `Ayuda de **${js ? 'ScriptStep' : 'CSharpStep'}** (simulada). El texto real vive en \`WorkflowDesigner.Core/Help/${topic}.md\`.`,
    '',
    '## Qué ve el código',
    '',
    js
      ? '- `input`, `context.get/set`, `log`, `progress` y las librerías declaradas en `uses`.'
      : '- `call` (`call.Input`, `call.Get`, `call.Set`, `call.Log`, `call.Ok`, `call.Fail`).',
    '',
    '```' + (js ? 'javascript' : 'csharp'),
    js ? "progress('Procesando', 40, 100);\nreturn input;" : 'return call.Ok(call.Input.Value);',
    '```',
  ].join('\n');
}

/** Un Markdown corto por tema, con lo que el visor tiene que pintar (títulos, tabla, listas, código y un enlace). */
export function mockHelp(topic: string): HelpTopicDto | null {
  if (!MOCK_HELP_TOPICS.includes(topic)) return null;
  const subject = topic.startsWith('hook.') ? topic.slice(5) : topic;
  if (topic === 'step.ScriptStep' || topic === 'step.CSharpStep') return { topic, markdown: stepHelp(topic) };
  const markdown = [
    `# ${subject}`,
    '',
    `Ayuda de **${subject}** (simulada). El texto real vive en \`WorkflowDesigner.Core/Help/${topic}.md\`.`,
    '',
    '## Parámetros',
    '',
    '| Miembro | Acceso |',
    '|---|---|',
    '| `args.result` | escritura |',
    '',
    '- Se ejecuta al final del método del step.',
    '- Sin `next`.',
    '',
    '```javascript',
    'exports.ejemplo = function (args) { args.vars.visto = true; };',
    '```',
    '',
    'Más en [la guía](https://example.org/guia).',
  ].join('\n');
  return { topic, markdown };
}
