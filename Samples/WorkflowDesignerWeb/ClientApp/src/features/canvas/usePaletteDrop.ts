// Soltar en el lienzo lo que arrastra la paleta (contrato de shared/dnd.ts): el step nuevo entra en el hueco bajo el cursor
// (contenedor desplegado, calle o primer nivel), al final de su lista (dentro de un contenedor, con posición automática); en el
// primer nivel, tras el step raíz seleccionado en el orden (como el clic) y con la caja donde se soltó, ajustada y sin tapar a
// nadie (`at`). El orden no depende de dónde se suelta. Una plantilla no se inserta sola: pide el formulario de parámetros con ese
// destino (`useTemplateUi().requestInsert`).
import { useCallback, type DragEvent } from 'react';
import { useReactFlow } from '@xyflow/react';
import { dropTargetAt, resolvePaletteDrop, topLevelInsertIndex, type WorkflowGraph } from '../../domain';
import { getDraggedStepTag, getDraggedTemplate, isStepDrag, isTemplateDrag } from '../../shared/dnd';
import { useTemplateUi, useWorkflow } from '../../state';

export function usePaletteDrop(graph: WorkflowGraph, setDropTarget: (id: string | null) => void) {
  const { document, selection, actions } = useWorkflow();
  const { requestInsert } = useTemplateUi();
  const { screenToFlowPosition } = useReactFlow();
  const toFlow = useCallback((event: DragEvent) => screenToFlowPosition({ x: event.clientX, y: event.clientY }), [screenToFlowPosition]);

  const onDragOver = useCallback(
    (event: DragEvent) => {
      if (!isStepDrag(event.dataTransfer) && !isTemplateDrag(event.dataTransfer)) return;
      event.preventDefault();
      event.dataTransfer.dropEffect = 'copy';
      setDropTarget(dropTargetAt(graph, toFlow(event)).hostId);
    },
    [graph, toFlow, setDropTarget],
  );

  const onDragLeave = useCallback(
    (event: DragEvent) => {
      if (!(event.relatedTarget instanceof Node) || !event.currentTarget.contains(event.relatedTarget)) setDropTarget(null);
    },
    [setDropTarget],
  );

  const onDrop = useCallback(
    (event: DragEvent) => {
      const tag = getDraggedStepTag(event.dataTransfer);
      const template = tag ? null : getDraggedTemplate(event.dataTransfer);
      setDropTarget(null);
      if (!tag && !template) return;
      event.preventDefault();
      const point = toFlow(event);
      const { slot } = resolvePaletteDrop(graph, point);
      // En la raíz: justo detrás del step raíz seleccionado o al final (como el clic en la paleta); en un hueco, al final.
      const index = slot === null ? topLevelInsertIndex(document, selection) : undefined;
      const at = slot === null ? point : undefined;
      if (template) {
        requestInsert(template, { slot, index, ...(at ? { at } : {}) });
        return;
      }
      if (tag) actions.addStep(tag, slot, index, at);
    },
    [graph, toFlow, actions, setDropTarget, document, selection, requestInsert],
  );

  return { onDragOver, onDragLeave, onDrop };
}
