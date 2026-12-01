// Estado de la aplicación → modelo de xyflow. El grafo (posiciones guardadas, automáticas y empuje) solo se recalcula cuando cambian
// el documento, las posiciones, la dirección o los plegados (no con la vista, la selección ni el arrastre en curso).
import { useMemo } from 'react';
import { documentToGraph, type WorkflowGraph } from '../../domain';
import { useCatalog, useRun, useWorkflow } from '../../state';
import { issuesByStep, toFlowEdges, toFlowNodes, type CanvasEdge, type CanvasNode, type DragOverride } from './canvasModel';

export interface CanvasUiState {
  drag: DragOverride | null;
  selectedEdge: string | null;
  dropTarget: string | null;
}

export interface CanvasModel {
  graph: WorkflowGraph;
  nodes: CanvasNode[];
  edges: CanvasEdge[];
}

export function useCanvasModel({ drag, selectedEdge, dropTarget }: CanvasUiState): CanvasModel {
  const { document, layout, selection, selectedIds, errors } = useWorkflow();
  const { byTag, containerSpecs } = useCatalog();
  const { stepStates } = useRun();
  const { direction, collapsed, positions } = layout;

  const graph = useMemo(
    () => documentToGraph(document, { ...(direction ? { direction } : {}), ...(collapsed ? { collapsed } : {}), positions }, { containerSpecs }),
    [document, direction, collapsed, positions, containerSpecs],
  );
  const issues = useMemo(() => issuesByStep(errors), [errors]);

  const nodes = useMemo(
    () =>
      toFlowNodes(graph, {
        selection,
        range: selectedIds,
        selectedEdge,
        categoryOf: (tag) => byTag[tag]?.category ?? 'other',
        stepStates,
        issues,
        drag,
        dropTarget,
      }),
    [graph, selection, selectedIds, selectedEdge, byTag, stepStates, issues, drag, dropTarget],
  );
  const edges = useMemo(() => toFlowEdges(graph, { selectedEdge }), [graph, selectedEdge]);
  return { graph, nodes, edges };
}
