import { act, waitFor } from '@testing-library/react';
import { useState, type KeyboardEvent } from 'react';
import { describe, expect, it } from 'vitest';
import { findStep } from '../../domain';
import { useWorkflow } from '../../state';
import { canvasDocument } from './test/fixtures';
import { renderInCanvasProviders } from './test/renderCanvas';
import { useCanvasHandlers } from './useCanvasHandlers';
import { useCanvasModel } from './useCanvasModel';

function useSubject() {
  const [selectedEdge, setSelectedEdge] = useState<string | null>(null);
  const { graph } = useCanvasModel({ drag: null, selectedEdge, dropTarget: null });
  return { handlers: useCanvasHandlers(graph, selectedEdge, setSelectedEdge), workflow: useWorkflow(), selectedEdge };
}

async function setup() {
  const hook = renderInCanvasProviders(useSubject, { document: canvasDocument() });
  await waitFor(() => expect(hook.result.current?.workflow.fileName).toBe('test'));
  return hook;
}

const deleteKey = () => ({ key: 'Delete', target: null, preventDefault: () => undefined }) as unknown as KeyboardEvent;
const connection = (source: string, target: string) => ({ source, target, sourceHandle: null, targetHandle: null });

describe('useCanvasHandlers', () => {
  it('conectar A → B reordena: B pasa justo detrás de A (raíz y contenedor), sin crear dependsOn', async () => {
    const { result } = await setup();
    act(() => result.current.handlers.onConnect(connection('sw', 'a')));
    expect(result.current.workflow.document.steps.map((s) => s.id)).toEqual(['b', 'grp', 'sw', 'a']);
    expect(findStep(result.current.workflow.document, 'a')?.dependsOn).toBeUndefined();
    act(() => result.current.handlers.onConnect(connection('g2', 'g1')));
    expect(findStep(result.current.workflow.document, 'grp')?.containers?.steps).toMatchObject([{ id: 'g2' }, { id: 'g1' }]);
    expect(result.current.workflow.lastEditError).toBeNull();
    // Un único paso de historial por conexión.
    act(() => result.current.workflow.actions.undo());
    expect(findStep(result.current.workflow.document, 'grp')?.containers?.steps).toMatchObject([{ id: 'g1' }, { id: 'g2' }]);
  });

  it('rechaza con aviso conectar steps de listas distintas', async () => {
    const { result } = await setup();
    const before = result.current.workflow.document;
    act(() => result.current.handlers.onConnect(connection('a', 'g1')));
    expect(result.current.workflow.lastEditError).toMatch(/misma lista/);
    act(() => result.current.handlers.onConnect(connection('g1', 'x1')));
    expect(result.current.workflow.lastEditError).toMatch(/misma lista/);
    expect(result.current.workflow.document).toBe(before);
  });

  it('Supr sobre una arista no la borra: avisa de que el orden se cambia moviendo el step', async () => {
    const { result } = await setup();
    const before = result.current.workflow.document;
    act(() => result.current.handlers.onEdgesChange([{ type: 'select', id: 'seq:a->b', selected: true }]));
    expect(result.current.selectedEdge).toBe('seq:a->b');
    act(() => result.current.handlers.onKeyDown(deleteKey()));
    expect(result.current.workflow.document).toBe(before);
    expect(result.current.workflow.lastEditError).toMatch(/el orden se cambia moviendo el step/);
    expect(result.current.selectedEdge).toBeNull();
  });

  it('Supr borra un step simple y pide confirmación para un contenedor con hijos', async () => {
    const { result } = await setup();
    act(() => result.current.workflow.actions.select('a'));
    act(() => result.current.handlers.onKeyDown(deleteKey()));
    expect(findStep(result.current.workflow.document, 'a')).toBeUndefined();

    act(() => result.current.workflow.actions.select('grp'));
    act(() => result.current.handlers.onKeyDown(deleteKey()));
    expect(result.current.handlers.pendingDelete).toEqual({ id: 'grp', descendants: 2 });
    expect(findStep(result.current.workflow.document, 'grp')).toBeDefined();
    act(() => result.current.handlers.confirmDelete());
    expect(findStep(result.current.workflow.document, 'grp')).toBeUndefined();
    expect(result.current.handlers.pendingDelete).toBeNull();
  });

  it('la selección de nodos va a select y la del panel la quita', async () => {
    const { result } = await setup();
    act(() => result.current.handlers.onSelectChanges([{ type: 'select', id: 'g1', selected: true }]));
    expect(result.current.workflow.selection).toBe('g1');
    act(() => result.current.handlers.onPaneClick());
    expect(result.current.workflow.selection).toBeNull();
  });
});

describe('useCanvasHandlers: selección múltiple', () => {
  const click = (modifiers: Partial<MouseEvent>) => modifiers as never;
  const node = (id: string) => ({ id, type: 'step' }) as never;

  it('Ctrl/Cmd+clic alterna el step en el conjunto; un clic normal vuelve a uno solo', async () => {
    const { result } = await setup();
    act(() => result.current.handlers.onNodeClick(click({}), node('a')));
    act(() => result.current.handlers.onNodeClick(click({ ctrlKey: true }), node('b')));
    act(() => result.current.handlers.onNodeClick(click({ metaKey: true }), node('sw')));
    expect(result.current.workflow.selectedIds).toEqual(['a', 'b', 'sw']);
    expect(result.current.workflow.selection).toBe('sw');
    act(() => result.current.handlers.onNodeClick(click({ ctrlKey: true }), node('b')));
    expect(result.current.workflow.selectedIds).toEqual(['a', 'sw']);
    act(() => result.current.handlers.onNodeClick(click({}), node('b')));
    expect(result.current.workflow.selectedIds).toEqual(['b']);
  });

  it('con Ctrl pulsado se ignora el aviso de selección propio de xyflow (si no, cambiaría el principal antes del clic)', async () => {
    const { result } = await setup();
    act(() => result.current.handlers.onNodeClick(click({}), node('a')));
    act(() => result.current.handlers.trackShift({ shiftKey: false, ctrlKey: true, metaKey: false } as never));
    act(() => result.current.handlers.onSelectChanges([{ type: 'select', id: 'b', selected: true }]));
    expect(result.current.workflow.selectedIds).toEqual(['a']);
    act(() => result.current.handlers.releaseShift());
  });

  it('la caja de selección sustituye el conjunto con lo que entra y sale de ella, y descarta lo que no es un step', async () => {
    const { result } = await setup();
    act(() => result.current.handlers.onNodeClick(click({}), node('sw')));
    // El gesto empieza con Mayús: en el fondo xyflow deselecciona lo anterior y luego avisa de lo que entra en la caja.
    act(() => result.current.handlers.trackShift({ shiftKey: true, ctrlKey: false, metaKey: false } as never));
    act(() => result.current.handlers.onSelectionStart());
    act(() => result.current.handlers.onSelectChanges([{ type: 'select', id: 'sw', selected: false }]));
    expect(result.current.workflow.selectedIds).toEqual([]);
    act(() => result.current.handlers.onSelectChanges([{ type: 'select', id: 'a', selected: true }, { type: 'select', id: 'lane:grp:steps', selected: true }]));
    act(() => result.current.handlers.onSelectChanges([{ type: 'select', id: 'b', selected: true }]));
    expect(result.current.workflow.selectedIds).toEqual(['a', 'b']);
    expect(result.current.workflow.selection).toBe('b');
    // Al crecer la caja, lo que sale se quita.
    act(() => result.current.handlers.onSelectChanges([{ type: 'select', id: 'a', selected: false }]));
    expect(result.current.workflow.selectedIds).toEqual(['b']);
    act(() => result.current.handlers.onSelectionEnd());
    // Terminada la caja, los avisos vuelven a ser los de siempre (aquí con Mayús aún pulsado se ignoran).
    act(() => result.current.handlers.onSelectChanges([{ type: 'select', id: 'a', selected: true }]));
    expect(result.current.workflow.selectedIds).toEqual(['b']);
  });

  it('la caja de selección no vacía la selección al marcar las aristas entre los steps que abarca (defecto visto en navegador)', async () => {
    const { result } = await setup();
    act(() => result.current.handlers.trackShift({ shiftKey: true, ctrlKey: false, metaKey: false } as never));
    act(() => result.current.handlers.onSelectionStart());
    act(() => result.current.handlers.onSelectChanges([{ type: 'select', id: 'a', selected: true }, { type: 'select', id: 'b', selected: true }]));
    // xyflow marca también la arista a→b: no es elegir una arista, y no debe llegar a `select(null)`.
    act(() => result.current.handlers.onEdgesChange([{ type: 'select', id: 'a->b', selected: true }]));
    expect(result.current.workflow.selectedIds).toEqual(['a', 'b']);
    expect(result.current.selectedEdge).toBeNull();
    act(() => result.current.handlers.onSelectionEnd());
    // Sin caja en curso, elegir una arista sigue vaciando la selección de steps.
    act(() => result.current.handlers.onEdgesChange([{ type: 'select', id: 'a->b', selected: true }]));
    expect(result.current.workflow.selectedIds).toEqual([]);
    expect(result.current.selectedEdge).toBe('a->b');
  });

  it('Supr con varios steps seleccionados solo borra el principal', async () => {
    const { result } = await setup();
    act(() => result.current.handlers.onNodeClick(click({}), node('a')));
    act(() => result.current.handlers.onNodeClick(click({ ctrlKey: true }), node('b')));
    act(() => result.current.handlers.onKeyDown(deleteKey()));
    expect(findStep(result.current.workflow.document, 'b')).toBeUndefined();
    expect(findStep(result.current.workflow.document, 'a')).toBeDefined();
  });
});
