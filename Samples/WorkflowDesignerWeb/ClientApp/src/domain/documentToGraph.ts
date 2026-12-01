// Del documento al grafo del lienzo (posiciones guardadas + automáticas + empuje, véase layout.ts). Las formas de nodo y arista son compatibles estructuralmente con `Node` y
// `Edge` de @xyflow/react v12 (sin importarlo: domain/ no depende de React); el lienzo las pasa tal cual.
//
// - Cada step es un nodo (`step` o `container`); los hijos llevan `parentId` y `extent: 'parent'`.
// - Un contenedor con un único hueco de lista (Group, Loop) aloja a sus hijos directamente; con varios huecos o con
//   un mapa (Switch: `cases` + `default`) cada hueco es una calle (`lane`) y los hijos cuelgan de la calle.
// - Aristas `sequence` entre hermanos consecutivos de la raíz y de cada hueco secuencial: el orden de la lista es el
//   de ejecución (un `dependsOn` heredado no se dibuja). No se borran; conectar reordena. Los nodos salen en preorden:
//   el padre siempre antes que sus hijos.
import type { StepNodeDto, WorkflowDocumentDto, XYPosition } from '../api/types';
import type { SlotRef } from './documentTree';
import { IMPLICIT_GROUP_TAG } from './ids';
import { layoutDirection, layoutDocument, type LaneBox, type LayoutDirection, type LayoutInput, type LayoutOptions, type SlotLayout, type StepBox } from './layout';

export type GraphNodeType = 'step' | 'container' | 'lane';

export type StepNodeData = {
  kind: 'step' | 'container';
  step: StepNodeDto;
  /** `step.type` o `GroupStep` si es implícito. */
  tag: string;
  depth: number;
  /** Hueco en el que vive el step (null = primer nivel). */
  slot: SlotRef | null;
  collapsed: boolean;
  /** Número de hijos directos (útil cuando está plegado). */
  childCount: number;
  /** Huecos del contenedor (vacío en un step simple). */
  slots: SlotRef[];
};

export type LaneNodeData = {
  kind: 'lane';
  slot: SlotRef;
  label: string;
  execution: 'sequential' | 'parallel';
};

export type GraphNodeData = StepNodeData | LaneNodeData;

export interface GraphNode {
  id: string;
  type: GraphNodeType;
  /** Posición efectiva, relativa al padre (la que se dibuja). */
  position: XYPosition;
  /** Posición sin empujar (la guardada o la automática): lo que se guarda para «fijar» la caja sin moverla. */
  basePosition: XYPosition;
  width: number;
  height: number;
  parentId?: string;
  extent?: 'parent';
  draggable?: boolean;
  selectable?: boolean;
  data: GraphNodeData;
}

/** `direction`: sentido del layout, para que la flecha salga y llegue por los lados que le corresponden. */
export type GraphEdgeData = { kind: 'sequence'; direction: LayoutDirection };

export interface GraphEdge {
  id: string;
  source: string;
  target: string;
  deletable: boolean;
  data: GraphEdgeData;
}

export interface WorkflowGraph {
  nodes: GraphNode[];
  edges: GraphEdge[];
}

/** Id del nodo calle de un hueco. Los ids de step no llevan `/`, así que no chocan con los de step. */
export function laneNodeId(slot: SlotRef): string {
  return slot.key === undefined ? `${slot.stepId}/${slot.container}` : `${slot.stepId}/${slot.container}/${slot.key}`;
}

export function isLaneNodeId(id: string): boolean {
  return id.includes('/');
}

export function sequenceEdgeId(from: string, to: string): string {
  return `seq:${from}->${to}`;
}

export function documentToGraph(
  document: WorkflowDocumentDto,
  layout: LayoutInput | null,
  options: LayoutOptions = {},
): WorkflowGraph {
  const nodes: GraphNode[] = [];
  const edges: GraphEdge[] = [];
  const direction = layoutDirection(layout);

  const sequence = (slot: Pick<SlotLayout, 'execution' | 'steps'>, visible: ReadonlySet<string>) => {
    if (slot.execution === 'parallel') return;
    slot.steps.forEach((step, i) => {
      const prev = slot.steps[i - 1];
      if (!prev || !visible.has(prev.id) || !visible.has(step.id)) return;
      edges.push({ id: sequenceEdgeId(prev.id, step.id), source: prev.id, target: step.id, deletable: false, data: { kind: 'sequence', direction } });
    });
  };

  const emitStep = (box: StepBox, parentId: string | undefined, slot: SlotRef | null, depth: number) => {
    const container = box.slots.length > 0 || box.lanes.length > 0 || box.children.length > 0;
    nodes.push({
      id: box.step.id,
      type: container ? 'container' : 'step',
      position: box.position,
      basePosition: box.basePosition,
      width: box.width,
      height: box.height,
      ...(parentId ? { parentId, extent: 'parent' as const } : {}),
      data: {
        kind: container ? 'container' : 'step',
        step: box.step,
        tag: box.step.type ?? IMPLICIT_GROUP_TAG,
        depth,
        slot,
        collapsed: box.collapsed,
        childCount: box.slots.reduce((n, s) => n + s.steps.length, 0),
        slots: box.slots.map((s) => s.ref),
      },
    });
    if (box.collapsed) return;
    if (box.lanes.length === 0 && box.slots[0]) {
      emitChildren(box.children, box.step.id, box.slots[0], depth + 1);
    }
    for (const lane of box.lanes) emitLane(lane, box.step.id, depth + 1);
  };

  const emitLane = (lane: LaneBox, ownerId: string, depth: number) => {
    const id = laneNodeId(lane.slot.ref);
    nodes.push({
      id,
      type: 'lane',
      position: lane.position,
      basePosition: lane.position,
      width: lane.width,
      height: lane.height,
      parentId: ownerId,
      extent: 'parent',
      draggable: false,
      selectable: false,
      data: { kind: 'lane', slot: lane.slot.ref, label: lane.slot.label, execution: lane.slot.execution },
    });
    emitChildren(lane.children, id, lane.slot, depth);
  };

  const emitChildren = (children: StepBox[], parentId: string, slot: SlotLayout, depth: number) => {
    for (const child of children) emitStep(child, parentId, slot.ref, depth);
    sequence(slot, new Set(children.map((c) => c.step.id)));
  };

  const top = layoutDocument(document, layout, options).steps;
  for (const box of top) emitStep(box, undefined, null, 0);
  sequence({ execution: 'sequential', steps: document.steps }, new Set(document.steps.map((s) => s.id)));
  return { nodes, edges };
}
