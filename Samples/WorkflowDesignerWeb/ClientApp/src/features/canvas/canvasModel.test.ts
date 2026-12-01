import { describe, expect, it } from 'vitest';
import { documentToGraph } from '../../domain';
import { specs } from '../../test/documents';
import { issuesByStep, toFlowEdges, toFlowNodes, type CanvasDecorations, type CanvasStepNode } from './canvasModel';
import { canvasDocument } from './test/fixtures';

const graph = documentToGraph(canvasDocument(), null, { containerSpecs: specs });

const deco = (extra: Partial<CanvasDecorations> = {}): CanvasDecorations => ({
  selection: null,
  selectedEdge: null,
  categoryOf: (tag) => (tag === 'ScriptStep' ? 'script' : tag === 'LlmStep' ? 'llm' : 'flow'),
  stepStates: {},
  issues: new Map(),
  drag: null,
  dropTarget: null,
  ...extra,
});

const byId = (nodes: ReturnType<typeof toFlowNodes>, id: string) => nodes.find((n) => n.id === id)!;

describe('canvasModel', () => {
  it('convierte steps, contenedores y calles con sus tipos, rol y etiqueta', () => {
    const nodes = toFlowNodes(graph, deco());
    expect(byId(nodes, 'a')).toMatchObject({ type: 'step', ariaRole: 'button', ariaLabel: 'a', selected: false });
    expect(byId(nodes, 'grp')).toMatchObject({ type: 'container', width: graph.nodes.find((n) => n.id === 'grp')!.width });
    expect(byId(nodes, 'sw/cases/x')).toMatchObject({ type: 'lane', ariaRole: 'group', ariaLabel: 'cases: x', focusable: false });
    expect(byId(nodes, 'g1')).toMatchObject({ parentId: 'grp' });
    // Sin extent: un step tiene que poder sacarse de su contenedor.
    expect(nodes.every((n) => n.extent === undefined)).toBe(true);
  });

  it('pinta categoría, selección, avisos y estado de ejecución', () => {
    const nodes = toFlowNodes(
      graph,
      deco({
        selection: 'b',
        stepStates: { b: { state: 'failed', error: 'boom', durationMs: 12 } },
        issues: issuesByStep([{ message: 'Mal', stepId: 'b' }, { message: 'Sin step' }]),
        dropTarget: 'grp',
      }),
    );
    const b = byId(nodes, 'b') as CanvasStepNode;
    expect(b.selected).toBe(true);
    expect(b.data).toMatchObject({ category: 'script', issues: ['Mal'], run: { state: 'failed' } });
    expect(b.domAttributes).toEqual({ 'data-run-state': 'failed' });
    expect(byId(nodes, 'a').domAttributes).toEqual({ 'data-run-state': 'idle' });
    expect(byId(nodes, 'grp').data.dropTarget).toBe(true);
  });

  it('el arrastre en curso sustituye la posición del nodo arrastrado', () => {
    const nodes = toFlowNodes(graph, deco({ drag: { id: 'g1', position: { x: 999, y: 5 } } }));
    expect(byId(nodes, 'g1').position).toEqual({ x: 999, y: 5 });
    expect(byId(nodes, 'g2').position).toEqual(graph.nodes.find((n) => n.id === 'g2')!.position);
  });

  it('aristas de secuencia en la raíz y en los contenedores: seleccionables, nunca borrables', () => {
    const edges = toFlowEdges(graph, { selectedEdge: 'seq:a->b' });
    expect(edges.map((e) => e.id)).toEqual(expect.arrayContaining(['seq:a->b', 'seq:b->grp', 'seq:grp->sw', 'seq:g1->g2']));
    expect(edges.find((e) => e.id === 'seq:a->b')).toMatchObject({ type: 'sequence', selectable: true, focusable: true, selected: true, deletable: false });
    expect(edges.find((e) => e.id === 'seq:g1->g2')).toMatchObject({ selected: false, deletable: false, ariaLabel: 'g1 y después g2' });
  });
});

describe('canvasModel: rango de selección', () => {
  it('los steps del rango se pintan seleccionados además de la selección', () => {
    const nodes = toFlowNodes(graph, deco({ selection: 'a', range: ['a', 'b'] }));
    expect(nodes.filter((n) => n.selected).map((n) => n.id)).toEqual(['a', 'b']);
    expect(toFlowNodes(graph, deco({ selection: 'a' })).filter((n) => n.selected).map((n) => n.id)).toEqual(['a']);
  });
});
