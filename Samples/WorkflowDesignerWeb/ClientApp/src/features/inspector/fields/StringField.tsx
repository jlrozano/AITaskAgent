import type { FieldInputProps } from './types';

/** Texto de una línea o, con `multiline`, de varias. Vacío = propiedad ausente salvo que sea obligatoria. */
export function StringField({ descriptor, value, onChange, control, multiline = false }: FieldInputProps & { multiline?: boolean }) {
  const text = typeof value === 'string' ? value : value === undefined || value === null ? '' : String(value);
  const commit = (next: string) => onChange(next === '' && !descriptor.required ? undefined : next);
  if (multiline) {
    return <textarea {...control} rows={4} value={text} onChange={(e) => commit(e.target.value)} />;
  }
  return <input {...control} type="text" value={text} onChange={(e) => commit(e.target.value)} />;
}
