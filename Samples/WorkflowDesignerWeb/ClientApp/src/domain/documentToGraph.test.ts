import { describe, expect, it } from 'vitest';
import type { WorkflowLayoutDto } from '../api/types';
import { sampleDocument, specs, step } from '../test/documents';
import { documentToGraph, laneNodeId, type GraphNode } from './documentToGraph';
import { GRAPH_METRICS } from './layout';

const byId = (nodes: GraphNode[]) => new Map(nodes.map((n) => [n.id, n]));

describe('documentToGraph', () => {
  const graph = documentToGraph(sampleDocument(), null, { containerSpecs: specs });
  const nodes = byId(graph.nodes);

  it('emite los padres antes que los hijos', () => {
    const order = graph.nodes.map((n) => n.id);
    for (const node of graph.nodes) {
      if (node.parentId) expect(order.indexOf(node.parentId)).toBeLessThan(order.indexOf(node.id));
    }
  });

  it('un contenedor con una sola lista aloja a sus hijos directamente', () => {
    expect(nodes.get('loop')!.type).toBe('container');
    expect(nodes.get('l1')).toMatchObject({ parentId: 'loop', extent: 'parent', type: 'step' });
    expect(nodes.get('a')!.parentId).toBeUndefined();
  });

  it('un contenedor con mapa o varios huecos usa calles', () => {
    const laneX = laneNodeId({ stepId: 'sw', container: 'cases', key: 'x' });
    expect(laneX).toBe('sw/cases/x');
    expect(nodes.get(laneX)).toMatchObject({ type: 'lane', parentId: 'sw', draggable: false, data: { label: 'cases: x' } });
    expect(nodes.get('sw/default')).toMatchObject({ type: 'lane', parentId: 'sw' });
    expect(nodes.get('x1')!.parentId).toBe(laneX);
    expect(nodes.get('d1')!.parentId).toBe('sw/default');
  });

  it('aristas de secuencia derivadas del orden: raíz y contenedores; dependsOn heredado no se dibuja', () => {
    const edges = graph.edges.map((e) => [e.id, e.data.kind, e.source, e.target, e.deletable]);
    expect(edges).toEqual(
      expect.arrayContaining([
        ['seq:a->b', 'sequence', 'a', 'b', false],
        ['seq:b->loop', 'sequence', 'b', 'loop', false],
        ['seq:loop->sw', 'sequence', 'loop', 'sw', false],
        ['seq:l1->l2', 'sequence', 'l1', 'l2', false],
      ]),
    );
    expect(graph.edges).toHaveLength(4);
    // Reordenar la raíz cambia las aristas aunque haya dependsOn: mandan la lista.
    const doc = sampleDocument();
    const reordered = documentToGraph({ ...doc, steps: [doc.steps[1]!, doc.steps[0]!, ...doc.steps.slice(2)] }, null, { containerSpecs: specs });
    const ids = reordered.edges.map((e) => e.id);
    expect(ids).toEqual(expect.arrayContaining(['seq:b->a', 'seq:a->loop']));
    expect(ids).not.toContain('seq:a->b');
  });

  it('las ramas de un ParallelStep no se encadenan', () => {
    const doc = { name: 'p', steps: [step('par', 'ParallelStep', { containers: { branches: [step('t1'), step('t2')] } })] };
    const g = documentToGraph(doc, null, { containerSpecs: specs });
    expect(g.edges).toEqual([]);
    const [t1, t2] = [g.nodes.find((n) => n.id === 't1')!, g.nodes.find((n) => n.id === 't2')!];
    expect(t1.position.y).toBe(t2.position.y);
  });

  it('el contenedor envuelve a sus hijos', () => {
    const loop = nodes.get('loop')!;
    for (const id of ['l1', 'l2']) {
      const child = nodes.get(id)!;
      expect(child.position.x).toBeGreaterThanOrEqual(GRAPH_METRICS.padding);
      expect(child.position.y).toBeGreaterThanOrEqual(GRAPH_METRICS.headerHeight);
      expect(child.position.x + child.width).toBeLessThanOrEqual(loop.width);
      expect(child.position.y + child.height).toBeLessThanOrEqual(loop.height);
    }
  });

  it('un contenedor plegado no emite hijos ni sus aristas', () => {
    const layout: Pick<WorkflowLayoutDto, 'collapsed'> = { collapsed: ['loop'] };
    const g = documentToGraph(sampleDocument(), layout, { containerSpecs: specs });
    expect(g.nodes.find((n) => n.id === 'l1')).toBeUndefined();
    expect(g.edges.some((e) => ['l1', 'l2'].includes(e.source) || ['l1', 'l2'].includes(e.target))).toBe(false);
    expect(g.nodes.find((n) => n.id === 'loop')).toMatchObject({ data: { collapsed: true, childCount: 2 }, width: GRAPH_METRICS.containerMinWidth, height: GRAPH_METRICS.collapsedHeight });
  });

  it('un hueco del catálogo que el step aún no tiene aparece vacío', () => {
    const g = documentToGraph({ name: 'g', steps: [step('grp', 'GroupStep')] }, null, { containerSpecs: specs });
    expect(g.nodes[0]).toMatchObject({ type: 'container', data: { slots: [{ stepId: 'grp', container: 'steps' }] } });
  });
});

describe('layout', () => {
  const pos = (g: ReturnType<typeof documentToGraph>) => Object.fromEntries(g.nodes.map((n) => [n.id, n.position]));

  it('coloca con dagre de arriba abajo siguiendo el orden de la lista', () => {
    const positions = pos(documentToGraph(sampleDocument(), null, { containerSpecs: specs }));
    expect(positions.a!.y).toBeLessThan(positions.b!.y);
    expect(positions.b!.y).toBeLessThan(positions.loop!.y);
    expect(positions.l1!.y).toBeLessThan(positions.l2!.y);
  });

  it('las posiciones guardadas se respetan (relativas al padre) y las demás cajas se quedan donde dagre las puso', () => {
    const saved = { version: 1, positions: { a: { x: 500, y: 10 }, l1: { x: 40, y: 90 } }, collapsed: [] } as WorkflowLayoutDto;
    const auto = documentToGraph(sampleDocument(), null, { containerSpecs: specs });
    const graph = documentToGraph(sampleDocument(), saved, { containerSpecs: specs });
    const node = (g: typeof graph, id: string) => g.nodes.find((n) => n.id === id)!;
    expect(node(graph, 'a').position).toEqual({ x: 500, y: 10 });
    expect(node(graph, 'l1').position).toEqual({ x: 40, y: 90 });
    expect(node(graph, 'l1').parentId).toBe('loop');
    // Las flechas siguen el orden de la lista, no la geometría.
    expect(graph.edges.map((e) => e.id)).toEqual(auto.edges.map((e) => e.id));
  });
});
