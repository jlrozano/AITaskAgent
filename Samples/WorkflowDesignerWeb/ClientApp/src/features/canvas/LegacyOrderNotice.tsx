// Aviso de YAML heredado: si algún step trae `dependsOn`, el motor ordena con él y el orden de ejecución puede no ser
// el escrito (el que dibuja el lienzo). Muestra el orden efectivo y ofrece normalizar (un paso de deshacer).
import { Panel } from '@xyflow/react';
import { Button } from '../../shared/ui';
import { useWorkflow } from '../../state';

export function LegacyOrderNotice() {
  const { legacyDependsOn, executionOrder, actions } = useWorkflow();
  if (!legacyDependsOn) return null;
  return (
    <Panel position="bottom-center" className="canvas-legacy" role="region" aria-label="YAML con dependsOn">
      <span>Este YAML usa dependsOn: el orden de ejecución puede diferir del orden escrito.</span>
      <span>
        Orden efectivo: <span className="canvas-legacy__order">{executionOrder.join(' → ')}</span>
      </span>
      <Button size="sm" onClick={actions.normalizeOrder}>
        Normalizar
      </Button>
    </Panel>
  );
}
