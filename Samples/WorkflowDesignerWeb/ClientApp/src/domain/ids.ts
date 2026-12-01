// Identificadores: ids de step (únicos en todo el documento, sin `/`) y nombres de recursos del workspace.
import type { WorkflowDocumentDto } from '../api/types';
import { collectIds } from './documentTree';

export const IMPLICIT_GROUP_TAG = 'GroupStep';

/** Un id de step válido: no vacío, sin `/` (separa rutas de caché) y sin espacios en los extremos. */
export function isValidStepId(id: string): boolean {
  return id.length > 0 && !id.includes('/') && id.trim() === id;
}

const DEVICE_NAMES = /^(con|prn|aux|nul|com[0-9]|lpt[0-9])$/i;

/**
 * Nombres de paquete, schema y prompt (acaban en rutas de disco y de URL): `[A-Za-z0-9._-]+`, hasta 100 caracteres, sin
 * `..`, sin punto final y sin nombres de dispositivo de Windows (RN-01 de la especificación de paquetes).
 */
export function isValidResourceName(name: string): boolean {
  if (!/^[A-Za-z0-9._-]+$/.test(name) || name.length > 100 || name.includes('..') || name.endsWith('.')) return false;
  return !DEVICE_NAMES.test(name.split('.')[0]!);
}

/**
 * Mensaje de error de un nombre de paquete, schema, prompt o elemento de la biblioteca, o null si es válido. `existing` son los
 * nombres ya usados (sin distinguir mayúsculas); `existsPhrase`, cómo se dice que ya hay uno («un paquete llamado»).
 */
export function validateName(name: string, existing: readonly string[], existsPhrase = 'un paquete llamado'): string | null {
  if (name === '') return 'Escribe un nombre.';
  if (name.length > 100) return 'El nombre admite 100 caracteres como máximo.';
  if (!isValidResourceName(name)) return 'Usa solo letras, números, «.», «_» o «-» (sin espacios, «..», punto final ni nombres reservados como CON o NUL).';
  if (existing.some((n) => n.toLowerCase() === name.toLowerCase())) return `Ya existe ${existsPhrase} «${name}».`;
  return null;
}

/** Base de id para un tag: los caracteres no admitidos pasan a `_`. */
function baseFor(tag: string | undefined): string {
  const raw = (tag ?? IMPLICIT_GROUP_TAG).trim() || 'Step';
  return raw.replace(/[/\s]+/g, '_');
}

/** Primer `<tag>_<n>` (n ≥ 1) que no está en uso en el documento. */
export function uniqueStepId(existing: WorkflowDocumentDto | Iterable<string>, tag: string | undefined): string {
  const used = new Set(isDocument(existing) ? collectIds(existing) : existing);
  const base = baseFor(tag);
  for (let n = 1; ; n++) {
    const candidate = `${base}_${n}`;
    if (!used.has(candidate)) return candidate;
  }
}

function isDocument(value: unknown): value is WorkflowDocumentDto {
  return typeof value === 'object' && value !== null && 'steps' in value && Array.isArray((value as WorkflowDocumentDto).steps);
}
