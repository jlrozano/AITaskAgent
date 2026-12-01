import { describe, expect, it } from 'vitest';
import type { StepNodeDto, WorkflowDocumentDto, XYPosition } from '../api/types';
import { specs, step } from '../test/documents';
import { documentToGraph, type GraphNode } from './documentToGraph';
import { positionsOnDrop, positionsOnInsert } from './freePlacement';
import { overlaps } from './geometry';
import { GRAPH_METRICS, type LayoutInput } from './layout';

const graphOf = (document: WorkflowDocumentDto, layout: LayoutInput | null = null) => documentToGraph(document, layout, { containerSpecs: specs });
const nodesOf = (document: WorkflowDocumentDto, layout: LayoutInput | null = null) => new Map(graphOf(document, layout).nodes.map((n) => [n.id, n] as const));
const rect = (n: GraphNode) => ({ ...n.position, width: n.width, height: n.height });
const bottom = (n: GraphNode) => n.position.y + n.height;

const group = (id: string, children: StepNodeDto[]) => step(id, 'GroupStep', { containers: { steps: children } });
const noOverlaps = (nodes: Iterable<GraphNode>) => {
  const roots = [...nodes].filter((n) => !n.parentId);
  for (const a of roots) for (const b of roots) if (a !== b) expect(overlaps(rect(a), rect(b)), `${a.id} / ${b.id}`).toBe(false);
};

/** Cuatro cajas colocadas por el usuario: la de arriba, un contenedor, una debajo pegada a él y una lejos. */
const placed = (): { doc: WorkflowDocumentDto; layout: LayoutInput } => ({
  doc: { name: 'p', steps: [step('top'), group('grp', [step('g1'), step('g2'), step('g3')]), step('below'), step('far')] },
  layout: { positions: { top: { x: 0, y: 0 }, grp: { x: 0, y: 140 }, below: { x: 0, y: 200 }, far: { x: 900, y: 700 } } },
});

describe('posiciones guardadas', () => {
  it('se respetan tal cual: la caja se queda donde se soltó', () => {
    const { doc, layout } = placed();
    const nodes = nodesOf(doc, { ...layout, collapsed: ['grp'] });
    expect(nodes.get('top')!.position).toEqual({ x: 0, y: 0 });
    expect(nodes.get('below')!.position).toEqual({ x: 0, y: 200 });
    expect(nodes.get('far')!.position).toEqual({ x: 900, y: 700 });
  });

  it('el orden de las flechas sigue la lista, no la geometría', () => {
    const { doc, layout } = placed();
    const flipped = { positions: { ...layout.positions, top: { x: 0, y: 2000 } } };
    expect(graphOf(doc, flipped).edges.map((e) => e.id)).toEqual(graphOf(doc).edges.map((e) => e.id));
  });

  it('una caja sin posición recibe un hueco libre tras las colocadas, sin mover las demás', () => {
    const { doc, layout } = placed();
    const withNew: WorkflowDocumentDto = { ...doc, steps: [...doc.steps, step('fresh')] };
    const input = { ...layout, collapsed: ['grp'] };
    const nodes = nodesOf(withNew, input);
    for (const id of ['top', 'grp', 'below', 'far']) expect(nodes.get(id)!.position).toEqual(nodesOf(doc, input).get(id)!.position);
    expect(nodes.get('fresh')!.position.y).toBeGreaterThanOrEqual(Math.max(...['top', 'grp', 'below', 'far'].map((id) => bottom(nodes.get(id)!))));
    noOverlaps(nodes.values());
  });

  it('en LR el hueco libre queda a la derecha', () => {
    const { doc, layout } = placed();
    const withNew: WorkflowDocumentDto = { ...doc, steps: [...doc.steps, step('fresh')] };
    const nodes = nodesOf(withNew, { ...layout, direction: 'LR', collapsed: ['grp'] });
    const rightmost = Math.max(...['top', 'grp', 'below', 'far'].map((id) => nodes.get(id)!.position.x + nodes.get(id)!.width));
    expect(nodes.get('fresh')!.position.x).toBeGreaterThanOrEqual(rightmost);
  });

  it('las de un contenedor son relativas a él y no bajan de su cabecera', () => {
    const doc: WorkflowDocumentDto = { name: 'n', steps: [group('grp', [step('g1'), step('g2')])] };
    const nodes = nodesOf(doc, { positions: { grp: { x: 300, y: 300 }, g1: { x: 0, y: 0 }, g2: { x: 200, y: 100 } } });
    expect(nodes.get('grp')!.position).toEqual({ x: 300, y: 300 });
    expect(nodes.get('g1')!.position).toEqual({ x: GRAPH_METRICS.padding, y: GRAPH_METRICS.headerHeight + GRAPH_METRICS.padding });
    expect(nodes.get('g2')!.position).toEqual({ x: 200, y: 100 });
    // El contenedor crece para contenerlas.
    expect(nodes.get('grp')!.width).toBeGreaterThanOrEqual(200 + GRAPH_METRICS.stepWidth + GRAPH_METRICS.padding);
  });
});

describe('desplegar empuja lo que pasa a solaparse y plegar lo devuelve', () => {
  it('en TB: lo de debajo baja, en cascada y sin solapes; lo lejano y lo de arriba no se mueven', () => {
    const { doc, layout } = placed();
    const folded = nodesOf(doc, { ...layout, collapsed: ['grp'] });
    const open = nodesOf(doc, layout);
    expect(open.get('grp')!.height).toBeGreaterThan(folded.get('grp')!.height);
    expect(open.get('below')!.position.y).toBeGreaterThanOrEqual(bottom(open.get('grp')!));
    expect(open.get('below')!.position.y).toBeGreaterThan(folded.get('below')!.position.y);
    expect(open.get('top')!.position).toEqual(folded.get('top')!.position);
    expect(open.get('far')!.position).toEqual({ x: 900, y: 700 });
    noOverlaps(open.values());
    // Plegar deshace el hueco: lo empujado vuelve exactamente a donde el usuario lo dejó.
    expect(nodesOf(doc, { ...layout, collapsed: ['grp'] }).get('below')!.position).toEqual({ x: 0, y: 200 });
  });

  it('en cascada: lo que empuja el empujado también se desplaza', () => {
    const { doc, layout } = placed();
    const chain: WorkflowDocumentDto = { ...doc, steps: [...doc.steps, step('under')] };
    const positions = { ...layout.positions, under: { x: 0, y: 290 } };
    const open = nodesOf(chain, { positions });
    expect(open.get('under')!.position.y).toBeGreaterThanOrEqual(bottom(open.get('below')!));
    noOverlaps(open.values());
    expect(nodesOf(chain, { positions, collapsed: ['grp'] }).get('under')!.position.y).toBe(290);
  });

  it('en LR empuja hacia la derecha, sin tocar el eje transversal, y plegar lo devuelve', () => {
    const doc: WorkflowDocumentDto = { name: 'lr', steps: [group('grp', [step('g1'), step('g2'), step('g3')]), step('next')] };
    const positions = { grp: { x: 0, y: 0 }, next: { x: 250, y: 0 } };
    const folded = nodesOf(doc, { positions, direction: 'LR', collapsed: ['grp'] });
    const open = nodesOf(doc, { positions, direction: 'LR' });
    expect(folded.get('next')!.position).toEqual({ x: 250, y: 0 });
    expect(open.get('grp')!.width).toBeGreaterThan(folded.get('grp')!.width);
    const sw = step('sw', 'SwitchStep', { containers: { cases: { x: [step('x1')], y: [step('y1')] }, default: [] } });
    const lanes = nodesOf({ name: 'l', steps: [sw, step('next')] }, { positions: { sw: { x: 0, y: 0 }, next: { x: 250, y: 0 } }, direction: 'LR' });
    expect(lanes.get('next')!.position.x).toBeGreaterThanOrEqual(lanes.get('sw')!.width);
    expect(lanes.get('next')!.position.y).toBe(0);
    noOverlaps(lanes.values());
  });

  it('un contenedor anidado que se despliega agranda a su padre y empuja a los hermanos de ambos', () => {
    const inner = group('inner', [step('i1'), step('i2')]);
    const outer = group('outer', [step('o1'), inner]);
    const doc: WorkflowDocumentDto = { name: 'n', steps: [outer, step('after')] };
    const positions = { outer: { x: 0, y: 0 }, after: { x: 0, y: 300 }, o1: { x: 14, y: 48 }, inner: { x: 14, y: 140 } };
    const folded = nodesOf(doc, { positions, collapsed: ['inner'] });
    const open = nodesOf(doc, { positions });
    expect(open.get('outer')!.height).toBeGreaterThan(folded.get('outer')!.height);
    expect(open.get('after')!.position.y).toBeGreaterThanOrEqual(bottom(open.get('outer')!));
    expect(folded.get('after')!.position.y).toBe(300);
  });
});

describe('positionsOnDrop', () => {
  const sample = () => {
    const doc: WorkflowDocumentDto = { name: 'd', steps: [step('a'), step('b'), group('grp', [step('g1'), step('g2')])] };
    return { doc, graph: graphOf(doc) };
  };

  it('guarda la posición ajustada de la caja y fija la de los hermanos sin posición; no toca nada más', () => {
    const { graph } = sample();
    const result = positionsOnDrop(graph, {}, 'a', { x: 503, y: 18 })!;
    expect(result.a).toEqual({ x: 500, y: 20 });
    expect(Object.keys(result).sort()).toEqual(['a', 'b', 'grp']);
    expect(result.b).toEqual(graph.nodes.find((n) => n.id === 'b')!.basePosition);
  });

  it('soltar sobre un contenedor desplegado la deja fuera de él, sin taparlo', () => {
    const { graph } = sample();
    const grp = graph.nodes.find((n) => n.id === 'grp')!;
    const result = positionsOnDrop(graph, {}, 'a', { x: grp.position.x + 20, y: grp.position.y + 60 })!;
    expect(overlaps({ ...result.a!, width: 108, height: 80 }, rect(grp))).toBe(false);
  });

  it('soltar donde ya estaba, o un nodo que no existe, no cambia nada', () => {
    const { graph } = sample();
    const stored = { a: { x: 500, y: 20 } };
    const moved = documentToGraph(sample().doc, { positions: stored }, { containerSpecs: specs });
    expect(positionsOnDrop(moved, stored, 'a', { x: 500, y: 20 })).toBeNull();
    expect(positionsOnDrop(graph, {}, 'nope', { x: 0, y: 0 })).toBeNull();
  });
});

describe('positionsOnInsert', () => {
  it('la caja nueva queda centrada en el punto de suelta, sin tapar a nadie, y las demás se fijan donde estaban', () => {
    const doc: WorkflowDocumentDto = { name: 'i', steps: [step('a'), step('b')] };
    const graph = graphOf(doc);
    const next: WorkflowDocumentDto = { ...doc, steps: [...doc.steps, step('n')] };
    const at: XYPosition = { x: 600, y: 400 };
    const positions = positionsOnInsert(doc, next, { positions: {} }, ['n'], at, { containerSpecs: specs });
    expect(positions.n).toEqual({ x: 550, y: 360 });
    expect(positions.a).toEqual(graph.nodes.find((x) => x.id === 'a')!.basePosition);
    const onTop = positionsOnInsert(doc, next, { positions: {} }, ['n'], { x: positions.a!.x + 20, y: positions.a!.y + 20 }, { containerSpecs: specs });
    expect(overlaps({ ...onTop.n!, width: 108, height: 80 }, { ...onTop.a!, width: 108, height: 80 })).toBe(false);
  });

  it('varias cajas (plantilla) se encadenan desde el punto de suelta en el sentido del layout', () => {
    const doc: WorkflowDocumentDto = { name: 'i', steps: [] };
    const next: WorkflowDocumentDto = { ...doc, steps: [step('t1'), step('t2')] };
    const tb = positionsOnInsert(doc, next, { positions: {} }, ['t1', 't2'], { x: 100, y: 100 }, { containerSpecs: specs });
    expect(tb.t2!.y).toBeGreaterThan(tb.t1!.y);
    const lr = positionsOnInsert(doc, next, { positions: {}, direction: 'LR' }, ['t1', 't2'], { x: 100, y: 100 }, { containerSpecs: specs });
    expect(lr.t2!.x).toBeGreaterThan(lr.t1!.x);
  });
});
