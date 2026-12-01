import { useState } from 'react';
import type { JsonValue } from '../../../api/types';
import { Button } from '../../../shared/ui';
import { InlineError } from './InlineError';
import type { FieldInputProps } from './types';

type Row = [name: string, text: string];

const toRows = (value: JsonValue | undefined): Row[] =>
  value !== null && typeof value === 'object' && !Array.isArray(value)
    ? Object.entries(value).map(([name, text]): Row => [name, typeof text === 'string' ? text : JSON.stringify(text)])
    : [];

/** Mensaje de cada fila (null si vale): sin nombre o con un nombre que otra fila ya usa. */
export function mapRowErrors(rows: readonly Row[]): (string | null)[] {
  return rows.map(([name], i) => {
    if (name.trim() === '') return 'Falta el nombre.';
    return rows.findIndex(([other]) => other === name) !== i ? 'Nombre repetido.' : null;
  });
}

/**
 * Mapa texto → texto (p. ej. `env`): una fila nombre/valor por entrada, con alta y baja. Las filas en edición se conservan
 * aparte; solo un mapa sin errores llega al documento (vacío = propiedad ausente). Reutilizable para cualquier propiedad
 * `object` con `additionalProperties` de tipo string.
 */
export function StringMapField({ descriptor, value, onChange, control }: FieldInputProps) {
  const external = toRows(value);
  const key = JSON.stringify(external);
  const [draft, setDraft] = useState<{ rows: Row[]; from: string }>({ rows: external, from: key });
  // Si el documento cambia por fuera (deshacer, «quitar»), las filas se rehacen desde él.
  const rows = draft.from === key ? draft.rows : external;
  const errors = mapRowErrors(rows);

  const change = (next: Row[]) => {
    if (mapRowErrors(next).every((e) => e === null)) {
      setDraft({ rows: next, from: JSON.stringify(next) });
      onChange(next.length > 0 ? Object.fromEntries(next) : undefined);
    } else {
      setDraft({ rows: next, from: key });
    }
  };

  return (
    <div className="inspector-list" role="group" aria-label={descriptor.name} aria-describedby={control['aria-describedby']}>
      {rows.map(([name, text], i) => {
        const errorId = `${control.id}-${i}-local`;
        return (
          <div key={i}>
            <div className="inspector-list__row">
              <input
                {...(i === 0 ? { id: control.id } : {})}
                type="text"
                className="inspector-mono"
                aria-label={`${descriptor.name} nombre ${i + 1}`}
                aria-invalid={errors[i] ? true : undefined}
                aria-describedby={errors[i] ? errorId : undefined}
                placeholder="NOMBRE"
                value={name}
                onChange={(e) => change(rows.map((r, j): Row => (j === i ? [e.target.value, r[1]] : r)))}
              />
              <input
                type="text"
                aria-label={`${descriptor.name} valor ${i + 1}`}
                placeholder="valor"
                value={text}
                onChange={(e) => change(rows.map((r, j): Row => (j === i ? [r[0], e.target.value] : r)))}
              />
              <Button size="sm" variant="ghost" aria-label={`Quitar ${descriptor.name} ${i + 1}`} onClick={() => change(rows.filter((_, j) => j !== i))}>
                ×
              </Button>
            </div>
            <InlineError id={errorId} message={errors[i]} />
          </div>
        );
      })}
      <Button size="sm" onClick={() => change([...rows, ['', '']])}>
        Añadir entrada
      </Button>
    </div>
  );
}
