// «Guardar como plantilla…» (RF-23, §7.6): Mayús+clic sobre hermanos consecutivos, menú contextual, botón de la barra y el diálogo
// con los candidatos a parámetro del servidor (marcados solo los perfiles).
import { act, screen, waitFor, within } from '@testing-library/react';
import { describe, expect, it } from 'vitest';
import type { StepNodeDto, WorkflowDocumentDto } from '../../api/types';
import { renderDesigner } from '../../test/DesignerHarness';
import { step } from '../../test/documents';

const doc = (): WorkflowDocumentDto => ({
  name: 'guardar',
  steps: [
    { id: 'a', type: 'ScriptStep', properties: { script: 'context.set("draft1", input);\nreturn input;' } },
    { id: 'b', type: 'LlmStep', outputSchema: 'Classification', properties: { profileName: 'Classifier', userPrompt: 'classify' } },
    { id: 'c', type: 'LoopStep', properties: { maxIterations: 4 }, containers: { steps: [{ id: 'c1', type: 'ScriptStep', properties: { script: 'return input;' } }] } },
    step('grp', 'GroupStep', { containers: { steps: [{ id: 'g1', type: 'ScriptStep', properties: { script: 'return input;' } } as StepNodeDto] } }),
  ],
});

const node = (canvas: HTMLElement, id: string) => within(canvas).getByRole(id === 'grp' || id === 'c' ? 'group' : 'button', { name: id });
const save = () => screen.getByRole('button', { name: 'Guardar como plantilla…' });

describe('Mayús+clic: rango de hermanos consecutivos', () => {
  it('amplía la selección a hermanos consecutivos (también hacia atrás) y un clic simple la deshace', async () => {
    const { user, probe } = renderDesigner({ document: doc(), show: { canvas: true } });
    const canvas = await screen.findByLabelText('Lienzo');
    await user.click(node(canvas, 'a'));
    expect(probe.workflow.selection).toBe('a');
    await user.keyboard('{Shift>}');
    await user.click(node(canvas, 'c'));
    await user.keyboard('{/Shift}');
    expect(probe.workflow.selection).toBe('a');
    expect(probe.workflow.rangeSelection).toEqual(['a', 'b', 'c']);
    for (const id of ['a', 'b', 'c']) expect(node(canvas, id).closest('.react-flow__node')).toHaveClass('selected');
    expect(node(canvas, 'grp').closest('.react-flow__node')).not.toHaveClass('selected');
    await user.click(node(canvas, 'grp'));
    expect(probe.workflow.rangeSelection).toEqual([]);
    expect(probe.workflow.selection).toBe('grp');
  });

  it('con un step que no es hermano avisa y no cambia el rango', async () => {
    const { user, probe } = renderDesigner({ document: doc(), show: { canvas: true } });
    const canvas = await screen.findByLabelText('Lienzo');
    await user.click(node(canvas, 'a'));
    await user.keyboard('{Shift>}');
    await user.click(node(canvas, 'g1'));
    await user.keyboard('{/Shift}');
    expect(probe.workflow.rangeSelection).toEqual([]);
    expect(probe.workflow.selection).toBe('a');
    expect(within(canvas).getByRole('alert')).toHaveTextContent(/hermanos consecutivos/);
  });

  it('«Guardar como plantilla…» de la barra pide el diálogo con el rango; sin selección está desactivado', async () => {
    const { user } = renderDesigner({ document: doc(), show: { canvas: true } });
    const canvas = await screen.findByLabelText('Lienzo');
    expect(save()).toBeDisabled();
    await user.click(node(canvas, 'a'));
    await user.keyboard('{Shift>}');
    await user.click(node(canvas, 'b'));
    await user.keyboard('{/Shift}');
    await user.click(save());
    const dialog = await screen.findByRole('dialog', { name: 'Guardar como plantilla' });
    expect(await within(dialog).findByText('a, b')).toBeInTheDocument();
    expect(dialog).toHaveTextContent('hermanos consecutivos');
  });

  it('el menú contextual de un step del rango guarda todo el rango; de otro step, solo ese', async () => {
    const { user, probe } = renderDesigner({ document: doc(), show: { canvas: true } });
    const canvas = await screen.findByLabelText('Lienzo');
    await user.click(node(canvas, 'a'));
    await user.keyboard('{Shift>}');
    await user.click(node(canvas, 'b'));
    await user.keyboard('{/Shift}');
    await user.pointer({ keys: '[MouseRight]', target: node(canvas, 'b') });
    const menu = await screen.findByRole('menu', { name: 'Acciones de b' });
    await user.click(within(menu).getByRole('menuitem', { name: 'Guardar 2 steps como plantilla…' }));
    expect(screen.queryByRole('menu')).not.toBeInTheDocument();
    expect(probe.ui.saveRequest).toEqual({ stepIds: ['a', 'b'] });
    act(() => probe.ui.closeSave());

    await user.pointer({ keys: '[MouseRight]', target: node(canvas, 'grp') });
    await user.click(within(await screen.findByRole('menu', { name: 'Acciones de grp' })).getByRole('menuitem', { name: 'Guardar como plantilla…' }));
    expect(probe.ui.saveRequest).toEqual({ stepIds: ['grp'] });
    expect(probe.workflow.selection).toBe('grp');
  });

  it('Escape cierra el menú contextual sin hacer nada', async () => {
    const { user, probe } = renderDesigner({ document: doc(), show: { canvas: true } });
    const canvas = await screen.findByLabelText('Lienzo');
    await user.pointer({ keys: '[MouseRight]', target: node(canvas, 'a') });
    await screen.findByRole('menu', { name: 'Acciones de a' });
    await user.keyboard('{Escape}');
    expect(screen.queryByRole('menu')).not.toBeInTheDocument();
    expect(probe.ui.saveRequest).toBeNull();
  });
});

describe('Diálogo «Guardar como plantilla»', () => {
  async function open(stepIds: string[]) {
    const harness = renderDesigner({ document: doc(), show: { palette: true } });
    await screen.findByRole('list', { name: 'Plantillas de la biblioteca' });
    act(() => harness.probe.ui.requestSave(stepIds));
    const dialog = await screen.findByRole('dialog', { name: 'Guardar como plantilla' });
    await within(dialog).findByLabelText('Nombre de la plantilla');
    return { ...harness, dialog };
  }
  const saveButton = (dialog: HTMLElement) => within(dialog).getByRole('button', { name: 'Guardar plantilla' });

  it('propone los candidatos: marcados solo los perfiles; se llevan los schemas y prompts que los steps nombran', async () => {
    const { dialog } = await open(['a', 'b', 'c']);
    expect(dialog).toHaveTextContent('el schema Classification, el prompt classify');
    const checks = within(dialog).getAllByRole('checkbox');
    expect(checks.map((c) => [c.closest('label')?.textContent, (c as HTMLInputElement).checked])).toEqual([
      ['Clave de contexto: draft1', false],
      ['Perfil de b: Classifier', true],
      ['Prompt de b: classify', false],
      ['Vueltas máximas de c: 4', false],
    ]);
    // Solo el marcado enseña los campos del parámetro, con el nombre propuesto.
    expect(within(dialog).getByLabelText('Nombre del parámetro (profileName:b)')).toHaveValue('perfil');
    expect(within(dialog).queryByLabelText('Nombre del parámetro (contextKey:draft1)')).not.toBeInTheDocument();
    expect(saveButton(dialog)).toBeDisabled();
  });

  it('caso 28: aceptar draft1 como parámetro lo guarda como ${{ params.… }} con ese valor por defecto, y la paleta muestra la nueva plantilla', async () => {
    const { user, api, dialog } = await open(['a', 'b', 'c']);
    await user.type(within(dialog).getByLabelText('Nombre de la plantilla'), 'mi-plantilla');
    await user.type(within(dialog).getByLabelText('Descripción'), 'Guarda el borrador');
    await user.click(within(dialog).getByLabelText('Clave de contexto: draft1'));
    const name = within(dialog).getByLabelText('Nombre del parámetro (contextKey:draft1)');
    expect(name).toHaveValue('draft1');
    await user.clear(name);
    await user.type(name, 'clave');
    await user.type(within(dialog).getByLabelText('Descripción del parámetro (contextKey:draft1)'), 'Dónde se guarda');
    await user.click(saveButton(dialog));
    expect(await screen.findByText('Plantilla «mi-plantilla» guardada en la biblioteca.')).toBeInTheDocument();
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();

    const saved = await api.getTemplate('mi-plantilla');
    expect(saved.template.description).toBe('Guarda el borrador');
    expect(saved.template.steps[0]!.properties.script).toContain('context.set("${{ params.clave }}"');
    expect(saved.template.steps[1]!.properties.profileName).toBe('${{ params.perfil }}');
    expect(saved.parameters?.properties).toMatchObject({
      clave: { type: 'string', default: 'draft1', description: 'Dónde se guarda' },
      perfil: { default: 'Classifier', 'x-editor': 'profile' },
    });
    // La paleta (y la biblioteca) se relee.
    expect(await screen.findByRole('button', { name: 'mi-plantilla' })).toBeInTheDocument();
  });

  it('valida los nombres: parámetro reservado o repetido y plantilla que ya existe (con «Reemplazar»)', async () => {
    const { user, dialog } = await open(['a', 'b', 'c']);
    const name = within(dialog).getByLabelText('Nombre de la plantilla');
    await user.type(name, 'solo-script');
    expect(await within(dialog).findByText(/Ya existe una plantilla llamada «solo-script»/)).toBeInTheDocument();
    expect(saveButton(dialog)).toBeDisabled();
    await user.click(within(dialog).getByLabelText(/Reemplazar la plantilla «solo-script»/));
    expect(saveButton(dialog)).toBeEnabled();

    const param = within(dialog).getByLabelText('Nombre del parámetro (profileName:b)');
    await user.clear(param);
    await user.type(param, 'id');
    expect(within(dialog).getByText(/«id» está reservado/)).toBeInTheDocument();
    expect(saveButton(dialog)).toBeDisabled();
    await user.click(within(dialog).getByLabelText('Vueltas máximas de c: 4'));
    await user.clear(param);
    await user.type(param, 'n');
    const second = within(dialog).getByLabelText('Nombre del parámetro (maxIterations:c)');
    await user.clear(second);
    await user.type(second, 'n');
    expect(within(dialog).getAllByText(/ya es el nombre de otro parámetro/)).toHaveLength(1);
    expect(saveButton(dialog)).toBeDisabled();
    await user.clear(second);
    await user.type(second, 'vueltas');
    expect(saveButton(dialog)).toBeEnabled();
  });

  it('reemplazar una plantilla existente la sobrescribe', async () => {
    const { user, api, dialog } = await open(['b']);
    await user.type(within(dialog).getByLabelText('Nombre de la plantilla'), 'solo-script');
    await user.click(within(dialog).getByLabelText(/Reemplazar la plantilla/));
    await user.click(saveButton(dialog));
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
    expect((await api.getTemplate('solo-script')).template.steps.map((s) => s.id)).toEqual(['b']);
  });

  it('una selección que el servidor rechaza (no consecutivos) se dice en el diálogo', async () => {
    const harness = renderDesigner({ document: doc() });
    await screen.findByRole('button', { name: 'Cancelar' }).catch(() => undefined);
    act(() => harness.probe.ui.requestSave(['a', 'grp']));
    const dialog = await screen.findByRole('dialog', { name: 'Guardar como plantilla' });
    expect(await within(dialog).findByRole('alert')).toHaveTextContent(/consecutivos/);
    expect(saveButton(dialog)).toBeDisabled();
  });
});
