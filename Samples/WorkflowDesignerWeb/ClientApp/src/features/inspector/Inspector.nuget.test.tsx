// «Paquetes NuGet» del paquete en los ajustes del workflow (§16): declarar, guardar, restaurar con su lock y sus hashes, el error de una
// declaración inválida y la confianza que pide restaurar en un paquete ajeno (el diálogo lista los paquetes).
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { useEffect, useRef } from 'react';
import { describe, expect, it } from 'vitest';
import { createMockApi } from '../../api/mock';
import { mockPackageId } from '../../api/mockPackages';
import type { WorkflowDocumentDto } from '../../api/types';
import { AppProviders } from '../../app/providers';
import { PackagePrompts } from '../packages/PackagePrompts';
import { useCatalog, useEnvironment, usePackages, useWorkflow } from '../../state';
import { Inspector } from './Inspector';

const FIRST = 'classify-and-route';
const DOC: WorkflowDocumentDto = { name: 'nuget-doc', steps: [{ id: 'cs', type: 'CSharpStep', properties: { code: 'return call.Ok(1);' } }] };

function Boot() {
  const { actions } = useWorkflow();
  const { open, current } = usePackages();
  const catalog = useCatalog();
  const env = useEnvironment();
  const started = useRef(false);
  useEffect(() => {
    void open(FIRST);
  }, [open]);
  const ready = !catalog.loading && current !== null && env.environment !== null;
  useEffect(() => {
    if (!ready || started.current) return;
    started.current = true;
    actions.load(DOC, null, { fileName: current!.name });
  }, [ready, actions, current]);
  return null;
}

function mount() {
  const api = createMockApi({ latencyMs: 0, eventDelayMs: 0 });
  const user = userEvent.setup();
  render(
    <AppProviders api={api}>
      <Boot />
      <Inspector />
      <PackagePrompts />
    </AppProviders>,
  );
  return { api, user };
}

const section = () => screen.findByRole('region', { name: 'Paquetes NuGet' });

describe('Inspector: paquetes NuGet del paquete', () => {
  it('sin declaraciones lo dice y no deja restaurar', async () => {
    mount();

    const nuget = await section();

    expect(await within(nuget).findByLabelText('Estado de NuGet')).toHaveTextContent('El paquete no declara paquetes NuGet.');
    expect(within(nuget).getByRole('button', { name: 'Restaurar' })).toBeDisabled();
  });

  it('se añade un paquete, se guarda, se restaura y el lock enseña la versión exacta con su hash', async () => {
    const { api, user } = mount();
    const nuget = await section();
    await within(nuget).findByLabelText('Estado de NuGet');

    await user.click(within(nuget).getByRole('button', { name: 'Añadir paquete' }));
    await user.type(within(nuget).getByLabelText('Id del paquete 1'), 'Humanizer.Core');
    await user.type(within(nuget).getByLabelText('Versión del paquete 1'), '2.14.1');
    expect(within(nuget).getByText('Cambios sin guardar.')).toBeInTheDocument();

    await user.click(within(nuget).getByRole('button', { name: 'Guardar paquetes' }));
    await waitFor(() => expect(within(nuget).getByLabelText('Estado de NuGet')).toHaveTextContent('Sin restaurar'));
    expect((await api.getNuget(mockPackageId(FIRST))).requires).toEqual([{ id: 'Humanizer.Core', version: '2.14.1' }]);

    await user.click(within(nuget).getByRole('button', { name: 'Restaurar' }));
    await waitFor(() => expect(within(nuget).getByLabelText('Estado de NuGet')).toHaveTextContent('Restaurado.'));
    const lock = within(nuget).getByLabelText('Lock de NuGet');
    expect(lock).toHaveTextContent('Humanizer.Core 2.14.1');
    expect(lock).toHaveTextContent(/sha512 [A-Za-z0-9+/]{12}/);
    expect(within(nuget).getByRole('button', { name: 'Resolver de nuevo' })).toBeInTheDocument();
  });

  it('restaurar con cambios sin guardar guarda primero', async () => {
    const { api, user } = mount();
    const nuget = await section();
    await within(nuget).findByLabelText('Estado de NuGet');
    await user.click(within(nuget).getByRole('button', { name: 'Añadir paquete' }));
    await user.type(within(nuget).getByLabelText('Id del paquete 1'), 'Serilog');
    await user.type(within(nuget).getByLabelText('Versión del paquete 1'), '3.1.1');

    await user.click(within(nuget).getByRole('button', { name: 'Restaurar' }));

    await waitFor(() => expect(within(nuget).getByLabelText('Estado de NuGet')).toHaveTextContent('Restaurado.'));
    expect((await api.getNuget(mockPackageId(FIRST))).lock!.packages[0]!.id).toBe('Serilog');
  });

  it('una versión flotante se rechaza con el motivo del servidor y no se guarda', async () => {
    const { api, user } = mount();
    const nuget = await section();
    await within(nuget).findByLabelText('Estado de NuGet');
    await user.click(within(nuget).getByRole('button', { name: 'Añadir paquete' }));
    await user.type(within(nuget).getByLabelText('Id del paquete 1'), 'Serilog');
    await user.type(within(nuget).getByLabelText('Versión del paquete 1'), '3.*');

    await user.click(within(nuget).getByRole('button', { name: 'Guardar paquetes' }));

    expect(await within(nuget).findByRole('alert')).toHaveTextContent('floating versions');
    expect((await api.getNuget(mockPackageId(FIRST))).requires).toEqual([]);
  });

  it('un paquete que no se encuentra deja el error del servidor y sigue sin restaurar', async () => {
    const { user } = mount();
    const nuget = await section();
    await within(nuget).findByLabelText('Estado de NuGet');
    await user.click(within(nuget).getByRole('button', { name: 'Añadir paquete' }));
    await user.type(within(nuget).getByLabelText('Id del paquete 1'), 'GhostPackage');
    await user.type(within(nuget).getByLabelText('Versión del paquete 1'), '1.0.0');

    await user.click(within(nuget).getByRole('button', { name: 'Restaurar' }));

    expect(await within(nuget).findByRole('alert')).toHaveTextContent("'GhostPackage'");
    expect(within(nuget).getByLabelText('Estado de NuGet')).toHaveTextContent('Sin restaurar');
  });

  it('en un paquete ajeno restaurar pide confiar y el diálogo lista el paquete con su estado', async () => {
    const { api, user } = mount();
    const nuget = await section();
    await within(nuget).findByLabelText('Estado de NuGet');
    const id = mockPackageId(FIRST);
    await api.saveWorkflow(id, { document: DOC, layout: { version: 1, positions: {} } });
    await api.saveNuget(id, [{ id: 'Humanizer.Core', version: '2.14.1' }]);
    api.controls.setUntrusted(id, true);
    // El editor aún no sabe que hay algo declarado: la fila se escribe a mano y «Restaurar» la guarda antes de pedir confianza.
    await user.click(within(nuget).getByRole('button', { name: 'Añadir paquete' }));
    await user.type(within(nuget).getByLabelText('Id del paquete 1'), 'Humanizer.Core');
    await user.type(within(nuget).getByLabelText('Versión del paquete 1'), '2.14.1');

    await user.click(within(nuget).getByRole('button', { name: 'Restaurar' }));

    const dialog = await screen.findByRole('dialog', { name: /¿Confiar en/ });
    const packages = within(dialog).getByRole('region', { name: 'Paquetes NuGet' });
    expect(packages).toHaveTextContent('Humanizer.Core');
    expect(packages).toHaveTextContent('se cargan en el proceso del backend');
    expect(packages).toHaveTextContent('sin restaurar');
    expect(dialog).not.toHaveTextContent('No declara servidores MCP');

    await user.click(within(dialog).getByRole('button', { name: 'Confiar y ejecutar' }));
    await waitFor(() => expect(within(nuget).getByLabelText('Estado de NuGet')).toHaveTextContent('Restaurado.'));
  });
});
