import { useState } from 'react';
import { InlineError, describedBy } from './InlineError';
import type { FieldInputProps } from './types';

/** Mensaje si `text` no es un número válido para el descriptor; null si vale. */
export function numberError(text: string, { integer, min, max }: { integer?: boolean; min?: number; max?: number }): string | null {
  if (text.trim() === '') return null;
  const n = Number(text);
  if (!Number.isFinite(n)) return 'Debe ser un número.';
  if (integer && !Number.isInteger(n)) return 'Debe ser un entero.';
  if (min !== undefined && n < min) return `Mínimo ${min}.`;
  if (max !== undefined && n > max) return `Máximo ${max}.`;
  return null;
}

/** Número entero o decimal. El texto en edición se conserva aparte; solo un valor válido llega al documento. */
export function NumberField({ descriptor, value, onChange, control }: FieldInputProps) {
  const external = typeof value === 'number' ? String(value) : '';
  const [draft, setDraft] = useState<{ text: string; from: string }>({ text: external, from: external });
  // Si el documento cambia por fuera (deshacer, «quitar»), el texto se rehace desde él.
  const text = draft.from === external ? draft.text : external;
  const error = numberError(text, descriptor);
  const errorId = `${control.id}-local`;

  const change = (next: string) => {
    if (numberError(next, descriptor) === null) {
      const committed = next.trim() === '' ? undefined : Number(next);
      setDraft({ text: next, from: committed === undefined ? '' : String(committed) });
      onChange(committed);
    } else {
      setDraft({ text: next, from: external });
    }
  };

  return (
    <>
      <input
        {...control}
        type="text"
        inputMode={descriptor.integer ? 'numeric' : 'decimal'}
        value={text}
        placeholder={descriptor.defaultValue !== undefined ? String(descriptor.defaultValue) : undefined}
        aria-invalid={error ? true : control['aria-invalid']}
        aria-describedby={describedBy(control['aria-describedby'], errorId, error !== null)}
        onChange={(e) => change(e.target.value)}
      />
      <InlineError id={errorId} message={error} />
    </>
  );
}
