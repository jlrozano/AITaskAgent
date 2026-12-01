import type { FieldInputProps } from './types';

/** Casilla. Sin valor en el documento muestra el valor por defecto del step. */
export function BooleanField({ descriptor, value, onChange, control }: FieldInputProps) {
  const checked = typeof value === 'boolean' ? value : descriptor.defaultValue === true;
  return <input {...control} type="checkbox" checked={checked} onChange={(e) => onChange(e.target.checked)} />;
}
