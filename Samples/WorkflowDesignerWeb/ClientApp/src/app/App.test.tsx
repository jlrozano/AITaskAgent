// Prueba de humo de la aplicación entera sobre la API simulada: cableado de proveedores, hooks y stubs.
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it } from 'vitest';
import { createMockApi } from '../api/mock';
import '../features/canvas/test/setupCanvas';
import { App } from './App';
import { AppProviders } from './providers';

function renderApp() {
  const api = createMockApi({ latencyMs: 0, eventDelayMs: 0 });
  return render(
    <AppProviders api={api}>
      <App />
    </AppProviders>,
  );
}

describe('App (mock)', () => {
  it('abre el primer workflow, edita, deshace, ejecuta y cambia de vista', async () => {
    const user = userEvent.setup();
    renderApp();

    // Abre el primero de la lista y lo refleja en el hash.
    await waitFor(() => expect(screen.getByRole('combobox', { name: 'Paquete' })).toHaveValue('classify-and-route'));
    await waitFor(() => expect(window.location.hash).toBe('#/designer/classify-and-route'));
    expect(screen.getByRole('status')).toHaveTextContent('Guardado');

    // Lienzo → selección → inspector.
    const canvas = await screen.findByLabelText('Lienzo', {}, { timeout: 15000 });
    await user.click(within(canvas).getByRole('button', { name: 'classify' }));
    expect(screen.getByRole('heading', { name: 'classify' })).toBeInTheDocument();
    // Un solo panel lateral con pestañas: seleccionar el step llevó al Inspector; la paleta está en «Pasos».
    expect(screen.getByRole('tab', { name: 'Inspector' })).toHaveAttribute('aria-selected', 'true');
    await user.click(screen.getByRole('tab', { name: 'Pasos' }));
    expect(screen.getByRole('tab', { name: 'Pasos' })).toHaveAttribute('aria-selected', 'true');

    // Paleta → addStep; Ctrl+Z lo deshace.
    const palette = screen.getByRole('list', { name: 'Tipos de step' });
    await user.click(within(palette).getByRole('button', { name: 'ScriptStep' }));
    expect(within(canvas).getByRole('button', { name: 'ScriptStep_1' })).toBeInTheDocument();
    expect(screen.getByRole('status')).toHaveTextContent('Sin guardar');
    await user.keyboard('{Control>}z{/Control}');
    expect(within(canvas).queryByRole('button', { name: 'ScriptStep_1' })).not.toBeInTheDocument();
    expect(screen.getByRole('status')).toHaveTextContent('Guardado');

    // Ejecución simulada hasta el final, con estados por step (modo «Ejecución única»; el de sesión es el de por defecto).
    expect(screen.getByRole('radio', { name: 'Sesión' })).toBeChecked();
    await user.click(screen.getByRole('radio', { name: 'Ejecución única' }));
    await user.click(screen.getByRole('button', { name: 'Ejecutar' }));
    await waitFor(() => expect(screen.getByTestId('run-status')).toHaveTextContent('completed'));
    expect(within(canvas).getByRole('button', { name: 'classify' })).toHaveAttribute('data-run-state', 'ok');

    // Vista de configuración del paquete abierto.
    await user.click(screen.getByRole('button', { name: 'Configuración' }));
    expect(window.location.hash).toBe('#/config/classify-and-route');
    expect(await screen.findByRole('tab', { name: 'Proveedores' })).toBeInTheDocument();
    expect(within(screen.getByRole('list', { name: 'Proveedores' })).getByRole('button', { name: 'OpenRouterBase' })).toBeInTheDocument();
  });

  it('abre el paquete del hash al arrancar', async () => {
    window.location.hash = '#/designer/refine-loop';
    renderApp();
    await waitFor(() => expect(screen.getByRole('combobox', { name: 'Paquete' })).toHaveValue('refine-loop'));
    expect(within(await screen.findByLabelText('Lienzo', {}, { timeout: 15000 })).getByRole('button', { name: 'facts2' })).toBeInTheDocument();
  });
});
