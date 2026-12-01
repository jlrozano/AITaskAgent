import { act, waitFor } from '@testing-library/react';
import { describe, expect, it } from 'vitest';
import type { NodeChange } from '@xyflow/react';
import type { XYPosition } from '../../api/types';
import { documentToGraph, GRAPH_METRICS } from '../../domain';
import { useWorkflow } from '../../state';
import { specs } from '../../test/documents';
import type { CanvasNode } from './canvasModel';
import { canvasDocument } from './test/fixtures';
import { renderInCanvasProviders } from './test/renderCanvas';
import { useNodeDrag } from './useNodeDrag';

const moved = (id: string, x: number, y: number, dragging = true): NodeChange<CanvasNode> => ({ type: 'position', id, position: { x, y }, dragging });

async function setup() {
  const drags: unknown[] = [];
  const view = renderInCanvasProviders(
    () => {
      const workflow = useWorkflow();
      const graph = documentToGraph(workflow.document, workflow.layout, { containerSpecs: specs });
      const drag = useNodeDrag(graph, (d) => drags.push(d));
      return { workflow, graph, drag, drags };
    },
    { document: canvasDocument() },
  );
  // El cargador no monta el hijo hasta que el documento está cargado.
  await waitFor(() => expect(view.result.current).not.toBeNull());
  return view;
}

const dropAt = (result: { current: Awaited<ReturnType<typeof setup>>['result']['current'] }, id: string, p: XYPosition) => {
  act(() => {
    result.current.drag.onNodeDragStart({} as MouseEvent, { id } as CanvasNode, []);
    result.current.drag.onPositionChanges([moved(id, p.x, p.y)]);
  });
  act(() => {
    result.current.drag.onNodeDragStop({} as MouseEvent, { id } as CanvasNode, []);
  });
};

describe('useNodeDrag: la caja se queda donde se suelta, sin cambiar el orden', () => {
  it('guarda solo la posición (ajustada a la rejilla) y no toca el documento; las demás cajas quedan fijadas donde estaban', async () => {
    const { result } = await setup();
    const before = result.current.workflow.document;
    const orderBefore = before.steps.map((s) => s.id);
    const auto = Object.fromEntries(result.current.graph.nodes.filter((n) => !n.parentId).map((n) => [n.id, n.position]));
    dropAt(result, 'a', { x: 403, y: 197 });
    const { document, layout } = result.current.workflow;
    expect(document).toBe(before);
    expect(document.steps.map((s) => s.id)).toEqual(orderBefore);
    expect(layout.positions.a).toEqual({ x: 400, y: 200 });
    expect(layout.positions.b).toEqual(auto.b);
    expect(layout.positions.sw).toEqual(auto.sw);
    // Las demás se quedan donde estaban en el lienzo.
    const nodes = new Map(result.current.graph.nodes.map((n) => [n.id, n]));
    expect(nodes.get('b')!.position).toEqual(auto.b);
    expect(nodes.get('a')!.position).toEqual({ x: 400, y: 200 });
  });

  it('es un solo paso de deshacer', async () => {
    const { result } = await setup();
    dropAt(result, 'a', { x: 400, y: 200 });
    expect(result.current.workflow.layout.positions.a).toBeDefined();
    act(() => result.current.workflow.actions.undo());
    expect(result.current.workflow.layout.positions).toEqual({});
    expect(result.current.workflow.canUndo).toBe(false);
  });

  it('soltar sobre otra caja la aparta al hueco libre más cercano y no la mete en un contenedor', async () => {
    const { result } = await setup();
    const grp = result.current.graph.nodes.find((n) => n.id === 'grp')!;
    dropAt(result, 'a', { x: grp.position.x + 30, y: grp.position.y + 30 });
    const a = result.current.graph.nodes.find((n) => n.id === 'a')!;
    expect(result.current.workflow.document.steps.map((s) => s.id)).toEqual(['a', 'b', 'grp', 'sw']);
    expect(a.parentId).toBeUndefined();
    const grpNow = result.current.graph.nodes.find((n) => n.id === 'grp')!;
    const overlap = a.position.x < grpNow.position.x + grpNow.width && grpNow.position.x < a.position.x + a.width && a.position.y < grpNow.position.y + grpNow.height && grpNow.position.y < a.position.y + a.height;
    expect(overlap).toBe(false);
  });

  it('un clic (sin mover) no cambia nada', async () => {
    const { result } = await setup();
    const layout = result.current.workflow.layout;
    act(() => {
      result.current.drag.onNodeDragStart({} as MouseEvent, { id: 'a' } as CanvasNode, []);
      result.current.drag.onNodeDragStop({} as MouseEvent, { id: 'a' } as CanvasNode, []);
    });
    expect(result.current.workflow.layout).toBe(layout);
  });

  it('solo sigue al cursor la caja agarrada y al soltar el override se descarta', async () => {
    const { result } = await setup();
    act(() => {
      result.current.drag.onNodeDragStart({} as MouseEvent, { id: 'a' } as CanvasNode, []);
      result.current.drag.onPositionChanges([moved('a', 40, 90), moved('b', 1, 1)]);
    });
    expect(result.current.drags).toEqual([{ id: 'a', position: { x: 40, y: 90 } }]);
    act(() => result.current.drag.onNodeDragStop({} as MouseEvent, { id: 'a' } as CanvasNode, []));
    expect(result.current.drags.at(-1)).toBeNull();
  });

  it('una caja dentro de un contenedor no baja de su cabecera y el contenedor crece con ella', async () => {
    const { result } = await setup();
    const before = result.current.graph.nodes.find((n) => n.id === 'grp')!;
    dropAt(result, 'g1', { x: 0, y: 0 });
    const g1 = result.current.graph.nodes.find((n) => n.id === 'g1')!;
    expect(g1.position.x).toBeGreaterThanOrEqual(GRAPH_METRICS.padding);
    expect(g1.position.y).toBeGreaterThanOrEqual(GRAPH_METRICS.headerHeight + GRAPH_METRICS.padding);
    dropAt(result, 'g1', { x: 600, y: 300 });
    expect(result.current.graph.nodes.find((n) => n.id === 'grp')!.width).toBeGreaterThan(before.width);
    expect(result.current.graph.nodes.find((n) => n.id === 'g1')!.parentId).toBe('grp');
  });
});
