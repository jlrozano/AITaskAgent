// Posiciones libres: qué se guarda cuando el usuario suelta una caja o cuando entra un step por el lienzo. Soltar solo cambia la
// posición (x, y) de la caja: nunca el orden ni la pertenencia a un contenedor, y las demás cajas no se recolocan (a lo sumo se
// «fijan» donde están, para que el layout automático de las que aún no tienen posición no las mueva). Puro (sin React ni xyflow).
import type { WorkflowDocumentDto, XYPosition } from '../api/types';
import type { WorkflowGraph } from './documentToGraph';
import { placeBox, type Rect } from './geometry';
import { GRAPH_METRICS, layoutDirection, layoutDocument, type LayoutInput, type LayoutOptions } from './layout';

const rectOf = (n: { position: XYPosition; width: number; height: number }): Rect => ({ ...n.position, width: n.width, height: n.height });

/**
 * Posiciones a guardar al soltar `id` con la esquina en `raw` (coordenadas relativas a su padre, como xyflow). La caja se ajusta a
 * la rejilla y, si tapa a un hermano (un contenedor desplegado incluido: soltar encima NO la mete dentro), se aparta al hueco libre
 * más cercano. Devuelve la posición del step y la de los hermanos que aún no tenían una guardada (en su sitio de ahora, sin empuje);
 * null si no cambia nada (un clic, o soltar donde ya estaba).
 */
export function positionsOnDrop(graph: WorkflowGraph, stored: Readonly<Record<string, XYPosition>>, id: string, raw: XYPosition): Record<string, XYPosition> | null {
  const node = graph.nodes.find((n) => n.id === id);
  if (!node || node.type === 'lane') return null;
  const siblings = graph.nodes.filter((n) => n.parentId === node.parentId && n.id !== id && n.type !== 'lane');
  const parent = node.parentId ? graph.nodes.find((n) => n.id === node.parentId) : undefined;
  const { padding, headerHeight, laneHeaderHeight } = GRAPH_METRICS;
  const origin = parent ? { x: padding, y: (parent.type === 'lane' ? laneHeaderHeight : headerHeight) + padding } : null;
  const position = placeBox(raw, node, siblings.map(rectOf), origin);
  if (position.x === node.position.x && position.y === node.position.y) return null;
  const result: Record<string, XYPosition> = {};
  for (const sibling of siblings) if (stored[sibling.id] === undefined) result[sibling.id] = sibling.basePosition;
  result[id] = position;
  return result;
}

/**
 * Posiciones a guardar cuando se inserta en el primer nivel `ids` (steps ya presentes en `newDocument`) con el cursor en `at`: la
 * primera caja centrada en `at` y las siguientes encadenadas tras ella en el sentido del layout, todas ajustadas y sin tapar a nadie.
 * Incluye la posición fijada de los steps de la raíz que aún no tenían una, para que no se muevan.
 */
export function positionsOnInsert(
  oldDocument: WorkflowDocumentDto,
  newDocument: WorkflowDocumentDto,
  layout: LayoutInput,
  ids: readonly string[],
  at: XYPosition,
  options: LayoutOptions = {},
): Record<string, XYPosition> {
  const stored = layout.positions ?? {};
  const pins: Record<string, XYPosition> = {};
  for (const box of layoutDocument(oldDocument, layout, options).steps) if (stored[box.step.id] === undefined) pins[box.step.id] = box.basePosition;
  const after = layoutDocument(newDocument, { ...layout, positions: { ...stored, ...pins } }, options).steps;
  const fresh = new Set(ids);
  const taken: Rect[] = after.filter((b) => !fresh.has(b.step.id)).map((b) => ({ ...b.position, width: b.width, height: b.height }));
  const direction = layoutDirection(layout);
  const result = { ...pins };
  let previous: Rect | null = null;
  for (const id of ids) {
    const box = after.find((b) => b.step.id === id);
    if (!box) continue;
    const desired: XYPosition = previous
      ? direction === 'TB'
        ? { x: previous.x, y: previous.y + previous.height + GRAPH_METRICS.rankSep }
        : { x: previous.x + previous.width + GRAPH_METRICS.rankSep, y: previous.y }
      : { x: at.x - box.width / 2, y: at.y - box.height / 2 };
    const position = placeBox(desired, box, taken, null);
    previous = { ...position, width: box.width, height: box.height };
    taken.push(previous);
    result[id] = position;
  }
  return result;
}
