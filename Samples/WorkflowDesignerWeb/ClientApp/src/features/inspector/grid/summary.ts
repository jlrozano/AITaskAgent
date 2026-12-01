// Qué campos se editan en la celda y cuáles en un diálogo (como el `EditStyle` del Object Inspector de Delphi: `esSimple` frente a
// `esEllipsis`), y el resumen de solo lectura que enseña la celda de un campo de diálogo. Parte pura, sin React.
import type { JsonValue } from '../../../api/types';
import type { FieldContext } from '../fields';
import type { FieldDescriptor, FieldKind } from '../schemaToFields';

/** Tipos que se editan en un diálogo: los voluminosos (varias líneas, listas, mapas, JSON, código, tools). El resto, en la celda. */
const DIALOG_KINDS: ReadonlySet<FieldKind> = new Set<FieldKind>(['text', 'code', 'prompt', 'stringList', 'intList', 'stringMap', 'tools', 'scriptNames', 'json']);

export function usesDialog(descriptor: Pick<FieldDescriptor, 'kind'>): boolean {
  return DIALOG_KINDS.has(descriptor.kind);
}

/** Texto de una celda de diálogo. `placeholder`: no es un valor sino un marcador (vacío o el valor por defecto) y se pinta tenue. */
export interface Summary {
  text: string;
  placeholder: boolean;
  /** Texto completo para el tooltip, si el resumen recorta. */
  title?: string;
}

const LINE_LIMIT = 60;

function firstLine(text: string): { text: string; cut: boolean } {
  const lines = text
    .split(/\r?\n/)
    .map((l) => l.trim())
    .filter((l) => l !== '');
  const first = lines[0] ?? '';
  if (first.length > LINE_LIMIT) return { text: `${first.slice(0, LINE_LIMIT).trimEnd()}…`, cut: true };
  return { text: lines.length > 1 ? `${first} …` : first, cut: lines.length > 1 };
}

const plural = (n: number, one: string, many: string) => `${n} ${n === 1 ? one : many}`;

function isEmpty(value: JsonValue | undefined): boolean {
  if (value === undefined || value === null || value === '') return true;
  if (Array.isArray(value)) return value.length === 0;
  return typeof value === 'object' && Object.keys(value).length === 0;
}

function describeValue(descriptor: FieldDescriptor, value: JsonValue, context: Pick<FieldContext, 'prompts'>): Summary {
  switch (descriptor.kind) {
    case 'tools': {
      const names = Array.isArray(value) ? value.map(String) : [];
      return { text: plural(names.length, 'tool', 'tools'), placeholder: false, title: names.join(', ') };
    }
    case 'stringList':
    case 'intList':
    case 'scriptNames': {
      const items = Array.isArray(value) ? value.map(String) : [String(value)];
      const shown = items.slice(0, 2).join(', ');
      return { text: `[${shown}${items.length > 2 ? `, +${items.length - 2}` : ''}]`, placeholder: false, title: items.join(', ') };
    }
    case 'stringMap':
    case 'json': {
      if (Array.isArray(value)) return { text: `[…] ${plural(value.length, 'elemento', 'elementos')}`, placeholder: false, title: JSON.stringify(value) };
      if (value !== null && typeof value === 'object') {
        const keys = Object.keys(value);
        return { text: `{…} ${plural(keys.length, 'clave', 'claves')}`, placeholder: false, title: keys.join(', ') };
      }
      const raw = JSON.stringify(value);
      return { text: raw.length > LINE_LIMIT ? `${raw.slice(0, LINE_LIMIT)}…` : raw, placeholder: false };
    }
    default: {
      const text = typeof value === 'string' ? value : JSON.stringify(value);
      if (descriptor.kind === 'prompt' && typeof value === 'string' && context.prompts.includes(value)) {
        return { text: `«${value}» (plantilla)`, placeholder: false };
      }
      const line = firstLine(text);
      return { text: line.text, placeholder: false, ...(line.cut ? { title: text } : {}) };
    }
  }
}

/** Resumen de la celda: el valor resumido o, si no hay, el defecto del esquema (tenue) o «(vacío)». */
export function summarize(descriptor: FieldDescriptor, value: JsonValue | undefined, context: Pick<FieldContext, 'prompts' | 'toolsTrust'>): Summary {
  if (descriptor.kind === 'tools' && isEmpty(value) && context.toolsTrust) {
    return { text: '(confía en el paquete para ver las tools)', placeholder: true, title: context.toolsTrust.message ?? undefined };
  }
  if (!isEmpty(value)) return describeValue(descriptor, value as JsonValue, context);
  if (!isEmpty(descriptor.defaultValue)) {
    const fallback = describeValue(descriptor, descriptor.defaultValue as JsonValue, context);
    return { ...fallback, text: `${fallback.text} (por defecto)`, placeholder: true };
  }
  return { text: '(vacío)', placeholder: true };
}
