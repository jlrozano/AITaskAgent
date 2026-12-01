import { Button } from '../../../shared/ui';
import type { OptionRow } from '../model/types';

export interface KeyValueEditorProps {
  /** Nombre del conjunto («Opciones de inferencia»): da nombre accesible al grupo y a los botones. */
  label: string;
  rows: OptionRow[];
  onChange: (rows: OptionRow[]) => void;
  /** Mensaje de error de la fila `index`. */
  errorOf?: (index: number) => string | null;
}

/** Pares clave/valor libres. El valor es texto: si es JSON válido se guarda como JSON (`2048`, `true`, `{...}`). */
export function KeyValueEditor({ label, rows, onChange, errorOf }: KeyValueEditorProps) {
  const set = (index: number, patch: Partial<OptionRow>) => onChange(rows.map((row, i) => (i === index ? { ...row, ...patch } : row)));
  return (
    <fieldset className="env-kv">
      <legend>{label}</legend>
      {rows.map((row, i) => {
        const error = errorOf?.(i) ?? null;
        const errorId = `${label}-${i}-error`.replace(/\s+/g, '-');
        return (
          <div className="env-kv__row" key={i}>
            <input
              aria-label={`${label}: nombre ${i + 1}`}
              aria-invalid={error ? true : undefined}
              aria-describedby={error ? errorId : undefined}
              value={row.key}
              onChange={(e) => set(i, { key: e.target.value })}
            />
            <input aria-label={`${label}: valor ${i + 1}`} value={row.value} onChange={(e) => set(i, { value: e.target.value })} />
            <Button size="sm" variant="ghost" aria-label={`Quitar ${label} ${i + 1}`} onClick={() => onChange(rows.filter((_, j) => j !== i))}>
              Quitar
            </Button>
            {error && (
              <p id={errorId} className="ui-field__error env-kv__error" role="alert">
                {error}
              </p>
            )}
          </div>
        );
      })}
      <Button size="sm" onClick={() => onChange([...rows, { key: '', value: '' }])}>
        Añadir a «{label}»
      </Button>
    </fieldset>
  );
}
