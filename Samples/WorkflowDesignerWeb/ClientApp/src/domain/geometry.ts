// Geometría pura de las posiciones libres: solape, empuje en cascada de lo que pasa a solaparse (desplegar un contenedor) y ajuste
// al soltar (rejilla + hueco libre más cercano). Sin React ni xyflow; no conoce documentos ni steps.
import type { XYPosition } from '../api/types';

export interface Rect {
  x: number;
  y: number;
  width: number;
  height: number;
}

/** Sentido del layout: fija el eje en el que se empuja (`TB`: hacia abajo; `LR`: hacia la derecha). */
export type FlowDirection = 'TB' | 'LR';

/** Rejilla de ajuste al soltar (px). */
export const GRID = 10;
/** Separación que deja el empuje respecto a la caja que lo provoca. */
export const PUSH_GAP = 20;
/** Separación que se busca al apartar una caja soltada encima de otra. */
export const DROP_GAP = 16;
/** Separación mínima entre cajas para dar por libre el sitio donde se suelta (que quepa una flecha). */
export const MIN_GAP = 8;

/** ¿Se solapan (con área positiva)? `margin` ensancha la segunda caja. */
export function overlaps(a: Rect, b: Rect, margin = 0): boolean {
  return a.x < b.x + b.width + margin && b.x - margin < a.x + a.width && a.y < b.y + b.height + margin && b.y - margin < a.y + a.height;
}

/**
 * Posiciones tras empujar en cascada lo que se solapa. Las cajas se recorren por su coordenada del eje principal (la de arriba
 * primero): cada una que choca con otra ya fijada se desplaza a continuación de ella, en el eje principal. Es una función pura
 * de las posiciones y los tamaños de ahora: no se guarda nada, así que al plegar un contenedor lo empujado vuelve a donde estaba
 * y nunca se mueve una caja que no choca (p. ej. una que el usuario dejó lejos).
 */
export function pushApart(items: readonly Rect[], direction: FlowDirection): XYPosition[] {
  const main = direction === 'TB' ? 'y' : 'x';
  const size = direction === 'TB' ? 'height' : 'width';
  const cross = direction === 'TB' ? 'x' : 'y';
  const out = items.map((r) => ({ ...r }));
  const order = out.map((_, i) => i).sort((a, b) => out[a]![main] - out[b]![main] || out[a]![cross] - out[b]![cross] || a - b);
  const fixed: Rect[] = [];
  for (const i of order) {
    const r = out[i]!;
    for (;;) {
      const hit = fixed.find((f) => overlaps(r, f));
      if (!hit) break;
      r[main] = hit[main] + hit[size] + PUSH_GAP;
    }
    fixed.push(r);
  }
  return out.map((r) => ({ x: r.x, y: r.y }));
}

/** Ajusta `v` a la rejilla contada desde `origin`. */
export function snapToGrid(v: number, origin = 0, grid = GRID): number {
  return origin + Math.round((v - origin) / grid) * grid;
}

/**
 * Dónde queda una caja de tamaño `size` que se suelta con la esquina en `desired`: ajustada a la rejilla y, si así tapa a algún
 * hermano (o queda a menos de `MIN_GAP`), en el hueco libre más cercano a donde se soltó (pegada a un lado de algún hermano).
 * `origin` es el origen del contenido del padre (una caja dentro de un contenedor no puede quedar bajo su cabecera); null en la raíz.
 */
export function placeBox(desired: XYPosition, size: { width: number; height: number }, siblings: readonly Rect[], origin: XYPosition | null): XYPosition {
  const minX = origin?.x ?? Number.NEGATIVE_INFINITY;
  const minY = origin?.y ?? Number.NEGATIVE_INFINITY;
  const start = { x: Math.max(minX, snapToGrid(desired.x, origin?.x ?? 0)), y: Math.max(minY, snapToGrid(desired.y, origin?.y ?? 0)) };
  const free = (p: XYPosition) => !siblings.some((s) => overlaps({ ...p, ...size }, s, MIN_GAP));
  if (free(start)) return start;
  const xs = [start.x, ...siblings.flatMap((s) => [s.x + s.width + DROP_GAP, s.x - size.width - DROP_GAP])].filter((x) => x >= minX);
  const ys = [start.y, ...siblings.flatMap((s) => [s.y + s.height + DROP_GAP, s.y - size.height - DROP_GAP])].filter((y) => y >= minY);
  let best: XYPosition | null = null;
  let bestDistance = Number.POSITIVE_INFINITY;
  for (const x of xs) {
    for (const y of ys) {
      const distance = (x - start.x) ** 2 + (y - start.y) ** 2;
      if (distance < bestDistance && free({ x, y })) {
        best = { x, y };
        bestDistance = distance;
      }
    }
  }
  // Siempre hay un hueco (a la derecha de todo); el respaldo solo evita un `null` imposible.
  return best ?? { x: Math.max(minX, ...siblings.map((s) => s.x + s.width + DROP_GAP)), y: start.y };
}
