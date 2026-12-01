// Barra del lienzo: «Ordenar» y dirección del layout (recalculan todas las posiciones), ajustar la vista y minimapa.
import { Panel, useReactFlow } from '@xyflow/react';
import { Button } from '../../shared/ui';
import { useTemplateUi, useWorkflow } from '../../state';
import { layoutDirection, type LayoutDirection } from '../../domain';
import { templateSelection } from './CanvasContextMenu';
import { FIT_OPTIONS } from './canvasModel';

export interface CanvasToolbarProps {
  minimap: boolean;
  onToggleMinimap: () => void;
}

export function CanvasToolbar({ minimap, onToggleMinimap }: CanvasToolbarProps) {
  const { actions, selection, rangeSelection, layout } = useWorkflow();
  const direction = layoutDirection(layout);
  const { requestSave } = useTemplateUi();
  const { fitView } = useReactFlow();
  const fit = () => void fitView({ ...FIT_OPTIONS, duration: 200 });
  // El nuevo layout llega en el siguiente render; se encuadra después.
  const refit = () => requestAnimationFrame(fit);
  const arrange = (next: LayoutDirection) => {
    actions.setDirection(next);
    refit();
  };

  return (
    <Panel position="top-left" className="canvas-toolbar" role="toolbar" aria-label="Herramientas del lienzo">
      <Button
        size="sm"
        title="Recalcula la posición de todas las cajas (no cambia el orden de ejecución)"
        onClick={() => {
          actions.arrange();
          refit();
        }}
      >
        Ordenar
      </Button>
      <Button size="sm" aria-pressed={direction === 'TB'} title="Ordenar de arriba abajo (también se empuja hacia abajo al desplegar)" onClick={() => arrange('TB')}>
        Vertical ↓
      </Button>
      <Button size="sm" aria-pressed={direction === 'LR'} title="Ordenar de izquierda a derecha (también se empuja a la derecha al desplegar)" onClick={() => arrange('LR')}>
        Horizontal →
      </Button>
      <Button size="sm" onClick={fit}>
        Ajustar vista
      </Button>
      <Button
        size="sm"
        disabled={selection === null}
        title="Mayús+clic en hermanos consecutivos para elegir varios; también con clic derecho sobre un step"
        onClick={() => selection !== null && requestSave(templateSelection(rangeSelection, selection))}
      >
        Guardar como plantilla…
      </Button>
      <Button size="sm" variant="ghost" aria-pressed={minimap} onClick={onToggleMinimap}>
        Minimapa
      </Button>
    </Panel>
  );
}
