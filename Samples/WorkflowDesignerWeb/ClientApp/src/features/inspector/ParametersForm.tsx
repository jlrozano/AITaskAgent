// Formulario de los parámetros de una plantilla (§7.1, RF-22): los mismos campos que el inspector, generados desde el JSON Schema
// `parameters` de la plantilla con `schemaToFields`. Los `x-editor: profile|prompt` ofrecen los perfiles y prompts del paquete abierto.
import { useMemo } from 'react';
import type { JsonSchema, JsonValue } from '../../api/types';
import { useEnvironment, useTools } from '../../state';
import { useToolsTrust } from './toolsTrust';
import { PropertyRow } from './PropertyRow';
import { schemaToFields } from './schemaToFields';

export interface ParametersFormProps {
  /** `parameters` de la plantilla (undefined o sin propiedades = nada que rellenar). */
  parameters: JsonSchema | undefined;
  /** Valores puestos; un parámetro sin valor no aparece (rige su `default`). */
  values: Record<string, JsonValue>;
  /** `undefined` quita el valor. */
  onChange: (name: string, value: JsonValue | undefined) => void;
}

export function ParametersForm({ parameters, values, onChange }: ParametersFormProps) {
  const { profiles, prompts } = useEnvironment();
  const { tools } = useTools();
  const toolsTrust = useToolsTrust();
  const context = useMemo(() => ({ profiles, prompts, tools, ...(toolsTrust ? { toolsTrust } : {}) }), [profiles, prompts, tools, toolsTrust]);
  const fields = useMemo(() => schemaToFields(parameters), [parameters]);
  if (fields.length === 0) return <p className="muted">Esta plantilla no tiene parámetros.</p>;
  return (
    <div className="inspector-form" aria-label="Parámetros de la plantilla" role="group">
      {fields.map((d) => (
        <PropertyRow key={d.name} descriptor={d} value={values[d.name]} onChange={(value) => onChange(d.name, value)} context={context} />
      ))}
    </div>
  );
}
