// Menú contextual del lienzo (clic derecho sobre un step o sobre el fondo) y atajos Alt+↑/↓.
import { act, fireEvent, screen, within } from '@testing-library/react';
import { describe, expect, it } from 'vitest';
import type { StepNodeDto, WorkflowDocumentDto } from '../../api/types';
import { findStep, stepsInSlot } from '../../domain';
import { renderDesigner } from '../../test/DesignerHarness';
import { step } from '../../test/documents';

const script = (id: string): StepNodeDto => step(id, 'ScriptStep');

/** a, b ; grp{ g1, g2 } ; loop{ l1 } ; sw{ cases.x: [x1] } (sin default: el catálogo lo declara). */
const doc = (): WorkflowDocumentDto => ({
  name: 'menu',
  steps: [
    script('a'),
    script('b'),
    step('grp', 'GroupStep', { containers: { steps: [script('g1'), script('g2')] } }),
    step('loop', 'LoopStep', { containers: { steps: [script('l1')] } }),
    step('sw', 'SwitchStep', { properties: { on: 'input.type' }, containers: { cases: { x: [script('x1')] } } }),
  ],
});

const CONTAINERS = ['grp', 'loop', 'sw'];
const node = (canvas: HTMLElement, id: string) => within(canvas).getByRole(CONTAINERS.includes(id) ? 'group' : 'button', { name: id });
const rootIds = (probe: { workflow: { document: WorkflowDocumentDto } }) => probe.workflow.document.steps.map((s) => s.id);
const listIds = (probe: { workflow: { document: WorkflowDocumentDto } }, id: string, container = 'steps') =>
  stepsInSlot(probe.workflow.document, { stepId: id, container })?.map((s) => s.id);

async function openMenu(id: string) {
  const harness = renderDesigner({ document: doc(), show: { canvas: true } });
  const canvas = await screen.findByLabelText('Lienzo');
  await within(canvas).findAllByRole('button');
  await harness.user.pointer({ keys: '[MouseRight]', target: node(canvas, id) });
  const menu = await screen.findByRole('menu', { name: `Acciones de ${id}` });
  return { ...harness, canvas, menu };
}

const item = (menu: HTMLElement, name: string) => within(menu).getByRole('menuitem', { name });

describe('menú de un step: subir y bajar', () => {
  it('Subir y Bajar mueven el step en su lista, cada uno en un paso de historial', async () => {
    const { user, probe, menu } = await openMenu('b');
    await user.click(item(menu, 'Subir'));
    expect(rootIds(probe)).toEqual(['b', 'a', 'grp', 'loop', 'sw']);
    expect(screen.queryByRole('menu')).not.toBeInTheDocument();
    act(() => probe.workflow.actions.undo());
    expect(rootIds(probe)).toEqual(['a', 'b', 'grp', 'loop', 'sw']);
  });

  it('dentro de un contenedor reordena su lista', async () => {
    const { user, probe, menu } = await openMenu('g1');
    await user.click(item(menu, 'Bajar'));
    expect(listIds(probe, 'grp')).toEqual(['g2', 'g1']);
  });

  it('están desactivados en el primero y en el último', async () => {
    const first = await openMenu('a');
    expect(item(first.menu, 'Subir')).toBeDisabled();
    expect(item(first.menu, 'Bajar')).toBeEnabled();
    first.unmount();
    const last = await openMenu('sw');
    expect(item(last.menu, 'Bajar')).toBeDisabled();
    expect(item(last.menu, 'Subir')).toBeEnabled();
  });
});

describe('menú de un step: mover a…', () => {
  it('lista los destinos con su ruta, sin el propio step ni su subárbol, y mueve al final de la lista elegida', async () => {
    const { user, probe, menu } = await openMenu('a');
    await user.click(item(menu, 'Mover a…'));
    const sub = await screen.findByRole('menu', { name: 'Mover a…' });
    const names = within(sub).getAllByRole('menuitem').map((e) => e.textContent);
    expect(names).toEqual(['grp › steps', 'loop › steps', 'sw › cases: x', 'sw › default']);
    await user.click(within(sub).getByRole('menuitem', { name: 'loop › steps' }));
    expect(rootIds(probe)).toEqual(['b', 'grp', 'loop', 'sw']);
    expect(listIds(probe, 'loop')).toEqual(['l1', 'a']);
    expect(screen.queryByRole('menu')).not.toBeInTheDocument();
    act(() => probe.workflow.actions.undo());
    expect(rootIds(probe)).toEqual(['a', 'b', 'grp', 'loop', 'sw']);
  });

  it('un contenedor no se ofrece a sí mismo ni a sus hijos; desde un hijo se ofrece «Raíz»', async () => {
    const { user, menu } = await openMenu('loop');
    await user.click(item(menu, 'Mover a…'));
    const names = within(await screen.findByRole('menu', { name: 'Mover a…' })).getAllByRole('menuitem').map((e) => e.textContent);
    expect(names).toEqual(['grp › steps', 'sw › cases: x', 'sw › default']);
  });

  it('desde un hijo ofrece «Raíz» y lo deja al final del primer nivel', async () => {
    const { user, probe, menu } = await openMenu('l1');
    await user.click(item(menu, 'Mover a…'));
    await user.click(within(await screen.findByRole('menu', { name: 'Mover a…' })).getByRole('menuitem', { name: 'Raíz' }));
    expect(rootIds(probe)).toEqual(['a', 'b', 'grp', 'loop', 'sw', 'l1']);
  });

  it('un hueco que aún no existe (default del Switch) se crea al mover', async () => {
    const { user, probe, menu } = await openMenu('a');
    await user.click(item(menu, 'Mover a…'));
    await user.click(within(await screen.findByRole('menu', { name: 'Mover a…' })).getByRole('menuitem', { name: 'sw › default' }));
    expect(listIds(probe, 'sw', 'default')).toEqual(['a']);
  });
});

describe('menú de un step: sacar, duplicar, eliminar', () => {
  it('«Sacar del contenedor» lo lleva al nivel superior justo detrás del contenedor; desactivado en el primer nivel', async () => {
    const { user, probe, menu } = await openMenu('g1');
    await user.click(item(menu, 'Sacar del contenedor'));
    expect(rootIds(probe)).toEqual(['a', 'b', 'grp', 'g1', 'loop', 'sw']);
    expect(listIds(probe, 'grp')).toEqual(['g2']);
    act(() => probe.workflow.actions.undo());
    expect(listIds(probe, 'grp')).toEqual(['g1', 'g2']);
  });

  it('sacar de un contenedor anidado lo deja en la lista del nivel superior, no en la raíz', async () => {
    const nested: WorkflowDocumentDto = {
      name: 'n',
      steps: [step('outer', 'GroupStep', { containers: { steps: [step('inner', 'GroupStep', { containers: { steps: [script('leaf')] } }), script('after')] } })],
    };
    const { user, probe } = renderDesigner({ document: nested, show: { canvas: true } });
    const canvas = await screen.findByLabelText('Lienzo');
    await within(canvas).findAllByRole('button');
    await user.pointer({ keys: '[MouseRight]', target: within(canvas).getByRole('button', { name: 'leaf' }) });
    await user.click(item(await screen.findByRole('menu', { name: 'Acciones de leaf' }), 'Sacar del contenedor'));
    expect(listIds(probe, 'outer')).toEqual(['inner', 'leaf', 'after']);
  });

  it('«Sacar del contenedor» está desactivado en el primer nivel', async () => {
    const { menu } = await openMenu('a');
    expect(item(menu, 'Sacar del contenedor')).toBeDisabled();
  });

  it('«Duplicar» copia el step justo detrás con un id nuevo y lo selecciona', async () => {
    const { user, probe, menu } = await openMenu('b');
    await user.click(item(menu, 'Duplicar'));
    expect(rootIds(probe)).toEqual(['a', 'b', 'b_1', 'grp', 'loop', 'sw']);
    expect(probe.workflow.selection).toBe('b_1');
    act(() => probe.workflow.actions.undo());
    expect(rootIds(probe)).toEqual(['a', 'b', 'grp', 'loop', 'sw']);
  });

  it('«Duplicar» un contenedor copia el subárbol con ids únicos', async () => {
    const { user, probe, menu } = await openMenu('grp');
    await user.click(item(menu, 'Duplicar'));
    expect(rootIds(probe)).toEqual(['a', 'b', 'grp', 'grp_1', 'loop', 'sw']);
    expect(listIds(probe, 'grp_1')).toEqual(['g1_1', 'g2_1']);
    expect(findStep(probe.workflow.document, 'g1')).toBeDefined();
  });

  it('«Eliminar» borra un step simple sin preguntar', async () => {
    const { user, probe, menu } = await openMenu('b');
    await user.click(item(menu, 'Eliminar'));
    expect(rootIds(probe)).toEqual(['a', 'grp', 'loop', 'sw']);
  });

  it('«Eliminar» un contenedor con hijos pide confirmación (y cancelar no borra)', async () => {
    const { user, probe, menu } = await openMenu('grp');
    await user.click(item(menu, 'Eliminar'));
    const dialog = await screen.findByRole('dialog');
    expect(dialog).toHaveTextContent('«grp» contiene 2 steps');
    expect(rootIds(probe)).toContain('grp');
    await user.click(within(dialog).getByRole('button', { name: 'Cancelar' }));
    expect(rootIds(probe)).toContain('grp');
    await user.pointer({ keys: '[MouseRight]', target: node(screen.getByLabelText('Lienzo'), 'grp') });
    await user.click(item(await screen.findByRole('menu', { name: 'Acciones de grp' }), 'Eliminar'));
    await user.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Borrar' }));
    expect(rootIds(probe)).toEqual(['a', 'b', 'loop', 'sw']);
  });
});

describe('menú de un contenedor', () => {
  it('Plegar / Desplegar usa el plegado existente', async () => {
    const { user, probe, menu } = await openMenu('grp');
    await user.click(item(menu, 'Plegar'));
    expect(probe.workflow.layout.collapsed).toContain('grp');
    await user.pointer({ keys: '[MouseRight]', target: node(screen.getByLabelText('Lienzo'), 'grp') });
    await user.click(item(await screen.findByRole('menu', { name: 'Acciones de grp' }), 'Desplegar'));
    expect(probe.workflow.layout.collapsed ?? []).not.toContain('grp');
  });

  it('«Seleccionar contenido» elige los hijos directos; un step simple no lo ofrece', async () => {
    const { user, probe, menu } = await openMenu('grp');
    await user.click(item(menu, 'Seleccionar contenido'));
    expect(probe.workflow.selectedIds).toEqual(['g1', 'g2']);
    const simple = await openMenu('a');
    expect(within(simple.menu).queryByRole('menuitem', { name: 'Plegar' })).not.toBeInTheDocument();
    expect(within(simple.menu).queryByRole('menuitem', { name: /Añadir paso/ })).not.toBeInTheDocument();
  });

  it('«Añadir paso aquí» añade un tipo de la paleta al final del hueco', async () => {
    const { user, probe, menu } = await openMenu('grp');
    await user.click(item(menu, 'Añadir paso aquí'));
    const types = await screen.findByRole('menu', { name: 'Añadir paso aquí' });
    await user.click(within(types).getByRole('menuitem', { name: 'ScriptStep' }));
    expect(listIds(probe, 'grp')).toHaveLength(3);
    expect(listIds(probe, 'grp')!.slice(0, 2)).toEqual(['g1', 'g2']);
    expect(findStep(probe.workflow.document, probe.workflow.selection!)?.type).toBe('ScriptStep');
  });

  it('con varios huecos (Switch) hay una entrada por hueco, también el declarado y ausente', async () => {
    const { menu } = await openMenu('sw');
    const names = within(menu).getAllByRole('menuitem').map((e) => e.textContent);
    expect(names).toContain('Añadir paso en «cases: x»▸');
    expect(names).toContain('Añadir paso en «default»▸');
  });

  it('«Añadir paso en default» crea el hueco ausente', async () => {
    const { user, probe, menu } = await openMenu('sw');
    await user.click(item(menu, 'Añadir paso en «default»'));
    await user.click(within(await screen.findByRole('menu', { name: 'Añadir paso en «default»' })).getByRole('menuitem', { name: 'ScriptStep' }));
    expect(listIds(probe, 'sw', 'default')).toHaveLength(1);
  });
});

describe('menú de un step: insertar después', () => {
  it('inserta el tipo elegido justo detrás, en su misma lista', async () => {
    const { user, probe, menu } = await openMenu('a');
    await user.click(item(menu, 'Insertar después de…'));
    await user.click(within(await screen.findByRole('menu', { name: 'Insertar después de…' })).getByRole('menuitem', { name: 'ScriptStep' }));
    const ids = rootIds(probe);
    expect(ids).toHaveLength(6);
    expect(ids[0]).toBe('a');
    expect(ids[1]).not.toBe('b');
    expect(ids[2]).toBe('b');
  });

  it('dentro de un contenedor inserta en la lista del contenedor', async () => {
    const { user, probe, menu } = await openMenu('g1');
    await user.click(item(menu, 'Insertar después de…'));
    await user.click(within(await screen.findByRole('menu', { name: 'Insertar después de…' })).getByRole('menuitem', { name: 'ScriptStep' }));
    const ids = listIds(probe, 'grp')!;
    expect(ids).toHaveLength(3);
    expect(ids[0]).toBe('g1');
    expect(ids[2]).toBe('g2');
  });
});

describe('menú de un step: plantilla, varios steps y accesibilidad', () => {
  it('«Guardar como plantilla…» se mantiene', async () => {
    const { user, probe, menu } = await openMenu('b');
    await user.click(item(menu, 'Guardar como plantilla…'));
    expect(probe.ui.saveRequest).toEqual({ stepIds: ['b'] });
  });

  it('con varios steps elegidos solo ofrece la plantilla', async () => {
    const { user, menu: first, canvas } = await openMenu('a');
    await user.keyboard('{Escape}');
    expect(first).not.toBeInTheDocument();
    await user.click(node(canvas, 'a'));
    await user.keyboard('{Shift>}');
    await user.click(node(canvas, 'b'));
    await user.keyboard('{/Shift}');
    await user.pointer({ keys: '[MouseRight]', target: node(canvas, 'b') });
    const menu = await screen.findByRole('menu', { name: 'Acciones de b' });
    expect(within(menu).getAllByRole('menuitem').map((e) => e.textContent)).toEqual(['Guardar 2 steps como plantilla…']);
  });

  it('el foco empieza en el primer elemento habilitado, las flechas recorren el menú y Escape lo cierra', async () => {
    const { user, menu } = await openMenu('a');
    // «Subir» está desactivado en el primer step: el foco cae en «Bajar».
    expect(item(menu, 'Bajar')).toHaveFocus();
    await user.keyboard('{ArrowDown}');
    expect(item(menu, 'Mover a…')).toHaveFocus();
    await user.keyboard('{ArrowUp}{ArrowUp}');
    expect(within(menu).getAllByRole('menuitem').filter((e) => !(e as HTMLButtonElement).disabled).at(-1)).toHaveFocus();
    await user.keyboard('{Escape}');
    expect(screen.queryByRole('menu')).not.toBeInTheDocument();
  });

  it('→ abre un submenú con el foco en su primer elemento y ← lo cierra', async () => {
    const { user, menu } = await openMenu('a');
    await user.keyboard('{ArrowDown}{ArrowRight}');
    const sub = await screen.findByRole('menu', { name: 'Mover a…' });
    expect(within(sub).getAllByRole('menuitem')[0]).toHaveFocus();
    await user.keyboard('{ArrowLeft}');
    expect(screen.queryByRole('menu', { name: 'Mover a…' })).not.toBeInTheDocument();
    expect(item(menu, 'Mover a…')).toHaveFocus();
  });
});

describe('menú del fondo del lienzo', () => {
  async function openPane() {
    const harness = renderDesigner({ document: doc(), show: { canvas: true } });
    const canvas = await screen.findByLabelText('Lienzo');
    await within(canvas).findAllByRole('button');
    await harness.user.pointer({ keys: '[MouseRight]', target: canvas.querySelector('.react-flow__pane')! });
    const menu = await screen.findByRole('menu', { name: 'Acciones del lienzo' });
    return { ...harness, menu };
  }

  it('ofrece la dirección del layout y Añadir paso…, y no «Pegar» (no hay portapapeles de steps)', async () => {
    const { menu } = await openPane();
    expect(within(menu).getAllByRole('menuitem').map((e) => e.textContent)).toEqual([
      'Ordenar',
      'Ordenar en vertical (arriba → abajo) ✓',
      'Ordenar en horizontal (izquierda → derecha)',
      'Añadir paso…▸',
    ]);
  });

  it('elegir la dirección horizontal la guarda en el layout y cierra el menú', async () => {
    const { user, probe, menu } = await openPane();
    await user.click(item(menu, 'Ordenar en horizontal (izquierda → derecha)'));
    expect(probe.workflow.layout.direction).toBe('LR');
    expect(screen.queryByRole('menu')).not.toBeInTheDocument();
  });

  it('«Añadir paso…» añade el tipo elegido al primer nivel', async () => {
    const { user, probe, menu } = await openPane();
    await user.click(item(menu, 'Añadir paso…'));
    await user.click(within(await screen.findByRole('menu', { name: 'Añadir paso…' })).getByRole('menuitem', { name: 'ScriptStep' }));
    expect(rootIds(probe)).toHaveLength(6);
    expect(probe.workflow.selection).toBe(rootIds(probe)[5]);
  });
});

describe('atajos Alt+↑ / Alt+↓', () => {
  async function select(id: string) {
    const harness = renderDesigner({ document: doc(), show: { canvas: true } });
    const canvas = await screen.findByLabelText('Lienzo');
    await within(canvas).findAllByRole('button');
    await harness.user.click(node(canvas, id));
    return { ...harness, canvas };
  }

  it('mueven el step seleccionado en su lista, un paso de historial cada vez', async () => {
    const { user, probe } = await select('b');
    await user.keyboard('{Alt>}{ArrowUp}{/Alt}');
    expect(rootIds(probe)).toEqual(['b', 'a', 'grp', 'loop', 'sw']);
    await user.keyboard('{Alt>}{ArrowDown}{/Alt}');
    expect(rootIds(probe)).toEqual(['a', 'b', 'grp', 'loop', 'sw']);
    act(() => probe.workflow.actions.undo());
    expect(rootIds(probe)).toEqual(['b', 'a', 'grp', 'loop', 'sw']);
  });

  it('funcionan dentro de un contenedor y en los extremos no hacen nada', async () => {
    const { user, probe } = await select('g2');
    await user.keyboard('{Alt>}{ArrowUp}{/Alt}');
    expect(listIds(probe, 'grp')).toEqual(['g2', 'g1']);
    await user.keyboard('{Alt>}{ArrowUp}{/Alt}');
    expect(listIds(probe, 'grp')).toEqual(['g2', 'g1']);
    expect(probe.workflow.lastEditError).toBeNull();
  });

  it('sin Alt, o con el foco en un campo de texto, no mueven nada', async () => {
    const { user, probe, canvas } = await select('b');
    await user.keyboard('{ArrowUp}');
    expect(rootIds(probe)).toEqual(['a', 'b', 'grp', 'loop', 'sw']);
    const input = document.createElement('input');
    canvas.appendChild(input);
    fireEvent.keyDown(input, { key: 'ArrowUp', altKey: true });
    expect(rootIds(probe)).toEqual(['a', 'b', 'grp', 'loop', 'sw']);
    input.remove();
  });
});
