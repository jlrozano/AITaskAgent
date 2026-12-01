import type { FieldInputProps } from './types';

/** Selector de roles del entorno; sin valor rige el DefaultRole. Conserva un rol que ya no exista, marcado. */
export function RoleField({ value, onChange, control, context }: FieldInputProps) {
  const current = typeof value === 'string' ? value : '';
  const missing = current !== '' && !context.roles.includes(current);
  return (
    <select {...control} value={current} onChange={(e) => onChange(e.target.value === '' ? undefined : e.target.value)}>
      <option value="">(rol por defecto)</option>
      {missing && <option value={current}>{`${current} (no existe en el entorno)`}</option>}
      {context.roles.map((r) => (
        <option key={r} value={r}>
          {r}
        </option>
      ))}
    </select>
  );
}
