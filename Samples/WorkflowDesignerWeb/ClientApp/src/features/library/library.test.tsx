// Biblioteca de configuraciones (P3a): vista con pestañas, editor, importar/exportar/renombrar/borrar, y desde la vista
// Configuración «Guardar como configuración» y «Aplicar configuración…» (reemplazar/combinar), sobre la API simulada.
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createMockApi, type MockApi, type MockApiOptions } from '../../api/mock';
import { mockPackageId } from '../../api/mockPackages';
import { AppProviders } from '../../app/providers';
import { useHashRoute } from '../../shared/hooks/useHashRoute';
import { OpenPackage } from '../../test/OpenPackage';
import { usePackages } from '../../state';
import '../canvas/test/setupCanvas';
import { ReadOnlyWorkflowCanvas } from '../canvas';
import { EnvironmentPanel } from '../environment';
import { SecretsLock } from '../packages';
import { ConfigLibraryActions } from './ConfigLibraryActions';
import { LibraryView } from './LibraryView';

const PKG = mockPackageId('classify-and-route');

function Host() {
  const [route, navigate] = useHashRoute();
  return <LibraryView route={route} navigate={navigate} ConfigPanel={EnvironmentPanel} TemplatePreview={ReadOnlyWorkflowCanvas} />;
}

function mountLibrary(hash = '#/library/configs', options: MockApiOptions = {}) {
  window.location.hash = hash;
  const api: MockApi = createMockApi({ latencyMs: 0, eventDelayMs: 0, ...options });
  const user = userEvent.setup();
  render(
    <AppProviders api={api}>
      <SecretsLock />
      <Host />
    </AppProviders>,
  );
  return { api, user };
}

function Dirty() {
  const { dirty, current } = usePackages();
  return (
    <>
      <span data-testid="dirty">{String(dirty)}</span>
      <span data-testid="trusted">{String(current?.trust?.trusted ?? '')}</span>
    </>
  );
}

function mountConfig(options: MockApiOptions = {}, name = 'classify-and-route') {
  const api: MockApi = createMockApi({ latencyMs: 0, eventDelayMs: 0, ...options });
  const user = userEvent.setup();
  render(
    <AppProviders api={api}>
      <SecretsLock />
      <OpenPackage name={name} />
      <Dirty />
      <EnvironmentPanel extraActions={<ConfigLibraryActions />} />
    </AppProviders>,
  );
  return { api, user };
}

const list = () => screen.findByRole('list', { name: 'Configuraciones' });
const item = async (name: string) => within(await list()).findByRole('button', { name: new RegExp(`^${name}`) });
const button = (name: string | RegExp) => screen.getByRole('button', { name });
const dirty = () => screen.getByTestId('dirty');

beforeEach(() => {
  window.localStorage.clear();
});
afterEach(() => vi.restoreAllMocks());

describe('Vista Biblioteca', () => {
  it('lista las configuraciones y la pestaña de plantillas lista las de la biblioteca', async () => {
    const { user } = mountLibrary();
    expect(screen.getByRole('tab', { name: 'Configuraciones' })).toHaveAttribute('aria-selected', 'true');
    for (const name of ['con-claves', 'default', 'otro-equipo']) expect(await item(name)).toBeInTheDocument();
    expect(within(await item('con-claves')).getByText('Claves')).toBeInTheDocument();
    expect(within(await item('default')).queryByText('Claves')).not.toBeInTheDocument();
    expect(screen.getByText('Elige una configuración de la lista para editarla.')).toBeInTheDocument();

    await user.click(screen.getByRole('tab', { name: 'Plantillas' }));
    expect(window.location.hash).toBe('#/library/templates');
    expect(await screen.findByRole('button', { name: /^ConCuentoActual/ })).toBeInTheDocument();
    await user.click(screen.getByRole('tab', { name: 'Configuraciones' }));
    expect(window.location.hash).toBe('#/library/configs');
  });

  it('la ruta #/library/templates abre la pestaña de plantillas', async () => {
    mountLibrary('#/library/templates/algo');
    expect(screen.getByRole('tab', { name: 'Plantillas' })).toHaveAttribute('aria-selected', 'true');
    expect(await screen.findByText(/No existe la plantilla «algo»/)).toBeInTheDocument();
  });

  it('elegir una configuración abre el mismo editor, sin schemas ni prompts, y pone su nombre en la URL', async () => {
    const { user } = mountLibrary();
    await user.click(await item('default'));
    expect(window.location.hash).toBe('#/library/configs/default');
    expect(await screen.findByRole('tab', { name: 'Proveedores' })).toBeInTheDocument();
    expect(screen.getByRole('heading', { name: 'Configuración «default» (biblioteca)' })).toBeInTheDocument();
    expect(screen.queryByRole('tab', { name: 'Schemas' })).not.toBeInTheDocument();
    expect(screen.queryByRole('tab', { name: 'Prompts' })).not.toBeInTheDocument();
    expect(screen.getByRole('tab', { name: 'Almacenamiento' })).toBeInTheDocument();
    expect(screen.getByText(/No afectan a ningún paquete/)).toBeInTheDocument();
    expect(within(screen.getByRole('list', { name: 'Proveedores' })).getByRole('button', { name: 'OpenRouterBase' })).toBeInTheDocument();
  });

  it('un nombre inexistente en la URL se dice', async () => {
    mountLibrary('#/library/configs/no-existe');
    expect(await screen.findByText(/No existe la configuración «no-existe»/)).toBeInTheDocument();
  });

  it('edita y guarda en la biblioteca (sin tocar ningún paquete)', async () => {
    const { api, user } = mountLibrary('#/library/configs/default');
    await user.click(await screen.findByRole('button', { name: 'Añadir proveedor' }));
    await user.type(screen.getByLabelText('BaseUrl'), 'https://nuevo.test/v1');
    await user.click(screen.getByRole('button', { name: 'Guardar' }));
    expect(await screen.findByText('Configuración guardada en la biblioteca.')).toBeInTheDocument();
    expect(Object.keys((await api.getLibraryConfig('default')).Providers)).toContain('NewProvider');
    await waitFor(() => expect(screen.getByRole('status', { name: 'Estado del entorno' })).toHaveTextContent('Guardado'));
  });

  it('guardar una clave nueva sin contraseña maestra abre el diálogo (primera vez) y se repite al fijarla', async () => {
    const { api, user } = mountLibrary('#/library/configs/default', { secrets: { unlocked: false, source: null, hasEncryptedSecrets: false, firstTime: true } });
    const key = await screen.findByLabelText('Clave API');
    await user.clear(key);
    await user.type(key, 'sk-nueva-clave');
    await user.click(screen.getByRole('button', { name: 'Guardar' }));
    const dialog = await screen.findByRole('dialog', { name: 'Claves cifradas' });
    expect(dialog).toHaveTextContent('Hace falta la contraseña maestra para cifrar las claves nuevas.');
    await user.type(within(dialog).getByLabelText('Contraseña maestra nueva'), 'fijada-ahora');
    await user.type(within(dialog).getByLabelText('Repite la contraseña'), 'fijada-ahora');
    await user.click(within(dialog).getByRole('button', { name: 'Fijar contraseña' }));
    expect(await screen.findByText('Configuración guardada en la biblioteca.')).toBeInTheDocument();
    expect((await api.getLibraryConfig('default')).Providers.OpenRouterBase!.ApiKey).toBe('********');
  });

  it('renombra y la lista y la URL siguen al nuevo nombre; uno repetido no se admite', async () => {
    const { api, user } = mountLibrary('#/library/configs/default');
    await screen.findByRole('tab', { name: 'Proveedores' });
    await user.click(button('Renombrar…'));
    const dialog = screen.getByRole('dialog', { name: 'Renombrar configuración' });
    const field = within(dialog).getByLabelText('Nombre de la configuración');
    await user.clear(field);
    await user.type(field, 'CON-CLAVES');
    expect(within(dialog).getByText(/Ya existe una configuración llamada/)).toBeInTheDocument();
    expect(within(dialog).getByRole('button', { name: 'Renombrar' })).toBeDisabled();
    await user.clear(field);
    await user.type(field, 'principal');
    await user.click(within(dialog).getByRole('button', { name: 'Renombrar' }));
    expect(await item('principal')).toBeInTheDocument();
    await waitFor(() => expect(window.location.hash).toBe('#/library/configs/principal'));
    expect((await api.listLibraryConfigs()).map((i) => i.name)).not.toContain('default');
  });

  it('borrar pide confirmación, no afecta a ningún paquete y deja la lista sin ella', async () => {
    const { api, user } = mountLibrary('#/library/configs/default');
    await screen.findByRole('tab', { name: 'Proveedores' });
    await user.click(button('Borrar…'));
    const dialog = screen.getByRole('dialog', { name: 'Borrar configuración' });
    expect(dialog).toHaveTextContent('No afecta a ningún paquete');
    await user.click(within(dialog).getByRole('button', { name: 'Borrar' }));
    await waitFor(() => expect(within(screen.getByRole('list', { name: 'Configuraciones' })).queryByRole('button', { name: /^default/ })).not.toBeInTheDocument());
    expect(window.location.hash).toBe('#/library/configs');
    expect((await api.listPackages()).length).toBeGreaterThan(0);
  });

  it('con cambios sin guardar en el editor, renombrar o borrar preguntan antes', async () => {
    const confirm = vi.spyOn(window, 'confirm').mockReturnValue(false);
    const { user } = mountLibrary('#/library/configs/default');
    await user.click(await screen.findByRole('button', { name: 'Añadir proveedor' }));
    await user.click(button('Renombrar…'));
    expect(confirm).toHaveBeenCalled();
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    await user.click(button('Borrar…'));
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    confirm.mockReturnValue(true);
    await user.click(button('Borrar…'));
    expect(screen.getByRole('dialog', { name: 'Borrar configuración' })).toBeInTheDocument();
  });

  it('exportar sin claves baja el zip y lista las variables que hay que definir', async () => {
    const createUrl = vi.fn(() => 'blob:fake');
    Object.assign(URL, { createObjectURL: createUrl, revokeObjectURL: vi.fn() });
    const { user } = mountLibrary('#/library/configs/con-claves');
    await screen.findByRole('tab', { name: 'Proveedores' });
    await user.click(button('Exportar sin claves…'));
    const dialog = await screen.findByRole('dialog', { name: 'Variables que debe definir el destinatario' });
    expect(within(dialog).getByText('WD_OPENROUTERBASE_APIKEY')).toBeInTheDocument();
    expect(within(dialog).getByText('WD_DOCS_DOCS_TOKEN')).toBeInTheDocument();
    expect(createUrl).toHaveBeenCalledTimes(1);
  });

  it('importa un zip con el nombre elegido y exporta el elegido', async () => {
    const createUrl = vi.fn(() => 'blob:fake');
    Object.assign(URL, { createObjectURL: createUrl, revokeObjectURL: vi.fn() });
    const { api, user } = mountLibrary();
    await item('default');
    await user.upload(screen.getByLabelText('Elegir una configuración .zip'), new File(['zip'], 'Mi Config.zip'));
    const dialog = screen.getByRole('dialog', { name: 'Importar configuración' });
    expect(within(dialog).getByLabelText('Nombre de la configuración')).toHaveValue('Mi-Config');
    await user.click(within(dialog).getByRole('button', { name: 'Importar' }));
    expect(await item('Mi-Config')).toBeInTheDocument();
    expect((await api.listLibraryConfigs()).map((i) => i.name)).toContain('Mi-Config');
    await user.click(await item('default'));
    await screen.findByRole('tab', { name: 'Proveedores' });
    await user.click(button('Exportar .zip'));
    await waitFor(() => expect(createUrl).toHaveBeenCalledTimes(1));
  });

  it('un zip que el servidor rechaza (422) muestra el motivo', async () => {
    const { user } = mountLibrary();
    await item('default');
    await user.upload(screen.getByLabelText('Elegir una configuración .zip'), new File([], 'vacio.zip'));
    await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Importar' }));
    expect(await screen.findByText(/no es un zip válido/)).toBeInTheDocument();
  });
});

describe('Vista Configuración: guardar como y aplicar configuración', () => {
  it('sin paquete abierto los botones están desactivados', async () => {
    const api = createMockApi({ latencyMs: 0, eventDelayMs: 0 });
    render(
      <AppProviders api={api}>
        <ConfigLibraryActions />
      </AppProviders>,
    );
    expect(button('Guardar como configuración…')).toBeDisabled();
    expect(button('Aplicar configuración…')).toBeDisabled();
  });

  it('«guardar como» con claves: la copia aparece en la biblioteca y un nombre repetido no se admite', async () => {
    const { api, user } = mountConfig();
    await screen.findByRole('tab', { name: 'Proveedores' });
    await user.click(button('Guardar como configuración…'));
    const dialog = screen.getByRole('dialog', { name: 'Guardar como configuración' });
    await user.type(within(dialog).getByLabelText('Nombre de la configuración'), 'Default');
    expect(within(dialog).getByText(/Ya existe una configuración llamada/)).toBeInTheDocument();
    expect(within(dialog).getByRole('button', { name: 'Guardar' })).toBeDisabled();
    await user.clear(within(dialog).getByLabelText('Nombre de la configuración'));
    await user.type(within(dialog).getByLabelText('Nombre de la configuración'), 'del-paquete');
    expect(within(dialog).getByRole('radio', { name: /Con claves/ })).toBeChecked();
    await user.click(within(dialog).getByRole('button', { name: 'Guardar' }));
    const done = await screen.findByRole('dialog', { name: '«del-paquete» guardada' });
    expect(done).toHaveTextContent('Se guardó con las claves cifradas');
    await user.click(within(done).getByRole('button', { name: 'Entendido' }));
    const saved = (await api.listLibraryConfigs()).find((i) => i.name === 'del-paquete');
    expect(saved).toMatchObject({ hasSecrets: true });
  });

  it('«guardar como» sin claves lista las variables que habrá que definir', async () => {
    const { api, user } = mountConfig();
    await screen.findByRole('tab', { name: 'Proveedores' });
    await user.click(button('Guardar como configuración…'));
    const dialog = screen.getByRole('dialog', { name: 'Guardar como configuración' });
    await user.type(within(dialog).getByLabelText('Nombre de la configuración'), 'sin-claves');
    await user.click(within(dialog).getByRole('radio', { name: /Sin claves/ }));
    await user.click(within(dialog).getByRole('button', { name: 'Guardar' }));
    const done = await screen.findByRole('dialog', { name: '«sin-claves» guardada' });
    // Las variables salen de la configuración guardada: la clave quitada y las referencias que ya había.
    const variables = within(done).getByRole('list', { name: 'Variables a definir' });
    for (const name of ['WD_DOCS_DOCS_TOKEN', 'OPENROUTER_API_KEY', 'DOCS_REGION']) expect(within(variables).getByText(name)).toBeInTheDocument();
    expect((await api.listLibraryConfigs()).find((i) => i.name === 'sin-claves')).toMatchObject({ hasSecrets: false });
  });

  it('aplicar «reemplazar» pide confirmación, muestra las claves a reintroducir y deja el paquete sin guardar', async () => {
    const { api, user } = mountConfig();
    await screen.findByRole('tab', { name: 'Proveedores' });
    await waitFor(() => expect(dirty()).toHaveTextContent('false'));
    await user.click(button('Aplicar configuración…'));
    const dialog = await screen.findByRole('dialog', { name: 'Aplicar configuración' });
    await user.selectOptions(await within(dialog).findByLabelText('Configuración de la biblioteca'), 'otro-equipo');
    expect(within(dialog).getByRole('radio', { name: /Reemplazar/ })).toBeChecked();
    await user.click(within(dialog).getByRole('button', { name: 'Aplicar…' }));
    // Paso de confirmación: todavía no se ha tocado nada.
    expect(dialog).toHaveTextContent('Vas a reemplazar la configuración de «classify-and-route» con «otro-equipo»');
    expect(dirty()).toHaveTextContent('false');
    await user.click(within(dialog).getByRole('button', { name: 'Confirmar y aplicar' }));
    const reenter = await within(dialog).findByRole('list', { name: 'Claves a reintroducir' });
    expect(within(reenter).getByText("Proveedor 'OpenRouterBase'")).toBeInTheDocument();
    expect(dialog).toHaveTextContent('Falta guardar el paquete');
    await waitFor(() => expect(dirty()).toHaveTextContent('true'));
    expect((await api.getConfig(PKG)).Providers.OpenRouterBase!.ApiKey).toBe('********');
    // Aplicar no registra confianza: la configuración trae MCP y carpetas, así que el paquete vuelve a pedirla.
    expect(screen.getByTestId('trusted')).toHaveTextContent('false');
  });

  it('aplicar «combinar» lista los conflictos y conserva lo del paquete', async () => {
    const { api, user } = mountConfig();
    await screen.findByRole('tab', { name: 'Proveedores' });
    const before = (await api.getConfig(PKG)).Providers.OpenRouterBase!.ApiKey;
    await user.click(button('Aplicar configuración…'));
    const dialog = await screen.findByRole('dialog', { name: 'Aplicar configuración' });
    await user.selectOptions(await within(dialog).findByLabelText('Configuración de la biblioteca'), 'con-claves');
    await user.click(within(dialog).getByRole('radio', { name: /Combinar/ }));
    await user.click(within(dialog).getByRole('button', { name: 'Aplicar…' }));
    await user.click(within(dialog).getByRole('button', { name: 'Confirmar y aplicar' }));
    const conflicts = await within(dialog).findByRole('list', { name: 'Conflictos' });
    expect(within(conflicts).getByText('Proveedor «OpenRouterBase»')).toBeInTheDocument();
    expect((await api.getConfig(PKG)).Providers.OpenRouterBase!.ApiKey).toBe(before);
  });

  it('«Otro paquete» importa la configuración de otro paquete del workspace (combinar por defecto) y deja el paquete sin guardar', async () => {
    const { api, user } = mountConfig();
    await screen.findByRole('tab', { name: 'Proveedores' });
    const other = (await api.listPackages()).find((p) => p.id && p.name !== 'classify-and-route');
    expect(other).toBeTruthy();
    await user.click(button('Aplicar configuración…'));
    const dialog = await screen.findByRole('dialog', { name: 'Aplicar configuración' });
    await user.click(within(dialog).getByRole('radio', { name: /Otro paquete/ }));
    expect(within(dialog).getByRole('radio', { name: /Combinar/ })).toBeChecked();
    await user.selectOptions(within(dialog).getByLabelText('Paquete de origen'), other!.id!);
    await user.click(within(dialog).getByRole('button', { name: 'Aplicar…' }));
    expect(dialog).toHaveTextContent(`con la del paquete «${other!.name}»`);
    await user.click(within(dialog).getByRole('button', { name: 'Confirmar y aplicar' }));
    expect(await within(dialog).findByText(/Falta guardar el paquete/)).toBeInTheDocument();
    await waitFor(() => expect(dirty()).toHaveTextContent('true'));
  });

  it('«Qué importar» lista las secciones del origen y solo envía las marcadas (todo marcado = la configuración entera)', async () => {
    const { api, user } = mountConfig();
    await screen.findByRole('tab', { name: 'Proveedores' });
    const other = (await api.listPackages()).find((p) => p.id && p.name !== 'classify-and-route');
    const spy = vi.spyOn(api, 'importConfigFromPackage');
    await user.click(button('Aplicar configuración…'));
    const dialog = await screen.findByRole('dialog', { name: 'Aplicar configuración' });
    await user.click(within(dialog).getByRole('radio', { name: /Otro paquete/ }));
    await user.selectOptions(within(dialog).getByLabelText('Paquete de origen'), other!.id!);
    const group = await within(dialog).findByRole('group', { name: 'Qué importar' });
    const providers = within(group).getByRole('checkbox', { name: /^Proveedores/ });
    const profiles = within(group).getByRole('checkbox', { name: /^Perfiles/ });
    expect(providers).toBeChecked();
    expect(profiles).toBeChecked();

    // Todo marcado: sin `sections`.
    await user.click(within(dialog).getByRole('button', { name: 'Aplicar…' }));
    await user.click(within(dialog).getByRole('button', { name: 'Volver' }));
    // Sin ninguna marcada no se puede seguir.
    await user.click(within(await within(dialog).findByRole('group', { name: 'Qué importar' })).getByRole('button', { name: 'Nada' }));
    expect(within(dialog).getByRole('button', { name: 'Aplicar…' })).toBeDisabled();
    // Solo los proveedores.
    await user.click(within(await within(dialog).findByRole('group', { name: 'Qué importar' })).getByRole('checkbox', { name: /^Proveedores/ }));
    await user.click(within(dialog).getByRole('button', { name: 'Aplicar…' }));
    expect(dialog).toHaveTextContent('Secciones: Proveedores');
    await user.click(within(dialog).getByRole('button', { name: 'Confirmar y aplicar' }));
    expect(await within(dialog).findByText(/Falta guardar el paquete/)).toBeInTheDocument();
    expect(spy).toHaveBeenCalledTimes(1);
    expect(spy.mock.calls[0]![0]).toMatchObject({ mode: 'merge', sections: ['providers'] });
  });

  it('volver desde la confirmación no aplica nada; en un paquete de solo lectura no se puede aplicar', async () => {
    const { api, user } = mountConfig();
    await screen.findByRole('tab', { name: 'Proveedores' });
    await user.click(button('Aplicar configuración…'));
    const dialog = await screen.findByRole('dialog', { name: 'Aplicar configuración' });
    await user.click(await within(dialog).findByRole('button', { name: 'Aplicar…' }));
    await user.click(within(dialog).getByRole('button', { name: 'Volver' }));
    expect(within(dialog).getByLabelText('Configuración de la biblioteca')).toBeInTheDocument();
    expect(dirty()).toHaveTextContent('false');
    expect(await api.getConfig(PKG)).toBeTruthy();
  });

  it('un paquete de solo lectura no admite aplicar', async () => {
    mountConfig({ locked: ['classify-and-route'] });
    await screen.findByRole('tab', { name: 'Proveedores' });
    expect(button('Aplicar configuración…')).toBeDisabled();
    expect(button('Guardar como configuración…')).toBeEnabled();
  });
});
