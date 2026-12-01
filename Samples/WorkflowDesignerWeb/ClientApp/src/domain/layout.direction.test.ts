import { describe, expect, it } from 'vitest';
import type { WorkflowDocumentDto, WorkflowLayoutDto } from '../api/types';
import { sampleDocument, specs, step } from '../test/documents';
import { documentToGraph } from './documentToGraph';
import { GRAPH_METRICS, emptyLayout, layoutDirection, layoutDocument } from './layout';

const doc = sampleDocument();
const linear = { name: 'l', steps: [step('a'), step('b'), step('c')] };

/** Posiciones relativas de todos los nodos del grafo calculado (el layout ya no se guarda, se deriva). */
const positionsOf = (document: WorkflowDocumentDto, layout: Pick<WorkflowLayoutDto, 'collapsed' | 'direction'> | null = null) =>
  Object.fromEntries(documentToGraph(document, layout, { containerSpecs: specs }).nodes.map((n) => [n.id, n.position]));

describe('tamaños de las cajas compactas', () => {
  it('un step simple es una caja casi cuadrada (icono arriba, nombre debajo)', () => {
    const { stepWidth, stepHeight } = GRAPH_METRICS;
    expect(stepWidth).toBeLessThanOrEqual(120);
    expect(stepHeight).toBeGreaterThanOrEqual(64);
    expect(stepWidth / stepHeight).toBeLessThan(1.6);
    const [a] = layoutDocument({ name: 'x', steps: [step('a')] }, null).steps;
    expect([a!.width, a!.height]).toEqual([stepWidth, stepHeight]);
  });

  it('un contenedor se adapta a sus hijos y tiene un ancho mínimo; plegado es solo su cabecera', () => {
    const open = layoutDocument(doc, null, { containerSpecs: specs }).steps.find((b) => b.step.id === 'loop')!;
    const child = open.children[0]!;
    expect(open.width).toBeGreaterThanOrEqual(GRAPH_METRICS.containerMinWidth);
    expect(open.width).toBeGreaterThanOrEqual(child.position.x + child.width + GRAPH_METRICS.padding);
    expect(child.position.y).toBe(GRAPH_METRICS.headerHeight + GRAPH_METRICS.padding);
    expect(open.height).toBeGreaterThan(GRAPH_METRICS.collapsedHeight);
    const folded = layoutDocument(doc, { collapsed: ['loop'] }, { containerSpecs: specs }).steps.find((b) => b.step.id === 'loop')!;
    expect([folded.width, folded.height]).toEqual([GRAPH_METRICS.containerMinWidth, GRAPH_METRICS.collapsedHeight]);
  });
});

describe('dirección del layout automático', () => {
  it('sin dirección guardada es TB; solo LR se toma literalmente', () => {
    expect(layoutDirection(null)).toBe('TB');
    expect(layoutDirection(emptyLayout())).toBe('TB');
    expect(layoutDirection({ direction: 'LR' })).toBe('LR');
  });

  it('por defecto va de arriba abajo', () => {
    const p = positionsOf(linear);
    expect(p.a!.x).toBe(p.b!.x);
    expect(p.a!.y).toBeLessThan(p.b!.y);
    expect(p.b!.y).toBeLessThan(p.c!.y);
    expect(p.b!.y - p.a!.y).toBe(GRAPH_METRICS.stepHeight + GRAPH_METRICS.rankSep);
  });

  it('con direction LR los steps avanzan hacia la derecha en una misma fila', () => {
    const p = positionsOf(linear, { direction: 'LR' });
    expect(p.a!.y).toBe(p.b!.y);
    expect(p.b!.y).toBe(p.c!.y);
    expect(p.b!.x - p.a!.x).toBe(GRAPH_METRICS.stepWidth + GRAPH_METRICS.rankSep);
  });

  it('LR también ordena de izquierda a derecha el interior de los contenedores', () => {
    const p = positionsOf(doc, { direction: 'LR' });
    expect(p.l1!.y).toBe(p.l2!.y);
    expect(p.l1!.x).toBeLessThan(p.l2!.x);
    expect(p.a!.x).toBeLessThan(p.b!.x);
  });

  it('las aristas llevan la dirección del layout (las flechas la usan para elegir lados)', () => {
    expect(documentToGraph(linear, null).edges[0]!.data.direction).toBe('TB');
    expect(documentToGraph(linear, { direction: 'LR' }).edges[0]!.data.direction).toBe('LR');
  });
});
