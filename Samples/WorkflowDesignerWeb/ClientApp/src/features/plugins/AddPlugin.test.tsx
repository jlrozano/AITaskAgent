// «Añadir plugin…» (spec §5): el menú con «Archivo(s) .nupkg…» y «Carpeta…», la subida de un archivo por petición con su progreso, id, versión,
// hash, tamaño, «ya estaba» y las dependencias sin resolver; el encadenado con el diálogo de confianza; y el repositorio local con su baja.
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it } from 'vitest';
import type { WorkflowApi } from '../../api/client';
import { createMockApi, type MockApiOptions } from '../../api/mock';
import { AppProviders } from '../../app/providers';
import { PluginsView } from './PluginsView';
import { MAX_NUPKG_FILES } from './pluginModel';

function mount(options: MockApiOptions = {}, wrap?: (api: WorkflowApi) => void) {
  const api = createMockApi({ latencyMs: 0, eventDelayMs: 0, ...options });
  wrap?.(api);
  const user = userEvent.setup();
  render(
    <AppProviders api={api}>
      <PluginsView />
    </AppProviders>,
  );
  return { api, user };
}

const nupkg = (name: string, size = 1024) => new File([new Uint8Array(size)], name);
const plain = (name: string) => new File(['x'], name);

/** Registra cada archivo que llega a la API, en orden. */
function spyUploads(api: WorkflowApi): string[] {
  const names: string[] = [];
  const original = api.addPluginFile.bind(api);
  api.addPluginFile = (file) => {
    names.push((file as File).name);
    return original(file);
  };
  return names;
}

describe('Añadir plugin: el menú', () => {
  it('ofrece «Archivo(s) .nupkg…» y «Carpeta…»; el selector de archivos es múltiple y solo acepta .nupkg; el de carpeta es de directorios', async () => {
    const { user } = mount();
    await user.click(await screen.findByRole('button', { name: /Añadir plugin…/ }));
    const menu = screen.getByRole('menu', { name: 'Añadir plugin' });
    expect(within(menu).getAllByRole('menuitem').map((i) => i.textContent)).toEqual(['Archivo(s) .nupkg…', 'Carpeta…']);

    const files = screen.getByTestId('nupkg-files') as HTMLInputElement;
    expect(files.type).toBe('file');
    expect(files.multiple).toBe(true);
    expect(files.accept).toBe('.nupkg');
    const folder = screen.getByTestId('nupkg-folder') as HTMLInputElement;
    expect(folder.hasAttribute('webkitdirectory')).toBe(true);

    // Escape cierra el menú.
    await user.keyboard('{Escape}');
    expect(screen.queryByRole('menu')).not.toBeInTheDocument();
  });

  it('elegir una opción del menú abre el selector correspondiente', async () => {
    const { user } = mount();
    let clicked = '';
    for (const id of ['nupkg-files', 'nupkg-folder']) {
      (await screen.findByTestId(id)).addEventListener('click', (e) => {
        e.preventDefault();
        clicked = id;
      });
    }
    await user.click(screen.getByRole('button', { name: /Añadir plugin…/ }));
    await user.click(screen.getByRole('menuitem', { name: 'Carpeta…' }));
    expect(clicked).toBe('nupkg-folder');
    await user.click(screen.getByRole('button', { name: /Añadir plugin…/ }));
    await user.click(screen.getByRole('menuitem', { name: 'Archivo(s) .nupkg…' }));
    expect(clicked).toBe('nupkg-files');
  });
});

describe('Añadir plugin: subir archivos', () => {
  it('sube uno por petición y enseña id, versión, tamaño y hash de cada uno; subir no instala nada', async () => {
    let names: string[] = [];
    const { api, user } = mount({}, (a) => {
      names = spyUploads(a);
    });
    await user.upload(await screen.findByTestId('nupkg-files'), [nupkg('Acme.Core.1.0.0.nupkg', 2048), nupkg('Acme.Steps.1.2.0.nupkg', 18_432)]);

    const dialog = await screen.findByRole('dialog', { name: 'Añadir plugin' });
    await within(dialog).findByText(/Subida terminada: 2 de 2 en el repositorio local/);
    expect(names).toEqual(['Acme.Core.1.0.0.nupkg', 'Acme.Steps.1.2.0.nupkg']);
    const list = within(dialog).getByRole('list', { name: 'Archivos subidos' });
    const rows = within(list).getAllByRole('listitem');
    expect(rows[0]).toHaveTextContent('Acme.Core 1.0.0');
    expect(rows[0]).toHaveTextContent('2,0 KB');
    expect(rows[0]).toHaveTextContent(/sha512-[0-9a-zA-Z]{12}…/);
    expect(rows[1]).toHaveTextContent('Acme.Steps 1.2.0');
    expect(rows[1]).toHaveTextContent('18,0 KB');
    expect(rows[1]).toHaveTextContent('Depende de Acme.Core [1.0.0, )');
    expect(within(dialog).getByLabelText('Progreso de la subida')).toHaveAttribute('value', '2');
    // Core llegó antes que Steps: nada queda sin resolver.
    expect(within(dialog).queryByRole('alert', { name: 'Dependencias sin resolver' })).not.toBeInTheDocument();
    expect((await api.getPlugins()).plugins).toEqual([]);
    expect((await api.getPluginRepository()).packages).toHaveLength(2);
  });

  it('sin orígenes NuGet, una dependencia que ningún .nupkg del lote ni el repositorio trae sale con el aviso «sube también estos .nupkg»', async () => {
    const { user } = mount({ plugins: { offline: true } });
    await user.upload(await screen.findByTestId('nupkg-files'), [nupkg('Acme.Steps.1.2.0.nupkg')]);
    const dialog = await screen.findByRole('dialog', { name: 'Añadir plugin' });
    const warning = await within(dialog).findByRole('alert', { name: 'Dependencias sin resolver' });
    expect(warning).toHaveTextContent('Sube también estos .nupkg');
    expect(warning).toHaveTextContent('configura un origen NuGet');
    expect(warning).toHaveTextContent('Acme.Core [1.0.0, )');
    expect(warning).toHaveTextContent('la pide Acme.Steps');
  });

  it('con orígenes NuGet configurados, la dependencia que falta en el repositorio se anuncia como descarga al instalar', async () => {
    const { user } = mount();
    await user.upload(await screen.findByTestId('nupkg-files'), [nupkg('Acme.Steps.1.2.0.nupkg')]);
    const dialog = await screen.findByRole('dialog', { name: 'Añadir plugin' });
    const warning = await within(dialog).findByRole('alert', { name: 'Dependencias sin resolver' });
    expect(warning).toHaveTextContent('se buscarán y descargarán de los orígenes NuGet configurados');
    expect(warning).toHaveTextContent('Acme.Core [1.0.0, )');
  });

  it('el orden del lote no importa: si la dependencia llega después, deja de estar sin resolver', async () => {
    const { user } = mount();
    await user.upload(await screen.findByTestId('nupkg-files'), [nupkg('Acme.Steps.1.2.0.nupkg'), nupkg('Zzz.Core.1.0.0.nupkg'), nupkg('Acme.Core.1.0.0.nupkg')]);
    const dialog = await screen.findByRole('dialog', { name: 'Añadir plugin' });
    await within(dialog).findByText(/Subida terminada: 3 de 3/);
    expect(within(dialog).queryByRole('alert', { name: 'Dependencias sin resolver' })).not.toBeInTheDocument();
  });

  it('un archivo que ya estaba lleva «Ya estaba»; uno con otro contenido (409) y uno que no es un .nupkg salen con su error y no frenan al resto', async () => {
    const { api, user } = mount();
    await api.addPluginFile(nupkg('Plain.Steps.1.0.0.nupkg', 500));
    await user.upload(await screen.findByTestId('nupkg-files'), [
      nupkg('Plain.Steps.1.0.0.nupkg', 500),
      nupkg('Plain.Steps.1.0.0.nupkg'.replace('Plain', 'plain'), 777),
      nupkg('roto.nupkg'),
      nupkg('Otro.Steps.2.0.0.nupkg'),
    ]);
    const dialog = await screen.findByRole('dialog', { name: 'Añadir plugin' });
    await within(dialog).findByText(/Subida terminada: 2 de 4/);
    const rows = within(within(dialog).getByRole('list', { name: 'Archivos subidos' })).getAllByRole('listitem');
    const byName = (text: string) => rows.find((r) => r.textContent?.includes(text))!;
    expect(within(byName('Plain.Steps 1.0.0')).getByText('Ya estaba')).toBeInTheDocument();
    expect(byName('Otro.Steps 2.0.0')).toHaveAttribute('data-status', 'done');
    const failures = within(dialog).getAllByRole('alert').map((a) => a.textContent);
    expect(failures.some((t) => t?.includes('otro contenido'))).toBe(true);
    expect(failures.some((t) => t?.includes('No es un .nupkg válido'))).toBe(true);
    expect(within(dialog).getByText(/2 con error/)).toBeInTheDocument();
  });

  it('al terminar ofrece instalar cada uno: «Instalar…» cierra el diálogo y abre el de confianza del plugin', async () => {
    const { user } = mount();
    await user.upload(await screen.findByTestId('nupkg-files'), [nupkg('Acme.Core.1.0.0.nupkg'), nupkg('Acme.Steps.1.2.0.nupkg')]);
    const dialog = await screen.findByRole('dialog', { name: 'Añadir plugin' });
    const install = within(dialog).getByRole('region', { name: 'Instalar' });
    expect(install).toHaveTextContent('Subir no instala nada');
    await user.click(await within(install).findByRole('button', { name: 'Instalar Acme.Steps 1.2.0' }));

    const trust = await screen.findByRole('dialog', { name: 'Confiar en un plugin' });
    expect(trust).toHaveTextContent('Acme.Steps');
    expect(trust).toHaveTextContent('1.2.0');
    expect(screen.queryByRole('dialog', { name: 'Añadir plugin' })).not.toBeInTheDocument();
    await user.click(within(trust).getByRole('button', { name: 'Confiar e instalar' }));
    expect(await screen.findByRole('region', { name: 'Resultado de instalar Acme.Steps' })).toBeInTheDocument();
  });
});

describe('Añadir plugin: lo que se instalaría es otro archivo', () => {
  it('si el servidor propone instalar otro contenido con el id y la versión del .nupkg subido, no ofrece confiar y explica qué hacer', async () => {
    const { user } = mount({}, (api) => {
      // Lo que haría un backend con ese id y versión ya instalados (o en caché) con otros bytes.
      const original = api.installPlugin.bind(api);
      api.installPlugin = async (body) => {
        const outcome = await original(body);
        return outcome.kind === 'pending' ? { ...outcome, pending: { ...outcome.pending, sha512: `sha512-${'Z'.repeat(86)}==` } } : outcome;
      };
    });
    await user.upload(await screen.findByTestId('nupkg-files'), [nupkg('Acme.Steps.1.2.0.nupkg')]);
    const dialog = await screen.findByRole('dialog', { name: 'Añadir plugin' });
    await user.click(await within(within(dialog).getByRole('region', { name: 'Instalar' })).findByRole('button', { name: 'Instalar Acme.Steps 1.2.0' }));

    const alert = await screen.findByText(/no es el archivo que subiste/);
    expect(alert).toHaveTextContent('sha512-ZZZZZZZZZZZZ…');
    expect(alert).toHaveTextContent('Sube el paquete con otra versión');
    expect(screen.queryByRole('dialog', { name: 'Confiar en un plugin' })).not.toBeInTheDocument();
  });
});

describe('Añadir plugin: ya instalado', () => {
  it('un .nupkg cuya versión ya está instalada y cargada dice «Ya instalado» y no ofrece «Instalar…»; otro no instalado sí', async () => {
    const { user } = mount({ plugins: { installed: ['Plain.Steps'] } });
    await screen.findByRole('listitem', { name: 'Plugin Plain.Steps' });
    await user.upload(await screen.findByTestId('nupkg-files'), [nupkg('Plain.Steps.1.0.0.nupkg'), nupkg('Acme.Core.1.0.0.nupkg')]);
    const dialog = await screen.findByRole('dialog', { name: 'Añadir plugin' });
    const install = await within(dialog).findByRole('region', { name: 'Instalar' });
    expect(within(install).getByText('Ya instalado')).toBeInTheDocument();
    expect(within(install).queryByRole('button', { name: 'Instalar Plain.Steps 1.0.0' })).not.toBeInTheDocument();
    expect(within(install).getByRole('button', { name: 'Instalar Acme.Core 1.0.0' })).toBeInTheDocument();
    // El paquete se queda en el repositorio local aunque no se instale.
    expect(within(dialog).getByRole('list', { name: 'Archivos subidos' })).toHaveTextContent('Plain.Steps 1.0.0');
  });
});

describe('Añadir plugin: una carpeta', () => {
  it('filtra los .nupkg, ignora el resto y lo dice', async () => {
    let names: string[] = [];
    const { user } = mount({}, (a) => {
      names = spyUploads(a);
    });
    await user.upload(await screen.findByTestId('nupkg-folder'), [nupkg('b.steps.1.0.0.nupkg'), plain('LEEME.txt'), nupkg('a.core.1.0.0.nupkg'), plain('notas.md')]);
    const dialog = await screen.findByRole('dialog', { name: 'Añadir plugin' });
    await within(dialog).findByText(/Subida terminada: 2 de 2/);
    expect(names).toEqual(['a.core.1.0.0.nupkg', 'b.steps.1.0.0.nupkg']);
    expect(within(dialog).getByText('2 fichero(s) de la carpeta no son .nupkg y se ignoraron.')).toBeInTheDocument();
  });

  it(`con más de ${MAX_NUPKG_FILES} .nupkg no sube ninguno y explica el tope`, async () => {
    let names: string[] = [];
    const { user } = mount({}, (a) => {
      names = spyUploads(a);
    });
    const many = Array.from({ length: MAX_NUPKG_FILES + 1 }, (_, i) => nupkg(`p${i}.pkg.1.0.0.nupkg`, 1));
    await user.upload(await screen.findByTestId('nupkg-folder'), many);
    expect(await screen.findByRole('alert')).toHaveTextContent(`el tope es ${MAX_NUPKG_FILES}`);
    expect(screen.queryByRole('dialog', { name: 'Añadir plugin' })).not.toBeInTheDocument();
    expect(names).toEqual([]);
  });

  it('una carpeta sin ningún .nupkg lo dice y no abre el diálogo', async () => {
    const { user } = mount();
    await user.upload(await screen.findByTestId('nupkg-folder'), [plain('LEEME.txt')]);
    expect(await screen.findByRole('alert')).toHaveTextContent('La carpeta no contiene ningún archivo .nupkg.');
    expect(screen.queryByRole('dialog', { name: 'Añadir plugin' })).not.toBeInTheDocument();
  });
});

describe('Repositorio local', () => {
  it('lista los .nupkg subidos con su carpeta; «Instalar…» abre la confianza y «Quitar» los saca sin tocar lo instalado', async () => {
    const { api, user } = mount({ plugins: { demo: true } });
    const region = await screen.findByRole('region', { name: 'Repositorio local' });
    expect(region).toHaveTextContent('C:\\mock\\data\\nuget-repo');
    const acme = within(region).getByRole('listitem', { name: 'Paquete Acme.Steps 1.2.0' });
    expect(acme).toHaveTextContent('18,0 KB');
    expect(within(region).getByRole('listitem', { name: 'Paquete Acme.Core 1.0.0' })).toBeInTheDocument();

    await user.click(within(region).getByRole('button', { name: 'Quitar Acme.Core 1.0.0 del repositorio' }));
    const confirm = await screen.findByRole('dialog', { name: 'Quitar del repositorio' });
    expect(confirm).toHaveTextContent('No toca lo que ya está instalado');
    await user.click(within(confirm).getByRole('button', { name: 'Quitar' }));
    await waitFor(() => expect(within(region).queryByRole('listitem', { name: 'Paquete Acme.Core 1.0.0' })).not.toBeInTheDocument());
    expect((await api.getPlugins()).plugins.some((p) => p.id === 'Acme.Steps')).toBe(true);
    // Sin Acme.Core el paquete ya avisa de que su dependencia no está.
    expect(within(region).getByRole('listitem', { name: 'Paquete Acme.Steps 1.2.0' })).toHaveTextContent('(no está en el repositorio)');
  });

  it('un repositorio vacío lo dice', async () => {
    mount();
    expect(await screen.findByText('No hay ningún .nupkg en el repositorio.')).toBeInTheDocument();
  });
});
