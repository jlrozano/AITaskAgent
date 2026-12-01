// Plantillas `{{ … }}` de prompts y mensajes (TinyTemplateRendered del framework). El modelo que ve una plantilla es `input` (el valor
// de entrada del step) y `context` (las variables del pipeline, con las claves en minúsculas): ver PromptTemplateResolver.Resolve y
// TemplateExpression. Aquí se proponen esas dos raíces, las variables del contexto que el workflow escribe y las propiedades de entrada
// conocidas; fuera de `{{ }}` no se propone nada (es texto libre).
import type { CodeCompletion, CodeCompletionSource } from '../types';

export interface TemplateVariables {
  /** Claves del contexto que el workflow escribe o lee (sin `context.`). */
  contextKeys?: readonly string[];
  /** Propiedades conocidas del valor de entrada (sin `input.`). */
  inputProperties?: readonly string[];
}

/** ¿Está `pos` dentro de un `{{ … }}` abierto? Devuelve dónde empieza la expresión. */
export function templateExpressionAt(text: string, pos: number): number | null {
  const open = text.lastIndexOf('{{', pos - 1);
  if (open < 0) return null;
  const close = text.lastIndexOf('}}', pos - 1);
  return close > open ? null : open + 2;
}

export function templateCompletionSource(variables: TemplateVariables = {}): CodeCompletionSource {
  return ({ text, pos, explicit }) => {
    const start = templateExpressionAt(text, pos);
    if (start === null) return null;
    const expression = text.slice(start, pos);
    const path = /([A-Za-z_][\w]*)\s*\.\s*([\w]*)$/.exec(expression);
    if (path) {
      const root = path[1]!.toLowerCase();
      const from = pos - path[2]!.length;
      if (root === 'context')
        return { from, options: (variables.contextKeys ?? []).map((k) => ({ label: k.toLowerCase(), type: 'variable', detail: 'variable del contexto' })), validFor: /^\w*$/ };
      if (root === 'input')
        return { from, options: (variables.inputProperties ?? []).map((k) => ({ label: k, type: 'property', detail: 'entrada del step' })), validFor: /^\w*$/ };
      return null;
    }
    const word = /([A-Za-z_]\w*)?$/.exec(expression)![0];
    if (word === '' && !explicit && expression.trim() !== '') return null;
    const roots: CodeCompletion[] = [
      { label: 'input', type: 'variable', detail: 'entrada del step', info: 'Valor de entrada del step (el resultado del anterior): {{ input.propiedad }}.', boost: 2 },
      { label: 'context', type: 'namespace', detail: 'variables del pipeline', info: 'Variables del pipeline, con las claves en minúsculas: {{ context.clave }}.', boost: 2 },
      ...(variables.contextKeys ?? []).map((k) => ({ label: `context.${k.toLowerCase()}`, type: 'variable', detail: 'variable del contexto' })),
    ];
    return { from: pos - word.length, options: roots, validFor: /^[\w.]*$/ };
  };
}

/** Claves del contexto que escriben los scripts y los steps C# del workflow (`context.set('k'`, `call.Set("k"`) o que leen otras plantillas. */
export function contextKeysIn(texts: readonly string[]): string[] {
  const keys = new Set<string>();
  const patterns = [/\bcontext\.(?:set|get)\(\s*['"]([\w.-]+)['"]/g, /\bcall\.(?:Set|Get<[^>]*>)\(\s*"([\w.-]+)"/g, /\{\{[^}]*?\bcontext\.([A-Za-z_]\w*)/g];
  for (const text of texts) for (const re of patterns) for (const m of text.matchAll(re)) keys.add(m[1]!.toLowerCase());
  return [...keys].sort();
}
