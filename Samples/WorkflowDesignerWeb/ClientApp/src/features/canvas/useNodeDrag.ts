// Arrastre de steps ya colocados. Mientras dura, la caja sigue al cursor (`drag`, estado local del lienzo; sus flechas la siguen sin
// saltar de lado). Al soltar, la caja se queda donde se soltó con un ajuste ligero (rejilla; si taparía a un hermano, se aparta al
// hueco libre más cercano; soltar sobre un contenedor NO la mete dentro): solo se guarda su posición (`setPositions`, un paso de
// deshacer). Nunca cambia el orden ni la pertenencia a un contenedor ni recoloca a las demás: eso es del menú contextual y del inspector.
import { useCallback, useRef } from 'react';
import type { NodeChange, OnNodeDrag } from '@xyflow/react';
import { positionsOnDrop, type WorkflowGraph } from '../../domain';
import { useWorkflow } from '../../state';
import type { CanvasNode, DragOverride } from './canvasModel';

export function useNodeDrag(graph: WorkflowGraph, setDrag: (drag: DragOverride | null) => void) {
  const { layout, actions } = useWorkflow();
  // xyflow arrastra todos los nodos seleccionados a la vez; aquí solo se mueve el que se agarró (con varios seleccionados, el
  // resto no se mueve: la selección múltiple es solo para seleccionar y editar).
  const grabbed = useRef<string | null>(null);
  const last = useRef<DragOverride | null>(null);
  const onNodeDragStart: OnNodeDrag<CanvasNode> = useCallback((_event, node) => {
    grabbed.current = node.id;
    last.current = null;
  }, []);

  const onPositionChanges = useCallback(
    (changes: NodeChange<CanvasNode>[]) => {
      for (const change of changes) {
        if (change.type === 'position' && change.dragging && change.position && change.id === grabbed.current) {
          last.current = { id: change.id, position: change.position };
          setDrag(last.current);
        }
      }
    },
    [setDrag],
  );

  const onNodeDragStop: OnNodeDrag<CanvasNode> = useCallback(
    (_event, node) => {
      const dropped = last.current?.id === node.id ? last.current.position : null;
      grabbed.current = null;
      last.current = null;
      if (dropped) {
        const positions = positionsOnDrop(graph, layout.positions, node.id, dropped);
        if (positions) actions.setPositions(positions);
      }
      setDrag(null);
    },
    [graph, layout.positions, actions, setDrag],
  );

  return { onPositionChanges, onNodeDragStart, onNodeDragStop };
}
