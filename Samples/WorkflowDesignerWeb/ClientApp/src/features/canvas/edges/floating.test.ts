import { Position } from '@xyflow/react';
import { describe, expect, it } from 'vitest';
import { floatingEnds, floatingSides, sidePoint, type Rect } from './floating';

const box = (x: number, y: number, width = 150, height = 40): Rect => ({ x, y, width, height });

describe('floatingSides', () => {
  it('cajas apiladas: sale por abajo y llega por arriba, o al revés', () => {
    expect(floatingSides(box(0, 0), box(0, 100))).toEqual({ source: Position.Bottom, target: Position.Top });
    expect(floatingSides(box(0, 100), box(0, 0))).toEqual({ source: Position.Top, target: Position.Bottom });
  });

  it('cajas una al lado de la otra: sale por la derecha y llega por la izquierda, o al revés', () => {
    expect(floatingSides(box(0, 0), box(300, 0))).toEqual({ source: Position.Right, target: Position.Left });
    expect(floatingSides(box(300, 0), box(0, 0))).toEqual({ source: Position.Left, target: Position.Right });
  });

  it('en TB manda el eje vertical mientras el destino quede más allá en él, aunque esté muy desplazado en horizontal', () => {
    expect(floatingSides(box(0, 0), box(400, 60))).toEqual({ source: Position.Bottom, target: Position.Top });
    expect(floatingSides(box(400, 60), box(0, 0))).toEqual({ source: Position.Top, target: Position.Bottom });
  });

  it('en LR manda el eje horizontal: derecha → izquierda, o al revés si el destino queda antes', () => {
    expect(floatingSides(box(0, 0), box(300, 90), 'LR')).toEqual({ source: Position.Right, target: Position.Left });
    expect(floatingSides(box(300, 0), box(0, 90), 'LR')).toEqual({ source: Position.Left, target: Position.Right });
  });

  it('solo cuando las cajas se solapan en el eje principal (una arrastrada al lado) sale por el lado transversal más cercano', () => {
    expect(floatingSides(box(0, 0), box(200, 20))).toEqual({ source: Position.Right, target: Position.Left });
    expect(floatingSides(box(200, 20), box(0, 0))).toEqual({ source: Position.Left, target: Position.Right });
    expect(floatingSides(box(0, 0), box(20, 30), 'LR')).toEqual({ source: Position.Bottom, target: Position.Top });
  });

  it('un contenedor grande debajo sigue contando como «debajo»', () => {
    expect(floatingSides(box(0, 0), box(0, 84, 190, 300))).toEqual({ source: Position.Bottom, target: Position.Top });
  });

  it('es estable: en el layout automático la flecha no cambia de lado al variar la anchura de las cajas', () => {
    for (const w of [90, 150, 190, 320]) {
      expect(floatingSides(box(0, 0, 108, 76), box(0, 120, w, 76))).toEqual({ source: Position.Bottom, target: Position.Top });
    }
  });
});

describe('floatingEnds', () => {
  it('toma el punto medio de los lados elegidos, en coordenadas absolutas', () => {
    const ends = floatingEnds(box(10, 20), box(310, 20));
    expect(ends).toEqual({ sourceX: 160, sourceY: 40, sourcePosition: Position.Right, targetX: 310, targetY: 40, targetPosition: Position.Left });
  });

  it('sidePoint da el centro de cada lado', () => {
    const r = box(0, 0, 100, 40);
    expect(sidePoint(r, Position.Top)).toEqual({ x: 50, y: 0 });
    expect(sidePoint(r, Position.Bottom)).toEqual({ x: 50, y: 40 });
    expect(sidePoint(r, Position.Left)).toEqual({ x: 0, y: 20 });
    expect(sidePoint(r, Position.Right)).toEqual({ x: 100, y: 20 });
  });

  it('cambia de lados al mover una caja (la flecha sigue a las cajas)', () => {
    const a = box(0, 0);
    expect(floatingEnds(a, box(0, 150)).sourcePosition).toBe(Position.Bottom);
    expect(floatingEnds(a, box(400, 0)).sourcePosition).toBe(Position.Right);
    expect(floatingEnds(a, box(-400, 0)).sourcePosition).toBe(Position.Left);
    expect(floatingEnds(a, box(0, -150)).sourcePosition).toBe(Position.Top);
  });
});
