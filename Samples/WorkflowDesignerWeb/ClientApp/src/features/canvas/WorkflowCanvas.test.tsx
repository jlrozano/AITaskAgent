import { act, fireEvent, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it } from 'vitest';
import { absoluteBoxes, documentToGraph, findStep, stepsInSlot } from '../../domain';
import { STEP_TAG_MIME } from '../../shared/dnd';
import { specs, step } from '../../test/documents';
import { canvasDocument } from './test/fixtures';
import { renderCanvas, type Probe } from './test/renderCanvas';

async function setup(api?: Parameters<typeof renderCanvas>[0]['api']) {
  const utils = renderCanvas({ document: canvasDocument(), api });
  const canvas = await screen.findByLabelText('Lienzo');
  await within(canvas).findByRole('button', { name: 'a' });
  return { ...utils, canvas };
}

/** Suelta un tag de la paleta en coordenadas de pantalla (con la vista fija, iguales a las del lienzo). */
function dropTag(target: Element, tag: string, x: number, y: number) {
  const dataTransfer = { types: [STEP_TAG_MIME, 'text/plain'], getData: (t: string) => (t === STEP_TAG_MIME ? tag : ''), dropEffect: 'none' };
  for (const type of ['dragover', 'drop']) {
    const event = new MouseEvent(type, { bubbles: true, cancelable: true, clientX: x, clientY: y });
    Object.defineProperty(event, 'dataTransfer', { value: dataTransfer });
    act(() => void target.dispatchEvent(event));
  }
}

const boxOf = (probe: Probe, id: string) =>
  absoluteBoxes(documentToGraph(probe.workflow.document, probe.workflow.layout, { containerSpecs: specs })).get(id)!;

describe('WorkflowCanvas', () => {
  it('Ctrl+clic suma steps a la selección (todos con realce) y un clic normal vuelve a uno solo', async () => {
    const user = userEvent.setup();
    const { canvas, probe } = await setup();
    const shell = (id: string) => within(canvas).getByRole('button', { name: id }).closest('.react-flow__node');
    await user.click(within(canvas).getByRole('button', { name: 'a' }));
    await user.keyboard('{Control>}');
    await user.click(within(canvas).getByRole('button', { name: 'b' }));
    await user.click(within(canvas).getByRole('button', { name: 'g1' }));
    await user.keyboard('{/Control}');
    expect(probe.workflow.selectedIds).toEqual(['a', 'b', 'g1']);
    expect(probe.workflow.selection).toBe('g1');
    for (const id of ['a', 'b', 'g1']) expect(shell(id)).toHaveClass('selected');
    expect(shell('g2')).not.toHaveClass('selected');
    // Ctrl+clic sobre uno ya seleccionado lo quita.
    await user.keyboard('{Control>}');
    await user.click(within(canvas).getByRole('button', { name: 'b' }));
    await user.keyboard('{/Control}');
    expect(probe.workflow.selectedIds).toEqual(['a', 'g1']);
    await user.click(within(canvas).getByRole('button', { name: 'g2' }));
    expect(probe.workflow.selectedIds).toEqual(['g2']);
    expect(shell('a')).not.toHaveClass('selected');
  });

  it('pinta los steps como botones con su id, y los contenedores y las calles como grupos', async () => {
    const { canvas } = await setup();
    for (const id of ['a', 'b', 'g1', 'g2', 'x1']) expect(within(canvas).getByRole('button', { name: id })).toBeInTheDocument();
    // Un contenedor lleva dentro su botón de plegar, así que no es un botón (controles anidados).
    for (const id of ['grp', 'sw']) {
      expect(within(canvas).getByRole('group', { name: id })).toBeInTheDocument();
      expect(within(canvas).queryByRole('button', { name: id })).not.toBeInTheDocument();
    }
    expect(within(canvas).getByRole('button', { name: 'Plegar grp' })).toBeInTheDocument();
    expect(within(canvas).getByRole('group', { name: 'cases: x' })).toBeInTheDocument();
    expect(within(canvas).getByRole('group', { name: 'default' })).toBeInTheDocument();
  });

  it('superpone el estado de ejecución sobre cada nodo', async () => {
    const { canvas, probe } = await setup({ failStepId: 'b' });
    await act(() => probe.run.start({}));
    await waitFor(() => expect(probe.run.status).toBe('failed'));
    const a = within(canvas).getByRole('button', { name: 'a' });
    expect(a).toHaveAttribute('data-run-state', 'ok');
    expect(a).toHaveTextContent('correcto');
    expect(a).toHaveTextContent(/\d+ ms/);
    expect(within(canvas).getByRole('button', { name: 'b' })).toHaveAttribute('data-run-state', 'failed');
    expect(within(canvas).getByRole('button', { name: 'b' })).toHaveTextContent('fallido');
  });

  it('lo que se suelta de la paleta cae en el contenedor bajo el cursor o en el primer nivel', async () => {
    const { canvas, probe } = await setup();
    const grp = boxOf(probe, 'grp');
    dropTag(canvas, 'LlmStep', grp.x + 40, grp.y + grp.height - 8);
    const inside = stepsInSlot(probe.workflow.document, { stepId: 'grp', container: 'steps' })!;
    expect(inside.map((s) => s.id)).toEqual(['g1', 'g2', 'LlmStep_1']);
    expect(probe.workflow.selection).toBe('LlmStep_1');

    const x1 = boxOf(probe, 'x1');
    dropTag(canvas, 'ScriptStep', x1.x + 10, x1.y - 4); // al final del hueco, no donde cae el cursor
    expect(stepsInSlot(probe.workflow.document, { stepId: 'sw', container: 'cases', key: 'x' })!.map((s) => s.id)).toEqual(['x1', 'ScriptStep_1']);

    dropTag(canvas, 'BreakStep', -2000, -2000);
    expect(probe.workflow.document.steps.at(-1)?.id).toBe('BreakStep_1');
    // En el primer nivel la caja queda donde se soltó (ajustada: centrada en el cursor y a la rejilla), no al final de la cadena.
    expect(probe.workflow.layout.positions.BreakStep_1).toEqual({ x: -2050, y: -2040 });
  });

  it('avisa de una edición rechazada y deja cerrar el aviso', async () => {
    const user = userEvent.setup();
    const { canvas, probe } = await setup();
    act(() => probe.workflow.actions.connect('a', 'g1'));
    expect(within(canvas).getByRole('alert')).toHaveTextContent(/misma lista/);
    await user.click(within(canvas).getByRole('button', { name: 'Cerrar aviso' }));
    expect(within(canvas).queryByRole('alert')).not.toBeInTheDocument();
  });

  it('sin dependsOn no hay aviso de YAML heredado', async () => {
    const { canvas } = await setup();
    expect(within(canvas).queryByRole('region', { name: 'YAML con dependsOn' })).not.toBeInTheDocument();
  });

  it('con dependsOn avisa del orden efectivo y «Normalizar» lo aplica en un paso de deshacer', async () => {
    const user = userEvent.setup();
    const document = { name: 'legacy', steps: [step('A'), step('B', 'LlmStep', { dependsOn: ['A'] }), step('C')] };
    const { probe } = renderCanvas({ document });
    const canvas = await screen.findByLabelText('Lienzo');
    const bar = await within(canvas).findByRole('region', { name: 'YAML con dependsOn' });
    expect(bar).toHaveTextContent('Este YAML usa dependsOn: el orden de ejecución puede diferir del orden escrito');
    // El motor encola A y C (sin dependencias) y B al liberarse A: A → C → B.
    expect(bar).toHaveTextContent('Orden efectivo: A → C → B');
    await user.click(within(bar).getByRole('button', { name: 'Normalizar' }));
    expect(probe.workflow.document.steps.map((s) => s.id)).toEqual(['A', 'C', 'B']);
    expect(findStep(probe.workflow.document, 'B')!.dependsOn).toBeUndefined();
    expect(within(canvas).queryByRole('region', { name: 'YAML con dependsOn' })).not.toBeInTheDocument();
    act(() => probe.workflow.actions.undo());
    expect(probe.workflow.document.steps.map((s) => s.id)).toEqual(['A', 'B', 'C']);
    expect(within(canvas).getByRole('region', { name: 'YAML con dependsOn' })).toBeInTheDocument();
  });

  it('Supr sobre un contenedor con hijos pide confirmación antes de borrar', async () => {
    const user = userEvent.setup();
    const { canvas, probe } = await setup();
    await user.click(within(canvas).getByRole('group', { name: 'grp' }));
    expect(probe.workflow.selection).toBe('grp');
    fireEvent.keyDown(within(canvas).getByRole('group', { name: 'grp' }), { key: 'Delete' });
    expect(screen.getByText(/contiene 2 steps/)).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Borrar' }));
    expect(findStep(probe.workflow.document, 'grp')).toBeUndefined();
    expect(within(canvas).queryByRole('button', { name: 'g1' })).not.toBeInTheDocument();
  });

  it('pliega y despliega un contenedor', async () => {
    const user = userEvent.setup();
    const { canvas } = await setup();
    await user.click(within(canvas).getByRole('button', { name: 'Plegar grp' }));
    expect(within(canvas).queryByRole('button', { name: 'g1' })).not.toBeInTheDocument();
    expect(within(canvas).getByRole('group', { name: 'grp' })).toHaveTextContent('2 steps');
    await user.click(within(canvas).getByRole('button', { name: 'Desplegar grp' }));
    expect(within(canvas).getByRole('button', { name: 'g1' })).toBeInTheDocument();
  });
});

describe('WorkflowCanvas: contenedores declarados y ausentes', () => {
  it('un SwitchStep recién creado (cases vacío, sin default) pinta la calle de default, que el catálogo declara, y admite soltar en ella', async () => {
    const document = { name: 'nuevo', steps: [step('sw', 'SwitchStep', { properties: { on: 'input.type' }, containers: { cases: {} } })] };
    const { probe } = renderCanvas({ document });
    const canvas = await screen.findByLabelText('Lienzo');
    const lane = await within(canvas).findByRole('group', { name: 'default' });
    expect(lane).toBeInTheDocument();
    const box = absoluteBoxes(documentToGraph(probe.workflow.document, probe.workflow.layout, { containerSpecs: specs })).get('sw/default')!;
    dropTag(canvas, 'ScriptStep', box.x + 20, box.y + 40);
    expect(stepsInSlot(probe.workflow.document, { stepId: 'sw', container: 'default' })!.map((s) => s.id)).toEqual(['ScriptStep_1']);
  });
});
