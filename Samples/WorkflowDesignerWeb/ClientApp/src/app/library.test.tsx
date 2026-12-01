// La aplicación entera con la vista Biblioteca y el candado: navegación por cabecera, el paquete abierto sobrevive y el aviso de claves.
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it } from 'vitest';
import { createMockApi, type MockApiOptions } from '../api/mock';
import '../features/canvas/test/setupCanvas';
import { App } from './App';
import { AppProviders } from './providers';

function renderApp(options: MockApiOptions = {}) {
  const api = createMockApi({ latencyMs: 0, eventDelayMs: 0, ...options });
  const user = userEvent.setup();
  render(
    <AppProviders api={api}>
      <App />
    </AppProviders>,
  );
  return { api, user };
}

describe('App: Biblioteca', () => {
  it('«Biblioteca» en la cabecera abre la vista, el paquete sigue abierto y «Diseñador» vuelve a él', async () => {
    window.location.hash = '#/designer/refine-loop';
    const { user } = renderApp();
    await waitFor(() => expect(screen.getByRole('combobox', { name: 'Paquete' })).toHaveValue('refine-loop'));
    await user.click(screen.getByRole('button', { name: 'Biblioteca' }));
    expect(window.location.hash).toBe('#/library/configs');
    expect(await screen.findByRole('region', { name: 'Biblioteca' })).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Biblioteca' })).toHaveAttribute('aria-current', 'page');
    // El hash de la biblioteca no nombra paquetes y aun así el abierto no se cierra.
    expect(screen.getByRole('combobox', { name: 'Paquete' })).toHaveValue('refine-loop');
    await user.click(screen.getByRole('button', { name: 'Diseñador' }));
    expect(window.location.hash).toBe('#/designer/refine-loop');
    expect(screen.getByRole('combobox', { name: 'Paquete' })).toHaveValue('refine-loop');
  });

  it('arrancar en #/library/configs/<nombre> abre la configuración sin abrir ningún paquete', async () => {
    window.location.hash = '#/library/configs/default';
    renderApp();
    expect(await screen.findByRole('heading', { name: 'Configuración «default» (biblioteca)' }, { timeout: 5000 })).toBeInTheDocument();
    expect(screen.getByRole('combobox', { name: 'Paquete' })).toHaveValue('');
  });

  it('la vista Configuración trae «Guardar como configuración…» y «Aplicar configuración…»', async () => {
    window.location.hash = '#/config/classify-and-route';
    renderApp();
    expect(await screen.findByRole('button', { name: 'Guardar como configuración…' })).toBeEnabled();
    expect(screen.getByRole('button', { name: 'Aplicar configuración…' })).toBeEnabled();
  });

  it('con claves bloqueadas, el aviso aparece en la aplicación y desbloquea con la contraseña', async () => {
    window.location.hash = '#/designer/refine-loop';
    const { user } = renderApp({ secrets: { unlocked: false, source: null, hasEncryptedSecrets: true, password: 'pw-maestra' } });
    const banner = await screen.findByRole('region', { name: 'Claves bloqueadas' });
    await user.click(within(banner).getByRole('button', { name: 'Desbloquear' }));
    const dialog = await screen.findByRole('dialog', { name: 'Claves cifradas' });
    await user.type(within(dialog).getByLabelText('Contraseña maestra'), 'pw-maestra');
    await user.click(within(dialog).getByRole('button', { name: 'Desbloquear' }));
    await waitFor(() => expect(screen.queryByRole('region', { name: 'Claves bloqueadas' })).not.toBeInTheDocument());
  });
});
