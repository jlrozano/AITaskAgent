// Un tipo de step: botón arrastrable (al lienzo) que también añade con clic o Intro, y su descripción.
import { useId } from 'react';
import type { StepTypeDto } from '../../api/types';
import { setDraggedStepTag } from '../../shared/dnd';

export interface PaletteItemProps {
  step: StepTypeDto;
  onAdd: (tag: string) => void;
}

export function PaletteItem({ step, onAdd }: PaletteItemProps) {
  const descriptionId = useId();
  return (
    <li className={`palette-item palette-cat--${step.category}`}>
      <button
        type="button"
        className="palette-item__button"
        draggable
        aria-describedby={descriptionId}
        onDragStart={(event) => setDraggedStepTag(event.dataTransfer, step.tag)}
        onClick={() => onAdd(step.tag)}
      >
        {step.category === 'system' && (
          <span className="palette-item__icon" aria-hidden="true">
            ⚙{' '}
          </span>
        )}
        {step.tag}
        {step.plugin && (
          <span className="palette-item__nuget palette-item__plugin" title={step.plugin.id}>
            Plugin
          </span>
        )}
      </button>
      <p id={descriptionId} className="palette-item__description">
        {step.description}
      </p>
    </li>
  );
}
