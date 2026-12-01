// Aviso visible de la última edición rechazada (conexión anidada, ciclo, destino que no existe…).
import { Panel } from '@xyflow/react';
import { useWorkflow } from '../../state';

export function CanvasNotice() {
  const { lastEditError, lastEditSource, actions } = useWorkflow();
  if (!lastEditError || lastEditSource === 'inspector') return null;
  return (
    <Panel position="top-center" className="canvas-notice" role="alert">
      <span>{lastEditError}</span>
      <button type="button" className="canvas-notice__close" aria-label="Cerrar aviso" onClick={actions.clearEditError}>
        ×
      </button>
    </Panel>
  );
}
