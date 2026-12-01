// «Insertada desde X (la plantilla ha cambiado desde entonces)» (§7.7, caso 29): informativo, en el inspector del step insertado.
import { act, screen, waitFor, within } from '@testing-library/react';
import { describe, expect, it } from 'vitest';
import { renderDesigner } from '../../test/DesignerHarness';

describe('Origen de lo insertado', () => {
  async function insertLoop() {
    const harness = renderDesigner({ show: { palette: true, inspector: true } });
    await harness.user.click(await screen.findByRole('button', { name: 'repetir-hasta' }));
    const dialog = await screen.findByRole('dialog', { name: 'Insertar «repetir-hasta»' });
    await harness.user.click(within(dialog).getByRole('button', { name: 'Insertar' }));
    await waitFor(() => expect(harness.probe.workflow.selection).toBe('repetir'));
    return harness;
  }

  it('el step insertado dice de qué plantilla viene y que es una copia; un step propio, nada', async () => {
    const { probe } = await insertLoop();
    const note = await screen.findByRole('note');
    expect(note).toHaveTextContent('Insertada desde «repetir-hasta». Es una copia: cambiar la plantilla no cambia este step.');
    expect(note).toHaveAttribute('data-origin-status', 'unchanged');
    // Un step anidado de lo insertado también lo dice; uno que no viene de ninguna plantilla, no.
    act(() => probe.workflow.actions.select('afinar'));
    expect(await screen.findByRole('note')).toHaveTextContent('Insertada desde «repetir-hasta»');
    act(() => probe.workflow.actions.select('a'));
    await waitFor(() => expect(screen.queryByRole('note')).not.toBeInTheDocument());
  });

  it('si la plantilla cambia después, el aviso lo dice y el documento del paquete no cambia', async () => {
    const { probe, api } = await insertLoop();
    const before = probe.workflow.document;
    const detail = await api.getTemplate('repetir-hasta');
    await api.saveTemplate('repetir-hasta', { description: 'Otra', parameters: detail.parameters, steps: detail.template.steps, layout: detail.layout, schemas: {}, prompts: {} });
    act(() => probe.ui.notifyTemplatesChanged());
    await waitFor(() => expect(screen.getByRole('note')).toHaveTextContent('(la plantilla ha cambiado desde entonces)'));
    expect(screen.getByRole('note')).toHaveAttribute('data-origin-status', 'changed');
    expect(probe.workflow.document).toBe(before);
  });

  it('si la plantilla se borra, dice que ya no está en la biblioteca', async () => {
    const { probe, api } = await insertLoop();
    await api.deleteLibraryItem('templates', 'repetir-hasta');
    act(() => probe.ui.notifyTemplatesChanged());
    await waitFor(() => expect(screen.getByRole('note')).toHaveTextContent('(la plantilla ya no está en la biblioteca)'));
  });
});
