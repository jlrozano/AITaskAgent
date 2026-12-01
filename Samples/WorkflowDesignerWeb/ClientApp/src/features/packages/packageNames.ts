// Funciones puras del menú de paquetes: validación de nombres y fechas (la lógica común vive en domain/ y shared/).
import { validateName } from '../../domain';

export { formatUpdatedAt } from '../../shared/format';

/** Mensaje de error del nombre o null si es válido. `existing` son los nombres ya usados. */
export function validatePackageName(name: string, existing: readonly string[], existsPhrase = 'un paquete llamado'): string | null {
  return validateName(name, existing, existsPhrase);
}
