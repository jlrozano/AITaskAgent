// Geometría de las flechas flotantes: el origen y el destino de una arista se calculan por la posición relativa de las dos
// cajas y el sentido del layout, sin que el usuario elija lados. Puro (sin React ni xyflow, salvo el tipo `Position`).
import { Position } from '@xyflow/react';

export interface Rect {
  x: number;
  y: number;
  width: number;
  height: number;
}

export interface FloatingEnds {
  sourceX: number;
  sourceY: number;
  sourcePosition: Position;
  targetX: number;
  targetY: number;
  targetPosition: Position;
}

const centerOf = (r: Rect) => ({ x: r.x + r.width / 2, y: r.y + r.height / 2 });

/** Punto medio del lado `side` de la caja. */
export function sidePoint(r: Rect, side: Position): { x: number; y: number } {
  const c = centerOf(r);
  switch (side) {
    case Position.Top:
      return { x: c.x, y: r.y };
    case Position.Bottom:
      return { x: c.x, y: r.y + r.height };
    case Position.Left:
      return { x: r.x, y: c.y };
    default:
      return { x: r.x + r.width, y: c.y };
  }
}

/** Sentido del layout (el de `LayoutDirection`): fija el eje principal por el que fluyen las flechas. */
export type FlowDirection = 'TB' | 'LR';

/**
 * Lados por los que sale la flecha de `source` y llega a `target`. El layout es automático y las cajas se encadenan siguiendo el
 * eje principal (`TB`: una debajo de otra; `LR`: una a la derecha de otra), así que la flecha usa siempre ese eje mientras la caja
 * de destino quede más allá de la de origen en él (abajo → arriba, o derecha → izquierda; al revés si queda antes). Solo cuando
 * las cajas se solapan en el eje principal (una caja arrastrada junto a la otra) sale por el lado más cercano del eje transversal.
 * Así la flecha no salta de lado mientras se arrastra, y en reposo es estable.
 */
export function floatingSides(source: Rect, target: Rect, direction: FlowDirection = 'TB'): { source: Position; target: Position } {
  const s = centerOf(source);
  const t = centerOf(target);
  if (direction === 'LR') {
    if (target.x >= source.x + source.width) return { source: Position.Right, target: Position.Left };
    if (target.x + target.width <= source.x) return { source: Position.Left, target: Position.Right };
    return t.y >= s.y ? { source: Position.Bottom, target: Position.Top } : { source: Position.Top, target: Position.Bottom };
  }
  if (target.y >= source.y + source.height) return { source: Position.Bottom, target: Position.Top };
  if (target.y + target.height <= source.y) return { source: Position.Top, target: Position.Bottom };
  return t.x >= s.x ? { source: Position.Right, target: Position.Left } : { source: Position.Left, target: Position.Right };
}

/** Extremos de la flecha (coordenadas del lienzo) y lado de cada uno, para dos cajas en coordenadas absolutas. */
export function floatingEnds(source: Rect, target: Rect, direction: FlowDirection = 'TB'): FloatingEnds {
  const sides = floatingSides(source, target, direction);
  const from = sidePoint(source, sides.source);
  const to = sidePoint(target, sides.target);
  return { sourceX: from.x, sourceY: from.y, sourcePosition: sides.source, targetX: to.x, targetY: to.y, targetPosition: sides.target };
}
