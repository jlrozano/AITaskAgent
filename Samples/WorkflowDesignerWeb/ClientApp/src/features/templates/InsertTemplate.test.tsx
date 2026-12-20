// Insertar una plantilla (RF-21, RF-22): formulario de parámetros, prefijo, destino (raíz, caso y default de un Switch, rama de
// Parallel, Loop, Group), un solo paso de deshacer, layout, avisos sin bloquear y recursos copiados a la copia de trabajo.
import { act, fireEvent, screen, waitFor, within } from '@testing-library/react';
import { describe, expect, it, vi } from 'vitest';
import { ApiError } from '../../api/client';
import { absoluteBoxes, documentToGraph, stepsInSlot, type SlotRef } from '../../domain';
import { TEMPLATE_NAME_MIME } from '../../shared/dnd';
import { renderDesigner, type Probe } from '../../test/DesignerHarness';
import { specs } from '../../test/documents';

const palette = { palette: true };
const openTemplate = async (user: ReturnType<typeof renderDesigner>['user'], name: string) => {
  await user.click(await screen.findByRole('button', { name }));
  return screen.findByRole('dialog', { name: `Insertar «${name}»` });
};
const rootIds = (probe: Probe) => probe.workflow.document.steps.map((s) => s.id);
const slotIds = (probe: Probe, slot: SlotRef) => stepsInSlot(probe.workflow.document, slot)!.map((s) => s.id);
const insertButton = (dialog: HTMLElement) => within(dialog).getByRole('button', { name: 'Insertar' });

async function fillCuento(user: ReturnType<typeof renderDesigner>['user'], dialog: HTMLElement) {
  await user.selectOptions(within(dialog).getByLabelText('perfil *'), 'Writer');
  await user.selectOptions(within(dialog).getByLabelText('Plantilla de promptSistema'), 'classify');
}

describe('Insertar una plantilla desde la paleta', () => {
  it('la sección «Plantillas» lista las de la biblioteca con su descripción y el buscador común las filtra', async () => {
    const { user } = renderDesigner({ show: palette });
    const list = await screen.findByRole('list', { name: 'Plantillas de la biblioteca' });
    expect(await within(list).findByRole('button', { name: 'ConCuentoActual' })).toHaveAccessibleDescription(/Antepone el último cuento.*3 steps.*5 parámetros/);
    expect(within(list).getByRole('button', { name: 'solo-script' })).toBeInTheDocument();
    await user.type(screen.getByLabelText('Buscar steps'), 'repite');
    expect(within(list).getByRole('button', { name: 'repetir-hasta' })).toBeInTheDocument();
    expect(within(list).queryByRole('button', { name: 'solo-script' })).not.toBeInTheDocument();
    await user.clear(screen.getByLabelText('Buscar steps'));
    await user.type(screen.getByLabelText('Buscar steps'), 'zzzz');
    expect(screen.getByText(/Ninguna plantilla coincide con «zzzz»/)).toBeInTheDocument();
  });

  it('los obligatorios sin valor bloquean «Insertar»; con ellos rellenos se inserta al final, con un solo paso de deshacer, y se copian los recursos', async () => {
    const { user, probe } = renderDesigner({ show: palette });
    const dialog = await openTemplate(user, 'ConCuentoActual');
    expect(await within(dialog).findByLabelText('perfil *')).toBeInTheDocument();
    expect(within(dialog).getByText('Antepone el último cuento a la petición, llama a un LLM y guarda la respuesta en la memoria.')).toBeInTheDocument();
    expect(within(dialog).getByLabelText('Requisitos')).toHaveTextContent(/Schemas.*Veredicto.*Prompts.*reviewer_prompt/);
    expect(insertButton(dialog)).toBeDisabled();
    expect(within(dialog).getByRole('status')).toHaveTextContent('Faltan parámetros obligatorios: perfil, promptSistema.');

    // El selector de perfil ofrece los perfiles del paquete abierto.
    const profiles = within(within(dialog).getByLabelText('perfil *')).getAllByRole('option').map((o) => o.textContent);
    expect(profiles).toEqual(['(perfil por defecto)', 'Classifier', 'Writer']);
    await user.selectOptions(within(dialog).getByLabelText('perfil *'), 'Writer');
    expect(insertButton(dialog)).toBeDisabled();
    await user.selectOptions(within(dialog).getByLabelText('Plantilla de promptSistema'), 'classify');
    expect(insertButton(dialog)).toBeEnabled();

    const before = probe.workflow.document;
    await user.click(insertButton(dialog));
    await waitFor(() => expect(rootIds(probe)).toEqual(['a', 'b', 'grp', 'loop', 'par', 'sw', 'contexto', 'responder', 'guardar']));
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    expect(probe.workflow.selection).toBe('contexto');
    expect(probe.workflow.document.steps[7]!.properties).toMatchObject({ profileName: 'Writer', systemPrompt: 'classify' });
    expect(JSON.stringify(probe.workflow.document)).not.toContain('${{');
    expect(await screen.findByText(/«ConCuentoActual» insertada \(3 steps; copiado: schema Veredicto, prompt reviewer_prompt\)/)).toBeInTheDocument();

    // Los recursos copiados están en la copia de trabajo: la lista del paquete se refresca y el paquete queda con cambios.
    await waitFor(() => expect(probe.environment.schemas).toContain('Veredicto'));
    expect(probe.environment.prompts).toContain('reviewer_prompt');
    expect(probe.packages.workingChanged).toBe(true);
    expect(probe.packages.dirty).toBe(true);

    // Un único paso de deshacer revierte la inserción en el documento (los recursos copiados no se borran).
    act(() => probe.workflow.actions.undo());
    expect(probe.workflow.document).toBe(before);
    expect(probe.environment.schemas).toContain('Veredicto');
  });

  it('con un step de la raíz seleccionado el destino por defecto es «tras él»', async () => {
    const { user, probe } = renderDesigner({ show: palette });
    await screen.findByRole('button', { name: 'solo-script' });
    act(() => probe.workflow.actions.select('a'));
    const dialog = await openTemplate(user, 'solo-script');
    expect(within(dialog).getByLabelText('Destino')).toHaveDisplayValue('Primer nivel, tras a');
    await user.click(insertButton(dialog));
    await waitFor(() => expect(rootIds(probe)).toEqual(['a', 'pasar', 'b', 'grp', 'loop', 'par', 'sw']));
  });

  it.each([
    ['un caso de un Switch', 'sw › cases: x (al final)', { stepId: 'sw', container: 'cases', key: 'x' }, ['x1', 'pasar']],
    ['el default de un Switch (el catálogo lo declara y el documento no lo tenía)', 'sw › default (al final)', { stepId: 'sw', container: 'default' }, ['pasar']],
    ['una rama de un Parallel', 'par › branches (al final)', { stepId: 'par', container: 'branches' }, ['p1', 'pasar']],
    ['el cuerpo de un Loop', 'loop › steps (al final)', { stepId: 'loop', container: 'steps' }, ['l1', 'pasar']],
    ['un Group', 'grp › steps (al final)', { stepId: 'grp', container: 'steps' }, ['g1', 'pasar']],
  ] as [string, string, SlotRef, string[]][])('inserta en %s', async (_name, label, slot, expected) => {
    const { user, probe } = renderDesigner({ show: palette });
    const dialog = await openTemplate(user, 'solo-script');
    await user.selectOptions(within(dialog).getByLabelText('Destino'), label);
    await user.click(insertButton(dialog));
    await waitFor(() => expect(slotIds(probe, slot)).toEqual(expected));
    expect(rootIds(probe)).toEqual(['a', 'b', 'grp', 'loop', 'par', 'sw']);
    act(() => probe.workflow.actions.undo());
    expect(probe.workflow.document.steps).toHaveLength(6);
  });

  it('con el contenedor seleccionado el clic propone su primer hueco', async () => {
    const { user, probe } = renderDesigner({ show: palette });
    await screen.findByRole('button', { name: 'solo-script' });
    act(() => probe.workflow.actions.select('loop'));
    const dialog = await openTemplate(user, 'solo-script');
    expect(within(dialog).getByLabelText('Destino')).toHaveDisplayValue('loop › steps (al final)');
  });

  it('un prefijo de instancia remapea todos los ids (caso 23) y uno que no vale bloquea', async () => {
    const { user, probe } = renderDesigner({ show: palette });
    const dialog = await openTemplate(user, 'ConCuentoActual');
    await fillCuento(user, dialog);
    await user.type(within(dialog).getByLabelText('Prefijo de instancia'), '1mal');
    expect(within(dialog).getByRole('alert')).toHaveTextContent(/Empieza por una letra/);
    expect(insertButton(dialog)).toBeDisabled();
    await user.clear(within(dialog).getByLabelText('Prefijo de instancia'));
    await user.type(within(dialog).getByLabelText('Prefijo de instancia'), 'revisar');
    await user.click(insertButton(dialog));
    await waitFor(() => expect(rootIds(probe).slice(6)).toEqual(['revisar_contexto', 'revisar_responder', 'revisar_guardar']));
  });

  it('dos inserciones seguidas no repiten ids (contexto, contexto_2…)', async () => {
    const { user, probe } = renderDesigner({ show: palette });
    for (let i = 0; i < 2; i++) {
      const dialog = await openTemplate(user, 'ConCuentoActual');
      await fillCuento(user, dialog);
      await user.click(insertButton(dialog));
      await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
    }
    // La segunda va «tras el step seleccionado» (el primero de la primera inserción), no al final.
    expect(rootIds(probe).slice(6)).toEqual(['contexto', 'contexto_2', 'responder_2', 'guardar_2', 'responder', 'guardar']);
  });

  it('los avisos del servidor (un perfil que el paquete no tiene) se muestran sin bloquear la inserción', async () => {
    const { user, probe, api } = renderDesigner({ show: palette });
    await api.saveTemplate('solo-script', { steps: [{ id: 'pedir', type: 'LlmStep', properties: { profileName: 'Inexistente' } }], schemas: {}, prompts: {} });
    const dialog = await openTemplate(user, 'solo-script');
    await user.click(insertButton(dialog));
    await waitFor(() => expect(rootIds(probe).at(-1)).toBe('pedir'));
    expect(await screen.findByText(/El perfil «Inexistente» no existe en la configuración del paquete/)).toBeInTheDocument();
  });

  it('un rechazo del servidor por un parámetro se pinta en el diálogo y no inserta nada', async () => {
    const { user, probe, api } = renderDesigner({ show: palette });
    vi.spyOn(api, 'instantiateTemplate').mockRejectedValue(
      new ApiError(422, 'Valor mal', [{ parameter: 'n', message: 'n debe ser al menos 1.' } as never], { error: 'Valor mal', code: 'invalid_parameters' }),
    );
    const dialog = await openTemplate(user, 'repetir-hasta');
    await user.click(insertButton(dialog));
    expect(await within(dialog).findByRole('list', { name: 'Errores de la inserción' })).toHaveTextContent('n: n debe ser al menos 1.');
    expect(probe.workflow.document.steps).toHaveLength(6);
    expect(screen.getByRole('dialog', { name: 'Insertar «repetir-hasta»' })).toBeInTheDocument();
  });

  it('un paquete en solo lectura no deja insertar', async () => {
    renderDesigner({ show: palette, api: { locked: ['classify-and-route'] } });
    expect(await screen.findByRole('button', { name: 'solo-script' })).toBeDisabled();
    expect(screen.getByText(/Abre un paquete \(editable\)/)).toBeInTheDocument();
  });

  it('cancelar no cambia nada', async () => {
    const { user, probe } = renderDesigner({ show: palette });
    const dialog = await openTemplate(user, 'solo-script');
    await user.click(within(dialog).getByRole('button', { name: 'Cancelar' }));
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    expect(probe.workflow.document.steps).toHaveLength(6);
    expect(probe.workflow.dirty).toBe(false);
  });
});

describe('Soltar una plantilla en el lienzo', () => {
  const drop = (canvas: Element, name: string, x: number, y: number) => {
    const dataTransfer = { types: [TEMPLATE_NAME_MIME, 'text/plain'], getData: (t: string) => (t === TEMPLATE_NAME_MIME ? name : ''), dropEffect: 'none' };
    for (const type of ['dragover', 'drop']) {
      const event = new MouseEvent(type, { bubbles: true, cancelable: true, clientX: x, clientY: y });
      Object.defineProperty(event, 'dataTransfer', { value: dataTransfer });
      act(() => void canvas.dispatchEvent(event));
    }
  };

  it('abre el formulario con el hueco donde se soltó como destino', async () => {
    const { user, probe } = renderDesigner({ show: { canvas: true }, document: { name: 'vacio', steps: [] } });
    const canvas = await screen.findByLabelText('Lienzo');
    drop(canvas, 'repetir-hasta', 400, 300);
    const dialog = await screen.findByRole('dialog', { name: 'Insertar «repetir-hasta»' });
    expect(within(dialog).getByLabelText('Destino')).toHaveDisplayValue('Donde lo soltaste: Primer nivel');
    expect(probe.workflow.document.steps).toHaveLength(0);
    await user.click(insertButton(dialog));
    await waitFor(() => expect(rootIds(probe)).toEqual(['repetir']));
    // El layout es automático: las posiciones de la plantilla no se aplican.
    expect(probe.workflow.layout.positions).toEqual({});
  });

  it('con el cursor sobre un contenedor, el destino es su hueco', async () => {
    const { user, probe } = renderDesigner({ show: { canvas: true } });
    const canvas = await screen.findByLabelText('Lienzo');
    // jsdom no mide: el grupo se ubica por el grafo, no por el DOM.
    const box = absoluteBoxes(documentToGraph(probe.workflow.document, probe.workflow.layout, { containerSpecs: specs })).get('grp')!;
    drop(canvas, 'solo-script', box.x + 40, box.y + box.height - 8);
    const dialog = await screen.findByRole('dialog', { name: 'Insertar «solo-script»' });
    expect(within(dialog).getByLabelText('Destino')).toHaveDisplayValue('Donde lo soltaste: grp › steps');
    await user.click(insertButton(dialog));
    await waitFor(() => expect(slotIds(probe, { stepId: 'grp', container: 'steps' })).toEqual(['g1', 'pasar']));
  });

  it('lo que no es una plantilla ni un step no abre nada', async () => {
    renderDesigner({ show: { canvas: true } });
    const canvas = await screen.findByLabelText('Lienzo');
    const event = new MouseEvent('drop', { bubbles: true, cancelable: true });
    Object.defineProperty(event, 'dataTransfer', { value: { types: ['text/plain'], getData: () => '' } });
    fireEvent(canvas, event);
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
  });
});
