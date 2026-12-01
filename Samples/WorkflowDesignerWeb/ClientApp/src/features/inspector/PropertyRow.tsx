// Una propiedad del step: etiqueta, ayuda, control según el tipo de campo y botón «Quitar».
import type { JsonValue } from '../../api/types';
import { Button, Field } from '../../shared/ui';
import { FIELD_COMPONENTS, type FieldContext } from './fields';
import type { FieldDescriptor } from './schemaToFields';

export interface PropertyRowProps {
  descriptor: FieldDescriptor;
  value: JsonValue | undefined;
  onChange: (value: JsonValue | undefined) => void;
  context: FieldContext;
}

function hintFor(d: FieldDescriptor): string | undefined {
  const parts: string[] = [];
  if (d.description) parts.push(d.description);
  if (!d.known) parts.push('Propiedad que el esquema del step no declara; se conserva tal cual.');
  if (d.defaultValue !== undefined) parts.push(`Por defecto: ${JSON.stringify(d.defaultValue)}.`);
  return parts.length > 0 ? parts.join(' ') : undefined;
}

/** Aviso de una propiedad literal: siempre visible, y más fuerte cuando el valor lleva una plantilla (no se sustituiría). */
function LiteralNote({ value }: { value: JsonValue | undefined }) {
  const templated = typeof value === 'string' && value.includes('{{');
  return (
    <p className={templated ? 'inspector-literal inspector-literal--bad' : 'inspector-literal'} role={templated ? 'alert' : 'note'}>
      {templated
        ? 'Este valor lleva {{ }} y no se sustituirá: aquí no se admiten plantillas, y el step lo rechazará al ejecutar.'
        : 'Valor literal: no admite plantillas ({{ }}); se usa tal cual.'}
    </p>
  );
}

export function PropertyRow({ descriptor, value, onChange, context }: PropertyRowProps) {
  const Control = FIELD_COMPONENTS[descriptor.kind];
  const present = value !== undefined;
  return (
    <div className="inspector-row" data-property={descriptor.name}>
      <Field label={descriptor.name} hint={hintFor(descriptor)} required={descriptor.required} className="inspector-row__field">
        {(control) => <Control descriptor={descriptor} value={value} onChange={onChange} control={control} context={context} />}
      </Field>
      {descriptor.literal && <LiteralNote value={value} />}
      {present && (
        <Button
          size="sm"
          variant="ghost"
          className="inspector-row__remove"
          aria-label={`Quitar ${descriptor.name}`}
          title={descriptor.known ? 'Quitar: vuelve al valor por defecto del step' : 'Quitar la propiedad del documento'}
          onClick={() => onChange(undefined)}
        >
          Quitar
        </Button>
      )}
    </div>
  );
}
