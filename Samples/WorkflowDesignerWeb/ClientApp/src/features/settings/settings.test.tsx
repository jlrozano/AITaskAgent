// «Ajustes» de la cabecera (§20.2): orígenes NuGet con su procedencia, alta/baja/activación, «Probar», guardado con los problemas del
// servidor, carpeta de caché y «Ver tamaño», sobre la API simulada.
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it } from 'vitest';
import { createMockApi, type MockApi } from '../../api/mock';
import { AppProviders } from '../../app/providers';
import { takePluginInstallRequest } from '../../shared/pluginInstall';
import { AppSettingsControl } from './AppSettingsControl';
import { formatBytes, sameEntries } from './settingsModel';

function mount() {
  const api: MockApi = createMockApi({ latencyMs: 0, eventDelayMs: 0 });
  const user = userEvent.setup();
  render(
    <AppProviders api={api}>
      <AppSettingsControl />
    </AppProviders>,
  );
  return { api, user };
}

async function openDialog(user: ReturnType<typeof userEvent.setup>) {
  await user.click(screen.getByRole('button', { name: 'Ajustes' }));
  return screen.findByRole('dialog', { name: 'Ajustes de la aplicación' });
}

describe('modelo', () => {
  it('compara listas de orígenes y da formato a los tamaños', () => {
    expect(sameEntries([{ name: 'a', source: 'x', enabled: true }], [{ name: 'a', source: 'x', enabled: true }])).toBe(true);
    expect(sameEntries([{ name: 'a', source: 'x', enabled: true }], [{ name: 'a', source: 'x', enabled: false }])).toBe(false);
    expect(sameEntries([], [{ name: 'a', source: 'x', enabled: true }])).toBe(false);
    expect(formatBytes(12)).toBe('12 B');
    expect(formatBytes(12_582_912)).toBe('12,0 MB');
  });
});

describe('Ajustes → Orígenes NuGet', () => {
  it('lista el origen del host sin poder editarlo y la caché por defecto', async () => {
    const { user } = mount();
    const dialog = await openDialog(user);

    const readOnly = await within(dialog).findByRole('list', { name: 'Orígenes de solo lectura' });
    expect(within(readOnly).getByText('configuración del host')).toBeInTheDocument();
    expect(within(dialog).queryByLabelText('Nombre del origen 1')).not.toBeInTheDocument();
    expect(within(dialog).getByRole('button', { name: 'Guardar ajustes' })).toBeDisabled();
    expect(within(dialog).getByLabelText('Carpeta de caché')).toHaveValue('');
  });

  it('añade un origen, lo prueba, guarda y lo deja como editable y activo', async () => {
    const { api, user } = mount();
    const dialog = await openDialog(user);
    await within(dialog).findByRole('list', { name: 'Orígenes de solo lectura' });

    await user.click(within(dialog).getByRole('button', { name: 'Añadir origen' }));
    await user.type(within(dialog).getByLabelText('Nombre del origen 1'), 'interno');
    await user.type(within(dialog).getByLabelText('Carpeta o URL del origen 1'), 'C:\\feeds\\interno');
    await user.click(within(dialog).getByRole('button', { name: 'Probar el origen 1' }));
    expect(await within(dialog).findByText(/Correcto: La carpeta existe y tiene 3 paquete/)).toBeInTheDocument();

    await user.type(within(dialog).getByLabelText('Carpeta de caché'), 'D:\\cache\\nuget');
    await user.click(within(dialog).getByRole('button', { name: 'Guardar ajustes' }));

    await waitFor(() => expect(within(dialog).getByRole('button', { name: 'Guardar ajustes' })).toBeDisabled());
    const saved = await api.getNugetSettings();
    expect(saved.sources).toEqual(['C:\\nuget\\feed', 'C:\\feeds\\interno']);
    expect(saved.cacheDirectory).toBe('D:\\cache\\nuget');
    expect(saved.cacheOrigin).toBe('settings');
    expect(within(dialog).getByLabelText('Nombre del origen 1')).toHaveValue('interno');
  });

  it('un origen desactivado se conserva pero no se usa', async () => {
    const { api, user } = mount();
    const dialog = await openDialog(user);
    await within(dialog).findByRole('list', { name: 'Orígenes de solo lectura' });
    await user.click(within(dialog).getByRole('button', { name: 'Añadir origen' }));
    await user.type(within(dialog).getByLabelText('Nombre del origen 1'), 'nuget.org');
    await user.type(within(dialog).getByLabelText('Carpeta o URL del origen 1'), 'https://api.nuget.org/v3/index.json');
    await user.click(within(dialog).getByLabelText('Origen 1 activo'));
    await user.click(within(dialog).getByRole('button', { name: 'Guardar ajustes' }));

    await waitFor(async () => expect((await api.getNugetSettings()).entries.some((e) => e.name === 'nuget.org' && !e.enabled)).toBe(true));
    expect((await api.getNugetSettings()).sources).toEqual(['C:\\nuget\\feed']);
  });

  it('enseña todos los problemas que devuelve el servidor y no guarda nada', async () => {
    const { api, user } = mount();
    const dialog = await openDialog(user);
    await within(dialog).findByRole('list', { name: 'Orígenes de solo lectura' });
    await user.click(within(dialog).getByRole('button', { name: 'Añadir origen' }));
    await user.type(within(dialog).getByLabelText('Carpeta o URL del origen 1'), 'http://a.example/index.json');
    await user.click(within(dialog).getByRole('button', { name: 'Guardar ajustes' }));

    const problems = await within(dialog).findByRole('list', { name: 'Problemas' });
    expect(within(problems).getByText(/falta el nombre/)).toBeInTheDocument();
    expect(within(problems).getByText(/solo se admiten URL https/)).toBeInTheDocument();
    expect((await api.getNugetSettings()).entries).toHaveLength(1);
  });

  it('quitar un origen lo borra al guardar; «Ver tamaño» cuenta la caché', async () => {
    const { api, user } = mount();
    await api.saveNugetSettings({ sources: [{ name: 'viejo', source: 'C:\\feeds\\viejo', enabled: true }], cacheDirectory: null });
    const dialog = await openDialog(user);
    await user.click(await within(dialog).findByRole('button', { name: 'Quitar el origen 1' }));
    await user.click(within(dialog).getByRole('button', { name: 'Guardar ajustes' }));
    await waitFor(async () => expect((await api.getNugetSettings()).entries).toHaveLength(1));

    await user.click(within(dialog).getByRole('button', { name: 'Ver tamaño' }));
    expect(await within(dialog).findByText('7 paquete(s), 42 fichero(s), 12,0 MB')).toBeInTheDocument();
  });
});

describe('Ajustes → Repositorio local y plugins', () => {
  it('la fila fija «Repositorio local» es de solo lectura, con su ruta y el botón «Añadir plugin…»', async () => {
    const { user } = mount();
    const dialog = await openDialog(user);
    const readOnly = await within(dialog).findByRole('list', { name: 'Orígenes de solo lectura' });
    const row = within(readOnly).getAllByRole('listitem')[0]!;
    expect(row).toHaveTextContent('Repositorio local');
    await waitFor(() => expect(row).toHaveTextContent('C:\\mock\\data\\nuget-repo'));
    expect(row).toHaveTextContent('plugins (siempre activo)');
    expect(within(row).getByRole('button', { name: /Añadir plugin…/ })).toBeInTheDocument();
    expect(within(row).queryByRole('textbox')).not.toBeInTheDocument();
    // El origen del host sigue ahí, detrás.
    expect(within(readOnly).getByText('configuración del host')).toBeInTheDocument();
  });

  it('subir desde Ajustes y pedir instalar cierra Ajustes y deja la petición para la vista «Plugins instalados»', async () => {
    window.location.hash = '#/designer';
    const { user } = mount();
    const dialog = await openDialog(user);
    await user.upload(await within(dialog).findByTestId('nupkg-files'), [new File([new Uint8Array(64)], 'Plain.Steps.1.0.0.nupkg')]);
    const upload = await screen.findByRole('dialog', { name: 'Añadir plugin' });
    await user.click(await within(upload).findByRole('button', { name: 'Instalar Plain.Steps 1.0.0' }));

    await waitFor(() => expect(screen.queryByRole('dialog', { name: 'Ajustes de la aplicación' })).not.toBeInTheDocument());
    expect(window.location.hash).toBe('#/installed');
    // Con el hash del archivo subido: la vista comprueba que lo que se instalaría es ese archivo.
    expect(takePluginInstallRequest()).toEqual({ id: 'Plain.Steps', version: '1.0.0', sha512: expect.stringMatching(/^sha512-/) });
  });

  it('avisa de una carpeta registrada como origen que no existe, y no de las que sí', async () => {
    const { api, user } = mount();
    await api.saveNugetSettings({
      sources: [
        { name: 'bien', source: 'C:\\feeds\\bien', enabled: true },
        { name: 'mal', source: 'C:\\feeds\\inexistente', enabled: true },
        { name: 'apagada', source: 'C:\\feeds\\missing-apagada', enabled: false },
        { name: 'web', source: 'https://nuget.example/v3/index.json', enabled: true },
      ],
      cacheDirectory: null,
    });
    const dialog = await openDialog(user);
    const warning = await within(dialog).findByText(/está registrada como origen pero no se puede usar/);
    expect(warning).toHaveTextContent('C:\\feeds\\inexistente');
    expect(warning).toHaveTextContent('La carpeta no existe.');
    expect(within(dialog).getAllByText(/está registrada como origen pero no se puede usar/)).toHaveLength(1);
  });
});
