import { describe, expect, it } from 'vitest';
import { sampleDocument, specs } from '../test/documents';
import { documentToGraph } from './documentToGraph';
import { absoluteBoxes, dropTargetAt, insertionPointFor, resolvePaletteDrop } from './placement';

const doc = sampleDocument();
const graph = documentToGraph(doc, null, { containerSpecs: specs });
const boxes = absoluteBoxes(graph);
const center = (id: string) => {
  const b = boxes.get(id)!;
  return { x: b.x + b.width / 2, y: b.y + b.height / 2 };
};

describe('placement', () => {
  it('suma las posiciones de los padres', () => {
    const loop = boxes.get('loop')!;
    const l1 = graph.nodes.find((n) => n.id === 'l1')!;
    expect(boxes.get('l1')).toMatchObject({ x: loop.x + l1.position.x, y: loop.y + l1.position.y });
  });

  it('elige el hueco más profundo bajo el punto, o el primer nivel', () => {
    expect(dropTargetAt(graph, center('l1')).slot).toEqual({ stepId: 'loop', container: 'steps' });
    expect(dropTargetAt(graph, center('x1')).slot).toEqual({ stepId: 'sw', container: 'cases', key: 'x' });
    expect(dropTargetAt(graph, center('a'))).toMatchObject({ slot: null, hostId: null });
    expect(dropTargetAt(graph, { x: -5000, y: -5000 }).slot).toBeNull();
  });

  it('el destino de un punto es el hueco más profundo; el índice ya no se calcula (siempre al final)', () => {
    const l1 = boxes.get('l1')!;
    expect(dropTargetAt(graph, { x: l1.x + 5, y: l1.y + l1.height + 2 })).toEqual({ slot: { stepId: 'loop', container: 'steps' }, hostId: 'loop' });
    expect(dropTargetAt(graph, center('d1')).hostId).toBe('sw/default');
  });

  it('un contenedor plegado no aloja: lo soltado encima cae al nivel donde está', () => {
    const folded = documentToGraph(doc, { collapsed: ['loop'] }, { containerSpecs: specs });
    const loop = absoluteBoxes(folded).get('loop')!;
    expect(dropTargetAt(folded, { x: loop.x + 10, y: loop.y + 10 })).toEqual({ slot: null, hostId: null });
  });

  it('lo que llega de la paleta entra en el hueco bajo el cursor, sin posición (el layout es automático)', () => {
    const loop = boxes.get('loop')!;
    expect(resolvePaletteDrop(graph, { x: loop.x + 20, y: loop.y + 20 })).toEqual({ slot: { stepId: 'loop', container: 'steps' } });
    expect(resolvePaletteDrop(graph, { x: -1000, y: -1000 })).toEqual({ slot: null });
  });

  it('añade al primer hueco del contenedor seleccionado; si no, al primer nivel tras el seleccionado o al final', () => {
    expect(insertionPointFor(doc, 'sw', specs)).toEqual({ slot: { stepId: 'sw', container: 'cases', key: 'x' } });
    expect(insertionPointFor(doc, 'loop', specs)).toEqual({ slot: { stepId: 'loop', container: 'steps' } });
    expect(insertionPointFor(doc, 'a', specs)).toEqual({ slot: null, index: 1, after: 'a' });
    // Un step anidado simple: hermano suyo, justo detrás, dentro de su contenedor.
    expect(insertionPointFor(doc, 'l1', specs)).toEqual({ slot: { stepId: 'loop', container: 'steps' }, index: 1, after: 'l1' });
    expect(insertionPointFor(doc, 'x1', specs)).toEqual({ slot: { stepId: 'sw', container: 'cases', key: 'x' }, index: 1, after: 'x1' });
    expect(insertionPointFor(doc, 'd1', specs)).toEqual({ slot: { stepId: 'sw', container: 'default' }, index: 1, after: 'd1' });
    expect(insertionPointFor(doc, null, specs)).toEqual({ slot: null });
  });
});
