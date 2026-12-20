import type { FieldInputProps } from './types';

/** Selector de perfiles del entorno; sin valor rige el DefaultProfile. Conserva un perfil que ya no exista, marcado. */
export function ProfileField({ value, onChange, control, context }: FieldInputProps) {
  const current = typeof value === 'string' ? value : '';
  const missing = current !== '' && !context.profiles.includes(current);
  return (
    <select {...control} value={current} onChange={(e) => onChange(e.target.value === '' ? undefined : e.target.value)}>
      <option value="">(perfil por defecto)</option>
      {missing && <option value={current}>{`${current} (no existe en el entorno)`}</option>}
      {context.profiles.map((r) => (
        <option key={r} value={r}>
          {r}
        </option>
      ))}
    </select>
  );
}
