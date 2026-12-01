// Manejadores de selección, conexión (reordena: el destino pasa detrás del origen) y borrado con Supr. Todo cambio
// pasa por useWorkflow().actions; los rechazos del dominio (listas distintas, borrar una arista) quedan en
// `lastEditError` y los pinta CanvasNotice.
import { useCallback, useRef, useState, type KeyboardEvent, type MouseEvent as ReactMouseEvent } from 'react';
import type { Connection, EdgeChange, NodeChange, NodeMouseHandler } from '@xyflow/react';
import { findStep, moveByOffset, subtreeIds, type WorkflowGraph } from '../../domain';
import { useWorkflow } from '../../state';
import type { CanvasEdge, CanvasNode } from './canvasModel';

export interface PendingDelete {
  id: string;
  /** Descendientes que se borran con él. */
  descendants: number;
}

const isEditable = (target: EventTarget | null) =>
  target instanceof HTMLElement && (target.isContentEditable || ['INPUT', 'TEXTAREA', 'SELECT'].includes(target.tagName));

export function useCanvasHandlers(graph: WorkflowGraph, selectedEdge: string | null, setSelectedEdge: (id: string | null) => void) {
  const { document, selection, selectedIds, actions } = useWorkflow();
  const [pendingDelete, setPendingDelete] = useState<PendingDelete | null>(null);

  const selectNode = useCallback(
    (id: string) => {
      setSelectedEdge(null);
      actions.select(id);
    },
    [actions, setSelectedEdge],
  );

  // Mayús+clic amplía la selección a hermanos consecutivos (para «Guardar como plantilla») y Ctrl/Cmd+clic alterna un step en
  // el conjunto. xyflow avisa de su propia selección ANTES del clic, y esa cambiaría el ancla: mientras la tecla está pulsada
  // se ignoran sus avisos de selección (salvo los de la caja de selección, más abajo).
  const shift = useRef(false);
  const trackShift = useCallback((event: ReactMouseEvent) => {
    shift.current = event.shiftKey || event.ctrlKey || event.metaKey;
  }, []);
  const releaseShift = useCallback(() => {
    shift.current = false;
  }, []);

  const onNodeClick: NodeMouseHandler<CanvasNode> = useCallback(
    (event, node) => {
      if (node.type === 'lane') return;
      if (event.ctrlKey || event.metaKey) {
        setSelectedEdge(null);
        actions.selectStepsToggle(node.id);
      } else if (event.shiftKey) {
        setSelectedEdge(null);
        actions.selectRange(node.id);
      } else selectNode(node.id);
    },
    [selectNode, actions, setSelectedEdge],
  );

  // Caja de selección (Mayús+arrastrar en el fondo): xyflow avisa de los nodos que entran y salen de la caja mientras crece;
  // se lleva la cuenta y cada aviso sustituye el conjunto. Los carriles y lo que no es un step se descartan en el reductor.
  const boxing = useRef<Set<string> | null>(null);
  const onSelectionStart = useCallback(() => {
    boxing.current = new Set();
  }, []);
  const onSelectionEnd = useCallback(() => {
    boxing.current = null;
  }, []);

  /** Selección desde el teclado (Intro sobre un nodo enfocado) o al empezar a arrastrar. */
  const onSelectChanges = useCallback(
    (changes: NodeChange<CanvasNode>[]) => {
      const box = boxing.current;
      if (box) {
        let touched = false;
        for (const change of changes) {
          if (change.type !== 'select') continue;
          touched = true;
          if (change.selected) box.add(change.id);
          else box.delete(change.id);
        }
        if (touched) {
          setSelectedEdge(null);
          actions.selectSteps([...box]);
        }
        return;
      }
      if (shift.current) return;
      for (const change of changes) if (change.type === 'select' && change.selected) selectNode(change.id);
    },
    [selectNode, actions, setSelectedEdge],
  );

  const onEdgesChange = useCallback(
    (changes: EdgeChange<CanvasEdge>[]) => {
      // La caja de selección también marca las aristas entre los steps que abarca; eso no es elegir una arista (vaciaría la selección).
      if (boxing.current) return;
      const picked = changes.find((c) => c.type === 'select' && c.selected);
      if (!picked || picked.type !== 'select') return;
      actions.select(null);
      setSelectedEdge(picked.id);
    },
    [actions, setSelectedEdge],
  );

  const onEdgeClick = useCallback(
    (_event: unknown, edge: CanvasEdge) => {
      actions.select(null);
      setSelectedEdge(edge.id);
    },
    [actions, setSelectedEdge],
  );

  const onPaneClick = useCallback(() => {
    setSelectedEdge(null);
    actions.select(null);
  }, [actions, setSelectedEdge]);

  const onConnect = useCallback(
    (connection: Connection) => {
      setSelectedEdge(null);
      actions.connect(connection.source, connection.target);
    },
    [actions, setSelectedEdge],
  );

  /** Borra el step `id`; si arrastra descendientes pide confirmación (ConfirmDeleteDialog). */
  const requestDelete = useCallback(
    (id: string) => {
      const step = findStep(document, id);
      if (!step) return false;
      const descendants = subtreeIds(step).length - 1;
      if (descendants > 0) setPendingDelete({ id: step.id, descendants });
      else actions.removeStep(step.id);
      return true;
    },
    [document, actions],
  );

  const deleteSelected = useCallback(() => {
    const edge = selectedEdge ? graph.edges.find((e) => e.id === selectedEdge) : undefined;
    if (edge) {
      // Siempre rechazado: deja el aviso de cómo se cambia el orden.
      actions.disconnect(edge.source, edge.target);
      setSelectedEdge(null);
      return true;
    }
    return selection ? requestDelete(selection) : false;
  }, [graph, selectedEdge, selection, actions, setSelectedEdge, requestDelete]);

  // Alt+↑/↓: sube o baja el step seleccionado en su lista (un paso de historial); con varios elegidos no hace nada.
  const moveSelected = useCallback(
    (delta: -1 | 1) => {
      if (!selection || selectedIds.length > 1) return false;
      const target = moveByOffset(document, selection, delta);
      if (target) actions.moveStep(selection, target.slot, target.index);
      return true;
    },
    [selection, selectedIds, document, actions],
  );

  const onKeyDown = useCallback(
    (event: KeyboardEvent) => {
      if (event.key !== 'Delete' || isEditable(event.target)) return;
      if (deleteSelected()) event.preventDefault();
    },
    [deleteSelected],
  );

  // En captura y cortando la propagación: xyflow mueve con las flechas el nodo enfocado y no debe mover además su caja.
  const onKeyDownCapture = useCallback(
    (event: KeyboardEvent) => {
      if (!event.altKey || event.ctrlKey || event.metaKey || (event.key !== 'ArrowUp' && event.key !== 'ArrowDown') || isEditable(event.target)) return;
      if (moveSelected(event.key === 'ArrowUp' ? -1 : 1)) {
        event.preventDefault();
        event.stopPropagation();
      }
    },
    [moveSelected],
  );

  const confirmDelete = useCallback(() => {
    if (pendingDelete) actions.removeStep(pendingDelete.id);
    setPendingDelete(null);
  }, [pendingDelete, actions]);

  const cancelDelete = useCallback(() => setPendingDelete(null), []);

  return { trackShift, releaseShift, onNodeClick, onSelectionStart, onSelectionEnd, onSelectChanges, onEdgesChange, onEdgeClick, onPaneClick, onConnect, onKeyDown, onKeyDownCapture, requestDelete, pendingDelete, confirmDelete, cancelDelete };
}
