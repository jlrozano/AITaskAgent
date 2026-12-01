// Pestañas «Almacenamiento» y «Herramientas» del panel de entorno sobre la API simulada.
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it } from 'vitest';
import type { WorkflowApi } from '../../api/client';
import { createMockApi } from '../../api/mock';
import { mockPackageId } from '../../api/mockPackages';
import { AppProviders } from '../../app/providers';
import { OpenPackage } from '../../test/OpenPackage';
import { EnvironmentPanel } from './EnvironmentPanel';

const PKG = mockPackageId('classify-and-route');

function renderPanel() {
  const api: WorkflowApi = createMockApi({ latencyMs: 0, eventDelayMs: 0 });
  const user = userEvent.setup();
  render(
    <AppProviders api={api}>
      <OpenPackage name="classify-and-route" />
      <EnvironmentPanel />
    </AppProviders>,
  );
  return { api, user };
}

/** `user.type` interpreta las llaves como teclas especiales: los `${VAR}` se pegan. */
async function paste(user: ReturnType<typeof userEvent.setup>, element: HTMLElement, text: string) {
  await user.click(element);
  await user.paste(text);
}
const status = () => screen.getByRole('status', { name: 'Estado del entorno' });
const openTab = async (user: ReturnType<typeof userEvent.setup>, name: string) => user.click(await screen.findByRole('tab', { name }));
const save = (user: ReturnType<typeof userEvent.setup>) => user.click(screen.getByRole('button', { name: 'Guardar' }));

describe('pestaña Almacenamiento', () => {
  it('existe, explica qué se guarda y muestra el almacén del entorno', async () => {
    const { user } = renderPanel();
    await openTab(user, 'Almacenamiento');
    expect(screen.getByText(/no sobreviven a un reinicio/)).toBeInTheDocument();
    expect(screen.getByText(/relativas son relativas al workspace/)).toBeInTheDocument();
    expect(screen.getByLabelText('Tipo de contexto')).toHaveValue('file');
    expect(screen.getByLabelText(/Carpeta de contexto/)).toHaveValue('runs/context');
    expect(screen.getByLabelText('Tipo de conversación')).toHaveValue('memory');
    expect(screen.queryByLabelText(/Carpeta de conversación/)).not.toBeInTheDocument();
    expect(within(screen.getByLabelText('Tipo de contexto')).getAllByRole('option').map((o) => o.textContent)).toEqual(['memory', 'file']);
    expect(within(screen.getByLabelText('Tipo de conversación')).getAllByRole('option').map((o) => o.textContent)).toEqual(['memory', 'file', 'yaml']);
  });

  it('un tipo distinto de memoria exige carpeta y bloquea el guardado hasta darla', async () => {
    const { api, user } = renderPanel();
    await openTab(user, 'Almacenamiento');
    await user.selectOptions(screen.getByLabelText('Tipo de conversación'), 'yaml');
    expect(status()).toHaveTextContent('Cambios sin guardar');
    expect(screen.getByRole('alert')).toHaveTextContent('necesita una carpeta');
    await save(user);
    expect((await api.getConfig(PKG)).Storage!.Conversation!.Type).toBe('memory');

    await user.type(screen.getByLabelText(/Carpeta de conversación/), 'runs/conversations');
    // El mensaje junto al campo desaparece (el aviso del intento de guardar anterior puede seguir a la vista).
    expect(screen.queryByText(/necesita una carpeta/, { selector: 'p' })).not.toBeInTheDocument();
    await save(user);
    await waitFor(() => expect(status()).toHaveTextContent('Guardado'));
    expect((await api.getConfig(PKG)).Storage!.Conversation).toEqual({ Type: 'yaml', Directory: 'runs/conversations' });
  });

  it('volver a memoria oculta la carpeta y no la envía', async () => {
    const { api, user } = renderPanel();
    await openTab(user, 'Almacenamiento');
    await user.selectOptions(screen.getByLabelText('Tipo de contexto'), 'memory');
    expect(screen.queryByLabelText(/Carpeta de contexto/)).not.toBeInTheDocument();
    await save(user);
    await waitFor(() => expect(status()).toHaveTextContent('Guardado'));
    // Todo en memoria es lo habitual: la sección no se escribe.
    expect((await api.getConfig(PKG)).Storage).toBeUndefined();
  });
});

describe('pestaña Herramientas', () => {
  it('FileTools: activado, raíz vacía con su ayuda y carpetas adicionales con ${VAR}', async () => {
    const { api, user } = renderPanel();
    await openTab(user, 'Herramientas');
    expect(screen.getByRole('checkbox', { name: 'Activado' })).toBeChecked();
    expect(screen.getByLabelText('Carpeta raíz')).toHaveValue('');
    expect(screen.getByText(/Vacío = la carpeta desde la que se ejecuta el servidor/)).toBeInTheDocument();
    expect(screen.getByLabelText('Carpetas adicionales 1')).toHaveValue('${HOME}/docs');

    await user.click(screen.getByRole('button', { name: 'Añadir a «Carpetas adicionales»' }));
    await paste(user, screen.getByLabelText('Carpetas adicionales 2'), '${DATA}/in');
    await user.click(screen.getByRole('button', { name: 'Quitar Carpetas adicionales 1' }));
    await user.type(screen.getByLabelText('Carpeta raíz'), 'C:/work');
    await save(user);
    await waitFor(() => expect(status()).toHaveTextContent('Guardado'));
    expect((await api.getConfig(PKG)).FileTools).toEqual({ Enabled: true, RootDirectory: 'C:/work', AdditionalAllowedDirectories: ['${DATA}/in'] });
  });

  it('desactivar FileTools oculta sus campos y se guarda como Enabled false', async () => {
    const { api, user } = renderPanel();
    await openTab(user, 'Herramientas');
    await user.click(screen.getByRole('checkbox', { name: 'Activado' }));
    expect(screen.queryByLabelText('Carpeta raíz')).not.toBeInTheDocument();
    await save(user);
    await waitFor(() => expect(status()).toHaveTextContent('Guardado'));
    expect((await api.getConfig(PKG)).FileTools!.Enabled).toBe(false);
  });

  it('MCP: muestra el servidor, sus secretos como «Valor guardado» y deja cambiarlos sin revelar el valor', async () => {
    const { api, user } = renderPanel();
    await openTab(user, 'Herramientas');
    expect(within(screen.getByRole('list', { name: 'Servidores MCP' })).getByRole('button', { name: 'docs' })).toBeInTheDocument();
    expect(screen.getByLabelText('Comando *')).toHaveValue('npx');
    expect(screen.getByLabelText('Argumentos 2')).toHaveValue('@example/docs-mcp');
    // Variables de entorno: DOCS_TOKEN guardado, REGION con referencia en claro.
    expect(screen.getByLabelText('Variables de entorno: nombre 1')).toHaveValue('DOCS_TOKEN');
    expect(screen.getByLabelText('Variables de entorno: valor 1')).toHaveTextContent('Valor guardado');
    expect(screen.getByLabelText('Variables de entorno: valor 2')).toHaveValue('${DOCS_REGION}');

    await user.click(screen.getByRole('button', { name: 'Cambiar Variables de entorno: valor 1' }));
    const input = screen.getByLabelText('Variables de entorno: valor 1');
    expect(input).toHaveAttribute('type', 'password');
    await user.type(input, 'super-secreto');
    await save(user);
    await waitFor(() => expect(status()).toHaveTextContent('Guardado'));
    const saved = await api.getConfig(PKG);
    expect(saved.Mcp![0]!.EnvironmentVariables).toEqual({ DOCS_TOKEN: '********', REGION: '${DOCS_REGION}' });
    expect(JSON.stringify(saved)).not.toContain('super-secreto');
    expect(screen.getByLabelText('Variables de entorno: valor 1')).toHaveTextContent('Valor guardado');
    expect(document.body.innerHTML).not.toContain('super-secreto');
  });

  it('una referencia ${VAR} se escribe en claro (campo de texto) y no es un secreto', async () => {
    const { user } = renderPanel();
    await openTab(user, 'Herramientas');
    await user.click(screen.getByRole('button', { name: 'Añadir a «Variables de entorno»' }));
    const value = screen.getByLabelText('Variables de entorno: valor 3');
    await paste(user, value, '${TOKEN}');
    expect(value).toHaveAttribute('type', 'text');
  });

  it('transporte HTTP: pide URL y cabeceras secretas; valida el nombre repetido', async () => {
    const { api, user } = renderPanel();
    await openTab(user, 'Herramientas');
    await user.click(screen.getByRole('button', { name: 'Añadir servidor MCP' }));
    expect(screen.getByRole('note')).toHaveTextContent('solo usa el primero');
    await user.selectOptions(screen.getByLabelText('Transporte'), 'StreamableHttp');
    expect(screen.getByLabelText('URL *')).toBeInTheDocument();
    expect(screen.queryByLabelText('Comando *')).not.toBeInTheDocument();
    await user.type(screen.getByLabelText('URL *'), 'https://mcp.test');
    await user.click(screen.getByRole('button', { name: 'Añadir a «Cabeceras»' }));
    await user.type(screen.getByLabelText('Cabeceras: nombre 1'), 'Authorization');
    await user.type(screen.getByLabelText('Cabeceras: valor 1'), 'Bearer abc');
    expect(screen.getByLabelText('Cabeceras: valor 1')).toHaveAttribute('type', 'password');

    await user.clear(screen.getByLabelText(/Nombre/));
    await user.type(screen.getByLabelText(/Nombre/), 'DOCS');
    expect(screen.getAllByRole('alert').some((a) => a.textContent?.includes('Ya hay un servidor MCP llamado'))).toBe(true);
    await save(user);
    expect((await api.getConfig(PKG)).Mcp).toHaveLength(1);

    await user.clear(screen.getByLabelText(/Nombre/));
    await user.type(screen.getByLabelText(/Nombre/), 'remote');
    await save(user);
    await waitFor(() => expect(status()).toHaveTextContent('Guardado'));
    const saved = await api.getConfig(PKG);
    expect(saved.Mcp![1]).toMatchObject({ Name: 'remote', TransportType: 'StreamableHttp', Url: 'https://mcp.test', Headers: { Authorization: '********' } });
    expect(JSON.stringify(saved)).not.toContain('Bearer abc');
  });

  it('con un solo servidor no hay aviso de «solo el primero»', async () => {
    const { user } = renderPanel();
    await openTab(user, 'Herramientas');
    expect(screen.queryByRole('note')).not.toBeInTheDocument();
  });
});
