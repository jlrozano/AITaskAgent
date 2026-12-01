import { describe, expect, it } from 'vitest';
import { DROP_GAP, MIN_GAP, overlaps, placeBox, pushApart, snapToGrid, type Rect } from './geometry';

const box = (x: number, y: number, width = 100, height = 60): Rect => ({ x, y, width, height });

describe('pushApart', () => {
  it('no mueve nada si no hay solapes (ni lo que está lejos ni lo que se toca)', () => {
    const items = [box(0, 0), box(0, 60), box(900, 5), box(-300, -300)];
    expect(pushApart(items, 'TB')).toEqual(items.map(({ x, y }) => ({ x, y })));
  });

  it('empuja hacia abajo en TB, en cascada y sin solapes', () => {
    const items = [box(0, 0, 100, 200), box(0, 100), box(0, 130), box(0, 400)];
    const out = pushApart(items, 'TB');
    const rects = out.map((p, i) => ({ ...p, width: items[i]!.width, height: items[i]!.height }));
    for (let i = 0; i < rects.length; i++) for (let j = i + 1; j < rects.length; j++) expect(overlaps(rects[i]!, rects[j]!)).toBe(false);
    expect(out[0]).toEqual({ x: 0, y: 0 });
    expect(out[1]!.y).toBeGreaterThanOrEqual(200);
    expect(out[2]!.y).toBeGreaterThanOrEqual(out[1]!.y + 60);
    expect(out[3]!.y).toBeGreaterThanOrEqual(400);
  });

  it('empuja hacia la derecha en LR', () => {
    const out = pushApart([box(0, 0, 300, 60), box(100, 0)], 'LR');
    expect(out[0]).toEqual({ x: 0, y: 0 });
    expect(out[1]!.x).toBeGreaterThanOrEqual(300);
    expect(out[1]!.y).toBe(0);
  });

  it('una caja lejos de la cascada no se mueve', () => {
    const out = pushApart([box(0, 0, 100, 500), box(0, 100), box(1000, 100)], 'TB');
    expect(out[2]).toEqual({ x: 1000, y: 100 });
  });
});

describe('placeBox', () => {
  it('ajusta a la rejilla contada desde el origen del contenido', () => {
    expect(snapToGrid(43, 0)).toBe(40);
    expect(snapToGrid(43, 14)).toBe(44);
    expect(placeBox({ x: 43, y: 97 }, { width: 100, height: 60 }, [], null)).toEqual({ x: 40, y: 100 });
    expect(placeBox({ x: 0, y: 0 }, { width: 100, height: 60 }, [], { x: 14, y: 48 })).toEqual({ x: 14, y: 48 });
  });

  it('si taparía a un hermano, va al hueco libre más cercano (no al otro extremo) y no lo tapa', () => {
    const sibling = box(0, 0, 200, 200);
    const p = placeBox({ x: 150, y: 20 }, { width: 100, height: 60 }, [sibling], null);
    expect(overlaps({ ...p, width: 100, height: 60 }, sibling, MIN_GAP)).toBe(false);
    expect(Math.hypot(p.x - 150, p.y - 20)).toBeLessThan(150);
    expect(p).toEqual({ x: 200 + DROP_GAP, y: 20 });
  });

  it('nunca queda bajo la cabecera del contenedor aunque el hueco más cercano esté arriba', () => {
    const origin = { x: 14, y: 48 };
    const p = placeBox({ x: 20, y: 60 }, { width: 100, height: 60 }, [box(14, 48)], origin);
    expect(p.x).toBeGreaterThanOrEqual(14);
    expect(p.y).toBeGreaterThanOrEqual(48);
    expect(overlaps({ ...p, width: 100, height: 60 }, box(14, 48), MIN_GAP)).toBe(false);
  });

  it('entre varios hermanos encuentra un hueco libre', () => {
    const siblings = [box(0, 0), box(116, 0), box(0, 76), box(116, 76)];
    const p = placeBox({ x: 50, y: 40 }, { width: 100, height: 60 }, siblings, null);
    for (const s of siblings) expect(overlaps({ ...p, width: 100, height: 60 }, s, MIN_GAP)).toBe(false);
  });
});
