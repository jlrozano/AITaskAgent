import { Button } from '../../../shared/ui';
import { newUid } from '../model/environmentMapping';
import type { SecretRow } from '../model/types';
import { SecretValueField } from './SecretValueField';

export interface SecretMapEditorProps {
  /** Nombre del conjunto («Variables de entorno», «Cabeceras»). */
  label: string;
  hint?: string;
  rows: SecretRow[];
  onChange: (rows: SecretRow[]) => void;
  /** Mensaje de error de la fila `index`. */
  errorOf?: (index: number) => string | null;
}

/** Pares nombre/valor cuyo valor es un secreto: se guardan cifrados salvo que sean una referencia `${VARIABLE}`. */
export function SecretMapEditor({ label, hint, rows, onChange, errorOf }: SecretMapEditorProps) {
  const set = (index: number, patch: Partial<SecretRow>) => onChange(rows.map((row, i) => (i === index ? { ...row, ...patch } : row)));
  return (
    <fieldset className="env-kv">
      <legend>{label}</legend>
      {hint && <p className="ui-field__hint">{hint}</p>}
      {rows.map((row, i) => {
        const error = errorOf?.(i) ?? null;
        return (
          <div className="env-kv__row" key={row.uid}>
            <input
              aria-label={`${label}: nombre ${i + 1}`}
              aria-invalid={error ? true : undefined}
              value={row.key}
              onChange={(e) => set(i, { key: e.target.value })}
            />
            <SecretValueField
              label={`${label}: valor ${i + 1}`}
              value={row.value}
              masked={row.masked}
              invalid={error !== null}
              onChange={(patch) => set(i, patch)}
            />
            <Button size="sm" variant="ghost" aria-label={`Quitar ${label} ${i + 1}`} onClick={() => onChange(rows.filter((_, j) => j !== i))}>
              Quitar
            </Button>
            {error && (
              <p className="ui-field__error env-kv__error" role="alert">
                {error}
              </p>
            )}
          </div>
        );
      })}
      <Button size="sm" onClick={() => onChange([...rows, { uid: newUid('secret'), key: '', value: '', masked: false }])}>
        Añadir a «{label}»
      </Button>
    </fieldset>
  );
}
