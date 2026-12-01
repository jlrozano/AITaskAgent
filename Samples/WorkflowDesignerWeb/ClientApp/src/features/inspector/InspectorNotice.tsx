// Aviso de la última edición rechazada que provocó el inspector (el lienzo muestra solo las suyas).
import { useWorkflow } from '../../state';

export function InspectorNotice() {
  const { lastEditError, lastEditSource, actions } = useWorkflow();
  if (!lastEditError || lastEditSource !== 'inspector') return null;
  return (
    <div className="inspector-notice" role="alert">
      <span>{lastEditError}</span>
      <button type="button" className="inspector-link" aria-label="Cerrar aviso" onClick={actions.clearEditError}>
        ×
      </button>
    </div>
  );
}
