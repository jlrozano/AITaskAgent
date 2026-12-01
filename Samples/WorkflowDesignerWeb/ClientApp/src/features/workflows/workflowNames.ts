// Funciones puras de la validación de workflows: unir errores locales y remotos y describirlos.
import type { ValidationErrorDto } from '../../api/types';

/** Une errores locales y remotos sin repetir (mismo step y mensaje). */
export function mergeValidationErrors(local: readonly ValidationErrorDto[], remote: readonly ValidationErrorDto[]): ValidationErrorDto[] {
  const seen = new Set<string>();
  const merged: ValidationErrorDto[] = [];
  for (const error of [...local, ...remote]) {
    const key = `${error.stepId ?? ''}|${error.message}`;
    if (seen.has(key)) continue;
    seen.add(key);
    merged.push({ message: error.message, line: error.line, column: error.column, stepId: error.stepId, code: error.code });
  }
  return merged;
}

/** «Línea 3, columna 5: mensaje» cuando hay posición; solo el mensaje si no. */
export function describeError(error: ValidationErrorDto): string {
  if (error.line === undefined) return error.message;
  const where = error.column === undefined ? `Línea ${error.line}` : `Línea ${error.line}, columna ${error.column}`;
  return `${where}: ${error.message}`;
}
