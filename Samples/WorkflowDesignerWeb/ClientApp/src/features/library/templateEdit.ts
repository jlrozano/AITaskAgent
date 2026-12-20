// Edición de los metadatos y parámetros de una plantilla (RF-24). Puro: del esquema `parameters` a borradores de fila y de vuelta.
// Los nombres de los parámetros ya existentes no se cambian (los steps los referencian con `${{ params.x }}`); de una propiedad
// se editan descripción, valor por defecto, obligatoriedad y `x-editor`; lo demás del esquema (mínimos, enum…) se conserva.
import type { JsonSchema, JsonValue } from '../../api/types';
import { parameterNameError } from '../../domain';

export type ParamType = 'string' | 'integer' | 'number' | 'boolean';
const SIMPLE: readonly string[] = ['string', 'integer', 'number', 'boolean'];

export interface ParamDraft {
  name: string;
  /** `null`: tipo que aquí no se edita (lista, objeto…): se conserva tal cual. */
  type: ParamType | null;
  description: string;
  /** Texto del valor por defecto; vacío = sin valor por defecto. */
  defaultText: string;
  required: boolean;
  /** `x-editor` de una cadena: ninguno, perfil o prompt. */
  editor: '' | 'profile' | 'prompt';
  /** Parámetro nuevo: su nombre aún se puede escribir. */
  added?: boolean;
}

const typeOf = (schema: JsonSchema): ParamType | null => {
  const raw = Array.isArray(schema.type) ? schema.type.filter((t) => t !== 'null') : schema.type ? [schema.type] : [];
  return raw.length === 1 && SIMPLE.includes(raw[0]!) ? (raw[0] as ParamType) : null;
};

export function toDrafts(parameters: JsonSchema | null | undefined): ParamDraft[] {
  const required = new Set(parameters?.required ?? []);
  return Object.entries(parameters?.properties ?? {}).map(([name, schema]) => ({
    name,
    type: typeOf(schema),
    description: schema.description ?? '',
    defaultText: schema.default === undefined ? '' : typeof schema.default === 'string' ? schema.default : JSON.stringify(schema.default),
    required: required.has(name),
    // `role` es el nombre de `profile` antes de 0.1: se lee como `profile` (y se guarda así).
    editor: schema['x-editor'] === 'profile' || schema['x-editor'] === 'role' ? 'profile' : schema['x-editor'] === 'prompt' ? 'prompt' : '',
  }));
}

/** Error del valor por defecto escrito según el tipo, o null. */
export function defaultError(draft: ParamDraft): string | null {
  const text = draft.defaultText.trim();
  if (draft.type === null || text === '' || draft.type === 'string') return null;
  if (draft.type === 'boolean') return text === 'true' || text === 'false' ? null : 'Debe ser true o false.';
  const n = Number(text);
  if (!Number.isFinite(n)) return 'Debe ser un número.';
  return draft.type === 'integer' && !Number.isInteger(n) ? 'Debe ser un entero.' : null;
}

/** Errores por nombre de parámetro (nombre inválido o repetido, valor por defecto que no es del tipo). */
export function draftErrors(drafts: readonly ParamDraft[]): Record<string, string> {
  const errors: Record<string, string> = {};
  const seen = new Set<string>();
  for (const draft of drafts) {
    const problem = (draft.added ? parameterNameError(draft.name) : null) ?? (seen.has(draft.name) ? `«${draft.name}» está repetido.` : null) ?? defaultError(draft);
    if (problem) errors[draft.name] = problem;
    seen.add(draft.name);
  }
  return errors;
}

function defaultValue(draft: ParamDraft): JsonValue | undefined {
  const text = draft.defaultText.trim();
  if (draft.type === 'string') return draft.defaultText === '' ? undefined : draft.defaultText;
  if (text === '') return undefined;
  return draft.type === 'boolean' ? text === 'true' : Number(text);
}

/** El esquema `parameters` resultante (undefined si no queda ningún parámetro). Parte del original para conservar lo no editable. */
export function fromDrafts(drafts: readonly ParamDraft[], original: JsonSchema | null | undefined): JsonSchema | undefined {
  if (drafts.length === 0) return undefined;
  const properties: Record<string, JsonSchema> = {};
  for (const draft of drafts) {
    const base: JsonSchema = { ...(original?.properties?.[draft.name] ?? {}) };
    if (draft.type === null) {
      properties[draft.name] = base;
      continue;
    }
    base.type = draft.type;
    for (const key of ['description', 'default', 'x-editor'] as const) delete base[key];
    if (draft.description.trim()) base.description = draft.description.trim();
    const value = defaultValue(draft);
    if (value !== undefined) base.default = value;
    if (draft.type === 'string' && draft.editor) base['x-editor'] = draft.editor;
    properties[draft.name] = base;
  }
  const required = drafts.filter((d) => d.required).map((d) => d.name);
  const schema: JsonSchema = { ...(original ?? {}), type: 'object', properties, additionalProperties: original?.additionalProperties ?? false };
  if (required.length > 0) schema.required = required;
  else delete schema.required;
  return schema;
}
