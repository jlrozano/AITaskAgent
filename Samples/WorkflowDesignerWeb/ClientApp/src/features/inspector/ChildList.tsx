// Hijos de un hueco de contenedor (o del primer nivel): id y tag, con subir/bajar, «Mover a…» (otro contenedor o la raíz), quitar y
// selección. Es, junto con el menú contextual del lienzo, la forma de cambiar el orden o el contenedor de un step: arrastrar la caja solo cambia su posición.
import type { StepNodeDto } from '../../api/types';
import { IMPLICIT_GROUP_TAG, moveDestinations } from '../../domain';
import { Button } from '../../shared/ui';
import { useCatalog, useWorkflow } from '../../state';

export interface ChildListProps {
  label: string;
  steps: StepNodeDto[];
  onSelect: (id: string) => void;
  /** Mueve el hijo a la posición `index` de su misma lista. */
  onMove: (id: string, index: number) => void;
  onRemove: (id: string) => void;
}

export function ChildList({ label, steps, onSelect, onMove, onRemove }: ChildListProps) {
  const { document, inspectorActions: actions } = useWorkflow();
  const { containerSpecs } = useCatalog();
  if (steps.length === 0) return <p className="ui-field__hint">Sin steps.</p>;
  return (
    <ol className="inspector-children" aria-label={label}>
      {steps.map((child, i) => (
        <li key={child.id} className="inspector-children__item">
          <button type="button" className="inspector-children__name" onClick={() => onSelect(child.id)}>
            <span>{child.id}</span> <span className="muted">{child.type ?? IMPLICIT_GROUP_TAG}</span>
          </button>
          <Button size="sm" variant="ghost" aria-label={`Subir ${child.id}`} disabled={i === 0} onClick={() => onMove(child.id, i - 1)}>
            ↑
          </Button>
          <Button
            size="sm"
            variant="ghost"
            aria-label={`Bajar ${child.id}`}
            disabled={i === steps.length - 1}
            onClick={() => onMove(child.id, i + 1)}
          >
            ↓
          </Button>
          <select
            className="inspector-children__move"
            aria-label={`Mover ${child.id} a…`}
            title="Mover a otro contenedor o a la raíz (al final de su lista)"
            value=""
            onChange={(e) => {
              const destinations = moveDestinations(document, child.id, containerSpecs);
              const picked = destinations[Number(e.target.value)];
              if (picked) actions.moveStep(child.id, picked.slot);
            }}
          >
            <option value="" disabled>
              Mover a…
            </option>
            {moveDestinations(document, child.id, containerSpecs).map((d, k) => (
              <option key={d.label} value={k}>
                {d.label}
              </option>
            ))}
          </select>
          <Button size="sm" variant="ghost" aria-label={`Quitar ${child.id}`} onClick={() => onRemove(child.id)}>
            ×
          </Button>
        </li>
      ))}
    </ol>
  );
}
