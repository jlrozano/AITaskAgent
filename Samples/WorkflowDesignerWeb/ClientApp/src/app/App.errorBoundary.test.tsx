// Si la vista de Configuración falla (render o carga del módulo), la app no queda en blanco: cabecera viva, mensaje y reintento.
import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createMockApi } from '../api/mock';
import '../features/canvas/test/setupCanvas';

const state = vi.hoisted(() => ({ attempts: 0 }));
vi.mock('../features/environment', () => {
  state.attempts += 1;
  if (state.attempts === 1) throw new SyntaxError("does not provide an export named 'classifyApiKey'");
  return { EnvironmentPanel: () => <p>panel de entorno sano</p> };
});

beforeEach(() => {
  window.location.hash = '#/config';
  vi.spyOn(console, 'error').mockImplementation(() => undefined);
});
afterEach(() => vi.restoreAllMocks());

describe('App: vista de Configuración rota', () => {
  it('muestra el error con Reintentar, mantiene la cabecera y se recupera', async () => {
    const { App } = await import('./App');
    const { AppProviders } = await import('./providers');
    render(
      <AppProviders api={createMockApi({ latencyMs: 0, eventDelayMs: 0 })}>
        <App />
      </AppProviders>,
    );
    const alert = await screen.findByRole('alert');
    expect(alert).toHaveTextContent('«Configuración» ha fallado');
    expect(screen.getByRole('button', { name: 'Diseñador' })).toBeInTheDocument();
    await userEvent.click(screen.getByRole('button', { name: 'Reintentar' }));
    expect(await screen.findByText('panel de entorno sano')).toBeInTheDocument();
  });
});
