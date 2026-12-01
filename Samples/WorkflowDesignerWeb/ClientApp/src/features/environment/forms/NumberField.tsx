import type { ReactNode } from 'react';
import { Field } from '../../../shared/ui';

export interface NumberFieldProps {
  label: ReactNode;
  value: number | undefined;
  onChange: (value: number | undefined) => void;
  error?: string | null;
  hint?: ReactNode;
  min?: number;
  step?: number | 'any';
  /** Lo que vale cuando está vacío (p. ej. el valor por defecto). */
  placeholder?: string;
  required?: boolean;
}

/** Campo numérico opcional: vacío = «sin valor» (`undefined`). */
export function NumberField({ label, value, onChange, error, hint, min, step = 'any', placeholder, required }: NumberFieldProps) {
  return (
    <Field label={label} error={error} hint={hint} required={required}>
      {(control) => (
        <input
          {...control}
          type="number"
          min={min}
          step={step}
          placeholder={placeholder}
          value={value ?? ''}
          onChange={(e) => onChange(e.target.value === '' ? undefined : Number(e.target.value))}
        />
      )}
    </Field>
  );
}

export interface TriStateFieldProps {
  label: ReactNode;
  value: boolean | undefined;
  onChange: (value: boolean | undefined) => void;
  hint?: ReactNode;
  /** Texto de «sin valor»; por defecto «Heredar». */
  unsetLabel?: string;
}

/** Booleano opcional: heredar / sí / no. */
export function TriStateField({ label, value, onChange, hint, unsetLabel = 'Heredar' }: TriStateFieldProps) {
  const text = value === undefined ? '' : value ? 'true' : 'false';
  return (
    <Field label={label} hint={hint}>
      {(control) => (
        <select {...control} value={text} onChange={(e) => onChange(e.target.value === '' ? undefined : e.target.value === 'true')}>
          <option value="">{unsetLabel}</option>
          <option value="true">Sí</option>
          <option value="false">No</option>
        </select>
      )}
    </Field>
  );
}
