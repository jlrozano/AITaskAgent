// Respuesta a una ejecución suspendida: se escribe como JSON o como texto y se envía tal cual.
import type { JsonValue } from '../../api/types';

export type ParsedResponse = { ok: true; value: JsonValue } | { ok: false; message: string };

/** JSON si el texto lo es (`{"approved":true}`, `42`, `"si"`); si no, el texto tal cual como cadena. */
export function parseResponseText(text: string): ParsedResponse {
  const trimmed = text.trim();
  if (trimmed === '') return { ok: false, message: 'Escribe una respuesta (JSON o texto).' };
  try {
    return { ok: true, value: JSON.parse(trimmed) as JsonValue };
  } catch {
    return { ok: true, value: text };
  }
}

/** JSON con sangría para mostrar `dataToReview`; null si no hay datos. */
export function formatReviewData(data: JsonValue | undefined): string | null {
  if (data === undefined || data === null) return null;
  return typeof data === 'string' ? data : JSON.stringify(data, null, 2);
}

export function formatSuspendedAt(iso: string): string {
  const date = new Date(iso);
  return Number.isNaN(date.getTime()) ? iso : date.toLocaleString('es-ES');
}
