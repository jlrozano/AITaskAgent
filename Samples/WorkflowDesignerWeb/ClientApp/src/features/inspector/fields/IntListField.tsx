import { useState } from 'react';
import { Button } from '../../../shared/ui';
import { InlineError } from './InlineError';
import type { FieldInputProps } from './types';

/** Mensaje si `text` no es un entero; null si vale. */
export function intError(text: string): string | null {
  if (text.trim() === '') return 'Escribe un entero.';
  return Number.isInteger(Number(text)) ? null : 'Debe ser un entero.';
}

/**
 * Lista de enteros (p. ej. `okExitCodes`): un campo por elemento, con alta y baja. Los textos en edición se conservan aparte;
 * solo una lista completa y válida llega al documento (vacía = propiedad ausente, rige el valor por defecto del step).
 */
export function IntListField({ descriptor, value, onChange, control }: FieldInputProps) {
  const external = Array.isArray(value) ? value.map((v) => String(v)) : [];
  const key = external.join(',');
  const [draft, setDraft] = useState<{ texts: string[]; from: string }>({ texts: external, from: key });
  // Si el documento cambia por fuera (deshacer, «quitar»), los textos se rehacen desde él.
  const texts = draft.from === key ? draft.texts : external;

  const change = (next: string[]) => {
    if (next.every((t) => intError(t) === null)) {
      const numbers = next.map(Number);
      setDraft({ texts: next, from: numbers.join(',') });
      onChange(numbers.length > 0 ? numbers : undefined);
    } else {
      setDraft({ texts: next, from: key });
    }
  };

  return (
    <div className="inspector-list" role="group" aria-label={descriptor.name} aria-describedby={control['aria-describedby']}>
      {texts.map((text, i) => {
        const error = intError(text);
        const errorId = `${control.id}-${i}-local`;
        return (
          <div key={i}>
            <div className="inspector-list__row">
              <input
                {...(i === 0 ? { id: control.id } : {})}
                type="text"
                inputMode="numeric"
                aria-label={`${descriptor.name} ${i + 1}`}
                aria-invalid={error ? true : undefined}
                aria-describedby={error ? errorId : undefined}
                value={text}
                onChange={(e) => change(texts.map((x, j) => (j === i ? e.target.value : x)))}
              />
              <Button size="sm" variant="ghost" aria-label={`Quitar ${descriptor.name} ${i + 1}`} onClick={() => change(texts.filter((_, j) => j !== i))}>
                ×
              </Button>
            </div>
            <InlineError id={errorId} message={error} />
          </div>
        );
      })}
      <Button size="sm" onClick={() => change([...texts, ''])}>
        Añadir elemento
      </Button>
    </div>
  );
}
