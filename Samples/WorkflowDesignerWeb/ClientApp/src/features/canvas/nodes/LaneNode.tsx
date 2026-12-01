// Calle de un contenedor con varios huecos o con un mapa (cases de Switch, branches de Parallel…). No se arrastra
// ni se selecciona: solo agrupa a sus steps y recibe lo que se suelta en ella.
import { memo } from 'react';
import type { NodeProps } from '@xyflow/react';
import type { CanvasLaneNode } from '../canvasModel';

export const LaneNode = memo(function LaneNode({ data }: NodeProps<CanvasLaneNode>) {
  return (
    <div className={['canvas-lane', data.dropTarget && 'is-drop-target'].filter(Boolean).join(' ')} data-execution={data.execution}>
      <div className="canvas-lane__header">
        <span>{data.label}</span>
        {data.execution === 'parallel' && <span className="canvas-lane__badge">en paralelo</span>}
      </div>
    </div>
  );
});
