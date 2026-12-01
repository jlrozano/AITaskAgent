// Step contenedor (Group, Loop, Parallel, Switch…): un marco con cabecera que envuelve a sus hijos o a sus calles.
// El tamaño lo calcula domain/layout; xyflow coloca los hijos dentro por `parentId`.
import { memo } from 'react';
import type { NodeProps } from '@xyflow/react';
import { useWorkflow } from '../../../state';
import type { CanvasStepNode } from '../canvasModel';
import { NodeHandles } from './NodeHandles';
import { IssueMark, RunDot, nodeClassName, nodeTooltip } from './NodeStatus';

export const ContainerNode = memo(function ContainerNode({ id, data, selected, isConnectable }: NodeProps<CanvasStepNode>) {
  const { actions } = useWorkflow();
  return (
    <div className={nodeClassName('canvas-node canvas-container', data, selected)} data-collapsed={data.collapsed || undefined} title={nodeTooltip(data.step, data.tag, data.run)}>
      <NodeHandles isConnectable={isConnectable} />
      <div className="canvas-container__header">
        <button
          type="button"
          className="canvas-container__toggle nodrag"
          aria-expanded={!data.collapsed}
          aria-label={data.collapsed ? `Desplegar ${id}` : `Plegar ${id}`}
          onClick={(event) => {
            event.stopPropagation();
            actions.toggleCollapsed(id);
          }}
        >
          {data.collapsed ? '▸' : '▾'}
        </button>
        <div className="canvas-container__title">
          <span className="canvas-node__id">{data.step.id}</span>
          <span className="canvas-node__tag">{data.tag}</span>
        </div>
        <IssueMark issues={data.issues} />
        <RunDot run={data.run} />
        {data.collapsed && <span className="canvas-container__count">{data.childCount} steps</span>}
      </div>
    </div>
  );
});
