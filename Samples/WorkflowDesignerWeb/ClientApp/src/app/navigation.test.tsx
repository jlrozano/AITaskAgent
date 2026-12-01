// Navegación con cambios pendientes: el borrador de la configuración y el paquete sin guardar piden confirmación.
import { act, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { createMockApi } from '../api/mock';
import '../features/canvas/test/setupCanvas';
import { useLeaveGuard } from '../shared/hooks/useLeaveGuard';
import { useHashRoute } from '../shared/hooks/useHashRoute';
import { App } from './App';
import { AppProviders } from './providers';

afterEach(() => vi.restoreAllMocks());

function renderApp() {
  return render(
    <AppProviders api={createMockApi({ latencyMs: 0, eventDelayMs: 0 })}>
      <App />
    </AppProviders>,
  );
}

function Probe({ pending }: { pending: string | null }) {
  const [route, navigate] = useHashRoute();
  useLeaveGuard(pending);
  return (
    <>
      <output aria-label="vista">{route.view}</output>
      <button onClick={() => navigate({ view: 'config', package: null })}>ir</button>
      <button onClick={() => navigate({ view: 'designer', package: 'x' }, { force: true })}>forzar</button>
    </>
  );
}

describe('useHashRoute con aviso pendiente', () => {
  it('navigate pregunta, respeta la negativa y force no pregunta', async () => {
    window.location.hash = '#/designer/a';
    const confirm = vi.spyOn(window, 'confirm').mockReturnValue(false);
    const user = userEvent.setup();
    render(<Probe pending="Hay cambios." />);
    await user.click(screen.getByRole('button', { name: 'ir' }));
    expect(confirm).toHaveBeenCalledWith('Hay cambios.');
    expect(screen.getByLabelText('vista')).toHaveTextContent('designer');
    expect(window.location.hash).toBe('#/designer/a');

    confirm.mockReturnValue(true);
    await user.click(screen.getByRole('button', { name: 'ir' }));
    expect(screen.getByLabelText('vista')).toHaveTextContent('config');

    confirm.mockClear();
    await user.click(screen.getByRole('button', { name: 'forzar' }));
    expect(confirm).not.toHaveBeenCalled();
    expect(window.location.hash).toBe('#/designer/x');
  });

  it('un cambio de hash externo se revierte si el usuario se queda', () => {
    window.location.hash = '#/designer/a';
    vi.spyOn(window, 'confirm').mockReturnValue(false);
    render(<Probe pending="Hay cambios." />);
    act(() => {
      window.history.pushState(null, '', '#/config');
      window.dispatchEvent(new HashChangeEvent('hashchange'));
    });
    expect(screen.getByLabelText('vista')).toHaveTextContent('designer');
    expect(window.location.hash).toBe('#/designer/a');
  });
});

describe('App: cambios pendientes al navegar', () => {
  it('con borrador de configuración sin guardar, «Diseñador» pregunta y puede cancelarse', async () => {
    window.location.hash = '#/config/classify-and-route';
    const confirm = vi.spyOn(window, 'confirm').mockReturnValue(false);
    const user = userEvent.setup();
    renderApp();
    await user.type(await screen.findByLabelText('Temperature', {}, { timeout: 8000 }), '0.9');
    await user.click(screen.getByRole('button', { name: 'Diseñador' }));
    expect(confirm).toHaveBeenCalledTimes(1);
    expect(window.location.hash).toBe('#/config/classify-and-route');
    expect(screen.getByLabelText('Temperature')).toHaveValue(0.9);

    confirm.mockReturnValue(true);
    await user.click(screen.getByRole('button', { name: 'Diseñador' }));
    await waitFor(() => expect(window.location.hash).toMatch(/^#\/designer/));
  });

  it('con el paquete sin guardar, abrir otro por el hash pregunta y, si se cancela, vuelve al abierto', async () => {
    window.location.hash = '#/designer/classify-and-route';
    const confirm = vi.spyOn(window, 'confirm').mockReturnValue(false);
    const user = userEvent.setup();
    renderApp();
    await waitFor(() => expect(screen.getByRole('combobox', { name: 'Paquete' })).toHaveValue('classify-and-route'));
    const palette = screen.getByRole('list', { name: 'Tipos de step' });
    await user.click(within(palette).getByRole('button', { name: 'ScriptStep' }));
    expect(screen.getByRole('status')).toHaveTextContent('Sin guardar');

    act(() => {
      window.history.pushState(null, '', '#/designer/refine-loop');
      window.dispatchEvent(new HashChangeEvent('hashchange'));
    });
    await waitFor(() => expect(confirm).toHaveBeenCalled());
    await waitFor(() => expect(window.location.hash).toBe('#/designer/classify-and-route'));
    expect(screen.getByRole('combobox', { name: 'Paquete' })).toHaveValue('classify-and-route');
    expect(screen.getByRole('status')).toHaveTextContent('Sin guardar');
  });
});

describe('Plugins instalados en la cabecera', () => {
  it('es una vista de la cabecera con contador, funciona sin paquete abierto y la paleta enlaza a ella', async () => {
    window.location.hash = '#/designer';
    const user = userEvent.setup();
    renderApp();

    await waitFor(() => expect(screen.getByLabelText('Paquete abierto')).toHaveTextContent('classify-and-route'));
    const button = await screen.findByRole('button', { name: /Plugins instalados/ });
    expect(button).toHaveTextContent(/\(\d+/);
    await user.click(button);
    expect(await screen.findByRole('heading', { name: 'Plugins instalados' }, { timeout: 8000 })).toBeInTheDocument();
    expect(window.location.hash).toBe('#/installed');
    expect(screen.getByRole('region', { name: 'Dónde se instalan' })).toBeInTheDocument();
  });
});
