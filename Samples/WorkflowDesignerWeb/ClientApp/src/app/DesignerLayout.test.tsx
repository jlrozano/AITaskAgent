// Panel lateral único: pestañas Pasos/Inspector, raíl, memoria en localStorage y cambio al Inspector al seleccionar.
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { useEffect } from 'react';
import { beforeEach, describe, expect, it } from 'vitest';
import { createMockApi } from '../api/mock';
import '../features/canvas/test/setupCanvas';
import { useWorkflow, usePackages } from '../state';
import { DesignerLayout } from './DesignerLayout';
import { AppProviders } from './providers';

function Harness() {
  const { open } = usePackages();
  const { actions, fileName } = useWorkflow();
  useEffect(() => {
    void open('classify-and-route');
  }, [open]);
  return (
    <>
      <span data-testid="file">{fileName ?? ''}</span>
      <button onClick={() => actions.select('classify')}>seleccionar-classify</button>
    </>
  );
}

function renderLayout() {
  return render(
    <AppProviders api={createMockApi({ latencyMs: 0, eventDelayMs: 0 })}>
      <Harness />
      <DesignerLayout />
    </AppProviders>,
  );
}

const tab = (name: string) => screen.getByRole('tab', { name });
const STORAGE_KEY = 'workflowDesigner.sidePanel.v1';

beforeEach(() => window.localStorage.clear());

describe('panel lateral único', () => {
  it('Pasos e Inspector son pestañas independientes (una visible a la vez), con teclado; abre en Pasos', async () => {
    const user = userEvent.setup();
    renderLayout();
    expect(tab('Pasos')).toHaveAttribute('aria-selected', 'true');
    expect(tab('Inspector')).toHaveAttribute('aria-selected', 'false');
    expect(await screen.findByRole('list', { name: 'Tipos de step' })).toBeVisible();
    expect(screen.getByRole('tabpanel', { name: 'Pasos' })).toBeVisible();

    await user.click(tab('Inspector'));
    expect(tab('Inspector')).toHaveAttribute('aria-selected', 'true');
    expect(screen.queryByRole('list', { name: 'Tipos de step' })).not.toBeInTheDocument();
    expect(screen.getByRole('tabpanel', { name: 'Inspector' })).toBeVisible();

    // Teclado: flecha izquierda sobre la pestaña enfocada vuelve a Pasos.
    tab('Inspector').focus();
    await user.keyboard('{ArrowLeft}');
    expect(tab('Pasos')).toHaveAttribute('aria-selected', 'true');
    expect(await screen.findByRole('list', { name: 'Tipos de step' })).toBeVisible();
  });

  it('seleccionar un step pasa a la pestaña Inspector', async () => {
    const user = userEvent.setup();
    renderLayout();
    expect(tab('Pasos')).toHaveAttribute('aria-selected', 'true');
    await waitFor(() => expect(screen.getByTestId('file')).toHaveTextContent('classify-and-route'));
    await user.click(screen.getByRole('button', { name: 'seleccionar-classify' }));
    expect(tab('Inspector')).toHaveAttribute('aria-selected', 'true');
    expect(await screen.findByRole('heading', { name: 'classify' })).toBeInTheDocument();
  });

  it('añadir un step desde la paleta (que lo selecciona) no te saca de Pasos', async () => {
    const user = userEvent.setup();
    renderLayout();
    await waitFor(() => expect(screen.getByTestId('file')).toHaveTextContent('classify-and-route'));
    const palette = await screen.findByRole('list', { name: 'Tipos de step' });
    await user.click(within(palette).getByRole('button', { name: 'ScriptStep' }));
    expect(tab('Pasos')).toHaveAttribute('aria-selected', 'true');
    expect(await screen.findByRole('list', { name: 'Tipos de step' })).toBeVisible();
  });

  it('la columna se pliega a un raíl que la reabre en la pestaña pulsada, y todo se recuerda', async () => {
    const user = userEvent.setup();
    const first = renderLayout();
    await user.click(tab('Inspector'));
    await user.click(screen.getByRole('button', { name: 'Plegar panel lateral' }));
    expect(screen.queryByRole('complementary', { name: 'Panel lateral' })).not.toBeInTheDocument();
    expect(screen.getByRole('navigation', { name: 'Panel lateral plegado' })).toBeInTheDocument();
    expect(JSON.parse(window.localStorage.getItem(STORAGE_KEY)!)).toMatchObject({ collapsed: true, tab: 'inspector' });
    first.unmount();

    // Recarga: sigue plegado, y el raíl reabre en la pestaña que se pida.
    renderLayout();
    expect(screen.getByRole('navigation', { name: 'Panel lateral plegado' })).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Abrir Pasos' }));
    expect(screen.queryByRole('navigation', { name: 'Panel lateral plegado' })).not.toBeInTheDocument();
    expect(tab('Pasos')).toHaveAttribute('aria-selected', 'true');
    await user.click(screen.getByRole('button', { name: 'Plegar panel lateral' }));
    await user.click(screen.getByRole('button', { name: 'Abrir Inspector' }));
    expect(tab('Inspector')).toHaveAttribute('aria-selected', 'true');
  });

  it('sin almacenamiento disponible funciona igual', async () => {
    const user = userEvent.setup();
    const original = Storage.prototype.setItem;
    Storage.prototype.setItem = () => {
      throw new Error('bloqueado');
    };
    try {
      renderLayout();
      await user.click(tab('Inspector'));
      expect(tab('Inspector')).toHaveAttribute('aria-selected', 'true');
    } finally {
      Storage.prototype.setItem = original;
    }
  });
});
