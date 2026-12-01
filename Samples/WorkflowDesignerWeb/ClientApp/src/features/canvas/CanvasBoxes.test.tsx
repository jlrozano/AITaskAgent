import { act, render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it } from 'vitest';
import { GRAPH_METRICS } from '../../domain';
import { step } from '../../test/documents';
import { RunDot, runSummary } from './nodes/NodeStatus';
import { canvasDocument } from './test/fixtures';
import { renderCanvas } from './test/renderCanvas';

async function setup() {
  const utils = renderCanvas({ document: canvasDocument() });
  const canvas = await screen.findByLabelText('Lienzo');
  await within(canvas).findByRole('button', { name: 'a' });
  return { ...utils, canvas };
}

describe('cajas pequeñas', () => {
  it('un step es una caja pequeña con icono y nombre; el detalle va en el tooltip', async () => {
    const { canvas } = await setup();
    const shell = within(canvas).getByRole('button', { name: 'b' });
    const box = shell.querySelector('.canvas-step') as HTMLElement;
    expect(box.querySelector('.canvas-step__icon')).not.toBeNull();
    expect(box.querySelector('.canvas-node__id')).toHaveTextContent('b');
    // Ya no se pinta el tag dentro de la caja.
    expect(box.querySelector('.canvas-node__tag')).toBeNull();
    expect(box.getAttribute('title')).toContain('b');
    expect(box.getAttribute('title')).toContain('ScriptStep');
    expect(shell.style.width).toBe(`${GRAPH_METRICS.stepWidth}px`);
    expect(shell.style.height).toBe(`${GRAPH_METRICS.stepHeight}px`);
  });

  it('un nombre largo se recorta con puntos suspensivos y se lee entero en el tooltip', async () => {
    const long = 'paso_con_un_nombre_larguisimo_que_no_cabe_en_la_caja';
    renderCanvas({ document: { name: 'x', steps: [step(long)] } });
    const box = (await screen.findByRole('button', { name: long })).querySelector('.canvas-step') as HTMLElement;
    expect(box.getAttribute('title')).toContain(long);
    expect(box.querySelector('.canvas-node__id')).toHaveTextContent(long);
  });

  it('un contenedor sigue siendo plegable y lleva tooltip', async () => {
    const user = userEvent.setup();
    const { canvas, probe } = await setup();
    const grp = within(canvas).getByRole('group', { name: 'grp' }).querySelector('.canvas-container') as HTMLElement;
    expect(grp.getAttribute('title')).toContain('GroupStep');
    await user.click(within(canvas).getByRole('button', { name: 'Plegar grp' }));
    expect(probe.workflow.layout.collapsed).toContain('grp');
    expect(within(canvas).queryByRole('button', { name: 'g1' })).toBeNull();
  });

  it('el estado de ejecución se muestra como un punto, con el texto para lectores de pantalla', () => {
    render(<RunDot run={{ state: 'ok', durationMs: 1500 }} />);
    expect(screen.getByTestId('run-dot')).toHaveTextContent('correcto · 1.5 s');
    expect(runSummary({ state: 'idle' })).toBe('');
  });
});

/** Origen (px) del nodo en el lienzo: lo que xyflow pinta en `transform`. */
const originOf = (shell: HTMLElement) => {
  const m = /translate\((-?[\d.]+)px,\s*(-?[\d.]+)px\)/.exec(shell.style.transform);
  return { x: Number(m![1]), y: Number(m![2]) };
};

describe('layout automático', () => {
  it('no hay posiciones guardadas: el layout guarda solo la dirección y los plegados', async () => {
    const { probe } = await setup();
    act(() => probe.workflow.actions.addStep('ScriptStep'));
    expect(probe.workflow.layout.positions).toEqual({});
  });

  it('los botones de dirección cambian el sentido del layout y reflejan el actual', async () => {
    const user = userEvent.setup();
    const { canvas, probe } = await setup();
    const a = () => originOf(within(canvas).getByRole('button', { name: 'a' }));
    const b = () => originOf(within(canvas).getByRole('button', { name: 'b' }));
    expect(screen.getByRole('button', { name: 'Vertical ↓' })).toHaveAttribute('aria-pressed', 'true');
    expect(a().x).toBe(b().x);
    expect(a().y).toBeLessThan(b().y);
    await user.click(screen.getByRole('button', { name: 'Horizontal →' }));
    expect(probe.workflow.layout.direction).toBe('LR');
    expect(screen.getByRole('button', { name: 'Horizontal →' })).toHaveAttribute('aria-pressed', 'true');
    expect(a().y).toBe(b().y);
    expect(a().x).toBeLessThan(b().x);
    await user.click(screen.getByRole('button', { name: 'Vertical ↓' }));
    expect(a().x).toBe(b().x);
  });

  it('desplegar un contenedor desplaza al hermano de debajo en vez de taparlo; plegarlo lo sube', async () => {
    const user = userEvent.setup();
    const { canvas } = await setup();
    const sw = () => originOf(within(canvas).getByRole('group', { name: 'sw' }));
    const open = sw().y;
    await user.click(within(canvas).getByRole('button', { name: 'Plegar grp' }));
    const folded = sw().y;
    expect(folded).toBeLessThan(open);
    await user.click(within(canvas).getByRole('button', { name: 'Desplegar grp' }));
    expect(sw().y).toBe(open);
  });

  it('un salto A a C reordena la lista y el layout sigue la dirección guardada', async () => {
    const user = userEvent.setup();
    const { canvas, probe } = await setup();
    await user.click(screen.getByRole('button', { name: 'Horizontal →' }));
    act(() => probe.workflow.actions.connect('a', 'grp'));
    expect(probe.workflow.document.steps.map((s) => s.id)).toEqual(['a', 'grp', 'b', 'sw']);
    const x = (name: string, role: 'button' | 'group') => originOf(within(canvas).getByRole(role, { name })).x;
    expect(x('a', 'button')).toBeLessThan(x('grp', 'group'));
    expect(x('grp', 'group')).toBeLessThan(x('b', 'button'));
  });
});
