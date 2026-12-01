// Campos estructurales del step: inputSchema/outputSchema (schemas del workspace). `dependsOn` ya no se edita: el orden
// es el de la lista; si un YAML heredado lo trae, se muestra como nota de solo lectura.
import { Field } from '../../shared/ui';

export function LegacyDependsOnNote({ dependsOn }: { dependsOn: readonly string[] }) {
  return (
    <p className="inspector-warning" role="note" aria-label="dependsOn heredado">
      Depende de: {dependsOn.join(', ')} — heredado, ver aviso del lienzo.
    </p>
  );
}

export interface SchemaSelectProps {
  name: 'inputSchema' | 'outputSchema';
  value: string | undefined;
  schemas: string[];
  onChange: (value: string | null) => void;
}

export function SchemaSelect({ name, value, schemas, onChange }: SchemaSelectProps) {
  const missing = value !== undefined && !schemas.includes(value);
  return (
    <Field label={name} hint="Schema JSON del workspace.">
      {(control) => (
        <select {...control} value={value ?? ''} onChange={(e) => onChange(e.target.value === '' ? null : e.target.value)}>
          <option value="">(ninguno)</option>
          {missing && <option value={value}>{`${value} (no existe en el workspace)`}</option>}
          {schemas.map((s) => (
            <option key={s} value={s}>
              {s}
            </option>
          ))}
        </select>
      )}
    </Field>
  );
}
