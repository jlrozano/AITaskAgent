import { describe, expect, it } from 'vitest';
import type { StepNodeDto, WorkflowDocumentDto, WorkflowLayoutDto } from '../api/types';
import { specs, step } from '../test/documents';
import { documentToGraph, type GraphNode } from './documentToGraph';
import { GRAPH_METRICS } from './layout';

type L = Pick<WorkflowLayoutDto, 'collapsed' | 'direction'>;
const nodesOf = (document: WorkflowDocumentDto, layout: L | null = null) =>
  new Map(documentToGraph(document, layout, { containerSpecs: specs }).nodes.map((n) => [n.id, n] as const));
const bottom = (n: GraphNode) => n.position.y + n.height;

/** top → grp{ g1, g2, g3 } → below: un contenedor con un step debajo (y otro encima). */
const withBelow = (): WorkflowDocumentDto => ({
  name: 'fold',
  steps: [step('top'), step('grp', 'GroupStep', { containers: { steps: [step('g1'), step('g2'), step('g3')] } }), step('below'), step('last')],
});

describe('layout siempre automático: el tamaño de un contenedor se propaga', () => {
  it('desplegar el contenedor baja lo que tiene debajo; plegarlo lo vuelve a subir', () => {
    const doc = withBelow();
    const folded = nodesOf(doc, { collapsed: ['grp'] });
    const open = nodesOf(doc);

    // Plegado: solo su cabecera; lo de debajo queda justo después.
    expect(folded.get('grp')!.height).toBe(GRAPH_METRICS.collapsedHeight);
    expect(folded.get('below')!.position.y).toBe(bottom(folded.get('grp')!) + GRAPH_METRICS.rankSep);

    // Desplegado: crece y desplaza al de abajo y a todo lo que le sigue, sin taparlos.
    expect(open.get('grp')!.height).toBeGreaterThan(folded.get('grp')!.height);
    const grow = open.get('grp')!.height - folded.get('grp')!.height;
    expect(open.get('below')!.position.y).toBe(folded.get('below')!.position.y + grow);
    expect(open.get('last')!.position.y).toBe(folded.get('last')!.position.y + grow);
    expect(open.get('below')!.position.y).toBeGreaterThanOrEqual(bottom(open.get('grp')!) + GRAPH_METRICS.rankSep);
    // Lo de arriba no se mueve.
    expect(open.get('top')!.position).toEqual(folded.get('top')!.position);

    // Volver a plegar deja exactamente el layout anterior (el layout no guarda historia).
    expect(nodesOf(doc, { collapsed: ['grp'] }).get('below')!.position).toEqual(folded.get('below')!.position);
  });

  it('en LR el efecto es hacia la derecha', () => {
    const doc = withBelow();
    const folded = nodesOf(doc, { collapsed: ['grp'], direction: 'LR' });
    const open = nodesOf(doc, { direction: 'LR' });
    const grow = open.get('grp')!.width - folded.get('grp')!.width;
    expect(grow).toBeGreaterThan(0);
    expect(open.get('below')!.position.x).toBe(folded.get('below')!.position.x + grow);
    const mid = (n: GraphNode) => n.position.y + n.height / 2;
    expect(mid(open.get('below')!)).toBe(mid(open.get('grp')!));
  });

  it('un contenedor anidado que se despliega agranda a su padre y desplaza a los hermanos de ambos', () => {
    const inner = step('inner', 'GroupStep', { containers: { steps: [step('i1'), step('i2')] } });
    const outer = step('outer', 'GroupStep', { containers: { steps: [step('o1'), inner, step('o2')] } });
    const doc: WorkflowDocumentDto = { name: 'n', steps: [outer, step('after')] };
    const folded = nodesOf(doc, { collapsed: ['inner'] });
    const open = nodesOf(doc);
    const grow = open.get('inner')!.height - folded.get('inner')!.height;
    expect(grow).toBeGreaterThan(0);
    expect(open.get('o2')!.position.y).toBe(folded.get('o2')!.position.y + grow);
    expect(open.get('outer')!.height).toBe(folded.get('outer')!.height + grow);
    expect(open.get('after')!.position.y).toBe(folded.get('after')!.position.y + grow);
  });

  it('ningún hermano se solapa con otro, con contenedores abiertos o plegados', () => {
    const doc = withBelow();
    for (const layout of [null, { collapsed: ['grp'] }, { direction: 'LR' as const }]) {
      const nodes = nodesOf(doc, layout);
      const roots = [...nodes.values()].filter((n) => !n.parentId);
      for (const a of roots) {
        for (const b of roots) {
          if (a === b) continue;
          const apart = a.position.x + a.width <= b.position.x || b.position.x + b.width <= a.position.x || bottom(a) <= b.position.y || bottom(b) <= a.position.y;
          expect(apart, `${a.id} / ${b.id}`).toBe(true);
        }
      }
    }
  });

  it('el layout depende solo del documento, de los plegados y de la dirección', () => {
    const doc = withBelow();
    const again = nodesOf(structuredClone(doc));
    expect([...nodesOf(doc).values()].map((n) => [n.id, n.position])).toEqual([...again.values()].map((n) => [n.id, n.position]));
  });

  it('añadir, mover y borrar steps recoloca todo (no queda nada «en su sitio» de antes)', () => {
    const base = withBelow();
    const before = nodesOf(base);
    const added: WorkflowDocumentDto = { ...base, steps: [step('new'), ...base.steps] };
    const after = nodesOf(added);
    expect(after.get('new')!.position.y).toBeLessThan(after.get('top')!.position.y);
    expect(after.get('top')!.position.y).toBeGreaterThan(before.get('top')!.position.y);
    const removed: WorkflowDocumentDto = { ...base, steps: base.steps.filter((s: StepNodeDto) => s.id !== 'top') };
    expect(nodesOf(removed).get('grp')!.position.y).toBeLessThan(before.get('grp')!.position.y);
  });
});
