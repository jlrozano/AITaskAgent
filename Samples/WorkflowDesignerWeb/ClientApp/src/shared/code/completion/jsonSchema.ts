// JSON guiado por un JSON Schema: propuestas de claves y valores según la posición del cursor, y comprobación del documento contra el
// schema (tipos, `required`, `enum`, `additionalProperties: false`). Puro y tolerante: el texto puede estar a medio escribir. Cubre el
// subconjunto de JSON Schema que usan los schemas del paquete y los que genera el framework (`properties`, `items`, `required`, `enum`,
// `const`, `type`, `additionalProperties`, `$ref` locales `#/definitions/…` y `#/$defs/…`, `anyOf`/`oneOf` para proponer).
import type { CodeCompletion, CodeCompletionSource, CodeRangeDiagnostic } from '../types';

export type SchemaNode = { [key: string]: unknown };

const isObject = (value: unknown): value is SchemaNode => typeof value === 'object' && value !== null && !Array.isArray(value);

// ── Posición del cursor ────────────────────────────────────────────────────────────────────────────────────────────────────────

export interface JsonCursor {
  /** Ruta del contenedor que se está escribiendo (claves y posiciones de array). */
  path: (string | number)[];
  /** `key` = se escribe una clave de objeto; `value` = el valor de `path` (la clave o posición ya está en `path`). */
  mode: 'key' | 'value';
  /** Inicio y fin del texto que se sustituye (con las comillas si las hay). */
  from: number;
  to: number;
  /** Claves ya escritas en el objeto actual (modo `key`). */
  present: string[];
}

type Frame =
  | { kind: 'object'; key: string | null; expect: 'key' | 'colon' | 'value' | 'comma'; keys: string[] }
  | { kind: 'array'; index: number; expect: 'value' | 'comma' };

/** Dónde está el cursor dentro de un JSON a medio escribir, o null si no está en un sitio donde proponer (p. ej. dentro de un número). */
export function jsonCursor(text: string, pos: number): JsonCursor | null {
  const stack: Frame[] = [];
  let root: 'value' | 'done' = 'value';
  let i = 0;
  const top = () => stack[stack.length - 1];
  const afterValue = () => {
    const frame = top();
    if (!frame) root = 'done';
    else frame.expect = 'comma';
  };
  const pathOf = (includeCurrent: boolean): (string | number)[] => {
    const path: (string | number)[] = [];
    stack.forEach((frame, index) => {
      const last = index === stack.length - 1;
      if (last && !includeCurrent) return;
      path.push(frame.kind === 'object' ? (frame.key ?? '') : frame.index);
    });
    return path;
  };
  while (i < pos) {
    const c = text[i]!;
    if (c === '"') {
      let j = i + 1;
      while (j < text.length && text[j] !== '"' && text[j] !== '\n') j += text[j] === '\\' ? 2 : 1;
      const closed = j < text.length && text[j] === '"';
      if (pos <= j) {
        // El cursor está dentro de esta cadena: se sustituye entera (con sus comillas).
        const frame = top();
        const to = closed ? j + 1 : pos;
        if (frame?.kind === 'object' && frame.expect === 'key') return { path: pathOf(false), mode: 'key', from: i, to, present: frame.keys };
        if ((frame?.kind === 'object' && frame.expect === 'value') || (frame?.kind === 'array' && frame.expect === 'value') || (!frame && root === 'value'))
          return { path: pathOf(true), mode: 'value', from: i, to, present: [] };
        return null;
      }
      const value = text.slice(i + 1, j);
      const frame = top();
      if (frame?.kind === 'object' && frame.expect === 'key') {
        frame.key = value;
        frame.keys.push(value);
        frame.expect = 'colon';
      } else afterValue();
      i = j + 1;
      continue;
    }
    if (c === '{') stack.push({ kind: 'object', key: null, expect: 'key', keys: [] });
    else if (c === '[') stack.push({ kind: 'array', index: 0, expect: 'value' });
    else if (c === '}' || c === ']') {
      stack.pop();
      afterValue();
    } else if (c === ':') {
      const frame = top();
      if (frame?.kind === 'object') frame.expect = 'value';
    } else if (c === ',') {
      const frame = top();
      if (frame?.kind === 'object') {
        frame.expect = 'key';
        frame.key = null;
      } else if (frame?.kind === 'array') {
        frame.index++;
        frame.expect = 'value';
      }
    } else if (!/\s/.test(c)) {
      // Literal (número, true, false, null): hasta el siguiente separador.
      let j = i;
      while (j < text.length && !/[\s,:{}[\]"]/.test(text[j]!)) j++;
      if (pos <= j) {
        const frame = top();
        const word = { from: i, to: j };
        if ((frame?.kind === 'object' && frame.expect === 'value') || (frame?.kind === 'array' && frame.expect === 'value') || (!frame && root === 'value'))
          return { path: pathOf(true), mode: 'value', ...word, present: [] };
        if (frame?.kind === 'object' && frame.expect === 'key') return { path: pathOf(false), mode: 'key', ...word, present: frame.keys };
        return null;
      }
      afterValue();
      i = j;
      continue;
    }
    i++;
  }
  const frame = top();
  if (!frame) return root === 'value' ? { path: [], mode: 'value', from: pos, to: pos, present: [] } : null;
  if (frame.kind === 'object' && frame.expect === 'key') return { path: pathOf(false), mode: 'key', from: pos, to: pos, present: frame.keys };
  if (frame.expect === 'value') return { path: pathOf(true), mode: 'value', from: pos, to: pos, present: [] };
  return null;
}

// ── Schema ─────────────────────────────────────────────────────────────────────────────────────────────────────────────────────

/** Sigue un `$ref` local (`#`, `#/definitions/x`, `#/$defs/x`); los demás no se siguen. */
function deref(root: SchemaNode, node: unknown, depth = 0): SchemaNode | null {
  if (!isObject(node)) return null;
  const ref = node.$ref;
  if (typeof ref !== 'string' || depth > 16) return node;
  if (ref === '#') return deref(root, root, depth + 1);
  const match = /^#\/(definitions|\$defs)\/(.+)$/.exec(ref);
  if (!match) return node;
  const group = root[match[1]!];
  return isObject(group) ? deref(root, group[decodeURIComponent(match[2]!)], depth + 1) : null;
}

/** Variantes de un nodo (`anyOf`/`oneOf`/`allOf` aplanados) para proponer. */
function variants(root: SchemaNode, node: SchemaNode | null): SchemaNode[] {
  if (!node) return [];
  const list = [node];
  for (const key of ['anyOf', 'oneOf', 'allOf']) {
    const group = node[key];
    if (Array.isArray(group)) for (const g of group) list.push(...variants(root, deref(root, g)));
  }
  return list;
}

/** El schema de un valor por su ruta (o null si el schema no lo describe). */
export function schemaAt(root: SchemaNode, path: readonly (string | number)[]): SchemaNode[] {
  let current = variants(root, deref(root, root));
  for (const segment of path) {
    const next: SchemaNode[] = [];
    for (const node of current) {
      if (typeof segment === 'number') {
        const items = node.items;
        if (Array.isArray(items)) next.push(...variants(root, deref(root, items[segment] ?? node.additionalItems)));
        else next.push(...variants(root, deref(root, items)));
      } else {
        const properties = node.properties;
        if (isObject(properties) && segment in properties) next.push(...variants(root, deref(root, properties[segment])));
        else if (isObject(node.additionalProperties)) next.push(...variants(root, deref(root, node.additionalProperties)));
      }
    }
    current = next;
    if (current.length === 0) return [];
  }
  return current;
}

const typesOf = (node: SchemaNode): string[] => (Array.isArray(node.type) ? (node.type as string[]) : typeof node.type === 'string' ? [node.type] : []);
const describe = (node: SchemaNode | undefined) => (node && typeof node.description === 'string' ? node.description : undefined);

/** Hueco de valor según el tipo de la propiedad (snippet de CodeMirror). */
function valueTemplate(node: SchemaNode | undefined): string {
  const types = node ? typesOf(node) : [];
  if (node && Array.isArray(node.enum) && node.enum.length > 0) return '${}';
  if (types.includes('string')) return '"${}"';
  if (types.includes('object')) return '{${}}';
  if (types.includes('array')) return '[${}]';
  return '${}';
}


/** Propuestas para un cursor en un JSON guiado por `schema`. */
export function jsonSchemaCompletions(root: SchemaNode, cursor: JsonCursor): CodeCompletion[] {
  if (cursor.mode === 'key') {
    const nodes = schemaAt(root, cursor.path);
    const seen = new Set(cursor.present);
    const out: CodeCompletion[] = [];
    for (const node of nodes) {
      const properties = isObject(node.properties) ? node.properties : {};
      const required = Array.isArray(node.required) ? (node.required as string[]) : [];
      for (const [name, raw] of Object.entries(properties)) {
        if (seen.has(name) || out.some((o) => o.label === JSON.stringify(name))) continue;
        const property = deref(root, raw) ?? undefined;
        const types = property ? typesOf(property).join(' | ') : '';
        out.push({
          label: JSON.stringify(name),
          type: 'property',
          detail: [types, required.includes(name) ? 'obligatoria' : ''].filter(Boolean).join(' · ') || undefined,
          info: describe(property),
          snippet: `${JSON.stringify(name)}: ${valueTemplate(property)}`,
          boost: required.includes(name) ? 2 : 0,
        });
      }
    }
    return out;
  }
  const out: CodeCompletion[] = [];
  const add = (value: unknown, detail?: string, info?: string) => {
    const label = JSON.stringify(value);
    if (!out.some((o) => o.label === label)) out.push({ label, type: 'constant', detail, info });
  };
  for (const node of schemaAt(root, cursor.path)) {
    if (Array.isArray(node.enum)) node.enum.forEach((v) => add(v, 'enum', describe(node)));
    if ('const' in node) add(node.const, 'const', describe(node));
    if ('default' in node) add(node.default, 'por defecto', describe(node));
    const types = typesOf(node);
    if (types.includes('boolean')) {
      add(true);
      add(false);
    }
    if (types.includes('null')) add(null);
    if (types.includes('object') && !out.some((o) => o.label === '{}')) out.push({ label: '{}', type: 'constant', detail: 'objeto', snippet: '{${}}' });
    if (types.includes('array') && !out.some((o) => o.label === '[]')) out.push({ label: '[]', type: 'constant', detail: 'array', snippet: '[${}]' });
  }
  return out;
}

/** Fuente de autocompletado de un JSON guiado por `schema` (sin schema no propone nada). */
export function jsonSchemaCompletionSource(schema: SchemaNode | null | undefined): CodeCompletionSource {
  return ({ text, pos, explicit }) => {
    if (!schema) return null;
    const cursor = jsonCursor(text, pos);
    if (!cursor) return null;
    if (!explicit && cursor.from === pos && cursor.mode === 'value') return null;
    let options = jsonSchemaCompletions(schema, cursor);
    if (cursor.to <= pos) return options.length === 0 ? null : { from: cursor.from, to: cursor.to, options };
    // Dentro de una cadena ya cerrada (`"ti|"`): se sustituye la cadena entera, comillas incluidas; como lo de detrás del cursor no es
    // lo escrito, se filtra aquí por lo escrito desde la comilla y CodeMirror no vuelve a filtrar.
    const typed = text.slice(cursor.from, pos).replace(/^"/, '').toLowerCase();
    options = options.filter((o) => o.label.replace(/^"/, '').toLowerCase().startsWith(typed));
    return options.length === 0 ? null : { from: cursor.from, to: cursor.to, options, filter: false };
  };
}

// ── Parser con posiciones y comprobación contra el schema ──────────────────────────────────────────────────────────────────────

export type JsonAst =
  | { kind: 'object'; from: number; to: number; members: { key: string; keyFrom: number; keyTo: number; value: JsonAst }[] }
  | { kind: 'array'; from: number; to: number; items: JsonAst[] }
  | { kind: 'string'; from: number; to: number; value: string }
  | { kind: 'number'; from: number; to: number; value: number }
  | { kind: 'boolean'; from: number; to: number; value: boolean }
  | { kind: 'null'; from: number; to: number };

export class JsonSyntaxError extends Error {
  constructor(
    message: string,
    readonly offset: number,
  ) {
    super(message);
  }
}

/** Analiza JSON estricto conservando dónde está cada valor; lanza `JsonSyntaxError` con la posición del fallo. */
export function parseJsonAst(text: string): JsonAst {
  let i = 0;
  const fail = (message: string): never => {
    throw new JsonSyntaxError(message, Math.min(i, text.length));
  };
  const ws = () => {
    while (i < text.length && /\s/.test(text[i]!)) i++;
  };
  const string = (): { value: string; from: number; to: number } => {
    const from = i;
    let raw = '"';
    i++;
    while (i < text.length && text[i] !== '"') {
      if (text[i] === '\n') fail('Cadena sin cerrar.');
      if (text[i] === '\\') raw += text[i++];
      raw += text[i++];
    }
    if (i >= text.length) fail('Cadena sin cerrar.');
    i++;
    try {
      return { value: JSON.parse(raw + '"') as string, from, to: i };
    } catch {
      return fail('Secuencia de escape no válida.');
    }
  };
  const value = (): JsonAst => {
    ws();
    const from = i;
    const c = text[i];
    if (c === '{') {
      i++;
      const members: { key: string; keyFrom: number; keyTo: number; value: JsonAst }[] = [];
      ws();
      if (text[i] === '}') return (i++, { kind: 'object', from, to: i, members });
      for (;;) {
        ws();
        if (text[i] !== '"') fail('Se esperaba el nombre de una propiedad entre comillas.');
        const key = string();
        ws();
        if (text[i] !== ':') fail('Se esperaba «:».');
        i++;
        members.push({ key: key.value, keyFrom: key.from, keyTo: key.to, value: value() });
        ws();
        if (text[i] === ',') {
          i++;
          continue;
        }
        if (text[i] === '}') return (i++, { kind: 'object', from, to: i, members });
        fail('Se esperaba «,» o «}».');
      }
    }
    if (c === '[') {
      i++;
      const items: JsonAst[] = [];
      ws();
      if (text[i] === ']') return (i++, { kind: 'array', from, to: i, items });
      for (;;) {
        items.push(value());
        ws();
        if (text[i] === ',') {
          i++;
          continue;
        }
        if (text[i] === ']') return (i++, { kind: 'array', from, to: i, items });
        fail('Se esperaba «,» o «]».');
      }
    }
    if (c === '"') return { kind: 'string', ...string() };
    const literal = /^(?:true|false|null|-?(?:0|[1-9]\d*)(?:\.\d+)?(?:[eE][+-]?\d+)?)/.exec(text.slice(i));
    if (!literal) return fail(i >= text.length ? 'El texto termina antes de tiempo.' : `Valor no válido: «${text.slice(i, i + 12).split(/\s/)[0]}».`);
    i += literal[0].length;
    const word = literal[0];
    if (word === 'null') return { kind: 'null', from, to: i };
    if (word === 'true' || word === 'false') return { kind: 'boolean', from, to: i, value: word === 'true' };
    return { kind: 'number', from, to: i, value: Number(word) };
  };
  const result = value();
  ws();
  if (i < text.length) fail('Sobra texto después del valor JSON.');
  return result;
}

const kindMatches = (ast: JsonAst, type: string) =>
  type === ast.kind || (type === 'integer' && ast.kind === 'number' && Number.isInteger(ast.value)) || (type === 'number' && ast.kind === 'number');

const plain = (ast: JsonAst): unknown =>
  ast.kind === 'object'
    ? Object.fromEntries(ast.members.map((m) => [m.key, plain(m.value)]))
    : ast.kind === 'array'
      ? ast.items.map(plain)
      : ast.kind === 'null'
        ? null
        : ast.value;

/** Problemas del JSON frente al schema (avisos: el motor valida de verdad al ejecutar). Vacío si no hay schema o el JSON no parsea. */
export function checkJsonAgainstSchema(ast: JsonAst, root: SchemaNode): CodeRangeDiagnostic[] {
  const out: CodeRangeDiagnostic[] = [];
  const visit = (node: JsonAst, schema: SchemaNode | null, depth: number) => {
    if (!schema || depth > 32) return;
    if (Array.isArray(schema.anyOf) || Array.isArray(schema.oneOf)) return; // Varias formas: no se adivina cuál quería.
    const types = typesOf(schema);
    if (types.length > 0 && !types.some((t) => kindMatches(node, t))) {
      out.push({ from: node.from, to: node.to, severity: 'warning', message: `Se esperaba ${types.join(' o ')}.` });
      return;
    }
    if (Array.isArray(schema.enum) && !schema.enum.some((v) => JSON.stringify(v) === JSON.stringify(plain(node))))
      out.push({ from: node.from, to: node.to, severity: 'warning', message: `Valor fuera de la lista: ${schema.enum.map((v) => JSON.stringify(v)).join(', ')}.` });
    if (node.kind === 'object') {
      const properties = isObject(schema.properties) ? schema.properties : {};
      for (const name of Array.isArray(schema.required) ? (schema.required as string[]) : [])
        if (!node.members.some((m) => m.key === name)) out.push({ from: node.from, to: node.from + 1, severity: 'warning', message: `Falta la propiedad obligatoria «${name}».` });
      for (const member of node.members) {
        if (member.key in properties) visit(member.value, deref(root, properties[member.key]), depth + 1);
        else if (schema.additionalProperties === false)
          out.push({ from: member.keyFrom, to: member.keyTo, severity: 'warning', message: `El schema no admite la propiedad «${member.key}».` });
        else if (isObject(schema.additionalProperties)) visit(member.value, deref(root, schema.additionalProperties), depth + 1);
      }
    } else if (node.kind === 'array' && isObject(schema.items)) {
      for (const item of node.items) visit(item, deref(root, schema.items), depth + 1);
    }
  };
  visit(ast, deref(root, root), 0);
  return out;
}

/** Errores de sintaxis y, si hay schema, avisos frente a él. Texto vacío = sin problemas (el campo está vacío). */
export function lintJson(text: string, schema?: SchemaNode | null): CodeRangeDiagnostic[] {
  if (text.trim() === '') return [];
  try {
    const ast = parseJsonAst(text);
    return schema ? checkJsonAgainstSchema(ast, schema) : [];
  } catch (e) {
    if (!(e instanceof JsonSyntaxError)) throw e;
    const to = Math.min(text.length, e.offset + 1);
    return [{ from: Math.min(e.offset, Math.max(0, text.length - 1)), to: Math.max(to, Math.min(e.offset, text.length)), severity: 'error', message: e.message }];
  }
}

// ── Metaschema: escribir un JSON Schema ────────────────────────────────────────────────────────────────────────────────────────

const TYPES = ['object', 'array', 'string', 'number', 'integer', 'boolean', 'null'];

/** Subconjunto de JSON Schema (draft-07) para proponer claves y valores al escribir un schema del paquete. */
export const JSON_SCHEMA_META: SchemaNode = {
  type: 'object',
  properties: {
    $schema: { type: 'string', description: 'Versión de JSON Schema.', enum: ['http://json-schema.org/draft-07/schema#'] },
    title: { type: 'string', description: 'Título corto.' },
    description: { type: 'string', description: 'Qué representa el valor (el LLM lo lee cuando el schema es de salida).' },
    type: { description: 'Tipo del valor.', enum: TYPES },
    properties: { type: 'object', description: 'Propiedades de un objeto: nombre → schema.', additionalProperties: { $ref: '#' } },
    required: { type: 'array', description: 'Propiedades obligatorias.', items: { type: 'string' } },
    additionalProperties: { description: 'false = no se admiten propiedades no declaradas; o el schema de las demás.', type: ['boolean', 'object'] },
    items: { $ref: '#', description: 'Schema de cada elemento de un array.' },
    enum: { type: 'array', description: 'Lista cerrada de valores admitidos.' },
    const: { description: 'Único valor admitido.' },
    default: { description: 'Valor por defecto.' },
    minimum: { type: 'number' },
    maximum: { type: 'number' },
    minLength: { type: 'integer' },
    maxLength: { type: 'integer' },
    minItems: { type: 'integer' },
    maxItems: { type: 'integer' },
    pattern: { type: 'string', description: 'Expresión regular que debe cumplir una cadena.' },
    format: { type: 'string', enum: ['date-time', 'date', 'time', 'email', 'uri', 'uuid'] },
    $ref: { type: 'string', description: 'Referencia a otra definición (#/definitions/Nombre).' },
    definitions: { type: 'object', description: 'Definiciones reutilizables: nombre → schema.', additionalProperties: { $ref: '#' } },
    anyOf: { type: 'array', items: { $ref: '#' } },
    oneOf: { type: 'array', items: { $ref: '#' } },
    allOf: { type: 'array', items: { $ref: '#' } },
  },
};
