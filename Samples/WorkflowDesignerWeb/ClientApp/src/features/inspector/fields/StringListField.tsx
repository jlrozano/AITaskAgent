import { Button } from '../../../shared/ui';
import type { FieldInputProps } from './types';

/** Lista de textos: un campo por elemento, con alta y baja. */
export function StringListField({ descriptor, value, onChange, control }: FieldInputProps) {
  const items = Array.isArray(value) ? value.map((v) => (typeof v === 'string' ? v : String(v))) : [];
  return (
    <div className="inspector-list" role="group" aria-label={descriptor.name} aria-describedby={control['aria-describedby']}>
      {items.map((item, i) => (
        <div key={i} className="inspector-list__row">
          <input
            {...(i === 0 ? { id: control.id } : {})}
            type="text"
            aria-label={`${descriptor.name} ${i + 1}`}
            value={item}
            onChange={(e) => onChange(items.map((x, j) => (j === i ? e.target.value : x)))}
          />
          <Button
            size="sm"
            variant="ghost"
            aria-label={`Quitar ${descriptor.name} ${i + 1}`}
            onClick={() => onChange(items.filter((_, j) => j !== i))}
          >
            ×
          </Button>
        </div>
      ))}
      <Button size="sm" onClick={() => onChange([...items, ''])}>
        Añadir elemento
      </Button>
    </div>
  );
}
