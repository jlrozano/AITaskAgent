// Control «Workspace» de la cabecera y diálogo «Abrir workspace»: nombre y ruta, git, recientes, abrir, crear, errores,
// confirmaciones (cambios sin enviar y 409 unsaved_changes) y reinicio del estado al cambiar.
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { useEffect } from 'react';
import { describe, expect, it } from 'vitest';
import type { WorkflowApi } from '../../api/client';
import { createMockApi, type MockApiOptions } from '../../api/mock';
import { MOCK_DEFAULT_WORKSPACE } from '../../api/mockWorkspace';
import { AppProviders } from '../../app/providers';
import { usePackages, useRun, useWorkflow } from '../../state';
import { WorkspaceControl } from './WorkspaceControl';

const FIRST = 'classify-and-route';
const OTHER = 'D:\\clientes\\acme';

function Probe({ open }: { open?: string | null }) {
  const packages = usePackages();
  const { actions, fileName } = useWorkflow();
  const run = useRun();
  useEffect(() => {
    if (open) void packages.open(open);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);
  return (
    <>
      <span data-testid="file">{fileName ?? ''}</span>
      <span data-testid="dirty">{String(packages.dirty)}</span>
      <span data-testid="run-status">{run.status}</span>
      <span data-testid="hash">{window.location.hash}</span>
      <button type="button" onClick={() => actions.setName('tocado')}>
        ensuciar documento
      </button>
      <button type="button" onClick={() => void run.start({ text: 'hola' })}>
        ejecutar
      </button>
    </>
  );
}

function mount(options: MockApiOptions = {}, open: string | null = FIRST, wrap?: (api: WorkflowApi) => WorkflowApi) {
  const real = createMockApi({ latencyMs: 0, eventDelayMs: 0, workspace: { otherWorkspaces: [OTHER] }, ...options });
  const api = wrap ? wrap(real) : real;
  const user = userEvent.setup();
  render(
    <AppProviders api={api}>
      <Probe open={open} />
      <WorkspaceControl />
    </AppProviders>,
  );
  return { api: real, user };
}

const control = () => screen.findByRole('button', { name: /Workspace:/ });
const dialog = () => screen.findByRole('dialog', { name: 'Abrir workspace' });
const ready = () => waitFor(() => expect(screen.getByTestId('file')).toHaveTextContent(FIRST));
const pathField = (dlg: HTMLElement) => within(dlg).getByLabelText('Ruta del workspace') as HTMLInputElement;

describe('control de la cabecera', () => {
  it('muestra el nombre y la ruta abreviada, con la completa en el tooltip', async () => {
    mount({}, null);
    const button = await control();
    expect(button).toHaveTextContent('default');
    expect(button).toHaveTextContent('…');
    expect(button).toHaveAttribute('title', MOCK_DEFAULT_WORKSPACE);
  });

  it('no se pinta si el servidor no tiene la ruta (servidor anterior)', async () => {
    mount({}, null, (api) => ({
      ...api,
      getWorkspace: () => Promise.reject(new Error('404')),
    }));
    await new Promise((resolve) => setTimeout(resolve, 20));
    expect(screen.queryByRole('button', { name: /Workspace:/ })).not.toBeInTheDocument();
  });

  it('dentro de un repositorio git lo marca en el botón y deja el aviso permanente en el diálogo', async () => {
    const { user } = mount({ workspace: { workspace: 'C:\\repo\\ws', gitRoots: ['C:\\repo'] } }, null);
    const button = await control();
    expect(button.getAttribute('title')).toContain('repositorio git');
    expect(within(button).getByLabelText('Dentro de un repositorio git')).toBeInTheDocument();
    await user.click(button);
    const dlg = await dialog();
    expect(within(dlg).getByRole('alert')).toHaveTextContent('dentro de un repositorio: las claves cifradas podrían subirse');
    expect(within(dlg).getByRole('alert')).toHaveTextContent('C:\\repo');
  });

  it('fuera de un repositorio no hay aviso', async () => {
    const { user } = mount({}, null);
    await user.click(await control());
    const dlg = await dialog();
    expect(within(dlg).queryByRole('alert')).not.toBeInTheDocument();
    expect(within(dlg).getByText('ejemplo')).toBeInTheDocument();
  });
});

describe('abrir y crear', () => {
  it('abre un workspace por su ruta: cambia el control, cierra el diálogo y deja la aplicación sin paquete ni ruta', async () => {
    const { user } = mount();
    await ready();
    await user.click(await control());
    const dlg = await dialog();
    await user.type(pathField(dlg), OTHER);
    await user.click(within(dlg).getByRole('button', { name: 'Abrir' }));

    await waitFor(() => expect(screen.getByRole('button', { name: /Workspace:/ })).toHaveTextContent('acme'));
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    // Estado reiniciado: sin paquete abierto, ruta de vuelta a la lista.
    expect(screen.getByTestId('file')).toHaveTextContent('');
    expect(screen.getByTestId('hash')).toHaveTextContent('#/designer');
    expect(screen.getByTestId('run-status')).toHaveTextContent('idle');
  });

  it('«Crear aquí» crea y abre un workspace nuevo, y Enter en el campo abre', async () => {
    const { user, api } = mount({}, null);
    await user.click(await control());
    let dlg = await dialog();
    await user.type(pathField(dlg), 'D:\\nuevo');
    await user.click(within(dlg).getByRole('button', { name: 'Crear aquí' }));
    await waitFor(() => expect(screen.getByRole('button', { name: /Workspace:/ })).toHaveTextContent('nuevo'));
    expect((await api.getWorkspace()).path).toBe('D:\\nuevo');

    await user.click(screen.getByRole('button', { name: /Workspace:/ }));
    dlg = await dialog();
    await user.type(pathField(dlg), `${MOCK_DEFAULT_WORKSPACE}{Enter}`);
    await waitFor(() => expect(screen.getByRole('button', { name: /Workspace:/ })).toHaveTextContent('default'));
  });

  it('la lista de recientes abre con un clic; el abierto y los que ya no existen no se pueden elegir', async () => {
    const { user, api } = mount({ workspace: { otherWorkspaces: [OTHER] } }, null);
    await api.openWorkspace({ path: OTHER });
    await api.openWorkspace({ path: MOCK_DEFAULT_WORKSPACE });
    await user.click(await control());
    const dlg = await dialog();
    const list = within(dlg).getByRole('list', { name: 'Workspaces recientes' });
    const items = within(list).getAllByRole('button');
    expect(items[0]).toBeDisabled();
    expect(items[0]).toHaveTextContent('abierto');
    await user.click(within(list).getByRole('button', { name: /acme/ }));
    await waitFor(() => expect(screen.getByRole('button', { name: /Workspace:/ })).toHaveTextContent('acme'));
  });

  it('un error del servidor se enseña en el diálogo y nada cambia', async () => {
    const { user } = mount({}, null);
    await user.click(await control());
    const dlg = await dialog();
    await user.type(pathField(dlg), 'relativa');
    await user.click(within(dlg).getByRole('button', { name: 'Abrir' }));
    expect(await within(dlg).findByText(/debe ser absoluta/)).toBeInTheDocument();
    expect(screen.getByRole('button', { name: /Workspace:/ })).toHaveTextContent('default');

    await user.clear(pathField(dlg));
    await user.type(pathField(dlg), 'D:\\no-existe');
    await user.click(within(dlg).getByRole('button', { name: 'Abrir' }));
    expect(await within(dlg).findByText(/no parece un workspace/)).toBeInTheDocument();
  });

  it('con una ejecución en curso el servidor responde 409 y el mensaje queda en el diálogo', async () => {
    const { user } = mount({ eventDelayMs: 60_000 });
    await ready();
    await user.click(screen.getByRole('button', { name: 'ejecutar' }));
    await waitFor(() => expect(screen.getByTestId('run-status')).toHaveTextContent('running'));
    await user.click(await control());
    const dlg = await dialog();
    await user.type(pathField(dlg), OTHER);
    await user.click(within(dlg).getByRole('button', { name: 'Abrir' }));
    expect(await within(dlg).findByText(/ejecución en curso/)).toBeInTheDocument();
    expect(screen.getByRole('button', { name: /Workspace:/ })).toHaveTextContent('default');
    expect(screen.getByTestId('file')).toHaveTextContent(FIRST);
  });
});

describe('confirmaciones', () => {
  it('con cambios sin enviar en pantalla pide confirmar antes de llamar al servidor; cancelar no cambia nada', async () => {
    const { user, api } = mount();
    await ready();
    await user.click(screen.getByRole('button', { name: 'ensuciar documento' }));
    await waitFor(() => expect(screen.getByTestId('dirty')).toHaveTextContent('true'));
    await user.click(await control());
    const dlg = await dialog();
    await user.type(pathField(dlg), OTHER);
    await user.click(within(dlg).getByRole('button', { name: 'Abrir' }));

    const confirm = await screen.findByRole('dialog', { name: 'Cambios sin guardar' });
    expect((await api.getWorkspace()).path).toBe(MOCK_DEFAULT_WORKSPACE);
    await user.click(within(confirm).getByRole('button', { name: 'Cancelar' }));
    expect((await api.getWorkspace()).path).toBe(MOCK_DEFAULT_WORKSPACE);
    expect(screen.getByTestId('file')).toHaveTextContent(FIRST);

    await user.click(within(dlg).getByRole('button', { name: 'Abrir' }));
    await user.click(within(await screen.findByRole('dialog', { name: 'Cambios sin guardar' })).getByRole('button', { name: 'Descartar y abrir' }));
    await waitFor(() => expect(screen.getByRole('button', { name: /Workspace:/ })).toHaveTextContent('acme'));
    expect(screen.getByTestId('file')).toHaveTextContent('');
  });

  it('el 409 unsaved_changes del servidor lista los paquetes y «Descartar y abrir» repite con discard', async () => {
    const { user, api } = mount();
    await ready();
    const [pkg] = (await api.listPackages()).filter((p) => p.name === FIRST);
    api.controls.touchSaved(pkg!.id!);
    // Una edición que el zip no acepta (409): queda pendiente en la copia de trabajo, que el cliente no considera sin enviar.
    await expect(api.saveConfig(pkg!.id!, { Providers: {}, Profiles: {}, DefaultProfile: 'x' })).rejects.toMatchObject({ status: 409 });
    expect(screen.getByTestId('dirty')).toHaveTextContent('false');

    await user.click(await control());
    const dlg = await dialog();
    await user.type(pathField(dlg), OTHER);
    await user.click(within(dlg).getByRole('button', { name: 'Abrir' }));

    const confirm = await screen.findByRole('dialog', { name: 'Cambios sin guardar' });
    expect(within(confirm).getByText(FIRST)).toBeInTheDocument();
    expect((await api.getWorkspace()).path).toBe(MOCK_DEFAULT_WORKSPACE);
    await user.click(within(confirm).getByRole('button', { name: 'Descartar y abrir' }));
    await waitFor(() => expect(screen.getByRole('button', { name: /Workspace:/ })).toHaveTextContent('acme'));
    expect((await api.getWorkspace()).path).toBe(OTHER);
  });
});
