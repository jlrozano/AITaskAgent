// Funciones puras de los ajustes de la aplicación.
import type { NugetSourceEntryDto } from '../../api/types';

/** ¿Las dos listas de orígenes son la misma (mismo orden, nombre, origen y estado)? */
export function sameEntries(a: NugetSourceEntryDto[], b: NugetSourceEntryDto[]): boolean {
  return a.length === b.length && a.every((x, i) => x.name === b[i]!.name && x.source === b[i]!.source && x.enabled === b[i]!.enabled);
}

/** `12582912` -> `12,0 MB`. */
export function formatBytes(bytes: number): string {
  if (bytes < 1024) return `${bytes} B`;
  const units = ['KB', 'MB', 'GB'];
  let value = bytes / 1024;
  let unit = 0;
  while (value >= 1024 && unit < units.length - 1) {
    value /= 1024;
    unit++;
  }
  return `${value.toFixed(1).replace('.', ',')} ${units[unit]}`;
}
