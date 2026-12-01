// Comprobaciones puras de schemas y prompts: parseo y forma de JSON Schema, usos en el documento y variables de
// plantilla. Las plantillas del motor interpolan `{{ x }}` (AITaskAgent.Core/Support/Template/TemplateProviderGuide.md); no se detecta nada más.
import type { JsonObject, JsonValue, WorkflowDocumentDto } from '../../../api/types';
import { allSteps } from '../../../domain';
import { sameName } from './environmentOps';

const SCHEMA_KEYWORDS = new Set([
  '$schema', '$id', '$ref', '$defs', 'definitions', 'title', 'description', 'type', 'properties', 'required', 'items', 'enum', 'const',
  'default', 'format', 'minimum', 'maximum', 'exclusiveMinimum', 'exclusiveMaximum', 'minLength', 'maxLength', 'pattern', 'minItems',
  'maxItems', 'uniqueItems', 'additionalProperties', 'patternProperties', 'oneOf', 'anyOf', 'allOf', 'not', 'if', 'then', 'else',
]);
const SCHEMA_TYPES = new Set(['string', 'number', 'integer', 'boolean', 'object', 'array', 'null']);

export type SchemaParse = { ok: true; value: JsonObject } | { ok: false; error: string };

/** Texto → objeto de JSON Schema, o el motivo por el que no lo es. */
export function parseSchemaText(text: string): SchemaParse {
  let value: unknown;
  try {
    value = JSON.parse(text);
  } catch (e) {
    return { ok: false, error: `JSON no válido: ${e instanceof Error ? e.message : String(e)}` };
  }
  if (typeof value !== 'object' || value === null || Array.isArray(value)) {
    return { ok: false, error: 'Un JSON Schema debe ser un objeto ({ ... }).' };
  }
  const keys = Object.keys(value);
  if (keys.length > 0 && !keys.some((k) => SCHEMA_KEYWORDS.has(k))) {
    return { ok: false, error: 'El objeto no tiene ninguna palabra clave de JSON Schema (type, properties, $ref…).' };
  }
  const type = (value as JsonObject).type;
  const types = Array.isArray(type) ? type : type === undefined ? [] : [type];
  const bad = types.find((t) => typeof t !== 'string' || !SCHEMA_TYPES.has(t));
  if (bad !== undefined) return { ok: false, error: `«type» tiene un valor no válido: ${JSON.stringify(bad)}.` };
  return { ok: true, value: value as JsonObject };
}

/** JSON con sangría de 2; si no parsea devuelve `null`. */
export function formatJsonText(text: string): string | null {
  try {
    return JSON.stringify(JSON.parse(text) as JsonValue, null, 2);
  } catch {
    return null;
  }
}

export interface SchemaUsage {
  stepId: string;
  field: 'inputSchema' | 'outputSchema';
}

/** Steps del documento que usan el schema (los nombres de schema son nombres de fichero). */
export function schemaUsage(document: WorkflowDocumentDto, name: string): SchemaUsage[] {
  const used: SchemaUsage[] = [];
  for (const { step } of allSteps(document)) {
    if (step.inputSchema !== undefined && sameName(step.inputSchema, name)) used.push({ stepId: step.id, field: 'inputSchema' });
    if (step.outputSchema !== undefined && sameName(step.outputSchema, name)) used.push({ stepId: step.id, field: 'outputSchema' });
  }
  return used;
}

export interface TemplateScan {
  /** Expresiones `{{ ... }}` distintas, en orden de aparición. */
  variables: string[];
  /** `{{` sin cerrar o `}}` sin abrir. */
  unbalanced: boolean;
}

export function scanTemplate(text: string): TemplateScan {
  const variables: string[] = [];
  const re = /\{\{([^{}]*)\}\}/g;
  for (const match of text.matchAll(re)) {
    const expr = (match[1] ?? '').trim();
    if (expr !== '' && !variables.includes(expr)) variables.push(expr);
  }
  const rest = text.replace(re, '');
  return { variables, unbalanced: rest.includes('{{') || rest.includes('}}') };
}
