// Entrada JSON de la ejecución: análisis con mensaje legible, ejemplos y última entrada recordada por workflow.
import type { JsonValue } from '../../api/types';

export type ParsedInput = { ok: true; value: JsonValue } | { ok: false; message: string };

export function parseRunInput(text: string): ParsedInput {
  if (text.trim() === '') return { ok: false, message: 'La entrada está vacía: escribe un JSON (por ejemplo {} o "texto").' };
  try {
    return { ok: true, value: JSON.parse(text) as JsonValue };
  } catch (error) {
    const detail = error instanceof Error ? error.message : String(error);
    return { ok: false, message: `La entrada no es JSON válido: ${detail}` };
  }
}

export interface InputExample {
  label: string;
  text: string;
}

export const INPUT_EXAMPLES: readonly InputExample[] = [
  { label: 'Texto', text: '{ "text": "hola" }' },
  { label: 'Vacío', text: '{}' },
  { label: 'Lista', text: '{ "items": [1, 2, 3] }' },
  { label: 'Fallo simulado (mock)', text: '{ "$failAt": "classify" }' },
];

export const DEFAULT_INPUT = INPUT_EXAMPLES[0]!.text;

const KEY_PREFIX = 'workflowDesigner.runInput.';

/** Lee la última entrada de un workflow; null si no hay o el almacenamiento no está disponible. */
export function loadLastInput(workflow: string | null): string | null {
  if (!workflow) return null;
  try {
    return window.localStorage.getItem(KEY_PREFIX + workflow);
  } catch {
    return null;
  }
}

export function saveLastInput(workflow: string | null, text: string): void {
  if (!workflow) return;
  try {
    window.localStorage.setItem(KEY_PREFIX + workflow, text);
  } catch {
    // Modo privado o almacenamiento bloqueado: la entrada simplemente no se recuerda.
  }
}
