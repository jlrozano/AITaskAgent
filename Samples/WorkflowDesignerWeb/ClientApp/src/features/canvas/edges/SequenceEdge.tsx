// Arista de secuencia entre hermanos consecutivos (raíz o hueco secuencial): refleja el orden de la lista. Es FLOTANTE: sus lados
// los decide la posición de las cajas y el sentido del layout (floating.ts), así que sigue a las cajas mientras se arrastran sin
// saltar de lado. Se puede seleccionar (Supr explica que no se borra) pero no
// editar; el orden se cambia conectando o moviendo steps.
import { memo } from 'react';
import { BaseEdge, getSmoothStepPath, useInternalNode, type EdgeProps, type InternalNode } from '@xyflow/react';
import type { CanvasEdge } from '../canvasModel';
import { floatingEnds, type Rect } from './floating';

/** Caja absoluta de un nodo medido (o, sin medir, con el tamaño que le dio el layout); undefined si aún no hay datos. */
function rectOf(node: InternalNode | undefined): Rect | undefined {
  if (!node) return undefined;
  const width = node.measured.width ?? node.width;
  const height = node.measured.height ?? node.height;
  if (!width || !height) return undefined;
  return { x: node.internals.positionAbsolute.x, y: node.internals.positionAbsolute.y, width, height };
}

export const SequenceEdge = memo(function SequenceEdge(props: EdgeProps<CanvasEdge>) {
  const source = rectOf(useInternalNode(props.source));
  const target = rectOf(useInternalNode(props.target));
  const ends = source && target ? floatingEnds(source, target, props.data?.direction) : props;
  const [path] = getSmoothStepPath({ ...ends, borderRadius: 6 });
  return (
    <BaseEdge
      id={props.id}
      path={path}
      markerEnd={props.markerEnd}
      interactionWidth={18}
      className={['canvas-edge canvas-edge--sequence', props.selected && 'is-selected'].filter(Boolean).join(' ')}
    />
  );
});
