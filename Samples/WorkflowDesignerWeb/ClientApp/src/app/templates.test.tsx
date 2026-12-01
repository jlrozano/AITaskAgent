// La aplicación entera con plantillas: la sección de la paleta, el diálogo de inserción que monta la app y la vista previa de la
// biblioteca (cargada aparte).
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it } from 'vitest';
import { createMockApi } from '../api/mock';
import '../features/canvas/test/setupCanvas';
import { App } from './App';
import { AppProviders } from './providers';

function renderApp() {
  const api = createMockApi({ latencyMs: 0, eventDelayMs: 0 });
  const user = userEvent.setup();
  render(
    <AppProviders api={api}>
      <App />
    </AppProviders>,
  );
  return { api, user };
}

describe('App: plantillas', () => {
  it('desde la paleta: clic en una plantilla, «Insertar» y el step nuevo aparece en el lienzo', async () => {
    window.location.hash = '#/designer/refine-loop';
    const { user } = renderApp();
    await waitFor(() => expect(screen.getByRole('combobox', { name: 'Paquete' })).toHaveValue('refine-loop'));
    await user.click(await screen.findByRole('button', { name: 'solo-script' }, { timeout: 5000 }));
    const dialog = await screen.findByRole('dialog', { name: 'Insertar «solo-script»' });
    await user.click(within(dialog).getByRole('button', { name: 'Insertar' }));
    const canvas = await screen.findByLabelText('Lienzo');
    expect(await within(canvas).findByRole('button', { name: 'pasar' })).toBeInTheDocument();
    // El paquete queda con cambios sin guardar (el documento y lo copiado a la copia de trabajo).
    expect(screen.getByTitle('Guardar (Ctrl+S)')).toHaveTextContent('●');
  });

  it('en la biblioteca, la vista previa se carga y «Insertar en el paquete abierto…» abre el mismo diálogo', async () => {
    window.location.hash = '#/designer/refine-loop';
    const { user } = renderApp();
    await waitFor(() => expect(screen.getByRole('combobox', { name: 'Paquete' })).toHaveValue('refine-loop'));
    await user.click(screen.getByRole('button', { name: 'Biblioteca' }));
    await user.click(await screen.findByRole('tab', { name: 'Plantillas' }));
    await user.click(await screen.findByRole('button', { name: /^repetir-hasta/ }));
    const preview = await screen.findByLabelText('Vista previa de la plantilla', undefined, { timeout: 5000 });
    expect(await within(preview).findByRole('button', { name: 'afinar' })).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Insertar en el paquete abierto…' }));
    expect(await screen.findByRole('dialog', { name: 'Insertar «repetir-hasta»' })).toBeInTheDocument();
  });
});
