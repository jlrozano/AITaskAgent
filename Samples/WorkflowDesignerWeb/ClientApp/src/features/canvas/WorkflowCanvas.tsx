// Lienzo del diseñador (feature `canvas`).
//
// CONTRATO (fijo; lo usa src/app/DesignerLayout.tsx):
//   <WorkflowCanvas className? />
//   - Sin más props: todo llega por hooks de src/state (useWorkflow, useCatalog, useRun).
//   - Pinta documentToGraph(document, layout, { containerSpecs }) con @xyflow/react: nodos `step`, `container`, `lane`
//     y aristas `sequence` entre hermanos consecutivos (raíz incluida): el orden de la lista es el de ejecución. El layout
//     usa las posiciones guardadas (`layout.positions`), una automática para las cajas sin ella y empuja lo que se solapa; arrastrar solo cambia la posición (x, y) de la caja, nunca el orden ni el contenedor.
//   - Edita SOLO con actions: moveStep (menú contextual), setDirection (barra y menú del fondo),
//     connect (reordena: el destino pasa detrás del origen), disconnect (Supr sobre arista: siempre rechazado con
//     aviso), normalizeOrder (aviso de YAML con dependsOn), select, removeStep (Supr), setViewport, toggleCollapsed,
//     addStep (STEP_TAG_MIME).
//   - Ocupa el 100 % del contenedor que le da el layout.
import '@xyflow/react/dist/style.css';
import './canvas.css';
import { ReactFlowProvider } from '@xyflow/react';
import { useWorkflow } from '../../state';
import { CanvasView } from './CanvasView';

export interface WorkflowCanvasProps {
  className?: string;
}

export function WorkflowCanvas({ className }: WorkflowCanvasProps) {
  const { fileName } = useWorkflow();
  // Un workflow distinto monta un lienzo nuevo: así se aplica su vista guardada (o se encuadra).
  return (
    <ReactFlowProvider key={fileName ?? ''}>
      <CanvasView className={className} />
    </ReactFlowProvider>
  );
}
