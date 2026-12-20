// Esquema (JSON Schema de `parameters`) → descriptores de campo. Puro: sin React ni dominio del documento.
import type { JsonSchema, JsonSchemaType, JsonValue } from '../../api/types';

export type FieldKind =
  | 'string'
  | 'text'
  | 'code'
  | 'prompt'
  | 'profile'
  | 'number'
  | 'boolean'
  | 'enum'
  | 'stringList'
  | 'intList'
  | 'stringMap'
  | 'tools'
  | 'scriptNames'
  | 'json';

export interface FieldDescriptor {
  name: string;
  kind: FieldKind;
  description?: string;
  required: boolean;
  /** Valor por defecto del step cuando la propiedad no está en el YAML. */
  defaultValue?: JsonValue;
  /** Solo `number`: true = entero. */
  integer?: boolean;
  min?: number;
  max?: number;
  /** Solo `enum`. */
  options?: JsonValue[];
  /** Solo `code`. */
  language?: string;
  /** Solo `json`: el esquema de la propiedad (el editor propone claves y valores y avisa de lo que no cumple). */
  schema?: JsonSchema;
  /** Valor literal: el esquema pide `x-literal` (no admite plantillas `{{ }}`; el framework las rechaza). */
  literal?: boolean;
  /** false = propiedad que trae el documento pero que el esquema del step no declara. */
  known: boolean;
}

const MULTILINE_NAME = /prompt|script|message|body|text/i;

function typesOf(schema: JsonSchema): JsonSchemaType[] {
  const raw = schema.type === undefined ? [] : Array.isArray(schema.type) ? schema.type : [schema.type];
  return raw.filter((t) => t !== 'null');
}

type KindInfo = Pick<FieldDescriptor, 'kind' | 'integer' | 'language' | 'options'>;

function kindOf(name: string, schema: JsonSchema, stepTag: string | undefined): KindInfo {
  if (stepTag === 'LlmStep' && name === 'profileName') return { kind: 'profile' };
  if (schema['x-editor'] === 'tools') return { kind: 'tools' };
  // `uses` y `allow` de un ScriptStep (§18): nombres de librerías del paquete y de funciones del host.
  if (schema['x-editor'] === 'script-libraries' || schema['x-editor'] === 'script-host') return { kind: 'scriptNames' };
  // Parámetros de una plantilla (§7.1): `x-editor: profile|prompt` elige un perfil o un prompt del paquete (`role`, el nombre de antes de 0.1, vale como `profile`).
  if (schema['x-editor'] === 'profile' || schema['x-editor'] === 'role') return { kind: 'profile' };
  if (schema['x-editor'] === 'prompt') return { kind: 'prompt' };
  if (Array.isArray(schema.enum) && schema.enum.length > 0) return { kind: 'enum', options: schema.enum };
  const types = typesOf(schema);
  if (types.length !== 1) return { kind: 'json' };
  switch (types[0]) {
    case 'string': {
      const editor = schema['x-editor'];
      if (editor?.startsWith('code:')) return { kind: 'code', language: editor.slice(5) || 'text' };
      if (stepTag === 'ScriptStep' && name === 'script') return { kind: 'code', language: 'javascript' };
      if (/prompt/i.test(name)) return { kind: 'prompt' };
      if (editor === 'multiline' || MULTILINE_NAME.test(name)) return { kind: 'text' };
      return { kind: 'string' };
    }
    case 'integer':
      return { kind: 'number', integer: true };
    case 'number':
      return { kind: 'number', integer: false };
    case 'boolean':
      return { kind: 'boolean' };
    case 'array':
      if (schema.items?.enum) return { kind: 'json' };
      if (schema.items?.type === 'string') return { kind: 'stringList' };
      return schema.items?.type === 'integer' ? { kind: 'intList' } : { kind: 'json' };
    case 'object': {
      // Mapa texto → texto (`additionalProperties: { type: string }` y sin propiedades propias), p. ej. el `env` de ExecStep.
      const extra = schema.additionalProperties;
      const isStringMap = typeof extra === 'object' && extra !== null && extra.type === 'string' && !extra.enum && !schema.properties;
      return isStringMap ? { kind: 'stringMap' } : { kind: 'json' };
    }
    default:
      return { kind: 'json' };
  }
}

/**
 * Un campo por propiedad del esquema, en el orden en que el esquema las declara. Una propiedad con valor por defecto no es
 * obligatoria aunque el esquema la liste en `required` (el catálogo marca «no anulable = obligatorio»): omitirla usa el defecto,
 * así que no lleva `*` y vaciarla la quita.
 */
export function schemaToFields(parameters: JsonSchema | undefined, stepTag?: string): FieldDescriptor[] {
  const required = new Set(parameters?.required ?? []);
  return Object.entries(parameters?.properties ?? {}).map(([name, schema]) => {
    const descriptor: FieldDescriptor = { name, ...kindOf(name, schema, stepTag), required: required.has(name) && schema.default === undefined, known: true };
    if (schema['x-literal'] === true) descriptor.literal = true;
    if (schema.description) descriptor.description = schema.description;
    if (schema.default !== undefined) descriptor.defaultValue = schema.default;
    if (descriptor.kind === 'json') descriptor.schema = schema;
    if (descriptor.kind === 'number') {
      if (schema.minimum !== undefined) descriptor.min = schema.minimum;
      if (schema.maximum !== undefined) descriptor.max = schema.maximum;
    }
    return descriptor;
  });
}

function kindForValue(value: JsonValue): FieldKind {
  if (typeof value === 'string') return value.includes('\n') || value.length > 80 ? 'text' : 'string';
  if (typeof value === 'number') return 'number';
  if (typeof value === 'boolean') return 'boolean';
  if (Array.isArray(value) && value.every((v) => typeof v === 'string')) return 'stringList';
  return 'json';
}

/** Campos para las propiedades del documento que el esquema no declara (se conservan y se pueden editar o quitar). */
export function unknownFields(properties: Record<string, JsonValue>, declared: ReadonlySet<string>): FieldDescriptor[] {
  return Object.entries(properties)
    .filter(([name]) => !declared.has(name))
    .map(([name, value]) => ({
      name,
      kind: kindForValue(value),
      integer: typeof value === 'number' && Number.isInteger(value),
      required: false,
      known: false,
    }));
}
