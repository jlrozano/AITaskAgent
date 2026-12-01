// Entrada de ejemplo y validación sencilla a partir del JSON Schema que declara el primer step (`inputSchema`).
// Puro: sin React. La validación es deliberadamente parcial (requeridas, adicionales y tipo); lo demás lo valida el
// servidor, y los nodos con $ref/oneOf/anyOf/allOf no se juzgan para no bloquear entradas válidas.
import type { JsonSchema, JsonValue } from '../../api/types';

const MAX_DEPTH = 4;
const isObject = (value: unknown): value is Record<string, unknown> => typeof value === 'object' && value !== null && !Array.isArray(value);

function typeOf(schema: JsonSchema): string | undefined {
  const type = Array.isArray(schema.type) ? schema.type.find((t) => t !== 'null') : schema.type;
  if (type) return type;
  if (schema.properties) return 'object';
  if (schema.items) return 'array';
  return undefined;
}

/** Ejemplo mínimo válido: solo propiedades `required`, con `default`/`examples`/`enum[0]` si existen. */
export function exampleFromSchema(schema: JsonSchema | null | undefined, depth = 0): JsonValue {
  if (!schema) return null;
  if (schema.default !== undefined) return schema.default;
  const examples = schema['examples'];
  if (Array.isArray(examples) && examples.length > 0) return examples[0] as JsonValue;
  if (schema.enum && schema.enum.length > 0) return schema.enum[0]!;
  const branch = schema.oneOf?.[0] ?? schema.anyOf?.[0];
  if (branch) return exampleFromSchema(branch, depth);
  switch (typeOf(schema)) {
    case 'string':
      return '';
    case 'number':
    case 'integer':
      return 0;
    case 'boolean':
      return false;
    case 'array':
      return [];
    case 'object': {
      const out: Record<string, JsonValue> = {};
      if (depth >= MAX_DEPTH) return out;
      for (const key of schema.required ?? []) out[key] = exampleFromSchema(schema.properties?.[key], depth + 1);
      return out;
    }
    default:
      return null;
  }
}

/** Texto JSON con sangría de dos espacios, listo para el editor. */
export const exampleTextFromSchema = (schema: JsonSchema): string => JSON.stringify(exampleFromSchema(schema), null, 2);

/** Claves de primer nivel: `message (string, obligatoria)`; primero las obligatorias. */
export function describeSchemaKeys(schema: JsonSchema | null | undefined, limit = 8): string[] {
  const properties = schema?.properties;
  if (!properties) return [];
  const required = new Set(schema.required ?? []);
  const keys = [...Object.keys(properties)].sort((a, b) => Number(required.has(b)) - Number(required.has(a)));
  const lines = keys.slice(0, limit).map((key) => `${key} (${typeOf(properties[key]!) ?? 'any'}, ${required.has(key) ? 'obligatoria' : 'opcional'})`);
  if (keys.length > limit) lines.push(`… y ${keys.length - limit} más`);
  return lines;
}

function jsonKind(value: JsonValue): string {
  if (value === null) return 'null';
  if (Array.isArray(value)) return 'array';
  return typeof value;
}

function matchesType(value: JsonValue, type: string): boolean {
  const kind = jsonKind(value);
  if (type === 'integer') return typeof value === 'number' && Number.isInteger(value);
  return kind === type;
}

function check(value: JsonValue, schema: JsonSchema, path: string, issues: string[]): void {
  if (schema.$ref || schema.oneOf || schema.anyOf || schema['allOf']) return;
  const declared = Array.isArray(schema.type) ? schema.type : schema.type ? [schema.type] : [];
  if (declared.length > 0 && !declared.some((t) => matchesType(value, t))) {
    issues.push(`${path}: se esperaba ${declared.join(' o ')} y es ${jsonKind(value)}.`);
    return;
  }
  if (!isObject(value)) return;
  const properties = schema.properties ?? {};
  for (const key of schema.required ?? []) {
    if (!(key in value)) issues.push(`${path}/${key}: falta la propiedad obligatoria.`);
  }
  for (const [key, child] of Object.entries(value)) {
    const sub = properties[key];
    if (sub) check(child, sub, `${path}/${key}`, issues);
    else if (schema.additionalProperties === false) issues.push(`${path}/${key}: propiedad no admitida por el schema.`);
  }
}

/** Incumplimientos de `value` respecto a `schema` (lista vacía = cumple o no se puede juzgar). */
export function validateAgainstSchema(value: JsonValue, schema: JsonSchema | null | undefined): string[] {
  if (!schema) return [];
  const issues: string[] = [];
  check(value, schema, '#', issues);
  return issues;
}
