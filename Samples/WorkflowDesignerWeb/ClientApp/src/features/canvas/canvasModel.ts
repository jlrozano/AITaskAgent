// Conversión pura del grafo del dominio a nodos y aristas de xyflow, con lo que el lienzo pinta encima: selección,
// estado de ejecución, avisos de validación, arrastre en curso y hueco de destino resaltado.
import { MarkerType, type Edge, type Node } from '@xyflow/react';
import type { StepCategory, ValidationErrorDto, XYPosition } from '../../api/types';
import type { GraphEdgeData, LaneNodeData, StepNodeData, WorkflowGraph } from '../../domain';
import type { StepRunInfo } from '../../state';

/** Ajuste al abrir y con «Ajustar vista»: un workflow con uno o dos steps no se amplía por encima del 100 %. */
export const FIT_OPTIONS = { padding: 0.15, maxZoom: 1 } as const;

export type CanvasStepData = StepNodeData & {
  category: StepCategory;
  run: StepRunInfo | undefined;
  issues: string[];
  dropTarget: boolean;
};
export type CanvasLaneData = LaneNodeData & { dropTarget: boolean };

export type CanvasStepNode = Node<CanvasStepData, 'step' | 'container'>;
export type CanvasLaneNode = Node<CanvasLaneData, 'lane'>;
export type CanvasNode = CanvasStepNode | CanvasLaneNode;
export type CanvasEdge = Edge<GraphEdgeData, 'sequence'>;

export interface DragOverride {
  id: string;
  position: XYPosition;
}

export interface CanvasDecorations {
  selection: string | null;
  /** Resto de steps seleccionados (rango con Mayús+clic, Ctrl+clic o caja; principal incluido): se pintan como seleccionados. */
  range?: readonly string[];
  selectedEdge: string | null;
  categoryOf: (tag: string) => StepCategory;
  stepStates: Readonly<Record<string, StepRunInfo>>;
  issues: ReadonlyMap<string, string[]>;
  drag: DragOverride | null;
  dropTarget: string | null;
}

/** Mensajes de validación agrupados por step. */
export function issuesByStep(errors: readonly ValidationErrorDto[]): Map<string, string[]> {
  const map = new Map<string, string[]>();
  for (const error of errors) {
    if (!error.stepId) continue;
    map.set(error.stepId, [...(map.get(error.stepId) ?? []), error.message]);
  }
  return map;
}

export function toFlowNodes(graph: WorkflowGraph, deco: CanvasDecorations): CanvasNode[] {
  return graph.nodes.map((node): CanvasNode => {
    // Sin `extent: 'parent'`: un step tiene que poder salir de su contenedor arrastrándolo.
    const { extent: _extent, basePosition: _base, data, type, ...rest } = node;
    const position = deco.drag?.id === node.id ? deco.drag.position : node.position;
    const dropTarget = deco.dropTarget === node.id;
    if (data.kind === 'lane') {
      return { ...rest, position, type: 'lane', focusable: false, ariaRole: 'group', ariaLabel: data.label, data: { ...data, dropTarget } };
    }
    const run = deco.stepStates[node.id];
    return {
      ...rest,
      position,
      type: type === 'container' ? 'container' : 'step',
      selected: deco.selection === node.id || (deco.range?.includes(node.id) ?? false),
      // Un contenedor lleva dentro el botón de plegar: no puede ser un botón (control interactivo anidado).
      ariaRole: type === 'container' ? 'group' : 'button',
      ariaLabel: node.id,
      domAttributes: { 'data-run-state': run?.state ?? 'idle' } as CanvasStepNode['domAttributes'],
      data: { ...data, category: deco.categoryOf(data.tag), run, issues: deco.issues.get(node.id) ?? [], dropTarget },
    };
  });
}

export function toFlowEdges(graph: WorkflowGraph, deco: Pick<CanvasDecorations, 'selectedEdge'>): CanvasEdge[] {
  // Seleccionables para que Supr pueda explicar que no se borran; nunca `deletable`.
  return graph.edges.map(
    (edge): CanvasEdge => ({
      ...edge,
      type: edge.data.kind,
      selectable: true,
      focusable: true,
      selected: deco.selectedEdge === edge.id,
      markerEnd: { type: MarkerType.ArrowClosed, width: 16, height: 16 },
      ariaLabel: `${edge.source} y después ${edge.target}`,
    }),
  );
}
