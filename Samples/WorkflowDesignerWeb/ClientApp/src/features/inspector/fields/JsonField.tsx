import { useState } from 'react';
import type { JsonValue } from '../../../api/types';
import { CodeEditor, type SchemaNode } from '../../../shared/code';
import { InlineError, describedBy } from './InlineError';
import type { FieldInputProps } from './types';

const serialize = (value: JsonValue | undefined) => (value === undefined ? '' : JSON.stringify(value, null, 2));

/** Texto → valor JSON o mensaje de error. Vacío = propiedad ausente. */
export function parseJsonText(text: string): { ok: true; value: JsonValue | undefined } | { ok: false; message: string } {
  if (text.trim() === '') return { ok: true, value: undefined };
  try {
    return { ok: true, value: JSON.parse(text) as JsonValue };
  } catch (e) {
    return { ok: false, message: `JSON no válido: ${e instanceof Error ? e.message : String(e)}` };
  }
}

/**
 * Objeto o valor desconocido como JSON, en el editor de código (marca el error en su sitio y, con el esquema de la propiedad, propone
 * claves y valores). Solo un texto que parsea llega al documento; si no, se muestra el motivo.
 */
export function JsonField({ descriptor, value, onChange, control }: FieldInputProps) {
  const external = serialize(value);
  const [draft, setDraft] = useState({ text: external, from: external });
  const text = draft.from === external ? draft.text : external;
  const parsed = parseJsonText(text);
  const error = parsed.ok ? null : parsed.message;
  const errorId = `${control.id}-local`;

  const change = (next: string) => {
    const result = parseJsonText(next);
    if (result.ok) {
      setDraft({ text: next, from: serialize(result.value) });
      onChange(result.value);
    } else {
      setDraft({ text: next, from: external });
    }
  };

  return (
    <>
      <CodeEditor
        {...control}
        language="json"
        rows={5}
        value={text}
        jsonSchema={(descriptor.schema as SchemaNode | undefined) ?? null}
        aria-invalid={error ? true : control['aria-invalid']}
        aria-describedby={describedBy(control['aria-describedby'], errorId, error !== null)}
        onChange={change}
      />
      <InlineError id={errorId} message={error} />
    </>
  );
}
