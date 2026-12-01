// Lenguaje de un step de código: JavaScript (`ScriptStep`, propiedad `script`, worker V8 aislado, §18) o C# (`CSharpStep`, propiedad
// `code`, unidad Roslyn en el proceso, §15). No hay clave `language`: el lenguaje ES el tipo del step, que ya viaja en el YAML y en el
// documento y que el Core valida contra el catálogo. Cambiar de lenguaje es cambiar el tipo con un solo parche (un paso de deshacer):
// el código pasa a la propiedad del otro tipo comentado línea a línea (los dos lenguajes comentan con `//`) bajo un cuerpo mínimo que
// ya es válido, y las propiedades que el otro tipo no declara se quitan (se informan). Hooks, validadores y schemas se conservan: son de
// StepBase, que los dos tipos comparten.
import type { JsonSchema, JsonValue, StepNodeDto } from '../api/types';
import type { StepPatch } from './graphEdits';

export type CodeStepLanguage = 'javascript' | 'csharp';

export const CODE_STEP_TYPES: Record<CodeStepLanguage, { tag: string; property: string; label: string; body: string }> = {
  javascript: { tag: 'ScriptStep', property: 'script', label: 'JavaScript', body: 'return input;' },
  csharp: { tag: 'CSharpStep', property: 'code', label: 'C#', body: 'return call.Ok(call.Input.Value);' },
};

/** El lenguaje de un step de código, o null si el step no es de código. */
export function codeLanguageOf(step: Pick<StepNodeDto, 'type'>): CodeStepLanguage | null {
  if (step.type === CODE_STEP_TYPES.javascript.tag) return 'javascript';
  if (step.type === CODE_STEP_TYPES.csharp.tag) return 'csharp';
  return null;
}

/** El código de antes, comentado, bajo el cuerpo mínimo del lenguaje nuevo. Sin código, solo el cuerpo mínimo. */
export function carryCode(text: string, from: CodeStepLanguage, to: CodeStepLanguage): string {
  const body = CODE_STEP_TYPES[to].body;
  if (text.trim() === '') return body;
  const commented = text
    .replace(/\r\n/g, '\n')
    .replace(/\n+$/, '')
    .split('\n')
    .map((line) => (line === '' ? '//' : `// ${line}`))
    .join('\n');
  return `${body}\n\n// Código ${CODE_STEP_TYPES[from].label} anterior (reescríbelo en ${CODE_STEP_TYPES[to].label}):\n${commented}\n`;
}

export interface CodeLanguageChange {
  patch: StepPatch;
  /** Propiedades que el tipo nuevo no declara y se quitan. */
  dropped: string[];
}

/**
 * El parche que pasa `step` a `to`. `targetParameters` es el esquema de propiedades del tipo nuevo (catálogo): lo que no declara se quita.
 * null si el step ya está en ese lenguaje o no es de código.
 */
export function changeCodeLanguage(step: StepNodeDto, to: CodeStepLanguage, targetParameters: JsonSchema | undefined): CodeLanguageChange | null {
  const from = codeLanguageOf(step);
  if (from === null || from === to) return null;
  const source = CODE_STEP_TYPES[from];
  const target = CODE_STEP_TYPES[to];
  const declared = new Set(Object.keys(targetParameters?.properties ?? {}));
  const properties: Record<string, JsonValue | undefined> = {};
  const dropped: string[] = [];
  for (const name of Object.keys(step.properties)) {
    if (name === source.property) continue;
    if (!declared.has(name)) {
      properties[name] = undefined;
      dropped.push(name);
    }
  }
  const text = typeof step.properties[source.property] === 'string' ? (step.properties[source.property] as string) : '';
  properties[source.property] = undefined;
  properties[target.property] = carryCode(text, from, to);
  return { patch: { type: target.tag, properties }, dropped };
}
