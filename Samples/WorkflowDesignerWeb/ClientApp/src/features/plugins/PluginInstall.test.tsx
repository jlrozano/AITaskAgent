// Instalar plugins en dos pasos (mostrar, confiar), cancelar, 409, errores del servidor, resultado, quitar, revisar una carpeta pendiente y
// buscar de nuevo, todo sobre la API simulada; con la paleta al lado para ver el catálogo vivo.
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it, vi } from 'vitest';
import { ApiError, type WorkflowApi } from '../../api/client';
import { createMockApi, type MockApiOptions } from '../../api/mock';
import { pluginHash } from '../../api/mockPlugins';
import type { InstallPluginRequest } from '../../api/types';
import { AppProviders } from '../../app/providers';
import { onOpenAppSettings } from '../../shared/appSettings';
import { requestPluginInstall } from '../../shared/pluginInstall';
import { StepPalette } from '../palette';
import { PluginsView } from './PluginsView';

function mount(options: MockApiOptions = {}, wrap?: (api: WorkflowApi) => void) {
  const api = createMockApi({ latencyMs: 0, eventDelayMs: 0, ...options });
  wrap?.(api);
  const user = userEvent.setup();
  render(
    <AppProviders api={api}>
      <PluginsView />
      <StepPalette />
    </AppProviders>,
  );
  return { api, user };
}

async function fillAndInstall(user: ReturnType<typeof userEvent.setup>, id: string, version: string) {
  await user.type(await screen.findByLabelText('Id del paquete NuGet'), id);
  await user.type(screen.getByLabelText('Versión'), version);
  await user.click(screen.getByRole('button', { name: 'Instalar' }));
}

/** Registra cada POST que llega a la API (sin cambiar lo que hace). */
function spyInstall(api: WorkflowApi): InstallPluginRequest[] {
  const calls: InstallPluginRequest[] = [];
  const original = api.installPlugin.bind(api);
  api.installPlugin = (body) => {
    calls.push(body);
    return original(body);
  };
  return calls;
}

describe('Plugins: instalar de NuGet', () => {
  it('flujo completo: instalar muestra el diálogo de confianza; confiar instala, enseña el resultado y la paleta gana los steps con su insignia', async () => {
    const { user } = mount();
    expect(await screen.findByText(/^No hay plugins\./)).toBeInTheDocument();
    await fillAndInstall(user, 'Acme.Steps', '1.2.0');

    const dialog = await screen.findByRole('dialog', { name: 'Confiar en un plugin' });
    expect(dialog).toHaveTextContent('Este plugin ejecuta código en el proceso del backend');
    expect(dialog).toHaveTextContent('Acme.Steps');
    expect(dialog).toHaveTextContent('1.2.0');
    expect(within(dialog).getByText('NuGet')).toBeInTheDocument();
    expect(dialog).toHaveTextContent('SHA-512 del .nupkg');
    expect(dialog).toHaveTextContent(pluginHash('Acme.Steps', '1.2.0'));
    expect(dialog).toHaveTextContent('Acme.Core 1.0.0');
    expect(dialog).toHaveTextContent(pluginHash('Acme.Core', '1.0.0'));
    expect(dialog).toHaveTextContent('Acme.Steps.dll');
    // Lo que aporta, leído sin cargarlo.
    const contributions = within(dialog).getByRole('region', { name: 'Qué aporta' });
    expect(within(contributions).getByRole('list', { name: 'Pasos' })).toHaveTextContent('AcmeEcho Acme.Steps.EchoStep');
    expect(within(contributions).getByRole('list', { name: 'Hooks y validadores' })).toHaveTextContent('Acme.Audit');
    expect(within(contributions).getByRole('list', { name: 'Tipos de respuesta' })).toHaveTextContent('AcmeReply');
    // Nada se cargó todavía: el catálogo (paleta) no tiene los steps.
    expect(screen.queryByRole('button', { name: /AcmeEcho/ })).not.toBeInTheDocument();

    await user.click(within(dialog).getByRole('button', { name: 'Confiar e instalar' }));

    const result = await screen.findByRole('region', { name: 'Resultado de instalar Acme.Steps' });
    expect(result).toHaveTextContent('AcmeEcho');
    expect(result).toHaveTextContent('Acme.Steps.EchoStep');
    expect(result).toHaveTextContent('Acme.Steps.StepHelpers: no es público');
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    const card = await screen.findByRole('listitem', { name: 'Plugin Acme.Steps' });
    expect(card).toHaveTextContent('Acme.Steps 1.2.0');
    expect(within(card).getByText('NuGet')).toBeInTheDocument();
    expect(within(card).getByText('Cargado')).toBeInTheDocument();
    expect(within(card).getByRole('list', { name: 'Steps de Acme.Steps' })).toHaveTextContent('Devuelve el texto recibido tal cual.');
    // Catálogo refrescado: la paleta muestra los steps nuevos, marcados «Plugin» con el id.
    const echo = await screen.findByRole('button', { name: /AcmeEcho/ });
    expect(within(echo).getByText('Plugin')).toHaveAttribute('title', 'Acme.Steps');
    expect(screen.getByRole('button', { name: /^GroupStep/ })).not.toHaveTextContent('Plugin');
  });

  it('cancelar en el diálogo de confianza no instala nada y no envía ninguna aprobación', async () => {
    let calls: InstallPluginRequest[] = [];
    const { user } = mount({}, (api) => {
      calls = spyInstall(api);
    });
    await fillAndInstall(user, 'Acme.Steps', '1.2.0');
    const dialog = await screen.findByRole('dialog', { name: 'Confiar en un plugin' });
    await user.click(within(dialog).getByRole('button', { name: 'Cancelar' }));

    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
    expect(calls).toEqual([{ origin: 'nuget', id: 'Acme.Steps', version: '1.2.0' }]);
    expect(screen.queryByRole('listitem', { name: 'Plugin Acme.Steps' })).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: /AcmeEcho/ })).not.toBeInTheDocument();
  });

  it('el segundo paso aprueba exactamente lo mostrado: hash y cierre', async () => {
    let calls: InstallPluginRequest[] = [];
    const { user } = mount({}, (api) => {
      calls = spyInstall(api);
    });
    await fillAndInstall(user, 'Acme.Steps', '1.2.0');
    await user.click(within(await screen.findByRole('dialog', { name: 'Confiar en un plugin' })).getByRole('button', { name: 'Confiar e instalar' }));
    await screen.findByRole('region', { name: 'Resultado de instalar Acme.Steps' });
    expect(calls).toHaveLength(2);
    expect(calls[1]).toEqual({ origin: 'nuget', id: 'Acme.Steps', version: '1.2.0', approvedSha512: pluginHash('Acme.Steps', '1.2.0'), approvedClosure: expect.stringMatching(/^sha256-/) });
  });

  it('valida id y versión en el cliente: no viaja nada y no aparece el diálogo', async () => {
    let calls: InstallPluginRequest[] = [];
    const { user } = mount({}, (api) => {
      calls = spyInstall(api);
    });
    await user.click(await screen.findByRole('button', { name: 'Instalar' }));
    expect(await screen.findByText('Escribe el id del paquete NuGet.')).toBeInTheDocument();
    expect(screen.getByText(/Hace falta una versión/)).toBeInTheDocument();
    await user.type(screen.getByLabelText('Id del paquete NuGet'), '-mal id');
    await user.type(screen.getByLabelText('Versión'), '1.*');
    expect(screen.getByText(/no es un id de NuGet válido/)).toBeInTheDocument();
    expect(screen.getByText(/es flotante/)).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Instalar' }));
    expect(calls).toEqual([]);
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
  });

  it('409 trust_stale: se enseña lo de ahora con el aviso y nunca se instala a ciegas', async () => {
    const { user } = mount({}, (api) => {
      const original = api.installPlugin.bind(api);
      let second = false;
      api.installPlugin = async (body) => {
        if (body.approvedSha512 && !second) {
          second = true;
          const fresh = await original({ ...body, approvedSha512: undefined, approvedClosure: undefined });
          if (fresh.kind !== 'pending') throw new Error('se esperaba pending');
          return { kind: 'stale', message: 'otra cosa', pending: { ...fresh.pending, version: '1.2.0' } };
        }
        return original(body);
      };
    });
    await fillAndInstall(user, 'Acme.Steps', '1.2.0');
    await user.click(within(await screen.findByRole('dialog', { name: 'Confiar en un plugin' })).getByRole('button', { name: 'Confiar e instalar' }));

    const dialog = await screen.findByRole('dialog', { name: 'Confiar en un plugin' });
    expect(within(dialog).getAllByRole('alert').some((a) => a.textContent?.includes('no coincide con lo que el servidor tiene ahora'))).toBe(true);
    expect(screen.queryByRole('listitem', { name: 'Plugin Acme.Steps' })).not.toBeInTheDocument();
  });

  it('un 400 del servidor se enseña bajo el formulario; un 422 deja el motivo del cargador', async () => {
    const { user } = mount({}, (api) => {
      api.installPlugin = async (body) => {
        if (body.id === 'Raro') throw new ApiError(400, 'bad', [], { code: 'invalid_plugin', problems: ['El id no vale.', 'La versión tampoco.'] });
        return createMockApi({ latencyMs: 0, eventDelayMs: 0 }).installPlugin(body);
      };
    });
    await fillAndInstall(user, 'Raro', '1.0.0');
    const list = await screen.findByRole('alert', { name: 'El servidor rechazó la petición' });
    expect(list).toHaveTextContent('El id no vale.');
    expect(list).toHaveTextContent('La versión tampoco.');

    await user.clear(screen.getByLabelText('Id del paquete NuGet'));
    await user.type(screen.getByLabelText('Id del paquete NuGet'), 'Ghost.Steps');
    await user.click(screen.getByRole('button', { name: 'Instalar' }));
    const failure = await screen.findByText('No se instaló.');
    expect(failure.closest('div')).toHaveTextContent('configura un origen NuGet que lo tenga o sube también ese .nupkg');
    expect(failure.closest('div')).toHaveTextContent('nuget-not-found');
  });

  it('un plugin que choca (collision) falla entero y se dice por qué', async () => {
    const { user } = mount();
    await fillAndInstall(user, 'Clash.Steps', '1.0.0');
    const failure = await screen.findByText('No se instaló.');
    expect(failure.closest('div')).toHaveTextContent('Choca con otro dueño');
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
  });

  it('quitar pide confirmación, avisa del reinicio y deja la tarjeta como «Reinicio necesario»', async () => {
    const { user } = mount({ plugins: { installed: ['Plain.Steps'] } });
    await user.click(await screen.findByRole('button', { name: 'Quitar Plain.Steps' }));
    const dialog = await screen.findByRole('dialog', { name: 'Quitar plugin' });
    expect(dialog).toHaveTextContent('Hace falta reiniciar el backend');
    await user.click(within(dialog).getByRole('button', { name: 'Quitar' }));
    // Cargado y quitado: la tarjeta sigue, en «Reinicio necesario», hasta reiniciar (como el servidor).
    const gone = await screen.findByRole('listitem', { name: 'Plugin Plain.Steps' });
    await waitFor(() => expect(gone).toHaveAttribute('data-state', 'restart-required'));
    expect(gone).toHaveTextContent('desaparecerá al reiniciar');
    expect(within(gone).queryByRole('button', { name: 'Quitar Plain.Steps' })).not.toBeInTheDocument();
    expect(await screen.findByText(/«Plain.Steps» quitado; reinicia el backend/)).toBeInTheDocument();
    expect(screen.getByText('Hay cambios que solo se aplican al reiniciar el backend.')).toBeInTheDocument();
  });

  it('sin orígenes remotos avisa y lleva a Ajustes → Orígenes NuGet', async () => {
    const { user } = mount({ plugins: { offline: true } });
    const opened = vi.fn();
    const off = onOpenAppSettings(opened);
    expect(await screen.findByText(/No hay orígenes NuGet remotos/)).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Ajustes → Orígenes NuGet' }));
    expect(opened).toHaveBeenCalledTimes(1);
    off();
  });

  it('una petición de instalar hecha desde fuera (Ajustes) abre el diálogo de confianza al montar la vista', async () => {
    requestPluginInstall('Acme.Steps', '1.2.0');
    mount();
    const dialog = await screen.findByRole('dialog', { name: 'Confiar en un plugin' });
    expect(dialog).toHaveTextContent('Acme.Steps');
    expect(window.location.hash).toBe('#/installed');
  });
});

describe('Plugins: carpetas', () => {
  it('«Buscar de nuevo» descubre las carpetas: la nueva queda pendiente de confianza y la que choca sale con error', async () => {
    const { user } = mount();
    await screen.findByText(/^No hay plugins\./);
    await user.click(screen.getByRole('button', { name: 'Buscar de nuevo en las carpetas' }));

    const pending = await screen.findByRole('listitem', { name: 'Plugin ExamplePlugin' });
    expect(within(pending).getByText('Pendiente de confianza')).toBeInTheDocument();
    expect(within(pending).getByText('Carpeta', { selector: '.pl-badge' })).toBeInTheDocument();
    const broken = screen.getByRole('listitem', { name: 'Plugin Broken.Tools' });
    expect(within(broken).getByText('Error')).toBeInTheDocument();
  });

  it('revisar una carpeta pendiente enseña origen, carpeta, hash del árbol y lo que aporta; confiar la carga con aprobación de carpeta', async () => {
    let calls: InstallPluginRequest[] = [];
    const { user } = mount({ plugins: { demo: true } }, (api) => {
      calls = spyInstall(api);
    });
    const card = await screen.findByRole('listitem', { name: 'Plugin ExamplePlugin' });
    await user.click(within(card).getByRole('button', { name: 'Revisar' }));

    const dialog = await screen.findByRole('dialog', { name: 'Confiar en un plugin' });
    expect(within(dialog).getByText('Carpeta', { selector: '.pl-badge' })).toBeInTheDocument();
    expect(dialog).toHaveTextContent('C:\\mock\\workspace\\plugins\\ExamplePlugin');
    expect(dialog).toHaveTextContent('SHA-512 del árbol');
    expect(dialog).toHaveTextContent('El hash cubre todos los ficheros de la carpeta');
    const contributions = within(dialog).getByRole('region', { name: 'Qué aporta' });
    expect(within(contributions).getByRole('list', { name: 'Pasos' })).toHaveTextContent('ExampleUppercase');
    expect(within(contributions).getByRole('list', { name: 'Configuración' })).toHaveTextContent('ExamplePlugin.Configuration');
    expect(dialog).toHaveTextContent('No trae dependencias propias.');

    await user.click(within(dialog).getByRole('button', { name: 'Confiar e instalar' }));
    await waitFor(() => expect(within(screen.getByRole('listitem', { name: 'Plugin ExamplePlugin' })).getByText('Cargado')).toBeInTheDocument());
    expect(calls).toHaveLength(1);
    expect(calls[0]).toMatchObject({ origin: 'folder', folder: 'C:\\mock\\workspace\\plugins\\ExamplePlugin', approvedSha512: expect.stringMatching(/^sha512-/) });
    expect(calls[0]).not.toHaveProperty('approvedClosure');
    expect(await screen.findByRole('button', { name: /ExampleUppercase/ })).toBeInTheDocument();
  });
});
