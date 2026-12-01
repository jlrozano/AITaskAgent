import type { FieldInputProps } from './types';

/** Desplegable con los valores del `enum`; la opción vacía deja la propiedad ausente. */
export function EnumField({ descriptor, value, onChange, control }: FieldInputProps) {
  const options = descriptor.options ?? [];
  const index = value === undefined ? -1 : options.findIndex((o) => JSON.stringify(o) === JSON.stringify(value));
  const invalid = value !== undefined && index === -1;
  return (
    <select {...control} value={invalid ? -2 : index} onChange={(e) => onChange(options[Number(e.target.value)])}>
      <option value={-1}>
        {descriptor.defaultValue !== undefined ? `(por defecto: ${String(descriptor.defaultValue)})` : '(sin valor)'}
      </option>
      {options.map((o, i) => (
        <option key={i} value={i}>
          {String(o)}
        </option>
      ))}
      {invalid && (
        <option value={-2} disabled>
          {`${String(value)} (no válido)`}
        </option>
      )}
    </select>
  );
}
