// Dónde cae algo soltado en el lienzo y dónde se inserta un step nuevo. Puro (sin React ni xyflow): trabaja sobre el grafo de
// documentToGraph, en coordenadas del lienzo. Arrastrar una caja ya colocada solo cambia su posición (véase freePlacement.ts); solo lo que llega de la paleta usa `dropTargetAt` para elegir el contenedor que lo recibe.
import type { WorkflowDocumentDto, XYPosition } from '../api/types';
import { findStep, locateStep, stepsInSlot, type SlotRef } from './documentTree';
import type { GraphNode, WorkflowGraph } from './documentToGraph';
import { resolveSlots, type ContainerSpecLookup } from './layout';

export interface Box {
  x: number;
  y: number;
  width: number;
  height: number;
}

export interface DropTarget {
  /** Hueco de destino (null = primer nivel). */
  slot: SlotRef | null;
  /** Nodo del lienzo que aloja el hueco (contenedor o calle); null en el primer nivel. */
  hostId: string | null;
}

/** Cajas en coordenadas absolutas (los nodos del grafo salen en preorden: el padre antes que sus hijos). */
export function absoluteBoxes(graph: WorkflowGraph): Map<string, Box> {
  const boxes = new Map<string, Box>();
  for (const node of graph.nodes) {
    const parent = node.parentId ? boxes.get(node.parentId) : undefined;
    boxes.set(node.id, {
      x: (parent?.x ?? 0) + node.position.x,
      y: (parent?.y ?? 0) + node.position.y,
      width: node.width,
      height: node.height,
    });
  }
  return boxes;
}

/** Hueco que aloja el nodo directamente: una calle, o un contenedor desplegado con un único hueco de lista. */
export function hostedSlot(node: GraphNode): SlotRef | undefined {
  if (node.data.kind === 'lane') return node.data.slot;
  if (node.data.kind !== 'container' || node.data.collapsed) return undefined;
  const [only, ...rest] = node.data.slots;
  return only && rest.length === 0 && only.key === undefined ? only : undefined;
}

const contains = (box: Box, p: XYPosition) => p.x >= box.x && p.x <= box.x + box.width && p.y >= box.y && p.y <= box.y + box.height;

const ROOT: DropTarget = { slot: null, hostId: null };

/** El hueco más profundo bajo `point` (o el primer nivel). */
export function dropTargetAt(graph: WorkflowGraph, point: XYPosition): DropTarget {
  const boxes = absoluteBoxes(graph);
  const depth = new Map<string, number>();
  let best: { node: GraphNode; slot: SlotRef } | undefined;
  let bestDepth = -1;
  for (const node of graph.nodes) {
    const d = node.parentId ? (depth.get(node.parentId) ?? 0) + 1 : 0;
    depth.set(node.id, d);
    const slot = hostedSlot(node);
    if (!slot || d <= bestDepth || !contains(boxes.get(node.id)!, point)) continue;
    best = { node, slot };
    bestDepth = d;
  }
  return best ? { slot: best.slot, hostId: best.node.id } : ROOT;
}

/** Hueco que recibe un step nuevo soltado desde la paleta con el cursor en `point`: siempre al final de su lista (se reubica con el menú o el inspector). */
export function resolvePaletteDrop(graph: WorkflowGraph, point: XYPosition): { slot: SlotRef | null } {
  return { slot: dropTargetAt(graph, point).slot };
}

export interface InsertionPoint {
  /** Hueco de destino (null = primer nivel). */
  slot: SlotRef | null;
  /** Índice en la lista; undefined = al final. */
  index?: number;
  /** Step (del primer nivel o de `slot`) tras el que se inserta, si lo hay. */
  after?: string;
}

/** Índice justo detrás del step `selectedId` si está en el primer nivel; undefined (al final) si no. */
export function topLevelInsertIndex(document: WorkflowDocumentDto, selectedId: string | null): number | undefined {
  const at = selectedId === null ? -1 : document.steps.findIndex((s) => s.id === selectedId);
  return at < 0 ? undefined : at + 1;
}

/**
 * Dónde «añadir» un step (clic o Intro en la paleta): en el primer hueco existente del contenedor seleccionado; si no,
 * justo detrás del step seleccionado en su misma lista (primer nivel o hueco de un contenedor) o, sin selección, al final
 * del primer nivel.
 */
export function insertionPointFor(
  document: WorkflowDocumentDto,
  selectedId: string | null,
  lookup?: ContainerSpecLookup,
): InsertionPoint {
  const step = selectedId ? findStep(document, selectedId) : undefined;
  const slot = step ? resolveSlots(step, lookup).find((s) => stepsInSlot(document, s.ref) !== undefined)?.ref : undefined;
  if (slot) return { slot };
  // Un step anidado sin huecos propios: hermano suyo, justo detrás (no al final de la raíz, fuera de su contenedor).
  const located = step ? locateStep(document, step.id) : undefined;
  if (located?.location.slot) return { slot: located.location.slot, index: located.location.index + 1, after: step!.id };
  const index = topLevelInsertIndex(document, selectedId);
  return index === undefined ? { slot: null } : { slot: null, index, after: selectedId! };
}
