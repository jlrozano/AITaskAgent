// Flujo de paquetes en la aplicación entera (API simulada): rutas, vista de configuración y Ctrl+S.
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it } from 'vitest';
import { createMockApi } from '../api/mock';
import { mockPackageId } from '../api/mockPackages';
import '../features/canvas/test/setupCanvas';
import { App } from './App';
import { AppProviders } from './providers';

function renderApp(options: Parameters<typeof createMockApi>[0] = {}) {
  const api = createMockApi({ latencyMs: 0, eventDelayMs: 0, ...options });
  const user = userEvent.setup();
  render(
    <AppProviders api={api}>
      <App />
    </AppProviders>,
  );
  return { api, user };
}

const title = () => screen.getByLabelText('Paquete abierto');
const panelStatus = () => screen.getByRole('status', { name: 'Estado del entorno' });

describe('App: paquetes', () => {
  it('la vista Configuración sin paquete abierto dice «Abre un paquete» y no abre ninguno por su cuenta', async () => {
    window.location.hash = '#/config';
    renderApp();
    // La primera vista de configuración descarga el módulo perezoso: más margen que el de por defecto.
    expect(await screen.findByText(/Abre un paquete para ver y editar su configuración/, {}, { timeout: 5000 })).toBeInTheDocument();
    expect(screen.getByRole('combobox', { name: 'Paquete' })).toHaveValue('');
    expect(title()).toHaveTextContent('Sin abrir');
  });

  it('#/config/<paquete> abre ese paquete y enseña su configuración', async () => {
    window.location.hash = '#/config/refine-loop';
    renderApp();
    expect(await screen.findByRole('tab', { name: 'Proveedores' })).toBeInTheDocument();
    await waitFor(() => expect(screen.getByRole('combobox', { name: 'Paquete' })).toHaveValue('refine-loop'));
    expect(screen.getByRole('heading', { name: 'Configuración de «refine-loop»' })).toBeInTheDocument();
    expect(window.location.hash).toBe('#/config/refine-loop');
  });

  it('cambiar de vista conserva el paquete en la URL y no pregunta aunque haya cambios sin guardar', async () => {
    window.location.hash = '#/designer/classify-and-route';
    const { user } = renderApp();
    await waitFor(() => expect(screen.getByRole('combobox', { name: 'Paquete' })).toHaveValue('classify-and-route'));
    await user.click(screen.getByRole('button', { name: 'Configuración' }));
    expect(window.location.hash).toBe('#/config/classify-and-route');
    await user.click(screen.getByRole('button', { name: 'Diseñador' }));
    expect(window.location.hash).toBe('#/designer/classify-and-route');
  });

  it('Ctrl+S con un borrador de configuración sin enviar lo envía, empaqueta y limpia el ●', async () => {
    window.location.hash = '#/config/classify-and-route';
    const { api, user } = renderApp();
    await user.type(await screen.findByLabelText('Temperature'), '0.9');
    expect(panelStatus()).toHaveTextContent('Cambios sin guardar');
    expect(title()).toHaveTextContent('classify-and-route ●');

    await user.keyboard('{Control>}s{/Control}');
    await waitFor(() => expect(panelStatus()).toHaveTextContent('Guardado'));
    await waitFor(() => expect(title()).toHaveTextContent(/^classify-and-route$/));

    // Está en el «zip»: cerrando sin descartar no queda nada pendiente y al reabrir sigue ahí.
    const id = mockPackageId('classify-and-route');
    await api.closePackage(id, false);
    await api.openPackage(id);
    expect((await api.getConfig(id)).Providers.OpenRouterBase?.Inference?.Temperature).toBe(0.9);
  });

  // El botón Guardar de la barra de la vista Configuración (no el del paquete).
  const savePanel = async (user: ReturnType<typeof userEvent.setup>) => {
    await user.click(within(panelStatus().parentElement as HTMLElement).getByRole('button', { name: 'Guardar' }));
  };

  it('guardar la configuración la escribe en el zip y no deja el paquete «sin guardar»', async () => {
    window.location.hash = '#/config/classify-and-route';
    const { api, user } = renderApp();
    await user.type(await screen.findByLabelText('Temperature'), '0.9');
    expect(title()).toHaveTextContent('classify-and-route ●');

    await savePanel(user);
    await waitFor(() => expect(panelStatus()).toHaveTextContent('Guardado'));
    await waitFor(() => expect(title()).toHaveTextContent(/^classify-and-route$/));

    // Sin pulsar Guardar paquete: cerrar sin descartar no se queja y al reabrir la configuración sigue ahí.
    const id = mockPackageId('classify-and-route');
    await api.closePackage(id, false);
    await api.openPackage(id);
    expect((await api.getConfig(id)).Providers.OpenRouterBase?.Inference?.Temperature).toBe(0.9);
  });

  it('guardar un prompt y la configuración desde el panel los escribe en el zip: no queda nada sin guardar', async () => {
    window.location.hash = '#/config/classify-and-route';
    const { api, user } = renderApp();
    await user.type(await screen.findByLabelText('Temperature'), '0.9');
    await user.click(screen.getByRole('tab', { name: 'Prompts' }));
    await user.type(screen.getByLabelText('Nombre del nuevo prompt'), 'pendiente');
    await user.click(screen.getByRole('button', { name: 'Añadir prompt' }));
    fireEvent.change(await screen.findByLabelText('Contenido del prompt pendiente'), { target: { value: 'Hola' } });

    await savePanel(user);
    await waitFor(() => expect(panelStatus()).toHaveTextContent('Guardado'));
    await waitFor(() => expect(title()).toHaveTextContent(/^classify-and-route$/));
    const id = mockPackageId('classify-and-route');
    await api.closePackage(id, false); // sin 409: el zip ya lo tiene todo
    await api.openPackage(id);
    expect((await api.getPrompt(id, 'pendiente')).text).toBe('Hola');
    expect((await api.getConfig(id)).Providers.OpenRouterBase?.Inference?.Temperature).toBe(0.9);
  });

  it('PUT del workflow actualiza el zip con solo su entrada; borrar un schema también', async () => {
    window.location.hash = '#/designer/classify-and-route';
    const { api } = renderApp();
    await waitFor(() => expect(screen.getByRole('combobox', { name: 'Paquete' })).toHaveValue('classify-and-route'));
    const id = mockPackageId('classify-and-route');
    const file = await api.getWorkflow(id);
    await api.saveWorkflow(id, { document: { ...file.document, name: 'renombrado' }, layout: file.layout });
    const [schema] = await api.listSchemas(id);
    await api.deleteSchema(id, schema!);
    await api.closePackage(id, false); // no hay nada pendiente
    await api.openPackage(id);
    expect((await api.getWorkflow(id)).document.name).toBe('renombrado');
    expect(await api.listSchemas(id)).not.toContain(schema);
  });

  it('un 409 al guardar la configuración abre el diálogo de conflicto y la deja pendiente', async () => {
    window.location.hash = '#/config/classify-and-route';
    const { api, user } = renderApp();
    await user.type(await screen.findByLabelText('Temperature'), '0.9');
    api.controls.touchSaved(mockPackageId('classify-and-route'));
    await savePanel(user);
    expect(await screen.findByRole('dialog', { name: /ha cambiado en el disco/ })).toBeInTheDocument();
    expect(title()).toHaveTextContent('classify-and-route ●');
  });

  it('un 409 al guardar con Ctrl+S abre el diálogo de conflicto', async () => {
    window.location.hash = '#/designer/classify-and-route';
    const { api, user } = renderApp();
    await waitFor(() => expect(screen.getByRole('combobox', { name: 'Paquete' })).toHaveValue('classify-and-route'));
    await api.savePrompt(mockPackageId('classify-and-route'), 'nuevo', 'x');
    api.controls.touchSaved(mockPackageId('classify-and-route'));
    await user.keyboard('{Control>}s{/Control}');
    expect(await screen.findByRole('dialog', { name: /ha cambiado en el disco/ })).toBeInTheDocument();
  });
});
