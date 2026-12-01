// Step simple, caja compacta casi cuadrada estilo Talend: icono de su categoría arriba y el nombre debajo (1-2 líneas, con elipsis).
// El detalle (nombre completo, tag, descripción, estado de la ejecución) va en el tooltip; los avisos de validación y el estado,
// en marcas mínimas en la esquina.
import { memo } from 'react';
import type { NodeProps } from '@xyflow/react';
import type { StepCategory } from '../../../api/types';
import type { CanvasStepNode } from '../canvasModel';
import { NodeHandles } from './NodeHandles';
import { IssueMark, RunDot, nodeClassName, nodeTooltip } from './NodeStatus';

/** Glifo de cada categoría (decorativo: el tag completo está en el tooltip). */
export const CATEGORY_ICON: Record<StepCategory, string> = {
  flow: '⇄',
  llm: '✦',
  script: '{}',
  csharp: '#',
  system: '⚙',
  other: '◆',
};

export const StepNode = memo(function StepNode({ data, selected, isConnectable }: NodeProps<CanvasStepNode>) {
  return (
    <div className={nodeClassName('canvas-node canvas-step', data, selected)} title={nodeTooltip(data.step, data.tag, data.run)}>
      <NodeHandles isConnectable={isConnectable} />
      <span className="canvas-step__icon" aria-hidden="true">
        {CATEGORY_ICON[data.category]}
      </span>
      <span className="canvas-node__id">{data.step.id}</span>
      <span className="canvas-step__marks">
        <IssueMark issues={data.issues} />
        <RunDot run={data.run} />
      </span>
    </div>
  );
});
