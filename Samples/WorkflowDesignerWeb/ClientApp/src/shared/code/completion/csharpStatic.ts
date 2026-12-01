// Autocompletado de C# sin servidor: palabras clave, snippets y, en el cuerpo de un CSharpStep, `call` con los miembros de `StepCall`
// (AITaskAgent.Extensions.CSharp/Runtime/StepCall.cs). Es la base: con un paquete abierto, el servidor (Roslyn, `POST /api/code/complete`)
// añade los símbolos reales de la unidad (tipos de `csharp/shared.cs`, clases de los schemas, miembros tras un punto).
import type { CodeCompletion, CodeCompletionSource } from '../types';

const KEYWORDS = [
  'abstract', 'as', 'async', 'await', 'base', 'bool', 'break', 'case', 'catch', 'char', 'class', 'const', 'continue', 'decimal', 'default',
  'delegate', 'do', 'double', 'else', 'enum', 'false', 'finally', 'float', 'for', 'foreach', 'if', 'in', 'int', 'interface', 'internal', 'is',
  'long', 'nameof', 'namespace', 'new', 'null', 'object', 'out', 'override', 'private', 'protected', 'public', 'readonly', 'record', 'ref',
  'return', 'sealed', 'static', 'string', 'struct', 'switch', 'this', 'throw', 'true', 'try', 'typeof', 'using', 'var', 'virtual', 'void',
  'when', 'where', 'while', 'yield',
];

const snippet = (label: string, detail: string, template: string): CodeCompletion => ({ label, type: 'keyword', detail, snippet: template, boost: -1 });

const COMMON_SNIPPETS: CodeCompletion[] = [
  snippet('if', 'bloque if', 'if (${condición})\n{\n\t${}\n}'),
  snippet('ifelse', 'if … else', 'if (${condición})\n{\n\t${}\n}\nelse\n{\n\t\n}'),
  snippet('foreach', 'bucle foreach', 'foreach (var ${item} in ${colección})\n{\n\t${}\n}'),
  snippet('for', 'bucle for', 'for (int ${i} = 0; ${i} < ${n}; ${i}++)\n{\n\t${}\n}'),
  snippet('try', 'try … catch', 'try\n{\n\t${}\n}\ncatch (Exception ${ex})\n{\n\t\n}'),
];

/** Miembros de `StepCall` (lo que recibe el cuerpo de un CSharpStep como `call`). */
export const STEP_CALL_MEMBERS: readonly CodeCompletion[] = [
  { label: 'Input', type: 'property', detail: 'IStepResult', info: 'Resultado del step anterior (solo lectura). Su valor: Input.Value.' },
  { label: 'InputAs', type: 'method', detail: 'T? InputAs<T>()', info: 'El valor del resultado anterior convertido a T (los JSON se convierten con ToObject); default si es null.', snippet: 'InputAs<${T}>()' },
  { label: 'Context', type: 'property', detail: 'PipelineContext', info: 'Contexto del pipeline: variables (Metadata), conversación y servicios (solo lectura la referencia).' },
  { label: 'Get', type: 'method', detail: 'T? Get<T>(string key)', info: 'Variable del contexto como T; default si no existe.', snippet: 'Get<${T}>("${key}")' },
  { label: 'Set', type: 'method', detail: 'void Set(string key, object? value)', info: 'Escribe una variable del contexto (se guarda como JSON).', snippet: 'Set("${key}", ${value})' },
  { label: 'Ok', type: 'method', detail: 'IStepResult Ok(object? value = null[, nextSteps])', info: 'Resultado correcto con el valor como JSON; con nextSteps, pide al pipeline ejecutar esos steps después.', snippet: 'Ok(${value})' },
  { label: 'Fail', type: 'method', detail: 'IStepResult Fail(string message, Exception? exception = null)', info: 'Resultado de error.', snippet: 'Fail("${mensaje}")' },
  { label: 'CreateStep', type: 'method', detail: 'IStep CreateStep(string tag, string id, JObject? config = null)', info: 'Crea un step del registro (tag = type del YAML) para devolverlo en nextSteps.', snippet: 'CreateStep("${tag}", "${id}")' },
  { label: 'Log', type: 'method', detail: 'void Log(string message, LogLevel level = Information)', info: 'Escribe en el log del step.', snippet: 'Log(${mensaje})' },
  { label: 'Progress', type: 'method', detail: 'void Progress(string message, int? current = null, int? total = null)', info: 'Informa del progreso del paso: aparece en el visor de eventos de la ejecución (con «actual/total» si los das).', snippet: 'Progress(${mensaje}, ${actual}, ${total})' },
  { label: 'Step', type: 'property', detail: 'CSharpStep', info: 'El step que se ejecuta (solo lectura).' },
  { label: 'StepName', type: 'property', detail: 'string', info: 'Id del step (solo lectura).' },
  { label: 'Attempt', type: 'property', detail: 'int', info: 'Intento actual, 1 en el primero (solo lectura).' },
  { label: 'LastResult', type: 'property', detail: 'IStepResult?', info: 'Resultado del intento anterior de este step cuando se reintenta; null en el primero (solo lectura).' },
  { label: 'Services', type: 'property', detail: 'IServiceProvider', info: 'Servicios de la ejecución (solo lectura).' },
  { label: 'CancellationToken', type: 'property', detail: 'CancellationToken', info: 'Se cancela si se cancela la ejecución o vence el timeout del step (solo lectura).' },
];

export interface CSharpStaticOptions {
  /** Cuerpo de un CSharpStep: añade `call` y sus miembros, y el snippet de `return call.Ok(…)`. */
  stepBody?: boolean;
  /** Snippets extra (métodos [Validator], [ResultValidator], stubs de hooks…) que se ofrecen como palabras al principio de línea. */
  snippets?: readonly CodeCompletion[];
}

/** Dentro de una cadena o de un comentario de la línea actual (aproximado) no se completa. */
function inStringOrComment(text: string, pos: number): boolean {
  const line = text.slice(text.lastIndexOf('\n', pos - 1) + 1, pos);
  let quote = false;
  for (let i = 0; i < line.length; i++) {
    const c = line[i]!;
    if (quote) {
      if (c === '\\') i++;
      else if (c === '"') quote = false;
    } else if (c === '"') quote = true;
    else if (c === '/' && line[i + 1] === '/') return true;
  }
  return quote;
}

/** Palabras clave, snippets y (en un step) `call.` con los miembros de StepCall. */
export function csharpStaticSource(options: CSharpStaticOptions = {}): CodeCompletionSource {
  const words: CodeCompletion[] = [
    ...KEYWORDS.map((k) => ({ label: k, type: 'keyword', boost: -2 })),
    ...COMMON_SNIPPETS,
    ...(options.stepBody
      ? [
          { label: 'call', type: 'variable', detail: 'StepCall', info: 'Lo que recibe el step: entrada, contexto, intento, servicios y ayudas para el resultado.', boost: 3 },
          snippet('return ok', 'return call.Ok(…)', 'return call.Ok(${valor});'),
        ]
      : []),
    ...(options.snippets ?? []),
  ];
  return ({ text, pos, explicit }) => {
    if (inStringOrComment(text, pos)) return null;
    const before = text.slice(Math.max(0, pos - 120), pos);
    const member = /\bcall\s*\.\s*(\w*)$/.exec(before);
    if (member) return options.stepBody ? { from: pos - member[1]!.length, options: [...STEP_CALL_MEMBERS], validFor: /^\w*$/ } : null;
    const word = /(?:^|[^\w.])(\w*)$/.exec(before);
    if (!word) return null;
    if (word[1] === '' && !explicit) return null;
    return { from: pos - word[1]!.length, options: words, validFor: /^\w*$/ };
  };
}
